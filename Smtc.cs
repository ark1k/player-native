using System.IO;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Media;
using Windows.Storage.Streams;

namespace MusicPlayerNative;

// Windows SMTC 媒體鍵：系統按目前播放工作階段分派，唔全域搶鍵。
// 桌面程式要經 ISystemMediaTransportControlsInterop::GetForWindow(hwnd)
// 攞 controls（GetForCurrentView 只限 UWP）。失敗靜默，唔阻啟動。
public sealed class SmtcControls
{
    [ComImport]
    [Guid("DDb0472D-C911-4A1F-86D9-DC3D71A95F5A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    private interface ISystemMediaTransportControlsInterop
    {
        IntPtr GetForWindow(IntPtr appWindow, ref Guid riid);
    }

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    private SystemMediaTransportControls? _controls;
    private string _lastMetaKey = "";

    public event Action<string>? ButtonPressed;
    public event Action<double>? SeekRequested;

    public bool Init(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return false;
            const string className = "Windows.Media.SystemMediaTransportControls";
            if (WindowsCreateString(className, className.Length, out IntPtr hstr) != 0)
                return false;
            try
            {
                var iidInterop = new Guid("DDb0472D-C911-4A1F-86D9-DC3D71A95F5A");
                if (RoGetActivationFactory(hstr, ref iidInterop, out IntPtr factoryPtr) != 0
                    || factoryPtr == IntPtr.Zero)
                    return false;
                try
                {
                    var interop = (ISystemMediaTransportControlsInterop)
                        Marshal.GetObjectForIUnknown(factoryPtr);
                    var iidControls = new Guid("99FA3FF4-1742-42A6-902E-087D41F965EC");
                    IntPtr controlsPtr = interop.GetForWindow(hwnd, ref iidControls);
                    if (controlsPtr == IntPtr.Zero) return false;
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
            // 未有歌之前唔啟用工作階段，第一次有歌先出現（跟舊版）。
            c.IsEnabled = false;
            c.IsPlayEnabled = true;
            c.IsPauseEnabled = true;
            c.IsNextEnabled = true;
            c.IsPreviousEnabled = true;
            c.IsStopEnabled = true;
            c.PlaybackStatus = MediaPlaybackStatus.Stopped;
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
                SeekRequested?.Invoke(args.RequestedPlaybackPosition.TotalSeconds);
            return true;
        }
        catch
        {
            _controls = null;
            return false;
        }
    }

    private static string FileUri(string path)
    {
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
            if (track == null)
            {
                c.IsEnabled = false;
                c.PlaybackStatus = MediaPlaybackStatus.Stopped;
                _lastMetaKey = "";
                return;
            }
            string metaKey = $"{track.Path}|{coverPath}";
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
                            new Windows.Foundation.Uri(FileUri(coverPath)))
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
            c.IsEnabled = true;
            c.PlaybackStatus = playing
                ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
        }
        catch { /* SMTC 更新失敗唔阻播放 */ }
    }
}
