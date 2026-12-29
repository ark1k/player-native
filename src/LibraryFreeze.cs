using System.IO;
using System.Text.Json;

namespace MusicPlayerNative;

// 正式接手第一步：定格合併畫面。
//
// 定格前：舊版 library.db 唯讀做底 + 原生 overlay
// （library-extra.json / playlists.json / liked-*.txt / order.txt）
// 合併顯示，中央歌詞共用舊版資料夾。
// 定格嗰次：將合併完、用戶畫面見到嗰個最終音樂庫完整寫入
// library-frozen.json，驗證歌數/清單/讚好/次序一致先寫
// migration.json 記號；中央歌詞 fill-missing 複製去原生資料夾，
// 歌詞偏移有效值 fill-missing 補入原生 TSV。
// 定格後：library-frozen.json 係唯一真相來源（歌/次序/清單/
// 讚好/tombstone 全部存返入去），唔再讀舊 DB，中央歌詞讀寫
// 原生資料夾。overlay 檔唔再寫唔再讀，只留搬移前備份
// （pre-migration-backup 資料夾，搬移前嗰一份）。
// 救得返：刪 migration.json + library-frozen.json 就回到
// 定格前行為（舊 DB 底 + overlay 合併，下次開會再試定格）；
// 定格後先做嘅改動只存喺定格檔，刪檔即係放棄嗰啲改動。
// 設定唔搬：settings.ini 全程唔郁。
public static class LibraryMigration
{
    public static string NativeDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native");

    public static string FrozenLibraryPath =>
        Path.Combine(NativeDataDir, "library-frozen.json");

    public static string MarkerPath =>
        Path.Combine(NativeDataDir, "migration.json");

    public static string LegacyLyricsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player", "lyrics");

    public static string NativeLyricsDir =>
        Path.Combine(NativeDataDir, "lyrics");

    // 記號同定格檔齊先算已搬移；刪任何一份都回到未定格行為。
    public static bool IsMigrated =>
        File.Exists(MarkerPath) && File.Exists(FrozenLibraryPath);
}

public sealed class FrozenTrackDto
{
    public string Path { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public double DurationSecs { get; set; }
    public double? CueStartSecs { get; set; }
    public double? CueEndSecs { get; set; }
    public string? CoverPath { get; set; }
    public string? PinnedCover { get; set; }
    public string? LyricsText { get; set; }
    // 舊版約定原值（同 Track.LyricsOffset 一致），只作完整保存；
    // 定格後生效偏移以原生 TSV 為準（定格時已補齊有效值）。
    public double? LyricsOffset { get; set; }
    public string? SourceStamp { get; set; }
}

public sealed class FrozenPlaylistDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<string> Paths { get; set; } = new();
}

public sealed class FrozenLibraryDto
{
    public int Version { get; set; } = 1;
    public string MigratedAt { get; set; } = "";
    public List<FrozenTrackDto> Tracks { get; set; } = new();
    public List<FrozenPlaylistDto> Playlists { get; set; } = new();
    public List<string> LikedPaths { get; set; } = new();
    public List<string> RemovedPaths { get; set; } = new();
    public List<string> DeletedPlaylistIds { get; set; } = new();
    public List<string> PinnedCoverCleared { get; set; } = new();
}

public partial class MainWindow
{
    private bool _libraryMigrated;
    private bool _frozenLoadFailed;
    private string _migratedAt = "";

