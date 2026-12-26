using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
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

    protected override void OnStartup(StartupEventArgs e)
    {
        // Velopack 安裝/更新/解除安裝 hook：必須最先行，唔係安裝時會開錯視窗。
        // 單一實例檢查要喺 Velopack 之後：安裝 hook 程序會即刻結束，
        // 唔應該攞住 Mutex 阻住真正嗰個實例。
        VelopackApp.Build().Run();
        // 明確 AUMID：俾 Windows 一個穩定程式身份，SMTC 媒體工作階段
        // 先會正確註冊同被系統選中做目前媒體 session（背景媒體鍵靠佢，
        // 唔靠視窗焦點；冇 AUMID 嗰陣 session 身份唔穩，背景派唔到鍵，
        // 只剩 WM_APPCOMMAND 喺前景視窗先收到）。
        try { SetCurrentProcessExplicitAppUserModelID("ark1k.MusicPlayerNative"); }
        catch { /* 設定失敗唔阻啟動 */ }

        if (!TryBecomeSingleInstance(e.Args))
        {
            // 已經有實例行緊，啱啱已經通知佢聚焦。唔好俾 StartupUri
            // 再開一個 MainWindow 出嚟，直接結束呢個程序。
            StartupUri = null;
            Shutdown();
            return;
        }
        StartActivationPipeServer();
        RoundedCoverClip.Register();
        base.OnStartup(e);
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

        // 等咗約 5 秒都攞唔到 Mutex 又通知唔到：對方可能卡死。
        // 寧願結束都唔開第二個視窗（兩個實例一齊寫設定/播歌更差），
        // 用戶再撳多次圖標就得。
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
                    string? line;
                    // 上限 64 行，防有人亂塞嘢入管道塞爆記憶體。
                    while (lines.Count < 64
                           && (line = await reader.ReadLineAsync(token)) != null)
                        lines.Add(line);
                    if (lines.Count > 0 && lines[0] == "activate")
                    {
                        string[] args = lines.Skip(1).ToArray();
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
