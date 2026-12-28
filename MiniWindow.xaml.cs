using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MusicPlayerNative;

public partial class MiniWindow : Window
{
    // 橫條高度同歌詞區高度（未縮座標，跟 uiScale 一齊縮）。
    // 歌詞區唔加底時間膠囊、唔寫格式字（用戶揀上面橫條版）。
    // 歌詞開住嗰陣唔鎖垂直：用戶拉高個窗，歌詞區跟住伸展，
    // 拉到嘅高度記低，下次展開同重開程式都用返嗰個高度。
    private const double StripHeight = 112;
    private const double DefaultLyricsHeight = 184;
    private const double MinLyricsHeight = 120;
    private const double MaxLyricsHeight = 760;

    private readonly MainWindow _main;
    private bool _seekDragging;
    private double _seekFraction;
    private bool _syncing;
    private double _uiScaleApplied = 1;
    private bool? _miniPlayIconState;
    private bool _lyricsOpen;
    private double _lyricsHeight = DefaultLyricsHeight;
    private bool _lyricsAnimating;
    private System.Windows.Threading.DispatcherTimer?
        _lyricsResizeTimer;
    private System.Windows.Threading.DispatcherTimer?
        _positionSaveTimer;
    private int _lyricsAnimGen;
    private EventHandler? _lyricsAnimHandler;
    private ImageSource? _bgCoverSource;
    private int _miniActiveLyric = int.MinValue;

    public bool LyricsOpen => _lyricsOpen;