    private FrozenLibraryDto CaptureFrozenDto() => new()
    {
        Version = 1,
        MigratedAt = _migratedAt,
        Tracks = OrderedTracksForSnapshot().Select(t => new FrozenTrackDto
        {
            Path = t.Path,
            Title = t.Title,
            Artist = t.Artist,
            Album = t.Album,
            DurationSecs = t.DurationSecs,
            CueStartSecs = t.CueStartSecs,
            CueEndSecs = t.CueEndSecs,
            CoverPath = t.CoverPath,
            PinnedCover = t.PinnedCover,
            LyricsText = t.LyricsText,
            LyricsOffset = t.LyricsOffset,
            SourceStamp = t.SourceStamp,
        }).ToList(),
        Playlists = _playlists.Select(p => new FrozenPlaylistDto
        {
            Id = p.Id,
            Name = p.Name,
            Paths = new List<string>(p.Paths),
        }).ToList(),
        LikedPaths = new List<string>(_likedOrder),
        RemovedPaths = _removedPaths.OrderBy(p => p).ToList(),
        DeletedPlaylistIds = _deletedPlaylistIds.OrderBy(p => p).ToList(),
        PinnedCoverCleared = _pinnedCoverCleared.OrderBy(p => p).ToList(),
    };

    private static FrozenLibraryDto? ParseFrozenDto(string json)
    {
        var dto = JsonSerializer.Deserialize<FrozenLibraryDto>(json);
        if (dto == null || dto.Tracks == null || dto.Playlists == null
            || dto.LikedPaths == null)
            return null;
        dto.RemovedPaths ??= new List<string>();
        dto.DeletedPlaylistIds ??= new List<string>();
        dto.PinnedCoverCleared ??= new List<string>();
        foreach (var t in dto.Tracks)
            if (string.IsNullOrEmpty(t.Path)) return null;
        foreach (var p in dto.Playlists)
        {
            if (string.IsNullOrEmpty(p.Id)) return null;
            p.Paths ??= new List<string>();
        }
        return dto;
    }

    private static bool FrozenMatchesView(
        FrozenLibraryDto dto, FrozenLibraryDto expected)
        => dto.Tracks.Select(t => t.Path)
               .SequenceEqual(expected.Tracks.Select(t => t.Path))
           && dto.Playlists.Count == expected.Playlists.Count
           && dto.Playlists.Zip(expected.Playlists).All(pair =>
               pair.First.Id == pair.Second.Id
               && pair.First.Name == pair.Second.Name
               && pair.First.Paths.SequenceEqual(pair.Second.Paths))
           && dto.LikedPaths.SequenceEqual(expected.LikedPaths);

    // 定格後同步存檔：成份定格檔係唯一真相來源。
    private bool SaveFrozenLibrary()
    {
        if (_frozenLoadFailed)
        {
            _lastSaveError = "音樂庫定格檔讀取失敗，已暫停存檔以免覆寫";
            return false;
        }
        long seq = System.Threading.Interlocked.Increment(
            ref _nativeSaveSeq);
        string json = JsonSerializer.Serialize(CaptureFrozenDto());
        lock (_nativeSaveLock)
        {
            if (seq < _libraryWrittenSeq) return true;
            bool ok = WriteJsonAtomic(
                LibraryMigration.FrozenLibraryPath, json);
            if (ok) _libraryWrittenSeq = Math.Max(_libraryWrittenSeq, seq);
            return ok;
        }
    }

    private void SaveFrozenLibraryInBackground()
    {
        if (_frozenLoadFailed)
        {
            StatusText.Text = "音樂庫定格檔讀取失敗，已暫停存檔以免覆寫";
            return;
        }
        QueueNativeSaveInBackground(
            () => CaptureFrozenDto(),
            LibraryMigration.FrozenLibraryPath, isLibrary: true);
    }

