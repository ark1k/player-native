using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace MusicPlayerNative;

// 歌詞附加功能（後台批次）：編輯儲存／匯出 .lrc、手動載入、快取清除／大小、
// 逐首偏移儲存、簡體轉繁體顯示、下一首歌詞預載。
//
// 同現有實作嘅分工（唔重複）：
// - 本地讀取次序（中央資料夾 > 同名 .lrc/.txt > DB 快取 > 內嵌）仍然係
//   CoversLyrics.cs 嘅 ReadLyricsText；線上搜尋仍然係 OnlineLyrics。
// - 中央歌詞資料夾沿用舊版 %APPDATA%\Music Player\lyrics，同
//   ReadLyricsText / CacheOnlineLyrics 同一個，編輯儲存寫入去即刻俾現有
//   讀取次序第一位讀到，唔使改讀取邏輯。
// - 編輯／手動載入嘅檔案第一行寫 [x-song-path:<歌曲路徑>] 標記
//   （ReadLyricsText 已會 StripSongPathMarker 濾走，唔會顯示）；
//   線上快取而家都寫同一標記再加 [x-online-cache:1] 第二行，
//   寫入/讀取共用 PlainLyricsFileName，撞名（同歌手同歌名唔同
//   檔、清洗後撞名）改用雜湊名，唔會套錯另一首嘅詞。清除快取
//   靠 online 標記分辨：只刪有 online 標記嘅線上快取，
//   無標記手放/舊版檔同編輯版都唔會俾清快取刪走。
// - 舊版 library.db 維持只讀（原生版同舊版共存）：逐首偏移唔寫 DB，
//   存原生版自己 %APPDATA%\Music Player Native\lyrics-offsets.tsv；
//   原生冇記錄嗰陣 fallback 唯讀舊 DB tracks.lyrics_offset 遷移
//   （連正負號換算，見逐首偏移一節），用戶喺原生改過就以 TSV 為準。
// - Track.LyricsText / LyricsOffset 係 init-only，呢度唔改 Track 物件；
//   儲存後呼叫方要重新 LoadLyricsAsync，偏移顯示要改用 GetLyricsOffset。
public static class LyricsExtra
{
    // ---------- 路徑 ----------

    /// <summary>中央歌詞資料夾：定格前共用舊版嗰份，定格成功後
    /// 改讀寫原生自己嗰份（定格時已 fill-missing 複製過去）。</summary>
    public static string CentralLyricsDir => LibraryMigration.IsMigrated
        ? LibraryMigration.NativeLyricsDir
        : LibraryMigration.LegacyLyricsDir;

    /// <summary>原生版自己嘅資料夾（偏移檔放呢度，唔掂舊版 DB）。</summary>
    public static string NativeDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native");

    private static string OffsetFilePath =>
        Path.Combine(NativeDataDir, "lyrics-offsets.tsv");

    /// <summary>舊版資料庫（逐首偏移 fallback 唯讀呢度，唔寫入）。</summary>
    private static string LegacyDbPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player", "library.db");

    private const string SongPathMarkerPrefix = "[x-song-path:";
    private const string OnlineCacheMarker = "[x-online-cache:1]";
    private const long MaxManualLyricsBytes = 2 * 1024 * 1024;

    // ---------- 編輯儲存 ----------

    /// <summary>
    /// 將編輯後歌詞儲存去中央歌詞資料夾，回傳實際檔案路徑。
    /// 檔名「歌手 - 歌名.lrc」（無歌手用「歌名.lrc」），同現有讀取次序對齊；
    /// 若同名檔已被另一首歌（標記路徑唔同）佔用，改用加路徑雜湊後綴嘅檔名，
    /// 唔覆寫人哋首歌。無標記嘅同名檔視為線上快取，編輯儲存直接取代。
    /// 文字原樣儲存（只統一換行、去走舊標記），唔做簡繁轉換。
    /// </summary>
    public static async Task<string> SaveEditedLyricsAsync(
        Track track, string text, CancellationToken cancellationToken = default)
    {
        string body = NormalizeLyricsBody(text);
        if (body.Length == 0)
            throw new InvalidDataException("歌詞內容為空，尚未儲存。");
        Directory.CreateDirectory(CentralLyricsDir);
        string path = ResolveEditedLyricsPath(track);
        string content = SongPathMarkerPrefix + track.Path + "]\n" + body + "\n";
        await WriteFileAtomicAsync(path, content, bom: false, cancellationToken)
            .ConfigureAwait(false);
        // 用戶親手編輯/手動載入即解除「清除後唔自動搵」。
        SetLyricsCleared(track, false);
        ClearPreloadedLyrics(track);
        return path;
    }

    /// <summary>
    /// 讀返呢首歌編輯／手動載入過嘅歌詞（中央資料夾入面標記路徑相符嘅檔）；
    /// 冇就回 null。線上快取（無標記）唔當編輯版，唔會喺度回傳。
    /// </summary>
    public static string? TryReadEditedLyrics(Track track)
    {
        foreach (string path in EditedCandidatePaths(track))
        {
            try
            {
                if (!File.Exists(path)) continue;
                string raw = ReadTextFile(path);
                // 線上快取都有路徑標記，唔當編輯版（清快取要刪得走）
                if (ExtractSongPathMarker(raw) == track.Path
                    && !HasOnlineCacheMarker(raw))
                    return NormalizeLyricsBody(raw);
            }
            catch { /* 讀唔到當冇 */ }
        }
        // 舊版中央檔名用歌曲檔名（stem）唔係歌名，撞名版仲有
        // hash 後綴：候選名對唔上嗰陣靠標記索引搵返自己嗰份，
        // 舊版編輯過嘅歌詞原生版先讀得返。
        string? byMarker = CentralFileByMarker(track.Path);
        if (byMarker != null)
        {
            try
            {
                string raw = ReadTextFile(byMarker);
                if (ExtractSongPathMarker(raw) == track.Path
                    && !HasOnlineCacheMarker(raw))
                    return NormalizeLyricsBody(raw);
            }
            catch { /* 讀唔到當冇 */ }
        }
        return null;
    }

    private static bool HasOnlineCacheMarker(string text)
        => text.Contains(OnlineCacheMarker, StringComparison.Ordinal);

