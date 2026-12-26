using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace MusicPlayerNative;

// 兩個介面版本（設定切換、記住，beta1.16 合併改名）：
// ui_V1 合成版：全部歌曲專輯分組大封面排版＋右邊正在播放面板；
//      轉播放清單/讚好變返清單形式，右邊面板保留。
// ui_V2 XP/WMP9 銀藍金屬 + 視覺效果（ui_V2 專屬）。
// 舊設定遷移：舊 ui_V1/ui_V2 -> 新 ui_V1，舊 ui_V2 -> 新 ui_V2。
public partial class MainWindow
{
    private int _uiVersion = 1;
    private bool _visualiserVisible;
    private static readonly string[] VisualPresets =
        { "隧道", "星塵", "光環", "波形", "螺旋", "頻譜" };
    // 開頭一款都隨機，之後每次轉都隨機兼唔重複目前嗰款
    private int _visualPreset = Random.Shared.Next(VisualPresets.Length);
    private DispatcherTimer? _visualTimer;
    private double _visualPhase;
    private DateTime _visualPresetAt = DateTime.Now;

    private void InitUiVersions()
    {
        string? migrated = AppSettings.Get("uiVersionV16");
        if (migrated != null)
        {
            _uiVersion = Math.Clamp((int)AppSettings.GetDouble("uiVersionV16", 1), 1, 2);
        }
        else
        {
            int old = (int)AppSettings.GetDouble("uiVersion", 1);
            _uiVersion = old >= 3 ? 2 : 1;
            AppSettings.SetDouble("uiVersionV16", _uiVersion);
        }
        UiVersionBox.SelectedIndex = _uiVersion - 1;
        OnlineLyricsCheck.IsChecked = AppSettings.Get("onlineLyrics") != "0";
        ApplyUiVersion(save: false);
    }

