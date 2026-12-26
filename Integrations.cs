using System.IO;
using System.Windows;
using System.Windows.Interop;
using NAudio.Wave;

namespace MusicPlayerNative;

// Discord / SMTC 媒體鍵 / 系統匣 / 迷你播放器接線。
public partial class MainWindow
{
    private readonly DiscordPresence _discord = new();
    private readonly SmtcControls _smtc = new();
    private Hardcodet.Wpf.TaskbarNotification.TaskbarIcon? _trayIcon;
    private MiniWindow? _mini;
    private int _smtcTick;
    private string? _smtcCoverPath;

    private bool DiscordEnabled => AppSettings.Get("discordEnabled") != "0";
    private bool DiscordShowPaused => AppSettings.Get("discordShowPaused") == "1";
    private bool DiscordUploadCover => AppSettings.Get("discordUploadCover") != "0";

    private void InitIntegrations()
    {
        // SMTC：主視窗 hwnd 攞 controls，媒體鍵由系統分派。
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        _smtc.ButtonPressed += action => Dispatcher.Invoke(() =>
        {
            switch (action)
            {
                case "play":
                    if (_output?.PlaybackState != PlaybackState.Playing)
                        TogglePlayPause();
                    break;
                case "pause":
                    if (_output?.PlaybackState == PlaybackState.Playing)
                        TogglePlayPause();
                    break;
                case "next": PlayRelative(1); break;
                case "previous": PlayRelative(-1); break;
                case "stop":
                    if (_output?.PlaybackState == PlaybackState.Playing)
                        TogglePlayPause();
                    break;
            }
        });
        _smtc.SeekRequested += secs => Dispatcher.Invoke(() =>
        {
            if (_current != null)
                SeekTo(secs + (_current.CueStartSecs ?? 0));
        });
        _smtc.Init(hwnd);
        InitTrayIcon();
    }

    // 播放狀態改變（切歌/播放/暫停/seek）同步 Discord + SMTC + 迷你。
    private void UpdateIntegrations(bool trackChanged = false)
    {
        bool playing = _output?.PlaybackState == PlaybackState.Playing;
        if (trackChanged && _current != null)
            _smtcCoverPath = PrepareSmtcCover(_current);
        _smtc.Update(_current, playing, CurrentRelSecs(), CurrentRelDuration(),
            _smtcCoverPath);
        _discord.Update(_current, paused: !playing, CurrentRelSecs(),
            CurrentRelDuration(), DiscordEnabled, DiscordShowPaused,
            DiscordUploadCover,
            track => Dispatcher.Invoke(() => GetCoverJpeg512(track)));
        _mini?.SyncFromMain();
    }

    // SMTC 縮圖要檔案路徑：釘選/DB 封面存在就用，否則將封面寫去自己快取。
    private string? PrepareSmtcCover(Track track)
    {
        foreach (string? p in new[] { track.PinnedCover, track.CoverPath })
            if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
        try
        {
            byte[]? jpeg = GetCoverJpeg512(track);
            if (jpeg == null || jpeg.Length == 0) return null;
            Directory.CreateDirectory(NativeDataDir);
            string path = Path.Combine(NativeDataDir, "smtc-cover.jpg");
            File.WriteAllBytes(path, jpeg);
            return path;
        }
        catch { return null; }
    }

    // ---------- 系統匣（跟舊版：左鍵顯示主視窗，右鍵選單） ----------
    // 主視窗 X 直接結束程式（舊版行為），唔收去系統匣。
    private void InitTrayIcon()
    {
        try
        {
            var menu = new System.Windows.Controls.ContextMenu();
            void AddItem(string header, Action action)
            {
                var item = new System.Windows.Controls.MenuItem { Header = header };
                item.Click += (_, _) => Dispatcher.Invoke(action);
                menu.Items.Add(item);
            }
            AddItem("顯示播放器", ShowMainWindow);
            AddItem("迷你播放器", OpenMini);
            menu.Items.Add(new System.Windows.Controls.Separator());
            AddItem("播放／暫停", TogglePlayPause);
            AddItem("下一首", () => PlayRelative(1));
            menu.Items.Add(new System.Windows.Controls.Separator());
            AddItem("結束", () => Application.Current.Shutdown());
            _trayIcon = new Hardcodet.Wpf.TaskbarNotification.TaskbarIcon
            {
                ToolTipText = "Music Player Native",
                ContextMenu = menu,
                IconSource = MakeTrayIconSource(),
                Visibility = Visibility.Visible,
            };
            _trayIcon.TrayLeftMouseDown += (_, _) =>
                Dispatcher.Invoke(ShowMainWindow);
        }
        catch { _trayIcon = null; /* 系統匣失敗唔阻啟動 */ }
    }

    private System.Windows.Media.ImageSource MakeTrayIconSource()
    {
        var visual = new System.Windows.Media.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
            dc.DrawRoundedRectangle(accent, null, new Rect(2, 2, 28, 28), 6, 6);
            var tri = new System.Windows.Media.StreamGeometry();
            using (var ctx = tri.Open())
            {
                ctx.BeginFigure(new Point(12, 9), true, true);
                ctx.LineTo(new Point(12, 23), false, false);
                ctx.LineTo(new Point(23, 16), false, false);
            }
            dc.DrawGeometry(System.Windows.Media.Brushes.White, null, tri);
        }
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
            32, 32, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private void ShowMainWindow()
    {
        _mini?.Hide();
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void DisposeIntegrations()
    {
        try { _discord.Dispose(); } catch { }
        try
        {
            if (_trayIcon != null)
            {
                _trayIcon.Visibility = Visibility.Collapsed;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
        }
        catch { }
    }

    // ---------- 迷你播放器 ----------
    private void MiniButton_Click(object sender, RoutedEventArgs e) => OpenMini();

    private void OpenMini()
    {
        _mini ??= new MiniWindow(this);
        _mini.SyncFromMain();
        _mini.Show();
        _mini.Activate();
        Hide();
    }

    public void RestoreFromMini()
    {
        _mini?.Hide();
        Show();
        Activate();
    }

    // ---------- 俾迷你視窗用嘅公開入口 ----------
    public void TogglePlayPause() => PlayButton_Click(this, new RoutedEventArgs());

    public void PlayRelativePublic(int delta) => PlayRelative(delta);

    public double CurrentSeekFraction()
    {
        double dur = CurrentRelDuration();
        return dur > 0 ? Math.Clamp(CurrentRelSecs() / dur, 0, 1) : 0;
    }

    public void SeekToFraction(double fraction)
    {
        if (_current == null) return;
        double dur = CurrentRelDuration();
        if (dur <= 0) return;
        SeekTo(fraction * dur + (_current.CueStartSecs ?? 0));
    }

    // ---------- Discord 設定開關 ----------
    private void DiscordSetting_Click(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady) return;
        AppSettings.Set("discordEnabled",
            DiscordCheck.IsChecked == true ? "1" : "0");
        AppSettings.Set("discordShowPaused",
            DiscordPausedCheck.IsChecked == true ? "1" : "0");
        AppSettings.Set("discordUploadCover",
            DiscordCoverCheck.IsChecked == true ? "1" : "0");
        UpdateIntegrations();
    }
}
