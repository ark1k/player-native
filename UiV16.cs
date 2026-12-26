using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MusicPlayerNative;

// beta1.16：無邊框視窗、全螢幕播放、右邊正在播放面板大封面、motion。
// 用戶講明 motion 加返先，lag 之後先再搵問題，唔預先刪效果。
public partial class MainWindow
{
    private bool _fullscreen;
    private WindowState _preFullscreenState = WindowState.Normal;
    private Track? _largeCoverTrack;

    // ---------- 無邊框視窗 ----------
    // WindowChrome 負責邊緣縮放、caption 拖動、雙擊最大化、Snap；
    // 自家標題列只加最小化/最大化/關閉掣。XP 版標題列換藍色漸變。
    private void InitFrameless()
    {
        StateChanged += (_, _) =>
        {
            MaxButton.Content = WindowState == WindowState.Maximized ? "❐" : "▢";
            // 最大化時 WindowChrome 會令內容超出螢幕邊，補返邊框厚度
            RootGrid.Margin = WindowState == WindowState.Maximized
                && !_fullscreen ? new Thickness(7) : new Thickness(0);
        };
    }

    private void MinButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void MaxButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void ApplyTitleBarStyle()
    {
        if (_uiVersion == 2)
        {
            // XP/WMP9：藍色漸變標題列、白字
            TitleBar.Background = new LinearGradientBrush(
                Color.FromRgb(0x3A, 0x6E, 0xC8), Color.FromRgb(0x1D, 0x4E, 0x9E),
                new Point(0, 0), new Point(0, 1));
            TitleBarText.Foreground = Brushes.White;
            TitleBarSubText.Foreground = new SolidColorBrush(
                Color.FromRgb(0xC9, 0xD7, 0xF2));
            TitleDot.Fill = Brushes.White;
            foreach (var b in new[] { MinButton, MaxButton, CloseButton })
                b.Foreground = Brushes.White;
        }
        else
        {
            TitleBar.SetResourceReference(Border.BackgroundProperty, "SideBrush");
            TitleBarText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            TitleBarSubText.SetResourceReference(TextBlock.ForegroundProperty, "FaintBrush");
            TitleDot.SetResourceReference(
                System.Windows.Shapes.Shape.FillProperty, "AccentBrush");
            foreach (var b in new[] { MinButton, MaxButton, CloseButton })
                b.SetResourceReference(Control.ForegroundProperty, "SubBrush");
        }
    }

