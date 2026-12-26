using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MusicPlayerNative;

// 低階鍵盤 hook 後備：SMTC session 喺部分 Windows 環境派唔到鍵
// （實機 beta1.12 前景背景都唔得），WM_APPCOMMAND 又只去前景視窗。
// 呢個 hook 只截四個媒體鍵（VK_MEDIA_*），其他鍵原樣放行，
// 唔影響打字；截到媒體鍵就吞咗佢，免其他程式同時收到。
// 同 SMTC 同時觸發靠 HandleMediaKey 400ms 去重。
public sealed class MediaKeyHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;

    private const int VK_MEDIA_NEXT_TRACK = 0xB0;
    private const int VK_MEDIA_PREV_TRACK = 0xB1;
    private const int VK_MEDIA_STOP = 0xB2;
    private const int VK_MEDIA_PLAY_PAUSE = 0xB3;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam,
        IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook,
        LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode,
        IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    private LowLevelKeyboardProc? _proc; // 保持引用，免 GC 回收
    private IntPtr _hook = IntPtr.Zero;

    public event Action<string>? MediaKeyPressed;
    public bool IsInstalled => _hook != IntPtr.Zero;
    public string LastError { get; private set; } = "";

    public bool Install()
    {
        if (_hook != IntPtr.Zero) return true;
        _proc = HookCallback;
        using var process = Process.GetCurrentProcess();
        using var module = process.MainModule;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc,
            GetModuleHandle(module?.ModuleName), 0);
        if (_hook == IntPtr.Zero)
        {
            LastError = $"SetWindowsHookEx 失敗（{Marshal.GetLastWin32Error()}）";
            return false;
        }
        LastError = "";
        return true;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0
            && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
        {
            var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            string? action = (int)info.VkCode switch
            {
                VK_MEDIA_NEXT_TRACK => "next",
                VK_MEDIA_PREV_TRACK => "previous",
                VK_MEDIA_STOP => "stop",
                VK_MEDIA_PLAY_PAUSE => "playpause",
                _ => null,
            };
            if (action != null)
            {
                MediaKeyPressed?.Invoke(action);
                return (IntPtr)1; // 吞咗媒體鍵，唔再派俾其他程式
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
        _proc = null;
    }
}