    public MiniWindow(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        // 同主窗一樣 shape morph 圖示，開窗先定目前形狀免空白
        Motion.MorphPlayPause(MiniPlayIcon, _main.IsPlayingState,
            immediate: true);
        _miniPlayIconState = _main.IsPlayingState;
        _lyricsHeight = Math.Clamp(
            AppSettings.GetDouble(
                "miniLyricsHeight", DefaultLyricsHeight),
            MinLyricsHeight, MaxLyricsHeight);
        SizeChanged += OnMiniSizeChanged;
        ApplyUiScale();
        UpdateHeightBounds();
        // 記位置：重開程式再開迷你窗返返上次拖去嗰度。
        // 還原完先掛 LocationChanged，免還原嗰下自己觸發存檔。
        RestorePosition();
        LocationChanged += OnMiniLocationChanged;
        AllowDrop = true;
        PreviewDragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
        };
        PreviewDrop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths
                && paths.Length > 0)
            {
                e.Handled = true;
                _main.AddDroppedPathsFromMini(paths);
            }
        };
        MouseLeftButtonDown += (_, e) =>
        {
            // 掣／音量／歌詞清單上面撳唔拖窗，免撳掣同捲歌詞
            // 嗰陣成個窗跟住走；空白位照舊成窗可拖。
            if (e.ButtonState == MouseButtonState.Pressed
                && !IsInteractive(e.OriginalSource as DependencyObject))
                DragMove();
        };
        Closing += (_, e) =>
        {
            SavePosition(); // 拖完即刻閂都唔好唔見位置
            // 程式退出緊（主窗關閉／系統匣結束／更新重開／
            // 登出）就真關，唔好取消還原主窗擋住 Shutdown，
            // 唔係程序死唔去鎖死喺迷你狀態。
            if (_main.IsAppExiting) return;
            // 迷你視窗 X 只還原主視窗，唔結束程式（跟舊版）
            e.Cancel = true;
            _main.RestoreFromMini();
        };
        Closed += (_, _) => _main.OnMiniClosed(this);
    }

    // ---------- 記位置 ----------
    // 存 miniLeft/miniTop 落 settings.ini（跟歌詞高度同一
    // 套），拖窗停低 400ms 先寫，唔逐格觸發設定 watcher；
    // 還原主窗／閂窗／退出前主窗會叫 SavePosition 即刻存，
    // 拖完即刻走都唔唔見。還原嗰陣夾返入虛擬螢幕範圍：
    // 上次嗰個螢幕拔走咗都唔好開喺螢幕外搵唔返，但俾用戶
    // 貼邊停半出界（左右至少留 80px、頂至少留 40px 俾
    // 拖返入嚟），唔夾到成個窗入晒畫面咁霸道。
    private void RestorePosition()
    {
        if (AppSettings.Get("miniLeft") == null
            || AppSettings.Get("miniTop") == null)
            return; // 未存過：用系統預設位置
        double left = AppSettings.GetDouble("miniLeft", double.NaN);
        double top = AppSettings.GetDouble("miniTop", double.NaN);
        if (!double.IsNaN(left)) Left = left;
        if (!double.IsNaN(top)) Top = top;
        ClampToScreen();
    }

    public void ClampToScreen()
    {
        if (double.IsNaN(Left) || double.IsNaN(Top)) return;
        double vsL = SystemParameters.VirtualScreenLeft;
        double vsT = SystemParameters.VirtualScreenTop;
        double vsW = SystemParameters.VirtualScreenWidth;
        double vsH = SystemParameters.VirtualScreenHeight;
        double w = Width > 0 ? Width : 440;
        Left = Math.Clamp(Left, vsL - w + 80, vsL + vsW - 80);
        Top = Math.Clamp(Top, vsT, vsT + vsH - 40);
    }

    private void OnMiniLocationChanged(object? sender, EventArgs e)
    {
        if (!IsVisible) return;
        _positionSaveTimer ??=
            new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(400),
            };
        _positionSaveTimer.Stop();
        _positionSaveTimer.Tick -= OnPositionSaveSettled;
        _positionSaveTimer.Tick += OnPositionSaveSettled;
        _positionSaveTimer.Start();
    }

    private void OnPositionSaveSettled(object? sender, EventArgs e)
    {
        _positionSaveTimer?.Stop();
        SavePosition();
    }

    public void SavePosition()
    {
        _positionSaveTimer?.Stop();
        if (double.IsNaN(Left) || double.IsNaN(Top)) return;
        AppSettings.SetDouble("miniLeft", Math.Round(Left));
        AppSettings.SetDouble("miniTop", Math.Round(Top));
    }

    private static bool IsInteractive(DependencyObject? obj)
    {
        for (var cur = obj; cur != null;
             cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is ButtonBase or Slider or ListBox
                or ScrollBar)
                return true;
        }
        return false;
    }

    private double TargetHeight =>
        (StripHeight + (_lyricsOpen ? _lyricsHeight : 0))
        * _uiScaleApplied;

    // 高度上下限：歌詞收起鎖返橫條高度；開住就放寬俾用戶
    // 拉高拉矮歌詞區，唔再 Min=Max 鎖死。
    private void UpdateHeightBounds()
    {
        if (_lyricsOpen)
        {
            MinHeight = (StripHeight + MinLyricsHeight)
                * _uiScaleApplied;
            MaxHeight = (StripHeight + MaxLyricsHeight)
                * _uiScaleApplied;
        }
        else
        {
            MinHeight = MaxHeight =
                StripHeight * _uiScaleApplied;
        }
    }

    // 用戶拉窗改高（歌詞開住、唔係展開動畫期間）：記低新
    // 歌詞高度存設定，停低先將高亮行重新置中，唔好拉緊
    // 嗰陣逐格同用戶捲歌詞打架。
    private void OnMiniSizeChanged(
        object sender, SizeChangedEventArgs e)
    {
        if (!_lyricsOpen || _lyricsAnimating) return;
        double h = Math.Clamp(
            Height / _uiScaleApplied - StripHeight,
            MinLyricsHeight, MaxLyricsHeight);
        if (Math.Abs(h - _lyricsHeight) > 0.5)
        {
            _lyricsHeight = h;
            AppSettings.SetDouble(
                "miniLyricsHeight", Math.Round(h));
        }
        _lyricsResizeTimer ??=
            new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(150),
            };
        _lyricsResizeTimer.Stop();
        _lyricsResizeTimer.Tick -= OnLyricsResizeSettled;
        _lyricsResizeTimer.Tick += OnLyricsResizeSettled;
        _lyricsResizeTimer.Start();
    }

    private void OnLyricsResizeSettled(object? sender, EventArgs e)
    {
        _lyricsResizeTimer?.Stop();
        if (_lyricsOpen && !_lyricsAnimating)
            SyncLyrics(forceCenter: true);
    }

    // 迷你播放器跟主窗 uiScale 一齊縮（決定跟，唔好主窗放大
    // 迷你窗仲係細字）：內容 LayoutTransform，視窗大細/上下限
    // 同比例；用戶拉闊過嘅闊度按比例保留，唔重置返 440。
    // 高度：收起係橫條 112，展開係橫條加用戶拉到嘅歌詞
    // 高度（未縮座標記低，縮放按比例換算，唔重置用戶高度）。
    private void ApplyUiScale()
    {
        double scale = Math.Clamp(
            AppSettings.GetDouble("uiScale", 1.0), 0.8, 1.4);
        if (Math.Abs(scale - _uiScaleApplied) < 0.001
            && Content is Grid)
            return;
        double ratio = scale / _uiScaleApplied;
        _uiScaleApplied = scale;
        // 縮放改咗就取消進行中嘅展開動畫，直接去目標高度，
        // 免舊動畫用舊比例逐幀寫返錯高度。
        _lyricsAnimGen++;
        _lyricsAnimating = false;
        if (_lyricsAnimHandler != null)
        {
            CompositionTarget.Rendering -= _lyricsAnimHandler;
            _lyricsAnimHandler = null;
        }
        SetLyricsProgress(_lyricsOpen ? 1 : 0);
        if (!_lyricsOpen)
            MiniLyricsInner.Visibility = Visibility.Collapsed;
        if (Content is Grid root)
            root.LayoutTransform = Math.Abs(scale - 1) < 0.001
                ? Transform.Identity
                : new ScaleTransform(scale, scale);
        MinWidth = 380 * scale;
        UpdateHeightBounds();
        Width = Math.Max(MinWidth, Width * ratio);
        Height = TargetHeight;
    }

    // ---------- 歌詞展開 transition ----------
    // 撳歌詞掣視窗向下展開歌詞區，歌詞內容跟住向下滑入
    // 淡入；再撳向上收返橫條高度。逐幀 smootherstep 跟
    // Motion 開關/速度，熄界面動畫即時到位；快速來回撳由
    // 目前高度接住行，世代守衛唔俾舊回呼覆寫。展開會出
    // 螢幕底嗰陣成個窗同步向上移，唔好歌詞露唔晒。
    private void MiniLyrics_Click(object sender, RoutedEventArgs e)
    {
        _lyricsOpen = !_lyricsOpen;
        _main.SetMiniLyricsWanted(_lyricsOpen);
        UpdateLyricsButton();
        if (_lyricsOpen)
        {
            MiniLyricsInner.Visibility = Visibility.Visible;
            SyncLyrics(forceCenter: true);
        }
        AnimateLyricsHeight();
    }

    private void UpdateLyricsButton()
    {
        if (_lyricsOpen)
        {
            MiniLyricsButton.SetResourceReference(
                BackgroundProperty, "AccentBrush");
            MiniLyricsButton.SetResourceReference(
                ForegroundProperty, "OnAccentBrush");
        }
        else
        {
            MiniLyricsButton.Background = Brushes.Transparent;
            MiniLyricsButton.ClearValue(ForegroundProperty);
        }
    }

    private void AnimateLyricsHeight()
    {
        int gen = ++_lyricsAnimGen;
        _lyricsAnimating = true;
        if (_lyricsAnimHandler != null)
        {
            CompositionTarget.Rendering -= _lyricsAnimHandler;
            _lyricsAnimHandler = null;
        }
        double fromH = Height;
        double toH = TargetHeight;
        double fromTop = Top;
        double toTop = fromTop;
        if (_lyricsOpen)
        {
            var work = SystemParameters.WorkArea;
            if (toTop + toH > work.Bottom)
                toTop = Math.Max(work.Top, work.Bottom - toH);
        }
        // 動畫期間放寬上下限，完咗先按開關狀態定返上下限
        // （開住唔鎖死，俾用戶拉高歌詞區）
        MinHeight = StripHeight * _uiScaleApplied;
        MaxHeight = (StripHeight + MaxLyricsHeight)
            * _uiScaleApplied;
        double durationMs = Motion.DurationMs(460);
        if (durationMs <= 0 || Math.Abs(toH - fromH) < 0.5)
        {
            Height = toH;
            Top = toTop;
            SetLyricsProgress(_lyricsOpen ? 1 : 0);
            FinishLyricsAnim();
            return;
        }
        TimeSpan? start = null;
        EventHandler? handler = null;
        handler = (_, e) =>
        {
            if (_lyricsAnimGen != gen) return;
            var now = ((RenderingEventArgs)e).RenderingTime;
            start ??= now;
            double t = Math.Clamp(
                (now - start.Value).TotalMilliseconds / durationMs,
                0, 1);
            double ease = t * t * t * (t * (t * 6 - 15) + 10);
            Height = fromH + (toH - fromH) * ease;
            Top = fromTop + (toTop - fromTop) * ease;
            // 內容進度跟高度比例計，快速反向嗰陣都接得返
            double progress = Math.Clamp(
                (Height / _uiScaleApplied - StripHeight)
                / _lyricsHeight, 0, 1);
            SetLyricsProgress(progress);
            if (t >= 1)
            {
                CompositionTarget.Rendering -= handler;
                if (_lyricsAnimHandler == handler)
                    _lyricsAnimHandler = null;
                Height = toH;
                Top = toTop;
                SetLyricsProgress(_lyricsOpen ? 1 : 0);
                FinishLyricsAnim();
            }
        };
        _lyricsAnimHandler = handler;
        CompositionTarget.Rendering += handler;
    }

    private void SetLyricsProgress(double progress)
    {
        MiniLyricsInner.Opacity = progress;
        MiniLyricsShift.Y = -18 * (1 - progress);
    }

    private void FinishLyricsAnim()
    {
        _lyricsAnimating = false;
        UpdateHeightBounds();
        if (!_lyricsOpen)
            MiniLyricsInner.Visibility = Visibility.Collapsed;
        else
            SyncLyrics(forceCenter: true);
    }

    // 歌詞共用主窗同一份同步歌詞（右欄收起嗰陣主窗照載入，
    // 見 MainWindow.SetMiniLyricsWanted），唔自己再搵一次。
    private void SyncLyrics(bool forceCenter = false)
    {
        if (!_lyricsOpen) return;
        var lines = _main.MiniLyricLines;
        bool swapped = !ReferenceEquals(
            MiniLyricsList.ItemsSource, lines);
        if (swapped) MiniLyricsList.ItemsSource = lines;
        int idx = _main.MiniActiveLyricIndex;
        if (forceCenter || swapped || idx != _miniActiveLyric)
        {
            _miniActiveLyric = idx;
            _main.CenterMiniLyric(MiniLyricsList, idx,
                instant: forceCenter || swapped);
        }
    }

    public void SyncFromMain()
    {
        ApplyUiScale();
        // 字體跟主窗（包括字體資料夾揀嘅字體）。
        if (!ReferenceEquals(FontFamily, _main.FontFamily))
            FontFamily = _main.FontFamily;
        _syncing = true;
        try
        {
            // 只喺值真係變先寫，免每 100ms 觸發排版
            if (MiniTitle.Text != _main.NowTitleText.Text)
            {
                MiniTitle.Text = _main.NowTitleText.Text;
                Motion.FadeIn(MiniTitle);
            }
            if (MiniArtist.Text != _main.NowArtistText.Text)
            {
                MiniArtist.Text = _main.NowArtistText.Text;
                Motion.FadeIn(MiniArtist);
            }
            if (MiniCover.Source != _main.NowCoverImage.Source)
            {
                MiniCover.Source = _main.NowCoverImage.Source;
                Motion.FadeIn(MiniCover);
            }
            SyncBackground();
            // 圓角跟右欄 CoverCornerRadius；切 UI 版本半徑變但
            // 大細唔變，同步嗰陣重剪 clip 先跟得上。
            RoundedCoverClip.Refresh(MiniCover);
            // 播放/暫停圖示同主窗一樣 shape morph，狀態冇變唔重播
            if (_miniPlayIconState != _main.IsPlayingState)
                Motion.MorphPlayPause(MiniPlayIcon, _main.IsPlayingState);
            _miniPlayIconState = _main.IsPlayingState;
            if (Math.Abs(MiniVolume.Value - _main.VolumeSlider.Value) > 0.01) MiniVolume.Value = _main.VolumeSlider.Value;
            if (MiniTimeCur.Text != _main.TimeCurText.Text) MiniTimeCur.Text = _main.TimeCurText.Text;
            if (MiniTimeDur.Text != _main.TimeDurText.Text) MiniTimeDur.Text = _main.TimeDurText.Text;
            if (!_seekDragging)
                MiniSeekFillScale.ScaleX = _main.CurrentSeekFraction();
            SyncLyrics();
        }
        finally { _syncing = false; }
    }

    // 背景跟目前封面：細圖預焗模糊（192px），切歌先重焗
    // 一次，唔逐幀計；冇封面就清走，唔留上一首背景。
    private void SyncBackground()
    {
        var source = _main.NowCoverImage.Source;
        if (ReferenceEquals(source, _bgCoverSource)) return;
        _bgCoverSource = source;
        if (source is BitmapSource bmp && bmp.PixelWidth > 0)
        {
            MiniBgImage.Source = Appearance.MakeBlurredBitmap(
                bmp, 192, Math.Max(8, bmp.PixelWidth * 0.09));
            // 淡入去到 0.55 就停，唔好去到 1 蓋晒文字
            Motion.AnimateDouble(MiniBgImage, OpacityProperty,
                0.2, 0.55, 300,
                new System.Windows.Media.Animation.CubicEase
                {
                    EasingMode = System.Windows.Media.Animation
                        .EasingMode.EaseOut,
                });
        }
        else
        {
            MiniBgImage.Source = null;
        }
    }

    private void MiniPlay_Click(object sender, RoutedEventArgs e) => _main.TogglePlayPause();
    private void MiniPrev_Click(object sender, RoutedEventArgs e) => _main.PlayRelativePublic(-1);
    private void MiniNext_Click(object sender, RoutedEventArgs e) => _main.PlayRelativePublic(1);
    private void MiniExpand_Click(object sender, RoutedEventArgs e) => _main.RestoreFromMini();

    private void MiniPin_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        MiniPinButton.Opacity = Topmost ? 1.0 : 0.45;
    }

    private void MiniVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing) return;
        _main.VolumeSlider.Value = e.NewValue;
    }

    private double FractionFromMouse(MouseEventArgs e)
    {
        double w = MiniSeekBar.ActualWidth;
        return w <= 0 ? 0 : Math.Clamp(e.GetPosition(MiniSeekBar).X / w, 0, 1);
    }

    private void MiniSeek_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _seekDragging = true;
        _seekFraction = FractionFromMouse(e);
        MiniSeekFillScale.ScaleX = _seekFraction;
        MiniSeekBar.CaptureMouse();
        e.Handled = true;
    }

    private void MiniSeek_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_seekDragging) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _seekDragging = false;
            return;
        }
        _seekFraction = FractionFromMouse(e);
        MiniSeekFillScale.ScaleX = _seekFraction;
    }

    private void MiniSeek_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seekDragging) return;
        _seekDragging = false;
        MiniSeekBar.ReleaseMouseCapture();
        _main.SeekToFraction(_seekFraction);
    }
}