    // 讀定格檔（背景做解析+File.Exists，唔凍介面）。
    // 成功填 _all/_playlists/tombstone，回傳讚好次序；失敗回 null。
    private async System.Threading.Tasks.Task<List<string>?>
        LoadFrozenLibraryAsync()
    {
        try
        {
            var loaded = await System.Threading.Tasks.Task.Run(() =>
            {
                string json = ReadNativeJsonWithRetry(
                    LibraryMigration.FrozenLibraryPath);
                var dto = ParseFrozenDto(json)
                    ?? throw new JsonException("定格檔格式不符");
                var tracks = dto.Tracks.Select(t => new Track
                {
                    Path = t.Path,
                    Title = t.Title ?? "",
                    Artist = t.Artist ?? "",
                    Album = t.Album ?? "",
                    DurationSecs = t.DurationSecs,
                    CueStartSecs = t.CueStartSecs,
                    CueEndSecs = t.CueEndSecs,
                    CoverPath = t.CoverPath,
                    PinnedCover = t.PinnedCover,
                    LyricsText = t.LyricsText,
                    LyricsOffset = t.LyricsOffset,
                    SourceStamp = t.SourceStamp,
                    SearchText = NormalizeForSearch(
                        $"{t.Title} {t.Artist} {t.Album}"),
                    IsMissing = !File.Exists(
                        t.Path.Split("#cue:")[0]),
                }).ToList();
                return (dto, tracks);
            });
            _migratedAt = loaded.dto.MigratedAt ?? "";
            _all.Clear();
            _all.AddRange(loaded.tracks);
            _playlists.Clear();
            _playlists.AddRange(loaded.dto.Playlists.Select(
                p => (p.Id, p.Name ?? "", new List<string>(p.Paths))));
            _removedPaths.Clear();
            foreach (string p in loaded.dto.RemovedPaths)
                if (!string.IsNullOrEmpty(p)) _removedPaths.Add(p);
            _deletedPlaylistIds.Clear();
            foreach (string id in loaded.dto.DeletedPlaylistIds)
                if (!string.IsNullOrEmpty(id)) _deletedPlaylistIds.Add(id);
            _pinnedCoverCleared.Clear();
            foreach (string p in loaded.dto.PinnedCoverCleared)
                if (!string.IsNullOrEmpty(p)) _pinnedCoverCleared.Add(p);
            return loaded.dto.LikedPaths
                .Where(p => !string.IsNullOrEmpty(p)).ToList();
        }
        catch (Exception ex)
        {
            // 定格檔讀唔到唔好靜默跌返舊 DB（定格後改動會俾
            // 舊畫面蓋走再重新定格）；備份殘檔、擋存檔、出聲。
            _frozenLoadFailed = true;
            _nativeLibraryLoadFailed = true;
            BackupCorruptJson(LibraryMigration.FrozenLibraryPath);
            CrashLog.Write("讀取音樂庫定格檔失敗", ex);
            return null;
        }
    }

    private void InitLikedFromFrozen(List<string> likedPaths)
    {
        _likedAdded.Clear();
        _likedRemoved.Clear();
        _likedOrder = new List<string>();
        foreach (string p in likedPaths)
            if (!_likedOrder.Contains(
                    p, StringComparer.OrdinalIgnoreCase))
                _likedOrder.Add(p);
        foreach (string p in _likedOrder) _likedAdded.Add(p);
        var likedSet = new HashSet<string>(
            _likedOrder, StringComparer.OrdinalIgnoreCase);
        foreach (var t in _all) t.IsLiked = likedSet.Contains(t.Path);
        _likedInitialized = true;
        UpdateNowHeart();
    }