    private void UiVersionBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || UiVersionBox.SelectedIndex < 0) return;
        _uiVersion = UiVersionBox.SelectedIndex + 1;
        ApplyUiVersion(save: true);
    }

    private void OnlineLyricsCheck_Click(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady) return;
        AppSettings.Set("onlineLyrics",
            OnlineLyricsCheck.IsChecked == true ? "1" : "0");
        if (_current != null) _ = LoadLyricsAsync(_current);
    }

    private void ApplyUiVersion(bool save)
    {
        if (save) AppSettings.SetDouble("uiVersionV16", _uiVersion);
        // 先回復主題配色，ui_V2 再覆寫銀藍金屬
        Themes.Apply(_theme, save: false);
        ApplyFontFamily();
        VisualiserButton.Visibility = _uiVersion == 2
            ? Visibility.Visible : Visibility.Collapsed;
        if (_uiVersion != 2) SetVisualiserVisible(false);
        RefreshMainView();
        ApplyTitleBarStyle();
        // ui_V2 底欄顯示目前歌曲：確保底欄同歌名區可見（舊版 XP
        // 底欄冇 show 歌），切換即同步一次。
        BottomBar.Visibility = Visibility.Visible;
        ApplyXpUi();
        // 轉 UI 即刻全介面配色正確：所有存過舊色快照嘅位重刷，
        // code 砌嘅清單/設定重建，唔留舊色殘影
        UpdateNavSelection();
        UpdateShuffleRepeatButtons();
        UpdateNowHeart();
        UpdateViewToggleButtons();
        BuildThemeDots();
        BuildPlaylistNav();
        RefreshQueuePanel();
        SetFsPane(_fsPane);
        if (SettingsExtraPanel.Children.Count > 0) BuildCategorizedSettings();
        SyncNowPlayingPanel(animate: false);
        HookScrollbarMotion();
        // 轉 UI 即刻重套外觀：ui_V2 拎走自訂背景用返 XP 底色，
        // 返 ui_V1 還原自訂背景。啟動早期（InitUiVersions，
        // _batch20Ready 未真）建構子尾會再叫一次，唔使喺度叫。
        if (_batch20Ready) ApplyAppearanceSettings();
        else RefreshOverhaulBackground();
    }

    private void ApplyXpPalette()
    {
        var res = Application.Current.Resources;
        void Set(string key, string hex)
            => res[key] = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString(hex));
        Set("BaseBrush", "#ECE9D8");
        Set("SideBrush", "#D6DFF7");
        Set("BorderBrush", "#8FA3C8");
        Set("TextBrush", "#102040");
        Set("SubBrush", "#24365E");
        Set("MutedBrush", "#43577E");
        Set("FaintBrush", "#6B7FA3");
        Set("AccentBrush", "#245EDB");
        Set("AccentTextBrush", "#0831D9");
        Set("OnAccentBrush", "#FFFFFF");
        Set("HoverBrush", "#DCEBFB");
        Set("SelectedBrush", "#BFE0FF");
        Set("PlayingRowBrush", "#BFE0FF");
        Set("InputBrush", "#FFFFFF");
        Set("TrackBrush", "#8FA6BF");
    }

    // ---------- 拖動排序 ----------
    // 整行拖動（撳住移動超過門檻先開始，唔影響單擊選取/雙擊播放），
    // 多選一齊拖；放低即重排目前清單+音樂庫次序並存自己 order.txt
    // （舊 library.db 只讀，唔寫入）。搜尋中唔俾拖，免次序含糊。
    //
    // 落點對唔上根源（2026-12-27）：舊 code 寫死行高 43，但行模板
    // 早已改 54 + 底邊框 1 = 55，捲得愈遠插入線同實際落點差愈多。
    // 而家行高由實際容器量度，落點以「抽走被拖歌曲後嘅空位序號」
    // (_dragInsertRest) 為準：其他行用 transform 讓位填補空位、
    // 喺落點打開空位（照舊版 gap fill），插入線畫喺空位頂邊，
    // 放低就插入嗰個空位，線同落點永遠一致。
    // 堆疊照舊版 collapseDragEl：頂卡係原本歌曲行（封面+歌名+
    // 歌手+時長實心），下層最多 3 層半透明標題卡逐層收窄 8px、
    // 向下錯開 26px 露標題（歌名+歌手），數量徽章右上角彈出；
    // 原行隱藏，空位由其他行滑動填補。全部 transform/opacity，
    // 只郁視窗內已實現嘅行（約廿行），千首唔 lag。
    private Point _dragStart;
    private Track? _dragTrack;
    private DragInsertAdorner? _dragAdorner;
    private List<Track> _dragMoving = new();
    private HashSet<Track> _dragMovingSet = new();
    private int _dragInsertRest = -1;
    private double _dragRowH = 55;
    private double _dragItemsTop;
    private Point _dragLastPos;
    private Point _dragGrabOffset;
    private bool _dragInside;
    private double _dragLineShown = double.NaN;
    private Point _dragGhostShown;
    private bool _dragGhostInit;
    private DispatcherTimer? _dragTimer;
    private double _dragAppliedOffset = double.NaN;
    private int _dragAppliedInsert = int.MinValue;
    private readonly Dictionary<ListBoxItem, double> _dragShifted = new();
    private readonly HashSet<ListBoxItem> _dragHidden = new();

    private sealed class DragInsertAdorner : Adorner
    {
        public double LineY = -1;
        public bool LineDim;
        public Point GhostPos;
        public double GhostWidth = 320;
        public double RowH = 55;
        public double Progress; // 0..1 入場（淡入+徽章彈出+下層滑出）
        public List<Track> Moving = new();
        public Brush Surface = Brushes.DarkGray;
        public Brush TextBrush2 = Brushes.White;
        public Brush MutedBrush2 = Brushes.Gray;
        public Brush AccentBrush2 = Brushes.OrangeRed;
        public Brush BorderBrush2 = Brushes.Gray;

        private string _cacheKey = "";
        private FormattedText? _titleText;
        private FormattedText? _artistText;
        private FormattedText? _durText;
        private readonly List<FormattedText?> _layerTexts = new();

        public DragInsertAdorner(UIElement adorned) : base(adorned)
        {
            IsHitTestVisible = false;
        }

        private FormattedText MakeText(string s, double size, Brush brush,
            bool bold, double maxW)
            => new(s, System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI Variable, Microsoft JhengHei UI"),
                    FontStyles.Normal,
                    bold ? FontWeights.SemiBold : FontWeights.Normal,
                    FontStretches.Normal),
                size, brush, 1.0)
            {
                MaxTextWidth = Math.Max(10, maxW),
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis,
            };

        private void EnsureTexts()
        {
            string key = Moving.Count + "|" +
                (Moving.Count > 0 ? Moving[0].Title + "|" + Moving[0].Artist : "") +
                "|" + (int)GhostWidth;
            if (key == _cacheKey) return;
            _cacheKey = key;
            _layerTexts.Clear();
            if (Moving.Count == 0) { _titleText = _artistText = _durText = null; return; }
            var t0 = Moving[0];
            _titleText = MakeText(t0.Title, 14, TextBrush2, true, GhostWidth - 190);
            _artistText = MakeText(t0.Artist, 13, MutedBrush2, false, 150);
            _durText = MakeText(t0.DurationText, 13, MutedBrush2, false, 60);
            for (int i = 1; i < Math.Min(4, Moving.Count); i++)
            {
                var tr = Moving[i];
                _layerTexts.Add(MakeText(
                    string.IsNullOrEmpty(tr.Artist)
                        ? tr.Title : tr.Title + "  ·  " + tr.Artist,
                    13, TextBrush2, true, GhostWidth - 60));
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            EnsureTexts();
            double w = AdornedElement.RenderSize.Width;
            double p = Math.Clamp(Progress, 0, 1);
            double ease = 1 - Math.Pow(1 - p, 3);

            // 插入線：照舊版粗身主色線 + 白色芯 + 兩端圓點；
            // 原位（空位即原本位置）淡啲。
            if (LineY >= -4 && LineY <= AdornedElement.RenderSize.Height + 4)
            {
                double a = (LineDim ? 0.35 : 1) * ease;
                var accent = AccentBrush2.Clone();
                accent.Opacity = a;
                accent.Freeze();
                var white = new SolidColorBrush(
                    Color.FromArgb((byte)(200 * a), 255, 255, 255));
                white.Freeze();
                double x0 = 24, x1 = Math.Max(x0 + 40, w - 24);
                dc.DrawLine(new Pen(accent, 4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round },
                    new Point(x0, LineY), new Point(x1, LineY));
                dc.DrawLine(new Pen(white, 1.4),
                    new Point(x0 + 6, LineY), new Point(x1 - 6, LineY));
                foreach (double cx in new[] { x0, x1 })
                {
                    dc.DrawEllipse(accent, new Pen(white, 2.5), new Point(cx, LineY), 5.5, 5.5);
                }
            }

            if (Moving.Count == 0) return;
            double gx = GhostPos.X, gy = GhostPos.Y;
            double gw = GhostWidth, gh = RowH;

            // 下層半透明標題卡：逐層收窄 8px、向下錯開 26px，
            // 由下至上滑出（舊版 transitionDelay 倒序），
            // 不透明度 .68/.52/.36。
            int layers = Math.Min(3, Moving.Count - 1);
            for (int i = layers; i >= 1; i--)
            {
                double lp = Math.Clamp(p * 1.6 - (layers - i) * 0.18, 0, 1);
                double le = 1 - Math.Pow(1 - lp, 3);
                double inset = i * 8;
                var rect = new Rect(gx + inset, gy + i * 26 * le,
                    Math.Max(0, gw - inset * 2), gh);
                var bg = Surface.Clone();
                bg.Opacity = (0.68 - (i - 1) * 0.16) * le;
                bg.Freeze();
                var bd = BorderBrush2.Clone();
                bd.Opacity = 0.8 * le;
                bd.Freeze();
                dc.DrawRoundedRectangle(bg, new Pen(bd, 1), rect, 10, 10);
                if (i - 1 < _layerTexts.Count && _layerTexts[i - 1] is { } lt)
                {
                    // 標題貼層底，露喺頂卡下面嗰截先睇到（舊版 align-end）
                    dc.PushOpacity(le);
                    dc.DrawText(lt, new Point(rect.X + 14,
                        rect.Bottom - lt.Height - 7));
                    dc.Pop();
                }
            }

            // 頂卡：原本歌曲行實心（封面+歌名+歌手+時長），輕微浮起陰影
            var top = new Rect(gx, gy, gw, gh);
            var shadow = new SolidColorBrush(
                Color.FromArgb((byte)(90 * ease), 0, 0, 0));
            shadow.Freeze();
            dc.DrawRoundedRectangle(shadow, null,
                new Rect(gx, gy + 5, gw, gh), 10, 10);
            var topBg = Surface.Clone();
            topBg.Opacity = 0.97;
            topBg.Freeze();
            dc.PushOpacity(ease);
            dc.DrawRoundedRectangle(topBg, new Pen(BorderBrush2, 1), top, 10, 10);
            var t0 = Moving[0];
            var coverRect = new Rect(gx + 10, gy + (gh - 44) / 2, 44, 44);
            if (t0.CoverThumb != null)
            {
                dc.PushClip(new RectangleGeometry(coverRect, 8, 8));
                dc.DrawImage(t0.CoverThumb, coverRect);
                dc.Pop();
            }
            else
            {
                dc.DrawRoundedRectangle(MutedBrush2, null, coverRect, 8, 8);
            }
            if (_titleText != null)
                dc.DrawText(_titleText, new Point(gx + 66,
                    gy + (gh - _titleText.Height) / 2));
            if (_artistText != null)
                dc.DrawText(_artistText, new Point(
                    gx + gw - 170, gy + (gh - _artistText.Height) / 2));
            if (_durText != null)
                dc.DrawText(_durText, new Point(
                    gx + gw - _durText.Width - 16,
                    gy + (gh - _durText.Height) / 2));
            dc.Pop();

            // 數量徽章：右上角彈出（舊版 dragBadgeIn scale .5→1）
            if (Moving.Count > 1)
            {
                double bp = Math.Clamp(p * 1.8, 0, 1);
                double be = 1 + 2.2 * Math.Pow(bp - 1, 3) + 1.2 * Math.Pow(bp - 1, 2);
                double r = 13 * Math.Max(0.1, be);
                var center = new Point(gx + gw - 4, gy + 2);
                dc.DrawEllipse(Surface, new Pen(BorderBrush2, 1), center, r, r);
                var count = MakeText(Moving.Count.ToString(), 12.5,
                    TextBrush2, true, 40);
                dc.DrawText(count, new Point(center.X - count.Width / 2,
                    center.Y - count.Height / 2));
            }
        }
    }

    private Brush DragResource(string key, Brush fallback)
        => TryFindResource(key) as Brush ?? fallback;

    private void BeginDragVisual(List<Track> moving, Point pos)
    {
        _dragMoving = moving;
        _dragMovingSet = new HashSet<Track>(moving);
        var sv = FindScrollViewer(TrackList);
        double offset = sv?.VerticalOffset ?? 0;
        // 行高同清單頂邊由實際容器量度，唔寫死（寫死係落點差根源）
        var gen = TrackList.ItemContainerGenerator;
        var container = (_dragTrack != null
            ? gen.ContainerFromItem(_dragTrack) : null) as ListBoxItem
            ?? gen.ContainerFromIndex(0) as ListBoxItem;
        if (container != null && container.ActualHeight > 0)
        {
            _dragRowH = container.ActualHeight;
            int ci = gen.IndexFromContainer(container);
            double top = container.TranslatePoint(new Point(0, 0), TrackList).Y;
            _dragItemsTop = top + offset - ci * _dragRowH;
            _dragGrabOffset = new Point(
                Math.Clamp(pos.X - 28, 0, Math.Max(0, TrackList.ActualWidth - 56)),
                Math.Clamp(pos.Y - top, 0, _dragRowH));
        }
        else
        {
            _dragItemsTop = 0;
            _dragGrabOffset = new Point(40, _dragRowH / 2);
        }
        // 空位一開始喺被拖歌曲原本位置：其他行唔使郁
        int first = _visible.IndexOf(moving[0]);
        int movingBeforeFirst = _visible.Take(Math.Max(0, first))
            .Count(t => _dragMovingSet.Contains(t));
        _dragInsertRest = Math.Clamp(first - movingBeforeFirst,
            0, Math.Max(0, _visible.Count - moving.Count));
        _dragLastPos = pos;
        _dragInside = true;
        _dragLineShown = double.NaN;
        _dragGhostInit = false;
        _dragAppliedOffset = double.NaN;
        _dragAppliedInsert = int.MinValue;

        var layer = AdornerLayer.GetAdornerLayer(TrackList);
        if (layer != null && _dragAdorner == null)
        {
            _dragAdorner = new DragInsertAdorner(TrackList)
            {
                Moving = moving,
                RowH = _dragRowH,
                GhostWidth = Math.Max(240, TrackList.ActualWidth - 56),
                Surface = DragResource("SelectedBrush", Brushes.DarkGray),
                TextBrush2 = DragResource("TextBrush", Brushes.White),
                MutedBrush2 = DragResource("MutedBrush", Brushes.Gray),
                AccentBrush2 = DragResource("AccentBrush", Brushes.OrangeRed),
                BorderBrush2 = DragResource("BorderBrush", Brushes.Gray),
            };
            layer.Add(_dragAdorner);
        }
        UpdateDragTarget(pos);
        ApplyDragShifts(animate: true);
        _dragTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(16), DispatcherPriority.Render,
            (_, _) => DragTimer_Tick(), Dispatcher);
        _dragTimer.Start();
    }

    // 指標位置 -> 空位序號。空位本身佔 moving.Count 行高，
    // 指標喺空位範圍內保持唔變（死區，免來回震盪）。
    private void UpdateDragTarget(Point pos)
    {
        _dragLastPos = pos;
        var sv = FindScrollViewer(TrackList);
        double offset = sv?.VerticalOffset ?? 0;
        int restCount = Math.Max(0, _visible.Count - _dragMoving.Count);
        int slot = (int)Math.Clamp(
            Math.Round((pos.Y + offset - _dragItemsTop) / _dragRowH),
            0, _visible.Count);
        if (slot < _dragInsertRest) _dragInsertRest = slot;
        else if (slot > _dragInsertRest + _dragMoving.Count)
            _dragInsertRest = slot - _dragMoving.Count;
        _dragInsertRest = Math.Clamp(_dragInsertRest, 0, restCount);
    }

    private double DragLineTargetY()
    {
        var sv = FindScrollViewer(TrackList);
        double offset = sv?.VerticalOffset ?? 0;
        return _dragItemsTop + _dragInsertRest * _dragRowH - offset;
    }

    private bool DragIsOriginalSlot()
    {
        // 空位同原本位置重疊 = 放低唔變，插入線淡啲（舊版 .same）
        int first = _visible.IndexOf(_dragMoving[0]);
        int before = _visible.Take(Math.Max(0, first))
            .Count(t => _dragMovingSet.Contains(t));
        return _dragInsertRest == first - before;
    }

    // 讓位/填補：視窗內每行 transform 滑去抽走被拖歌+打開空位後
    // 嘅位置；被拖原行隱藏。只處理已實現容器，千首唔 lag。
    private void ApplyDragShifts(bool animate)
    {
        var sv = FindScrollViewer(TrackList);
        double offset = sv?.VerticalOffset ?? 0;
        if (!animate && offset == _dragAppliedOffset
            && _dragInsertRest == _dragAppliedInsert) return;
        _dragAppliedOffset = offset;
        _dragAppliedInsert = _dragInsertRest;
        var gen = TrackList.ItemContainerGenerator;
        int from = Math.Max(0, (int)Math.Floor((offset - _dragItemsTop) / _dragRowH) - 3);
        int to = Math.Min(_visible.Count - 1,
            (int)Math.Ceiling((offset - _dragItemsTop + TrackList.ActualHeight) / _dragRowH) + 3);
        // 被拖歌曲序號（計 movingBefore 用，數量通常細）
        var movingIdx = new List<int>();
        for (int i = 0; i < _visible.Count && movingIdx.Count < _dragMoving.Count; i++)
            if (_dragMovingSet.Contains(_visible[i])) movingIdx.Add(i);
        for (int i = from; i <= to; i++)
        {
            if (gen.ContainerFromIndex(i) is not ListBoxItem item) continue;
            if (item.DataContext is not Track t) continue;
            if (_dragMovingSet.Contains(t))
            {
                if (_dragHidden.Add(item)) item.Opacity = 0;
                continue;
            }
            if (_dragHidden.Remove(item)) item.Opacity = 1;
            int movingBefore = movingIdx.Count(m => m < i);
            int restIndex = i - movingBefore;
            int visual = restIndex + (restIndex >= _dragInsertRest
                ? _dragMoving.Count : 0);
            double shift = (visual - i) * _dragRowH;
            if (_dragShifted.TryGetValue(item, out double cur)
                && Math.Abs(cur - shift) < 0.5) continue;
            _dragShifted[item] = shift;
            if (item.RenderTransform is not TranslateTransform tt)
            {
                tt = new TranslateTransform();
                item.RenderTransform = tt;
            }
            if (animate && Motion.Enabled && Math.Abs(tt.Y - shift) > 0.5)
            {
                // 讓位滑動經 Motion：熄咗下面 else 即時落位，
                // animSpeed 影響時長（落點邏輯本身唔郁）。
                Motion.AnimateDouble(tt, TranslateTransform.YProperty,
                    null, shift, 240,
                    new System.Windows.Media.Animation.CubicEase
                    {
                        EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
                    });
            }
            else
            {
                tt.BeginAnimation(TranslateTransform.YProperty, null);
                tt.Y = shift;
            }
        }
        // 回收咗去其他歌嘅舊容器：還原，免錯位/隱形跟去新行
        foreach (var item in _dragHidden.ToList())
        {
            if (item.DataContext is not Track t || !_dragMovingSet.Contains(t))
            {
                item.Opacity = 1;
                _dragHidden.Remove(item);
            }
        }
    }

    private void DragTimer_Tick()
    {
        if (_dragAdorner == null) { _dragTimer?.Stop(); return; }
        var sv = FindScrollViewer(TrackList);
        // 邊緣自動捲動：指標停喺邊緣唔郁都持續捲（舊版靠 DragOver
        // 事件，停低就唔捲）；深入程度加速 2–14px/幀照舊版。
        if (_dragInside && sv != null && sv.ScrollableHeight > 0)
        {
            double viewH = TrackList.ActualHeight;
            double dy = 0;
            if (_dragLastPos.Y < 56)
                dy = -Math.Clamp((56 - _dragLastPos.Y) / 4, 2, 14);
            else if (_dragLastPos.Y > viewH - 56)
                dy = Math.Clamp((_dragLastPos.Y - (viewH - 56)) / 4, 2, 14);
            if (dy != 0)
            {
                sv.ScrollToVerticalOffset(Math.Clamp(
                    sv.VerticalOffset + dy, 0, sv.ScrollableHeight));
                UpdateDragTarget(_dragLastPos);
            }
        }
        ApplyDragShifts(animate: false);
        // 插入線/幽靈平滑跟隨（舊版 transform .16s 過渡，唔跳格）；
        // 界面動畫熄咗 FrameLerp=1 即時貼住指標、入場 Progress
        // 即刻 1（堆疊照顯示，唔係冇咗）；animSpeed 調跟隨速度。
        double lineTarget = DragLineTargetY();
        _dragLineShown = double.IsNaN(_dragLineShown)
            ? lineTarget
            : _dragLineShown + (lineTarget - _dragLineShown)
                * Motion.FrameLerp(0.35);
        double gw = _dragAdorner.GhostWidth;
        var ghostTarget = new Point(
            Math.Clamp(_dragLastPos.X - _dragGrabOffset.X,
                28, Math.Max(28, TrackList.ActualWidth - gw - 28)),
            _dragLastPos.Y - _dragGrabOffset.Y);
        if (!_dragGhostInit)
        {
            _dragGhostShown = ghostTarget;
            _dragGhostInit = true;
        }
        else
        {
            double follow = Motion.FrameLerp(0.45);
            _dragGhostShown = new Point(
                _dragGhostShown.X + (ghostTarget.X - _dragGhostShown.X) * follow,
                _dragGhostShown.Y + (ghostTarget.Y - _dragGhostShown.Y) * follow);
        }
        _dragAdorner.Progress = Motion.Enabled
            ? Math.Min(1, _dragAdorner.Progress + 0.09 * Motion.Speed)
            : 1;
        _dragAdorner.LineY = _dragInside ? _dragLineShown : -100;
        _dragAdorner.LineDim = DragIsOriginalSlot();
        _dragAdorner.GhostPos = _dragGhostShown;
        _dragAdorner.Opacity = _dragInside ? 1 : 0;
        _dragAdorner.InvalidateVisual();
    }

    private void ShowDragAdorner(DragEventArgs e, List<Track> moving)
    {
        Point pos = e.GetPosition(TrackList);
        if (_dragAdorner == null) BeginDragVisual(moving, pos);
        _dragInside = true;
        UpdateDragTarget(pos);
        ApplyDragShifts(animate: true);
    }

    private void HideDragAdorner()
    {
        _dragTimer?.Stop();
        if (_dragAdorner != null)
        {
            AdornerLayer.GetAdornerLayer(TrackList)?.Remove(_dragAdorner);
            _dragAdorner = null;
        }
        foreach (var item in _dragShifted.Keys)
        {
            if (item.RenderTransform is TranslateTransform tt)
                tt.BeginAnimation(TranslateTransform.YProperty, null);
            item.RenderTransform = null;
        }
        _dragShifted.Clear();
        foreach (var item in _dragHidden) item.Opacity = 1;
        _dragHidden.Clear();
        _dragInsertRest = -1;
        _dragMoving = new List<Track>();
        _dragMovingSet = new HashSet<Track>();
    }

    private void TrackList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(TrackList);
        _dragTrack = FindTrackFromSource(e.OriginalSource as DependencyObject);
    }

    private void TrackList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragTrack == null) return;
        if (FindAncestorButton(e.OriginalSource as DependencyObject) != null)
            return; // 封面播放掣／心心唔觸發拖動排序
        if (!string.IsNullOrWhiteSpace(SearchBox.Text)) return;
        Point pos = e.GetPosition(TrackList);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        var selected = TrackList.SelectedItems.Cast<Track>().ToList();
        if (!selected.Contains(_dragTrack)) selected = new List<Track> { _dragTrack };
        // 跟返清單次序（SelectedItems 次序唔保證），堆疊層先對
        selected = _visible.Where(selected.Contains).ToList();
        try
        {
            DragDrop.DoDragDrop(TrackList, selected, DragDropEffects.Move);
        }
        finally
        {
            HideDragAdorner();
            _dragTrack = null;
        }
    }

    private void TrackList_DragOver(object sender, DragEventArgs e)
    {
        // 外部檔案拖放由視窗 Preview 統一處理（FileDrop.cs），呢度
        // 唔好 set Effects=None 拒絕——舊版就係咁令拖檔去主清單
        // （最大面積）冇反應。內部拖歌排序照舊行下面邏輯。
        if (e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(typeof(List<Track>)) is List<Track> moving
            && moving.Count > 0)
        {
            e.Effects = DragDropEffects.Move;
            ShowDragAdorner(e, moving);
        }
        else
        {
            e.Effects = DragDropEffects.None;
            HideDragAdorner();
        }
        e.Handled = true;
    }

    private void TrackList_DragLeave(object sender, DragEventArgs e)
    {
        // 入子元素都會觸發 DragLeave；真係離開清單先收起，
        // 唔好逐行閃爍兼重置入場動畫。
        Point pos = e.GetPosition(TrackList);
        if (pos.X < 0 || pos.Y < 0
            || pos.X > TrackList.ActualWidth
            || pos.Y > TrackList.ActualHeight)
            _dragInside = false;
    }

    private void TrackList_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(typeof(List<Track>)) is not List<Track> moving
            || moving.Count == 0)
            return;
        // 插入位即拖動空位（_dragInsertRest，抽走被拖歌後嘅序號），
        // 同插入線/讓位空位完全一致；冇空位先退回目標行邏輯。
        var movingSet = new HashSet<Track>(moving);
        var rest = _visible.Where(t => !movingSet.Contains(t)).ToList();
        int insertAt;
        if (_dragInsertRest >= 0)
        {
            insertAt = Math.Clamp(_dragInsertRest, 0, rest.Count);
        }
        else
        {
            Track? target = FindTrackFromSource(
                e.OriginalSource as DependencyObject);
            insertAt = target != null && !movingSet.Contains(target)
                ? rest.IndexOf(target) : rest.Count;
        }
        HideDragAdorner();
        rest.InsertRange(insertAt, moving);
        _visible = new System.Collections.ObjectModel.ObservableCollection<Track>(rest);
        TrackList.ItemsSource = _visible;
        for (int i = 0; i < _visible.Count; i++)
            _visible[i].IndexText = (i + 1).ToString();
        // 同步音樂庫/播放次序：被拖嘅歌喺 _all 入面跟新相對次序
        ReorderAllToMatchVisible();
        // baseline 同步：唔同步嘅話之後 ApplySavedSortMode（加歌/
        // 切排序）會用舊 baseline 還原，拖好嘅次序彈返轉頭。
        _sortBaseline = new List<Track>(_all);
        // 清單頁拖動要改清單本身次序並存檔；舊版淨改全域次序，
        // 重開入返清單次序唔變（拖咗等於冇拖）。
        if (_navKind == "playlist")
        {
            var pl = _playlists.FirstOrDefault(p => p.Name == _navTitle);
            if (pl.Id != null)
            {
                var visiblePaths = _visible.Select(t => t.Path).ToList();
                var restPaths = pl.Paths
                    .Where(p => !visiblePaths.Contains(
                        p, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                pl.Paths.Clear();
                pl.Paths.AddRange(visiblePaths);
                pl.Paths.AddRange(restPaths);
                _navOrder = new List<string>(pl.Paths);
                SaveNativePlaylists();
            }
        }
        else if (_navKind == "liked")
        {
            _likedOrder = _visible.Select(t => t.Path).ToList();
            SaveLikedFiles();
        }
        _queue = new List<Track>(_visible);
        SaveCustomOrder();
        SaveNativeLibrary();
        RefreshMainView();
        StatusText.Text = $"已重新排序（{moving.Count} 首）";
        e.Handled = true;
    }

    private void ReorderAllToMatchVisible()
    {
        var pos = new Dictionary<Track, int>();
        for (int i = 0; i < _visible.Count; i++) pos[_visible[i]] = i;
        var inVisible = _all.Where(pos.ContainsKey)
            .OrderBy(t => pos[t]).ToList();
        int next = 0;
        for (int i = 0; i < _all.Count; i++)
            if (pos.ContainsKey(_all[i])) _all[i] = inVisible[next++];
    }

    private static Track? FindTrackFromSource(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is FrameworkElement fe && fe.DataContext is Track t)
                return t;
            source = VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private void SaveCustomOrder()
    {
        try
        {
            Directory.CreateDirectory(NativeDataDir);
            File.WriteAllLines(System.IO.Path.Combine(NativeDataDir, "order.txt"),
                _all.Select(t => t.Path));
        }
        catch { /* 存唔到唔阻使用 */ }
    }

    private void ApplySavedOrder()
    {
        try
        {
            string p = System.IO.Path.Combine(NativeDataDir, "order.txt");
            if (!File.Exists(p)) return;
            var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            string[] lines = File.ReadAllLines(p);
            for (int i = 0; i < lines.Length; i++) rank.TryAdd(lines[i], i);
            if (rank.Count == 0) return;
            var ordered = _all
                .Select((t, i) => (t, i))
                .OrderBy(x => rank.TryGetValue(x.t.Path, out int r) ? r : int.MaxValue)
                .ThenBy(x => x.i)
                .Select(x => x.t)
                .ToList();
            _all.Clear();
            _all.AddRange(ordered);
        }
        catch { /* 次序檔壞就用 DB 次序 */ }
    }

    // ---------- 視覺效果（ui_V2 專屬） ----------
    // projectM 查證（2026-12-26）：官方 release 主要出 source 包
    // （4.0 明言只附 source，預編 library 要去 GitHub Actions
    // artifact 拎，會過期、唔係穩定發行，最新版亦搵唔到官方
    // Windows x64 DLL asset）；
    // 冇 libprojectM 嘅 NuGet；vcpkg/CMake 自行編譯係正路，但要改
    // CI workflow+csproj 先可以將 projectM-4.dll 連 LGPL notice
    // 打包入 publish，今批檔案範圍唔包嗰啲。preset 方面 library
    // 本身唔跟任何 .milk，官方 Cream of the Crop 包嘅 LICENSE 只係
    // 「假設 public domain」（作者理論上仍持版權），要揀子集連
    // notice 一齊入包。另外 AudioTap 而家只畀頻帶/電平，冇原始
    // PCM，projectM 要 projectm_pcm_add_float 餵 PCM 先識 beat
    // detection，夾硬用頻帶合成 PCM 係扮反應，唔做。所以今批唔
    // 冒充已嵌入 projectM，維持自家音訊反應引擎（頻帶由
    // TapSampleProvider 供應），操作跟舊版：下一個掣隨機轉、
    // 播放滿 15 秒自動隨機轉（唔重複目前嗰款）、暫停唔畫唔轉、
    // 離開 ui_V2/效果頁即停 timer、約 30fps。之後真接 projectM
    // 唔使改操作方式，換渲染層就得。
    private void VisualiserButton_Click(object sender, RoutedEventArgs e)
    {
        if (_uiVersion == 2 && !_fullscreen)
        {
            SetXpTab(true, "visual");
            return;
        }
        SetVisualiserVisible(!_visualiserVisible);
    }

    // 隨機轉 preset：喺其餘款入面均勻抽一款，保證唔重複目前嗰款。
    // 手動「下一個效果」同 15 秒自動輪換共用呢條路。
    private void VisualiserNext_Click(object sender, RoutedEventArgs e)
    {
        if (VisualPresets.Length > 1)
        {
            int next = Random.Shared.Next(VisualPresets.Length - 1);
            if (next >= _visualPreset) next++;
            _visualPreset = next;
        }
        _visualPresetAt = DateTime.Now;
        VisualiserPresetText.Text = VisualPresets[_visualPreset];
    }

    private void SetVisualiserVisible(bool visible)
    {
        _visualiserVisible = visible && _uiVersion == 2;
        VisualiserPanel.Visibility = _visualiserVisible
            ? Visibility.Visible : Visibility.Collapsed;
        if (_visualiserVisible)
        {
            // 啱啱開返效果頁由而家計 15 秒，唔好一開就即刻轉走
            _visualPresetAt = DateTime.Now;
            VisualiserPresetText.Text = VisualPresets[_visualPreset];
            _visualTimer ??= new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(33),
            };
            _visualTimer.Tick -= VisualTimer_Tick;
            _visualTimer.Tick += VisualTimer_Tick;
            _visualTimer.Start();
        }
        else
        {
            _visualTimer?.Stop();
        }
    }

    private void VisualTimer_Tick(object? sender, EventArgs e)
    {
        UpdateAudioTapEnabled();
        if (!_visualiserVisible || _uiVersion != 2)
        {
            _visualTimer?.Stop();
            return;
        }
        // 主窗隱藏（迷你播放器）/最小化唔畫，唔好喺隱藏窗白燒 CPU
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            _visualPresetAt = DateTime.Now;
            return;
        }
        bool playing = _output?.PlaybackState == NAudio.Wave.PlaybackState.Playing;
        if (!playing)
        {
            // 停播即停畫面兼唔轉 preset；15 秒只計播放時間，
            // 唔好一恢復播放就即刻轉走
            _visualPresetAt = DateTime.Now;
            return;
        }
        if ((DateTime.Now - _visualPresetAt).TotalSeconds >= 15)
            VisualiserNext_Click(this, new RoutedEventArgs());
        _visualPhase += 0.045;
        DrawVisualiser();
    }

    private void DrawVisualiser()
    {
        double w = VisualiserCanvas.ActualWidth;
        double h = VisualiserCanvas.ActualHeight;
        if (w < 50 || h < 50) return;
        VisualiserCanvas.Children.Clear();
        float[] bands = AudioTap.Bands;
        double level = Math.Clamp(AudioTap.Level * 2.2, 0, 1);
        double cx = w / 2, cy = h / 2;
        var colors = new[]
        {
            Color.FromRgb(0x7F, 0xB3, 0xE8), Color.FromRgb(0xC8, 0x5A, 0x32),
            Color.FromRgb(0x8F, 0xC8, 0x9A), Color.FromRgb(0xE8, 0xD8, 0x8F),
        };
        Brush BrushAt(int i, double opacity)
        {
            var c = colors[Math.Abs(i) % colors.Length];
            return new SolidColorBrush(Color.FromArgb(
                (byte)(Math.Clamp(opacity, 0, 1) * 255), c.R, c.G, c.B));
        }
        switch (_visualPreset)
        {
            case 0: // 隧道：同心方框向前推進，空心感
                for (int i = 0; i < 18; i++)
                {
                    double t = ((i / 18.0) + _visualPhase * 0.12) % 1.0;
                    double size = 20 + t * Math.Min(w, h) * (0.55 + level * 0.35);
                    var rect = new Rectangle
                    {
                        Width = size, Height = size * 0.72,
                        Stroke = BrushAt(i, 0.15 + t * 0.75),
                        StrokeThickness = 1.6,
                        Fill = Brushes.Transparent,
                    };
                    Canvas.SetLeft(rect, cx - size / 2);
                    Canvas.SetTop(rect, cy - size * 0.36);
                    VisualiserCanvas.Children.Add(rect);
                }
                break;
            case 1: // 星塵
                var rng = new Random(42);
                for (int i = 0; i < 140; i++)
                {
                    double angle = rng.NextDouble() * Math.PI * 2;
                    double dist = ((rng.NextDouble() + _visualPhase * 0.08) % 1.0)
                        * Math.Min(w, h) * 0.55;
                    double x = cx + Math.Cos(angle) * dist * 1.4;
                    double y = cy + Math.Sin(angle) * dist;
                    double s = 1 + dist / 90.0 + level * 2;
                    var dot = new Ellipse
                    {
                        Width = s, Height = s,
                        Fill = BrushAt(i, 0.35 + level * 0.6),
                    };
                    Canvas.SetLeft(dot, x);
                    Canvas.SetTop(dot, y);
                    VisualiserCanvas.Children.Add(dot);
                }
                break;
            case 2: // 光環
                for (int i = 0; i < 10; i++)
                {
                    double band = bands[Math.Min(bands.Length - 1, i * 3)];
                    double size = 40 + i * 34 + band * 260 + level * 40;
                    var ring = new Ellipse
                    {
                        Width = size, Height = size,
                        Stroke = BrushAt(i, 0.75 - i * 0.06),
                        StrokeThickness = 2,
                        Fill = Brushes.Transparent,
                    };
                    Canvas.SetLeft(ring, cx - size / 2);
                    Canvas.SetTop(ring, cy - size / 2);
                    VisualiserCanvas.Children.Add(ring);
                }
                break;
            case 3: // 波形
                var wave = new Polyline
                {
                    Stroke = BrushAt(0, 0.95),
                    StrokeThickness = 2,
                };
                for (int i = 0; i <= 96; i++)
                {
                    double x = w * i / 96.0;
                    double band = bands[Math.Min(bands.Length - 1, i / 3)];
                    double y = cy + Math.Sin(i * 0.32 + _visualPhase * 3)
                        * (18 + band * 300 + level * 50);
                    wave.Points.Add(new Point(x, y));
                }
                VisualiserCanvas.Children.Add(wave);
                break;
            case 4: // 螺旋
                var spiral = new Polyline
                {
                    Stroke = BrushAt(1, 0.9),
                    StrokeThickness = 1.8,
                };
                for (int i = 0; i <= 180; i++)
                {
                    double t = i / 180.0;
                    double angle = t * Math.PI * 7 + _visualPhase * 1.6;
                    double dist = t * Math.Min(w, h) * (0.42 + level * 0.18);
                    spiral.Points.Add(new Point(
                        cx + Math.Cos(angle) * dist * 1.35,
                        cy + Math.Sin(angle) * dist));
                }
                VisualiserCanvas.Children.Add(spiral);
                break;
            default: // 頻譜
                int bars = 32;
                double barW = w / bars;
                for (int i = 0; i < bars; i++)
                {
                    double band = Math.Clamp(bands[i] * 2.4, 0, 1);
                    double barH = 6 + band * (h - 40);
                    var bar = new Rectangle
                    {
                        Width = Math.Max(2, barW - 3), Height = barH,
                        Fill = BrushAt(i / 8, 0.9),
                    };
                    Canvas.SetLeft(bar, i * barW + 1.5);
                    Canvas.SetTop(bar, h - barH - 12);
                    VisualiserCanvas.Children.Add(bar);
                }
                break;
        }
    }
}
