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
    // 最近一次捷徑更新結果（診斷用，唔再靜默失敗唔知衰乜）。
    public static string LastResult { get; private set; } = "";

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

            // 改 .lnk 經 COM，要 STA；放背景執行緒做，唔卡 UI
            // （開始選單遞迴掃 .lnk 可能幾百個）。舊版未寫就鎖
            // _appliedKey，寫失敗成個程序唔再試，桌面永遠 generic
            // 藍格；而家寫完回讀驗證成功先鎖，失敗下次套用再試。
            var thread = new Thread(() =>
            {
              // 背景 Thread 未捕捉例外會終止成個程序（beta1.25 開唔到
              // 候選根源之一：捷徑列舉途中 IO 錯誤穿過線程入口）。
              // 成段包住，失敗只記錄唔殺程式。
              try
              {
                (int found, int updated, string detail) =
                    UpdateShortcuts(iconFile);
                LastResult = detail;
                lock (Gate)
                {
                    // 搵到捷徑但一個都寫唔入 = 失敗，唔鎖 key；
                    // 冇捷徑（未裝/刪咗）唔算失敗。
                    _appliedKey = found == 0 || updated > 0 ? key : null;
                }
                // 捷徑指住新圖先清舊圖檔；舊版生成完即刪舊 hash，
                // 寫入失敗嗰陣捷徑指住已刪檔案，變 generic 藍格。
                if (iconFile != null && updated > 0)
                    CleanupOldIconFiles(iconFile);
                WriteDiagnosticLog(detail);
              }
              catch (Exception ex)
              {
                CrashLog.Write("ShortcutIcon 背景線程", ex);
                lock (Gate) { _appliedKey = null; }
              }
            })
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
    // 一律重新生成標準 .ico：16–128 BMP/DIB、256 PNG 壓縮。
    // 檔名 v2：舊版 PNG 全尺寸檔已存在都唔會再用返。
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
            string iconFile = Path.Combine(dir, $"custom-icon-v2-{hash}.ico");
            if (!File.Exists(iconFile))
            {
                // 一律重新生成標準 .ico（細尺寸 BMP/DIB、256 先 PNG）。
                // 舊版全部尺寸 PNG 壓縮，Explorer 細圖示抽唔到就出
                // generic 藍格；用戶原 .ico 亦可能係嗰種格式。
                byte[] icoBytes = BuildIco(sourcePath);
                if (icoBytes.Length == 0) return null;
                // 先寫暫存再改名，唔好俾 Explorer 讀到寫一半嘅檔。
                string tmp = iconFile + ".tmp";
                File.WriteAllBytes(tmp, icoBytes);
                File.Move(tmp, iconFile, overwrite: true);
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
            // 256 先用 PNG 壓縮；細尺寸用 BMP/DIB（Explorer 標準
            // 抽圖路徑，PNG 細圖會抽唔到出 generic 藍格）。
            if (size < 256)
            {
                pngs.Add((size, BuildDib(source, size)));
                continue;
            }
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


    // 32bpp BMP/DIB icon entry：BITMAPINFOHEADER（高度 x2）+
    // BGRA bottom-up XOR mask + 1bpp AND mask（行 padding 4 byte）。
    private static byte[] BuildDib(BitmapSource source, int size)
    {
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(
            visual, BitmapScalingMode.HighQuality);
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, size, size)));
            double scale = size / (double)Math.Min(
                source.PixelWidth, source.PixelHeight);
            double w = source.PixelWidth * scale;
            double h = source.PixelHeight * scale;
            dc.DrawImage(source, new Rect(
                (size - w) / 2, (size - h) / 2, w, h));
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(size, size, 96, 96,
            PixelFormats.Bgra32);
        rtb.Render(visual);
        int stride = size * 4;
        byte[] pixels = new byte[stride * size];
        rtb.CopyPixels(pixels, stride, 0);
        int andRow = ((size + 31) / 32) * 4;
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        writer.Write(40);                 // BITMAPINFOHEADER size
        writer.Write(size);               // width
        writer.Write(size * 2);           // height (XOR+AND)
        writer.Write((ushort)1);          // planes
        writer.Write((ushort)32);         // bpp
        writer.Write(0);                  // BI_RGB
        writer.Write(stride * size + andRow * size);
        writer.Write(0); writer.Write(0); // ppm
        writer.Write(0); writer.Write(0); // colours
        for (int y = size - 1; y >= 0; y--)
            writer.Write(pixels, y * stride, stride);
        for (int y = size - 1; y >= 0; y--)
        {
            byte[] row = new byte[andRow];
            for (int x = 0; x < size; x++)
            {
                if (pixels[y * stride + x * 4 + 3] < 16)
                    row[x / 8] |= (byte)(0x80 >> (x % 8));
            }
            writer.Write(row);
        }
        writer.Flush();
        return ms.ToArray();
    }

    private static void CleanupOldIconFiles(string keep)
    {
        try
        {
            string dir = Path.GetDirectoryName(keep) ?? "";
            foreach (string old in Directory.EnumerateFiles(
                         dir, "custom-icon-*.ico"))
            {
                if (!string.Equals(old, keep,
                        StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(old); } catch { }
                }
            }
        }
        catch { }
    }

    private static void WriteDiagnosticLog(string detail)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData),
                "Music Player Native");
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, "shortcut-icon.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {detail}");
        }
        catch { }
    }

    // ---------- 捷徑更新（STA 背景執行緒） ----------
    private static (int Found, int Updated, string Detail)
        UpdateShortcuts(string? iconFile)
    {
        string exePath = Environment.ProcessPath ?? "";
        string exeName = Path.GetFileName(exePath);
        int found = 0, updated = 0;
        var notes = new List<string>();
        // 名啱嘅捷徑排先（桌面嗰個即刻改到），其餘照掃，
        // 用戶改咗名嘅捷徑靠目標路徑認返。
        var candidates = CandidateShortcuts()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(f => Path.GetFileName(f).Contains(
                "Music Player Native", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (string lnk in candidates)
        {
            try
            {
                (bool ours, bool ok, string note) =
                    UpdateOneShortcut(lnk, exeName, iconFile);
                if (!ours) continue;
                found++;
                if (ok) updated++;
                else notes.Add($"{lnk}: {note}");
            }
            catch (Exception ex)
            {
                notes.Add($"{lnk}: {ex.GetType().Name}");
            }
        }
        if (updated > 0) NotifyShellAssocChanged();
        string detail =
            $"icon={(iconFile ?? "<default>")} found={found} " +
            $"updated={updated}" +
            (notes.Count > 0 ? " failed=" + string.Join("; ", notes) : "");
        return (found, updated, detail);
    }

    private static IEnumerable<string> CandidateShortcuts()
    {
        // 桌面（用戶＋公用）只掃頂層；開始選單程式集遞迴掃，
        // Velopack 捷徑放 Programs 根目錄，用戶自己搬去子資料夾
        // 都搵得返。
        (Environment.SpecialFolder Folder, bool Recursive)[] roots =
        {
            (Environment.SpecialFolder.DesktopDirectory, false),
            (Environment.SpecialFolder.Desktop, false),
            (Environment.SpecialFolder.CommonDesktopDirectory, false),
            (Environment.SpecialFolder.Programs, true),
            (Environment.SpecialFolder.CommonPrograms, true),
        };
        // OneDrive 桌面重定向、用戶桌面、工作列釘選捷徑一齊掃：
        // 桌面圖示可能喺 OneDrive 資料夾，SpecialFolder 未必指啱。
        var extraRoots = new List<string>();
        string profile = Environment.GetFolderPath(
            Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0)
            extraRoots.Add(Path.Combine(profile, "Desktop"));
        string? oneDrive = Environment.GetEnvironmentVariable("OneDrive");
        if (!string.IsNullOrEmpty(oneDrive))
            extraRoots.Add(Path.Combine(oneDrive, "Desktop"));
        string appData = Environment.GetFolderPath(
            Environment.SpecialFolder.ApplicationData);
        if (appData.Length > 0)
            extraRoots.Add(Path.Combine(appData, "Microsoft",
                "Internet Explorer", "Quick Launch",
                "User Pinned", "TaskBar"));
        foreach (string extra in extraRoots)
        {
            if (!Directory.Exists(extra)) continue;
            IEnumerable<string> extraFiles;
            try
            {
                extraFiles = Directory.EnumerateFiles(extra, "*.lnk",
                    SearchOption.TopDirectoryOnly).ToList();
            }
            catch { continue; }
            foreach (string file in extraFiles)
                yield return file;
        }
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
                        : SearchOption.TopDirectoryOnly).ToList();
            }
            catch
            {
                continue;
            }
            foreach (string file in files)
                yield return file;
        }
    }

    // 回傳 (係咪本程式捷徑, 係咪寫入並回讀驗證成功, 失敗原因)。
    private static (bool Ours, bool Ok, string Note) UpdateOneShortcut(
        string lnkPath, string exeName, string? iconFile)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var linkType = Type.GetTypeFromCLSID(
                new Guid("00021401-0000-0000-C000-000000000046"));
            if (linkType == null) return (false, false, "no ShellLink");
            object? instance = Activator.CreateInstance(linkType);
            if (instance is not IShellLinkW link
                || instance is not IPersistFile persist)
                return (false, false, "no IShellLinkW");
            try
            {
                // STGM_READWRITE 先，唔得先 STGM_READ；舊版淨用 0，
                // 部份捷徑 Save 會俾拒又靜默跳過。
                int hr = persist.Load(lnkPath, 0x00000002);
                if (hr != 0) hr = persist.Load(lnkPath, 0);
                if (hr != 0) return (false, false, $"Load hr={hr:X8}");
                var target = new StringBuilder(1024);
                link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                string targetPath = target.ToString();
                // 只改指向本程式嘅捷徑：目標檔名相同、喺 Velopack
                // 安裝資料夾、或者捷徑名啱而目標指住安裝資料夾/
                // 目標讀唔到（stub 更新後路徑變咗嗰種）。
                bool nameMatch = Path.GetFileName(lnkPath).Contains(
                    "Music Player Native",
                    StringComparison.OrdinalIgnoreCase);
                bool ours = exeName.Length > 0
                    && string.Equals(Path.GetFileName(targetPath), exeName,
                        StringComparison.OrdinalIgnoreCase);
                ours |= targetPath.Contains(@"\MusicPlayerNative\",
                    StringComparison.OrdinalIgnoreCase);
                ours |= nameMatch && (targetPath.Length == 0
                    || targetPath.Contains("MusicPlayerNative",
                        StringComparison.OrdinalIgnoreCase));
                if (!ours) return (false, false, "");
                // 清除自訂圖標：指返目標 exe（而家 exe 有靚 default
                // icon），只還原之前俾我哋改過嘅，用戶手改唔洗走。
                string location = iconFile ?? targetPath;
                if (location.Length == 0)
                    return (true, false, "no target for default");
                var current = new StringBuilder(1024);
                link.GetIconLocation(current, current.Capacity,
                    out int index);
                if (iconFile == null
                    && !current.ToString().Contains(
                        @"\Music Player Native\icons\custom-icon-",
                        StringComparison.OrdinalIgnoreCase))
                    return (true, true, "already default");
                if (index == 0 && string.Equals(current.ToString(),
                        location, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(location))
                    return (true, true, "already set");
                hr = link.SetIconLocation(location, 0);
                if (hr != 0) return (true, false, $"SetIcon hr={hr:X8}");
                hr = persist.Save(lnkPath, true);
                if (hr != 0) return (true, false, $"Save hr={hr:X8}");
                persist.SaveCompleted(lnkPath);
                NotifyShellItemChanged(lnkPath);
                // 回讀驗證：重新載入確認 IconLocation 真係寫咗，
                // 唔再 code 有就算數。
                if (VerifyIconLocation(lnkPath, location))
                    return (true, true, "");
                if (attempt == 1)
                    return (true, false, "verify mismatch");
            }
            finally
            {
                Marshal.ReleaseComObject(instance);
            }
        }
        return (true, false, "verify mismatch");
    }

    private static bool VerifyIconLocation(string lnkPath, string location)
    {
        var linkType = Type.GetTypeFromCLSID(
            new Guid("00021401-0000-0000-C000-000000000046"));
        if (linkType == null) return false;
        object? instance = Activator.CreateInstance(linkType);
        if (instance is not IShellLinkW link
            || instance is not IPersistFile persist)
            return false;
        try
        {
            if (persist.Load(lnkPath, 0) != 0) return false;
            var current = new StringBuilder(1024);
            link.GetIconLocation(current, current.Capacity, out int index);
            return index == 0 && string.Equals(current.ToString(),
                location, StringComparison.OrdinalIgnoreCase);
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
        const uint SHCNF_FLUSH = 0x1000;
        IntPtr ptr = Marshal.StringToHGlobalUni(path);
        try
        {
            SHChangeNotify(SHCNE_UPDATEITEM,
                SHCNF_PATHW | SHCNF_FLUSH, ptr, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    // 強制 Explorer 刷新圖示快取，桌面即刻重畫新圖，
    // 唔使重開檔案總管/重開機。
    private static void NotifyShellAssocChanged()
    {
        const int SHCNE_ASSOCCHANGED = 0x08000000;
        const uint SHCNF_IDLIST = 0x0000;
        const uint SHCNF_FLUSH = 0x1000;
        SHChangeNotify(SHCNE_ASSOCCHANGED,
            SHCNF_IDLIST | SHCNF_FLUSH, IntPtr.Zero, IntPtr.Zero);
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
