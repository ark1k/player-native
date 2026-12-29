using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MusicPlayerNative;

// 原生版自己嘅音樂庫後端（唔再只讀舊版 library.db）。
// 儲存：%APPDATA%\Music Player Native\library.json（歌曲+播放清單+讚好，
// 一份檔）。寫入用暫存檔+原子取代，寫到一半斷電都唔會爛檔；讀到爛檔
// 會先備份做 library.json.bak-<時間> 再當空庫，唔會靜默吞咗用戶資料。
//
// 約定（MainWindow 接駁時留意）：
// - 所有改動型 API（Add/Remove/Clear/Refresh/播放清單/讚好/匯入）都係
//   直接改傳入嘅 LibraryData 並自動 Save 落 library.json，唔使再手動存。
// - Scan* / ReadTrackFile / ParseCue* 係純讀取，唔掂 store。
// - 路徑去重一律用 NormalizePathKey（全路徑+小寫，CUE 分曲連曲號），
//   Windows 唔分大小楷，同一首歌用唔同大小楷加入都只會有一份。
// - CUE 分曲虛擬路徑同舊版一致：「原檔路徑#cue:曲號」，RealPathOf 還原。
// - 掃描/重新整理係重活（逐檔開 TagLib），MainWindow 應該用 Task.Run
//   喺背景叫，Progress 回呼亦可能喺背景線程觸發，更新 UI 要自己 marshal。
// - Save 失敗（磁碟滿/權限）會拋 IOException，唔靜默扮存好。

/// <summary>音樂庫入面一首歌（或一首 CUE 虛擬分曲）。Path 係主鍵；
/// 分曲 Path = 原檔路徑 + "#cue:曲號"，RealPath 係真檔案路徑。</summary>
public sealed record LibTrack
{
    public string Path { get; init; } = "";
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public string AlbumArtist { get; init; } = "";
    public string Genre { get; init; } = "";
    public uint TrackNumber { get; init; }
    public uint DiscNumber { get; init; }
    public uint Year { get; init; }
    public double DurationSecs { get; init; }
    /// <summary>CUE 分曲喺原檔入面嘅開始秒數（INDEX 01）；非分曲 null。</summary>
    public double? CueStartSecs { get; init; }
    /// <summary>CUE 分曲結束秒數 = 下一首 INDEX 01（pregap 歸上一首）；
    /// 最後一首係檔案總長，唔知總長嗰陣 null。非分曲 null。</summary>
    public double? CueEndSecs { get; init; }
    public int? CueTrackNo { get; init; }
    public string? CoverPath { get; init; }
    public string? PinnedCover { get; init; }
    /// <summary>歌詞原文快取（同名 .lrc/.txt 優先過內嵌；用戶編輯過嘅
    /// 亦存呢度，Refresh 唔會覆寫已存嘅一份，免編輯成果被掃描沖走）。</summary>
    public string? LyricsText { get; init; }
    public double? LyricsOffset { get; init; }
    public bool HasEmbeddedCover { get; init; }
    /// <summary>Refresh 增量指紋，見 Track.SourceStamp。</summary>
    public string? SourceStamp { get; init; }
    public int SampleRateHz { get; init; }
    public int BitDepth { get; init; }
    public int BitrateKbps { get; init; }
    public long FileSizeBytes { get; init; }
    public DateTimeOffset? FileModifiedUtc { get; init; }
    public DateTimeOffset AddedAt { get; init; } = DateTimeOffset.Now;
    /// <summary>真檔案唔喺度（Load/Refresh 時即時核對）。</summary>
    public bool IsMissing { get; init; }

    [JsonIgnore]
    public bool IsCueTrack => CueTrackNo.HasValue;

    [JsonIgnore]
    public string RealPath => LibraryMgmt.RealPathOf(Path);

    /// <summary>轉做 MainWindow 現有嘅 Track（搜尋文字正規化同現有
    /// NormalizeForSearch 一致：FormKC + 小寫，路徑唔入搜尋）。</summary>
    public Track ToTrack() => new()
    {
        Path = Path,
        Title = Title,
        Artist = Artist,
        Album = Album,
        SearchText = LibraryMgmt.NormalizeForSearch($"{Title} {Artist} {Album}"),
        DurationSecs = DurationSecs,
        CueStartSecs = CueStartSecs,
        CueEndSecs = CueEndSecs,
        CoverPath = CoverPath,
        PinnedCover = PinnedCover,
        LyricsText = LyricsText,
        LyricsOffset = LyricsOffset,
        SourceStamp = SourceStamp,
        IsMissing = IsMissing || !File.Exists(RealPath),
    };
}

