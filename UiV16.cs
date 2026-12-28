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
    // 視窗圓角照舊版（12px），最大化時直角。
    // 黑邊根源（截圖四角嗰圈 #18181B 就係 BaseBrush）：WPF
    // WindowChrome 將 CornerRadius 直接當 CreateRoundRectRgn 嘅
    // 橢圓闊高（直徑）用，寫 12 實際視窗區域半徑得 6；內容
    // RootGrid Clip 半徑 12 剪得深過視窗區域，兩條弧之間露出
    // 視窗底色，custom 背景/淺色嗰陣就係一圈黑邊，四角一樣。
    // 修法：chrome 寫 24（實際半徑 12）；非材質模式唔再疊
    // RootGrid Clip——視窗區域本身已經剪走四角，內容填滿去
    // 區域邊，冇第二條弧同抗鋸齒混底色嘅黑圈。
    // 材質模式 GlassFrameThickness=-1，chrome 圓角唔生效，
    // 靠 DWM 系統圓角（Win11 半徑 8，見 Appearance 設定
    // DWMWA_WINDOW_CORNER_PREFERENCE）剪 backdrop，內容 Clip
    // 跟返 8 先唔會喺弧邊留一圈材質楔形；Win10 Acrylic 冇
    // 系統圓角，內容維持 12。
    internal void ApplyWindowCorners()
    {
        bool max = WindowState == WindowState.Maximized;
        var chrome = System.Windows.Shell.WindowChrome
            .GetWindowChrome(this);
        if (chrome != null)
            chrome.CornerRadius = new CornerRadius(max ? 0 : 24);
        // RootGrid 喺 ScaleHost LayoutTransform 入面：ActualWidth
        // 係未縮版面尺寸，Clip 半徑同最大化 margin 都係本地
        // 座標，要除返 uiScale 先等於視覺半徑/7px 補償，唔係
        // 縮大嗰陣圓角過圓、最大化邊位俾 resize 框食咗。
        double scale = Math.Max(0.1, UiScale);
        RootGrid.Margin = max
            ? new Thickness(7 / scale) : new Thickness(0);
        if (max)
        {
            RootGrid.Clip = new RectangleGeometry(
                new Rect(0, 0, RootGrid.ActualWidth,
                    RootGrid.ActualHeight), 0, 0);
        }
        else if (Appearance.MaterialActive)
        {
            double r = (Appearance.IsWindows11 ? 8 : 12) / scale;
            RootGrid.Clip = new RectangleGeometry(
                new Rect(0, 0, RootGrid.ActualWidth,
                    RootGrid.ActualHeight), r, r);
        }
        else
        {
            RootGrid.Clip = null;
        }
    }

    private void InitFrameless()
    {
        StateChanged += (_, _) =>
        {
            MaxIcon.Visibility = WindowState == WindowState.Maximized
                ? Visibility.Collapsed : Visibility.Visible;
            RestoreIcon.Visibility = WindowState == WindowState.Maximized
                ? Visibility.Visible : Visibility.Collapsed;
            ApplyWindowCorners();
            if (WindowState == WindowState.Minimized)
                ScheduleIdleMemoryTrim();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) ScheduleIdleMemoryTrim();
        };
        RootGrid.SizeChanged += (_, _) => ApplyWindowCorners();
        Loaded += (_, _) => ApplyWindowCorners();
    }

    private void MinButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState.Minimized;

    private void MaxButton_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal : WindowState.Maximized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    // 頂欄透明漸變，照舊版 #titleBar：深色主題
    // linear-gradient(180deg, rgba(5,3,16,.38), rgba(5,3,16,0))，
    // 淺色主題 rgba(255,255,255,.45) 淡出；冇底線，背景透出。
    // Brush 唔係 null/Transparent 空底，成條頂欄接滑鼠，
    // WindowChrome 照樣拖窗；掣靠 IsHitTestVisibleInChrome 撳。
    private Brush TitleBarGradientBrush()
    {
        Color baseColor = Appearance.ParseColor(_theme.Base, Colors.Black);
        double luminance = (0.299 * baseColor.R + 0.587 * baseColor.G
            + 0.114 * baseColor.B) / 255.0;
        Color top = luminance > 0.5
            ? Color.FromArgb(0x73, 0xFF, 0xFF, 0xFF) // .45 白
            : Color.FromArgb(0x61, 0x05, 0x03, 0x10); // .38 深
        var brush = new LinearGradientBrush(
            top, Color.FromArgb(0, top.R, top.G, top.B),
            new Point(0, 0), new Point(0, 1));
        brush.Freeze();
        return brush;
    }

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
            foreach (var b in new[] { MinButton, MaxButton, CloseButton, SidebarToggleButton, NavBackButton, NavForwardButton, NavRefreshButton })
                b.Foreground = Brushes.White;
        }
        else
        {
            TitleBar.Background = TitleBarGradientBrush();
            TitleBar.BorderThickness = new Thickness(0);
            TitleBarText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            TitleBarSubText.SetResourceReference(TextBlock.ForegroundProperty, "FaintBrush");
            TitleDot.SetResourceReference(
                System.Windows.Shapes.Shape.FillProperty, "AccentBrush");
            foreach (var b in new[] { MinButton, MaxButton, CloseButton, SidebarToggleButton, NavBackButton, NavForwardButton, NavRefreshButton })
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
        if (e.Key == Key.Escape && _closeConfirmDialog != null)
        {
            _closeConfirmDialog();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _closePlaylistNamePrompt != null)
        {
            _closePlaylistNamePrompt();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _closePlaylistPicker != null)
        {
            _closePlaylistPicker();
            e.Handled = true;
            return;
        }
        // 歌詞編輯覆蓋彈窗開住：Esc 先閂彈窗，唔順手退出全螢幕。
        if (e.Key == Key.Escape && _closeLyricsEditorOverlay != null)
        {
            _closeLyricsEditorOverlay();
            e.Handled = true;
            return;
        }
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
        NavBeforeChange();
        _fullscreen = on;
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
            RefreshStaticCoverClips();
            // 舊版入場：輕升 + 淡入，同一曲線同一時長，唔大跳
            AnimateSpline(FullscreenShift, TranslateTransform.YProperty,
                36, 0, 360);
            AnimateSpline(FullscreenPanel, OpacityProperty, 0, 1, 360);
            if (_fsPane == "queue") RefreshQueuePanel(scrollToCurrent: true);
        }
        else if (!Motion.Enabled)
        {
            // 界面動畫熄咗：即時收起，唔留半透明覆蓋層擋住下面。
            FullscreenShift.BeginAnimation(
                TranslateTransform.YProperty, null);
            FullscreenShift.Y = 0;
            FullscreenPanel.BeginAnimation(OpacityProperty, null);
            FullscreenPanel.Opacity = 1;
            FullscreenPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            var slide = new DoubleAnimationUsingKeyFrames();
            slide.KeyFrames.Add(new SplineDoubleKeyFrame(0,
                KeyTime.FromTimeSpan(TimeSpan.Zero)));
            slide.KeyFrames.Add(new SplineDoubleKeyFrame(36,
                KeyTime.FromTimeSpan(Motion.Duration(300)),
                OldEaseSpline));
            slide.Completed += (_, _) =>
            {
                if (!_fullscreen)
                    FullscreenPanel.Visibility = Visibility.Collapsed;
            };
            FullscreenShift.BeginAnimation(TranslateTransform.YProperty, slide);
            AnimateSpline(FullscreenPanel, OpacityProperty, 1, 0, 300);
        }
        SyncChevron();
        RefreshPlayerAccent();
        NavRecord();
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
            // 歌名/歌手一齊輕升淡入，唔淨歌名郁歌手硬跳；
            // 大封面等解碼好先淡入，底欄細封面縮圖即刻有，
            // 跟住淡入唔硬換。
            FadeSlideIn(PanelTitleText, fromY: 6);
            FadeSlideIn(PanelArtistText, fromY: 6);
            FadeSlideIn(NowTitleText, fromY: 4);
            FadeSlideIn(NowArtistText, fromY: 4);
            FadeSlideIn(NowCoverImage, fromY: 0, ms: 240);
            if (_fullscreen)
            {
                FadeSlideIn(FsTitleText, fromY: 8);
                FadeSlideIn(FsArtistText, fromY: 8);
                FadeSlideIn(FsLyricsTitleText, fromY: 8);
                FadeSlideIn(FsLyricsArtistText, fromY: 8);
                FadeSlideIn(FsQueueTitleText, fromY: 8);
            }
        }
        UpdateFormatPill();
        RefreshPlayerAccent();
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
            // 全螢幕模糊底：320px 預焗模糊。半徑以原圖座標計：
            // 顯示半徑 70、原圖 860 拉去約 1300 窗寬，
            // 原圖半徑約 70*860/1300≈46，唔再即時全窗重算。
            FsBgImage.Source =
                Appearance.MakeBlurredBitmap(bmp, 320, 46);
            FsCoverImage.Source = bmp;
            FsLyricsCoverImage.Source = bmp;
            FsQueueCoverImage.Source = bmp;
            FadeSlideIn(PanelCoverImage, fromY: 0, ms: 240);
            RefreshPlayerAccent();
            if (_fullscreen) FadeSlideIn(FsCoverImage, fromY: 0, ms: 240);
        }
    }

    // ---------- Motion：transform/opacity only ----------
    private static void FadeSlideIn(FrameworkElement el, double fromY = 8,
        double ms = 300, double fromX = 0, double fromOpacity = 0.25)
    {
        // 開關/速度統一喺 AnimateSpline 入面經 Motion 計，
        // 呢度唔再自己除一次（雙重除會快過設定倍率）。
        if (!Motion.Enabled)
        {
            el.BeginAnimation(OpacityProperty, null);
            el.Opacity = 1;
            if (el.RenderTransform is TranslateTransform done)
            {
                done.BeginAnimation(TranslateTransform.XProperty, null);
                done.BeginAnimation(TranslateTransform.YProperty, null);
                done.X = 0;
                done.Y = 0;
            }
            return;
        }
        // 封面旋轉緊嗰陣 RenderTransform 係 TransformGroup，
        // 唔好俾淡入換走（轉到一半停低）；淨淡入透明度。
        if (el.RenderTransform is TransformGroup)
        {
            AnimateSpline(el, OpacityProperty, fromOpacity, 1, ms);
            return;
        }
        if (el.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            el.RenderTransform = tt;
        }
        // 舊版曲線；唔由 0 透明硬閃，輕淡入先順滑
        AnimateSpline(el, OpacityProperty, fromOpacity, 1, ms);
        if (fromY != 0)
            AnimateSpline(tt, TranslateTransform.YProperty, fromY, 0, ms);
        if (fromX != 0)
            AnimateSpline(tt, TranslateTransform.XProperty, fromX, 0, ms);
    }

    private void InitMotion()
    {
        // 平滑滾輪：累積目標 + Rendering 趨近，唔一格跳三行；
        // 像素捲動虛擬化照舊，唔重建清單。
        InitSmoothScroll();
    }
}