    private static bool IsOnlineCacheFile(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            byte[] head = new byte[Math.Min(8192, fs.Length)];
            int read = fs.Read(head, 0, head.Length);
            return HasOnlineCacheMarker(DecodeTextBytes(head[..read]));
        }
        catch { return false; }
    }

    /// <summary>
    /// 讀中央資料夾歌詞（編輯版同線上快取都得）：雜湊名先、普通名後，
    /// 檔名同寫入共用 PlainLyricsFileName。標記路徑唔符即係人哋首歌，
    /// 跳過；無標記舊檔只認普通名（歌手 - 歌名），唔再用淨歌名檔，
    /// 免同名唔同歌手套錯詞。
    /// </summary>
    public static string? TryReadCentralLyrics(Track track)
    {
        string hashed = Path.Combine(CentralLyricsDir, HashedLyricsFileName(track));
        string plain = Path.Combine(CentralLyricsDir, PlainLyricsFileName(track));
        foreach (string path in new[] { hashed, plain })
        {
            try
            {
                if (!File.Exists(path)) continue;
                string raw = ReadTextFile(path);
                string? marker = ExtractSongPathMarker(raw);
                if (marker == track.Path)
                    return NormalizeLyricsBody(raw);
                if (marker == null && path == plain)
                    return NormalizeLyricsBody(raw); // 舊版無標記快取/手放檔
            }
            catch { /* 讀唔到當冇 */ }
        }
        // 對齊舊版候選名（lyrics.rs candidate_names）：舊版中央
        // 檔名以歌曲檔名 stem 為準——「歌手 - stem.lrc」同
        // 「stem.lrc」，唔係歌名；檔名同歌名唔同（曲號前綴等）
        // 嗰陣原生之前讀唔到舊版嗰份，要上網再搵、搵唔到就
        // 變成冇歌詞。規則跟舊版 find_in：標記係另一首歌跳過，
        // 無標記照接受。
        foreach (string name in LegacyCentralCandidateNames(track))
        {
            string path = Path.Combine(CentralLyricsDir, name);
            try
            {
                if (!File.Exists(path)) continue;
                string raw = ReadTextFile(path);
                string? marker = ExtractSongPathMarker(raw);
                if (marker != null
                    && !string.Equals(marker, track.Path,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                string body = NormalizeLyricsBody(raw);
                if (body.Length > 0) return body;
            }
            catch { /* 讀唔到當冇 */ }
        }
        // 撞名 hash 版檔名計唔返（舊版 Rust hash），靠標記索引。
        string? byMarker = CentralFileByMarker(track.Path);
        if (byMarker != null)
        {
            try
            {
                string raw = ReadTextFile(byMarker);
                if (ExtractSongPathMarker(raw) == track.Path)
                {
                    string body = NormalizeLyricsBody(raw);
                    if (body.Length > 0) return body;
                }
            }
            catch { /* 讀唔到當冇 */ }
        }
        return null;
    }

    /// <summary>
    /// 中央快取係咪線上搵返嚟嘅純文字（有 online 標記、標記
    /// 路徑相符、冇同步時間戳）。自動升級而家唔再淨認呢種
    /// 快取（所有非編輯純文字來源都試，見 CoversLyrics），
    /// 呢個函數留返做診斷/分辨來源用。
    /// </summary>
    public static bool HasPlainOnlineCache(Track track)
    {
        var paths = new List<string>(EditedCandidatePaths(track));
        string? byMarker = CentralFileByMarker(track.Path);
        if (byMarker != null) paths.Add(byMarker);
        foreach (string path in paths.Distinct(
                     StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!File.Exists(path)) continue;
                string raw = ReadTextFile(path);
                if (ExtractSongPathMarker(raw) != track.Path
                    || !HasOnlineCacheMarker(raw)) continue;
                string body = NormalizeLyricsBody(raw);
                return body.Length > 0
                    && Regex.Matches(body,
                        @"\[\d+:\d+(?:[.:]\d+)?\]").Count < 2;
            }
            catch { /* 讀唔到當冇 */ }
        }
        return false;
    }

    // 舊版中央候選名：歌手 - stem、stem（hash 版靠標記索引）。
    private static IEnumerable<string> LegacyCentralCandidateNames(Track track)
    {
        string stem = LegacySanitize(
            Path.GetFileNameWithoutExtension(track.RealPath));
        if (stem.Length == 0) stem = "未知歌曲";
        string artist = LegacySanitize((track.Artist ?? "").Trim());
        if (artist.Length > 0)
            yield return artist + " - " + stem + ".lrc";
        yield return stem + ".lrc";
    }

    // 舊版 sanitize：非法字元轉底線、尾部唔留點/空格、截 80 字。
    private static string LegacySanitize(string name)
    {
        string outText = string.Concat((name ?? "").Select(c =>
            "\\/:*?\"<>|".Contains(c) ? '_' : c));
        outText = outText.TrimEnd('.', ' ');
        if (outText.Length > 80)
            outText = outText[..80].TrimEnd('.', ' ');
        return outText;
    }

    // 中央資料夾標記索引：marker 路徑 -> 檔案路徑，資料夾
    // 修改時間變先重建，唔逐首歌掃成個資料夾。
    private static readonly object _centralIndexLock = new();
    private static Dictionary<string, string>? _centralMarkerIndex;
    private static DateTime _centralIndexDirTime;
    private static string _centralIndexDir = "";

    private static string? CentralFileByMarker(string trackPath)
    {
        try
        {
            if (!Directory.Exists(CentralLyricsDir)) return null;
            DateTime dirTime = Directory.GetLastWriteTimeUtc(CentralLyricsDir);
            lock (_centralIndexLock)
            {
                // 定格切換資料夾嗰陣索引要跟住換，唔好用舊夾索引。
                if (_centralMarkerIndex == null
                    || dirTime != _centralIndexDirTime
                    || _centralIndexDir != CentralLyricsDir)
                {
                    var index = new Dictionary<string, string>(
                        StringComparer.OrdinalIgnoreCase);
                    foreach (string path in Directory.EnumerateFiles(
                                 CentralLyricsDir, "*.lrc"))
                    {
                        string? marker = TryExtractMarkerFromFile(path);
                        if (marker != null)
                            index.TryAdd(marker, path);
                    }
                    _centralMarkerIndex = index;
                    _centralIndexDirTime = dirTime;
                    _centralIndexDir = CentralLyricsDir;
                }
                return _centralMarkerIndex.TryGetValue(trackPath, out var hit)
                    ? hit : null;
            }
        }
        catch { return null; }
    }

    /// <summary>
    /// 線上歌詞寫入中央資料夾快取：普通名冇人用就用普通名；
    /// 普通名俾另一首歌（標記唔符）或者無標記舊檔佔用就改雜湊名，
    /// 唔覆寫人哋嘅詞、讀返嗰陣靠標記認返自己嗰份。已有編輯版
    /// 就唔寫（編輯版優先，唔好俾線上版遮住）。
    /// </summary>
    public static void CacheOnlineLyrics(Track track, string text)
    {
        // 線上歌詞大小上限：異常回應唔寫入快取。
        if (text == null || text.Length > 1_000_000) return;
        // 清除過嗰首唔寫線上快取，免搜尋跑到一半清除又寫返。
        if (IsLyricsCleared(track)) return;
        try
        {
            string body = NormalizeLyricsBody(text);
            if (body.Length == 0) return;
            if (TryReadEditedLyrics(track) != null) return;
            Directory.CreateDirectory(CentralLyricsDir);
            string hashed = Path.Combine(CentralLyricsDir, HashedLyricsFileName(track));
            string plain = Path.Combine(CentralLyricsDir, PlainLyricsFileName(track));
            string? dest = null;
            if (File.Exists(hashed) && MarkerMatches(hashed, track.Path))
                dest = hashed;
            else if (!File.Exists(plain)
                     || MarkerMatches(plain, track.Path))
                dest = plain;
            else if (!File.Exists(hashed))
                dest = hashed; // 普通名俾人佔用，唔覆寫
            if (dest == null) return;
            string content = SongPathMarkerPrefix + track.Path + "]\n"
                + OnlineCacheMarker + "\n" + body + "\n";
            // 唯一 temp 名：同編輯儲存共用 dest+".tmp" 會互相
            // 覆寫/搬走對方半成品。
            string tmp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, content, new UTF8Encoding(false));
                // 寫入期間用戶清除/編輯咗：rename 前再核對，
                // 唔好用線上快取蓋走編輯版/清除意願。
                if (IsLyricsCleared(track)
                    || TryReadEditedLyrics(track) != null)
                    return;
                File.Move(tmp, dest, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
        catch { /* 快取失敗唔阻顯示 */ }
    }

    // 編輯檔候選：雜湊名（撞名時用）先，普通名後。
    private static IEnumerable<string> EditedCandidatePaths(Track track)
    {
        yield return Path.Combine(CentralLyricsDir, HashedLyricsFileName(track));
        yield return Path.Combine(CentralLyricsDir, PlainLyricsFileName(track));
    }

    private static string ResolveEditedLyricsPath(Track track)
    {
        string hashed = Path.Combine(CentralLyricsDir, HashedLyricsFileName(track));
        string plain = Path.Combine(CentralLyricsDir, PlainLyricsFileName(track));
        // 之前撞名用開雜湊名就繼續用，唔好喺兩個檔之間跳。
        if (File.Exists(hashed) && MarkerMatches(hashed, track.Path))
            return hashed;
        if (File.Exists(plain))
        {
            string? marker = TryExtractMarkerFromFile(plain);
            // 標記係自己、或者無標記（線上快取）：用普通名，現有讀取即刻讀到。
            if (marker == null || marker == track.Path) return plain;
            return hashed; // 俾另一首歌佔用，唔覆寫
        }
        return plain;
    }

    private static bool MarkerMatches(string path, string trackPath)
        => TryExtractMarkerFromFile(path) == trackPath;

    private static string? TryExtractMarkerFromFile(string path)
    {
        // 標記喺檔頭第一行：統計／清除掃成個資料夾時只讀頭 8KB，唔成檔讀。
        try
        {
            using var fs = File.OpenRead(path);
            byte[] head = new byte[Math.Min(8192, fs.Length)];
            int read = fs.Read(head, 0, head.Length);
            return ExtractSongPathMarker(
                DecodeTextBytes(head[..read]));
        }
        catch { return null; }
    }

    private static string? ExtractSongPathMarker(string text)
    {
        // 標記係成行 [x-song-path:<路徑>]：路徑入面可以有 ]
        // （例如 [241023] 日期資料夾），舊 regex 喺第一個 ]
        // 截斷，標記對唔返 track.Path，編輯/快取歌詞讀唔返。
        // 以第一行行尾嘅 ] 為準剝前綴同尾括號。
        string body = (text ?? "").TrimStart('\uFEFF');
        int nl = body.IndexOf('\n');
        string first = (nl >= 0 ? body[..nl] : body).TrimEnd('\r').Trim();
        if (first.StartsWith(SongPathMarkerPrefix, StringComparison.Ordinal)
            && first.EndsWith("]", StringComparison.Ordinal)
            && first.Length > SongPathMarkerPrefix.Length)
            return first[SongPathMarkerPrefix.Length..^1];
        // 舊格式後備：標記唔喺第一行成行（舊版寫法）先用 regex。
        var m = Regex.Match(text ?? "", @"\[x-song-path:([^\]]*)\]");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>中央資料夾普通檔名：「歌手 - 歌名.lrc」，無歌手用「歌名.lrc」。</summary>
    public static string PlainLyricsFileName(Track track)
    {
        string stem = string.IsNullOrWhiteSpace(track.Artist)
            ? SafeFileName(track.Title)
            : SafeFileName(track.Artist) + " - " + SafeFileName(track.Title);
        // 長檔名截斷+雜湊後綴：歌手+歌名好長嗰陣編輯儲存會
        // 因路徑太長失敗；截到安全長度，雜湊分辨唔同長名。
        if (stem.Length > 180)
        {
            string hash = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(stem)))[..8].ToLowerInvariant();
            stem = stem[..160].TrimEnd('.', ' ') + "." + hash;
        }
        return stem + ".lrc";
    }

    private static string HashedLyricsFileName(Track track)
    {
        string hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(track.Path)))[..8]
            .ToLowerInvariant();
        string plain = PlainLyricsFileName(track);
        return plain[..^4] + "." + hash + ".lrc";
    }

    private static string SafeFileName(string value)
    {
        string safe = string.Concat((value ?? "").Select(c =>
            Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        return safe.Length == 0 ? "未命名" : safe;
    }

    // 統一換行、去 BOM 字元同舊標記、去頭尾空白行；內容本身唔郁。
    private static string NormalizeLyricsBody(string? text)
    {
        string body = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n')
            .TrimStart('\uFEFF');
        // 標記行整行剝（路徑有 ] 唔截斷，見 ExtractSongPathMarker）；
        // 唔喺行首成行嘅舊 online 標記先用 regex 剝。
        var kept = new List<string>();
        foreach (string line in body.Split('\n'))
        {
            string t = line.Trim();
            if ((t.StartsWith(SongPathMarkerPrefix, StringComparison.Ordinal)
                    || t.StartsWith("[x-online-cache:",
                        StringComparison.Ordinal))
                && t.EndsWith("]", StringComparison.Ordinal))
                continue;
            kept.Add(line);
        }
        body = Regex.Replace(string.Join("\n", kept),
            @"\[x-online-cache:[^\]]*\]\n?", "");
        return body.Trim();
    }

    // ---------- 匯出 .lrc ----------

    /// <summary>匯出對話框建議檔名（同中央資料夾普通名一致）。</summary>
    public static string SuggestedLrcFileName(Track track)
        => PlainLyricsFileName(track);

    /// <summary>
    /// 將歌詞匯出做 .lrc 檔（UTF-8 連 BOM，方便其他播放器讀）。
    /// 唔寫 x-song-path 標記（匯出檔要通用）；原文冇 [ti:] 標籤先補
    /// [ti:]/[ar:]/[al:] 檔頭，已有就原樣唔重複加。
    /// </summary>
    public static async Task ExportLrcAsync(
        Track track, string text, string destinationPath,
        CancellationToken cancellationToken = default)
    {
        string body = NormalizeLyricsBody(text);
        if (body.Length == 0)
            throw new InvalidDataException("歌詞內容為空，尚未匯出。");
        if (!Regex.IsMatch(body, @"\[ti:", RegexOptions.IgnoreCase))
        {
            var header = new StringBuilder();
            header.Append("[ti:").Append(track.Title).Append("]\n");
            if (!string.IsNullOrWhiteSpace(track.Artist))
                header.Append("[ar:").Append(track.Artist).Append("]\n");
            if (!string.IsNullOrWhiteSpace(track.Album))
                header.Append("[al:").Append(track.Album).Append("]\n");
            body = header + body;
        }
        string? dir = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await WriteFileAtomicAsync(destinationPath, body + "\n",
            bom: true, cancellationToken).ConfigureAwait(false);
    }

    // ---------- 手動載入 ----------

    /// <summary>
    /// 讀取用戶揀嘅歌詞檔（.lrc/.txt，上限 2MB）。
    /// 編碼：認 UTF-8/UTF-16 BOM，冇 BOM 先嚴格 UTF-8，唔得先用取代字元兜底
    /// （.NET 內置冇 GB18030/Big5 碼頁，舊式 ANSI 中文檔可能出亂碼，
    /// 轉做 UTF-8 再載入即可）。回傳已去標記、統一換行嘅文字。
    /// </summary>
    public static async Task<string> ReadManualLyricsFileAsync(
        string path, CancellationToken cancellationToken = default)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".lrc" or ".txt"))
            throw new InvalidDataException("只支援 .lrc 或 .txt 歌詞檔。");
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new FileNotFoundException("找不到歌詞檔。", path);
        if (info.Length > MaxManualLyricsBytes)
            throw new InvalidDataException("歌詞檔太大（上限 2MB）。");
        byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken)
            .ConfigureAwait(false);
        string body = NormalizeLyricsBody(DecodeTextBytes(bytes));
        if (body.Length == 0)
            throw new InvalidDataException("歌詞檔內容為空。");
        return body;
    }

    /// <summary>
    /// 手動載入歌詞檔並即刻存做呢首歌嘅編輯版（中央資料夾連標記），
    /// 之後現有讀取次序會優先讀到。回傳 (歌詞文字, 儲存路徑)。
    /// </summary>
    public static async Task<(string Text, string SavedPath)> ImportManualLyricsAsync(
        Track track, string sourcePath, CancellationToken cancellationToken = default)
    {
        string text = await ReadManualLyricsFileAsync(sourcePath, cancellationToken)
            .ConfigureAwait(false);
        string saved = await SaveEditedLyricsAsync(track, text, cancellationToken)
            .ConfigureAwait(false);
        return (text, saved);
    }

    private static string ReadTextFile(string path)
    {
        // 同名/中央歌詞檔大小上限 2MB：異常大檔淨讀頭段，
        // 唔好成份入記憶體解析到卡死。
        using var fs = File.OpenRead(path);
        long len = Math.Min(fs.Length, MaxManualLyricsBytes);
        byte[] bytes = new byte[len];
        int read = 0;
        while (read < bytes.Length)
        {
            int n = fs.Read(bytes, read, bytes.Length - read);
            if (n <= 0) break;
            read += n;
        }
        return DecodeTextBytes(bytes[..read]);
    }

    /// <summary>讀同名 .lrc/.txt（舊編碼解碼同中央檔一致）。</summary>
    public static string ReadSidecarLyricsFile(string path)
        => ReadTextFile(path);

    private static string DecodeTextBytes(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // 對齊舊版：試 GBK / Big5 / Shift-JIS / EUC-JP，揀
            // 取代字元最少、漢字假名最合理嗰個，唔好成份亂碼
            // 仲擋住線上搜尋。
            string? best = null;
            long bestScore = long.MinValue;
            foreach (int codePage in new[] { 936, 950, 932, 51932 })
            {
                try
                {
                    var enc = Encoding.GetEncoding(codePage,
                        EncoderFallback.ExceptionFallback,
                        DecoderFallback.ExceptionFallback);
                    string text = enc.GetString(bytes);
                    long cjk = text.Count(c => c is >= '\u4E00' and <= '\u9FFF'
                        or >= '\u3040' and <= '\u30FF');
                    long kana = text.Count(c => c is >= '\u3040' and <= '\u30FF');
                    long score = cjk * 2 + kana * 3;
                    if (score > bestScore) { bestScore = score; best = text; }
                }
                catch { /* 呢個碼頁解唔到，試下一個 */ }
            }
            return best ?? Encoding.UTF8.GetString(bytes);
        }
    }

    private static async Task WriteFileAtomicAsync(
        string path, string content, bool bom, CancellationToken cancellationToken)
    {
        // 唯一 temp 名：編輯儲存同線上快取/匯出並發唔互相踩。
        // 同步原子寫（唯一 temp+fsync）：歌詞檔細，唔使 async；
        // 取消喺寫之前核對，寫入本身唔中斷免留半截。
        cancellationToken.ThrowIfCancellationRequested();
        AtomicFile.WriteAllText(path, content, new UTF8Encoding(bom));
        await Task.CompletedTask.ConfigureAwait(false);
    }

    // ---------- 快取大小／清除 ----------
    // 「快取」淨指有 [x-online-cache:1] 標記嘅檔；編輯版同
    // 無標記手放/舊版檔分開統計、清除時保留。

    public sealed record LyricsCacheStats(
        int OnlineFileCount, long OnlineBytes,
        int EditedFileCount, long EditedBytes)
    {
        public int TotalFileCount => OnlineFileCount + EditedFileCount;
        public long TotalBytes => OnlineBytes + EditedBytes;
    }

    public sealed record LyricsClearResult(
        int DeletedFiles, long FreedBytes, int FailedFiles);

    /// <summary>中央歌詞資料夾大小統計（線上快取同編輯版分開計）。</summary>
    public static LyricsCacheStats GetCacheStats()
    {
        int onlineCount = 0, editedCount = 0;
        long onlineBytes = 0, editedBytes = 0;
        try
        {
            if (!Directory.Exists(CentralLyricsDir))
                return new LyricsCacheStats(0, 0, 0, 0);
            foreach (string path in Directory.EnumerateFiles(
                         CentralLyricsDir, "*.lrc"))
            {
                long len;
                try { len = new FileInfo(path).Length; } catch { continue; }
                // 淨係有 [x-online-cache:1] 標記先算線上快取；
                // 無標記係手放/舊版手動檔，唔可以當快取清走。
                if (IsOnlineCacheFile(path))
                {
                    onlineCount++; onlineBytes += len;
                }
                else
                {
                    editedCount++; editedBytes += len;
                }
            }
        }
        catch { /* 統計失敗回已計到嘅部分 */ }
        return new LyricsCacheStats(
            onlineCount, onlineBytes, editedCount, editedBytes);
    }

    /// <summary>
    /// 清除全部線上歌詞快取（淨刪 online 標記檔）；編輯／手動／無標記舊檔保留。
    /// 同時清走下一首預載槽，免清完仲用返舊預載。
    /// </summary>
    public static LyricsClearResult ClearOnlineLyricsCache()
    {
        int deleted = 0, failed = 0;
        long freed = 0;
        try
        {
            if (Directory.Exists(CentralLyricsDir))
            {
                foreach (string path in Directory.EnumerateFiles(
                             CentralLyricsDir, "*.lrc").ToList())
                {
                    // 只刪 online-cache 標記檔：無標記手放/舊版
                    // 中央 .lrc 保留，唔好清快取順手刪走人哋嘅詞。
                    if (!IsOnlineCacheFile(path)) continue;
                    try
                    {
                        long len = new FileInfo(path).Length;
                        File.Delete(path);
                        deleted++; freed += len;
                    }
                    catch { failed++; }
                }
            }
        }
        catch { /* 資料夾讀唔到當冇嘢清 */ }
        ClearPreloadedLyrics();
        return new LyricsClearResult(deleted, freed, failed);
    }

    /// <summary>
    /// 清除單首歌嘅歌詞快取（重新搜尋前用）：刪走佢嘅線上快取檔；
    /// includeEdited=true 先連編輯／手動版一齊刪（預設保留）。
    /// </summary>
    public static LyricsClearResult ClearLyricsCacheForTrack(
        Track track, bool includeEdited = false)
    {
        int deleted = 0, failed = 0;
        long freed = 0;
        // 唔再刪淨歌名檔：嗰個名可能係另一位歌手同名歌嘅快取，
        // 無標記認唔到主人就唔好掂（無歌手嗰陣普通名本身就係歌名）。
        foreach (string path in EditedCandidatePaths(track)
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!File.Exists(path)) continue;
                string? marker = TryExtractMarkerFromFile(path);
                bool isOnlineCache = IsOnlineCacheFile(path);
                bool isEdited = marker != null && !isOnlineCache;
                // 無標記手放/舊版檔永遠唔刪（認唔到主人）；
                // online 標記檔先刪，編輯版要 includeEdited
                // 而且標記係自己先刪。
                if (!isOnlineCache
                    && !(includeEdited && isEdited && marker == track.Path))
                    continue;
                if (isOnlineCache && marker != null
                    && marker != track.Path) continue; // 人哋首歌快取
                long len = new FileInfo(path).Length;
                File.Delete(path);
                deleted++; freed += len;
            }
            catch { failed++; }
        }
        ClearPreloadedLyrics(track);
        return new LyricsClearResult(deleted, freed, failed);
    }

    /// <summary>快取大小顯示文字，例如「12 首 · 340 KB」。</summary>
    public static string FormatCacheSize(LyricsCacheStats stats)
        => $"{stats.OnlineFileCount} 首 · {FormatBytes(stats.OnlineBytes)}";

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024)
            return (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
        return (bytes / 1024.0 / 1024.0)
            .ToString("0.##", CultureInfo.InvariantCulture) + " MB";
    }

    // ---------- 逐首偏移儲存 ----------
    // 範圍 ±120 秒、0.5 秒步進（跟舊版）。存原生版自己 TSV，
    // 一行一首「路徑<TAB>偏移秒數」。
    //
    // 舊版遷移（fallback 次序）：
    // 1) 原生 TSV 有記錄（包括明確存 0／重設）就用 TSV，用戶喺原生
    //    改過偏移之後一律以原生為準，唔再睇舊版。
    // 2) TSV 冇記錄，先唯讀舊版 %APPDATA%\Music Player\library.db
    //    tracks.lyrics_offset（按 path 主鍵，CUE 分曲係「原檔#cue:曲號」，
    //    同舊版存法一致）。唔淨靠載入時嘅 Track.LyricsOffset snapshot：
    //    原生快照檔 library-extra.json 冇存偏移，merge／CUE 拆收／
    //    重新加入重建出嚟嘅 Track 嗰欄係 null，淨靠 snapshot 會跌值；
    //    直接讀舊 DB 亦跟到舊程式之後改嘅值（靠檔案時間戳失效重讀）。
    // 3) 舊 DB 讀唔到／冇呢首歌，先用 Track.LyricsOffset snapshot，
    //    再冇係 0。
    //
    // 正負號警告：兩版約定相反，遷移必須取負，唔可以原值照用——
    // 舊版 +0.5 係歌詞延遲（同步用 relTime - offset，撳句跳去
    // line.time + offset）；原生 +0.5 係歌詞提早（同步用
    // relTime + offset，撳句跳去 line.time - offset）。所以舊版存
    // +1.0（延遲 1 秒）喺原生顯示／生效係 -1.0，效果先至一樣；
    // TSV 入面存嘅一律係原生約定，唔好將舊值原樣寫入 TSV。

    public const double MaxLyricsOffsetSecs = 120;
    public const double LyricsOffsetStepSecs = 0.5;

    private static readonly object _offsetLock = new();
    private static Dictionary<string, double>? _offsets;
    // 舊 DB 偏移快取：path -> lyrics_offset（null = DB 有呢首歌但
    // 冇偏移／已喺舊版重設，要同「DB 冇呢首歌」分開，唔好俾
    // snapshot 舊值復活）。null 快取 = 舊 DB 讀唔到。
    private static Dictionary<string, double?>? _legacyOffsets;
    private static string? _legacyStamp;

    /// <summary>將偏移夾入 ±120 秒並四捨五入到 0.5 秒步進。</summary>
    public static double NormalizeLyricsOffset(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds)) return 0;
        double stepped = Math.Round(seconds / LyricsOffsetStepSecs)
            * LyricsOffsetStepSecs;
        if (stepped == 0) return 0; // 免 -0 顯示成「-0.0 秒」
        return Math.Clamp(stepped, -MaxLyricsOffsetSecs, MaxLyricsOffsetSecs);
    }

    /// <summary>呢首歌目前生效嘅偏移（原生約定：正數=歌詞提早）：
    /// 原生 TSV 優先，冇先遷移舊 DB 值（取負換算），再冇用載入
    /// snapshot（同樣取負），最後係 0。</summary>
    public static double GetLyricsOffset(Track track)
    {
        lock (_offsetLock)
        {
            if (LoadOffsetsLocked().TryGetValue(track.Path, out double saved))
                return saved;
            // 定格後分家：唔再讀舊 DB，生效偏移定格時已補入 TSV，
            // TSV 冇記錄即係 0（Track.LyricsOffset 係舊約定原值，
            // 定格後唔再用，免正負號反轉）。
            if (LibraryMigration.IsMigrated) return 0;
            if (TryGetLegacyOffsetLocked(track.Path, out double legacy))
                return NormalizeLyricsOffset(-legacy);
        }
        return NormalizeLyricsOffset(-(track.LyricsOffset ?? 0));
    }

    /// <summary>定格時將每首目前生效偏移（原生約定）fill-missing
    /// 補入 TSV：已有記錄跟原生，冇先補；0 唔使寫（冇記錄即 0）。
    /// 寫唔到回 false，定格唔切換。</summary>
    public static bool FillMissingOffsets(
        IEnumerable<(string Path, double Offset)> effective)
    {
        lock (_offsetLock)
        {
            var offsets = LoadOffsetsLocked();
            bool changed = false;
            foreach (var (path, offset) in effective)
            {
                double value = NormalizeLyricsOffset(offset);
                if (value == 0 || offsets.ContainsKey(path)) continue;
                offsets[path] = value;
                changed = true;
            }
            return !changed || PersistOffsetsLocked();
        }
    }

    // 舊 DB 有呢首歌先回 true（值可以係 0 = 舊版冇偏移／已重設）。
    private static bool TryGetLegacyOffsetLocked(string path, out double value)
    {
        value = 0;
        RefreshLegacyOffsetsLocked();
        if (_legacyOffsets == null) return false;
        if (!_legacyOffsets.TryGetValue(path, out double? legacy))
            return false;
        value = legacy ?? 0;
        return true;
    }

    // 舊 DB／WAL 檔案有變先重讀（GetLyricsOffset 同步歌詞嗰陣
    // 每 100ms 叫一次，平時淨係 stat 兩個檔，唔開 DB）。
    private static void RefreshLegacyOffsetsLocked()
    {
        string stamp = FileStamp(LegacyDbPath) + "|"
            + FileStamp(LegacyDbPath + "-wal");
        if (stamp == _legacyStamp) return;
        _legacyStamp = stamp;
        _legacyOffsets = null;
        if (!File.Exists(LegacyDbPath)) return;
        try
        {
            _legacyOffsets = ReadLegacyOffsets(LegacyDbPath, readOnly: true);
        }
        catch
        {
            // 同 MainWindow.LoadLibrary 同一方法：WAL 只讀失敗就複製
            // 一份去暫存再讀，舊版原檔完全唔掂、唔會俾我哋鎖住。
            try
            {
                string copyDir = Path.Combine(
                    Path.GetTempPath(), "MusicPlayerNative");
                Directory.CreateDirectory(copyDir);
                string copyPath = Path.Combine(
                    copyDir, "library-offsets-copy.db");
                File.Copy(LegacyDbPath, copyPath, overwrite: true);
                foreach (string suffix in new[] { "-wal", "-shm" })
                {
                    string side = LegacyDbPath + suffix;
                    if (File.Exists(side))
                        File.Copy(side, copyPath + suffix, overwrite: true);
                    else if (File.Exists(copyPath + suffix))
                        File.Delete(copyPath + suffix);
                }
                _legacyOffsets = ReadLegacyOffsets(copyPath, readOnly: false);
            }
            catch { _legacyOffsets = null; /* 讀唔到用 snapshot 後備 */ }
        }
    }

    private static string FileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists
                ? info.Length + ":" + info.LastWriteTimeUtc.Ticks
                : "-";
        }
        catch { return "?"; }
    }

    private static Dictionary<string, double?> ReadLegacyOffsets(
        string dbPath, bool readOnly)
    {
        var dict = new Dictionary<string, double?>(
            StringComparer.OrdinalIgnoreCase);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly
                : SqliteOpenMode.ReadWrite,
            Pooling = false,
        };
        using var conn = new SqliteConnection(builder.ToString());
        conn.Open();
        // 好舊嘅 DB 可能未有 lyrics_offset 欄（舊程式開過先加欄）：
        // 冇欄即係冇存過偏移，當空表，唔好成個查詢失敗跌去後備。
        bool hasColumn = false;
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(tracks)";
            using var pr = pragma.ExecuteReader();
            while (pr.Read())
                if (!pr.IsDBNull(1) && string.Equals(pr.GetString(1),
                        "lyrics_offset", StringComparison.OrdinalIgnoreCase))
                    hasColumn = true;
        }
        if (!hasColumn) return dict;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT path, lyrics_offset FROM tracks";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0)) continue;
            dict[reader.GetString(0)] = reader.IsDBNull(1)
                ? null
                : Convert.ToDouble(reader.GetValue(1),
                    CultureInfo.InvariantCulture);
        }
        return dict;
    }

    /// <summary>呢首歌有冇喺原生版存過偏移（唔計舊 DB 遷移值）。</summary>
    public static bool HasSavedLyricsOffset(Track track)
    {
        lock (_offsetLock) return LoadOffsetsLocked().ContainsKey(track.Path);
    }

    /// <summary>
    /// 儲存逐首偏移（自動夾範圍／步進），回傳實際儲存值。
    /// 存 0 係明確存 0（會蓋過舊 DB 遷移值）；想還原用舊 DB 值用 ClearLyricsOffset。
    /// </summary>
    public static double SaveLyricsOffset(Track track, double seconds)
    {
        double value = NormalizeLyricsOffset(seconds);
        lock (_offsetLock)
        {
            LoadOffsetsLocked()[track.Path] = value;
            PersistOffsetsLocked();
        }
        return value;
    }

    /// <summary>喺目前生效偏移上加減（例如 ±0.5），儲存並回傳新值。</summary>
    public static double AdjustLyricsOffset(Track track, double deltaSeconds)
        => SaveLyricsOffset(track, GetLyricsOffset(track) + deltaSeconds);

    /// <summary>刪走原生版存檔偏移，還原用舊 DB 遷移值（冇就係 0）。</summary>
    public static void ClearLyricsOffset(Track track)
    {
        lock (_offsetLock)
        {
            if (LoadOffsetsLocked().Remove(track.Path))
                PersistOffsetsLocked();
        }
    }

    private static Dictionary<string, double> LoadOffsetsLocked()
    {
        if (_offsets != null) return _offsets;
        var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(OffsetFilePath))
            {
                foreach (string line in File.ReadAllLines(OffsetFilePath))
                {
                    int tab = line.LastIndexOf('\t');
                    if (tab <= 0) continue;
                    if (double.TryParse(line[(tab + 1)..],
                            NumberStyles.Float, CultureInfo.InvariantCulture,
                            out double v))
                        dict[line[..tab]] = NormalizeLyricsOffset(v);
                }
            }
        }
        catch { /* 讀唔到當冇存檔 */ }
        _offsets = dict;
        return dict;
    }

    private static bool PersistOffsetsLocked()
    {
        try
        {
            Directory.CreateDirectory(NativeDataDir);
            string tmp = OffsetFilePath + ".tmp";
            File.WriteAllLines(tmp, LoadOffsetsLocked().Select(kv =>
                kv.Key + "\t" + kv.Value.ToString(
                    CultureInfo.InvariantCulture)));
            File.Move(tmp, OffsetFilePath, overwrite: true);
            return true;
        }
        catch { return false; /* 存唔到唔阻播放，下次再試 */ }
    }

    // ---------- 簡體轉繁體（顯示用） ----------
    // 內置對照表，唔上網下載、唔加套件。覆蓋範圍：歌詞／歌名常見簡體字
    // 約 540 個一對一常用字，加一小批詞組規則處理多義字（头发→頭髮、
    // 干什么→幹什麼、这里→這裡、面条→麵條、关系→關係之類）。
    // 唔係完整 OpenCC：生僻字、表外字原樣保留；多義字冇詞組命中時用
    // 歌詞最常見義（发→發、云→雲、后靠詞組、只／里／面／干唔做單字轉換）。
    // 含假名嘅文字成份唔轉（日文歌詞原樣，漢字唔會俾誤轉）；
    // 純顯示轉換，搜尋／儲存一律用原文，唔好將轉換後文字餵返搜尋。

    /// <summary>簡體轉繁體顯示；含假名（日文）原樣回傳。</summary>
    public static string ToTraditionalForDisplay(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        foreach (char c in text)
            // 平假名/片假名 + 半形假名（U+FF66–FF9F）：半形假名日文
            // 舊版漏咗，漢字俾簡繁表誤轉
            if (c is (>= '\u3040' and <= '\u30FF')
                or (>= '\uFF66' and <= '\uFF9F')) return text; // 日文唔轉
        string result = text;
        foreach (var (from, to) in TraditionalPhrases)
            result = result.Replace(from, to, StringComparison.Ordinal);
        var sb = new StringBuilder(result.Length);
        foreach (char c in result)
            sb.Append(SimplifiedToTraditionalMap.TryGetValue(c, out char t) ? t : c);
        return sb.ToString();
    }

    /// <summary>跟設定 lyricsS2T（預設開）決定轉唔轉，顯示層直接用呢個。</summary>
    public static string ToTraditionalIfEnabled(string? text)
        => AppSettings.Get("lyricsS2T") == "0"
            ? text ?? ""
            : ToTraditionalForDisplay(text);

    // 多義字詞組規則（先行，之後先逐字轉；輸出全繁體，唔會俾逐字表轉返轉頭）
    private static readonly (string From, string To)[] TraditionalPhrases =
    {
        ("头发", "頭髮"), ("发丝", "髮絲"), ("发型", "髮型"), ("长发", "長髮"),
        ("短发", "短髮"), ("白发", "白髮"), ("黑发", "黑髮"), ("发梢", "髮梢"),
        ("干什么", "幹什麼"), ("干嘛", "幹嘛"), ("干杯", "乾杯"),
        ("干燥", "乾燥"), ("干活", "幹活"), ("树干", "樹幹"),
        ("这里", "這裡"), ("那里", "那裡"), ("哪里", "哪裡"), ("心里", "心裡"),
        ("夜里", "夜裡"), ("梦里", "夢裡"), ("眼里", "眼裡"), ("手里", "手裡"),
        ("怀里", "懷裡"), ("里面", "裡面"), ("里边", "裡邊"), ("屋里", "屋裡"),
        ("面条", "麵條"), ("面包", "麵包"),
        ("一只", "一隻"), ("这只", "這隻"), ("那只", "那隻"), ("两只", "兩隻"),
        ("关系", "關係"), ("联系", "聯繫"), ("没关系", "沒關係"),
        ("后来", "後來"), ("之后", "之後"), ("以后", "以後"), ("最后", "最後"),
        ("然后", "然後"), ("后面", "後面"), ("后悔", "後悔"), ("后天", "後天"),
        ("后退", "後退"), ("背后", "背後"), ("身后", "身後"),
        ("台湾", "臺灣"), ("放松", "放鬆"), ("轻松", "輕鬆"),
        ("准备", "準備"), ("准确", "準確"), ("标准", "標準"),
        ("恢复", "恢復"), ("重复", "重複"), ("复杂", "複雜"), ("复习", "複習"),
        ("答复", "答覆"), ("剩余", "剩餘"), ("多余", "多餘"), ("余生", "餘生"),
        ("胡须", "鬍鬚"), ("必须", "必須"),
        ("云朵", "雲朵"), ("白云", "白雲"), ("乌云", "烏雲"), ("风云", "風雲"),
    };

    // 一對一常用字表：每兩個字一組「簡繁」，只收簡繁唔同形嘅字。
    private const string SimplifiedToTraditionalPairs =
        "爱愛恋戀梦夢泪淚伤傷离離别別远遠还還没沒这這谁誰么麼样樣为為时時间間现現过過来來归歸记記忆憶怀懷绪緒愿願" +
        "败敗摆擺办辦帮幫绑綁宝寶饱飽报報备備贝貝笔筆毕畢闭閉边邊变變标標宾賓并並拨撥补補" +
        "残殘灿燦层層产產长長场場尝嘗偿償厂廠车車彻徹尘塵陈陳称稱撑撐惩懲迟遲驰馳齿齒冲衝虫蟲宠寵丑醜处處传傳创創词詞辞辭从從丛叢错錯" +
        "达達带帶单單担擔胆膽诞誕当當党黨荡盪导導岛島灯燈敌敵递遞点點电電叠疊丢丟动動栋棟冻凍斗鬥读讀独獨赌賭断斷队隊对對兑兌吨噸夺奪堕墮" +
        "恶惡儿兒尔爾饵餌" +
        "发發罚罰饭飯访訪飞飛废廢费費坟墳奋奮愤憤丰豐风風凤鳳讽諷抚撫辅輔负負妇婦赋賦复復" +
        "该該赶趕刚剛钢鋼岗崗个個给給够夠顾顧挂掛关關观觀惯慣广廣轨軌贵貴滚滾国國" +
        "韩韓汉漢号號贺賀红紅壶壺护護华華画畫话話坏壞欢歡环環缓緩换換黄黃挥揮辉輝会會绘繪浑渾伙夥获獲祸禍" +
        "机機积積极極际際继繼纪紀夹夾价價坚堅艰艱监監简簡减減见見剑劍渐漸践踐鉴鑑将將讲講奖獎骄驕娇嬌脚腳阶階结結节節洁潔杰傑届屆尽盡进進经經惊驚静靜镜鏡旧舊举舉剧劇据據惧懼决決绝絕觉覺军軍" +
        "开開壳殼课課宽寬矿礦亏虧阔闊" +
        "赖賴兰蘭蓝藍懒懶劳勞乐樂类類礼禮历歷厉厲丽麗励勵连連怜憐炼煉练練凉涼两兩谅諒疗療辽遼临臨灵靈领領龙龍楼樓炉爐陆陸录錄绿綠乱亂轮輪论論" +
        "妈媽马馬骂罵吗嗎买買卖賣迈邁脉脈满滿猫貓门門弥彌绵綿灭滅" +
        "难難恼惱脑腦闹鬧内內拟擬鸟鳥宁寧浓濃" +
        "欧歐" +
        "盘盤抛拋喷噴骗騙贫貧凭憑朴樸" +
        "栖棲凄淒骑騎启啟气氣弃棄迁遷牵牽铅鉛钱錢潜潛浅淺枪槍强強墙牆抢搶桥橋却卻亲親轻輕倾傾请請庆慶穷窮劝勸确確" +
        "让讓饶饒扰擾热熱认認荣榮软軟锐銳润潤" +
        "洒灑赛賽伞傘丧喪扫掃杀殺厦廈闪閃烧燒绍紹舍捨设設摄攝审審声聲胜勝圣聖诗詩师師湿濕实實识識试試饰飾视視适適寿壽书書输輸属屬数數树樹帅帥双雙顺順说說丝絲苏蘇诉訴随隨岁歲孙孫损損锁鎖" +
        "态態叹嘆汤湯讨討题題体體条條贴貼铁鐵听聽厅廳头頭图圖涂塗团團脱脫" +
        "弯彎湾灣顽頑万萬违違围圍维維伟偉伪偽谓謂温溫纹紋闻聞问問无無雾霧误誤" +
        "习習袭襲戏戲细細侠俠狭狹鲜鮮闲閒显顯险險线線乡鄉详詳响響萧蕭潇瀟晓曉谐諧携攜写寫谢謝绣繡须須虚虛许許续續悬懸选選寻尋训訓讯訊" +
        "压壓哑啞亚亞烟煙严嚴盐鹽颜顏厌厭彦彥艳艷扬揚阳陽杨楊养養摇搖遥遙谣謠药藥爷爺叶葉页頁业業医醫仪儀遗遺艺藝议議异異译譯银銀饮飲隐隱应應婴嬰赢贏优優忧憂犹猶邮郵游遊诱誘于於鱼魚渔漁与與语語预預愈癒约約云雲运運" +
        "杂雜灾災载載暂暫赞贊脏髒责責择擇则則赠贈扎紮债債战戰张張着著针針诊診阵陣镇鎮争爭征徵证證郑鄭织織执執职職纸紙质質钟鐘种種皱皺骤驟诸諸烛燭专專砖磚转轉装裝壮壯状狀坠墜" +
        "东東麽麼们們调調净淨凑湊凛凜凯凱击擊划劃刘劉删刪剂劑剥剝";

    private static readonly Dictionary<char, char> SimplifiedToTraditionalMap =
        BuildTraditionalMap();

    private static Dictionary<char, char> BuildTraditionalMap()
    {
        var map = new Dictionary<char, char>();
        string pairs = SimplifiedToTraditionalPairs;
        for (int i = 0; i + 1 < pairs.Length; i += 2)
            map.TryAdd(pairs[i], pairs[i + 1]); // 重複鍵保留第一個
        return map;
    }

    // ---------- 清除歌詞後唔自動搵 ----------
    // 用戶撳一次「清除歌詞」嗰首，記低唔再自動載入/線上搜尋/
    // 預載（切歌返嚟、開面板、重開程式都唔好自己搵返出嚟）。
    // 唔刪歌詞檔/快取/編輯版；用戶親手重新搜尋、編輯儲存或者
    // 手動載入先解除。存原生資料夾，一行一個 Track.Path
    // （CUE 分曲 Path 本身已分開，唔會連累成張專輯）。
    private static string ClearedFilePath =>
        Path.Combine(NativeDataDir, "lyrics-cleared.txt");
    private static readonly object _clearedLock = new();
    private static HashSet<string>? _clearedPaths;

    private static HashSet<string> LoadClearedLocked()
    {
        if (_clearedPaths != null) return _clearedPaths;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(ClearedFilePath))
                foreach (string line in File.ReadAllLines(ClearedFilePath))
                    if (line.Trim().Length > 0) set.Add(line.Trim());
        }
        catch { /* 讀唔到當冇記錄 */ }
        _clearedPaths = set;
        return set;
    }

    private static void PersistClearedLocked()
    {
        try
        {
            Directory.CreateDirectory(NativeDataDir);
            string tmp = ClearedFilePath + ".tmp";
            File.WriteAllLines(tmp, LoadClearedLocked());
            File.Move(tmp, ClearedFilePath, overwrite: true);
        }
        catch { /* 存唔到唔阻播放，今次程序內照生效 */ }
    }

    public static bool IsLyricsCleared(Track track)
    {
        lock (_clearedLock) return LoadClearedLocked().Contains(track.Path);
    }

    public static void SetLyricsCleared(Track track, bool cleared)
    {
        lock (_clearedLock)
        {
            bool changed = cleared
                ? LoadClearedLocked().Add(track.Path)
                : LoadClearedLocked().Remove(track.Path);
            if (changed) PersistClearedLocked();
        }
        if (cleared) ClearPreloadedLyrics(track);
    }

    // ---------- 下一首預載槽 ----------
    // 只存一首（下一首），唔預載成張專輯。MainWindow.PreloadNextLyricsAsync
    // 負責填入（重用 ReadLyricsText + OnlineLyrics），LoadLyricsAsync
    // 整合時先 TryGetPreloadedLyrics 命中就唔使再讀檔／搜尋。

    private static readonly object _preloadLock = new();
    private static (string TrackPath, string Text, string Source)? _preloaded;

    /// <summary>目前預載槽入面嘅歌曲路徑，冇就 null。</summary>
    public static string? PreloadedTrackPath
    {
        get { lock (_preloadLock) return _preloaded?.TrackPath; }
    }

    public static void SetPreloadedLyrics(Track track, string text, string source)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        // 清除過嗰首唔入預載槽，預載跑到一半用戶清除都唔塞返。
        if (IsLyricsCleared(track)) return;
        lock (_preloadLock) _preloaded = (track.Path, text, source);
    }

    /// <summary>預載槽係咪正係呢首歌；命中回傳歌詞文字同來源（唔消費，可重讀）。</summary>
    public static bool TryGetPreloadedLyrics(
        Track track, out string? text, out string source)
    {
        lock (_preloadLock)
        {
            if (_preloaded is { } hit && hit.TrackPath == track.Path)
            {
                text = hit.Text;
                source = hit.Source;
                return true;
            }
        }
        text = null;
        source = "";
        return false;
    }

    /// <summary>清走預載槽；俾 track 就只清嗰首（編輯／清快取後免用舊詞）。</summary>
    public static void ClearPreloadedLyrics(Track? track = null)
    {
        lock (_preloadLock)
        {
            if (track == null || _preloaded?.TrackPath == track.Path)
                _preloaded = null;
        }
    }
}