/// <summary>一個播放清單。Paths 係歌曲 Path（可含 #cue: 虛擬路徑），
/// 次序即播放次序；預設唔俾重複（AddToPlaylist 可放寬）。</summary>
public sealed record LibPlaylist
{
    public string Id { get; init; } = "";
    public string Name { get; set; } = "";
    public List<string> Paths { get; init; } = new();
    public string? CustomCover { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset ModifiedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>成個音樂庫（library.json 嘅根物件）。Tracks 次序即用戶
/// 排列次序（加入次序/拖動後次序），唔另設 sort 欄。</summary>
public sealed record LibraryData
{
    public int Version { get; set; } = 1;
    public List<LibTrack> Tracks { get; init; } = new();
    public List<LibPlaylist> Playlists { get; init; } = new();
    /// <summary>「讚好過的歌曲」路徑，次序 = 讚好次序。</summary>
    public List<string> LikedPaths { get; init; } = new();
}

public sealed record ScanOptions
{
    /// <summary>CUE 拆分總開關（熄咗成個檔一首，拖入 .cue 只加原檔）。</summary>
    public bool CueEnabled { get; init; } = true;
    /// <summary>Refresh 用：舊整檔自動拆分曲。熄咗嗰陣 Refresh 只更新
    /// 整檔標籤唔拆，已有分曲照更新邊界/收合。</summary>
    public bool CueAutoSplitOld { get; init; } = true;
    /// <summary>Refresh 完成存唔存 library.json。MainWindow 自己存
    /// library-extra.json 嗰陣熄咗，唔好多寫一份冇人讀嘅檔。</summary>
    public bool SaveStore { get; init; } = true;
    public bool Recursive { get; init; } = true;
    /// <summary>資料夾遞迴深度上限，免誤掃成個磁碟機。</summary>
    public int MaxDepth { get; init; } = 8;
    /// <summary>(已完成檔數, 總檔數, 而家處理緊嘅路徑)；背景線程觸發。</summary>
    public Action<int, int, string?>? Progress { get; init; }
    public CancellationToken CancellationToken { get; init; }
}

public sealed record AddResult(
    IReadOnlyList<LibTrack> AddedTracks,
    int SkippedDuplicates,
    int ReplacedWholeFiles,
    IReadOnlyList<string> FailedPaths);

public sealed record RefreshResult(
    IReadOnlyList<LibTrack> Tracks,
    int UpdatedCount,
    int MissingCount,
    int AddedCount,
    int RemovedCount);

public sealed record ImportResult(
    IReadOnlyList<LibPlaylist> Playlists,
    int TracksAddedToLibrary,
    int EntriesSkipped);

public enum PlaylistExportFormat { M3u, Json }

/// <summary>CUE 入面一首 TRACK。StartSecs = INDEX 01；
/// PregapSecs = INDEX 00（pregap 屬上一首，唔做切歌邊界）。</summary>
public sealed record CueTrackInfo(
    int No, string? Title, string? Performer,
    double StartSecs, double? PregapSecs, double? PregapDurationSecs,
    bool HasIndex01, bool IsAudio);

/// <summary>CUE 入面一段 FILE。Index01Count = 呢段入面 INDEX 01 嘅數目：
/// 多 FILE 而每段得一條 = 已分好檔案（already-split），唔可以再拆，
/// 否則每首歌會多一首時長錯誤嘅重複分曲（舊版 v1.0.40 教訓）。</summary>
public sealed record CueSectionInfo(
    string File, string? AlbumTitle, string? AlbumPerformer,
    IReadOnlyList<CueTrackInfo> Tracks, int Index01Count);

public static class LibraryMgmt
{
    // 舊版 AUDIO_EXTS 再加 .fla/.wave/.oga/.wma（原生解碼器/MF 播得到）。
    public static IReadOnlyList<string> AudioExtensions { get; } = new[]
    {
        ".flac", ".fla", ".mp3", ".wav", ".wave", ".ogg", ".oga", ".opus",
        ".m4a", ".aac", ".aiff", ".aif", ".wma",
    };

    private static readonly HashSet<string> AudioExtSet =
        new(AudioExtensions, StringComparer.OrdinalIgnoreCase);

    public static string StoreDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native");

    public static string StorePath => Path.Combine(StoreDirectory, "library.json");

    public static bool StoreExists => File.Exists(StorePath);

    private static readonly object IoLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        // 中日韓文字直接寫原文，唔好變 \uXXXX，方便用戶/診斷開檔睇。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    // ---------- 路徑工具 ----------

    public static bool IsAudioPath(string path)
        => AudioExtSet.Contains(Path.GetExtension(path));

    public static bool IsCuePath(string path)
        => string.Equals(Path.GetExtension(path), ".cue",
            StringComparison.OrdinalIgnoreCase);

    private static bool IsCoverImagePath(string path)
        => Path.GetExtension(path).ToLowerInvariant()
            is ".jpg" or ".jpeg" or ".png" or ".webp"
            or ".bmp" or ".gif";

    /// <summary>虛擬分曲路徑剝走 #cue:N 後綴還原真檔案路徑。</summary>
    public static string RealPathOf(string path)
    {
        int i = path.LastIndexOf("#cue:", StringComparison.Ordinal);
        if (i > 0 && i + 5 < path.Length
            && path[(i + 5)..].All(char.IsAsciiDigit))
            return path[..i];
        return path;
    }

    public static int? CueTrackNoOf(string path)
    {
        int i = path.LastIndexOf("#cue:", StringComparison.Ordinal);
        if (i > 0 && i + 5 < path.Length
            && int.TryParse(path[(i + 5)..], NumberStyles.None,
                CultureInfo.InvariantCulture, out int no))
            return no;
        return null;
    }

    public static string CuePath(string realPath, int trackNo)
        => $"{realPath}#cue:{trackNo}";

    /// <summary>去重/對照用嘅路徑鍵：真路徑全路徑化+小寫，分曲連曲號。
    /// 假設傳入係絕對路徑（相對路徑會按目前工作目錄解，匯入時已先解好）。</summary>
    public static string NormalizePathKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string trimmed = path.Trim();
        string real = RealPathOf(trimmed);
        int? cue = CueTrackNoOf(trimmed);
        string full;
        try { full = Path.GetFullPath(real); }
        catch { full = real; }
        full = full.Replace('/', '\\');
        if (full.Length > 3) full = full.TrimEnd('\\');
        string key = full.ToLowerInvariant();
        return cue.HasValue ? $"{key}#cue:{cue.Value}" : key;
    }

    private static string RealKeyOf(string path)
        => NormalizePathKey(RealPathOf(path));

    public static string NormalizeForSearch(string? text)
        => (text ?? "").Normalize(NormalizationForm.FormKC).ToLowerInvariant();

    // ---------- Store 讀寫 ----------

    /// <summary>讀 library.json；冇檔回空庫。爛檔：備份做
    /// library.json.bak-&lt;時間&gt; 之後回空庫（唔拋錯阻開程式，
    /// 但原檔保留俾用戶救）。讀入時歌曲按路徑去重、IsMissing 即時核對。</summary>
    public static LibraryData Load()
    {
        lock (IoLock)
        {
            if (!File.Exists(StorePath)) return new LibraryData();
            try
            {
                string text = File.ReadAllText(StorePath);
                var data = JsonSerializer.Deserialize<LibraryData>(text, JsonOptions)
                           ?? new LibraryData();
                // 手改到 "tracks":null 之類：補返空清單，唔好之後先爆。
                if (data.Tracks == null || data.Playlists == null
                    || data.LikedPaths == null)
                {
                    data = new LibraryData
                    {
                        Version = data.Version,
                        Tracks = data.Tracks ?? new List<LibTrack>(),
                        Playlists = data.Playlists ?? new List<LibPlaylist>(),
                        LikedPaths = data.LikedPaths ?? new List<string>(),
                    };
                }
                // 手改/舊檔可能有重複路徑：保留第一份。
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var existsCache = new Dictionary<string, bool>(StringComparer.Ordinal);
                var tracks = new List<LibTrack>(data.Tracks.Count);
                foreach (var t in data.Tracks)
                {
                    if (t == null || string.IsNullOrWhiteSpace(t.Path)) continue;
                    if (!seen.Add(NormalizePathKey(t.Path))) continue;
                    string realKey = RealKeyOf(t.Path);
                    if (!existsCache.TryGetValue(realKey, out bool exists))
                        existsCache[realKey] = exists = File.Exists(t.RealPath);
                    tracks.Add(t.IsMissing == !exists
                        ? t
                        : t with { IsMissing = !exists });
                }
                data.Tracks.Clear();
                data.Tracks.AddRange(tracks);
                for (int i = data.Playlists.Count - 1; i >= 0; i--)
                {
                    var pl = data.Playlists[i];
                    if (pl == null) { data.Playlists.RemoveAt(i); continue; }
                    if (pl.Paths == null)
                        data.Playlists[i] = pl with { Paths = new List<string>() };
                }
                data.LikedPaths.RemoveAll(string.IsNullOrWhiteSpace);
                return data;
            }
            catch
            {
                try
                {
                    string backup = StorePath + ".bak-"
                        + DateTime.Now.ToString("yyyyMMdd-HHmmss",
                            CultureInfo.InvariantCulture);
                    File.Copy(StorePath, backup, overwrite: false);
                }
                catch { /* 備份唔到都照回空庫，唔阻開程式 */ }
                return new LibraryData();
            }
        }
    }

    /// <summary>原子寫入 library.json（暫存檔寫完先取代）。
    /// 失敗拋 IOException，呼叫方要俾用戶知存唔到。</summary>
    public static void Save(LibraryData data)
    {
        lock (IoLock)
        {
            Directory.CreateDirectory(StoreDirectory);
            string json = JsonSerializer.Serialize(data, JsonOptions);
            string tmp = StorePath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create,
                       FileAccess.Write, FileShare.None))
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(json);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, StorePath, overwrite: true);
        }
    }

    public static LibTrack? FindTrack(LibraryData data, string path)
    {
        string key = NormalizePathKey(path);
        return data.Tracks.FirstOrDefault(
            t => NormalizePathKey(t.Path) == key);
    }

    public static List<Track> ToTracks(LibraryData data)
        => data.Tracks.Select(t => t.ToTrack()).ToList();

    /// <summary>改一首歌嘅用戶欄位（釘選封面/歌詞/偏移等）並存檔。
    /// Path 唔准改（主鍵），mutate 改咗都會還原。搵唔到回 false。</summary>
    public static bool UpdateTrack(LibraryData data, string path,
        Func<LibTrack, LibTrack> mutate)
    {
        string key = NormalizePathKey(path);
        int i = data.Tracks.FindIndex(t => NormalizePathKey(t.Path) == key);
        if (i < 0) return false;
        data.Tracks[i] = mutate(data.Tracks[i]) with { Path = data.Tracks[i].Path };
        Save(data);
        return true;
    }

    public static bool SetPinnedCover(LibraryData data, string path, string? cover)
        => UpdateTrack(data, path, t => t with { PinnedCover = cover });

    public static bool SetLyrics(LibraryData data, string path,
        string? lyricsText, double? lyricsOffset)
        => UpdateTrack(data, path, t => t with
        {
            LyricsText = lyricsText,
            LyricsOffset = lyricsOffset,
        });

    /// <summary>按拖動後次序重排音樂庫並存檔；清單冇提及嘅歌跟原次序排尾。</summary>
    public static void SetTrackOrder(LibraryData data,
        IReadOnlyList<string> orderedPaths)
    {
        var byKey = new Dictionary<string, LibTrack>(StringComparer.Ordinal);
        foreach (var t in data.Tracks) byKey[NormalizePathKey(t.Path)] = t;
        var result = new List<LibTrack>(data.Tracks.Count);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (string p in orderedPaths)
        {
            string key = NormalizePathKey(p);
            if (byKey.TryGetValue(key, out var t) && used.Add(key))
                result.Add(t);
        }
        foreach (var t in data.Tracks)
            if (used.Add(NormalizePathKey(t.Path)))
                result.Add(t);
        data.Tracks.Clear();
        data.Tracks.AddRange(result);
        Save(data);
    }

    // ---------- 掃描（純讀取，唔掂 store） ----------

    /// <summary>掃描一批輸入（音訊檔/資料夾/.cue 檔可以溝埋）回歌曲清單，
    /// 已按路徑去重。資料夾遞迴（深度見 ScanOptions），入面嘅歌按路徑排序；
    /// 明確俾嘅檔跟俾嘅次序。CUE 合併檔會展開成分曲（除非熄咗 CueEnabled）。
    /// 唔存在/唔支援嘅輸入靜默跳過（要知邊啲失敗用 AddPaths 嘅 FailedPaths）。</summary>
    public static List<LibTrack> ScanFiles(IEnumerable<string> inputs,
        ScanOptions? options = null)
        => ScanFilesInternal(inputs, options ?? new ScanOptions(), out _);

    public static List<LibTrack> ScanFolder(string folder,
        ScanOptions? options = null)
        => ScanFiles(new[] { folder }, options);

    /// <summary>讀一個音訊檔（有 CUE 就展開分曲，冇就一首）；
    /// 俾 .cue 就讀佢引用嘅音訊檔；其他副檔名回空清單。</summary>
    public static List<LibTrack> ReadTrackFile(string path,
        ScanOptions? options = null)
    {
        options ??= new ScanOptions();
        if (IsCuePath(path)) return ScanFiles(new[] { path }, options);
        if (!IsAudioPath(path) || !File.Exists(path)) return new List<LibTrack>();
        var cache = new ConcurrentDictionary<string, CueFolderIndex>(
            StringComparer.OrdinalIgnoreCase);
        return ReadAudioFile(path, options, cache).Tracks;
    }

    private static List<LibTrack> ScanFilesInternal(IEnumerable<string> inputs,
        ScanOptions options, out List<string> failedPaths)
    {
        var (files, failed) = CollectAudioFiles(inputs, options);
        failedPaths = failed;
        var slots = new List<LibTrack>[files.Count];
        var cache = new ConcurrentDictionary<string, CueFolderIndex>(
            StringComparer.OrdinalIgnoreCase);
        // 指紋 folder 部分（cue+封面圖）按資料夾共用：舊版掃描
        // 逐首重新列舉同資料夾，千首同專輯即千次列舉。
        var folderStampCache =
            new ConcurrentDictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);
        int done = 0;
        // 逐檔開 TagLib 係樽頸，平行讀但保留次序；唔好開太多線程
        // 同用戶部機搶碟（封面/播放同時進行緊）。
        Parallel.For(0, files.Count, new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4),
            CancellationToken = options.CancellationToken,
        }, i =>
        {
            slots[i] = ReadAudioFile(files[i], options, cache,
                folderStampCache).Tracks;
            int d = Interlocked.Increment(ref done);
            options.Progress?.Invoke(d, files.Count, files[i]);
        });
        var result = new List<LibTrack>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in slots)
            foreach (var t in slot)
                if (seen.Add(NormalizePathKey(t.Path)))
                    result.Add(t);
        return result;
    }

    // 展開輸入做音訊檔清單（去重、保留次序）。
    private static (List<string> Files, List<string> Failed) CollectAudioFiles(
        IEnumerable<string> inputs, ScanOptions options)
    {
        var files = new List<string>();
        var failed = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void AddFile(string p)
        {
            string full;
            try { full = Path.GetFullPath(p); } catch { full = p; }
            if (seen.Add(NormalizePathKey(full))) files.Add(full);
        }

        foreach (string input in inputs)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(input)) continue;
            if (Directory.Exists(input))
            {
                var found = new List<string>();
                WalkFolder(input, 0, options, found);
                // 資料夾入面按路徑排序，專輯/碟號次序先至啱；
                // CUE 分曲喺 ReadAudioFile 入面跟曲號，唔受呢度影響。
                found.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (string f in found) AddFile(f);
            }
            else if (File.Exists(input))
            {
                if (IsAudioPath(input)) AddFile(input);
                else if (IsCuePath(input))
                {
                    var resolved = ResolveCueAudioFiles(input);
                    if (resolved.Count == 0) failed.Add(input);
                    foreach (string f in resolved) AddFile(f);
                }
                else failed.Add(input);
            }
            else failed.Add(input);
        }
        return (files, failed);
    }

    private static void WalkFolder(string dir, int depth, ScanOptions options,
        List<string> found)
    {
        options.CancellationToken.ThrowIfCancellationRequested();
        string[] entries;
        try { entries = Directory.GetFileSystemEntries(dir); }
        catch { return; /* 冇權限/已刪除嘅資料夾跳過，唔好成批掃描死 */ }
        Array.Sort(entries, StringComparer.OrdinalIgnoreCase);
        foreach (string entry in entries)
        {
            if (File.Exists(entry))
            {
                // 資料夾入面嘅 .cue 唔使直接處理：音訊檔本身會被收集，
                // 拆分嗰陣經 CueFolderIndex 配返同資料夾嘅 cue。
                if (IsAudioPath(entry)) found.Add(entry);
            }
            else if (options.Recursive && depth < options.MaxDepth
                     && Directory.Exists(entry))
            {
                // 唔跟 reparse point（junction/symlink），免掃到循環/成隻碟。
                try
                {
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                        continue;
                }
                catch { continue; }
                WalkFolder(entry, depth + 1, options, found);
            }
        }
    }

    // 直接俾 .cue 檔：搵佢引用嘅音訊檔。已分好檔案嘅多 FILE cue
    // 每段對應一首獨立歌，段嘅檔案唔喺度就跳過，唔好亂配其他檔。
    private static List<string> ResolveCueAudioFiles(string cuePath)
    {
        var result = new List<string>();
        string? text = ReadTextFileCapped(cuePath);
        if (text == null) return result;
        var sections = ParseCueText(text);
        string dir = Path.GetDirectoryName(Path.GetFullPath(cuePath)) ?? "";
        var index = CueFolderIndex.Build(dir);
        string cueStem = NormName(Path.GetFileNameWithoutExtension(cuePath));
        bool splitMulti = IsSplitMultiFile(sections);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in sections)
        {
            string? audio = null;
            if (!string.IsNullOrEmpty(section.File))
            {
                string candidate = Path.IsPathRooted(section.File)
                    ? section.File
                    : Path.Combine(dir, section.File);
                if (File.Exists(candidate) && IsAudioPath(candidate))
                    audio = candidate;
                else
                {
                    string rs = RefStem(section.File);
                    audio = index.AudioFiles.FirstOrDefault(a =>
                        NormName(Path.GetFileNameWithoutExtension(a)) == rs);
                }
            }
            if (audio == null && !splitMulti)
            {
                audio = index.AudioFiles.FirstOrDefault(a =>
                    NormName(Path.GetFileNameWithoutExtension(a)) == cueStem);
                audio ??= index.AudioFiles.Count == 1 ? index.AudioFiles[0] : null;
            }
            if (audio != null && seen.Add(NormalizePathKey(audio)))
                result.Add(Path.GetFullPath(audio));
        }
        return result;
    }

    private sealed record ReadResult(List<LibTrack> Tracks, bool TagReadOk);

    // 讀一個音訊檔：外置 .cue 優先（用戶改得、睇得到，Refresh 即跟）；
    // 有外置 cue 引用呢個檔但唔拆（已分好檔案等）嗰陣唔好再用內嵌
    // CUESHEET 拆，兩邊講法唔同以睇得到嘅外置檔為準，成個檔一首。
    private static ReadResult ReadAudioFile(string path, ScanOptions options,
        ConcurrentDictionary<string, CueFolderIndex> cache,
        ConcurrentDictionary<string, string>? folderStampCache = null)
    {
        var (baseTrack, embeddedCue, tagOk) = ReadBaseMeta(path);
        // 掃描/加入嗰陣即建立指紋（分曲經 with 複製跟住），
        // 之後 Refresh 未變就唔使再逐首重讀。
        if (tagOk)
            baseTrack = baseTrack with
            {
                SourceStamp = ComputeSourceStamp(
                    path, options, folderStampCache),
            };
        if (!options.CueEnabled)
            return new ReadResult(new List<LibTrack> { baseTrack }, tagOk);
        string dir = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
        var index = cache.GetOrAdd(dir, CueFolderIndex.Build);
        CueSectionInfo? section = index.MatchAudio(path);
        if (section == null && !index.ReferencesAudio(path)
            && embeddedCue != null)
            section = PickEmbeddedCue(embeddedCue, path);
        if (section != null)
        {
            var expanded = ExpandCue(baseTrack, section);
            if (expanded.Count > 1)
                return new ReadResult(expanded, tagOk);
        }
        return new ReadResult(new List<LibTrack> { baseTrack }, tagOk);
    }

    // TagLib 讀標籤。讀唔到（壞檔/唔支援）都照回一首用檔名做歌名，
    // 用戶加入咗嘅嘢唔好靜默消失；TagReadOk=false 俾 Refresh 知
    // 唔好用呢份空標籤覆寫舊資料。
    private static (LibTrack Track, string? EmbeddedCue, bool TagReadOk)
        ReadBaseMeta(string path)
    {
        string full = Path.GetFullPath(path);
        string title = Path.GetFileNameWithoutExtension(full);
        string artist = "", album = "", albumArtist = "", genre = "";
        uint trackNo = 0, discNo = 0, year = 0;
        double duration = 0;
        int sampleRate = 0, bitDepth = 0, bitrate = 0;
        bool hasCover = false, tagOk = false;
        string? lyrics = null, embeddedCue = null;
        long size = 0;
        DateTimeOffset? modified = null;
        try
        {
            var fi = new FileInfo(full);
            size = fi.Length;
            modified = fi.LastWriteTimeUtc;
        }
        catch { /* 攞唔到檔案資訊唔阻加入 */ }
        try
        {
            using var file = TagLib.File.Create(full);
            var tag = file.Tag;
            if (tag != null)
            {
                if (!string.IsNullOrWhiteSpace(tag.Title)) title = tag.Title.Trim();
                artist = JoinNames(tag.Performers);
                albumArtist = JoinNames(tag.AlbumArtists);
                if (artist.Length == 0) artist = albumArtist;
                album = (tag.Album ?? "").Trim();
                genre = (tag.FirstGenre ?? "").Trim();
                trackNo = tag.Track;
                discNo = tag.Disc;
                year = tag.Year;
                lyrics = CleanLyrics(tag.Lyrics);
                // 淨睇有冇圖，唔掂 Data：逐首掂成張封面 bytes
                // 係刷新 RAM churn 來源之一。
                hasCover = tag.Pictures is { Length: > 0 };
            }
            var props = file.Properties;
            if (props != null)
            {
                duration = props.Duration.TotalSeconds;
                sampleRate = props.AudioSampleRate;
                bitDepth = props.BitsPerSample;
                bitrate = props.AudioBitrate;
            }
            embeddedCue = ExtractEmbeddedCue(file);
            tagOk = true;
        }
        catch { /* 標籤讀唔到：用檔名，照加入 */ }

        // 同名 .lrc/.txt 優先過內嵌歌詞（舊版掃描行為）。
        foreach (string ext in new[] { ".lrc", ".txt" })
        {
            string sidecar = Path.ChangeExtension(full, ext);
            if (!File.Exists(sidecar)) continue;
            string? text = ReadTextFileCapped(sidecar);
            if (!string.IsNullOrWhiteSpace(text))
            {
                lyrics = CleanLyrics(StripSongPathMarker(text));
                break;
            }
        }

        var track = new LibTrack
        {
            Path = full,
            Title = title,
            Artist = artist,
            Album = album,
            AlbumArtist = albumArtist,
            Genre = genre,
            TrackNumber = trackNo,
            DiscNumber = discNo,
            Year = year,
            DurationSecs = duration,
            LyricsText = lyrics,
            HasEmbeddedCover = hasCover,
            SampleRateHz = sampleRate,
            BitDepth = bitDepth,
            BitrateKbps = bitrate,
            FileSizeBytes = size,
            FileModifiedUtc = modified,
            AddedAt = DateTimeOffset.Now,
            IsMissing = !File.Exists(full),
        };
        return (track, embeddedCue, tagOk);
    }

    private static string JoinNames(string[]? names)
        => names == null
            ? ""
            : string.Join(" / ", names
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n.Trim()));

    private static string? CleanLyrics(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string cleaned = text.TrimStart('\uFEFF').Replace("\0", "").Trim();
        if (cleaned.Length == 0 || cleaned.Length > 200_000) return null;
        return cleaned;
    }

    // 標記行整行剝（路徑有 ] 唔可以喺第一個 ] 截斷，見
    // CoversLyrics.StripSongPathMarker 同一規則）。
    private static string StripSongPathMarker(string text)
    {
        string body = text;
        while (true)
        {
            string trimmed = body.TrimStart('\uFEFF', '\r', '\n');
            int nl = trimmed.IndexOf('\n');
            string first = (nl >= 0 ? trimmed[..nl] : trimmed)
                .TrimEnd('\r').Trim();
            if ((first.StartsWith("[x-song-path:", StringComparison.Ordinal)
                    || first.StartsWith("[x-online-cache:",
                        StringComparison.Ordinal))
                && first.EndsWith("]", StringComparison.Ordinal))
            {
                body = nl >= 0 ? trimmed[(nl + 1)..] : "";
                continue;
            }
            body = trimmed;
            break;
        }
        return Regex.Replace(body,
            @"\[x-online-cache:[^\]]*\]\r?\n?", "");
    }

    // 內嵌 CUE：FLAC/Vorbis/Opus 嘅 CUESHEET 欄、ID3 TXXX 描述
    // CUESHEET、MP4 ©cue。內容要有 TRACK 先算數，免同名普通文字欄誤觸發。
    private static string? ExtractEmbeddedCue(TagLib.File file)
    {
        string? Valid(string? text)
            => text != null && text.Length <= 200_000
               && text.Contains("TRACK", StringComparison.OrdinalIgnoreCase)
                ? text
                : null;
        try
        {
            if (file.GetTag(TagLib.TagTypes.Xiph, false)
                is TagLib.Ogg.XiphComment xiph)
            {
                foreach (string name in new[] { "CUESHEET", "CUE" })
                {
                    string[]? values = xiph.GetField(name);
                    if (values != null)
                        foreach (string v in values)
                            if (Valid(v) is string hit) return hit;
                }
            }
        }
        catch { /* 呢種標籤讀唔到就試下一種 */ }
        try
        {
            if (file.GetTag(TagLib.TagTypes.Id3v2, false)
                is TagLib.Id3v2.Tag id3)
            {
                foreach (var frame in
                         id3.GetFrames<TagLib.Id3v2.UserTextInformationFrame>())
                {
                    string desc = (frame.Description ?? "").Trim()
                        .ToUpperInvariant()
                        .Replace(" ", "").Replace("_", "").Replace("-", "");
                    if (desc != "CUESHEET" && desc != "CUE") continue;
                    if (frame.Text != null)
                        foreach (string v in frame.Text)
                            if (Valid(v) is string hit) return hit;
                }
            }
        }
        catch { /* 同上 */ }
        try
        {
            if (file.GetTag(TagLib.TagTypes.Apple, false)
                is TagLib.Mpeg4.AppleTag apple)
            {
                // ©cue atom：© 係 0xA9 一個 byte。
                var atom = new TagLib.ByteVector(
                    new byte[] { 0xA9, (byte)'c', (byte)'u', (byte)'e' });
                foreach (string v in apple.GetText(atom))
                    if (Valid(v) is string hit) return hit;
            }
        }
        catch { /* 同上 */ }
        return null;
    }

    /// <summary>淨讀一個音訊檔嘅內嵌 CUE 文字（冇就 null）。</summary>
    public static string? ReadEmbeddedCueText(string audioPath)
    {
        try
        {
            using var file = TagLib.File.Create(audioPath);
            return ExtractEmbeddedCue(file);
        }
        catch { return null; }
    }

    // 文字檔讀取（.cue/.lrc/.m3u）：上限 1MB，編碼認 BOM/UTF-8，
    // 唔係 UTF-8 就試 GBK/Big5/Shift-JIS/EUC-JP（同歌詞解碼
    // 一致，CodePages provider 喺 App 啟動已註冊），揀漢字假名
    // 最合理嗰個；舊版退 Latin1，嗰啲 cue 標題/歌手全亂碼。
    private static string? ReadTextFileCapped(string path, int maxBytes = 1_048_576)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length > maxBytes) return null;
            return DecodeTextBytes(File.ReadAllBytes(path));
        }
        catch { return null; }
    }

    private static string DecodeTextBytes(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB
            && bytes[2] == 0xBF)
            return new UTF8Encoding(false).GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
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
                    long cjk = text.Count(c =>
                        c is >= '\u4E00' and <= '\u9FFF'
                        or >= '\u3040' and <= '\u30FF');
                    long kana = text.Count(c =>
                        c is >= '\u3040' and <= '\u30FF');
                    long score = cjk * 2 + kana * 3;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = text;
                    }
                }
                catch { /* 呢個碼頁解唔到，試下一個 */ }
            }
            return best ?? Encoding.Latin1.GetString(bytes);
        }
    }

    // ---------- CUE 解析/配對/展開（照舊版 library.rs 語意移植） ----------

    private sealed class CueTrackBuilder
    {
        public int No;
        public string? Title;
        public string? Performer;
        public double StartSecs;
        public double? PregapSecs;
        public double? PregapDurationSecs;
        public bool HasIndex01;
        public bool IsAudio = true;
        public CueTrackInfo Build() => new(No, Title, Performer, StartSecs,
            PregapSecs, PregapDurationSecs, HasIndex01, IsAudio);
    }

    private sealed class CueSectionBuilder
    {
        public string File = "";
        public string? AlbumTitle;
        public string? AlbumPerformer;
        public List<CueTrackBuilder> Tracks = new();
        public int Index01Count;
        public CueSectionInfo Build() => new(File, AlbumTitle, AlbumPerformer,
            Tracks.Select(t => t.Build()).ToList(), Index01Count);
    }

    /// <summary>解析 CUE 文字做 FILE 段清單（唔掂檔案系統）。</summary>
    public static List<CueSectionInfo> ParseCueText(string text)
    {
        // BOM 唔剝走第一行指令會認唔到（例如 BOM+FILE）；CRLF 靠 Trim。
        text = text.TrimStart('\uFEFF');
        var sections = new List<CueSectionBuilder>();
        string? albumTitle = null, albumPerformer = null;
        // 目前分曲只認最後一段 FILE 入面嘅 TRACK：FILE 之後、TRACK
        // 之前嘅 TITLE/PERFORMER 係專輯資料，唔可以寫入上一段
        // 最後一首歌（段界要分清楚）。
        CueTrackBuilder? CurrentTrack() =>
            sections.Count > 0 && sections[^1].Tracks.Count > 0
                ? sections[^1].Tracks[^1] : null;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            int sp = line.IndexOfAny(new[] { ' ', '\t' });
            string cmd = (sp < 0 ? line : line[..sp]).ToUpperInvariant();
            string rest = sp < 0 ? "" : line[(sp + 1)..].Trim();
            switch (cmd)
            {
                case "FILE":
                {
                    // FILE "name.flac" APE / WAVE / MP3 / BINARY…：
                    // 尾嘅類型 token 唔理係咩都接受；冇引號而檔名有空格
                    // 嗰陣，剝走尾 token 就係成個檔名。
                    string name;
                    if (rest.StartsWith('"'))
                        name = rest[1..].Split('"')[0];
                    else if (rest.StartsWith('\''))
                        name = rest[1..].Split('\'')[0];
                    else
                    {
                        var parts = rest.Split(
                            new[] { ' ', '\t' },
                            StringSplitOptions.RemoveEmptyEntries).ToList();
                        if (parts.Count > 1 && new[]
                            {
                                "WAVE", "APE", "MP3", "BINARY", "MOTOROLA",
                                "FLAC", "AIFF", "OGG", "WAV", "AAC", "M4A",
                            }.Contains(parts[^1].ToUpperInvariant()))
                            parts.RemoveAt(parts.Count - 1);
                        name = string.Join(" ", parts);
                    }
                    sections.Add(new CueSectionBuilder
                    {
                        File = name,
                        AlbumTitle = albumTitle,
                        AlbumPerformer = albumPerformer,
                    });
                    break;
                }
                case "TRACK":
                {
                    if (sections.Count == 0)
                    {
                        // 冇 FILE 行嘅 cue：開一個冇檔名嘅段，配對靠
                        // 同 stem / 同資料夾唯一音訊檔。
                        sections.Add(new CueSectionBuilder
                        {
                            AlbumTitle = albumTitle,
                            AlbumPerformer = albumPerformer,
                        });
                    }
                    var section = sections[^1];
                    var parts = rest.Split(new[] { ' ', '\t' },
                        StringSplitOptions.RemoveEmptyEntries);
                    int no = parts.Length > 0
                             && int.TryParse(parts[0], out int parsed)
                        ? parsed
                        : section.Tracks.Count + 1;
                    // TRACK nn AUDIO 先係歌；MODE1/2048 等 data track
                    // 唔展開。冇寫類型當 AUDIO（容忍）。
                    bool isAudio = parts.Length < 2
                        || string.Equals(parts[1], "AUDIO",
                            StringComparison.OrdinalIgnoreCase);
                    section.Tracks.Add(new CueTrackBuilder
                    {
                        No = no,
                        IsAudio = isAudio,
                    });
                    break;
                }
                case "TITLE":
                {
                    string v = CueUnquote(rest);
                    var track = CurrentTrack();
                    if (track != null) track.Title = v;
                    else if (sections.Count > 0)
                    {
                        sections[^1].AlbumTitle = v;
                        albumTitle = v;
                    }
                    else albumTitle = v;
                    break;
                }
                case "PERFORMER":
                {
                    string v = CueUnquote(rest);
                    var track = CurrentTrack();
                    if (track != null) track.Performer = v;
                    else if (sections.Count > 0)
                    {
                        sections[^1].AlbumPerformer = v;
                        albumPerformer = v;
                    }
                    else albumPerformer = v;
                    break;
                }
                case "INDEX":
                {
                    var parts = rest.Split(new[] { ' ', '\t' },
                        StringSplitOptions.RemoveEmptyEntries);
                    int idx = parts.Length > 0
                              && int.TryParse(parts[0], out int parsedIdx)
                        ? parsedIdx
                        : 1;
                    double? secs = parts.Length > 1 ? CueTime(parts[1]) : null;
                    if (idx == 1 && sections.Count > 0)
                    {
                        // INDEX 01 計入而家呢段 FILE，就算首歌嘅 TRACK
                        // 宣告喺上一段尾（已分好檔案 cue 嘅寫法）都照計，
                        // 每段一條就係已分好檔案，唔拆。
                        sections[^1].Index01Count++;
                    }
                    var track = CurrentTrack();
                    if (track != null && secs.HasValue)
                    {
                        if (idx == 0) track.PregapSecs = secs;
                        else if (idx == 1)
                        {
                            track.StartSecs = secs.Value;
                            track.HasIndex01 = true;
                        }
                    }
                    break;
                }
                case "PREGAP":
                {
                    var track = CurrentTrack();
                    string first = rest.Split(new[] { ' ', '\t' },
                        StringSplitOptions.RemoveEmptyEntries)
                        .FirstOrDefault() ?? "";
                    if (track != null) track.PregapDurationSecs = CueTime(first);
                    break;
                }
            }
        }
        // 最尾一段可能得 INDEX 01 冇 TRACK（已分好檔案 cue 最後一首
        // 嘅 TRACK 宣告喺上一段尾），嗰段都要保留，先數得啱段數。
        return sections
            .Where(s => s.Tracks.Count > 0 || s.Index01Count > 0)
            .Select(s => s.Build())
            .ToList();
    }

    public static List<CueSectionInfo> ParseCueFile(string cuePath)
    {
        string? text = ReadTextFileCapped(cuePath);
        return text == null ? new List<CueSectionInfo>() : ParseCueText(text);
    }

    /// <summary>多 FILE 已分好檔案 cue：每段 FILE 得一條 INDEX 01，
    /// 即係每首歌已經係獨立檔案，cue 只係成張碟嘅目錄，唔可以再展開。</summary>
    public static bool IsSplitMultiFile(IReadOnlyList<CueSectionInfo> sections)
        => sections.Count > 1 && sections.All(s => s.Index01Count == 1);

    // 一段入面真正屬於呢個檔、可以展開嘅分曲：AUDIO track，而且
    // INDEX 01 喺同一段（第一首冇寫 INDEX 01 當由 0:00 開始，容忍
    // 呢種寫法；段尾下一首嘅 stub 冇 INDEX 01 會被剔走）。
    private static List<CueTrackInfo> CueIncludedTracks(CueSectionInfo section)
        => section.Tracks
            .Where((t, i) => t.IsAudio
                             && (t.HasIndex01 || (i == 0 && t.PregapSecs == null)))
            .ToList();

    /// <summary>呢段可唔可以安全拆分曲：至少兩首屬於呢個檔嘅分曲、
    /// 曲號唔重複（重複曲號虛擬路徑會撞主鍵，唔確定就唔拆，成個檔一首）。</summary>
    public static bool IsCueSectionSplittable(CueSectionInfo section)
    {
        var included = CueIncludedTracks(section);
        // INDEX 01 要嚴格遞增：唔遞增（寫錯/亂序）拆出嚟時長同
        // 邊界全部錯，唔確定就唔拆，成個檔一首。
        bool increasing = true;
        for (int i = 1; i < included.Count; i++)
            if (included[i].StartSecs <= included[i - 1].StartSecs)
                increasing = false;
        return included.Count >= 2 && increasing
               && included.Select(t => t.No).Distinct().Count() == included.Count;
    }

    /// <summary>由原檔 meta + cue 段展開虛擬分曲。pregap（INDEX 00）屬
    /// 上一首：邊界 = 下一首 INDEX 01；最後一首去到檔案結尾。INDEX 00
    /// 只係下一首嘅 pregap 起點，唔做切歌邊界，否則上一首會喺中段被
    /// 切走、下一首時長亦會短咗成段 pregap。</summary>
    public static List<LibTrack> ExpandCue(LibTrack baseTrack,
        CueSectionInfo section)
    {
        double total = baseTrack.DurationSecs;
        var included = CueIncludedTracks(section);
        // 防禦：starts 唔遞增唔展開（時長會變成去到檔尾嘅假長度）
        for (int i = 1; i < included.Count; i++)
            if (included[i].StartSecs <= included[i - 1].StartSecs)
                return new List<LibTrack> { baseTrack };
        var result = new List<LibTrack>();
        for (int i = 0; i < included.Count; i++)
        {
            var t = included[i];
            double start = Math.Max(0, t.StartSecs);
            if (total > 0 && start >= total) continue;
            double? end = null;
            if (i + 1 < included.Count && included[i + 1].StartSecs > start)
                end = included[i + 1].StartSecs;
            else if (total > start)
                end = total;
            result.Add(baseTrack with
            {
                Path = CuePath(baseTrack.RealPath, t.No),
                Title = !string.IsNullOrWhiteSpace(t.Title)
                    ? t.Title.Trim()
                    : $"Track {t.No:00}",
                Artist = FirstNonEmpty(t.Performer, section.AlbumPerformer,
                    baseTrack.Artist),
                Album = FirstNonEmpty(section.AlbumTitle, baseTrack.Album),
                DurationSecs = end.HasValue ? Math.Max(0, end.Value - start) : 0,
                CueStartSecs = start,
                CueEndSecs = end,
                CueTrackNo = t.No,
                // 同名 .lrc/內嵌歌詞係成個檔嘅，唔套落分曲。
                LyricsText = null,
                LyricsOffset = null,
            });
        }
        return result;
    }

    /// <summary>由內嵌 cue 文字揀段：多段嗰陣揀 FILE 檔名/stem 對上
    /// 呢個音訊檔嗰段，冇對上就第一段可拆嘅。已分好檔案（多 FILE
    /// 每段一條 INDEX 01）回 null，唔拆。</summary>
    public static CueSectionInfo? PickEmbeddedCue(string text, string audioPath)
    {
        var sections = ParseCueText(text);
        if (sections.Count == 0 || IsSplitMultiFile(sections)) return null;
        string audioName = Path.GetFileName(audioPath).ToLowerInvariant();
        string stem = NormName(Path.GetFileNameWithoutExtension(audioPath));
        foreach (var section in sections)
        {
            string refName = Path.GetFileName(section.File).ToLowerInvariant();
            if ((!string.IsNullOrEmpty(refName) && refName == audioName)
                || (!string.IsNullOrEmpty(section.File)
                    && RefStem(section.File) == stem))
            {
                // 段入面得一條 INDEX 01 = 呢個檔本身一首歌，唔拆。
                return IsCueSectionSplittable(section) ? section : null;
            }
        }
        return sections.FirstOrDefault(IsCueSectionSplittable);
    }

    /// <summary>搵同資料夾外置 .cue 入面配呢個音訊檔嘅段（容忍 FILE
    /// 副檔名唔同等寫法）；冇/唔拆得回 null。唔包內嵌 CUE。</summary>
    public static CueSectionInfo? FindCueForAudio(string audioPath)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(audioPath)) ?? "";
        return CueFolderIndex.Build(dir).MatchAudio(audioPath);
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        return "";
    }

    private static string CueUnquote(string v)
    {
        v = v.Trim();
        if (v.Length >= 2
            && ((v.StartsWith('"') && v.EndsWith('"'))
                || (v.StartsWith('\'') && v.EndsWith('\''))))
            return v[1..^1].Trim();
        return v;
    }

    // mm:ss:ff（ff = 1/75 秒）；亦接受 mm:ss.xx 小數秒寫法。
    private static double? CueTime(string v)
    {
        v = v.Trim().Trim('"');
        int dot = v.LastIndexOfAny(new[] { '.', ',' });
        if (dot > 0)
        {
            string ms = v[..dot], frac = v[(dot + 1)..];
            var msParts = ms.Split(':');
            if (msParts.Length == 2 && frac.Length > 0
                && frac.All(char.IsAsciiDigit)
                && double.TryParse(msParts[0], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double m)
                && double.TryParse(msParts[1], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double sec)
                && double.TryParse(frac, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double f))
                return m * 60 + sec + f / Math.Pow(10, frac.Length);
        }
        var parts = v.Split(':');
        if (parts.Length == 3
            && double.TryParse(parts[0], NumberStyles.Float,
                CultureInfo.InvariantCulture, out double mm)
            && double.TryParse(parts[1], NumberStyles.Float,
                CultureInfo.InvariantCulture, out double ss)
            && double.TryParse(parts[2], NumberStyles.Float,
                CultureInfo.InvariantCulture, out double ff))
            return mm * 60 + ss + ff / 75.0;
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float,
                CultureInfo.InvariantCulture, out double m2)
            && double.TryParse(parts[1], NumberStyles.Float,
                CultureInfo.InvariantCulture, out double s2))
            return m2 * 60 + s2;
        return null;
    }

    // 檔名正規化比較：去空格/標點/大小楷，全形半形差異都當同名。
    private static string NormName(string v)
    {
        var sb = new StringBuilder(v.Length);
        foreach (char raw in v)
        {
            char c = raw is >= '\uFF01' and <= '\uFF5E'
                ? (char)(raw - 0xFEE0)
                : raw;
            c = char.ToLowerInvariant(c);
            if (char.IsLetterOrDigit(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    private static string RefStem(string file)
        => NormName(Path.GetFileNameWithoutExtension(file));

    // 一個資料夾入面嘅 cue 索引（成批掃描共用，唔使逐首重掃資料夾）。
    private sealed class CueFolderIndex
    {
        public List<(string CuePath, List<CueSectionInfo> Sections)> Cues
            = new();
        public List<string> AudioFiles = new();

        public static CueFolderIndex Build(string dir)
        {
            var index = new CueFolderIndex();
            string[] entries;
            try { entries = Directory.GetFiles(dir); }
            catch { return index; }
            Array.Sort(entries, StringComparer.OrdinalIgnoreCase);
            foreach (string p in entries)
            {
                if (IsCuePath(p))
                {
                    string? text = ReadTextFileCapped(p);
                    if (text == null) continue;
                    var parsed = ParseCueText(text);
                    if (parsed.Count > 0) index.Cues.Add((p, parsed));
                }
                else if (IsAudioPath(p))
                {
                    index.AudioFiles.Add(p);
                }
            }
            return index;
        }

        // 配對優先次序：FILE 檔名完全對上 > FILE stem 對上（副檔名
        // 唔同，例如 cue 寫 .wav 實際係 .flac）> cue 檔同 stem（單段）>
        // 資料夾得一個音訊檔而 cue 單段（檔名完全唔同都配）。
        // 同一優先級有兩份唔同內容嘅 cue 都對上：唔確定用邊份，唔拆。
        public CueSectionInfo? MatchAudio(string audioPath)
        {
            string audioName = Path.GetFileName(audioPath).ToLowerInvariant();
            string stem = NormName(Path.GetFileNameWithoutExtension(audioPath));

            static string Signature(CueSectionInfo s) => string.Join(";",
                s.Tracks.Select(t =>
                    $"{t.No}|{t.Title}|{t.Performer}|{t.StartSecs}|{t.PregapSecs}"));

            // null = 呢級冇候選，去下一級；(true, null) = 有候選但
            // 內容互相矛盾，唔拆；(true, section) = 唯一候選。
            (bool Found, CueSectionInfo? Section) Pick(
                List<CueSectionInfo> candidates)
            {
                if (candidates.Count == 0) return (false, null);
                string sig = Signature(candidates[0]);
                return candidates.All(c => Signature(c) == sig)
                    ? (true, candidates[0])
                    : (true, null);
            }

            var usable = Cues.Select(c => c.Sections)
                .Where(s => !IsSplitMultiFile(s)).ToList();

            var cands = usable.SelectMany(s => s)
                .Where(IsCueSectionSplittable)
                .Where(s =>
                {
                    string refName = Path.GetFileName(s.File)
                        .ToLowerInvariant();
                    return refName.Length > 0 && refName == audioName;
                }).ToList();
            var pick = Pick(cands);
            if (pick.Found) return pick.Section;

            cands = usable.SelectMany(s => s)
                .Where(IsCueSectionSplittable)
                .Where(s => s.File.Length > 0 && RefStem(s.File) == stem)
                .ToList();
            pick = Pick(cands);
            if (pick.Found) return pick.Section;

            cands = Cues
                .Where(c => !IsSplitMultiFile(c.Sections)
                            && c.Sections.Count == 1
                            && IsCueSectionSplittable(c.Sections[0]))
                .Where(c => NormName(
                    Path.GetFileNameWithoutExtension(c.CuePath)) == stem)
                .Select(c => c.Sections[0]).ToList();
            pick = Pick(cands);
            if (pick.Found) return pick.Section;

            if (AudioFiles.Count == 1 && Cues.Count == 1
                && Cues[0].Sections.Count == 1
                && IsCueSectionSplittable(Cues[0].Sections[0]))
                return Cues[0].Sections[0];
            return null;
        }

        // 同資料夾有冇外置 .cue 引用呢個音訊檔（唔理拆唔拆得）：
        // 有外置 cue 但唔拆嗰陣，唔好再用內嵌 CUESHEET 拆。
        public bool ReferencesAudio(string audioPath)
        {
            string audioName = Path.GetFileName(audioPath).ToLowerInvariant();
            string stem = NormName(Path.GetFileNameWithoutExtension(audioPath));
            foreach (var (cuePath, sections) in Cues)
            {
                foreach (var s in sections)
                {
                    string refName = Path.GetFileName(s.File)
                        .ToLowerInvariant();
                    if ((refName.Length > 0 && refName == audioName)
                        || (s.File.Length > 0 && RefStem(s.File) == stem))
                        return true;
                }
                if (sections.Count == 1
                    && NormName(Path.GetFileNameWithoutExtension(cuePath))
                        == stem)
                    return true;
            }
            return false;
        }
    }

    // ---------- 加入/移除/清空/重新整理 ----------

    /// <summary>加入歌曲/資料夾/.cue（溝埋都得）入音樂庫並存檔。
    /// 路徑去重：已喺庫嘅跳過計入 SkippedDuplicates。庫入面得成個檔、
    /// 而家掃到 CUE 分曲嗰陣，分曲會取代成個檔嗰行（ReplacedWholeFiles）；
    /// 反之庫已有分曲、加入成個檔會當重複跳過，唔會全檔+分曲並存重複。
    /// 唔存在/唔支援嘅輸入列入 FailedPaths。取消掃描唔會改到個庫。</summary>
    public static AddResult AddPaths(LibraryData data,
        IEnumerable<string> inputs, ScanOptions? options = null)
    {
        options ??= new ScanOptions();
        var scanned = ScanFilesInternal(inputs, options, out var failed);
        var (added, skipped, replaced) = MergeScanned(data, scanned);
        Save(data);
        return new AddResult(added, skipped, replaced, failed);
    }

    public static AddResult AddFolder(LibraryData data, string folder,
        ScanOptions? options = null)
        => AddPaths(data, new[] { folder }, options);

    // 將掃描結果併入個庫（唔存檔，俾匯入共用）。
    private static (List<LibTrack> Added, int Skipped, int ReplacedWholeFiles)
        MergeScanned(LibraryData data, IEnumerable<LibTrack> scanned)
    {
        var added = new List<LibTrack>();
        int skipped = 0, replaced = 0;
        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var wholeIndexByReal = new Dictionary<string, int>(StringComparer.Ordinal);
        var realsWithSubs = new HashSet<string>(StringComparer.Ordinal);
        void Reindex()
        {
            byKey.Clear();
            wholeIndexByReal.Clear();
            realsWithSubs.Clear();
            for (int i = 0; i < data.Tracks.Count; i++)
            {
                var t = data.Tracks[i];
                byKey[NormalizePathKey(t.Path)] = i;
                if (t.IsCueTrack) realsWithSubs.Add(RealKeyOf(t.Path));
                else wholeIndexByReal[RealKeyOf(t.Path)] = i;
            }
        }
        Reindex();
        // 取代成個檔嗰陣，後續分曲要順住插喺原位後面，唔好散去庫尾。
        var nextInsertByReal = new Dictionary<string, int>(StringComparer.Ordinal);
        // 整檔俾分曲取代：釘選搬去全部分曲，清單/讚好整檔引用
        // 最後展開做分曲，唔好淨係第一首有封面、引用變幽靈。
        var replacedWholeByReal = new Dictionary<string, (string Path, string? Pinned)>(
            StringComparer.Ordinal);
        foreach (var track in scanned)
        {
            string key = NormalizePathKey(track.Path);
            string realKey = RealKeyOf(track.Path);
            if (byKey.ContainsKey(key))
            {
                skipped++;
                continue;
            }
            if (track.IsCueTrack
                && wholeIndexByReal.TryGetValue(realKey, out int wholeIdx))
            {
                // 分曲取代成個檔嗰行（保留位置同加入時間）。
                var whole = data.Tracks[wholeIdx];
                var sub = track with
                {
                    AddedAt = whole.AddedAt,
                    PinnedCover = track.PinnedCover ?? whole.PinnedCover,
                };
                data.Tracks[wholeIdx] = sub;
                added.Add(sub);
                replaced++;
                replacedWholeByReal[realKey] = (whole.Path, whole.PinnedCover);
                nextInsertByReal[realKey] = wholeIdx + 1;
                Reindex();
                continue;
            }
            if (!track.IsCueTrack && realsWithSubs.Contains(realKey))
            {
                skipped++; // 已有分曲，成個檔唔再加入
                continue;
            }
            var toAdd = track;
            if (track.IsCueTrack
                && replacedWholeByReal.TryGetValue(realKey, out var replacedWhole)
                && string.IsNullOrEmpty(track.PinnedCover)
                && !string.IsNullOrEmpty(replacedWhole.Pinned))
                toAdd = track with { PinnedCover = replacedWhole.Pinned };
            if (track.IsCueTrack
                && nextInsertByReal.TryGetValue(realKey, out int insertAt))
            {
                data.Tracks.Insert(Math.Min(insertAt, data.Tracks.Count), toAdd);
                nextInsertByReal[realKey] = insertAt + 1;
            }
            else
            {
                data.Tracks.Add(toAdd);
            }
            added.Add(toAdd);
            Reindex();
        }
        if (replacedWholeByReal.Count > 0)
        {
            var remap = new Dictionary<string, List<string>>(
                StringComparer.Ordinal);
            foreach (var (realKey, whole) in replacedWholeByReal)
            {
                var subs = data.Tracks
                    .Where(t => t.IsCueTrack && RealKeyOf(t.Path) == realKey)
                    .Select(t => t.Path).ToList();
                if (subs.Count > 0)
                    remap[NormalizePathKey(whole.Path)] = subs;
            }
            ApplyRemap(data, remap);
        }
        return (added, skipped, replaced);
    }

    /// <summary>由音樂庫移除歌曲並存檔（唔刪真檔案）。俾成個檔路徑
    /// （冇 #cue:）而庫入面係佢嘅分曲嗰陣，成組分曲一齊移除；
    /// 俾分曲路徑就淨移除嗰首。removeFromPlaylists=true（預設）同時
    /// 清走播放清單/讚好入面嘅引用，免留低幽靈項目；false 就保留引用，
    /// 之後重新加入同一首歌會自動接返。回實際移除首數。</summary>
    public static int RemoveTracks(LibraryData data,
        IEnumerable<string> paths, bool removeFromPlaylists = true)
    {
        var exactKeys = new HashSet<string>(StringComparer.Ordinal);
        var wholeRealKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string p in paths)
        {
            exactKeys.Add(NormalizePathKey(p));
            if (CueTrackNoOf(p) == null) wholeRealKeys.Add(RealKeyOf(p));
        }
        var removedKeys = new HashSet<string>(StringComparer.Ordinal);
        int removed = data.Tracks.RemoveAll(t =>
        {
            string key = NormalizePathKey(t.Path);
            bool hit = exactKeys.Contains(key)
                       || wholeRealKeys.Contains(RealKeyOf(t.Path));
            if (hit) removedKeys.Add(key);
            return hit;
        });
        if (removed > 0 && removeFromPlaylists)
        {
            foreach (var pl in data.Playlists)
            {
                int before = pl.Paths.Count;
                pl.Paths.RemoveAll(
                    p => removedKeys.Contains(NormalizePathKey(p)));
                if (pl.Paths.Count != before)
                    pl.ModifiedAt = DateTimeOffset.Now;
            }
            data.LikedPaths.RemoveAll(
                p => removedKeys.Contains(NormalizePathKey(p)));
        }
        if (removed > 0) Save(data);
        return removed;
    }

    /// <summary>清空音樂庫並存檔（唔刪真檔案）。播放清單本身保留但
    /// 入面嘅歌清走（deletePlaylists=true 就連清單一齊刪），讚好清走。
    /// 回移除首數。呼叫前 MainWindow 自己做確認對話框。</summary>
    public static int ClearLibrary(LibraryData data,
        bool deletePlaylists = false)
    {
        int removed = data.Tracks.Count;
        data.Tracks.Clear();
        data.LikedPaths.Clear();
        if (deletePlaylists)
        {
            data.Playlists.Clear();
        }
        else
        {
            foreach (var pl in data.Playlists)
            {
                if (pl.Paths.Count == 0) continue;
                pl.Paths.Clear();
                pl.ModifiedAt = DateTimeOffset.Now;
            }
        }
        Save(data);
        return removed;
    }

    // 來源指紋 = 音訊檔大小+修改時間、同資料夾全部 .cue 嘅
    // 大小+修改時間、同名 .lrc/.txt 大小+修改時間、CUE 開關
    // 狀態。任何一樣變咗先重讀標籤；全部未變 Refresh 跳過
    // TagLib——舊版每次刷新逐首開檔讀標籤/封面/歌詞，千首
    // 大陣列 churn 令 RAM 升到 400MB+ 唔還。計算失敗回 null
    // （唔跳過、唔存，免指紋永遠對唔上/永遠誤判未變）。
    private static string? ComputeSourceStamp(string realPath,
        ScanOptions options,
        ConcurrentDictionary<string, string>? folderStampCache = null)
    {
        var sb = new StringBuilder();
        sb.Append(options.CueEnabled ? '1' : '0')
          .Append(options.CueAutoSplitOld ? '1' : '0');
        try
        {
            var fi = new FileInfo(realPath);
            if (!fi.Exists) return null;
            sb.Append('|').Append(fi.Length).Append(':')
              .Append(fi.LastWriteTimeUtc.Ticks);
        }
        catch { return null; }
        string dir = Path.GetDirectoryName(
            Path.GetFullPath(realPath)) ?? "";
        // 同資料夾 .cue + 封面候選圖（同層+上一層）：folder cover
        // 新增/改名/換圖都要令指紋變，唔係 Refresh 當未變跳過，
        // 新封面永遠唔出現、刪走嘅 CoverPath 永遠唔清。成組
        // 雜湊做短字串，唔好逐張圖名塞入每首歌指紋。cache 按
        // 資料夾共用，掃描平行都安全（ConcurrentDictionary）。
        string? folderStamp = null;
        if (folderStampCache == null
            || !folderStampCache.TryGetValue(dir, out folderStamp))
        {
            var csb = new StringBuilder();
            try
            {
                foreach (string cue in Directory.GetFiles(dir)
                             .Where(IsCuePath)
                             .OrderBy(p => p,
                                 StringComparer.OrdinalIgnoreCase))
                {
                    var cfi = new FileInfo(cue);
                    csb.Append('|').Append(Path.GetFileName(cue))
                       .Append(':').Append(cfi.Length).Append(':')
                       .Append(cfi.LastWriteTimeUtc.Ticks);
                }
                string? parent = Path.GetDirectoryName(dir);
                foreach (string? folder in new[] { dir, parent })
                {
                    if (string.IsNullOrEmpty(folder)) continue;
                    foreach (string img in Directory.GetFiles(folder)
                                 .Where(IsCoverImagePath)
                                 .OrderBy(p => p,
                                     StringComparer.OrdinalIgnoreCase))
                    {
                        var ifi = new FileInfo(img);
                        csb.Append("|img:")
                           .Append(folder == dir ? "" : "../")
                           .Append(Path.GetFileName(img))
                           .Append(':').Append(ifi.Length).Append(':')
                           .Append(ifi.LastWriteTimeUtc.Ticks);
                    }
                }
            }
            catch { return null; }
            folderStamp = "|f:" + Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes(csb.ToString())))[..16];
            if (folderStampCache != null)
                folderStampCache[dir] = folderStamp;
        }
        sb.Append(folderStamp);
        foreach (string ext in new[] { ".lrc", ".txt" })
        {
            try
            {
                var sfi = new FileInfo(
                    Path.ChangeExtension(realPath, ext));
                if (sfi.Exists)
                    sb.Append('|').Append(ext).Append(':')
                      .Append(sfi.Length).Append(':')
                      .Append(sfi.LastWriteTimeUtc.Ticks);
            }
            catch { /* 讀唔到當冇 sidecar */ }
        }
        return sb.ToString();
    }

    /// <summary>重新整理：來源指紋變咗嘅真檔案先重掃標籤/CUE，
    /// 未變跳過（增量，唔逐首開 TagLib 令 RAM 漲）。
    /// - 標籤/時長/CUE 邊界更新；用戶欄位（釘選封面、已存歌詞、歌詞
    ///   偏移、加入時間）保留，唔俾掃描沖走。
    /// - 成個檔而家有 CUE 可拆：原位展開成分曲，播放清單/讚好入面
    ///   嗰行自動展開做全部分曲；CUE 冇咗/唔拆得：分曲收返做成個檔，
    ///   清單引用收返做一行。分曲增減（cue 改咗）自動跟，新分曲計
    ///   AddedCount，消失嘅計 RemovedCount 並清走清單引用。
    /// - 檔案唔喺度：保留記錄標 IsMissing（MissingCount），唔自動刪，
    ///   插返隻碟/接返 NAS 即刻用得返。
    /// - 標籤讀唔到（壞檔）保留舊標籤，唔用檔名覆寫。
    /// 取消（CancellationToken）唔會改到個庫。完成後自動存檔。</summary>
    public static RefreshResult Refresh(LibraryData data,
        ScanOptions? options = null)
    {
        options ??= new ScanOptions();
        // 按真檔案分組，保留每組第一次出現嘅位置。
        var groups = new List<List<LibTrack>>();
        var groupByReal = new Dictionary<string, List<LibTrack>>(
            StringComparer.Ordinal);
        foreach (var t in data.Tracks)
        {
            string realKey = RealKeyOf(t.Path);
            if (!groupByReal.TryGetValue(realKey, out var group))
            {
                group = new List<LibTrack>();
                groupByReal[realKey] = group;
                groups.Add(group);
            }
            group.Add(t);
        }

        var cache = new ConcurrentDictionary<string, CueFolderIndex>(
            StringComparer.OrdinalIgnoreCase);
        var cueStampCache =
            new ConcurrentDictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);
        var newTracks = new List<LibTrack>(data.Tracks.Count);
        // 舊路徑鍵 -> 新路徑清單（俾播放清單/讚好重映射）。
        var remap = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        int updated = 0, missing = 0, addedCount = 0, removedCount = 0;
        int done = 0;

        foreach (var group in groups)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            string realPath = group[0].RealPath;
            done++;
            options.Progress?.Invoke(done, groups.Count, realPath);

            if (!File.Exists(realPath))
            {
                foreach (var old in group)
                {
                    newTracks.Add(old with { IsMissing = true });
                    remap[NormalizePathKey(old.Path)] = new List<string> { old.Path };
                    missing++;
                }
                continue;
            }

            string? stamp = ComputeSourceStamp(
                realPath, options, cueStampCache);
            if (stamp != null
                && group.All(t => t.SourceStamp == stamp))
            {
                // 來源全部未變：保留舊記錄，唔開 TagLib。但
                // CoverPath 指向嘅檔可能喺資料夾外俾人刪走，
                // 指紋睇唔到——存在先保留，唔好留死路徑。
                foreach (var old in group)
                {
                    newTracks.Add(old with
                    {
                        IsMissing = false,
                        CoverPath = !string.IsNullOrEmpty(old.CoverPath)
                            && File.Exists(old.CoverPath)
                            ? old.CoverPath : null,
                    });
                    remap[NormalizePathKey(old.Path)] =
                        new List<string> { old.Path };
                }
                continue;
            }

            // 舊整檔唔自動拆嗰陣讀整檔標籤就夠，唔好展開成分曲
            var groupOptions = options.CueEnabled
                && !options.CueAutoSplitOld
                && !group.Any(t => t.IsCueTrack)
                ? options with { CueEnabled = false }
                : options;
            var read = ReadAudioFile(
                realPath, groupOptions, cache, cueStampCache);
            if (!read.TagReadOk)
            {
                // 檔案喺度但標籤讀唔到：保留舊資料，淨係清走 missing。
                foreach (var old in group)
                {
                    newTracks.Add(old with { IsMissing = false });
                    remap[NormalizePathKey(old.Path)] = new List<string> { old.Path };
                }
                continue;
            }

            var fresh = read.Tracks;
            // 同名 sidecar 存在嗰陣 fresh LyricsText 就係 sidecar
            // 最新內容，要跟；冇 sidecar 先保留舊已存歌詞。
            bool sidecarExists =
                File.Exists(Path.ChangeExtension(realPath, ".lrc"))
                || File.Exists(Path.ChangeExtension(realPath, ".txt"));
            var oldByKey = group.ToDictionary(
                t => NormalizePathKey(t.Path), StringComparer.Ordinal);
            DateTimeOffset earliestAdded = group.Min(t => t.AddedAt);
            string? groupPinned = group
                .Select(t => t.PinnedCover)
                .FirstOrDefault(c => !string.IsNullOrEmpty(c));
            var freshPaths = new List<string>();
            foreach (var f in fresh)
            {
                string key = NormalizePathKey(f.Path);
                oldByKey.TryGetValue(key, out var oldExact);
                var merged = f with
                {
                    AddedAt = oldExact?.AddedAt ?? earliestAdded,
                    PinnedCover = oldExact?.PinnedCover ?? groupPinned,
                    // CoverPath 刪走咗就清，唔好永遠指住死路徑；
                    // 舊嘅仲喺度先保留，唔喺度用掃描新搵到嘅。
                    CoverPath = !string.IsNullOrEmpty(oldExact?.CoverPath)
                            && File.Exists(oldExact.CoverPath)
                        ? oldExact.CoverPath
                        : !string.IsNullOrEmpty(f.CoverPath)
                            && File.Exists(f.CoverPath)
                            ? f.CoverPath : null,
                    // sidecar 改咗要跟新內容（舊版永遠保留舊
                    // LyricsText，改 sidecar 刷新都唔更新）；編輯版
                    // 歌詞喺中央資料夾、讀取優先，唔受呢度影響。
                    // 冇 sidecar 而 fresh 又冇（內嵌刪走）先保留
                    // 舊已存（可能係線上快取）。
                    LyricsText = !f.IsCueTrack
                            && (sidecarExists || f.LyricsText != null)
                        ? f.LyricsText
                        : oldExact?.LyricsText ?? f.LyricsText,
                    LyricsOffset = oldExact?.LyricsOffset,
                    SourceStamp = stamp,
                    IsMissing = false,
                };
                newTracks.Add(merged);
                freshPaths.Add(merged.Path);
                if (oldExact == null)
                {
                    addedCount++;
                }
                else if (oldExact.Title != merged.Title
                         || oldExact.Artist != merged.Artist
                         || oldExact.Album != merged.Album
                         || Math.Abs(oldExact.DurationSecs
                                     - merged.DurationSecs) > 0.01
                         || oldExact.CueStartSecs != merged.CueStartSecs
                         || oldExact.CueEndSecs != merged.CueEndSecs)
                {
                    updated++;
                }
            }
            var freshKeys = new HashSet<string>(
                freshPaths.Select(NormalizePathKey), StringComparer.Ordinal);
            foreach (var old in group)
            {
                string key = NormalizePathKey(old.Path);
                if (freshKeys.Contains(key))
                {
                    remap[key] = new List<string> { old.Path };
                }
                else if (!old.IsCueTrack)
                {
                    // 成個檔展開成分曲：清單嗰行展開做全部分曲。
                    remap[key] = new List<string>(freshPaths);
                }
                else if (fresh.Count == 1 && !fresh[0].IsCueTrack)
                {
                    // 分曲收返做成個檔。
                    remap[key] = new List<string> { freshPaths[0] };
                }
                else
                {
                    // 分曲喺 cue 入面消失咗：清走引用。
                    remap[key] = new List<string>();
                    removedCount++;
                }
            }
        }

        data.Tracks.Clear();
        data.Tracks.AddRange(newTracks);
        ApplyRemap(data, remap);
        if (options.SaveStore) Save(data);
        return new RefreshResult(
            new List<LibTrack>(newTracks), updated, missing,
            addedCount, removedCount);
    }

    // 播放清單/讚好引用跟 Refresh 嘅展開/收合/消失重映射；
    // 有變動嘅清單重建並去重（保留第一次出現次序），冇變動原封不動
    //（用戶刻意放嘅重複項目唔會無故被清）。
    private static void ApplyRemap(LibraryData data,
        Dictionary<string, List<string>> remap)
    {
        List<string>? Remapped(List<string> paths)
        {
            bool changed = false;
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string p in paths)
            {
                string key = NormalizePathKey(p);
                if (remap.TryGetValue(key, out var targets)
                    && !(targets.Count == 1
                         && NormalizePathKey(targets[0]) == key))
                {
                    changed = true;
                    foreach (string target in targets)
                        if (seen.Add(NormalizePathKey(target)))
                            result.Add(target);
                }
                else
                {
                    seen.Add(key);
                    result.Add(p);
                }
            }
            return changed ? result : null;
        }

        foreach (var pl in data.Playlists)
        {
            var mapped = Remapped(pl.Paths);
            if (mapped == null) continue;
            pl.Paths.Clear();
            pl.Paths.AddRange(mapped);
            pl.ModifiedAt = DateTimeOffset.Now;
        }
        var liked = Remapped(data.LikedPaths);
        if (liked != null)
        {
            data.LikedPaths.Clear();
            data.LikedPaths.AddRange(liked);
        }
    }

    // ---------- 播放清單 CRUD / 讚好 ----------

    private static string CanonicalPath(LibraryData data, string path)
        => FindTrack(data, path)?.Path ?? path.Trim();

    // 清單名唔重複（唔分大小楷）：撞名自動加 " (2)"、" (3)"…
    private static string UniquePlaylistName(LibraryData data, string? name,
        string? excludeId = null)
    {
        string baseName = string.IsNullOrWhiteSpace(name)
            ? "未命名播放清單"
            : name.Trim();
        var taken = new HashSet<string>(
            data.Playlists
                .Where(p => p.Id != excludeId)
                .Select(p => p.Name),
            StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(baseName)) return baseName;
        for (int i = 2; ; i++)
        {
            string candidate = $"{baseName} ({i})";
            if (!taken.Contains(candidate)) return candidate;
        }
    }

    public static IReadOnlyList<LibPlaylist> ListPlaylists(LibraryData data)
        => new List<LibPlaylist>(data.Playlists);

    public static LibPlaylist? GetPlaylist(LibraryData data, string id)
        => data.Playlists.FirstOrDefault(p => p.Id == id);

    /// <summary>新建播放清單並存檔。名撞咗自動加序號；paths 會去重，
    /// 喺庫入面嘅歌用返庫入面嘅路徑寫法（大小楷一致）。</summary>
    public static LibPlaylist CreatePlaylist(LibraryData data, string name,
        IEnumerable<string>? paths = null)
    {
        var playlist = new LibPlaylist
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = UniquePlaylistName(data, name),
        };
        if (paths != null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string p in paths)
            {
                string canonical = CanonicalPath(data, p);
                if (seen.Add(NormalizePathKey(canonical)))
                    playlist.Paths.Add(canonical);
            }
        }
        data.Playlists.Add(playlist);
        Save(data);
        return playlist;
    }

    public static bool RenamePlaylist(LibraryData data, string id,
        string newName)
    {
        var playlist = GetPlaylist(data, id);
        if (playlist == null) return false;
        playlist.Name = UniquePlaylistName(data, newName, excludeId: id);
        playlist.ModifiedAt = DateTimeOffset.Now;
        Save(data);
        return true;
    }

    public static bool DeletePlaylist(LibraryData data, string id)
    {
        int removed = data.Playlists.RemoveAll(p => p.Id == id);
        if (removed == 0) return false;
        Save(data);
        return true;
    }

    /// <summary>加歌入播放清單並存檔。預設去重（已喺清單嘅跳過）；
    /// allowDuplicates=true 俾同一首出現多次。回實際加入首數。</summary>
    public static int AddToPlaylist(LibraryData data, string id,
        IEnumerable<string> paths, bool allowDuplicates = false)
    {
        var playlist = GetPlaylist(data, id);
        if (playlist == null) return 0;
        var existing = new HashSet<string>(
            playlist.Paths.Select(NormalizePathKey), StringComparer.Ordinal);
        int added = 0;
        foreach (string p in paths)
        {
            string canonical = CanonicalPath(data, p);
            string key = NormalizePathKey(canonical);
            if (!allowDuplicates && !existing.Add(key)) continue;
            playlist.Paths.Add(canonical);
            added++;
        }
        if (added > 0)
        {
            playlist.ModifiedAt = DateTimeOffset.Now;
            Save(data);
        }
        return added;
    }

    /// <summary>由播放清單移除指定歌曲（所有出現位置）並存檔。回移除行數。</summary>
    public static int RemoveFromPlaylist(LibraryData data, string id,
        IEnumerable<string> paths)
    {
        var playlist = GetPlaylist(data, id);
        if (playlist == null) return 0;
        var keys = new HashSet<string>(
            paths.Select(NormalizePathKey), StringComparer.Ordinal);
        int removed = playlist.Paths.RemoveAll(
            p => keys.Contains(NormalizePathKey(p)));
        if (removed > 0)
        {
            playlist.ModifiedAt = DateTimeOffset.Now;
            Save(data);
        }
        return removed;
    }

    public static bool RemoveFromPlaylistAt(LibraryData data, string id,
        int index)
    {
        var playlist = GetPlaylist(data, id);
        if (playlist == null || index < 0 || index >= playlist.Paths.Count)
            return false;
        playlist.Paths.RemoveAt(index);
        playlist.ModifiedAt = DateTimeOffset.Now;
        Save(data);
        return true;
    }

    public static bool MoveInPlaylist(LibraryData data, string id,
        int fromIndex, int toIndex)
    {
        var playlist = GetPlaylist(data, id);
        if (playlist == null
            || fromIndex < 0 || fromIndex >= playlist.Paths.Count
            || toIndex < 0 || toIndex >= playlist.Paths.Count)
            return false;
        if (fromIndex == toIndex) return true;
        string item = playlist.Paths[fromIndex];
        playlist.Paths.RemoveAt(fromIndex);
        playlist.Paths.Insert(toIndex, item);
        playlist.ModifiedAt = DateTimeOffset.Now;
        Save(data);
        return true;
    }

    /// <summary>成個清單次序一次過設定（拖動排序後用），去重並存檔。</summary>
    public static bool SetPlaylistPaths(LibraryData data, string id,
        IEnumerable<string> paths)
    {
        var playlist = GetPlaylist(data, id);
        if (playlist == null) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        playlist.Paths.Clear();
        foreach (string p in paths)
        {
            string canonical = CanonicalPath(data, p);
            if (seen.Add(NormalizePathKey(canonical)))
                playlist.Paths.Add(canonical);
        }
        playlist.ModifiedAt = DateTimeOffset.Now;
        Save(data);
        return true;
    }

    public static bool ClearPlaylist(LibraryData data, string id)
    {
        var playlist = GetPlaylist(data, id);
        if (playlist == null) return false;
        playlist.Paths.Clear();
        playlist.ModifiedAt = DateTimeOffset.Now;
        Save(data);
        return true;
    }

    public static bool IsLiked(LibraryData data, string path)
    {
        string key = NormalizePathKey(path);
        return data.LikedPaths.Any(p => NormalizePathKey(p) == key);
    }

    /// <summary>切換讚好並存檔，回切換後係咪讚好咗。</summary>
    public static bool ToggleLiked(LibraryData data, string path)
    {
        bool nowLiked = !IsLiked(data, path);
        SetLiked(data, path, nowLiked);
        return nowLiked;
    }

    public static void SetLiked(LibraryData data, string path, bool liked)
    {
        string key = NormalizePathKey(path);
        if (liked)
        {
            if (!data.LikedPaths.Any(p => NormalizePathKey(p) == key))
                data.LikedPaths.Add(CanonicalPath(data, path));
        }
        else
        {
            data.LikedPaths.RemoveAll(p => NormalizePathKey(p) == key);
        }
        Save(data);
    }

    // ---------- 播放清單匯出/匯入（m3u / json） ----------

    /// <summary>匯出一個播放清單。format 唔俾就按副檔名（.json / 其他當
    /// m3u）。m3u 寫 #EXTM3U + #EXTINF，CUE 分曲寫真路徑加
    /// 「#MPN:CUE 曲號 開始 結束」註解行（其他播放器忽略、播成個檔；
    /// 本程式匯入會還原分曲），同時寫 #EXTVLCOPT start/stop-time 俾 VLC。
    /// relativePaths=true 寫相對匯出檔所在資料夾嘅路徑。回匯出檔路徑；
    /// 清單 id 唔存在拋 ArgumentException。</summary>
    public static string ExportPlaylist(LibraryData data, string id,
        string filePath, PlaylistExportFormat? format = null,
        bool relativePaths = false)
    {
        var playlist = GetPlaylist(data, id)
            ?? throw new ArgumentException("播放清單不存在", nameof(id));
        format ??= string.Equals(Path.GetExtension(filePath), ".json",
            StringComparison.OrdinalIgnoreCase)
            ? PlaylistExportFormat.Json
            : PlaylistExportFormat.M3u;
        string content = format == PlaylistExportFormat.Json
            ? BuildPlaylistJson(data, new[] { playlist }, single: true)
            : BuildM3u(data, playlist, filePath, relativePaths);
        WriteExportFile(filePath, content,
            bom: format == PlaylistExportFormat.M3u);
        return filePath;
    }

    /// <summary>匯出全部播放清單做一份 JSON（匯入嗰陣一次過還原晒）。</summary>
    public static string ExportAllPlaylists(LibraryData data, string filePath)
    {
        WriteExportFile(filePath,
            BuildPlaylistJson(data, data.Playlists, single: false), bom: false);
        return filePath;
    }

    private static void WriteExportFile(string filePath, string content,
        bool bom)
    {
        AtomicFile.WriteAllText(filePath, content,
            new UTF8Encoding(bom));
    }

    private static object ExportEntry(LibraryData data, string path)
    {
        var track = FindTrack(data, path);
        return new
        {
            path,
            title = track?.Title,
            artist = track?.Artist,
            album = track?.Album,
            durationSecs = track?.DurationSecs,
            cueStartSecs = track?.CueStartSecs,
            cueEndSecs = track?.CueEndSecs,
            cueTrackNo = track?.CueTrackNo ?? CueTrackNoOf(path),
        };
    }

    private static string BuildPlaylistJson(LibraryData data,
        IReadOnlyList<LibPlaylist> playlists, bool single)
    {
        var options = new JsonSerializerOptions(JsonOptions)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        object payload = single
            ? new
            {
                version = 1,
                name = playlists[0].Name,
                exportedAt = DateTimeOffset.Now,
                tracks = playlists[0].Paths
                    .Select(p => ExportEntry(data, p)).ToList(),
            }
            : new
            {
                version = 1,
                exportedAt = DateTimeOffset.Now,
                playlists = playlists.Select(pl => new
                {
                    name = pl.Name,
                    tracks = pl.Paths
                        .Select(p => ExportEntry(data, p)).ToList(),
                }).ToList(),
            };
        return JsonSerializer.Serialize(payload, options);
    }

    private static string BuildM3u(LibraryData data, LibPlaylist playlist,
        string filePath, bool relativePaths)
    {
        string baseDir = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? "";
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");
        sb.AppendLine($"#PLAYLIST:{SanitizeLine(playlist.Name)}");
        foreach (string path in playlist.Paths)
        {
            var track = FindTrack(data, path);
            string real = RealPathOf(path);
            int secs = track != null && track.DurationSecs > 0
                ? (int)Math.Round(track.DurationSecs)
                : -1;
            string label = track == null
                ? Path.GetFileNameWithoutExtension(real)
                : string.IsNullOrWhiteSpace(track.Artist)
                    ? track.Title
                    : $"{track.Artist} - {track.Title}";
            sb.AppendLine($"#EXTINF:{secs},{SanitizeLine(label)}");
            int? cueNo = track?.CueTrackNo ?? CueTrackNoOf(path);
            if (cueNo.HasValue)
            {
                double start = track?.CueStartSecs ?? 0;
                double end = track?.CueEndSecs ?? -1;
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"#MPN:CUE {cueNo.Value} {start:0.###} {end:0.###}"));
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"#EXTVLCOPT:start-time={(int)start}"));
                if (end > start)
                    sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                        $"#EXTVLCOPT:stop-time={(int)Math.Ceiling(end)}"));
            }
            sb.AppendLine(relativePaths
                ? Path.GetRelativePath(baseDir, real)
                : real);
        }
        return sb.ToString();
    }

    private static string SanitizeLine(string text)
        => text.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private sealed class ImportedEntry
    {
        public string Path = "";
        public string? Title;
        public string? Artist;
        public string? Album;
        public double? DurationSecs;
        public double? CueStartSecs;
        public double? CueEndSecs;
        public int? CueTrackNo;
    }

    private sealed record ImportedPlaylist(
        string Name, List<ImportedEntry> Entries);

    /// <summary>匯入播放清單檔（.m3u/.m3u8/.json，單個或全部 JSON 都得，
    /// 亦容忍純路徑陣列/舊格式 {playlists:[{name,paths|tracks}]}）。
    /// 每個清單新建（撞名自動加序號，唔覆寫現有）。
    /// addTracksToLibrary=true（預設）：清單入面未入庫嘅歌會掃描加入
    /// （檔案唔喺度就用匯出檔入面嘅標題/歌手等資料建一首 IsMissing
    /// 記錄，清單唔會變空）；成個檔條目而嗰個檔有 CUE 可拆嗰陣展開做
    /// 全部分曲。false：淨保留已喺庫嘅歌，其餘計 EntriesSkipped。
    /// 相對路徑按匯入檔所在資料夾解。完成後自動存檔。</summary>
    public static ImportResult ImportPlaylists(LibraryData data,
        string filePath, bool addTracksToLibrary = true,
        ScanOptions? options = null)
    {
        options ??= new ScanOptions();
        string text = ReadTextFileCapped(filePath, maxBytes: 16 * 1_048_576)
            ?? throw new IOException($"無法讀取匯入檔案：{filePath}");
        string baseDir = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? "";
        string fallbackName = Path.GetFileNameWithoutExtension(filePath);
        bool isJson = string.Equals(Path.GetExtension(filePath), ".json",
                          StringComparison.OrdinalIgnoreCase)
                      || text.TrimStart().StartsWith('{')
                      || text.TrimStart().StartsWith('[');
        var imported = isJson
            ? ParseJsonImport(text, baseDir, fallbackName)
            : new List<ImportedPlaylist>
                { ParseM3uImport(text, baseDir, fallbackName) };

        var cache = new ConcurrentDictionary<string, CueFolderIndex>(
            StringComparer.OrdinalIgnoreCase);
        var scanCache = new Dictionary<string, List<LibTrack>>(
            StringComparer.Ordinal);
        var candidates = new List<LibTrack>();
        var existingKeys = new HashSet<string>(
            data.Tracks.Select(t => NormalizePathKey(t.Path)),
            StringComparer.Ordinal);
        int skipped = 0;
        var resolvedPlaylists = new List<(string Name, List<string> Paths)>();

        List<LibTrack> ScanReal(string realPath)
        {
            string key = NormalizePathKey(realPath);
            if (!scanCache.TryGetValue(key, out var scanned))
            {
                scanned = ReadAudioFile(realPath, options, cache).Tracks;
                scanCache[key] = scanned;
                if (addTracksToLibrary) candidates.AddRange(scanned);
            }
            return scanned;
        }

        foreach (var playlist in imported)
        {
            var paths = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void AddPath(string p)
            {
                if (seen.Add(NormalizePathKey(p))) paths.Add(p);
            }
            foreach (var entry in playlist.Entries)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                string real = RealPathOf(entry.Path);
                int? cueNo = entry.CueTrackNo ?? CueTrackNoOf(entry.Path);
                var entryPaths = new List<string>();
                if (File.Exists(real) && IsAudioPath(real))
                {
                    var scanned = ScanReal(real);
                    if (cueNo.HasValue)
                    {
                        var sub = scanned.FirstOrDefault(
                            t => t.CueTrackNo == cueNo.Value);
                        if (sub != null)
                        {
                            entryPaths.Add(sub.Path);
                        }
                        else
                        {
                            // cue 而家拆唔出嗰首（改咗/冇咗）：用匯入
                            // 資料重建虛擬分曲，唔好成首唔見咗。
                            var virt = TrackFromEntry(entry, real, cueNo,
                                isMissing: false);
                            if (addTracksToLibrary) candidates.Add(virt);
                            entryPaths.Add(virt.Path);
                        }
                    }
                    else if (entry.CueStartSecs.HasValue)
                    {
                        // 只有 start-time（例如 VLC 寫嘅 m3u）：配返
                        // 開始時間最接近嘅分曲，配唔到當成個檔。
                        var sub = scanned.FirstOrDefault(t =>
                            t.CueStartSecs.HasValue
                            && Math.Abs(t.CueStartSecs.Value
                                        - entry.CueStartSecs.Value) < 1.5);
                        if (sub != null) entryPaths.Add(sub.Path);
                        else entryPaths.AddRange(scanned.Select(t => t.Path));
                    }
                    else
                    {
                        entryPaths.AddRange(scanned.Select(t => t.Path));
                    }
                }
                else
                {
                    var virt = TrackFromEntry(entry, real, cueNo,
                        isMissing: true);
                    if (addTracksToLibrary) candidates.Add(virt);
                    entryPaths.Add(virt.Path);
                }

                if (!addTracksToLibrary)
                {
                    entryPaths = entryPaths
                        .Where(p => existingKeys.Contains(NormalizePathKey(p)))
                        .ToList();
                    if (entryPaths.Count == 0) skipped++;
                }
                foreach (string p in entryPaths) AddPath(p);
            }
            resolvedPlaylists.Add((playlist.Name, paths));
        }

        int tracksAdded = 0;
        if (addTracksToLibrary && candidates.Count > 0)
        {
            var (added, _, _) = MergeScanned(data, candidates);
            tracksAdded = added.Count;
        }
        var created = new List<LibPlaylist>();
        foreach (var (name, paths) in resolvedPlaylists)
        {
            var playlist = new LibPlaylist
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = UniquePlaylistName(data, name),
            };
            playlist.Paths.AddRange(paths);
            data.Playlists.Add(playlist);
            created.Add(playlist);
        }
        Save(data);
        return new ImportResult(created, tracksAdded, skipped);
    }

    private static LibTrack TrackFromEntry(ImportedEntry entry, string realPath,
        int? cueNo, bool isMissing)
    {
        string fullReal;
        try { fullReal = Path.GetFullPath(realPath); }
        catch { fullReal = realPath; }
        return new LibTrack
        {
            Path = cueNo.HasValue ? CuePath(fullReal, cueNo.Value) : fullReal,
            Title = FirstNonEmpty(entry.Title,
                Path.GetFileNameWithoutExtension(fullReal)),
            Artist = entry.Artist?.Trim() ?? "",
            Album = entry.Album?.Trim() ?? "",
            DurationSecs = entry.DurationSecs ?? 0,
            CueStartSecs = cueNo.HasValue ? entry.CueStartSecs : null,
            CueEndSecs = cueNo.HasValue ? entry.CueEndSecs : null,
            CueTrackNo = cueNo,
            AddedAt = DateTimeOffset.Now,
            IsMissing = isMissing,
        };
    }

    private static ImportedPlaylist ParseM3uImport(string text, string baseDir,
        string fallbackName)
    {
        string name = fallbackName;
        var entries = new List<ImportedEntry>();
        ImportedEntry? pending = null;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length == 0) continue;
            if (line.StartsWith("#PLAYLIST:", StringComparison.OrdinalIgnoreCase))
            {
                string v = line["#PLAYLIST:".Length..].Trim();
                if (v.Length > 0) name = v;
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                pending ??= new ImportedEntry();
                string rest = line["#EXTINF:".Length..];
                int comma = rest.IndexOf(',');
                if (comma >= 0)
                {
                    if (double.TryParse(rest[..comma].Trim(),
                            NumberStyles.Float, CultureInfo.InvariantCulture,
                            out double secs) && secs > 0)
                        pending.DurationSecs = secs;
                    string label = rest[(comma + 1)..].Trim();
                    int dash = label.IndexOf(" - ", StringComparison.Ordinal);
                    if (dash > 0)
                    {
                        pending.Artist = label[..dash].Trim();
                        pending.Title = label[(dash + 3)..].Trim();
                    }
                    else if (label.Length > 0)
                    {
                        pending.Title = label;
                    }
                }
            }
            else if (line.StartsWith("#MPN:CUE ", StringComparison.OrdinalIgnoreCase))
            {
                pending ??= new ImportedEntry();
                var parts = line["#MPN:CUE ".Length..].Split(
                    new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 1
                    && int.TryParse(parts[0], out int no))
                    pending.CueTrackNo = no;
                if (parts.Length >= 2
                    && double.TryParse(parts[1], NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double start))
                    pending.CueStartSecs = start;
                if (parts.Length >= 3
                    && double.TryParse(parts[2], NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double end)
                    && end > 0)
                    pending.CueEndSecs = end;
            }
            else if (line.StartsWith("#EXTVLCOPT:start-time=",
                         StringComparison.OrdinalIgnoreCase))
            {
                pending ??= new ImportedEntry();
                if (pending.CueStartSecs == null
                    && double.TryParse(
                        line["#EXTVLCOPT:start-time=".Length..].Trim(),
                        NumberStyles.Float, CultureInfo.InvariantCulture,
                        out double start))
                    pending.CueStartSecs = start;
            }
            else if (line.StartsWith("#EXTVLCOPT:stop-time=",
                         StringComparison.OrdinalIgnoreCase))
            {
                pending ??= new ImportedEntry();
                if (pending.CueEndSecs == null
                    && double.TryParse(
                        line["#EXTVLCOPT:stop-time=".Length..].Trim(),
                        NumberStyles.Float, CultureInfo.InvariantCulture,
                        out double end))
                    pending.CueEndSecs = end;
            }
            else if (line.StartsWith('#'))
            {
                continue;
            }
            else
            {
                if (line.Contains("://")) { pending = null; continue; }
                var entry = pending ?? new ImportedEntry();
                pending = null;
                entry.Path = Path.IsPathRooted(line)
                    ? line
                    : Path.GetFullPath(Path.Combine(baseDir, line));
                entries.Add(entry);
            }
        }
        return new ImportedPlaylist(name, entries);
    }

    private static List<ImportedPlaylist> ParseJsonImport(string text,
        string baseDir, string fallbackName)
    {
        using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
        var result = new List<ImportedPlaylist>();

        ImportedEntry EntryFromJson(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                string p = el.GetString() ?? "";
                return new ImportedEntry
                {
                    Path = ResolveImportPath(p, baseDir),
                };
            }
            string path = GetJsonString(el, "path") ?? "";
            return new ImportedEntry
            {
                Path = ResolveImportPath(path, baseDir),
                Title = GetJsonString(el, "title"),
                Artist = GetJsonString(el, "artist"),
                Album = GetJsonString(el, "album"),
                DurationSecs = GetJsonDouble(el, "durationSecs")
                               ?? GetJsonDouble(el, "duration"),
                CueStartSecs = GetJsonDouble(el, "cueStartSecs"),
                CueEndSecs = GetJsonDouble(el, "cueEndSecs"),
                CueTrackNo = GetJsonInt(el, "cueTrackNo"),
            };
        }

        ImportedPlaylist PlaylistFromJson(JsonElement el, string nameFallback)
        {
            string name = GetJsonString(el, "name") ?? nameFallback;
            var entries = new List<ImportedEntry>();
            foreach (string key in new[] { "tracks", "paths", "items" })
            {
                if (TryGetJsonProp(el, key, out var arr)
                    && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        var entry = EntryFromJson(item);
                        if (!string.IsNullOrWhiteSpace(entry.Path))
                            entries.Add(entry);
                    }
                    break;
                }
            }
            return new ImportedPlaylist(name, entries);
        }

        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            var items = root.EnumerateArray().ToList();
            if (items.Count > 0
                && items.All(i => i.ValueKind == JsonValueKind.String
                                  || (i.ValueKind == JsonValueKind.Object
                                      && GetJsonString(i, "path") != null
                                      && GetJsonString(i, "name") == null)))
            {
                // 純歌曲陣列：當一個清單。
                result.Add(new ImportedPlaylist(fallbackName,
                    items.Select(EntryFromJson)
                        .Where(e => !string.IsNullOrWhiteSpace(e.Path))
                        .ToList()));
            }
            else
            {
                foreach (var item in items)
                    if (item.ValueKind == JsonValueKind.Object)
                        result.Add(PlaylistFromJson(item, fallbackName));
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (TryGetJsonProp(root, "playlists", out var arr)
                && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object)
                        result.Add(PlaylistFromJson(item, fallbackName));
            }
            else
            {
                result.Add(PlaylistFromJson(root, fallbackName));
            }
        }
        if (result.Count == 0)
            result.Add(new ImportedPlaylist(fallbackName,
                new List<ImportedEntry>()));
        return result;
    }

    private static string ResolveImportPath(string path, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string real = RealPathOf(path.Trim());
        int? cue = CueTrackNoOf(path.Trim());
        string full = Path.IsPathRooted(real)
            ? real
            : Path.GetFullPath(Path.Combine(baseDir, real));
        return cue.HasValue ? CuePath(full, cue.Value) : full;
    }

    private static bool TryGetJsonProp(JsonElement obj, string name,
        out JsonElement value)
    {
        value = default;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name,
                    StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        return false;
    }

    private static string? GetJsonString(JsonElement obj, string name)
        => TryGetJsonProp(obj, name, out var v)
           && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static double? GetJsonDouble(JsonElement obj, string name)
        => TryGetJsonProp(obj, name, out var v)
           && v.ValueKind == JsonValueKind.Number
           && v.TryGetDouble(out double d)
            ? d
            : null;

    private static int? GetJsonInt(JsonElement obj, string name)
        => TryGetJsonProp(obj, name, out var v)
           && v.ValueKind == JsonValueKind.Number
           && v.TryGetInt32(out int i)
            ? i
            : null;
}