    // 定格合併畫面。呼叫前合併已完成（_all/_playlists/_likedOrder
    // 係用戶見到嗰個樣）。成功先寫記號切換；任何一步失敗回 false，
    // 唔寫記號、照舊行為，舊 DB 全程只讀唔寫唔刪。
    private async System.Threading.Tasks.Task<bool>
        TryFreezeMergedLibraryAsync()
    {
        // 快照喺 UI 線程定格，IO 去背景。
        _migratedAt = DateTime.Now.ToString(
            "yyyy-MM-dd HH:mm:ss",
            System.Globalization.CultureInfo.InvariantCulture);
        var expected = CaptureFrozenDto();
        var effectiveOffsets = _all
            .Select(t => (t.Path, Offset: LyricsExtra.GetLyricsOffset(t)))
            .ToList();
        string json = JsonSerializer.Serialize(expected);
        try
        {
            bool ok = await System.Threading.Tasks.Task.Run(() =>
            {
                Directory.CreateDirectory(LibraryMigration.NativeDataDir);
                BackupPreMigrationFiles();
                CopyCentralLyricsFillMissing();
                if (!LyricsExtra.FillMissingOffsets(effectiveOffsets))
                    return false;
                // 寫暫存、讀返驗證、原子換名。
                string tmp = LibraryMigration.FrozenLibraryPath
                    + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    AtomicFile.WriteAllText(tmp, json);
                    var parsed = ParseFrozenDto(File.ReadAllText(tmp));
                    if (parsed == null
                        || !FrozenMatchesView(parsed, expected))
                        return false;
                    File.Move(tmp, LibraryMigration.FrozenLibraryPath,
                        overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); }
                    catch { }
                }
                string marker = JsonSerializer.Serialize(new
                {
                    migratedAt = _migratedAt,
                    trackCount = expected.Tracks.Count,
                    playlistCount = expected.Playlists.Count,
                    likedCount = expected.LikedPaths.Count,
                    frozenFile = "library-frozen.json",
                });
                AtomicFile.WriteAllText(
                    LibraryMigration.MarkerPath, marker);
                return LibraryMigration.IsMigrated;
            });
            if (ok) _libraryMigrated = true;
            else _migratedAt = "";
            return ok;
        }
        catch (Exception ex)
        {
            _migratedAt = "";
            CrashLog.Write("音樂庫定格搬移失敗", ex);
            return false;
        }
    }

    // 搬移前備份：只留一份（覆寫上次嘗試嗰份），唔無限堆積。
    private static void BackupPreMigrationFiles()
    {
        string backupDir = Path.Combine(
            LibraryMigration.NativeDataDir, "pre-migration-backup");
        Directory.CreateDirectory(backupDir);
        foreach (string name in new[]
                 {
                     "library-extra.json", "playlists.json",
                     "liked-added.txt", "liked-removed.txt",
                     "liked-order.txt", "order.txt",
                     "lyrics-offsets.tsv",
                 })
        {
            string src = Path.Combine(
                LibraryMigration.NativeDataDir, name);
            if (File.Exists(src))
                File.Copy(src, Path.Combine(backupDir, name),
                    overwrite: true);
        }
    }

    // 中央歌詞 fill-missing 複製：原生已有同名檔唔覆寫（跟新版）；
    // 同名但路徑標記係另一首歌嗰陣，改名複製，靠標記索引認返，
    // 唔好因為撞名唔見咗呢首嘅詞。舊資料夾只讀唔刪。
    private static void CopyCentralLyricsFillMissing()
    {
        string srcDir = LibraryMigration.LegacyLyricsDir;
        string dstDir = LibraryMigration.NativeLyricsDir;
        Directory.CreateDirectory(dstDir);
        if (!Directory.Exists(srcDir)) return;
        foreach (string src in Directory.EnumerateFiles(
                     srcDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcDir, src);
            string dst = Path.Combine(dstDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            if (!File.Exists(dst))
            {
                File.Copy(src, dst);
                continue;
            }
            string? srcMarker = ReadSongPathMarker(src);
            if (srcMarker == null) continue; // 無標記跟原生已有嗰份
            if (ReadSongPathMarker(dst) == srcMarker) continue;
            string alt = Path.Combine(
                Path.GetDirectoryName(dst)!,
                Path.GetFileNameWithoutExtension(dst)
                + "-" + ((uint)srcMarker.GetHashCode(
                      StringComparison.OrdinalIgnoreCase))
                      .ToString("x8")
                + Path.GetExtension(dst));
            if (!File.Exists(alt)) File.Copy(src, alt);
        }
    }

    private static string? ReadSongPathMarker(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            byte[] head = new byte[Math.Min(8192, fs.Length)];
            int read = fs.Read(head, 0, head.Length);
            string text = System.Text.Encoding.UTF8.GetString(
                head, 0, read);
            const string prefix = "[x-song-path:";
            int i = text.IndexOf(prefix, StringComparison.Ordinal);
            if (i < 0) return null;
            int end = text.IndexOf(']', i + prefix.Length);
            if (end < 0) return null;
            return text[(i + prefix.Length)..end];
        }
        catch { return null; }
    }
}
