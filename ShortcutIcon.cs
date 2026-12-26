using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MusicPlayerNative;

// 自訂程式圖標即時更新桌面同開始選單捷徑。
// 背景：捷徑本身指住 exe 預設圖標，改 window.Icon 只影響標題列/
// 工作列/Alt-Tab，桌面圖示唔會跟；重開檔案總管都唔得，因為 .lnk
// 入面嘅 IconLocation 冇變過。要即時變就要改 .lnk 本身：
//   1. 將自訂圖生成 .ico 放自己 AppData（hash 命名，換圖即換路徑，
//      Explorer 唔會食舊快取）；
//   2. 經 IShellLinkW 改桌面＋開始選單入面指向本程式嘅 .lnk 嘅
//      IconLocation，IPersistFile 存返；
//   3. SHChangeNotify 通知 Explorer 即刻重畫，唔使重開任何嘢。
// 清除自訂圖標時 IconLocation 指返捷徑目標 exe 本身，還原預設。
// 系統匣小圖示唔喺度改：佢係 Integrations 自繪嘅，保留原樣。
// Velopack 更新會重建捷徑（圖標打回原形），所以每次啟動首次套用
// 外觀都會再寫一次；同一個程序入面同一張圖只寫一次，唔重複掃。
public static class ShortcutIcon
{
    // 今次程序已寫入捷徑嘅圖 key（路徑+大小+修改時間 / 清除標記）。
    private static string? _appliedKey;
    private static readonly object Gate = new();

    // 套自訂圖標去捷徑。path 留空 = 還原預設。失敗唔拋例外、
    // 唔阻視窗圖標套用；回傳有冇成功寫到至少一個捷徑
    // （冇捷徑可改都算完成，唔係錯誤）。
    public static void ApplyToShortcuts(string? path)
    {
        try
        {
            string key;
            string? iconFile = null; // null = 還原預設（指返 exe）
            if (string.IsNullOrWhiteSpace(path))
            {
                key = "<default>";
            }
            else
            {
                path = path.Trim();
                if (!File.Exists(path)) return;
                var info = new FileInfo(path);
                key = $"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
                lock (Gate)
                {
                    if (_appliedKey == key) return;
                }
                // 生成 .ico 喺 UI 線程做（WPF imaging），失敗就唔改捷徑，
                // 保留舊圖示好過寫壞。
                iconFile = EnsureIconFile(path);
                if (iconFile == null) return;
            }

            lock (Gate)
            {
                if (_appliedKey == key) return;
                _appliedKey = key;
            }

            // 改 .lnk 經 COM，要 STA；放背景執行緒做，唔卡 UI
            // （開始選單遞迴掃 .lnk 可能幾百個）。
            var thread = new Thread(() => UpdateShortcuts(iconFile))
            {
                IsBackground = true,
                Name = "ShortcutIcon",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch
        {
            // 捷徑更新失敗唔影響播放/視窗圖標，下次啟動再試。
            lock (Gate) { _appliedKey = null; }
        }
    }

    // ---------- .ico 生成 ----------
    // .ico 原檔直接複製（保留全部尺寸）；png/jpg 解碼後生成
    // 16–256 多尺寸 PNG 壓縮 .ico（Vista 之後支援），置中裁正方。
    // 檔名帶內容 hash：換圖 = 新路徑，Explorer 即刻用新圖，
    // 唔會俾同名快取黐住舊圖。
    private static string? EnsureIconFile(string sourcePath)
    {
        try
        {
            byte[] sourceBytes = File.ReadAllBytes(sourcePath);
            string hash = Convert.ToHexString(
                SHA256.HashData(sourceBytes))[..12].ToLowerInvariant();
            string dir = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData),
                "Music Player Native", "icons");
            Directory.CreateDirectory(dir);
            string iconFile = Path.Combine(dir, $"custom-icon-{hash}.ico");
            if (!File.Exists(iconFile))
            {
                byte[] icoBytes = sourcePath.EndsWith(
                        ".ico", StringComparison.OrdinalIgnoreCase)
                    ? sourceBytes
                    : BuildIco(sourcePath);
                if (icoBytes.Length == 0) return null;
                // 先寫暫存再改名，唔好俾 Explorer 讀到寫一半嘅檔。
                string tmp = iconFile + ".tmp";
                File.WriteAllBytes(tmp, icoBytes);
                File.Move(tmp, iconFile, overwrite: true);
            }
            // 清走舊 hash 嘅圖標檔，唔好喺 AppData 堆積。
            foreach (string old in Directory.EnumerateFiles(
                         dir, "custom-icon-*.ico"))
            {
                if (!string.Equals(old, iconFile,
                        StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(old); } catch { }
                }
            }
            return iconFile;
        }
        catch
        {
            return null;
        }
    }

