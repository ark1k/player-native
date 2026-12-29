using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Velopack;

namespace MusicPlayerNative;

public partial class App : Application
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    // ---------- 單一實例 ----------
    // Mutex 判斷係咪已經有一個實例行緊；命名管道俾第二次啟動通知
    // 第一個實例「聚焦返已開視窗」，順便傳埋啟動參數（例如拖入嘅
    // 檔案路徑，日後要用唔使改協定）。第二次啟動唔開新視窗，
    // 通知完就自己結束。
    // 名用 AUMID 做前綴，同其他程式唔撞；Local\ = 同一個登入工作階段
    // 先算同一實例（唔同 Windows 用戶各自開一個，互不干擾）。
    private const string SingleInstanceMutexName =
        @"Local\ark1k.MusicPlayerNative.SingleInstance";
    private const string SingleInstancePipeName =
        "ark1k.MusicPlayerNative.Activate";

    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstance;
    private CancellationTokenSource? _pipeServerCts;

    // 第二次啟動通知到達（已切返 UI 線程）。有訂閱者就交俾佢處理
    // （例如主視窗收埋迷你播放器再 Show）；冇訂閱者就用預設聚焦。
    // 參數係第二次啟動嘅命令列參數。
    public static event Action<string[]>? SecondInstanceActivated;

    // 程式真係退出緊（系統匣結束／更新重開／主視窗關閉／
    // Windows 登出）：迷你視窗 Closing 見到呢個標記就唔好
    // 取消關閉還原主視窗，唔係 Shutdown 會俾佢擋住，程序
    // 留喺迷你狀態死唔去，重開捷徑又只係通知舊程序，
    // 主畫面永遠返唔到出嚟。
    public static bool IsShuttingDown { get; set; }

    // UI 線程未捕捉例外計數：偶發一次記錄低照行（唔好成個程式死），
    // 短時間連續爆就係死循環，記錄後結束並話俾用戶知睇邊度。
    private int _uiExceptionCount;
    private DateTime _uiExceptionWindowStart = DateTime.MinValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Tab 選取虛線框全部取消：每個 Control 載入嗰陣將
        // FocusVisualStyle 換做空模板樣式（本機值壓過任何
        // style/模板預設，連 code 砌嘅控件、右鍵選單、模板
        // 入面嘅部件都包；掣本身喺 App.xaml 隱含樣式亦有
        // 同一 setter 雙保險）。之前 set 做 null，用戶部機
        // 撳歌詞掣虛線框照出——null 唔係冇裝飾，係用返
        // 主題預設虛線框，空模板先真係冇。撳掣、方向鍵
        // 選歌、撳入輸入框打字照舊，只係唔再出虛線框。
        // Tab 移動焦點本身喺 MainWindow/MiniWindow 根節點用
        // KeyboardNavigation.TabNavigation=None 停咗。
        var noFocusVisual =
            Resources["NoFocusVisualStyle"] as Style;
        EventManager.RegisterClassHandler(typeof(Control),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Control control && noFocusVisual != null)
                    control.FocusVisualStyle = noFocusVisual;
            }));
        // 舊編碼歌詞檔（GBK/Big5/Shift-JIS）解碼要註冊碼頁，
        // 對齊舊版 decode_text_bytes。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        // 全域例外記錄最先裝：之後任何啟動步驟拋例外都有 crash.log，
        // 唔再靜默死到用戶只知「開唔到」。
        DispatcherUnhandledException += (_, args) =>
        {
            CrashLog.Write("DispatcherUnhandledException", args.Exception);
            DateTime now = DateTime.UtcNow;
            if (now - _uiExceptionWindowStart > TimeSpan.FromSeconds(10))
            {
                _uiExceptionWindowStart = now;
                _uiExceptionCount = 0;
            }
            if (++_uiExceptionCount <= 5)
            {
                args.Handled = true; // 偶發例外唔殺成個程式
                return;
            }
            MessageBox.Show(
                "程式多次發生錯誤，已記錄至：\n" + CrashLog.LogPath +
                "\n請將此檔案截圖或傳送給開發者跟進。",
                "Music Player Native", MessageBoxButton.OK,
                MessageBoxImage.Error);
            IsShuttingDown = true;
            Shutdown();
        };
        SessionEnding += (_, _) => IsShuttingDown = true;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            CrashLog.Write("AppDomain.UnhandledException",
                args.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException +=
            (_, args) =>
            {
                CrashLog.Write("UnobservedTaskException", args.Exception);
                args.SetObserved();
            };

        // Velopack 安裝/更新/解除安裝 hook：必須最先行，唔係安裝時會開錯視窗。
        // 單一實例檢查要喺 Velopack 之後：安裝 hook 程序會即刻結束，
        // 唔應該攞住 Mutex 阻住真正嗰個實例。
        // 唔俾 Velopack 喺啟動時自動套用待套用更新包：套用失敗嘅包
        // 卡喺 packages\ 入面會令每次撳捷徑都入 updater 又出返嚟、
        // 永遠開唔到視窗，重開機都唔好。更新一律經 CheckForUpdatesAsync
        // 下載完 WaitExitThenApplyUpdates 套用，唔靠 startup auto-apply。
        VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        // 明確 AUMID：俾 Windows 一個穩定程式身份，SMTC 媒體工作階段
        // 先會正確註冊同被系統選中做目前媒體 session（背景媒體鍵靠佢，
        // 唔靠視窗焦點；冇 AUMID 嗰陣 session 身份唔穩，背景派唔到鍵，
        // 只剩 WM_APPCOMMAND 喺前景視窗先收到）。
        try { SetCurrentProcessExplicitAppUserModelID("ark1k.MusicPlayerNative"); }
        catch { /* 設定失敗唔阻啟動 */ }

        if (!TryBecomeSingleInstance(e.Args))
        {
            // 已經有實例行緊，啱啱已經通知佢聚焦（或對方卡死，
            // TryBecomeSingleInstance 已彈訊息講明點救）。唔開第二個
            // MainWindow，直接結束呢個程序。
            Shutdown();
            return;
        }
        StartActivationPipeServer();
        DeleteInstallRootStub();
        RoundedCoverClip.Register();
        base.OnStartup(e);
        ShowMainWindowWithSafeMode();
    }


    // 出面嗰個啟動器唔要：Velopack 1.2 安裝/更新會喺安裝根
    // 目錄放「Music Player Native.exe」，捷徑照舊開 current
    // 入面主 exe，根目錄嗰個淨係礙眼。啟動嗰陣背景刪走佢；
    // 更新再放返出嚟，下次啟動再刪。只認 Velopack 佈局
    // （主 exe 喺 current 子資料夾、根目錄有 Update.exe），
    // 其他位置運行（開發/便攜）唔郁任何檔。啱啱經佢啟動嗰陣
    // 個檔可能仲俾啟動器程序鎖住，重試幾次等佢退出。
    private static void DeleteInstallRootStub()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                string exeDir = AppContext.BaseDirectory
                    .TrimEnd(Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar);
                if (!string.Equals(Path.GetFileName(exeDir),
                        "current", StringComparison.OrdinalIgnoreCase))
                    return;
                string root = Path.GetDirectoryName(exeDir) ?? "";
                if (root.Length == 0
                    || !File.Exists(Path.Combine(root, "Update.exe")))
                    return;
                string[] stubs =
                {
                    Path.Combine(root, "Music Player Native.exe"),
                    Path.Combine(root, "MusicPlayerNative.exe"),
                };
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    bool anyLeft = false;
                    foreach (string stub in stubs)
                    {
                        try
                        {
                            if (File.Exists(stub)) File.Delete(stub);
                        }
                        catch { anyLeft = true; }
                    }
                    if (!anyLeft) return;
                    await Task.Delay(1000);
                }
            }
            catch { /* 刪唔到唔阻啟動，下次再試 */ }
        });
    }

    // 開主視窗（唔再用 StartupUri，失敗先有得接）：
    // 第一次失敗多數係存低嘅外觀/視窗設定令啟動崩潰（自訂背景、
    // 窗口材質、介面縮放、自訂圖標、視窗尺寸）。備份 settings.ini
    // 之後清走呢批高危 key 用安全模式重試一次；音樂庫、清單、讚好、
    // 音量等唔郁。重試都失敗先彈訊息講明 crash.log 位置。
    private void ShowMainWindowWithSafeMode()
    {
        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            return;
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainWindow 首次啟動失敗，進入安全模式", ex);
        }

        string? backup = AppSettings.BackupSettingsFile();
        AppSettings.Remove(
            "bgMode", "bgImage", "bgColor", "bgDarkness", "bgBlur",
            "bgOpacity", "bgFit", "windowMaterial", "uiScale",
            "appIcon", "customIcon", "iconPath", "accentColor",
            "winWidth", "winHeight", "winLeft", "winTop", "winState",
            "miniLeft", "miniTop",
            "uiVersionV16", "uiVersion", "animations", "animSpeed",
            "frostedGlass", "animatedBg", "animatedBgSpeed", "theme", "uiFont",
            "searchCentered", "sidebarCollapsed", "rightPanel",
            "mainView", "lyricsVisible", "spectrum", "coverRotate",
            "accentFromCover", "accentFromCoverXp", "paletteFromCover");
        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.Show();
            MessageBox.Show(
                "先前的外觀設定導致程式無法開啟，已以安全模式啟動" +
                "（背景、材質、縮放、圖標已還原預設，音樂庫與播放清單不受影響）。" +
                (backup != null ? $"\n舊設定已備份至：{backup}" : ""),
                "Music Player Native", MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            CrashLog.Write("MainWindow 安全模式啟動仍然失敗", ex);
            MessageBox.Show(
                "程式無法開啟，錯誤已記錄至：\n" + CrashLog.LogPath +
                "\n請重新安裝最新版 Setup（不會刪除音樂庫與設定）；" +
                "如仍無法開啟，請將 crash.log 傳送給開發者。",
                "Music Player Native", MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _pipeServerCts?.Cancel(); } catch { }
        _pipeServerCts?.Dispose();
        _pipeServerCts = null;
        if (_ownsSingleInstance)
        {
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            _ownsSingleInstance = false;
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
        base.OnExit(e);
    }

    // 回傳 true = 呢個程序係唯一實例，可以照常開視窗；
    // false = 已有實例（已通知佢聚焦），呢個程序要結束。
    private bool TryBecomeSingleInstance(string[] args)
    {
        try
        {
            _singleInstanceMutex = new Mutex(false, SingleInstanceMutexName);
        }
        catch
        {
            // Mutex 都開唔到（極罕見）就唔好阻啟動，當單一實例行。
            _singleInstanceMutex = null;
            return true;
        }

        if (TryAcquireMutex(0))
            return true;

        // 已有實例：經管道通知佢聚焦，通知成功就結束。
        if (SignalExistingInstance(args))
            return false;

        // 通知唔到有兩個可能：
        // 1) 第一個實例啱啱啟動，Mutex 攞咗但管道伺服器未開好；
        // 2) 第一個實例啱啱結束緊（例如 Velopack 更新重開，舊程序
        //    未完全退出新程序已經起咗），Mutex 就快釋放。
        // 等一陣輪流試「攞 Mutex」同「通知管道」，唔好即刻放棄，
        // 唔係更新重開嗰陣會變成冇視窗。
        for (int i = 0; i < 20; i++)
        {
            if (TryAcquireMutex(250))
                return true;
            if (SignalExistingInstance(args, connectTimeoutMs: 250))
                return false;
        }

        // 等咗約 5 秒都攞唔到 Mutex 又通知唔到：對方可能卡死/收埋咗
        // 喺系統匣冇反應。舊版靜默結束，用戶只知「撳極都開唔到」。
        // 而家講明點救：先睇系統匣，唔得就工作管理員結束程序再開。
        CrashLog.Write("單一實例通知失敗（舊實例可能卡死）", null);
        MessageBox.Show(
            "程式已在執行但沒有回應（可能已收納至系統匣或已停止回應）。\n" +
            "請先點按右下角系統匣圖示；如仍無回應，請開啟工作管理員" +
            "結束 MusicPlayerNative 後再重新開啟。",
            "Music Player Native", MessageBoxButton.OK,
            MessageBoxImage.Warning);
        return false;
    }

    private bool TryAcquireMutex(int timeoutMs)
    {
        if (_singleInstanceMutex == null) return true;
        try
        {
            _ownsSingleInstance = _singleInstanceMutex.WaitOne(timeoutMs);
        }
        catch (AbandonedMutexException)
        {
            // 上一個實例異常結束冇釋放，WaitOne 拋例外但所有權已轉移。
            _ownsSingleInstance = true;
        }
        catch
        {
            _ownsSingleInstance = false;
        }
        return _ownsSingleInstance;
    }

    // 第二次啟動：連去第一個實例嘅管道，送一行 "activate" 加每行一個
    // 啟動參數。回傳有冇成功送到。
    private static bool SignalExistingInstance(string[] args, int connectTimeoutMs = 2000)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(
                ".", SingleInstancePipeName, PipeDirection.Out);
            pipe.Connect(connectTimeoutMs);
            using var writer = new StreamWriter(pipe, Encoding.UTF8)
            {
                AutoFlush = true,
            };
            writer.WriteLine("activate");
            foreach (string arg in args)
                writer.WriteLine(arg.Replace('\r', ' ').Replace('\n', ' '));
            writer.Flush();
            pipe.WaitForPipeDrain();
            return true;
        }
        catch
        {
            return false;
        }
    }

    // 第一個實例：背景線程開管道伺服器，逐個接第二次啟動嘅通知。
    private void StartActivationPipeServer()
    {
        _pipeServerCts = new CancellationTokenSource();
        CancellationToken token = _pipeServerCts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        SingleInstancePipeName, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(token);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var lines = new List<string>();
                    // 成個連接讀取限 5 秒、每行限 4096 字、上限
                    // 64 行：舊版 ReadLineAsync 無逾時無長度上限，
                    // 連住唔送換行/送超長行可以吊住伺服器同塞爆
                    // 記憶體，之後第二次啟動全部冇反應。
                    using var readCts =
                        CancellationTokenSource.CreateLinkedTokenSource(
                            token);
                    readCts.CancelAfter(TimeSpan.FromSeconds(5));
                    string? line;
                    while (lines.Count < 64
                           && (line = await ReadLineCappedAsync(
                                   reader, 4096, readCts.Token)) != null)
                        lines.Add(line);
                    if (lines.Count > 0 && lines[0] == "activate")
                    {
                        // 只接受存在嘅音訊檔（連 .cue，開碟用）：
                        // 管道係本機任何程序都連到，唔好俾任意
                        // 路徑/資料夾經呢度入音樂庫。
                        string[] args = lines.Skip(1)
                            .Where(a => File.Exists(a)
                                && (LibraryMgmt.IsAudioPath(a)
                                    || LibraryMgmt.IsCuePath(a)))
                            .ToArray();
                        _ = Dispatcher.BeginInvoke(() => OnSecondInstanceActivated(args));
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    // 管道出錯（例如對方連到一半斷開）唔好殺死伺服器，
                    // 等一陣再開下一個。
                    try { await Task.Delay(200, token); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }, token);
    }

    // 逐字讀一行，超過上限即斷（回 null 當連接結束，唔處理
    // 之前讀到嘅半截行以外內容由呼叫方按 activate 判斷）。
    private static async Task<string?> ReadLineCappedAsync(
        StreamReader reader, int maxChars, CancellationToken token)
    {
        var sb = new StringBuilder();
        char[] one = new char[1];
        while (true)
        {
            int n = await reader.ReadAsync(one.AsMemory(), token);
            if (n == 0)
                return sb.Length > 0 ? sb.ToString() : null;
            char c = one[0];
            if (c == '\n')
                return sb.ToString().TrimEnd('\r');
            sb.Append(c);
            if (sb.Length > maxChars) return null;
        }
    }

    private void OnSecondInstanceActivated(string[] args)
    {
        Action<string[]>? handler = SecondInstanceActivated;
        if (handler != null)
        {
            try { handler(args); return; }
            catch { /* 訂閱者出錯就跌返去預設聚焦 */ }
        }
        FocusMainWindow();
    }

    // 預設聚焦：顯示主視窗、還原最小化、帶到前景。
    // 主視窗收埋咗（例如開咗迷你播放器）都會 Show 返出嚟；
    // 想連迷你播放器一齊收埋就訂閱 SecondInstanceActivated 自己處理。
    private void FocusMainWindow()
    {
        Window? window = MainWindow
            ?? Windows.OfType<MainWindow>().FirstOrDefault()
            ?? Windows.OfType<Window>().FirstOrDefault();
        if (window == null) return;
        try
        {
            if (!window.IsVisible) window.Show();
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
            // Activate 喺背景程序通知嘅情況下未必帶到前景，
            // 補一吓 SetForegroundWindow；再唔得就閃工作列圖標提示。
            var helper = new System.Windows.Interop.WindowInteropHelper(window);
            if (helper.Handle != IntPtr.Zero)
                SetForegroundWindow(helper.Handle);
            window.Focus();
        }
        catch { /* 聚焦失敗唔好令程式冧 */ }
    }
}
