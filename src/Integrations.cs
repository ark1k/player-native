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
    // 主視窗關閉／程式退出標記：迷你窗平時 Hide 唔 Close
    // （還原主窗再開唔使重砌），但主窗一關，隱藏嘅迷你窗
    // 仲喺 Application.Windows 入面，預設 OnLastWindowClose
    // 唔會退出程序，系統匣又已 dispose，變成冇窗嘅殭屍
    // 程序；再撳捷徑只會經單一實例通知呢個舊程序 Show
    // 已關閉嘅主窗（拋例外俾人食咗），主畫面返唔到出嚟。
    // 所以主窗 Closing 就真關迷你窗，App 亦改
    // OnMainWindowClose，兩邊一齊保證關得甩。
    private bool _appExiting;
    private bool _mainClosed;

    public bool IsAppExiting => _appExiting || App.IsShuttingDown;

    // 主視窗 Closing（用戶撳 X／Shutdown 關到主窗）：
    // 標記退出並真關迷你窗，唔好留隱藏窗吊住程序。
    internal void OnMainWindowClosing()
    {
        _appExiting = true;
        App.IsShuttingDown = true;
        CloseMiniForExit();
    }

    internal void OnMainWindowClosed() => _mainClosed = true;

    // 系統匣結束／更新重開：先標記退出再 Shutdown，迷你窗
    // Closing 先唔會取消關閉還原主窗擋住退出。
    internal void ExitApplication()
    {
        _appExiting = true;
        App.IsShuttingDown = true;
        CloseMiniForExit();
        Application.Current.Shutdown();
    }

    private void CloseMiniForExit()
    {
        MiniWindow? mini = _mini;
        _mini = null;
        _miniLyricsWanted = false;
        mini?.SavePosition(); // 退出前存埋迷你窗位置
        try { mini?.Close(); } catch { /* 退出途中唔好再拋 */ }
    }

    // 迷你窗真關閉咗（退出時）：清走 reference，下次開
    // 迷你窗重新砌，唔好 Show 一個已關閉視窗拋例外。
    public void OnMiniClosed(MiniWindow mini)
    {
        if (ReferenceEquals(_mini, mini)) _mini = null;
    }
    private int _smtcTick;
    private DateTime _lastMediaKeyAt = DateTime.MinValue;
    private string _lastMediaKeyAction = "";
    private string _lastMediaKeySource = "";
    private string? _smtcCoverPath;
    private string? _smtcCoverTrackPath;
    private DateTime _smtcInitRetryAt = DateTime.MinValue;
    private bool _smtcOk;
    private string _lastMediaKeyDiag = "未收到";

    private bool DiscordEnabled => AppSettings.Get("discordEnabled") != "0";
    private bool DiscordShowPaused => AppSettings.Get("discordShowPaused") == "1";
    private bool DiscordUploadCover => AppSettings.Get("discordUploadCover") != "0";

    private void InitIntegrations()
    {
        // SMTC：主視窗 hwnd 攞 controls，媒體鍵由系統分派。
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        _smtc.ButtonPressed += action =>
            Dispatcher.BeginInvoke(() => HandleMediaKey(action, "系統媒體控制"));
        _smtc.SeekRequested += secs => Dispatcher.BeginInvoke(() =>
        {
            if (_current != null)
                SeekTo(secs + (_current.CueStartSecs ?? 0));
        });
        bool smtcOk = _smtc.Init(hwnd);
        _smtcOk = smtcOk;
        // 唔用全域鍵盤 hook 搶媒體鍵：背景交俾 Windows SMTC 按
        // 目前播放工作階段分派，有歌載入住保持啟用、暫停標
        // Paused（見 SmtcControls），其他程式播歌系統會派俾嗰邊，
        // 唔會搶其他程式嘅媒體鍵。註冊
        // 結果/失敗原因只入設定→診斷，唔寫狀態列蓋住首數
        // （InitIntegrations 延後背景做，寫狀態列會贏過載入
        // 完成嗰下嘅首數）。
        // WM_APPCOMMAND 只送去前景視窗：用戶正用緊本程式嗰陣先收到，
        // 唔係全域搶鍵；同 SMTC 同時觸發靠 HandleMediaKey 去重。
        HookAppCommand(this);
        InitTrayIcon();
    }

    private const int WM_APPCOMMAND = 0x0319;

    public void HookAppCommand(Window window)
    {
        var source = PresentationSource.FromVisual(window) as HwndSource
            ?? HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        source?.AddHook(AppCommandHook);
    }

    private IntPtr AppCommandHook(IntPtr hwnd, int msg, IntPtr wParam,
        IntPtr lParam, ref bool handled)
    {
        if (msg != WM_APPCOMMAND) return IntPtr.Zero;
        int cmd = (int)((lParam.ToInt64() >> 16) & 0x0FFF);
        string? action = cmd switch
        {
            11 => "next",       // APPCOMMAND_MEDIA_NEXTTRACK
            12 => "previous",   // APPCOMMAND_MEDIA_PREVIOUSTRACK
            13 => "stop",       // APPCOMMAND_MEDIA_STOP
            14 => "playpause",  // APPCOMMAND_MEDIA_PLAY_PAUSE
            46 => "play",       // APPCOMMAND_MEDIA_PLAY
            47 => "pause",      // APPCOMMAND_MEDIA_PAUSE
            _ => null,
        };
        if (action == null) return IntPtr.Zero;
        handled = true;
        Dispatcher.BeginInvoke(() => HandleMediaKey(action, "鍵盤"));
        return new IntPtr(1);
    }

    private void HandleMediaKey(string action, string source)
    {
        // 去重：同一吓鍵可能 SMTC＋WM_APPCOMMAND 兩邊都到，
        // 400ms 內唔同來源嘅同類動作只做一次，唔係暫停完即刻播返。
        // 同一來源連撳（連續下一首）係真操作，唔好俾去重食咗。
        string group = action is "play" or "pause" or "playpause" or "stop"
            ? "playpause" : action;
        var now = DateTime.Now;
        if (group == _lastMediaKeyAction && source != _lastMediaKeySource
            && (now - _lastMediaKeyAt).TotalMilliseconds < 400)
            return;
        _lastMediaKeyAction = group;
        _lastMediaKeySource = source;
        _lastMediaKeyAt = now;

        string label = action switch
        {
            "play" => "播放", "pause" => "暫停", "playpause" => "播放／暫停",
            "next" => "下一首", "previous" => "上一首", "stop" => "停止",
            _ => action,
        };
        // 診斷：最近媒體鍵事件只入設定→診斷，截圖可判斷邊條
        // 路觸發；唔寫狀態列，撳鍵本身已有播放動作做回饋。
        _lastMediaKeyDiag = $"{label}（{source}）{now:HH:mm:ss}";

        switch (action)
        {
            case "play":
                if (_output?.PlaybackState != PlaybackState.Playing)
                    TogglePlayPause();
                break;
            case "pause":
            case "stop":
                if (_output?.PlaybackState == PlaybackState.Playing)
                    TogglePlayPause();
                break;
            case "playpause":
                TogglePlayPause();
                break;
            case "next": PlayRelative(1); break;
            case "previous": PlayRelative(-1); break;
        }
    }

    // 播放狀態改變（切歌/播放/暫停/seek）同步 Discord + SMTC + 迷你。
    private void UpdateIntegrations(bool trackChanged = false)
    {
        if (!_smtc.IsInitialized
            && DateTime.Now - _smtcInitRetryAt > TimeSpan.FromSeconds(30))
        {
            // 初始化失敗唔好每次切歌同步重試 COM，30 秒先再試
            _smtcInitRetryAt = DateTime.Now;
            _smtc.Init(new WindowInteropHelper(this).Handle);
        }
        bool playing = _output?.PlaybackState == PlaybackState.Playing;
        if (trackChanged && _current != null)
            PrepareSmtcCoverAsync(_current); // 背景解碼寫檔，唔阻塞 UI
        _smtc.Update(_current, playing, CurrentRelSecs(), CurrentRelDuration(),
            _smtcCoverPath);
        _discord.Update(_current, paused: !playing, CurrentRelSecs(),
            CurrentRelDuration(), DiscordEnabled, DiscordShowPaused,
            DiscordUploadCover,
            // 封面解碼喺 Discord 背景線程直接做，唔好 Invoke 返 UI
            // 線程同步解 512 圖（舊版每次切歌凍結介面來源之一）
            track => GetCoverJpeg512WithDiag(track),
            // 連接重試嗰陣攞最新位置/狀態，唔用舊 pos 計時間軸
            () => (CurrentRelSecs(), CurrentRelDuration(),
                _output?.PlaybackState != PlaybackState.Playing));
        _mini?.SyncFromMain();
        RefreshDiscordPreview();
    }

    // SMTC 縮圖要檔案路徑：釘選/DB 封面存在就用，否則背景將封面
    // 解碼縮放寫去自己快取，寫好先更新 SMTC。舊版喺 UI 線程同步
    // GetCoverJpeg512（讀檔+解碼大圖+縮放+寫檔）每次切歌都凍結。
    private void PrepareSmtcCoverAsync(Track track)
    {
        if (_smtcCoverTrackPath == track.Path && _smtcCoverPath != null
            && File.Exists(_smtcCoverPath))
            return;
        _smtcCoverTrackPath = track.Path;
        _smtcCoverPath = null;
        foreach (string? p in new[] { track.PinnedCover, track.CoverPath })
        {
            if (!string.IsNullOrEmpty(p) && File.Exists(p))
            {
                _smtcCoverPath = p;
                return;
            }
        }
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            string? path = null;
            try
            {
                byte[]? jpeg = GetCoverJpeg512(track);
                if (jpeg is { Length: > 0 })
                {
                    string dir = Path.Combine(NativeDataDir, "smtc-covers");
                    Directory.CreateDirectory(dir);
                    string name = Convert.ToHexString(
                        System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(track.Path)))[..16] + ".jpg";
                    path = Path.Combine(dir, name);
                    // 永遠覆寫：封面來源換咗內容（釘選/清除）同名檔
                    // 唔覆寫就會一直顯示舊圖。原子寫免 SMTC 讀到
                    // 寫一半嘅圖。
                    AtomicFile.WriteAllBytes(path, jpeg);
                    PruneSmtcCoverCache(dir, path);
                }
            }
            catch { path = null; }
            if (path == null) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_current != track) return; // 已切歌
                _smtcCoverPath = path;
                _smtc.Update(_current,
                    _output?.PlaybackState == PlaybackState.Playing,
                    CurrentRelSecs(), CurrentRelDuration(), _smtcCoverPath);
            });
        });
    }

    // SMTC 封面快取封頂：舊版逐首一個檔永遠唔清，播幾多首
    // 就留幾多張圖喺 AppData。保留最近 64 張（唔刪目前用緊）。
    private static void PruneSmtcCoverCache(string dir, string keep)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("*.jpg")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();
            foreach (var f in files.Skip(64))
            {
                if (string.Equals(f.FullName, keep,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                try { f.Delete(); } catch { }
            }
        }
        catch { /* 清理失敗唔阻播放 */ }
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
            AddItem("結束", ExitApplication);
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
        // 主窗已關閉但程序未死（舊版殭屍狀態／退出途中收到
        // 第二次啟動通知）：唔好 Show 已關閉視窗拋例外俾
        // 單一實例處理食咗，交俾 RestoreFromMini 重砌主窗。
        if (_mainClosed)
        {
            RestoreFromMini();
            return;
        }
        _miniLyricsWanted = false;
        _mini?.SavePosition(); // 還原主窗前存埋迷你窗位置
        _mini?.Hide();
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Focus();
    }

    private void DisposeIntegrations()
    {
        try { _discord.Dispose(); } catch { }
        try { _smtc.Disable(); } catch { }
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
    // 迷你窗歌詞區開住：主窗右欄收起都要載入歌詞，唔好
    // LoadLyricsAsync 因為面板收起就淨記 pending，迷你窗
    // 展開咗都冇詞。還原主窗嗰陣熄返，唔好之後切歌仲
    // 白載；再開迷你窗跟返佢記住嘅開關狀態。
    private bool _miniLyricsWanted;

    public void SetMiniLyricsWanted(bool wanted)
    {
        _miniLyricsWanted = wanted;
        if (wanted && DisplayTrack is { } shown
            && _lyricLinesTrackPath != shown.Path)
            _ = LoadLyricsAsync(shown);
    }

    // 迷你窗共用主窗同一份同步歌詞清單同高亮行，唔自己
    // 再搵一次；清單換咗 reference 迷你窗同步嗰陣跟返。
    public System.Collections.Generic.IReadOnlyList<LyricLine>
        MiniLyricLines => _lyricLines;

    public int MiniActiveLyricIndex => _activeLyricIndex;

    public void CenterMiniLyric(
        System.Windows.Controls.ListBox list, int idx,
        bool instant = false)
    {
        if (idx < 0)
        {
            // 未唱到第一行（前奏）：捲返頂，唔好停喺上一首位置；
            // 經 ScrollLyricsToTop 升世代取消進行中平滑捲動/
            // 置中重試，唔好捲頂之後俾舊動畫拉返去舊位置。
            ScrollLyricsToTop(list);
            return;
        }
        CenterLyricLine(list, idx, instant: instant);
    }

    private void MiniButton_Click(object sender, RoutedEventArgs e) => OpenMini();

    private void OpenMini()
    {
        if (_appExiting || _mainClosed) return;
        if (_mini == null)
        {
            _mini = new MiniWindow(this);
            MiniWindow mini = _mini;
            mini.Loaded += (_, _) => HookAppCommand(mini);
        }
        SetMiniLyricsWanted(_mini.LyricsOpen);
        _mini.SyncFromMain();
        // 記住嘅位置如果已經喺螢幕外（拔走螢幕／改解像度），
        // 開之前夾返入嚟，唔好開咗都搵唔到個窗。
        _mini.ClampToScreen();
        try
        {
            _mini.Show();
        }
        catch (InvalidOperationException)
        {
            // 迷你窗唔知幾時真關閉咗但 reference 未清：
            // 重砌一個再開，唔好拋例外之後主窗又收埋唔到、
            // 迷你窗又出唔到，卡喺中間。
            _mini = new MiniWindow(this);
            MiniWindow mini = _mini;
            mini.Loaded += (_, _) => HookAppCommand(mini);
            SetMiniLyricsWanted(mini.LyricsOpen);
            mini.SyncFromMain();
            mini.Show();
        }
        _mini.Activate();
        Hide();
    }

    public void RestoreFromMini()
    {
        if (_mainClosed)
        {
            // 主窗已關閉但迷你窗仲喺度／程序未死：已關閉
            // 視窗 Show 唔返，唯一出路係重砌一個新主窗，
            // 唔好俾用戶鎖死喺迷你窗連主畫面都返唔到。
            // 正常路徑主窗 Closing 會真關迷你窗退出程序，
            // 呢度只係殭屍狀態嘅逃生門。
            App.IsShuttingDown = false;
            CloseMiniForExit();
            var window = new MainWindow();
            Application.Current.MainWindow = window;
            window.Show();
            window.Activate();
            return;
        }
        // 同 ShowMainWindow 共用：還原最小化都包埋，唔好
        // 主窗 Show 完仲係最小化，用戶以為返唔到主畫面。
        ShowMainWindow();
    }

    // ---------- 俾迷你視窗用嘅公開入口 ----------
    public void TogglePlayPause() => PlayButton_Click(this, new RoutedEventArgs());

    public void PlayRelativePublic(int delta) => PlayRelative(delta);

    public double CurrentSeekFraction()
    {
        // 切歌預備期間畫面已係新歌由頭計，唔好用舊歌位置。
        if (_seekPreparing && _preparingTrack != null
            && _preparingTrack != _current) return 0;
        double dur = CurrentRelDuration();
        return dur > 0 ? Math.Clamp(CurrentRelSecs() / dur, 0, 1) : 0;
    }

    public void SeekToFraction(double fraction)
    {
        var seekTrack = _seekPreparing ? _preparingTrack : _current;
        if (seekTrack == null) return;
        double dur = _seekPreparing
            ? seekTrack.DurationSecs : CurrentRelDuration();
        if (dur <= 0) return;
        SeekTo(fraction * dur + (seekTrack.CueStartSecs ?? 0));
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