    private static byte[] BuildIco(string sourcePath)
    {
        ImageSource? loaded = Appearance.LoadIconSource(sourcePath);
        if (loaded is not BitmapSource source) return Array.Empty<byte>();

        int[] sizes = { 16, 24, 32, 48, 64, 128, 256 };
        var pngs = new List<(int Size, byte[] Png)>();
        foreach (int size in sizes)
        {
            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(
                visual, BitmapScalingMode.HighQuality);
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.PushClip(new RectangleGeometry(
                    new Rect(0, 0, size, size)));
                double scale = size / (double)Math.Min(
                    source.PixelWidth, source.PixelHeight);
                double w = source.PixelWidth * scale;
                double h = source.PixelHeight * scale;
                dc.DrawImage(source, new Rect(
                    (size - w) / 2, (size - h) / 2, w, h));
                dc.Pop();
            }
            var rtb = new RenderTargetBitmap(size, size, 96, 96,
                PixelFormats.Pbgra32);
            rtb.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            pngs.Add((size, ms.ToArray()));
        }

        using var ico = new MemoryStream();
        using var writer = new BinaryWriter(ico);
        writer.Write((ushort)0);              // reserved
        writer.Write((ushort)1);              // type: icon
        writer.Write((ushort)pngs.Count);
        int offset = 6 + 16 * pngs.Count;
        foreach ((int size, byte[] png) in pngs)
        {
            writer.Write((byte)(size >= 256 ? 0 : size)); // width
            writer.Write((byte)(size >= 256 ? 0 : size)); // height
            writer.Write((byte)0);            // palette count
            writer.Write((byte)0);            // reserved
            writer.Write((ushort)1);          // colour planes
            writer.Write((ushort)32);         // bits per pixel
            writer.Write(png.Length);
            writer.Write(offset);
            offset += png.Length;
        }
        foreach ((_, byte[] png) in pngs)
            writer.Write(png);
        writer.Flush();
        return ico.ToArray();
    }

    // ---------- 捷徑更新（STA 背景執行緒） ----------
    private static void UpdateShortcuts(string? iconFile)
    {
        string exePath = Environment.ProcessPath ?? "";
        string exeName = Path.GetFileName(exePath);
        foreach (string lnk in CandidateShortcuts())
        {
            try
            {
                UpdateOneShortcut(lnk, exeName, iconFile);
            }
            catch
            {
                // 個別捷徑改唔到（權限/損壞）跳過，唔阻其他。
            }
        }
    }

    private static IEnumerable<string> CandidateShortcuts()
    {
        // 桌面（用戶＋公用）只掃頂層；開始選單程式集遞迴掃，
        // Velopack 捷徑放 Programs 根目錄，用戶自己搬去子資料夾
        // 都搵得返。
        (Environment.SpecialFolder Folder, bool Recursive)[] roots =
        {
            (Environment.SpecialFolder.DesktopDirectory, false),
            (Environment.SpecialFolder.CommonDesktopDirectory, false),
            (Environment.SpecialFolder.Programs, true),
            (Environment.SpecialFolder.CommonPrograms, true),
        };
        foreach ((Environment.SpecialFolder folder, bool recursive) in roots)
        {
            string root = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.lnk",
                    recursive
                        ? SearchOption.AllDirectories
                        : SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }
            foreach (string file in files)
                yield return file;
        }
    }

    private static void UpdateOneShortcut(
        string lnkPath, string exeName, string? iconFile)
    {
        var linkType = Type.GetTypeFromCLSID(
            new Guid("00021401-0000-0000-C000-000000000046"));
        if (linkType == null) return;
        object? instance = Activator.CreateInstance(linkType);
        if (instance is not IShellLinkW link
            || instance is not IPersistFile persist)
            return;
        try
        {
            if (persist.Load(lnkPath, 0) != 0) return;
            var target = new StringBuilder(1024);
            if (link.GetPath(target, target.Capacity,
                    IntPtr.Zero, 0) != 0)
                return;
            string targetPath = target.ToString();
            // 只改指向本程式嘅捷徑：目標檔名相同，或者喺
            // Velopack 安裝資料夾入面（stub 同 current 子目錄都計）。
            bool ours = exeName.Length > 0
                && string.Equals(Path.GetFileName(targetPath), exeName,
                    StringComparison.OrdinalIgnoreCase);
            ours |= targetPath.Contains(@"\MusicPlayerNative\",
                StringComparison.OrdinalIgnoreCase);
            if (!ours) return;

            // 清除自訂圖標：指返目標 exe 本身，還原預設圖示。
            // 但只還原之前俾我哋改過嘅（指住 AppData 生成 .ico）；
            // 用戶自己手改嘅捷徑圖示唔好喺啟動時洗走。
            string location = iconFile ?? targetPath;
            var current = new StringBuilder(1024);
            link.GetIconLocation(current, current.Capacity, out int index);
            if (iconFile == null
                && !current.ToString().Contains(
                    @"\Music Player Native\icons\custom-icon-",
                    StringComparison.OrdinalIgnoreCase))
                return;
            if (index == 0 && string.Equals(current.ToString(), location,
                    StringComparison.OrdinalIgnoreCase))
                return; // 已經係呢張圖，唔重寫唔通知
            if (link.SetIconLocation(location, 0) != 0) return;
            if (persist.Save(lnkPath, true) != 0) return;
            NotifyShellItemChanged(lnkPath);
        }
        finally
        {
            Marshal.ReleaseComObject(instance);
        }
    }

    // 通知 Explorer 呢個捷徑變咗，即刻重畫桌面/開始選單圖示，
    // 唔使重開檔案總管。
    private static void NotifyShellItemChanged(string path)
    {
        const int SHCNE_UPDATEITEM = 0x00002000;
        const uint SHCNF_PATHW = 0x0005;
        IntPtr ptr = Marshal.StringToHGlobalUni(path);
        try
        {
            SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, ptr, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(
        int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    // ---------- COM 介面（經典 COM，非 WinRT，.NET 內建封送支援） ----------
    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig]
        int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile,
            int cch, IntPtr pfd, uint fFlags);
        [PreserveSig]
        int GetIDList(out IntPtr ppidl);
        [PreserveSig]
        int SetIDList(IntPtr pidl);
        [PreserveSig]
        int GetDescription(
            [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName,
            int cch);
        [PreserveSig]
        int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig]
        int GetWorkingDirectory(
            [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir,
            int cch);
        [PreserveSig]
        int SetWorkingDirectory(
            [MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        [PreserveSig]
        int GetArguments(
            [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs,
            int cch);
        [PreserveSig]
        int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        [PreserveSig]
        int GetHotkey(out short pwHotkey);
        [PreserveSig]
        int SetHotkey(short wHotkey);
        [PreserveSig]
        int GetShowCmd(out int piShowCmd);
        [PreserveSig]
        int SetShowCmd(int iShowCmd);
        [PreserveSig]
        int GetIconLocation(
            [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath,
            int cch, out int piIcon);
        [PreserveSig]
        int SetIconLocation(
            [MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        [PreserveSig]
        int SetRelativePath(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        [PreserveSig]
        int Resolve(IntPtr hwnd, uint fFlags);
        [PreserveSig]
        int SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("0000010B-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        // IPersist
        [PreserveSig]
        int GetClassID(out Guid pClassID);
        // IPersistFile
        [PreserveSig]
        int IsDirty();
        [PreserveSig]
        int Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName,
            uint dwMode);
        [PreserveSig]
        int Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName,
            [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        [PreserveSig]
        int SaveCompleted(
            [MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        [PreserveSig]
        int GetCurFile(out IntPtr ppszFileName);
    }
}
