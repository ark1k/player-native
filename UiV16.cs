using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace MusicPlayerNative;

// 無邊框視窗、全螢幕播放（照舊版同視窗覆蓋層）、大封面、motion。
// Motion 效能（beta1.17）：動畫只用 transform/opacity（合成層），
// 唔動畫 width/margin 觸發逐幀排版；捲動用原生像素捲動，唔再
// 自訂逐幀捲動動畫重建；封面過渡等大圖解碼好先淡入。
public partial class MainWindow
{
    private bool _fullscreen;
    private Track? _largeCoverTrack;

    // ---------- 無邊框視窗 ----------
    private void InitFrameless()
    {
        StateChanged += (_, _) =>
        {
            MaxButton.Content = WindowState == WindowState.Maximized ? "❐" : "▢";
            RootGrid.Margin = WindowState == WindowState.Maximized
                ? new Thickness(7) : new Thickness(0);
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
            TitleBar.Background = new LinearGradientBrush(
                Color.FromRgb(0x3A, 0x6E, 0xC8), Color.FromRgb(0x1D, 0x4E, 0x9E),
                new Point(0, 0), new Point(0, 1));
            TitleBarText.Foreground = Brushes.White;
            TitleBarSubText.Foreground = new SolidColorBrush(
                Color.FromRgb(0xC9, 0xD7, 0xF2));
            TitleDot.Fill = Brushes.White;
            foreach (var b in new[] { MinButton, MaxButton, CloseButton, SidebarToggleButton })
                b.Foreground = Brushes.White;
        }
        else
        {
            TitleBar.SetResourceReference(Border.BackgroundProperty, "SideBrush");
            TitleBarText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            TitleBarSubText.SetResourceReference(TextBlock.ForegroundProperty, "FaintBrush");
            TitleDot.SetResourceReference(
                System.Windows.Shapes.Shape.FillProperty, "AccentBrush");
            foreach (var b in new[] { MinButton, MaxButton, CloseButton, SidebarToggleButton })
                b.SetResourceReference(Control.ForegroundProperty, "SubBrush");
        }
    }

    // ---------- 全螢幕（舊版：同視窗覆蓋層，底欄保留） ----------
    private void FullscreenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_fullscreen) SetFullscreen(false);
        else OpenFullscreen(_fsPane);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _fullscreen)
        {
            SetFullscreen(false);
            e.Handled = true;
        }
    }

    private void OpenFullscreen(string pane)
    {
        SetFsPane(pane);
        if (!_fullscreen) SetFullscreen(true);
        else RefreshQueuePanel(scrollToCurrent: pane == "queue");
    }

    private void SetFullscreen(bool on)
    {
        if (_fullscreen == on) return;
        _fullscreen = on;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        if (on)
        {
            FsLyricsList.ItemsSource = _lyricLines;
            FsQueueList.ItemsSource = _queueItems;
            SyncNowPlayingPanel(animate: false);
            if (_current != null && _lyricsPendingTrack == _current)
                _ = LoadLyricsAsync(_current);
            else
                UpdateActiveLyric(force: true);
            FullscreenPanel.Visibility = Visibility.Visible;
            // 由下升上嚟（舊版入場），transform+opacity，唔觸發排版
            double from = Math.Max(120, ActualHeight * 0.35);
            FullscreenShift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(380))
                { EasingFunction = ease });
            FullscreenPanel.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300))
                { EasingFunction = ease });
            if (_fsPane == "queue") RefreshQueuePanel(scrollToCurrent: true);
        }
        else
        {
            double to = Math.Max(120, ActualHeight * 0.35);
            var slide = new DoubleAnimation(0, to, TimeSpan.FromMilliseconds(320))
            { EasingFunction = ease };
            slide.Completed += (_, _) =>
            {
                if (!_fullscreen)
                    FullscreenPanel.Visibility = Visibility.Collapsed;
            };
            FullscreenShift.BeginAnimation(TranslateTransform.YProperty, slide);
            FullscreenPanel.BeginAnimation(OpacityProperty,
                new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(260))
                { EasingFunction = ease });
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
    private void SyncNowPlayingPanel(bool animate = true)
    {
        string title = _current?.Title ?? "未播放";
        string sub = _current?.Subtitle ?? "";
        PanelTitleText.Text = title;
        PanelArtistText.Text = sub;
        FsTitleText.Text = title;
        FsArtistText.Text = sub;
        FsLyricsTitleText.Text = title;
        FsLyricsArtistText.Text = sub;
        FsQueueTitleText.Text = title;
        if (_current != null && _largeCoverTrack != _current)
            _ = LoadLargeCoverAsync(_current);
        if (animate && _current != null)
        {
            // 只淡入文字；封面等大圖解碼好先淡入，唔喺過渡期間解碼
            FadeSlideIn(PanelTitleText, fromY: 6);
            FadeSlideIn(NowTitleText, fromY: 4);
            if (_fullscreen) FadeSlideIn(FsTitleText, fromY: 8);
        }
        UpdateFormatPill();
    }

    // 大封面：原來源解碼 860px（全螢幕 430 顯示嘅 2 倍），
    // 面板 248 同全螢幕共用，唔放大清單縮圖。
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
                    var img = TryDecodeCover(bytes, 860);
                    if (img != null) return img;
                }
                string? gk = CoverGroupKey(track);
                if (gk != null)
                    foreach (var donor in CoverDonors(gk, track).Take(4))
                        foreach (var (_, bytes) in CoverCandidates(donor))
                        {
                            var img = TryDecodeCover(bytes, 860);
                            if (img != null) return img;
                        }
                return null;
            });
        }
        catch { bmp = null; }
        if (bmp != null && _current == track)
        {
            PanelCoverImage.Source = bmp;
            FsBgImage.Source = bmp;
            FsCoverImage.Source = bmp;
            FsLyricsCoverImage.Source = bmp;
            FsQueueCoverImage.Source = bmp;
            FadeSlideIn(PanelCoverImage, fromY: 0, ms: 240);
            if (_fullscreen) FadeSlideIn(FsCoverImage, fromY: 0, ms: 240);
        }
    }

    // ---------- Motion：transform/opacity only ----------
    private static void FadeSlideIn(FrameworkElement el, double fromY = 8,
        double ms = 260, double fromX = 0)
    {
        if (el.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            el.RenderTransform = tt;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(ms);
        el.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        if (fromY != 0)
            tt.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(fromY, 0, dur) { EasingFunction = ease });
        if (fromX != 0)
            tt.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(fromX, 0, dur) { EasingFunction = ease });
    }

    private void InitMotion()
    {
        // 捲動用原生像素捲動（VirtualizingPanel ScrollUnit=Pixel），
        // 唔再自訂逐幀捲動動畫——舊版每格滾輪開 timer 逐幀改
        // offset 觸發虛擬清單重排，係成個程式 lag 來源之一。
    }
}
