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
        RefreshOverhaulBackground();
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
    private Point _dragStart;
    private Track? _dragTrack;
    private DragInsertAdorner? _dragAdorner;
    private int _dragInsertIndex = -1;

    // 拖動視覺（跟舊版）：插入橫線 + 疊層幽靈（多選疊起+首數）。
    // 舊原生版拖動乜都唔顯示，放低先知去邊。
    private sealed class DragInsertAdorner : Adorner
    {
        public double LineY = -1;
        public Point GhostPos;
        public int GhostCount;
        public string GhostTitle = "";

        public DragInsertAdorner(UIElement adorned) : base(adorned)
        {
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = AdornedElement.RenderSize.Width;
            if (LineY >= 0)
            {
                var pen = new Pen(new SolidColorBrush(
                    Color.FromRgb(0xC8, 0x5A, 0x32)), 2.5);
                pen.Freeze();
                dc.DrawLine(pen, new Point(24, LineY), new Point(w - 24, LineY));
            }
            // 疊層：最多畫 3 層錯開嘅圓角方塊 + 首數徽章
            int layers = Math.Min(3, Math.Max(1, GhostCount));
            for (int i = layers - 1; i >= 0; i--)
            {
                var rect = new Rect(
                    GhostPos.X + 14 + i * 4, GhostPos.Y + 14 + i * 4,
                    220, 38);
                var bg = new SolidColorBrush(Color.FromArgb(
                    (byte)(i == 0 ? 235 : 150), 0x2A, 0x2A, 0x30));
                bg.Freeze();
                dc.DrawRoundedRectangle(bg, null, rect, 8, 8);
                if (i == 0 && GhostTitle.Length > 0)
                {
                    var text = new FormattedText(
                        GhostCount > 1
                            ? $"{GhostTitle} 等 {GhostCount} 首"
                            : GhostTitle,
                        System.Globalization.CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight,
                        new Typeface("Microsoft JhengHei UI"),
                        13, Brushes.White, 1.0)
                    {
                        MaxTextWidth = 200,
                        MaxLineCount = 1,
                        Trimming = TextTrimming.CharacterEllipsis,
                    };
                    dc.DrawText(text, new Point(rect.X + 12, rect.Y + 10));
                }
            }
        }
    }

    private void ShowDragAdorner(DragEventArgs e, List<Track> moving)
    {
        var layer = AdornerLayer.GetAdornerLayer(TrackList);
        if (layer == null) return;
        if (_dragAdorner == null)
        {
            _dragAdorner = new DragInsertAdorner(TrackList);
            layer.Add(_dragAdorner);
        }
        var sv = FindScrollViewer(TrackList);
        double offset = sv?.VerticalOffset ?? 0;
        // 行高 = Grid 42 + 底邊框 1 = 43；用 42 計插入位
        // 捲到千行會累積差成廿幾行，插入線同放低位唔對。
        const double rowH = 43;
        Point pos = e.GetPosition(TrackList);
        int idx = (int)Math.Clamp(
            Math.Round((pos.Y + offset) / rowH), 0, _visible.Count);
        _dragInsertIndex = idx;
        _dragAdorner.LineY = idx * rowH - offset;
        _dragAdorner.GhostPos = pos;
        _dragAdorner.GhostCount = moving.Count;
        _dragAdorner.GhostTitle = moving.Count > 0 ? moving[0].Title : "";
        _dragAdorner.InvalidateVisual();
        // 邊緣自動捲動：停喺頂/底 40px 內持續捲（跟舊版）
        if (sv != null && sv.ScrollableHeight > 0)
        {
            double viewH = TrackList.ActualHeight;
            if (pos.Y < 40)
                sv.ScrollToVerticalOffset(Math.Max(0, offset - 16));
            else if (pos.Y > viewH - 40)
                sv.ScrollToVerticalOffset(
                    Math.Min(sv.ScrollableHeight, offset + 16));
        }
    }

    private void HideDragAdorner()
    {
        if (_dragAdorner == null) return;
        AdornerLayer.GetAdornerLayer(TrackList)?.Remove(_dragAdorner);
        _dragAdorner = null;
        _dragInsertIndex = -1;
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
        => HideDragAdorner();

    private void TrackList_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(List<Track>)) is not List<Track> moving
            || moving.Count == 0)
            return;
        // 插入位跟插入線（_dragInsertIndex，行與行之間）；
        // 冇線（例如鍵盤拖放）先退回目標行邏輯。
        var movingSet = new HashSet<Track>(moving);
        var rest = _visible.Where(t => !movingSet.Contains(t)).ToList();
        int insertAt;
        if (_dragInsertIndex >= 0)
        {
            int beforeMoving = _visible
                .Take(Math.Min(_dragInsertIndex, _visible.Count))
                .Count(t => movingSet.Contains(t));
            insertAt = Math.Clamp(
                _dragInsertIndex - beforeMoving, 0, rest.Count);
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
        if (!_visualiserVisible || _uiVersion != 2)
        {
            _visualTimer?.Stop();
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