public partial class MainWindow
{
    // 下一首歌詞預載：切歌後背景預先讀下一首（本地優先，冇先線上搜尋，
    // 同 LoadLyricsAsync 同一條鏈、同一套把關），結果入 LyricsExtra 預載槽。
    // 只預載一首；新一次呼叫會取消舊嗰次，過期結果唔入槽。
    // 設定：lyricsPreloadNext=0 唔預載；onlineLyrics=0 唔上網；
    // lyricsCache=0 線上結果唔寫中央快取（預載槽照用）。
    private CancellationTokenSource? _lyricsPreloadCts;
    private int _lyricsPreloadGeneration;

    // 目前歌線上搜尋開始嗰陣取消預載搜尋：兩條鏈同時衝
    // LRCLIB 請求會俾限流，決定性查詢俾 429 就出純文字。
    // 世代一齊升，取消咗嘅預載返嚟唔好填返入槽。
    internal void CancelLyricsPreload()
    {
        _lyricsPreloadCts?.Cancel();
        _lyricsPreloadGeneration++;
    }

    public async Task PreloadNextLyricsAsync(
        Track? next, CancellationToken cancellationToken = default)
    {
        if (next == null || AppSettings.Get("lyricsPreloadNext") == "0"
            || LyricsExtra.IsLyricsCleared(next))
        {
            // 舊預載仲跑緊要取消+升世代，唔係佢返嚟會填返入槽
            _lyricsPreloadCts?.Cancel();
            _lyricsPreloadGeneration++;
            LyricsExtra.ClearPreloadedLyrics();
            return;
        }
        if (LyricsExtra.PreloadedTrackPath == next.Path
            && LyricsExtra.TryGetPreloadedLyrics(next, out string? slot, out _)
            && (HasSyncedTimestamps(slot)
                || _plainCacheUpgradeTried.Contains(next.Path)
                || AppSettings.Get("onlineLyrics") == "0"))
        {
            // 已預載好都唔可以直接 return：之前為另一首開嘅預載
            // 可能仲跑緊，唔取消佢完成嗰陣會覆蓋呢首嘅預載槽。
            // 槽入面得純文字又未試升級就唔 return，落去背景
            // 升級，唔好等切到嗰首先由零搜。
            _lyricsPreloadCts?.Cancel();
            _lyricsPreloadGeneration++;
            return;
        }
        _lyricsPreloadCts?.Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _lyricsPreloadCts = cts;
        int generation = ++_lyricsPreloadGeneration;
        string? pendingCache = null;
        try
        {
            var (text, hasEdited) = await Task.Run(
                () => (ReadLyricsText(next),
                    LyricsExtra.TryReadEditedLyrics(next) != null),
                cts.Token).ConfigureAwait(false);
            string source = "本地歌詞";
            // 本地得純文字都背景升級（同目前歌同一規則：編輯版
            // 唔掂、每 session 試一次）；但目前歌搜尋進行中就
            // 唔上網，請求唔重疊俾限流，切到嗰首先搜都未遲。
            bool localPlainOnly = !string.IsNullOrWhiteSpace(text)
                && !HasSyncedTimestamps(text);
            bool wantOnline = AppSettings.Get("onlineLyrics") != "0"
                && _lyricsOnlineSearchCount == 0
                && (string.IsNullOrWhiteSpace(text)
                    || (localPlainOnly && !hasEdited
                        && !_plainCacheUpgradeTried.Contains(next.Path)));
            if (wantOnline)
            {
                var (online, onlineSource, cacheable, rateLimited) =
                    await OnlineLyrics.SearchAsync(next, cts.Token)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(online)
                    && (string.IsNullOrWhiteSpace(text)
                        || HasSyncedTimestamps(online)))
                {
                    text = online;
                    source = onlineSource;
                    // 預載已經行晒成條鏈得純文字：切到嗰首嗰陣
                    // 唔好即刻自動再搜一次，今個 session 計已試
                    // （親手重新搜尋照得）。限流未行完唔記，
                    // 切到嗰首照自動升級再試。
                    if (!HasSyncedTimestamps(online) && !rateLimited)
                        _plainCacheUpgradeTried.Add(next.Path);
                    // 快取等世代驗證通過先寫（下面），過期預載
                    // 唔好寫快取遮住用戶之後嘅編輯/清除。
                    pendingCache = cacheable
                        && AppSettings.Get("lyricsCache") != "0"
                        ? online : null;
                }
                else if (!rateLimited)
                    // 行完得純文字/冇結果：今個 session 唔再自動
                    // 搜同一首（限流未行完唔記）。
                    _plainCacheUpgradeTried.Add(next.Path);
            }
            // 期間已切去第二首／再預載過：過期結果唔入槽，免覆蓋新預載。
            if (generation != _lyricsPreloadGeneration
                || cts.IsCancellationRequested)
                return;
            if (pendingCache != null)
                _ = Task.Run(() => CacheOnlineLyrics(next, pendingCache));
            if (!string.IsNullOrWhiteSpace(text))
                LyricsExtra.SetPreloadedLyrics(next, text, source);
            else
                LyricsExtra.ClearPreloadedLyrics(next);
        }
        catch (OperationCanceledException) { /* 被新預載取消，正常 */ }
        catch { /* 預載失敗唔阻播放，切到嗰首時照正常載入 */ }
    }
}
