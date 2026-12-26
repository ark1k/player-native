using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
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
    private int _visualPreset;
    private DispatcherTimer? _visualTimer;
    private double _visualPhase;
    private DateTime _visualPresetAt = DateTime.Now;
    private static readonly string[] VisualPresets =
        { "隧道", "星塵", "光環", "波形", "螺旋", "頻譜" };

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
        FontFamily = new FontFamily(_uiVersion == 2
            ? "Tahoma, Microsoft JhengHei UI"
            : "Microsoft JhengHei UI, Segoe UI");
        if (_uiVersion == 2) ApplyXpPalette();
        VisualiserButton.Visibility = _uiVersion == 2
            ? Visibility.Visible : Visibility.Collapsed;
        if (_uiVersion != 2) SetVisualiserVisible(false);
        ApplyAlbumGrouping();
        ApplyTitleBarStyle();
        // ui_V2 底欄顯示目前歌曲：確保底欄同歌名區可見（舊版 XP
        // 底欄冇 show 歌），切換即同步一次。
        BottomBar.Visibility = Visibility.Visible;
        SyncNowPlayingPanel(animate: false);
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
        Set("AccentBrush", "#2E5CB8");
        Set("AccentTextBrush", "#1D4E9E");
        Set("OnAccentBrush", "#FFFFFF");
        Set("HoverBrush", "#C9D7F2");
        Set("SelectedBrush", "#B9CDF0");
        Set("PlayingRowBrush", "#C9D7F2");
        Set("InputBrush", "#FFFFFF");
        Set("TrackBrush", "#A8BCE0");
    }

    // ui_V1 全部歌曲專輯分組：CollectionView 按「歌手 – 專輯」分組，
    // 標題行大封面+專輯名+首數；播放清單/讚好/搜尋以外清單形式，
    // ui_V2 亦清單形式。
    private void ApplyAlbumGrouping()
    {
        var view = CollectionViewSource.GetDefaultView(TrackList.ItemsSource);
        if (view == null) return;
        view.GroupDescriptions.Clear();
        TrackList.GroupStyle.Clear();
        if (_uiVersion != 1 || _navOrder != null) { view.Refresh(); return; }
        view.GroupDescriptions.Add(
            new PropertyGroupDescription(nameof(Track.AlbumGroup)));
        var headerTemplate = new DataTemplate();
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty,
            new DynamicResourceExtension("SelectedBrush"));
        border.SetValue(Border.PaddingProperty, new Thickness(28, 18, 28, 14));
        border.SetValue(Border.BorderBrushProperty,
            new DynamicResourceExtension("BorderBrush"));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(0, 0, 0, 1));
        var grid = new FrameworkElementFactory(typeof(Grid));
        var col1 = new FrameworkElementFactory(typeof(ColumnDefinition));
        col1.SetValue(ColumnDefinition.WidthProperty, new GridLength(164));
        var col2 = new FrameworkElementFactory(typeof(ColumnDefinition));
        col2.SetValue(ColumnDefinition.WidthProperty,
            new GridLength(1, GridUnitType.Star));
        grid.AppendChild(col1);
        grid.AppendChild(col2);
        var coverBorder = new FrameworkElementFactory(typeof(Border));
        coverBorder.SetValue(Border.WidthProperty, 148.0);
        coverBorder.SetValue(Border.HeightProperty, 148.0);
        coverBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        coverBorder.SetValue(Border.BackgroundProperty,
            new DynamicResourceExtension("HoverBrush"));
        var cover = new FrameworkElementFactory(typeof(Image));
        cover.SetValue(Image.StretchProperty, Stretch.UniformToFill);
        cover.SetBinding(Image.SourceProperty, new Binding("Items[0].CoverThumb"));
        coverBorder.AppendChild(cover);
        var stack = new FrameworkElementFactory(typeof(StackPanel));
        stack.SetValue(Grid.ColumnProperty, 1);
        stack.SetValue(StackPanel.VerticalAlignmentProperty, VerticalAlignment.Center);
        var title = new FrameworkElementFactory(typeof(TextBlock));
        title.SetBinding(TextBlock.TextProperty, new Binding("Name"));
        title.SetValue(TextBlock.FontSizeProperty, 19.0);
        title.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        title.SetValue(TextBlock.ForegroundProperty,
            new DynamicResourceExtension("TextBrush"));
        var count = new FrameworkElementFactory(typeof(TextBlock));
        count.SetBinding(TextBlock.TextProperty,
            new Binding("ItemCount") { StringFormat = "{0} 首歌曲" });
        count.SetValue(TextBlock.FontSizeProperty, 12.0);
        count.SetValue(TextBlock.ForegroundProperty,
            new DynamicResourceExtension("MutedBrush"));
        stack.AppendChild(title);
        stack.AppendChild(count);
        grid.AppendChild(coverBorder);
        grid.AppendChild(stack);
        border.AppendChild(grid);
        headerTemplate.VisualTree = border;
        TrackList.GroupStyle.Add(new GroupStyle { HeaderTemplate = headerTemplate });
        view.Refresh();
    }

    // ---------- 拖動排序 ----------
    // 整行拖動（撳住移動超過門檻先開始，唔影響單擊選取/雙擊播放），
    // 多選一齊拖；放低即重排目前清單+音樂庫次序並存自己 order.txt
    // （舊 library.db 只讀，唔寫入）。搜尋中唔俾拖，免次序含糊。
    private Point _dragStart;
    private Track? _dragTrack;

    private void TrackList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(TrackList);
        _dragTrack = FindTrackFromSource(e.OriginalSource as DependencyObject);
    }

    private void TrackList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragTrack == null) return;
        if (!string.IsNullOrWhiteSpace(SearchBox.Text)) return;
        Point pos = e.GetPosition(TrackList);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        var selected = TrackList.SelectedItems.Cast<Track>().ToList();
        if (!selected.Contains(_dragTrack)) selected = new List<Track> { _dragTrack };
        DragDrop.DoDragDrop(TrackList, selected, DragDropEffects.Move);
        _dragTrack = null;
    }

    private void TrackList_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(List<Track>))
            ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void TrackList_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(List<Track>)) is not List<Track> moving
            || moving.Count == 0)
            return;
        Track? target = FindTrackFromSource(e.OriginalSource as DependencyObject);
        int targetIndex = target != null ? _visible.IndexOf(target) : _visible.Count;
        if (targetIndex < 0) targetIndex = _visible.Count;
        // 由目前清單抽走再插入目標位置（目標本身被拖就去尾）
        var movingSet = new HashSet<Track>(moving);
        var rest = _visible.Where(t => !movingSet.Contains(t)).ToList();
        int insertAt = target != null && !movingSet.Contains(target)
            ? rest.IndexOf(target) : rest.Count;
        rest.InsertRange(insertAt, moving);
        _visible = new System.Collections.ObjectModel.ObservableCollection<Track>(rest);
        TrackList.ItemsSource = _visible;
        for (int i = 0; i < _visible.Count; i++)
            _visible[i].IndexText = (i + 1).ToString();
        // 同步音樂庫/播放次序：被拖嘅歌喺 _all 入面跟新相對次序
        ReorderAllToMatchVisible();
        _queue = new List<Track>(_visible);
        SaveCustomOrder();
        ApplyAlbumGrouping();
        StatusText.Text = $"已重新排序（{moving.Count} 首）· 原生試用版 beta1.16";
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
    // projectM 路線：libprojectM 係原生 OpenGL 函式庫，WPF 嵌入要
    // 原生 DLL+OpenGL host+preset 包，今批先做音訊反應引擎（FFT 頻帶
    // 由 TapSampleProvider 供應）+ preset 輪換，介面同操作跟舊版：
    // 下一個 preset 掣、15 秒自動輪換、暫停/離開 ui_V2 即停、約 30fps。
    // 之後換 libprojectM 渲染唔使改操作方式。唔冒充已嵌入 projectM。
    private void VisualiserButton_Click(object sender, RoutedEventArgs e)
        => SetVisualiserVisible(!_visualiserVisible);

    private void VisualiserNext_Click(object sender, RoutedEventArgs e)
    {
        _visualPreset = (_visualPreset + 1) % VisualPresets.Length;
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
        if (!playing) return; // 暫停即停畫面，唔燒 CPU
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
