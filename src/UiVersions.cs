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
    // preset 名同參數喺 VisualiserPresets.cs（自己寫嘅回饋
    // 扭曲引擎，10 款）；呢度淨係拎名顯示。
    private static string[] VisualPresets =>
        VisPresets.Select(p => p.Name).ToArray();
    // 開頭一款都隨機，之後每次轉都隨機兼唔重複目前嗰款
    private int _visualPreset = Random.Shared.Next(VisualPresets.Length);
    private DispatcherTimer? _visualTimer;
    private double _visualPhase;
    private DateTime _visualPresetAt = DateTime.Now;

    private bool _windowMouseHooksAttached;

    private void InitUiVersions()
    {
        if (!_windowMouseHooksAttached)
        {
            _windowMouseHooksAttached = true;
            // 撳住已選行拖出清單外放手：清單收唔到 MouseUp，
            // _pendingCollapse 殘留會喺下次撳嗰陣誤收縮選取。
            // 視窗層放手/capture 遺失一律清走待定狀態。
            PreviewMouseLeftButtonUp += (_, _) =>
            {
                if (!_trackDragging)
                {
                    _pendingCollapse = null;
                    _pendingCtrlToggle = false;
                }
            };
            LostMouseCapture += (_, _) =>
            {
                _pendingCollapse = null;
                _pendingCtrlToggle = false;
            };
        }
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
    // (_dragInsertRest) 為準，幾何照舊版 rowDragApply：空位淨佔
    // 頂卡一行 + 疊層露出高度（每層 26px，最多 3 層），唔佔成批
    // 高度——佔成批嘅話 2 首空位 110px、疊卡只高 81px，插入線
    // 同卡必然錯位兼遮住下面行（2026-12-27 截圖）。其他行滑上
    // 補位、落點後淨讓開空位高度，插入線貼空位頂邊，放低就
    // 插入嗰個空位，線同落點永遠一致。落點判定用頂卡中心對
    // 壓縮佈局剩低行中心（舊版 remainCenters），拖上拖下對稱。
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
    private double _dragGapH = 55;
    private bool _dragCacheExpanded;
    private bool _dragJustBegan;
    private Point _dragBeginPos;
    private double _dragBeginOffset;
    private double _dragSrcTopContent;
    private double _dragLastTickOffset = double.NaN;
    // 容器回收安全（同 AlbumDrag）：記低容器而家代表邊首歌，
    // 回收去第二首即刻重套，唔殘留舊讓位/隱形造成重疊。
    private readonly Dictionary<ListBoxItem, (Track Track, double Shift)>
        _dragShifted = new();
    private readonly HashSet<ListBoxItem> _dragHidden = new();
    // 多選：撳落已選行唔即時收縮成一首（WPF 預設行為，拖多選
    // 一撳就變一首）；放手冇拖先收縮/Ctrl 取消選取，照 Explorer。
    private Track? _pendingCollapse;
    private bool _pendingCtrlToggle;
    private Track? _selectionAnchor;
    // 錨點係一段範圍唔係一首：撳專輯標題 select 成張專輯之後，
    // 錨點=專輯第一至最後一首，Shift 撳其他歌（上面定下面）都
    // 連埋成張專輯一齊選，唔會淨返第一首。單首錨點兩端同一首。
    private Track? _selectionAnchorEnd;
    // 手動拖動（唔用 OLE DoDragDrop）：OLE 拖動期間滾輪事件
    // 唔會送到清單，拉住首歌碌唔到 scroll；改 CaptureMouse
    // 手動拖（同專輯拖動一樣），滾輪照常入嚟捲動，Esc 取消、
    // 拖出清單放手取消。內部拖歌原本淨係放返入清單排序，
    // 冇拖去側欄/外部嘅目標，改手動唔會唔見功能。
    private bool _trackDragging;
    private bool _trackDragHooksAttached;
    // 雙擊播放唔喺第二下撳落嗰刻播：撳一下選歌、即刻再撳住
    // 拉嗰下會俾系統當雙擊，未拉完就播咗嗰個位置嘅歌（有時
    // 拉完先發現播錯）。改記低雙擊候選，放手嗰陣確認冇拖動、
    // 冇移位先播撳嗰首；一開始拖就取消候選。拖完短時間內
    // 嘅撳掣都唔當雙擊/封面播放，免放手嗰下誤觸。
    private Track? _dblClickCandidate;
    private Point _dblClickPos;
    private long _lastDragEndMs;

    private bool DragJustEnded =>
        _trackDragging || _albumDragging
        || (_lastDragEndMs > 0
            && Environment.TickCount64 - _lastDragEndMs < 600);

    private void NoteDragEnded()
    {
        _lastDragEndMs = Environment.TickCount64;
        _dblClickCandidate = null;
    }

    private sealed class DragInsertAdorner : Adorner
    {
        public double LineY = -1;
        public double LineLeft = -1; // -1 = 預設 24..闊-24
        public double LineRight = -1;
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
                double x0 = LineLeft >= 0 ? LineLeft : 24;
                double x1 = Math.Max(x0 + 40,
                    LineRight > x0 ? LineRight : w - 24);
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
        // 空位高度照舊版 slotH：一行 + 疊層露出（每層 26px）
        _dragGapH = _dragRowH + Math.Min(moving.Count - 1, 3) * 26;
        _dragBeginPos = _dragStart; // 撳落嗰刻，唔係過門檻後位置
        _dragBeginOffset = offset;
        // 空位一開始喺被拖歌曲原本位置：其他行唔使郁
        int first = _visible.IndexOf(moving[0]);
        // 頂卡中心基準用第一首被拖歌，撳邊首拖都唔跳位
        _dragSrcTopContent = Math.Max(0, first) * _dragRowH;
        int movingBeforeFirst = _visible.Take(Math.Max(0, first))
            .Count(t => _dragMovingSet.Contains(t));
        _dragInsertRest = Math.Clamp(first - movingBeforeFirst,
            0, Math.Max(0, _visible.Count - moving.Count));
        _dragLastPos = pos;
        _dragInside = true;
        _dragLineShown = double.NaN;
        _dragGhostInit = false;
        _dragLastTickOffset = double.NaN;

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
        // 虛擬化快取照舊版 virtExpandForRowDrag：舊版拖起嗰陣
        // 展開成個清單，下面嘅行先有得滑上嚟補位。原生清單
        // 快取淨半版，拖 25 首嗰陣批下面嘅歌未實現、冇容器
        // 可以褪上嚟，ghost 下面留一大段空白。拖動期間將快取
        // 擴到成批首數（封頂免揀幾百首一次實現晒卡死），
        // 放手還原半版。
        if (moving.Count > 1)
        {
            int cache = Math.Min(moving.Count + 10, 220);
            VirtualizingPanel.SetCacheLengthUnit(TrackList,
                VirtualizationCacheLengthUnit.Item);
            VirtualizingPanel.SetCacheLength(TrackList,
                new VirtualizationCacheLength(cache, cache));
            _dragCacheExpanded = true;
            TrackList.UpdateLayout();
        }
        UpdateDragTarget(pos);
        _dragJustBegan = true;
        ApplyDragShifts(animate: true);
        _dragJustBegan = false;
        _dragTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(16), DispatcherPriority.Render,
            (_, _) => DragTimer_Tick(), Dispatcher);
        _dragTimer.Start();
    }

    // 指標位置 -> 空位序號，照舊版：頂卡中心（跟指標位移+捲動量，
    // 唔用指標絕對位置，撳行邊個位拖都一樣）對壓縮佈局剩低行
    // 中心+半行觸發，即 insert = floor(中心內容座標 / 行高)。
    private void UpdateDragTarget(Point pos)
    {
        _dragLastPos = pos;
        var sv = FindScrollViewer(TrackList);
        double offset = sv?.VerticalOffset ?? 0;
        int restCount = Math.Max(0, _visible.Count - _dragMoving.Count);
        double centerContent = _dragSrcTopContent + _dragRowH / 2
            + (pos.Y - _dragBeginPos.Y) + (offset - _dragBeginOffset);
        _dragInsertRest = Math.Clamp(
            (int)Math.Floor((centerContent - 0.001) / _dragRowH),
            0, restCount);
    }

    // 插入線貼空位頂邊：空位前嘅剩低行佔 insertRest 行高。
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

    // 讓位/補位照舊版：剩低行滑去「抽走被拖批、喺落點插入
    // 空位高度」嘅壓縮佈局——落點前行滑上補位，落點後行淨
    // 讓開空位高度（唔係成批高度）。每幀重套（唔用 offset/
    // insert 快取跳過）：捲動後容器回收/新實現係非同步，快取
    // 跳過會留低未讓位行同空位重疊。新實現/回收容器即時落位，
    // 只有原本已正確讓位嘅行先動畫，唔由錯位置滑過嚟重疊。
    private void ApplyDragShifts(bool animate)
    {
        var sv = FindScrollViewer(TrackList);
        double offset = sv?.VerticalOffset ?? 0;
        var gen = TrackList.ItemContainerGenerator;
        int margin = _dragMoving.Count + 3;
        int from = Math.Max(0, (int)Math.Floor((offset - _dragItemsTop) / _dragRowH) - margin);
        int to = Math.Min(_visible.Count - 1,
            (int)Math.Ceiling((offset - _dragItemsTop + TrackList.ActualHeight) / _dragRowH) + margin);
        var movingIdx = new List<int>();
        for (int i = 0; i < _visible.Count && movingIdx.Count < _dragMoving.Count; i++)
            if (_dragMovingSet.Contains(_visible[i])) movingIdx.Add(i);
        for (int i = from; i <= to; i++)
        {
            if (gen.ContainerFromIndex(i) is not ListBoxItem item) continue;
            if (item.DataContext is not Track t || t != _visible[i]) continue;
            if (_dragMovingSet.Contains(t))
            {
                item.Opacity = 0;
                _dragHidden.Add(item);
                continue;
            }
            item.Opacity = 1;
            _dragHidden.Remove(item);
            int movingBefore = movingIdx.Count(m => m < i);
            int restIndex = i - movingBefore;
            double shift = (restIndex >= _dragInsertRest ? _dragGapH : 0)
                - movingBefore * _dragRowH;
            bool continuing = _dragShifted.TryGetValue(item, out var cur)
                && cur.Track == t;
            if (continuing && Math.Abs(cur.Shift - shift) < 0.5) continue;
            _dragShifted[item] = (t, shift);
            if (item.RenderTransform is not TranslateTransform tt)
            {
                tt = new TranslateTransform();
                item.RenderTransform = tt;
            }
            // 啱啱拖起嗰下新實現嘅下面行由原位滑上嚟補位
            // （舊版 transition）；之後捲動新入快取嘅先即時落位。
            if (animate && (continuing || _dragJustBegan) && Motion.Enabled
                && Math.Abs(tt.Y - shift) > 0.5)
            {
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
        foreach (var item in _dragShifted.Keys.ToList())
        {
            if (item.DataContext is not Track t || _dragShifted[item].Track != t)
            {
                if (item.RenderTransform is TranslateTransform tt)
                    tt.BeginAnimation(TranslateTransform.YProperty, null);
                item.RenderTransform = null;
                item.Opacity = 1;
                _dragShifted.Remove(item);
                _dragHidden.Remove(item);
            }
        }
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
            }
        }
        // 每幀重計落點：拉住首歌碌滾輪捲動嗰陣指標冇郁，
        // 淨靠滑鼠移動更新嘅話插入線/空位會停喺舊位置，
        // 放手就落錯位。捲動量已計入 UpdateDragTarget。
        if (_trackDragging) UpdateDragTarget(_dragLastPos);
        ApplyDragShifts(animate: false);
        // 插入線平滑跟隨空位；捲動嗰陣即時貼住（跟內容一齊郁），
        // 唔平滑追趕造成線離開空位同行重疊。
        double curOffset = sv?.VerticalOffset ?? 0;
        bool scrolled = !double.IsNaN(_dragLastTickOffset)
            && Math.Abs(curOffset - _dragLastTickOffset) > 0.5;
        _dragLastTickOffset = curOffset;
        double lineTarget = DragLineTargetY();
        _dragLineShown = double.IsNaN(_dragLineShown) || scrolled
            ? lineTarget
            : _dragLineShown + (lineTarget - _dragLineShown)
                * Motion.FrameLerp(0.5);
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

    private void HideDragAdorner()
    {
        _dragTimer?.Stop();
        if (_dragCacheExpanded)
        {
            _dragCacheExpanded = false;
            VirtualizingPanel.SetCacheLengthUnit(TrackList,
                VirtualizationCacheLengthUnit.Page);
            VirtualizingPanel.SetCacheLength(TrackList,
                new VirtualizationCacheLength(0.5, 0.5));
        }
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
            item.Opacity = 1;
        }
        _dragShifted.Clear();
        foreach (var item in _dragHidden) item.Opacity = 1;
        _dragHidden.Clear();
        _dragInsertRest = -1;
        _dragMoving = new List<Track>();
        _dragMovingSet = new HashSet<Track>();
    }

    private bool _suppressSelectionSync;
    private HashSet<Track> _lastMultiSelected = new();

    private void TrackList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressSelectionSync) SyncMultiSelectedVisual();
    }

    // 批次改選取：逐首 Add 會逐次觸發 SelectionChanged 同步
    // （O(選取 x 音樂庫)）；抑制住加晒先同步一次。
    internal void BatchSelectTracks(IEnumerable<Track> tracks,
        bool clearFirst = true)
    {
        _suppressSelectionSync = true;
        try
        {
            if (clearFirst) TrackList.SelectedItems.Clear();
            var already = new HashSet<Track>(
                TrackList.SelectedItems.Cast<Track>());
            // 淨加目前可見清單入面嘅歌：stale 區塊/已移除歌
            // 唔喺 ItemsSource 入面，硬加 SelectedItems 會出事，
            // 同名另一首仲喺度嗰陣唔可以靠名認返。
            var visible = new HashSet<Track>(_visible);
            foreach (var t in tracks)
                if (visible.Contains(t) && already.Add(t))
                    TrackList.SelectedItems.Add(t);
        }
        finally { _suppressSelectionSync = false; }
        SyncMultiSelectedVisual();
    }

    // 專輯分組行多選底色跟 TrackList 選取集合同步（兩檢視共用）。
    // 淨更新變咗嗰啲（之前選中而家冇、而家選中），唔掃成個
    // _all：搜尋過濾走嘅已選歌取消選取後底色都清得走。
    internal void SyncMultiSelectedVisual()
    {
        var sel = new HashSet<Track>(TrackList.SelectedItems.Cast<Track>());
        foreach (var t in _lastMultiSelected)
            if (!sel.Contains(t)) t.IsMultiSelected = false;
        foreach (var t in sel) t.IsMultiSelected = true;
        _lastMultiSelected = sel;
    }

    private void SetSelectionAnchor(Track? first, Track? last = null)
    {
        _selectionAnchor = first;
        _selectionAnchorEnd = last ?? first;
    }

    // Shift 範圍選：由錨點段（單首或成張專輯）連到目標段
    // （單首或另一張專輯）之間全部歌。錨點唔郁，再 Shift 撳
    // 近啲可以縮返個延伸範圍，專輯本身照留。additive=
    // Ctrl+Shift，保留範圍以外原本已選嘅歌。
    private bool TrySelectShiftRange(Track targetFirst,
        Track targetLast, bool additive)
    {
        if (_selectionAnchor == null && _selectionAnchorEnd == null)
            return false;
        int a1 = _selectionAnchor != null
            ? _visible.IndexOf(_selectionAnchor) : -1;
        int a2 = _selectionAnchorEnd != null
            ? _visible.IndexOf(_selectionAnchorEnd) : -1;
        int b1 = _visible.IndexOf(targetFirst);
        int b2 = _visible.IndexOf(targetLast);
        if (b1 < 0 || b2 < 0 || (a1 < 0 && a2 < 0)) return false;
        if (a1 < 0) a1 = a2;
        if (a2 < 0) a2 = a1;
        int lo = Math.Min(Math.Min(a1, a2), Math.Min(b1, b2));
        int hi = Math.Max(Math.Max(a1, a2), Math.Max(b1, b2));
        BatchSelectTracks(
            _visible.Skip(lo).Take(hi - lo + 1),
            clearFirst: !additive);
        return true;
    }

    // 撳空白位取消選取（舊版行為加返）：撳主列表空白位（清單底、
    // 專輯組之間、封面旁/曲目下空白）清走單選同多選，Shift 錨點
    // 一齊清。只取消選取——播緊嗰首嘅目前高亮（IsCurrent/
    // IsPlayingNow）唔郁，照舊亮住。撳歌行/專輯標題/封面/任何掣/
    // 捲軸唔當空白；右鍵唔觸發（只掛左鍵）；拖動排序/拖專輯完
    // 嗰下放手唔觸發（放手先判定，郁過拖動門檻就唔清）。
    private bool _pendingBlankClear;
    private Point _pendingBlankClearPos;

    private static bool IsBlankListArea(DependencyObject? src,
        DependencyObject list, bool albumView)
    {
        if (src == null) return false;
        // 專輯檢視：標題/歌手文字、封面圖本身係專輯標題區，唔係空白
        if (albumView && src is TextBlock or Image
            or System.Windows.Shapes.Path)
            return false;
        for (DependencyObject? cur = src; cur != null && cur != list;
             cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is Button
                or System.Windows.Controls.Primitives.ScrollBar)
                return false;
            // 專輯標題區（連文字右邊空白）唔係空白：撳標題
            // select 成張專輯，唔好放手俾空白清除清走。
            if (cur is FrameworkElement tagFe
                && tagFe.Tag as string == "albumHeader")
                return false;
            // 清單檢視：行入面（連左右 padding）唔係空白
            if (!albumView && cur is ListBoxItem) return false;
            // 專輯檢視：曲目行入面唔係空白（行 DataContext 係 Track）
            if (albumView && cur is FrameworkElement fe
                && fe.DataContext is Track)
                return false;
        }
        return true;
    }

    private void NoteBlankPress(DependencyObject? src, ListBox list,
        bool albumView, Point pos)
    {
        _pendingBlankClear = IsBlankListArea(src, list, albumView);
        _pendingBlankClearPos = pos;
    }

    private void CompleteBlankPress(Point pos, bool dragged)
    {
        bool clear = _pendingBlankClear && !dragged
            && Math.Abs(pos.X - _pendingBlankClearPos.X)
                < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(pos.Y - _pendingBlankClearPos.Y)
                < SystemParameters.MinimumVerticalDragDistance;
        _pendingBlankClear = false;
        if (!clear) return;
        SetSelectionAnchor(null);
        if (TrackList.SelectedItems.Count > 0)
            TrackList.SelectedItems.Clear();
        SyncMultiSelectedVisual();
    }

    private void TrackList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(TrackList);
        NoteBlankPress(e.OriginalSource as DependencyObject,
            TrackList, albumView: false, _dragStart);
        // 撳喺掣上面（心心/封面播放）唔起拖：清走 _dragTrack，
        // 唔好撳住掣拖出嚟變拖歌排序。
        _dragTrack = FindAncestorButton(
                e.OriginalSource as DependencyObject) != null
            ? null
            : FindTrackFromSource(e.OriginalSource as DependencyObject);
        _pendingCollapse = null;
        _pendingCtrlToggle = false;
        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;
        // 雙擊只記候選、唔即刻播：呢下撳住跟住拉走就係拖動，
        // 唔係想播歌。放手確認冇拖先播（見 PreviewMouseLeftButtonUp）。
        // 拖完即刻再撳嗰下唔當雙擊，免放手誤觸播嗰個位置嘅歌。
        _dblClickCandidate =
            e.ClickCount >= 2 && _dragTrack != null && !ctrl && !shift
            && !DragJustEnded
            && FindAncestorButton(e.OriginalSource as DependencyObject) == null
                ? _dragTrack : null;
        _dblClickPos = _dragStart;
        if (_dragTrack == null || e.ClickCount > 1) return;
        if (FindAncestorButton(e.OriginalSource as DependencyObject) != null)
            return;
        // Shift 連選自己計，唔交俾 WPF：WPF 錨點唔識「成張
        // 專輯」呢段，撳專輯 select 完嚟清單 Shift 撳其他歌
        // 會清走專輯其餘歌。計完唔郁錨點，照可以撳住拉成批。
        if (shift && TrySelectShiftRange(_dragTrack, _dragTrack, ctrl))
        {
            TrackList.Focus();
            e.Handled = true;
            return;
        }
        if (!shift) SetSelectionAnchor(_dragTrack);
        // 已多選撳落選中行：WPF 會即時收縮成一首，拖多選變拖一首。
        // 延遲到放手：拖得郁就成批拖，冇拖先收縮（Ctrl 就取消選取）。
        if (TrackList.SelectedItems.Count > 1
            && TrackList.SelectedItems.Contains(_dragTrack)
            && !shift)
        {
            _pendingCollapse = _dragTrack;
            _pendingCtrlToggle = ctrl;
            TrackList.Focus();
            e.Handled = true;
        }
    }

    private void TrackList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // 拖動放手：落點排序（拖出清單就取消），唔當撳掣，
        // 唔播嗰個位置嘅歌、唔清選取。
        if (_trackDragging)
        {
            FinishTrackDrag(drop: true);
            e.Handled = true;
            return;
        }
        CompleteBlankPress(e.GetPosition(TrackList), dragged: false);
        // 雙擊放手先播，播撳嗰首（唔用 SelectedItem，選取
        // 未跟上嗰陣會播錯隔籬嗰首）；移位大過門檻當拖動取消。
        if (_dblClickCandidate != null)
        {
            var cand = _dblClickCandidate;
            _dblClickCandidate = null;
            Point upPos = e.GetPosition(TrackList);
            if (!DragJustEnded
                && Math.Abs(upPos.X - _dblClickPos.X) < 12
                && Math.Abs(upPos.Y - _dblClickPos.Y) < 12
                && FindTrackFromSource(
                    e.OriginalSource as DependencyObject) == cand)
            {
                PlayFromVisible(cand);
                e.Handled = true;
                return;
            }
        }
        if (_pendingCollapse == null) return;
        var t = _pendingCollapse;
        bool ctrlToggle = _pendingCtrlToggle;
        _pendingCollapse = null;
        _pendingCtrlToggle = false;
        if (ctrlToggle)
        {
            TrackList.SelectedItems.Remove(t);
        }
        else
        {
            TrackList.SelectedItems.Clear();
            TrackList.SelectedItem = t;
        }
        e.Handled = true;
    }

    private void TrackList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        Point pos = e.GetPosition(TrackList);
        // 拖動進行中：手動 capture，指標出清單都收到移動/放手；
        // 滾輪事件照常入嚟（UiV19 SmoothWheel_Handler 拖動時
        // 即時捲動），落點由 timer 每幀跟捲動量重計。
        if (_trackDragging)
        {
            _dragInside = pos.X >= 0 && pos.Y >= 0
                && pos.X <= TrackList.ActualWidth
                && pos.Y <= TrackList.ActualHeight;
            UpdateDragTarget(pos);
            ApplyDragShifts(animate: true);
            return;
        }
        if (e.LeftButton != MouseButtonState.Pressed || _dragTrack == null) return;
        if (FindAncestorButton(e.OriginalSource as DependencyObject) != null)
            return; // 封面播放掣／心心唔觸發拖動排序
        if (!string.IsNullOrWhiteSpace(SearchBox.Text)) return;
        // 排序方式開住嗰陣全部歌曲/專輯頁唔俾拖（同專輯拖動
        // 一樣）：拖完將排序後 _all 寫入 _sortBaseline 會洗走
        // 自訂次序。清單/讚好頁次序跟清單本身，照拖，嗰邊
        // ApplyTrackDrop 唔掂 _all/baseline。
        if (SortBox.SelectedIndex > 0
            && _navKind is not ("playlist" or "liked"))
        {
            StatusText.Text = "自訂順序先可以拖動歌曲排序";
            _dragTrack = null;
            return;
        }
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _pendingCollapse = null;
        _pendingCtrlToggle = false;
        var selected = TrackList.SelectedItems.Cast<Track>().ToList();
        if (!selected.Contains(_dragTrack)) selected = new List<Track> { _dragTrack };
        // 跟返清單次序（SelectedItems 次序唔保證），堆疊層先對
        selected = _visible.Where(selected.Contains).ToList();
        BeginTrackDrag(selected, pos);
    }

    private void BeginTrackDrag(List<Track> moving, Point pos)
    {
        // 一開始拖就取消雙擊候選：拉歌唔播歌。
        _dblClickCandidate = null;
        _pendingBlankClear = false;
        // 飛輪滑行未停就拖歌：舊平滑目標繼續推捲動會突然跳位，
        // 同專輯拖動一樣，開始拖即停喺而家位置。
        if (FindScrollViewer(TrackList) is { } dragSv)
            CancelSmoothScroll(dragSv);
        _trackDragging = true;
        TrackList.CaptureMouse();
        if (!_trackDragHooksAttached)
        {
            _trackDragHooksAttached = true;
            // Esc 取消拖動；capture 俾人搶走（彈窗/切視窗）都要
            // 清理幽靈/隱藏行/讓位，唔好留低半套狀態。
            PreviewKeyDown += (_, e) =>
            {
                if (_trackDragging && e.Key == Key.Escape)
                {
                    e.Handled = true;
                    FinishTrackDrag(drop: false);
                }
            };
            TrackList.LostMouseCapture += (_, _) =>
            {
                if (_trackDragging) FinishTrackDrag(drop: false);
            };
        }
        BeginDragVisual(moving, pos);
    }

    private void FinishTrackDrag(bool drop)
    {
        if (!_trackDragging) return;
        var moving = _dragMoving;
        int insertRest = _dragInsertRest;
        bool inside = _dragInside;
        _trackDragging = false;
        _dragTrack = null;
        NoteDragEnded();
        TrackList.ReleaseMouseCapture();
        HideDragAdorner();
        if (drop && inside && moving.Count > 0)
            ApplyTrackDrop(moving, insertRest);
    }

    private void TrackList_DragOver(object sender, DragEventArgs e)
    {
        // 外部檔案拖放由視窗 Preview 統一處理（FileDrop.cs），呢度
        // 唔好 set Effects=None 拒絕——舊版就係咁令拖檔去主清單
        // （最大面積）冇反應。內部拖歌排序照舊行下面邏輯。
        if (e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        // 內部拖歌已改手動 capture，唔經 OLE；其他 OLE 數據唔收。
        e.Effects = DragDropEffects.None;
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
        // 內部拖歌已改手動 capture（FinishTrackDrag），呢度淨係
        // 擋住外部 OLE 數據，檔案拖放由 FileDrop Preview 處理。
        if (e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Handled = true;
    }

    private void ApplyTrackDrop(List<Track> moving, int insertRest)
    {
        // 插入位即拖動空位（insertRest，抽走被拖歌後嘅序號），
        // 同插入線/讓位空位完全一致。
        var movingSet = new HashSet<Track>(moving);
        var rest = _visible.Where(t => !movingSet.Contains(t)).ToList();
        int insertAt = insertRest >= 0
            ? Math.Clamp(insertRest, 0, rest.Count)
            : rest.Count;
        rest.InsertRange(insertAt, moving);
        _visible = new System.Collections.ObjectModel.ObservableCollection<Track>(rest);
        TrackList.ItemsSource = _visible;
        for (int i = 0; i < _visible.Count; i++)
            _visible[i].IndexText = (i + 1).ToString();
        bool listView = _navKind is "playlist" or "liked";
        if (!listView)
        {
            // 同步音樂庫/播放次序：被拖嘅歌喺 _all 入面跟新相對次序
            ReorderAllToMatchVisible();
            // baseline 同步：唔同步嘅話之後 ApplySavedSortMode（加歌/
            // 切排序）會用舊 baseline 還原，拖好嘅次序彈返轉頭。
            // （排序開住嗰陣上面已擋拖，呢度 _all 係自訂次序。）
            _sortBaseline = new List<Track>(_all);
            SaveCustomOrder();
        }
        // 清單頁拖動要改清單本身次序並存檔；舊版淨改全域次序，
        // 重開入返清單次序唔變（拖咗等於冇拖）。清單/讚好拖動
        // 唔掂 _all/_sortBaseline/order.txt：排序開住嗰陣 _all
        // 係排序後次序，寫入 baseline 會洗走自訂次序。
        if (_navKind == "playlist")
        {
            var pl = CurrentPlaylist();
            if (pl.Id != null)
            {
                var merged = MergeVisibleOrder(pl.Paths,
                    _visible.Select(t => t.Path).ToList());
                pl.Paths.Clear();
                pl.Paths.AddRange(merged);
                _navOrder = new List<string>(pl.Paths);
                SaveNativePlaylists();
            }
        }
        else if (_navKind == "liked")
        {
            // 非可見讚好（不在庫/隱藏）保留原相對位置，唔好
            // 淨存可見嗰批拖一次就消失晒。
            _likedOrder = MergeVisibleOrder(_likedOrder,
                _visible.Select(t => t.Path).ToList());
            _navOrder = new List<string>(_likedOrder);
            SaveLikedFiles();
        }
        _queue = new List<Track>(_visible);
        SaveNativeLibrary();
        RefreshMainView();
        // 選取跟返被拖嘅歌：換 ItemsSource 會清走選取，唔還原
        // 嘅話之後撳掣/雙擊容易對住錯嘅歌。
        BatchSelectTracks(moving);
        StatusText.Text = $"已重新排序（{moving.Count} 首）";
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
        // 定格後次序存入定格檔（baseline 次序），order.txt 唔再寫。
        if (_libraryMigrated)
        {
            SaveFrozenLibraryInBackground();
            return;
        }
        try
        {
            string path = System.IO.Path.Combine(
                NativeDataDir, "order.txt");
            // 空庫刪走 order.txt：留低舊次序，之後重新加入
            // 同一批歌會俾舊次序復活排位。
            if (_all.Count == 0)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            Directory.CreateDirectory(NativeDataDir);
            // 存 baseline（自訂次序本體），唔存排序後 _all
            File.WriteAllLines(path,
                OrderedTracksForSnapshot().Select(t => t.Path));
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
    // 自己寫 preset（2026-12-27 試手）：唔嵌入 projectM/
    // Butterchurn、唔用佢哋嘅 preset 檔或原始碼，照同一原理
    // 自己寫回饋扭曲引擎（VisualiserPresets.cs）——上一幀
    // 扭曲衰減拖殘影＋頻帶波形疊加，出類似嘅流動圖案。
    // 音訊來源係 AudioTap 32 頻帶（冇原始 PCM，波形係頻帶
    // 插值，唔冒充真波形）。操作跟舊版：下一個掣隨機轉、
    // 播放滿 15 秒自動隨機轉（唔重複目前嗰款）、暫停唔畫
    // 唔轉、離開 ui_V2/效果頁即停 timer、約 30fps。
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
            ReleaseVisualiserBuffers();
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

    private void DrawVisualiser() => DrawVisualiserFrame();
}