    // ---------- 全螢幕 ----------
    private void FullscreenButton_Click(object sender, RoutedEventArgs e)
        => SetFullscreen(!_fullscreen);

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _fullscreen)
        {
            SetFullscreen(false);
            e.Handled = true;
        }
    }

    private void SetFullscreen(bool on)
    {
        if (_fullscreen == on) return;
        _fullscreen = on;
        if (on)
        {
            _preFullscreenState = WindowState;
            WindowState = WindowState.Maximized;
            RootGrid.Margin = new Thickness(0);
            FsLyricsList.ItemsSource = _lyricLines;
            SyncNowPlayingPanel(animate: false);
            if (_current != null && _lyricsPendingTrack == _current)
                _ = LoadLyricsAsync(_current);
            else
                UpdateActiveLyric(force: true);
            FullscreenPanel.Visibility = Visibility.Visible;
            FadeSlideIn(FullscreenPanel, fromY: 18);
        }
        else
        {
            FullscreenPanel.Visibility = Visibility.Collapsed;
            WindowState = _preFullscreenState;
            RootGrid.Margin = WindowState == WindowState.Maximized
                ? new Thickness(7) : new Thickness(0);
        }
    }

    private void FsSeekBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _seekDragging = true;
        _seekFraction = SeekFractionFromMouse(e, FsSeekBar);
        SetSeekVisual(_seekFraction);
        FsSeekBar.CaptureMouse();
        e.Handled = true;
    }

    // ---------- 正在播放面板 / 全螢幕同步 ----------
    // 切歌過渡：封面同歌名淡入上移，照舊版手感。
    private void SyncNowPlayingPanel(bool animate = true)
    {
        string title = _current?.Title ?? "未播放";
        string sub = _current?.Subtitle ?? "";
        PanelTitleText.Text = title;
        PanelArtistText.Text = sub;
        FsTitleText.Text = title;
        FsArtistText.Text = sub;
        if (_current?.CoverThumb != null)
        {
            if (PanelCoverImage.Source == null || _largeCoverTrack != _current)
                PanelCoverImage.Source = _current.CoverThumb;
            if (FsCoverImage.Source == null || _largeCoverTrack != _current)
                FsCoverImage.Source = _current.CoverThumb;
        }
        if (_current != null && _largeCoverTrack != _current)
            _ = LoadLargeCoverAsync(_current);
        if (animate && _current != null)
        {
            FadeSlideIn(PanelCoverImage, fromY: 10);
            FadeSlideIn(PanelTitleText, fromY: 6);
            if (_fullscreen)
            {
                FadeSlideIn(FsCoverImage, fromY: 14);
                FadeSlideIn(FsTitleText, fromY: 8);
            }
            FadeSlideIn(NowCoverImage, fromY: 4);
            FadeSlideIn(NowTitleText, fromY: 4);
        }
    }

    // 大封面：由原來源解碼 720px，唔用 68px 清單縮圖放大（會朦）。
    private async System.Threading.Tasks.Task LoadLargeCoverAsync(Track track)
    {
        _largeCoverTrack = track;
        BitmapImage? bmp = null;
        try
        {
            bmp = await System.Threading.Tasks.Task.Run(() =>
            {
                foreach (var (_, bytes) in CoverCandidates(track))
                {
                    try
                    {
                        var img = new BitmapImage();
                        img.BeginInit();
                        img.CacheOption = BitmapCacheOption.OnLoad;
                        img.DecodePixelWidth = 720;
                        img.StreamSource = new System.IO.MemoryStream(bytes);
                        img.EndInit();
                        img.Freeze();
                        if (img.PixelWidth > 0) return img;
                    }
                    catch { /* 試下一個來源 */ }
                }
                // 同專輯 donor 後備
                string? gk = CoverGroupKey(track);
                if (gk != null)
                    foreach (var donor in CoverDonors(gk, track))
                        foreach (var (_, bytes) in CoverCandidates(donor))
                        {
                            try
                            {
                                var img = new BitmapImage();
                                img.BeginInit();
                                img.CacheOption = BitmapCacheOption.OnLoad;
                                img.DecodePixelWidth = 720;
                                img.StreamSource = new System.IO.MemoryStream(bytes);
                                img.EndInit();
                                img.Freeze();
                                if (img.PixelWidth > 0) return img;
                            }
                            catch { }
                        }
                return null;
            });
        }
        catch { bmp = null; }
        if (bmp != null && _current == track)
        {
            PanelCoverImage.Source = bmp;
            FsCoverImage.Source = bmp;
        }
    }

    // ---------- Motion ----------
    private static void FadeSlideIn(FrameworkElement el, double fromY = 8,
        double ms = 260)
    {
        if (el.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            el.RenderTransform = tt;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        el.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1,
            TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(
            fromY, 0, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
    }

    // 面板開合：寬度補間 + 內容淡入，唔再硬跳。
    private readonly Dictionary<ColumnDefinition, DispatcherTimer> _colTimers = new();

    private void AnimateColumn(ColumnDefinition col, double target,
        FrameworkElement? content = null)
    {
        if (_colTimers.TryGetValue(col, out var old)) old.Stop();
        double from = col.ActualWidth;
        if (Math.Abs(from - target) < 1)
        {
            col.Width = new GridLength(target);
            return;
        }
        if (target > 0 && content != null) FadeSlideIn(content, fromY: 0, ms: 220);
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _colTimers[col] = timer;
        var start = DateTime.Now;
        timer.Tick += (_, _) =>
        {
            double t = Math.Min(1, (DateTime.Now - start).TotalMilliseconds / 240);
            double eased = 1 - Math.Pow(1 - t, 3);
            col.Width = new GridLength(from + (target - from) * eased);
            if (t >= 1) timer.Stop();
        };
        timer.Start();
    }

    // 平滑捲動：滾輪唔再一格跳，補間去目標偏移。
    private readonly Dictionary<ScrollViewer, (DispatcherTimer Timer, double Target)> _scrollAnims = new();

    private void SmoothWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not DependencyObject d) return;
        var sv = FindScrollViewer(d);
        if (sv == null) return;
        e.Handled = true;
        double currentTarget = _scrollAnims.TryGetValue(sv, out var a)
            ? a.Target : sv.VerticalOffset;
        double target = Math.Clamp(currentTarget - e.Delta * 0.9,
            0, sv.ScrollableHeight);
        if (_scrollAnims.TryGetValue(sv, out var old)) old.Timer.Stop();
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(16),
        };
        _scrollAnims[sv] = (timer, target);
        double from = sv.VerticalOffset;
        var start = DateTime.Now;
        timer.Tick += (_, _) =>
        {
            double t = Math.Min(1, (DateTime.Now - start).TotalMilliseconds / 200);
            double eased = 1 - Math.Pow(1 - t, 3);
            sv.ScrollToVerticalOffset(from + (target - from) * eased);
            if (t >= 1)
            {
                timer.Stop();
                _scrollAnims.Remove(sv);
            }
        };
        timer.Start();
    }

    private void InitMotion()
    {
        TrackList.PreviewMouseWheel += SmoothWheel;
        LyricsList.PreviewMouseWheel += SmoothWheel;
        QueueList.PreviewMouseWheel += SmoothWheel;
        FsLyricsList.PreviewMouseWheel += SmoothWheel;
    }
}
