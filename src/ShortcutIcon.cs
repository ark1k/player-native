using System.Diagnostics;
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
    // 一次捷徑更新嘅結果，俾設定頁狀態列如實顯示，唔再未寫完
    // 就話「即時更新」用戶見桌面冇轉都唔知衰乜。Message 書面語。
    public sealed record Result(
        bool Complete, int Found, int Updated, string Message);

    // 今次程序已完整寫入全部捷徑嘅圖 key（路徑+大小+修改時間 /
    // 清除標記）。部分失敗/搵唔到捷徑唔鎖，下次套用再試。
    private static string? _appliedKey;
    private static string? _inFlightKey;
    private static string? _lastIncompleteKey;
    private static DateTime _lastIncompleteUtc;
    // 世代號：新一次套用令舊背景工作作廢。舊版冇串行化，啟動
    // 套舊圖嘅線程掃緊開始選單嗰陣用戶揀新圖，兩條線程互寫
    // 同一啲 .lnk，舊線程後完成會寫返舊圖、仲清走新圖檔，
    // 桌面就係冇轉。
    private static int _seq;
    private static readonly object Gate = new();
    private static readonly object WorkGate = new();
    // 最近一次捷徑更新結果（診斷用，唔再靜默失敗唔知衰乜）。
    public static string LastResult { get; private set; } = "";
    // 最近一次 .ico 生成失敗原因（例外類型＋訊息，單行）。
    // 之前 EnsureIconFile 全部例外靜默食晒，診斷淨係得
    // generate=FAIL，完全唔知衰邊度。
    private static string LastGenerateError = "";

    // 套用喺寫捷徑之前失敗（圖檔載入唔到嗰類）都要更新診斷，
    // 唔好留住上次預設結果誤導用戶以為冇揀自訂。
    public static void NoteFailure(string detail)
    {
        LastResult = detail;
        WriteDiagnosticLog(detail);
    }

    // 套自訂圖標去捷徑。path 留空 = 還原預設。失敗唔拋例外、
    // 唔阻視窗圖標套用。onDone 非空 = 用戶喺設定親手揀/還原，
    // 強制重寫＋重通知 Explorer（唔俾去重擋），完成後喺背景
    // 線程回呼，呼叫端自己 marshal 返 UI 線程顯示結果。
    public static void ApplyToShortcuts(string? path,
        Action<Result>? onDone = null)
    {
        bool isDefault = string.IsNullOrWhiteSpace(path);
        try
        {
            string key;
            string? iconFile = null; // null = 還原預設（指返 exe）
            if (isDefault)
            {
                key = "<default>";
            }
            else
            {
                path = path!.Trim();
                if (!File.Exists(path))
                {
                    NoteFailure($"source={path} load=FAIL file-not-found");
                    onDone?.Invoke(new Result(false, 0, 0,
                        "圖標檔案不存在，桌面捷徑未更新"));
                    return;
                }
                var info = new FileInfo(path);
                key = $"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            }
            int seq;
            lock (Gate)
            {
                if (onDone == null)
                {
                    // 非用戶觸發（啟動/改其他外觀設定）：已完整套用、
                    // 做緊、或者啱啱試完未完整（15 秒內唔重掃成個
                    // 開始選單）就唔重複做。
                    if (_appliedKey == key || _inFlightKey == key) return;
                    if (_lastIncompleteKey == key
                        && DateTime.UtcNow - _lastIncompleteUtc
                            < TimeSpan.FromSeconds(15))
                        return;
                }
                seq = ++_seq;
                _inFlightKey = key;
            }
            if (!isDefault)
            {
                // 生成 .ico 喺 UI 線程做（WPF imaging），失敗就唔改
                // 捷徑，保留舊圖示好過寫壞；結果照回報唔靜默。
                iconFile = EnsureIconFile(path!, forceUnique: onDone != null);
                if (iconFile == null)
                {
                    NoteFailure($"source={path} generate=FAIL"
                        + (LastGenerateError.Length > 0
                            ? $" {LastGenerateError}" : ""));
                    lock (Gate)
                    {
                        if (_seq == seq) _inFlightKey = null;
                    }
                    onDone?.Invoke(new Result(false, 0, 0,
                        "圖標檔案讀取失敗，桌面捷徑未更新"));
                    return;
                }
            }

            // 改 .lnk 經 COM，要 STA；放背景執行緒做，唔卡 UI
            // （開始選單遞迴掃 .lnk 可能幾百個）。WorkGate 串行化
            // 全部捷徑寫入，世代過期嘅工作直接作廢，唔寫、唔清
            // 圖檔、唔鎖 key、唔回呼覆寫新結果。
            var thread = new Thread(() =>
            {
              // 背景 Thread 未捕捉例外會終止成個程序（beta1.25 開唔到
              // 候選根源之一：捷徑列舉途中 IO 錯誤穿過線程入口）。
              // 成段包住，失敗只記錄唔殺程式。
              Result? result = null;
              try
              {
                lock (WorkGate)
                {
                    if (Volatile.Read(ref _seq) != seq) return;
                    (int found, int updated, string detail,
                        bool superseded) = UpdateShortcuts(iconFile, seq,
                            userInitiated: onDone != null,
                            sourcePath: isDefault ? null : path);
                    if (superseded) return;
                    LastResult = detail;
                    bool complete = found > 0 && updated == found;
                    lock (Gate)
                    {
                        if (_seq == seq) _inFlightKey = null;
                        if (complete)
                        {
                            _appliedKey = key;
                            _lastIncompleteKey = null;
                        }
                        else
                        {
                            // 部分捷徑寫唔入（例如公用桌面要管理員
                            // 權限）或者一個捷徑都搵唔到：唔鎖 key，
                            // 下次套用再試，唔好開始選單成功就當
                            // 桌面都成功。
                            if (_appliedKey == key) _appliedKey = null;
                            _lastIncompleteKey = key;
                            _lastIncompleteUtc = DateTime.UtcNow;
                        }
                    }
                    // 全部捷徑都指住新圖先清舊圖檔；有捷徑寫唔入
                    // 嗰陣佢可能仲指住舊圖，刪咗就變 generic 藍格。
                    if (iconFile != null && complete)
                        CleanupOldIconFiles(iconFile);
                    WriteDiagnosticLog(detail);
                    result = new Result(complete, found, updated,
                        ComposeMessage(isDefault, found, updated));
                }
              }
              catch (Exception ex)
              {
                CrashLog.Write("ShortcutIcon 背景線程", ex);
                lock (Gate)
                {
                    if (_seq == seq) _inFlightKey = null;
                    _lastIncompleteKey = key;
                    _lastIncompleteUtc = DateTime.UtcNow;
                }
                result = new Result(false, 0, 0,
                    "捷徑圖示更新失敗，詳情見診斷記錄 shortcut-icon.log");
              }
              // 只有最新世代先回呼，舊結果唔覆寫狀態列。
              if (result != null && Volatile.Read(ref _seq) == seq)
                  onDone?.Invoke(result);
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
            lock (Gate) { _inFlightKey = null; }
            onDone?.Invoke(new Result(false, 0, 0,
                "捷徑圖示更新失敗，詳情見診斷記錄 shortcut-icon.log"));
        }
    }

    private static string ComposeMessage(
        bool isDefault, int found, int updated)
    {
        string done = isDefault
            ? "程式圖標已還原預設" : "自訂圖標已套用";
        if (found == 0)
            return $"{done}，但找不到桌面或開始捷徑，未能更新捷徑圖示";
        if (updated == found)
            return $"{done}，桌面同開始捷徑已更新";
        return $"{done}，但有 {found - updated} 個捷徑更新失敗，" +
            "詳情見診斷記錄 shortcut-icon.log";
    }

    // ---------- .ico 生成 ----------
    // 一律重新生成標準 .ico：16–128 BMP/DIB、256 PNG 壓縮。
    // 檔名 v3：v2 檔可能已俾舊版競態刪走一半/寫壞，Explorer
    // 快取亦可能黐住舊路徑；新路徑逼捷徑同快取一齊換新。
    // 檔名帶內容 hash：換圖 = 新路徑，Explorer 即刻用新圖，
    // 唔會俾同名快取黐住舊圖。
    private static string? EnsureIconFile(string sourcePath,
        bool forceUnique = false)
    {
        LastGenerateError = "";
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
            // v4＋每次用戶親手揀都用全新檔名（加時間戳）：beta1.37
            // 用 hash 檔名＋SHChangeNotify，桌面仍然冇轉——Explorer
            // 圖示快取會黐住舊圖檔路徑/捷徑，通知唔保證重抽。
            // 全新路徑令快取冇舊記錄可黐。非用戶觸發（啟動套用）
            // 重用同 hash 既有檔，唔好每次開機都生新檔。
            string? existing = null;
            if (!forceUnique)
            {
                try
                {
                    existing = Directory.EnumerateFiles(
                            dir, $"custom-icon-v4-{hash}-*.ico")
                        .FirstOrDefault(IsValidIcoFile);
                }
                catch { }
            }
            if (existing != null && !CanExtractIcon(existing))
                existing = null; // 舊檔抽唔到就重生，唔好重用壞圖
            string iconFile = existing ?? Path.Combine(dir,
                $"custom-icon-v4-{hash}-{DateTime.UtcNow.Ticks}.ico");
            if (existing == null)
            {
                // 一律重新生成標準 .ico（細尺寸 BMP/DIB、256 先 PNG）。
                // 舊版全部尺寸 PNG 壓縮，Explorer 細圖示抽唔到就出
                // generic 藍格；用戶原 .ico 亦可能係嗰種格式。
                byte[] icoBytes;
                try
                {
                    icoBytes = BuildIco(sourcePath);
                    if (icoBytes.Length == 0)
                        throw new InvalidOperationException(
                            "BuildIco returned empty");
                }
                catch (Exception dibEx)
                {
                    // DIB 版生成出事唔好成個放棄：改全 PNG 版再試，
                    // 桌面至少有圖轉。兩版都唔得先回報失敗，
                    // 連兩邊例外一齊入診斷，唔再淨係 generate=FAIL。
                    try
                    {
                        icoBytes = BuildIco(sourcePath, pngOnly: true);
                        if (icoBytes.Length == 0)
                            throw new InvalidOperationException(
                                "BuildIco(pngOnly) returned empty");
                        LastGenerateError =
                            $"dib={DescribeError(dibEx)} fallback=png";
                    }
                    catch (Exception pngEx)
                    {
                        LastGenerateError =
                            $"dib={DescribeError(dibEx)} " +
                            $"png={DescribeError(pngEx)}";
                        return null;
                    }
                }
                // 生成完即用 shell 抽圖驗證：DIB 版抽唔到就改全
                // PNG 版再試。但抽圖驗證只係參考，唔可以做閘門：
                // 之前兩版都抽唔到就成個唔寫捷徑，桌面永遠唔轉、
                // 診斷仲留住上次預設結果。兩版都唔合格照寫 DIB
                // 版落捷徑，診斷 extract=FAIL 會如實顯示。
                string probe = iconFile + ".probe.ico";
                File.WriteAllBytes(probe, icoBytes);
                bool extractable = CanExtractIcon(probe);
                try { File.Delete(probe); } catch { }
                if (!extractable)
                {
                    // 後備 PNG 版生成失敗唔可以連已生成好嘅 DIB 版
                    // 一齊拖死：抽唔到照寫 DIB 版，extract 診斷
                    // 會如實顯示 FAIL。
                    try
                    {
                        byte[] pngIco =
                            BuildIco(sourcePath, pngOnly: true);
                        if (pngIco.Length > 0)
                        {
                            File.WriteAllBytes(probe, pngIco);
                            bool pngExtractable =
                                CanExtractIcon(probe);
                            try { File.Delete(probe); } catch { }
                            if (pngExtractable) icoBytes = pngIco;
                        }
                    }
                    catch { try { File.Delete(probe); } catch { } }
                }
                // 先寫暫存再改名，唔好俾 Explorer 讀到寫一半嘅檔。
                string tmp = iconFile + ".tmp";
                File.WriteAllBytes(tmp, icoBytes);
                File.Move(tmp, iconFile, overwrite: true);
            }
            return iconFile;
        }
        catch (Exception ex)
        {
            // 讀原檔/建目錄/寫檔出事都要入診斷，唔再靜默。
            if (LastGenerateError.Length == 0)
                LastGenerateError = DescribeError(ex);
            return null;
        }
    }

    // 例外壓成單行俾診斷行顯示（類型＋訊息，截長免撐爆版面）。
    private static string DescribeError(Exception ex)
    {
        string text = $"{ex.GetType().Name}: {ex.Message}"
            .Replace('\r', ' ').Replace('\n', ' ');
        return text.Length > 160 ? text[..160] : text;
    }

    // .ico 檔頭驗證：reserved=0、type=1、圖數>0，而且檔案長度
    // 至少容納檔頭＋全部目錄項。唔合格當唔存在，重新生成。
    private static bool IsValidIcoFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 6) return false;
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[6];
            if (stream.Read(header) < 6) return false;
            int reserved = header[0] | (header[1] << 8);
            int type = header[2] | (header[3] << 8);
            int count = header[4] | (header[5] << 8);
            return reserved == 0 && type == 1 && count > 0
                && info.Length >= 6 + 16L * count;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] BuildIco(string sourcePath, bool pngOnly = false)
    {
        ImageSource? loaded = Appearance.LoadIconSource(sourcePath);
        if (loaded is not BitmapSource source) return Array.Empty<byte>();

        int[] sizes = { 16, 24, 32, 48, 64, 128, 256 };
        var pngs = new List<(int Size, byte[] Png)>();
        foreach (int size in sizes)
        {
            // 256 先用 PNG 壓縮；細尺寸用 BMP/DIB（Explorer 標準
            // 抽圖路徑，PNG 細圖會抽唔到出 generic 藍格）。
            if (size < 256 && !pngOnly)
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
        // RenderTargetBitmap 只接受 Pbgra32（Default 亦即係佢），
        // 傳 Bgra32 會即刻拋 ArgumentException。之前呢度用
        // Bgra32，生成第一個細尺寸 DIB 就死，例外俾
        // EnsureIconFile 食晒，診斷永遠 generate=FAIL、桌面
        // 永遠唔轉——呢個就係根源，唔係 Explorer 快取。
        var rtb = new RenderTargetBitmap(size, size, 96, 96,
            PixelFormats.Pbgra32);
        rtb.Render(visual);
        int stride = size * 4;
        byte[] pixels = new byte[stride * size];
        rtb.CopyPixels(pixels, stride, 0);
        // Pbgra32 顏色已乘 alpha；ICO DIB 要直 BGRA，半透明
        // 邊緣唔還原會變暗出黑邊。逐像素除返 alpha。
        for (int i = 0; i + 3 < pixels.Length; i += 4)
        {
            int a = pixels[i + 3];
            if (a == 0)
            {
                pixels[i] = pixels[i + 1] = pixels[i + 2] = 0;
            }
            else if (a < 255)
            {
                pixels[i] = (byte)Math.Min(255,
                    (pixels[i] * 255 + a / 2) / a);
                pixels[i + 1] = (byte)Math.Min(255,
                    (pixels[i + 1] * 255 + a / 2) / a);
                pixels[i + 2] = (byte)Math.Min(255,
                    (pixels[i + 2] * 255 + a / 2) / a);
            }
        }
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
    // 桌面/工作列捷徑先寫先通知，用戶即刻見到轉；開始選單遞迴
    // 掃描（可能幾百個 .lnk）之後先做，唔拖住桌面嗰下。
    // seq 過期（用戶又揀咗另一張圖）即刻停，唔再寫舊圖落去。
    private static (int Found, int Updated, string Detail, bool Superseded)
        UpdateShortcuts(string? iconFile, int seq,
            bool userInitiated = false, string? sourcePath = null)
    {
        string exePath = Environment.ProcessPath ?? "";
        // 上次 ForceExplorerReextract 搬走捷徑嗰陣程序被殺，
        // .lnk.iconrefresh 孤兒留喺桌面、原捷徑唔見咗：開工前
        // 先修復（原名唔存在就搬返；原名已存在嘅孤兒係舊副本，
        // 淨清本程式名嗰啲，唔掂其他程式嘅檔案）。
        RepairOrphanIconRefresh();
        int found = 0, updated = 0;
        int desktopFound = 0, desktopUpdated = 0;
        bool desktopPhase = true;
        var notes = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool cacheRefreshed = false;
        foreach (List<string> phase in new[]
                 { DesktopCandidates(), OtherCandidates() })
        {
            // 名啱嘅捷徑排先，用戶改咗名嘅靠目標路徑認返。
            foreach (string lnk in phase
                         .Where(f => seen.Add(f))
                         .OrderByDescending(f => Path.GetFileName(f)
                             .Contains("Music Player Native",
                                 StringComparison.OrdinalIgnoreCase)))
            {
                if (Volatile.Read(ref _seq) != seq)
                    return (found, updated, "superseded", true);
                try
                {
                    (bool ours, bool ok, string note) =
                        UpdateOneShortcut(lnk, exePath, iconFile,
                            forceReextract: desktopPhase && userInitiated);
                    if (!ours) continue;
                    found++;
                    if (desktopPhase) desktopFound++;
                    if (ok)
                    {
                        updated++;
                        if (desktopPhase) desktopUpdated++;
                        // 診斷記錄埋成功邊啲捷徑：桌面冇轉嗰陣
                        // 睇 log 就知桌面嗰個有冇被搵到同寫入，
                        // 唔使估係掃唔到定快取問題。
                        notes.Add($"{lnk}: ok {note}".TrimEnd());
                    }
                    else notes.Add($"{lnk}: {note}");
                }
                catch (Exception ex)
                {
                    notes.Add($"{lnk}: {ex.GetType().Name}");
                }
            }
            // 用戶親手換圖但桌面一個本程式捷徑都搵唔到（桌面嗰個
            // 可能係 exe 本身/釘選，唔係 .lnk，改極都唔會轉）：
            // 補建一個桌面捷徑並套新圖，唔好靜默當成功。
            if (desktopPhase && userInitiated && iconFile != null && desktopFound == 0)
            {
                (bool ok, string note) =
                    CreateDesktopShortcut(exePath, iconFile);
                notes.Add(note);
                if (ok)
                {
                    found++; updated++;
                    desktopFound++; desktopUpdated++;
                }
            }
            desktopPhase = false;
            // 桌面嗰批寫完即通知 Explorer 重畫，唔等開始選單掃完。
            if (updated > 0)
            {
                NotifyShellAssocChanged();
                // 用戶親手換圖嗰次再用 ie4uinit -show 重建圖示
                // 快取：SHChangeNotify 喺 Win11 桌面捷徑經常唔
                // 觸發重抽（beta1.37 實測換新都冇轉），呢個係
                // 系統自己刷新圖示快取嘅方法，唔使重開 Explorer。
                // 淨用戶觸發先做，啟動套用唔好令成個桌面閃。
                if (userInitiated && !cacheRefreshed)
                {
                    cacheRefreshed = true;
                    RefreshIconCache();
                }
            }
        }
        string detail =
            $"source={(sourcePath ?? "<default>")} " +
            $"icon={(iconFile ?? "<default>")} " +
            $"extract={(iconFile == null ? "n/a" : CanExtractIcon(iconFile) ? "ok" : "FAIL")} " +
            $"desktop={desktopUpdated}/{desktopFound} " +
            $"found={found} updated={updated}" +
            (notes.Count > 0 ? " | " + string.Join("; ", notes) : "");
        return (found, updated, detail, false);
    }

    private static List<string> ListShortcuts(
        string root, bool recursive)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            return new List<string>();
        try
        {
            // IgnoreInaccessible：遞迴掃開始選單嗰陣一個無權限
            // 子資料夾唔好令成個 root 掃描死晒。
            return Directory.EnumerateFiles(root, "*.lnk",
                new EnumerationOptions
                {
                    RecurseSubdirectories = recursive,
                    IgnoreInaccessible = true,
                }).ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static void RepairOrphanIconRefresh()
    {
        foreach (string root in DesktopRoots())
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                continue;
            List<string> orphans;
            try
            {
                orphans = Directory.EnumerateFiles(
                    root, "*.lnk.iconrefresh",
                    new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                    }).ToList();
            }
            catch { continue; }
            foreach (string orphan in orphans)
            {
                string lnk = orphan[..^".iconrefresh".Length];
                try
                {
                    if (!File.Exists(lnk))
                    {
                        File.Move(orphan, lnk);
                        NotifyShellItemCreated(lnk);
                    }
                    else if (Path.GetFileName(lnk).Contains(
                                 "Music Player Native",
                                 StringComparison.OrdinalIgnoreCase))
                        File.Delete(orphan);
                }
                catch { /* 修復唔到唔阻捷徑更新 */ }
            }
        }
    }

    // 桌面（用戶＋公用＋OneDrive 重定向）同工作列釘選，頂層。
    private static List<string> DesktopCandidates()
        => DesktopRoots().SelectMany(r => ListShortcuts(r, true)).ToList();

    private static List<string> DesktopRoots()
    {
        var roots = new List<string>
        {
            Environment.GetFolderPath(
                Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(
                Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(
                Environment.SpecialFolder.CommonDesktopDirectory),
        };
        string profile = Environment.GetFolderPath(
            Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0)
            roots.Add(Path.Combine(profile, "Desktop"));
        string? oneDrive = Environment.GetEnvironmentVariable("OneDrive");
        if (!string.IsNullOrEmpty(oneDrive))
            roots.Add(Path.Combine(oneDrive, "Desktop"));
        string appData = Environment.GetFolderPath(
            Environment.SpecialFolder.ApplicationData);
        if (appData.Length > 0)
            roots.Add(Path.Combine(appData, "Microsoft",
                "Internet Explorer", "Quick Launch",
                "User Pinned", "TaskBar"));
            roots.Add(Path.Combine(appData, "Microsoft",
                "Internet Explorer", "Quick Launch",
                "User Pinned", "StartMenu"));
        return roots;
    }

    // 開始選單程式集遞迴掃（Velopack 捷徑放 Programs 根目錄，
    // 用戶搬去子資料夾都搵得返），加開始選單根目錄同
    // Quick Launch 根目錄頂層。
    private static List<string> OtherCandidates()
    {
        var result = new List<string>();
        result.AddRange(ListShortcuts(Environment.GetFolderPath(
            Environment.SpecialFolder.Programs), true));
        result.AddRange(ListShortcuts(Environment.GetFolderPath(
            Environment.SpecialFolder.CommonPrograms), true));
        result.AddRange(ListShortcuts(Environment.GetFolderPath(
            Environment.SpecialFolder.StartMenu), false));
        result.AddRange(ListShortcuts(Environment.GetFolderPath(
            Environment.SpecialFolder.CommonStartMenu), false));
        string appData = Environment.GetFolderPath(
            Environment.SpecialFolder.ApplicationData);
        if (appData.Length > 0)
            result.AddRange(ListShortcuts(Path.Combine(appData,
                "Microsoft", "Internet Explorer", "Quick Launch"),
                false));
        return result;
    }

    private static bool IsUnderDir(string path, string dir)
    {
        if (path.Length == 0 || dir.Length == 0) return false;
        string fullDir = Path.GetFullPath(dir)
            .TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
        // 磁碟根目錄做安裝目錄判定太闊（成隻碟都算自己），唔認。
        if (fullDir.Length <= 3) return false;
        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch { return false; }
        return fullPath.StartsWith(
            fullDir + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    // 回傳 (係咪本程式捷徑, 係咪寫入並回讀驗證成功, 失敗原因)。
    private static (bool Ours, bool Ok, string Note) UpdateOneShortcut(
        string lnkPath, string exePath, string? iconFile,
        bool forceReextract = false)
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
                // 只改指向本程式安裝目錄嘅捷徑：舊判定太闊——
                // 任何同 exe 名嘅程式、路徑任何位置有
                // MusicPlayerNative 字樣都當自己，改埋人哋捷徑
                // 圖示。而家目標要喺安裝根目錄（Velopack stub）
                // 或目前 exe 資料夾之內；捷徑名啱而目標讀唔到
                // （stub 更新後路徑變咗嗰種）先保留救援。
                bool nameMatch = Path.GetFileName(lnkPath).Contains(
                    "Music Player Native",
                    StringComparison.OrdinalIgnoreCase);
                string exeDir = Path.GetDirectoryName(exePath) ?? "";
                string installRoot =
                    Path.GetDirectoryName(exeDir) ?? "";
                bool ours = IsUnderDir(targetPath, exeDir)
                    || IsUnderDir(targetPath, installRoot);
                ours |= nameMatch && targetPath.Length == 0;
                if (!ours) return (false, false, "");
                // exe 照舊開 current 入面嗰個，唔開安裝根目錄
                // 出面嗰個：之前俾改指根目錄嘅捷徑改返指主 exe。
                bool retargeted = false;
                // 出面嗰個啟動器實際檔名係「Music Player
                // Native.exe」（連空格），之前淨認冇空格嗰個名，
                // 捷徑改指一直冇觸發。兩個名都認。
                bool targetIsStub = installRoot.Length > 0
                    && (string.Equals(targetPath, Path.Combine(
                            installRoot, "Music Player Native.exe"),
                            StringComparison.OrdinalIgnoreCase)
                        || string.Equals(targetPath, Path.Combine(
                            installRoot, "MusicPlayerNative.exe"),
                            StringComparison.OrdinalIgnoreCase));
                if (targetIsStub
                    && !string.Equals(targetPath, exePath,
                        StringComparison.OrdinalIgnoreCase))
                {
                    if (link.SetPath(exePath) == 0)
                    {
                        link.SetWorkingDirectory(exeDir);
                        targetPath = exePath;
                        retargeted = true;
                    }
                }
                // 清除自訂圖標：指返目標 exe（而家 exe 有靚 default
                // icon），只還原之前俾我哋改過嘅，用戶手改唔洗走。
                string location = iconFile ?? targetPath;
                if (location.Length == 0)
                    return (true, false, "no target for default");
                var current = new StringBuilder(1024);
                link.GetIconLocation(current, current.Capacity,
                    out int index);
                if (!retargeted && iconFile == null
                    && !current.ToString().Contains(
                        @"\Music Player Native\icons\custom-icon-",
                        StringComparison.OrdinalIgnoreCase))
                {
                    // 已經係預設都要通知重畫：Explorer 快取可能仲
                    // 顯示緊舊自訂圖，唔通知就係「還原咗冇轉」。
                    NotifyShellItemChanged(lnkPath);
                    if (forceReextract) ForceExplorerReextract(lnkPath);
                    return (true, true, $"already default target={targetPath}");
                }
                if (!retargeted && index == 0
                    && string.Equals(current.ToString(),
                        location, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(location))
                {
                    // 捷徑已指住啱圖但桌面冇顯示（快取黐住）嗰陣
                    // 用戶再揀同一張圖要逼 Explorer 重畫，唔好靜默
                    // 當完成乜都唔做。
                    NotifyShellItemChanged(lnkPath);
                    if (forceReextract) ForceExplorerReextract(lnkPath);
                    return (true, true, $"already set target={targetPath}");
                }
                hr = link.SetIconLocation(location, 0);
                if (hr != 0) return (true, false, $"SetIcon hr={hr:X8}");
                hr = persist.Save(lnkPath, true);
                if (hr != 0) return (true, false, $"Save hr={hr:X8}");
                persist.SaveCompleted(lnkPath);
                // 掂一掂捷徑修改時間：Explorer 有時靠檔案時間
                // 判斷要唔要重抽圖示，Save 唔保證更新時間戳。
                try { File.SetLastWriteTimeUtc(lnkPath, DateTime.UtcNow); }
                catch { }
                NotifyShellItemChanged(lnkPath);
                // 回讀驗證：重新載入確認 IconLocation 真係寫咗，
                // 唔再 code 有就算數。
                if (VerifyIconLocation(lnkPath, location))
                {
                    if (forceReextract) ForceExplorerReextract(lnkPath);
                    return (true, true, $"target={targetPath}");
                }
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
        const int SHCNE_UPDATEDIR = 0x00001000;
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
        // 連父資料夾一齊通知：桌面圖示有時淨 UPDATEITEM 唔重畫，
        // UPDATEDIR 逼 Explorer 重新讀嗰個資料夾嘅圖示。
        string? dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) return;
        IntPtr dirPtr = Marshal.StringToHGlobalUni(dir);
        try
        {
            SHChangeNotify(SHCNE_UPDATEDIR,
                SHCNF_PATHW | SHCNF_FLUSH, dirPtr, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(dirPtr);
        }
    }

    // ie4uinit -show：系統自己重建圖示快取嘅入口（Win10/11），
    // 桌面圖示即刻重抽，唔使重開 Explorer/重開機。失敗唔影響
    // 捷徑本身已經寫好嘅 IconLocation。
    private static void RefreshIconCache()
    {
        try
        {
            string exe = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.System),
                "ie4uinit.exe");
            if (!File.Exists(exe)) return;
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "-ClearIconCache",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            proc?.WaitForExit(3000);
            // Win11 -show 同 -ClearIconCache 各有講法邊個有效，
            // 兩個都行（無害），唔賭其中一個。
            using var proc2 = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "-show",
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            proc2?.WaitForExit(3000);
        }
        catch { }
    }

    // 逼 Explorer 當捷徑係新項目重新抽圖：SHChangeNotify 同
    // ie4uinit 喺 Win11 桌面經常唔觸發重抽（beta1.37/1.38 實測
    // 換新圖桌面仍然冇轉），但檔案刪除再出現 Explorer 一定重讀。
    // 搬去非 .lnk 暫名、通知刪除、搬返原名、通知建立；內容原封
    // 不動（目標/參數/AUMID 全部保留），同名同路徑桌面位置不變。
    private static void ForceExplorerReextract(string lnkPath)
    {
        // 工作列/開始釘選捷徑搬走再搬返有機會俾 shell 當取消
        // 釘選，嗰啲淨通知唔搬；桌面捷徑先行呢招。
        if (lnkPath.Contains(@"\User Pinned\",
                StringComparison.OrdinalIgnoreCase))
            return;
        string tmp = lnkPath + ".iconrefresh";
        try
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            File.Move(lnkPath, tmp);
            NotifyShellItemDeleted(lnkPath);
            Thread.Sleep(120);
            File.Move(tmp, lnkPath);
            NotifyShellItemCreated(lnkPath);
            NotifyShellItemChanged(lnkPath);
        }
        catch
        {
            // 搬唔到/搬返唔到都要盡力還原，唔好整唔見用戶捷徑。
            try
            {
                if (!File.Exists(lnkPath) && File.Exists(tmp))
                    File.Move(tmp, lnkPath);
            }
            catch { }
        }
    }

    private static void NotifyShellItemDeleted(string path)
        => NotifyShellPath(0x00000004, path); // SHCNE_DELETE

    private static void NotifyShellItemCreated(string path)
        => NotifyShellPath(0x00000002, path); // SHCNE_CREATE

    private static void NotifyShellPath(int eventId, string path)
    {
        const uint SHCNF_PATHW = 0x0005;
        const uint SHCNF_FLUSH = 0x1000;
        IntPtr ptr = Marshal.StringToHGlobalUni(path);
        try
        {
            SHChangeNotify(eventId, SHCNF_PATHW | SHCNF_FLUSH,
                ptr, IntPtr.Zero);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    // 用 shell 私有抽圖驗證 .ico 喺桌面常用尺寸（48）真係抽到，
    // 抽唔到 Explorer 會靜默用返目標 exe 圖示。
    private static bool CanExtractIcon(string iconFile)
    {
        try
        {
            var icons = new IntPtr[1];
            var ids = new uint[1];
            uint got = PrivateExtractIcons(iconFile, 0, 48, 48,
                icons, ids, 1, 0);
            if (got == 0 || icons[0] == IntPtr.Zero) return false;
            DestroyIcon(icons[0]);
            return true;
        }
        catch { return false; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(
        string szFileName, int nIconIndex, int cxIcon, int cyIcon,
        IntPtr[] phicon, uint[] piconid, uint nIcons, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    // 桌面冇本程式捷徑嗰陣補建一個（目標指 current 入面
    // 主 exe），並即套新圖。
    private static (bool Ok, string Note) CreateDesktopShortcut(
        string exePath, string? iconFile)
    {
        try
        {
            string desktop = Environment.GetFolderPath(
                Environment.SpecialFolder.DesktopDirectory);
            if (desktop.Length == 0 || !Directory.Exists(desktop))
                return (false, "desktop shortcut missing, no desktop dir");
            // 捷徑照舊開 current 入面主 exe，唔開出面嗰個。
            string target = exePath;
            string lnk = Path.Combine(desktop,
                "Music Player Native.lnk");
            // 同名捷徑已存在但唔係本程式嘅（上面掃描冇認到）：
            // 唔好覆寫人哋嘅捷徑，寧願唔補建並如實記錄。
            if (File.Exists(lnk))
                return (false,
                    "desktop shortcut same-name foreign exists, kept");
            var linkType = Type.GetTypeFromCLSID(
                new Guid("00021401-0000-0000-C000-000000000046"));
            if (linkType == null)
                return (false, "desktop shortcut missing, no ShellLink");
            object? instance = Activator.CreateInstance(linkType);
            if (instance is not IShellLinkW link
                || instance is not IPersistFile persist)
                return (false, "desktop shortcut missing, no IShellLinkW");
            try
            {
                link.SetPath(target);
                link.SetWorkingDirectory(
                    Path.GetDirectoryName(target) ?? "");
                link.SetDescription("Music Player Native");
                link.SetIconLocation(iconFile ?? target, 0);
                int hr = persist.Save(lnk, true);
                if (hr != 0)
                    return (false,
                        $"desktop shortcut create Save hr={hr:X8}");
            }
            finally { Marshal.ReleaseComObject(instance); }
            NotifyShellItemCreated(lnk);
            NotifyShellItemChanged(lnk);
            return (true, $"{lnk}: created target={target}");
        }
        catch (Exception ex)
        {
            return (false,
                $"desktop shortcut create {ex.GetType().Name}");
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
