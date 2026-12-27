using System.IO;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Media;
using Windows.Storage.Streams;

namespace MusicPlayerNative;

// Windows SMTC 媒體鍵：系統按目前播放工作階段分派，唔全域搶鍵。
// 工作階段淨係播放中先啟用；暫停、未播過、無歌嗰陣即停用，
// 將媒體鍵放返俾其他程式，返嚟再播先重新啟用，唔霸住系統。
// 桌面程式要經 ISystemMediaTransportControlsInterop::GetForWindow(hwnd)
// 攞 controls（GetForCurrentView 只限 UWP）。失敗靜默，唔阻啟動。
public sealed class SmtcControls
{
    // .NET 8 內建 COM 封送唔支援 IInspectable：將 factory 指標
    // Marshal.GetObjectForIUnknown 再 cast 去 ComImport 介面會拋
    // 「Marshalling as IInspectable is not supported」。
    // 正確做法係唔經受控 COM 封送，直接經 vtable 呼叫原生方法：
    // ISystemMediaTransportControlsInterop 繼承 IInspectable
    // （IUnknown 3 格 + IInspectable 3 格），GetForWindow 係第 7 格
    // （索引 6），原生簽名 HRESULT GetForWindow(HWND, REFIID, void**)。
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetForWindowDelegate(IntPtr thisPtr, IntPtr appWindow,
        ref Guid riid, out IntPtr controls);

    [DllImport("combase.dll")]
    private static extern int RoInitialize(uint initType);

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    private SystemMediaTransportControls? _controls;
    private string _lastMetaKey = "";
    private bool? _lastPlaying;
    private bool _sessionEnabled;

    // 診斷：Init 失敗原因唔再靜默吞，俾狀態列顯示截圖判斷。
    public bool IsInitialized => _controls != null;
    public string LastError { get; private set; } = "";

    public event Action<string>? ButtonPressed;
    public event Action<double>? SeekRequested;

    public bool Init(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) { LastError = "視窗未準備好"; return false; }
            // WinRT 公寓初始化（單執行緒）：WPF STA 通常已初始化，
            // S_FALSE（1）同 RPC_E_CHANGED_MODE 都當已就緒，唔阻落去。
            RoInitialize(0);
            const string className = "Windows.Media.SystemMediaTransportControls";
            int hrCreate = WindowsCreateString(className, className.Length, out IntPtr hstr);
            if (hrCreate != 0) { LastError = $"系統媒體控制註冊失敗（0x{hrCreate:X8}）"; return false; }
            try
            {
                var iidInterop = new Guid("DDb0472D-C911-4A1F-86D9-DC3D71A95F5A");
                int hrFactory = RoGetActivationFactory(hstr, ref iidInterop, out IntPtr factoryPtr);
                if (hrFactory != 0 || factoryPtr == IntPtr.Zero)
                { LastError = $"系統媒體控制註冊失敗（0x{hrFactory:X8}）"; return false; }
                try
                {
                    // 經 vtable 直接呼叫，唔經受控 IInspectable 封送。
                    IntPtr vtable = Marshal.ReadIntPtr(factoryPtr);
                    IntPtr getForWindowPtr = Marshal.ReadIntPtr(vtable,
                        6 * IntPtr.Size);
                    var getForWindow = Marshal
                        .GetDelegateForFunctionPointer<GetForWindowDelegate>(
                            getForWindowPtr);
                    var iidControls = new Guid("99FA3FF4-1742-42A6-902E-087D41F965EC");
                    int hrControls = getForWindow(factoryPtr, hwnd,
                        ref iidControls, out IntPtr controlsPtr);
                    if (hrControls != 0 || controlsPtr == IntPtr.Zero)
                    { LastError = $"系統媒體控制註冊失敗（0x{hrControls:X8}）"; return false; }
                    try
                    {
                        _controls = WinRT.MarshalInspectable<SystemMediaTransportControls>
                            .FromAbi(controlsPtr);
                    }
                    finally { Marshal.Release(controlsPtr); }
                }
                finally { Marshal.Release(factoryPtr); }
            }
            finally { WindowsDeleteString(hstr); }

            var c = _controls!;
            // 開程式唔好即刻啟用工作階段霸住媒體鍵：未播歌之前停用，
            // 等真係播放（Update playing=true）先啟用俾系統分派。
            _sessionEnabled = true; // 令 SetSessionEnabled 真係寫入停用狀態
            SetSessionEnabled(c, false);
            c.ButtonPressed += (_, args) =>
            {
                string? action = args.Button switch
                {
                    SystemMediaTransportControlsButton.Play => "play",
                    SystemMediaTransportControlsButton.Pause => "pause",
                    SystemMediaTransportControlsButton.Next => "next",
                    SystemMediaTransportControlsButton.Previous => "previous",
                    SystemMediaTransportControlsButton.Stop => "stop",
                    _ => null,
                };
                if (action != null) ButtonPressed?.Invoke(action);
            };
            c.PlaybackPositionChangeRequested += (_, args) =>
            {
                SeekRequested?.Invoke(args.RequestedPlaybackPosition.TotalSeconds);
            };
            LastError = "";
            return true;
        }
        catch (Exception ex)
        {
            // 唔好將英文例外訊息顯示俾用戶，淨係中文＋錯誤碼。
            LastError = ex is COMException com
                ? $"系統媒體控制註冊失敗（0x{com.HResult:X8}）"
                : "系統媒體控制註冊失敗";
            _controls = null;
            return false;
        }
    }

    private static string FileUri(string path)
    {
        // UNC \\server\share\file 要 file://server/share/file，
        // 舊版一律 file:/// 拼出 file:////server，縮圖讀唔到。
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            string[] unc = path[2..].Replace('\\', '/').Split('/');
            if (unc.Length >= 2)
                return "file://" + unc[0] + "/" + string.Join("/",
                    unc.Skip(1).Select(System.Uri.EscapeDataString));
        }
        string[] parts = path.Replace('\\', '/').Split('/');
        for (int i = 1; i < parts.Length; i++)
            parts[i] = System.Uri.EscapeDataString(parts[i]);
        return "file:///" + string.Join("/", parts);
    }

    public void Update(Track? track, bool playing, double posSecs, double durSecs,
        string? coverPath)
    {
        var c = _controls;
        if (c == null) return;
        try
        {
            if (track == null || !playing)
            {
                // 淨係播緊先回應：暫停／無歌即停用工作階段，媒體鍵
                // 交返系統派俾其他 media；返嚟再播 Update 會重新啟用。
                SetSessionEnabled(c, false);
                _lastPlaying = null;
                if (track == null) _lastMetaKey = "";
                return;
            }
            SetSessionEnabled(c, true);
            // metaKey 要包埋標籤同封面檔版本：重新整理改咗標籤、
            // 釘選換咗同路徑封面內容，舊版 key 冇變唔更新 SMTC。
            string coverStamp = "";
            try
            {
                if (!string.IsNullOrEmpty(coverPath))
                {
                    var fi = new FileInfo(coverPath);
                    if (fi.Exists)
                        coverStamp = fi.Length + ":" + fi.LastWriteTimeUtc.Ticks;
                }
            }
            catch { }
            string metaKey = string.Join("|", track.Path, track.Title,
                track.Artist, track.Album, coverPath, coverStamp);
            if (metaKey != _lastMetaKey)
            {
                _lastMetaKey = metaKey;
                var updater = c.DisplayUpdater;
                updater.Type = MediaPlaybackType.Music;
                updater.MusicProperties.Title = track.Title;
                updater.MusicProperties.Artist = track.Artist;
                updater.MusicProperties.AlbumArtist = track.Artist;
                updater.MusicProperties.AlbumTitle = track.Album;
                try
                {
                    updater.Thumbnail = !string.IsNullOrEmpty(coverPath)
                        && File.Exists(coverPath)
                        ? RandomAccessStreamReference.CreateFromUri(
                            new System.Uri(FileUri(coverPath)))
                        : null;
                }
                catch { try { updater.Thumbnail = null; } catch { } }
                updater.Update();
            }
            if (durSecs > 0)
            {
                var props = new SystemMediaTransportControlsTimelineProperties
                {
                    StartTime = TimeSpan.Zero,
                    EndTime = TimeSpan.FromSeconds(durSecs),
                    MinSeekTime = TimeSpan.Zero,
                    MaxSeekTime = TimeSpan.FromSeconds(durSecs),
                    Position = TimeSpan.FromSeconds(Math.Clamp(posSecs, 0, durSecs)),
                };
                c.UpdateTimelineProperties(props);
            }
            if (_lastPlaying != true)
            {
                _lastPlaying = true;
                c.PlaybackStatus = MediaPlaybackStatus.Playing;
            }
        }
        catch { /* SMTC 更新失敗唔阻播放 */ }
    }

    private void SetSessionEnabled(SystemMediaTransportControls c, bool enabled)
    {
        if (_sessionEnabled == enabled) return;
        _sessionEnabled = enabled;
        c.IsPlayEnabled = enabled;
        c.IsPauseEnabled = enabled;
        c.IsNextEnabled = enabled;
        c.IsPreviousEnabled = enabled;
        c.IsStopEnabled = enabled;
        c.IsEnabled = enabled;
        if (!enabled)
            c.PlaybackStatus = MediaPlaybackStatus.Closed;
    }

    // 結束程式／釋放整合嗰陣即刻放返媒體鍵俾系統。
    public void Disable()
    {
        var c = _controls;
        if (c == null) return;
        try { SetSessionEnabled(c, false); } catch { }
        _lastPlaying = null;
    }
}
