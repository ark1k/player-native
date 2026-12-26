using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace MusicPlayerNative;

// beta1.20 管理動作：原生音樂庫持久化、清單管理、封面釘選、
// 歌詞編輯/匯出/載入/快取、外觀套用、EQ 預設。
//
// 存檔斷點修復（任務5）：舊版三個根源——
// 1) LoadLibrary 先 MergeNativeLibrary 再 _playlists.Clear()+DB 清單，
//    自己存嘅播放清單俾自己清走（新增/加歌/匯入重開消失）。
// 2) SaveNativeLibrary 淨係存現有 _all，移除/清空冇 tombstone，
//    重開 DB 整批讀返入嚟，移除嘅歌復活。
// 3) 存檔失敗全吞、直接寫原檔，寫到一半出事留半截 JSON，
//    下次解析失敗當冇存過。
// 而家：DB 係底、原生檔係 overlay（同讚好 liked-added/removed 同一
// 思路，唔寫舊 library.db）——原生清單按 Id 蓋過 DB 同 Id 清單、
// deletedIds 記住刪咗嘅 DB 清單、removedPaths 記住移除/清空嘅歌；
// 舊版喺舊程式新加嘅歌/清單仍然會出現。寫檔一律暫存+換名原子寫。
public partial class MainWindow
{
    private static readonly string[] AudioExts =
        { ".flac", ".mp3", ".m4a", ".wav", ".ogg", ".opus", ".aac", ".wma", ".aiff", ".alac" };

    private string NativeLibraryPath => Path.Combine(NativeDataDir, "library-extra.json");
    private string NativePlaylistsPath => Path.Combine(NativeDataDir, "playlists.json");

    // 移除/清空過嘅歌曲路徑（tombstone）：DB 仲有都唔好讀返入嚟。
    // 用戶明確重新加入同一首（揀檔/拖放/匯入）先解除；重新整理掃描唔解除。
    private readonly HashSet<string> _removedPaths =
        new(StringComparer.OrdinalIgnoreCase);
    // 刪咗嘅播放清單 Id（包括 DB 原有清單）：重開唔好復活。
    private readonly HashSet<string> _deletedPlaylistIds =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _libraryLoaded; // LoadLibrary 完成先准清空等破壞性動作
    private string _lastSaveError = "";

    private bool WriteJsonAtomic(string path, string json)
    {
        try
        {
            Directory.CreateDirectory(NativeDataDir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
            _lastSaveError = "";
            return true;
        }
        catch (Exception ex)
        {
            _lastSaveError = ex.Message;
            return false;
        }
    }

    private bool SaveNativeLibrary()
    {
        var rows = _all.Select(t => new
        {
            t.Path, t.Title, t.Artist, t.Album, t.DurationSecs,
            t.CueStartSecs, t.CueEndSecs, t.CoverPath, t.PinnedCover,
        });
        return WriteJsonAtomic(NativeLibraryPath, JsonSerializer.Serialize(new
        {
            tracks = rows,
            removedPaths = _removedPaths.OrderBy(p => p).ToArray(),
        }));
    }

    private bool SaveNativePlaylists()
    {
        var rows = _playlists.Select(p => new { p.Id, p.Name, p.Paths });
        return WriteJsonAtomic(NativePlaylistsPath, JsonSerializer.Serialize(new
        {
            playlists = rows,
            deletedIds = _deletedPlaylistIds.OrderBy(p => p).ToArray(),
        }));
    }

    // 存檔失敗要出聲：舊版全吞，用戶以為存咗，重開唔見先知。
    private void ReportSaveResult(bool ok, string okText)
    {
        StatusText.Text = ok ? okText
            : $"存檔失敗（重開會唔見今次變更）：{_lastSaveError}";
    }

    // DB 底 + 原生 overlay 合併。呼叫前 _all/_playlists 要已經係 DB 內容
    // （冇 DB 就空）。舊格式（純陣列）照讀，新格式（物件+tombstone）都讀。
    internal void MergeNativeLibrary()
    {
        try
        {
            if (File.Exists(NativeLibraryPath))
            {
                using var doc = JsonDocument.Parse(
                    File.ReadAllText(NativeLibraryPath));
                JsonElement root = doc.RootElement;
                JsonElement tracksEl = root.ValueKind == JsonValueKind.Array
                    ? root
                    : root.TryGetProperty("tracks", out var te)
                        ? te : default;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("removedPaths", out var rem)
                    && rem.ValueKind == JsonValueKind.Array)
                    foreach (var el in rem.EnumerateArray())
                        if (el.GetString() is { Length: > 0 } rp)
                            _removedPaths.Add(rp);
                var snapshotOrder = new List<string>();
                if (tracksEl.ValueKind == JsonValueKind.Array)
                {
                    var known = new HashSet<string>(_all.Select(t => t.Path),
                        StringComparer.OrdinalIgnoreCase);
                    var byPath = new Dictionary<string, Track>(
                        StringComparer.OrdinalIgnoreCase);
                    foreach (var t in _all) byPath.TryAdd(t.Path, t);
                    foreach (var el in tracksEl.EnumerateArray())
                    {
                        string path = el.TryGetProperty("Path", out var pv)
                            ? pv.GetString() ?? "" : "";
                        if (path.Length == 0) continue;
                        snapshotOrder.Add(path);
                        string S(string n) => el.TryGetProperty(n, out var v) &&
                            v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                        if (known.Contains(path))
                        {
                            // DB 已有嗰首：原生釘選封面要蓋上去，唔係
                            // 釘完重開就唔見（舊版成首跳過）。
                            if (byPath.TryGetValue(path, out var existing)
                                && S("PinnedCover") is { Length: > 0 } pinned)
                                existing.PinnedCover = pinned;
                            continue;
                        }
                        if (_removedPaths.Contains(path)) continue;
                        double D(string n) => el.TryGetProperty(n, out var v) &&
                            v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
                        double? Dn(string n) => el.TryGetProperty(n, out var v) &&
                            v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
                        _all.Add(new Track
                        {
                            Path = path, Title = S("Title"), Artist = S("Artist"),
                            Album = S("Album"), DurationSecs = D("DurationSecs"),
                            CueStartSecs = Dn("CueStartSecs"), CueEndSecs = Dn("CueEndSecs"),
                            CoverPath = S("CoverPath") is { Length: > 0 } c ? c : null,
                            PinnedCover = S("PinnedCover") is { Length: > 0 } pc ? pc : null,
                            SearchText = NormalizeForSearch($"{S("Title")} {S("Artist")} {S("Album")}"),
                            IsMissing = !File.Exists(path.Split("#cue:")[0]),
                        });
                        known.Add(path);
                    }
                }
                // 移除/清空過嘅歌：DB 讀返入嚟嗰啲即刻剔走，唔復活。
                if (_removedPaths.Count > 0)
                    _all.RemoveAll(t => _removedPaths.Contains(t.Path));
                // 快照係完整音樂庫嗰陣跟快照次序（原生加入/拖動次序）；
                // DB 有快照冇嘅新歌就唔郁次序，交俾 order.txt/排序方式。
                if (snapshotOrder.Count > 0
                    && _all.All(t => snapshotOrder.Contains(
                        t.Path, StringComparer.OrdinalIgnoreCase)))
                {
                    var rank = new Dictionary<string, int>(
                        StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < snapshotOrder.Count; i++)
                        rank.TryAdd(snapshotOrder[i], i);
                    var ordered = _all.OrderBy(t => rank[t.Path]).ToList();
                    _all.Clear();
                    _all.AddRange(ordered);
                }
            }
        }
        catch { /* 原生檔壞就用 DB 底，唔好成個音樂庫開唔到 */ }
        try
        {
            if (File.Exists(NativePlaylistsPath))
            {
                using var doc = JsonDocument.Parse(
                    File.ReadAllText(NativePlaylistsPath));
                JsonElement root = doc.RootElement;
                JsonElement listsEl = root.ValueKind == JsonValueKind.Array
                    ? root
                    : root.TryGetProperty("playlists", out var pe)
                        ? pe : default;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("deletedIds", out var del)
                    && del.ValueKind == JsonValueKind.Array)
                    foreach (var el in del.EnumerateArray())
                        if (el.GetString() is { Length: > 0 } dp)
                            _deletedPlaylistIds.Add(dp);
                if (listsEl.ValueKind == JsonValueKind.Array)
                    foreach (var el in listsEl.EnumerateArray())
                    {
                        string id = el.TryGetProperty("Id", out var iv)
                            ? iv.GetString() ?? "" : "";
                        if (id.Length == 0
                            || _deletedPlaylistIds.Contains(id)) continue;
                        string name = el.TryGetProperty("Name", out var nv)
                            ? nv.GetString() ?? "" : "";
                        var paths = el.TryGetProperty("Paths", out var pv)
                                && pv.ValueKind == JsonValueKind.Array
                            ? pv.EnumerateArray()
                                .Select(x => x.GetString() ?? "")
                                .Where(x => x.Length > 0).ToList()
                            : new List<string>();
                        int i = _playlists.FindIndex(p => p.Id == id);
                        // 同 Id = 原生改過嘅 DB 清單（加歌/改名），原生版贏；
                        // 冇同 Id = 原生新增/匯入清單，補入。舊版呢度補完
                        // 之後俾 LoadLibrary 清走，係消失根源。
                        if (i >= 0) _playlists[i] = (id, name, paths);
                        else _playlists.Add((id, name, paths));
                    }
                if (_deletedPlaylistIds.Count > 0)
                    _playlists.RemoveAll(
                        p => _deletedPlaylistIds.Contains(p.Id));
            }
        }
        catch { /* 同上：壞檔唔阻開程式 */ }
        _byPath = null;
        // 舊版釘選淨存設定 "pinned:<path>" 冇人讀：補讀返做後備，
        // 之前釘過嘅封面唔使重新釘。
        foreach (var t in _all)
        {
            if (!string.IsNullOrEmpty(t.PinnedCover)) continue;
            string? pinned = AppSettings.Get("pinned:" + t.Path);
            if (!string.IsNullOrWhiteSpace(pinned) && File.Exists(pinned))
                t.PinnedCover = pinned;
        }
    }

    // CUE 四開關消費端（設定頁 Batch20 存 key，呢度同 MainWindow 讀）：
    // cueEnabled 總開關（預設開）、cueAutoSplitOld 舊整檔自動拆（預設開）、
    // cueSkipInstrumental 略過伴奏分曲（預設關，MainWindow.PeekNext）、
    // cueHideDuplicate 隱藏重複整檔（預設關，MainWindow.NavTracks）。
    private static bool CueEnabledSetting => AppSettings.GetBool("cueEnabled", true);
    private static bool CueAutoSplitOldSetting =>
        AppSettings.GetBool("cueAutoSplitOld", true);
    internal static bool CueSkipInstrumentalSetting =>
        AppSettings.GetBool("cueSkipInstrumental");
    internal static bool CueHideDuplicateSetting =>
        AppSettings.GetBool("cueHideDuplicate");

    // respectRemoved：重新整理掃描要尊重移除記錄（唔好掃返入嚟復活）；
    // 用戶明確揀檔/拖放/匯入就係想加返，解除 tombstone。
    private async System.Threading.Tasks.Task AddPathsToLibraryAsync(
        IEnumerable<string> paths, int insertAt = -1,
        bool respectRemoved = false)
    {
        var files = new List<string>();
        foreach (string p in paths)
        {
            if (Directory.Exists(p))
                files.AddRange(Directory.EnumerateFiles(p, "*",
                        SearchOption.AllDirectories)
                    .Where(f => AudioExts.Contains(
                        Path.GetExtension(f).ToLowerInvariant())));
            // 明確俾嘅 .cue 檔都要收（舊版俾 AudioExts 濾走，拖 .cue 冇反應）；
            // 資料夾掃描唔收 .cue，音訊檔本身會經 cue 索引拆分，免重複。
            else if (File.Exists(p) && (AudioExts.Contains(
                         Path.GetExtension(p).ToLowerInvariant())
                     || LibraryMgmt.IsCuePath(p)))
                files.Add(p);
        }
        var known = new HashSet<string>(_all.Select(t => t.Path),
            StringComparer.OrdinalIgnoreCase);
        var removed = new HashSet<string>(_removedPaths,
            StringComparer.OrdinalIgnoreCase);
        bool cueEnabled = CueEnabledSetting;
        var scannedAll = await System.Threading.Tasks.Task.Run(() =>
        {
            var list = new List<Track>();
            foreach (string f in files)
            {
                if (known.Contains(f)) continue;
                if (respectRemoved && removed.Contains(f)) continue;
                // CUE 拆分經 LibraryMgmt（外部 .cue/內嵌，已分好唔拆）；
                // 總開關熄咗就成個檔一首（拖 .cue 只加原檔，LibraryMgmt 處理）。
                var scanned = LibraryMgmt.ReadTrackFile(f,
                    new ScanOptions { CueEnabled = cueEnabled });
                if (scanned.Count > 0)
                { list.AddRange(scanned.Select(t => t.ToTrack())); continue; }
                if (!LibraryMgmt.IsCuePath(f)) list.Add(ReadTrackTags(f));
            }
            return list;
        });
        // 逐首去重：舊版淨係查整檔路徑，庫入面得 #cue: 分曲嗰陣整檔唔喺
        // known，再加同一張碟就成組分曲重複入庫。掃描結果逐路徑對照。
        var added = new List<Track>();
        foreach (Track t in scannedAll)
        {
            if (!known.Add(t.Path)) continue;
            if (respectRemoved && _removedPaths.Contains(t.Path)) continue;
            added.Add(t);
        }
        if (added.Count == 0)
        {
            StatusText.Text = "冇新歌曲加入（已在音樂庫或已移除）";
            return;
        }
        if (!respectRemoved)
            foreach (Track t in added)
            {
                _removedPaths.Remove(t.Path);
                _removedPaths.Remove(t.RealPath);
            }
        if (insertAt < 0 || insertAt > _all.Count) insertAt = _all.Count;
        _all.InsertRange(insertAt, added);
        if (_sortBaseline != null)
            _sortBaseline.AddRange(
                added.Where(t => !_sortBaseline.Contains(t)));
        _byPath = null;
        bool ok = SaveNativeLibrary();
        BuildPlaylistNav();
        ApplySavedSortMode(); // 排序方式開住嗰陣新歌即刻入啱位，唔等重開
        ApplyFilter();
        ReportSaveResult(ok, $"已加入 {added.Count} 首歌曲");
    }

    internal static Track ReadTrackTags(string path)
    {
        string title = Path.GetFileNameWithoutExtension(path);
        string artist = "", album = "";
        double dur = 0;
        try
        {
            using var file = TagLib.File.Create(path);
            if (!string.IsNullOrWhiteSpace(file.Tag.Title)) title = file.Tag.Title;
            artist = file.Tag.FirstPerformer ?? "";
            album = file.Tag.Album ?? "";
            dur = file.Properties.Duration.TotalSeconds;
        }
        catch { }
        return new Track
        {
            Path = path, Title = title, Artist = artist, Album = album,
            DurationSecs = dur,
            SearchText = NormalizeForSearch($"{title} {artist} {album}"),
            IsMissing = !File.Exists(path),
        };
    }

    private async System.Threading.Tasks.Task PickAndAddFilesAsync()
    {
        var dlg = new OpenFileDialog
        {
            Multiselect = true, Title = "加入歌曲",
            Filter = "音樂檔案|*.flac;*.mp3;*.m4a;*.wav;*.ogg;*.opus;*.aac;*.wma;*.aiff;*.cue|所有檔案|*.*",
        };
        if (dlg.ShowDialog() == true)
            await AddPathsToLibraryAsync(dlg.FileNames);
    }

    private async System.Threading.Tasks.Task PickAndAddFolderAsync()
    {
        var dlg = new OpenFolderDialog { Title = "加入資料夾" };
        if (dlg.ShowDialog() == true)
        {
            RememberScanFolder(dlg.FolderName);
            await AddPathsToLibraryAsync(new[] { dlg.FolderName });
        }
    }

    private async System.Threading.Tasks.Task RefreshLibraryAsync()
    {
        // 自動掃描開關（預設關）開咗先掃已知資料夾；舊版無條件掃，
        // 關閉狀態下重新整理都會自動加新歌，違反舊版預設行為。
        await AutoScanKnownFoldersAsync();
        // 重新整理即跟 CUE 變化：新放低嘅 .cue 拆舊整檔、開關變化套用。
        if (ApplyCueLibraryTransforms()) SaveNativeLibrary();
        ApplySavedSortMode();
        ApplyFilter();
        StatusText.Text = "音樂庫已重新整理";
    }

    private void ClearLibraryWithConfirm()
    {
        if (!_libraryLoaded)
        {
            StatusText.Text = "音樂庫載入中，請稍候再清空";
            return;
        }
        if (MessageBox.Show("確定清空音樂庫？歌曲檔案不會被刪除。",
                "清空音樂庫", MessageBoxButton.OKCancel,
                MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        // 全部入 tombstone：淨係清 _all 重開會俾 DB 讀返晒入嚟（舊版 bug）。
        foreach (Track t in _all) _removedPaths.Add(t.Path);
        _all.Clear(); _sortBaseline?.Clear(); _byPath = null;
        _queue = new List<Track>();
        bool ok = SaveNativeLibrary();
        BuildPlaylistNav(); ApplyFilter();
        ReportSaveResult(ok, "音樂庫已清空");
    }

    private void RemoveTrackFromLibrary(Track t)
    {
        _all.Remove(t);
        _sortBaseline?.Remove(t);
        _queue.Remove(t);
        _removedPaths.Add(t.Path); // tombstone，重開唔復活
        _byPath = null;
        bool ok = SaveNativeLibrary();
        BuildPlaylistNav(); ApplyFilter();
        ReportSaveResult(ok, $"已移除：{t.Title}");
    }

    // ---------- CUE 庫內變換 ----------
    // 回傳有冇改 _all（改咗要存檔+重篩）。兩個方向：
    // - cueEnabled 開 + cueAutoSplitOld 開：舊整檔（有外置 .cue 配對）拆分曲。
    // - cueEnabled 熄：現有分曲收返做整檔一首（清單 #cue: 引用唔郁，
    //   開返即拆返、引用即刻有效）。
    // 內嵌 CUE 嘅舊整檔要逐首讀 tag 先知，唔喺呢度同步做（千幾首凍結
    // 介面），由背景掃描補（見 StartEmbeddedCueScan）。
    internal bool ApplyCueLibraryTransforms()
    {
        bool changed = CueEnabledSetting
            ? CueAutoSplitOldSetting && SplitOldWholeFilesExternalCue()
            : CollapseCueSubTracks();
        if (changed)
        {
            _byPath = null;
            // baseline 同步：拆/收之後嘅次序做新基準，排序唔好彈返舊位
            _sortBaseline = new List<Track>(_all);
        }
        return changed;
    }

    private bool SplitOldWholeFilesExternalCue()
    {
        // 有分曲嘅整檔唔使再拆；淨係整檔行、而且同資料夾有 .cue 先候選。
        var realsWithSubs = new HashSet<string>(
            _all.Where(t => t.CueStartSecs != null
                    || t.Path.Contains("#cue:"))
                .Select(t => t.RealPath),
            StringComparer.OrdinalIgnoreCase);
        var cueDirs = new Dictionary<string, bool>(
            StringComparer.OrdinalIgnoreCase);
        bool DirHasCue(string dir)
        {
            if (!cueDirs.TryGetValue(dir, out bool has))
            {
                try
                {
                    has = Directory.EnumerateFiles(dir, "*.cue").Any();
                }
                catch { has = false; }
                cueDirs[dir] = has;
            }
            return has;
        }
        var result = new List<Track>(_all.Count);
        bool changed = false;
        foreach (Track t in _all)
        {
            string dir = Path.GetDirectoryName(t.RealPath) ?? "";
            if (t.CueStartSecs != null || t.Path.Contains("#cue:")
                || realsWithSubs.Contains(t.RealPath) || t.IsMissing
                || dir.Length == 0 || !DirHasCue(dir))
            {
                result.Add(t);
                continue;
            }
            List<Track> subs;
            try
            {
                subs = LibraryMgmt.ReadTrackFile(t.RealPath,
                        new ScanOptions { CueEnabled = true })
                    .Select(x => x.ToTrack())
                    .Where(x => x.Path.Contains("#cue:")
                        && !_removedPaths.Contains(x.Path))
                    .ToList();
            }
            catch { subs = new List<Track>(); }
            if (subs.Count > 1)
            {
                result.AddRange(subs);
                changed = true;
            }
            else result.Add(t);
        }
        if (!changed) return false;
        _all.Clear();
        _all.AddRange(result);
        return true;
    }

    private bool CollapseCueSubTracks()
    {
        if (!_all.Any(t => t.Path.Contains("#cue:"))) return false;
        var result = new List<Track>(_all.Count);
        var seenReal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Track t in _all)
        {
            if (!t.Path.Contains("#cue:"))
            {
                result.Add(t);
                seenReal.Add(t.RealPath);
                continue;
            }
            if (!seenReal.Add(t.RealPath)) continue; // 同碟其餘分曲收走
            // 整檔時長：分曲 CueEnd 最大值估算，冇就讀 tag。
            double dur = _all
                .Where(x => x.RealPath.Equals(t.RealPath,
                    StringComparison.OrdinalIgnoreCase))
                .Max(x => x.CueEndSecs ?? 0);
            Track whole = dur > 0
                ? new Track
                {
                    Path = t.RealPath,
                    Title = Path.GetFileNameWithoutExtension(t.RealPath),
                    Artist = t.Artist, Album = t.Album,
                    DurationSecs = dur,
                    CoverPath = t.CoverPath, PinnedCover = t.PinnedCover,
                    SearchText = NormalizeForSearch(
                        $"{Path.GetFileNameWithoutExtension(t.RealPath)} {t.Artist} {t.Album}"),
                    IsMissing = t.IsMissing,
                }
                : ReadTrackTags(t.RealPath);
            if (!_removedPaths.Contains(whole.Path)) result.Add(whole);
        }
        _all.Clear();
        _all.AddRange(result);
        return true;
    }

    private bool _embeddedCueScanStarted;

    // 內嵌 CUE 舊整檔背景補拆：逐首讀 tag 慢，背景做、拆到先返 UI 套用。
    // 一次 session 一次；開關熄咗就唔掃。套用嗰陣再查一次開關同現況，
    // 掃描期間用戶移除/改設定唔會俾舊結果覆蓋。
    internal void StartEmbeddedCueScan()
    {
        if (_embeddedCueScanStarted) return;
        _embeddedCueScanStarted = true;
        if (!CueEnabledSetting || !CueAutoSplitOldSetting) return;
        var candidates = _all
            .Where(t => t.CueStartSecs == null
                && !t.Path.Contains("#cue:") && !t.IsMissing)
            .Select(t => t.RealPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (candidates.Count == 0) return;
        var withSubs = new HashSet<string>(
            _all.Where(t => t.Path.Contains("#cue:")).Select(t => t.RealPath),
            StringComparer.OrdinalIgnoreCase);
        candidates.RemoveAll(p => withSubs.Contains(p));
        if (candidates.Count == 0) return;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            var found = new Dictionary<string, List<Track>>(
                StringComparer.OrdinalIgnoreCase);
            foreach (string path in candidates)
            {
                try
                {
                    // 有外置 cue 嘅同步路已處理；呢度淨係要內嵌拆出嚟嘅，
                    // ReadTrackFile 外置優先，結果一樣啱用。
                    var subs = LibraryMgmt.ReadTrackFile(path,
                            new ScanOptions { CueEnabled = true })
                        .Select(x => x.ToTrack())
                        .Where(x => x.Path.Contains("#cue:"))
                        .ToList();
                    if (subs.Count > 1) found[path] = subs;
                }
                catch { /* 單檔讀唔到跳過 */ }
            }
            if (found.Count == 0) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (!CueEnabledSetting || !CueAutoSplitOldSetting) return;
                bool changed = false;
                var result = new List<Track>(_all.Count);
                foreach (Track t in _all)
                {
                    if (t.CueStartSecs == null
                        && !t.Path.Contains("#cue:")
                        && found.TryGetValue(t.RealPath, out var subs))
                    {
                        result.AddRange(subs.Where(
                            x => !_removedPaths.Contains(x.Path)));
                        changed = true;
                    }
                    else result.Add(t);
                }
                if (!changed) return;
                _all.Clear();
                _all.AddRange(result);
                _sortBaseline = new List<Track>(_all);
                _byPath = null;
                SaveNativeLibrary();
                ApplySavedSortMode();
                BuildPlaylistNav();
                ApplyFilter();
            });
        });
    }

    // 伴奏分曲判斷（cueSkipInstrumental 用）：淨係 CUE 分曲先算，
    // 普通歌名有 instrumental 唔受影響。模式保守，免誤殺正曲。
    internal static bool IsCueInstrumental(Track t)
    {
        if (t.CueStartSecs == null && !t.Path.Contains("#cue:"))
            return false;
        string title = t.Title.ToLowerInvariant();
        string[] markers =
        {
            "instrumental", "off vocal", "off-vocal", "karaoke",
            "minus one", "backing track", "伴奏", "カラオケ",
            "オフボーカル", "インスト",
        };
        if (markers.Any(title.Contains)) return true;
        // inst 要獨立詞先算（"instant" 之類唔好誤殺）
        return System.Text.RegularExpressions.Regex.IsMatch(title,
            @"(^|[\s\(\[（【\-_~])inst\.?($|[\s\)\]）】\-_~])");
    }

    // ---------- 播放清單管理 ----------
    private string? PromptText(string title, string initial = "")
    {
        var box = new TextBox { Text = initial, Margin = new Thickness(16), FontSize = 14 };
        var ok = new Button { Content = "確定", Padding = new Thickness(18, 7, 18, 7), Margin = new Thickness(0, 0, 8, 14) };
        var cancel = new Button { Content = "取消", Padding = new Thickness(18, 7, 18, 7), Margin = new Thickness(0, 0, 16, 14) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(ok); row.Children.Add(cancel);
        var panel = new DockPanel();
        DockPanel.SetDock(row, Dock.Bottom);
        panel.Children.Add(row); panel.Children.Add(box);
        var win = new Window
        {
            Title = title, Width = 380, Height = 150, Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel, ResizeMode = ResizeMode.NoResize,
        };
        ok.Click += (_, _) => win.DialogResult = true;
        cancel.Click += (_, _) => win.DialogResult = false;
        box.Focus(); box.SelectAll();
        return win.ShowDialog() == true && box.Text.Trim().Length > 0
            ? box.Text.Trim() : null;
    }

    private void CreatePlaylistPrompt()
    {
        string? name = PromptText("新增播放清單");
        if (name == null) return;
        _playlists.Add((Guid.NewGuid().ToString("N"), name, new List<string>()));
        bool ok = SaveNativePlaylists();
        BuildPlaylistNav();
        ReportSaveResult(ok, $"已新增播放清單「{name}」");
    }

    private void AddTrackToPlaylist(string id, Track t)
    {
        int i = _playlists.FindIndex(p => p.Id == id);
        if (i < 0) return;
        if (!_playlists[i].Paths.Contains(t.Path,
                StringComparer.OrdinalIgnoreCase))
            _playlists[i].Paths.Add(t.Path);
        bool ok = SaveNativePlaylists();
        BuildPlaylistNav();
        ReportSaveResult(ok, $"已加入「{_playlists[i].Name}」：{t.Title}");
    }

    internal void RenamePlaylist(string id)
    {
        int i = _playlists.FindIndex(p => p.Id == id);
        if (i < 0) return;
        string? name = PromptText("改名播放清單", _playlists[i].Name);
        if (name == null) return;
        _playlists[i] = (id, name, _playlists[i].Paths);
        bool ok = SaveNativePlaylists();
        BuildPlaylistNav();
        ReportSaveResult(ok, $"播放清單已改名「{name}」");
    }

    internal void DeletePlaylist(string id)
    {
        string name = _playlists.FirstOrDefault(p => p.Id == id).Name ?? "";
        _playlists.RemoveAll(p => p.Id == id);
        _deletedPlaylistIds.Add(id); // DB 原有清單刪咗重開唔復活
        bool ok = SaveNativePlaylists();
        BuildPlaylistNav();
        ReportSaveResult(ok, $"已刪除播放清單「{name}」");
    }

    private void ExportPlaylistPrompt()
    {
        if (_playlists.Count == 0) { StatusText.Text = "未有播放清單"; return; }
        var dlg = new SaveFileDialog
        {
            Title = "匯出播放清單", Filter = "M3U 播放清單|*.m3u|JSON|*.json",
            FileName = _playlists[0].Name,
        };
        if (dlg.ShowDialog() != true) return;
        var pl = _playlists.FirstOrDefault(p => p.Name == _navTitle, _playlists[0]);
        try
        {
            if (dlg.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                File.WriteAllText(dlg.FileName, JsonSerializer.Serialize(
                    new { pl.Name, pl.Paths, Cover = PlaylistCoverPath(pl.Id) }));
            else
                File.WriteAllLines(dlg.FileName,
                    new[] { "#EXTM3U" }.Concat(
                        pl.Paths.Select(p => p.Split("#cue:")[0]).Distinct(
                            StringComparer.OrdinalIgnoreCase)));
            StatusText.Text = $"已匯出「{pl.Name}」";
        }
        catch (Exception ex) { StatusText.Text = $"匯出失敗：{ex.Message}"; }
    }

    private async System.Threading.Tasks.Task ImportPlaylistAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "匯入播放清單", Filter = "播放清單|*.m3u;*.m3u8;*.json",
        };
        if (dlg.ShowDialog() != true) return;
        string name = Path.GetFileNameWithoutExtension(dlg.FileName);
        string? importedCover = null;
        List<string> paths;
        try
        {
            if (dlg.FileName.EndsWith(".json",
                    StringComparison.OrdinalIgnoreCase))
            {
                using var doc = JsonDocument.Parse(
                    File.ReadAllText(dlg.FileName));
                JsonElement root = doc.RootElement;
                // 容忍唔同來源 JSON：Name/name、Paths/paths/tracks，
                // 缺欄唔好 GetProperty 拋例外成個匯入死（舊版行為）。
                string? JsonName(string n) =>
                    root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty(n, out var v)
                    && v.ValueKind == JsonValueKind.String
                        ? v.GetString() : null;
                name = JsonName("Name") ?? JsonName("name") ?? name;
                importedCover = JsonName("Cover") ?? JsonName("cover");
                JsonElement arr = default;
                foreach (string key in new[] { "Paths", "paths", "tracks" })
                    if (root.ValueKind == JsonValueKind.Object
                        && root.TryGetProperty(key, out var v)
                        && v.ValueKind == JsonValueKind.Array)
                    { arr = v; break; }
                if (root.ValueKind == JsonValueKind.Array) arr = root;
                paths = arr.ValueKind == JsonValueKind.Array
                    ? arr.EnumerateArray().Select(x =>
                        x.ValueKind == JsonValueKind.String
                            ? x.GetString() ?? ""
                            : x.ValueKind == JsonValueKind.Object
                                && x.TryGetProperty("Path", out var pv)
                                ? pv.GetString() ?? ""
                                : x.ValueKind == JsonValueKind.Object
                                    && x.TryGetProperty("path", out var pv2)
                                    ? pv2.GetString() ?? "" : "")
                        .Where(x => x.Length > 0).ToList()
                    : new List<string>();
            }
            else
            {
                paths = File.ReadAllLines(dlg.FileName)
                    .Where(l => l.Trim().Length > 0 && !l.StartsWith("#"))
                    .Select(l => l.Trim()).ToList();
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"匯入失敗：{ex.Message}";
            return;
        }
        // 相對路徑跟播放清單檔所在資料夾解（M3U 常見寫法，舊版當絕對
        // 路徑查唔到檔，清單入面全部變不存在）。
        string baseDir = Path.GetDirectoryName(
            Path.GetFullPath(dlg.FileName)) ?? "";
        paths = paths.Select(p =>
        {
            string real = p.Split("#cue:")[0];
            if (Path.IsPathRooted(real) || baseDir.Length == 0) return p;
            string suffix = p.Length > real.Length ? p[real.Length..] : "";
            return Path.GetFullPath(Path.Combine(baseDir, real)) + suffix;
        }).ToList();
        await AddPathsToLibraryAsync(
            paths.Select(p => p.Split("#cue:")[0]).Where(File.Exists));
        // 整檔路徑而庫入面係 CUE 分曲：展開成分曲路徑先對得上，
        // 否則匯入清單睇落有首數、開入去一首歌都冇（舊版斷點）。
        var knownPaths = new HashSet<string>(_all.Select(t => t.Path),
            StringComparer.OrdinalIgnoreCase);
        var expanded = new List<string>();
        foreach (string p in paths)
        {
            if (knownPaths.Contains(p)) { expanded.Add(p); continue; }
            var subs = _all.Where(t => t.Path.Contains("#cue:")
                    && t.RealPath.Equals(p, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Path).ToList();
            if (subs.Count > 0) expanded.AddRange(subs);
            else expanded.Add(p); // 檔案唔喺度都保留引用，搵返檔即有效
        }
        string newId = Guid.NewGuid().ToString("N");
        _playlists.Add((newId, name, expanded));
        if (!string.IsNullOrWhiteSpace(importedCover)
            && File.Exists(importedCover))
            AppSettings.Set("plCover:" + newId, importedCover);
        bool ok = SaveNativePlaylists();
        BuildPlaylistNav();
        ReportSaveResult(ok, $"已匯入「{name}」（{expanded.Count} 首）");
    }

    // ---------- 封面釘選 ----------
    // 舊版斷點：淨存 AppSettings "pinned:<path>"，冇任何讀取端，
    // Track.PinnedCover 又係 init-only 改唔到；縮圖快取檔案命中
    // 仲會返舊圖。而家：寫入 Track + 存原生音樂庫（重開 overlay
    // 蓋返 DB 嗰首，見 MergeNativeLibrary）+ 清縮圖/記憶體/負快取
    // + 目前歌即刻重載大封面。
    private void PinCoverFor(Track t)
    {
        var dlg = new OpenFileDialog
        {
            Title = "釘選封面", Filter = "圖片|*.jpg;*.jpeg;*.png;*.webp;*.bmp",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            string dir = Path.Combine(NativeDataDir, "pinned");
            Directory.CreateDirectory(dir);
            string dest = Path.Combine(dir,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(t.Path)))[..16] +
                Path.GetExtension(dlg.FileName));
            File.Copy(dlg.FileName, dest, overwrite: true);
            t.PinnedCover = dest;
            AppSettings.Set("pinned:" + t.Path, dest);
            InvalidateCoverCaches(t);
            bool ok = SaveNativeLibrary();
            _ = EnsureCoverAsync(t);
            if (_current == t)
            {
                _largeCoverTrack = null;
                SyncNowPlayingPanel(animate: false);
            }
            ReportSaveResult(ok, $"已釘選封面：{t.Title}");
        }
        catch (Exception ex) { StatusText.Text = $"釘選封面失敗：{ex.Message}"; }
    }

    private void UnpinCoverFor(Track t)
    {
        if (string.IsNullOrEmpty(t.PinnedCover)
            && string.IsNullOrEmpty(AppSettings.Get("pinned:" + t.Path)))
        {
            StatusText.Text = $"「{t.Title}」未有釘選封面";
            return;
        }
        t.PinnedCover = null;
        AppSettings.Set("pinned:" + t.Path, "");
        InvalidateCoverCaches(t);
        bool ok = SaveNativeLibrary();
        _ = EnsureCoverAsync(t);
        if (_current == t)
        {
            _largeCoverTrack = null;
            SyncNowPlayingPanel(animate: false);
        }
        ReportSaveResult(ok, $"已清除釘選封面：{t.Title}");
    }

    // ---------- 歌詞（真接線 LyricsExtra，中央歌詞資料夾） ----------
    private string LyricsCacheSizeText()
        => LyricsExtra.FormatCacheSize(LyricsExtra.GetCacheStats());

    private void ClearLyricsCache()
    {
        var r = LyricsExtra.ClearOnlineLyricsCache();
        StatusText.Text = $"歌詞快取已清除（{r.DeletedFiles} 首，編輯版保留）";
        if (_current != null) _ = LoadLyricsAsync(_current);
    }

    private string CurrentLyricsRawText()
        => _current == null ? ""
            : _currentLyricsRaw ?? LyricsExtra.TryReadEditedLyrics(_current)
              ?? ReadLyricsText(_current) ?? "";

    private async void EditCurrentLyrics()
    {
        if (_current == null) { StatusText.Text = "未播放歌曲"; return; }
        var track = _current;
        var box = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(14), FontSize = 14,
            Text = CurrentLyricsRawText(),
        };
        var save = new Button { Content = "儲存", Padding = new Thickness(18, 7, 18, 7), Margin = new Thickness(0, 0, 8, 14) };
        var cancel = new Button { Content = "取消", Padding = new Thickness(18, 7, 18, 7), Margin = new Thickness(0, 0, 14, 14) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(save); row.Children.Add(cancel);
        var panel = new DockPanel();
        DockPanel.SetDock(row, Dock.Bottom);
        panel.Children.Add(row); panel.Children.Add(box);
        var win = new Window
        {
            Title = $"編輯歌詞 — {track.Title}", Width = 560, Height = 520,
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel,
        };
        save.Click += (_, _) => win.DialogResult = true;
        cancel.Click += (_, _) => win.DialogResult = false;
        if (win.ShowDialog() != true) return;
        try
        {
            await LyricsExtra.SaveEditedLyricsAsync(track, box.Text);
            StatusText.Text = "歌詞已儲存";
            if (_current == track) _ = LoadLyricsAsync(track);
        }
        catch (Exception ex) { StatusText.Text = $"歌詞儲存失敗：{ex.Message}"; }
    }

    private async void ExportCurrentLyrics()
    {
        if (_current == null) { StatusText.Text = "未播放歌曲"; return; }
        var track = _current;
        string text = CurrentLyricsRawText();
        if (string.IsNullOrWhiteSpace(text)) { StatusText.Text = "目前歌曲冇歌詞可匯出"; return; }
        var dlg = new SaveFileDialog
        {
            Title = "匯出歌詞", Filter = "LRC 歌詞|*.lrc|文字|*.txt",
            FileName = LyricsExtra.SuggestedLrcFileName(track),
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            await LyricsExtra.ExportLrcAsync(track, text, dlg.FileName);
            StatusText.Text = "歌詞已匯出";
        }
        catch (Exception ex) { StatusText.Text = $"歌詞匯出失敗：{ex.Message}"; }
    }

    private async void LoadLyricsManually()
    {
        if (_current == null) { StatusText.Text = "未播放歌曲"; return; }
        var track = _current;
        var dlg = new OpenFileDialog
        {
            Title = "載入歌詞", Filter = "歌詞|*.lrc;*.txt",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            await LyricsExtra.ImportManualLyricsAsync(track, dlg.FileName);
            StatusText.Text = "歌詞已載入";
            if (_current == track) _ = LoadLyricsAsync(track);
        }
        catch (Exception ex) { StatusText.Text = $"歌詞載入失敗：{ex.Message}"; }
    }

    // ---------- 逐首偏移微調 ----------
    private TextBlock? _lyricsOffsetLabel;

    private void RefreshLyricsOffsetLabel()
    {
        if (_lyricsOffsetLabel == null) return;
        _lyricsOffsetLabel.Text = _current == null
            ? "目前歌曲偏移：未播放"
            : $"目前歌曲偏移：{LyricsExtra.GetLyricsOffset(_current) * 1000:+0;-0;0} 毫秒";
    }

    private void AdjustCurrentLyricsOffset(double delta)
    {
        if (_current == null) { StatusText.Text = "未播放歌曲"; return; }
        double v = LyricsExtra.AdjustLyricsOffset(_current, delta);
        RefreshLyricsOffsetLabel();
        _activeLyricIndex = -1;
        UpdateActiveLyric(force: true);
        StatusText.Text = $"歌詞偏移 {v * 1000:+0;-0;0} 毫秒";
    }

    private void ResetCurrentLyricsOffset()
    {
        if (_current == null) { StatusText.Text = "未播放歌曲"; return; }
        LyricsExtra.SaveLyricsOffset(_current, 0);
        RefreshLyricsOffsetLabel();
        _activeLyricIndex = -1;
        UpdateActiveLyric(force: true);
        StatusText.Text = "歌詞偏移已重設";
    }

    // ---------- EQ 預設 ----------
    private void ApplyEqPreset(string name)
    {
        double[] gains = name switch
        {
            "低音" => new double[] { 6, 5, 4, 2, 0, 0, 0, 0, 0, 0 },
            "高音" => new double[] { 0, 0, 0, 0, 0, 0, 1, 3, 5, 6 },
            "人聲" => new double[] { -2, -1, 0, 2, 4, 4, 3, 1, 0, -1 },
            "流行" => new double[] { 3, 2, 0, 1, 3, 3, 1, 0, 2, 3 },
            "搖滾" => new double[] { 5, 3, 1, -1, -1, 1, 3, 4, 5, 5 },
            "古典" => new double[] { 3, 2, 1, 0, 0, 0, 1, 2, 3, 4 },
            _ => new double[10],
        };
        for (int i = 0; i < gains.Length && i < _eqSliders.Count; i++)
            _eqSliders[i].Value = gains[i];
        AppSettings.Set("eqEnabled", "1");
        EqCheck.IsChecked = true;
        _eq?.Update(AudioSettings.EqGains(), true);
        StatusText.Text = $"EQ 預設：{name}";
    }

    // ---------- 外觀（真接 Appearance 引擎） ----------
    // 舊版斷點：ApplyAppearanceSettings 係自家簡化版（window.Background
    // 貼圖，俾 RootGrid 面板遮住；清除唔還原），而且冇人喺啟動時叫佢，
    // Appearance.cs 成套背景層/暗度/模糊/主色引擎冇消費端——揀圖好似
    // 冇反應、重開唔還原、清除唔生效。而家：啟動叫一次（MainWindow
    // 建構子）、設定變更經 watcher 即時叫、清除行返主題底。
    private void PickBackgroundImage()
    {
        var dlg = new OpenFileDialog
        {
            Title = "自訂背景圖片", Filter = "圖片|*.jpg;*.jpeg;*.png;*.webp;*.bmp",
        };
        if (dlg.ShowDialog() != true) return;
        AppSettings.Set("bgMode", "image");
        AppSettings.Set("bgImage", dlg.FileName);
        ApplyAppearanceSettings(); // 揀完即生效，唔等 watcher 去抖
        StatusText.Text = _uiVersion == 2
            ? "自訂背景已儲存（ui_V2 唔顯示，返 ui_V1 先顯示）"
            : Appearance.LastError.Length > 0
                ? Appearance.LastError : "自訂背景已套用";
    }

    private void PickAppIcon()
    {
        var dlg = new OpenFileDialog
        {
            Title = "自訂程式圖標", Filter = "圖標/圖片|*.ico;*.png;*.jpg",
        };
        if (dlg.ShowDialog() != true) return;
        AppSettings.Set("appIcon", dlg.FileName);
        ApplyAppearanceSettings();
    }

    internal void ApplyAppearanceSettings()
    {
        AppearanceSettings settings = Appearance.Reload();
        bool xp = _uiVersion == 2;
        // 先還原主題底先再覆寫：清除自訂背景/主色嗰陣先返得去主題，
        // 唔會留住舊圖/舊色（舊版清除冇反應根源）。ui_V2 再疊 XP 配色。
        Themes.Apply(_theme, save: false);
        if (xp) ApplyXpPalette();
        // ui_V2 唔顯示自訂背景（圖/純色/窗口材質都唔透），保留 XP
        // 原本底色；存低嘅設定唔郁，返 ui_V1 即刻照顯示。主色/圖標
        // 照舊跟設定，淨係背景層改行主題（XP BaseBrush）。
        AppearanceSettings effective = xp
            ? new AppearanceSettings
            {
                Mode = BackgroundMode.Theme,
                BackgroundOpacity = 1,
                Material = WindowMaterial.None,
                AccentColorHex = settings.AccentColorHex,
                AccentFromCover = settings.AccentFromCover,
                CustomIconPath = settings.CustomIconPath,
                Discord = settings.Discord,
            }
            : settings;
        Appearance.ApplyAll(this, RootGrid, _theme, effective);
        bool customBg = !xp &&
            ((settings.Mode == BackgroundMode.Image
                && settings.BackgroundImagePath.Trim().Length > 0
                && File.Exists(settings.BackgroundImagePath.Trim()))
            || (settings.Mode == BackgroundMode.SolidColor
                && Appearance.TryParseColor(
                    settings.BackgroundColorHex, out _)));
        // 磨砂玻璃：面板半透明透出背景（WPF 冇 backdrop-filter，
        // 背景層本身已模糊，效果接近；冇自訂背景嗰陣透出主題底）。
        double scale = Math.Clamp(AppSettings.GetDouble("uiScale", 1.0), 0.8, 1.4);
        FontSize = 14 * scale;
        ApplyAppearanceExtras();
        RefreshPlayerAccent();
        RefreshOverhaulBackground();
        // 磨砂/自訂背景半透明最後套，唔俾 RefreshOverhaulBackground
        // 嘅側欄底色覆寫返（之前磨砂開咗都冇反應根源之一）。
        // ui_V2 連磨砂半透明都唔套，唔好透出自訂背景/整走 XP 樣；
        // 半透明還原嗰步會將側欄/底欄等寫返資源色，最後重套
        // StyleXpChrome 先至係 XP 銀藍漸變原本樣。
        ApplyPanelTranslucency(customBg || (!xp && FrostedGlassEnabled));
        if (xp) StyleXpChrome();
    }

    // 背景層喺 RootGrid 最底，主清單區透明透到；側欄/底欄/歌詞/佇列
    // 係不透明 Side 色，會遮住背景。自訂背景開住嗰陣將呢啲面板轉
    // 半透明（保留主題色調、透出背景），清除即還原資源引用。
    // 設定頁例外：佢疊喺歌單上面，半透明會睇穿後面歌名/封面，
    // 文字同控件全部糊埋一齊。無論磨砂定自訂背景，設定面板同
    // 分類卡永遠用不透明主題底色，磨砂效果只套其他面板。
    private void ApplyPanelTranslucency(bool customBg)
    {
        SettingsPanel.SetResourceReference(
            Border.BackgroundProperty, "BaseBrush");
        foreach (Border card in new[]
        {
            SettingsCatLibrary, SettingsCatPlaylists, SettingsCatPlayback,
            SettingsCatLyrics, SettingsCatAppearance, SettingsCatAudio,
            SettingsCatDiscord, SettingsCatPerformance,
            SettingsCatDiagnostics,
        })
            card.SetResourceReference(
                Border.BackgroundProperty, "SideBrush");

        // 磨砂要明顯：之前 alpha 0xC8（78% 不透明）透出嚟嘅又係
        // 同色主題底，肉眼等於冇開。磨砂用 55% 不透明，透出
        // 漸變光暈/自訂背景；淨自訂背景維持 78% 保文字清晰。
        byte alpha = FrostedGlassEnabled ? (byte)0x8C : (byte)0xC8;
        // 頂欄唔入呢度：ui_V1 係透明漸變（背景透出）、ui_V2 係
        // XP 藍色漸變，磨砂/自訂背景覆寫會整走兩邊原本個樣。
        (Border Panel, string Resource, string Hex)[] panels =
        {
            (SidebarPanel, "SideBrush", _theme.Side),
            (NowPanel, "SideBrush", _theme.Side),
            (QueuePanel, "SideBrush", _theme.Side),
            (BottomBar, "SideBrush", _theme.Side),
        };
        foreach (var (panel, resource, hex) in panels)
        {
            if (!customBg)
            {
                panel.SetResourceReference(Border.BackgroundProperty, resource);
                continue;
            }
            Color c = _uiVersion == 2
                ? Appearance.ParseColor(
                    resource == "SideBrush" ? "#D6DFF7" : "#ECE9D8", Colors.Black)
                : Appearance.ParseColor(hex, Colors.Black);
            var brush = new SolidColorBrush(
                Color.FromArgb(alpha, c.R, c.G, c.B));
            brush.Freeze();
            panel.Background = brush;
        }
    }

    // ---------- 設定變更 watcher ----------
    // 設定頁控件（Batch20）多數淨係 AppSettings.Set，冇回呼；呢度訂閱
    // Changed 即時套用外觀/Discord/CUE，唔使重開/切歌。全部去抖：
    // 打字打 Client ID/顏色、拖暗度滑桿唔好逐字重連/重砌背景層。
    private System.Windows.Threading.DispatcherTimer? _appearanceDebounce;
    private System.Windows.Threading.DispatcherTimer? _discordDebounce;
    private System.Windows.Threading.DispatcherTimer? _cueDebounce;
    private bool _settingsWatcherHooked;

    internal void HookSettingsWatcher()
    {
        if (_settingsWatcherHooked) return;
        _settingsWatcherHooked = true;
        AppSettings.Changed += OnAppSettingChanged;
        // 排序：Batch20 嘅 SortBox handler 先行（破壞性重排 _all，
        // 最近新增靠 Reverse、返預設還原唔到）；呢個後行 handler 用
        // baseline 重排一次蓋過佢，次序先至啱（見 ApplySavedSortMode）。
        SortBox.SelectionChanged += (_, _) =>
        {
            if (!_batch20Ready) return;
            ApplySavedSortMode();
            ApplyFilter();
        };
    }

    private void OnAppSettingChanged(string key)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => OnAppSettingChanged(key));
            return;
        }
        switch (key)
        {
            case "bgImage":
                // 揀圖/清除即同步模式：清除後有純色就用純色，冇就跟主題。
                if (string.IsNullOrWhiteSpace(AppSettings.Get("bgImage")))
                    AppSettings.Set("bgMode",
                        Appearance.TryParseColor(
                            AppSettings.Get("bgColor"), out _)
                            ? "color" : "theme");
                else
                    AppSettings.Set("bgMode", "image");
                Debounce(ref _appearanceDebounce, 200,
                    ApplyAppearanceSettings);
                break;
            case "bgColor":
                // 打緊色碼未完整唔好切模式；打啱先至生效，清空返主題/圖。
                if (Appearance.TryParseColor(AppSettings.Get("bgColor"), out _)
                    && string.IsNullOrWhiteSpace(AppSettings.Get("bgImage")))
                    AppSettings.Set("bgMode", "color");
                else if (string.IsNullOrWhiteSpace(AppSettings.Get("bgColor"))
                    && string.IsNullOrWhiteSpace(AppSettings.Get("bgImage")))
                    AppSettings.Set("bgMode", "theme");
                Debounce(ref _appearanceDebounce, 300,
                    ApplyAppearanceSettings);
                break;
            case "bgMode":
            case "bgDarkness":
            case "bgBlur":
            case "bgFit":
            case "bgOpacity":
            case "accentColor":
            case "appIcon":
            case "uiScale":
            case "animatedBg":
            case "animations":
            case "windowMaterial":
            case "uiFont":
            case "searchCentered":
            case "frostedGlass":
            case "coverRotate":
            case "theme": // 轉主題會覆寫自訂主色，套返一次
                Debounce(ref _appearanceDebounce, 200,
                    ApplyAppearanceSettings);
                break;
            case "playSpeed":
            case "keepPitch":
            case "pitchSemitones":
            case "reverbMix":
            case "preventClipping":
            case "skipSilence":
                ApplyLiveAudioFx();
                break;
            case "keepScreenOn":
                UpdateKeepScreenOn();
                break;
            case "lyricsFontSize":
                ApplyLyricsFontSize();
                break;
            case "autoScanFolders":
                // 啱啱開即刻掃一次，唔使等重開/重新整理。
                if (AppSettings.Get("autoScanFolders") == "1")
                    _ = AutoScanKnownFoldersAsync();
                break;
            case "discordLine1":
            case "discordLine2":
            case "discordLine3":
            case "discordStatusText":
            case "discordHideDetails":
            case "discordShowTime":
            case "discordClientId": // 改 ID 要重連，Discord.cs 處理
            case "discordAssetKey":
            case "discordBadge":
            case "discordAppName":
            case "discordEnabled":
            case "discordShowPaused":
            case "discordUploadCover":
                Debounce(ref _discordDebounce, 600, () => UpdateIntegrations());
                break;
            case "cueEnabled":
            case "cueAutoSplitOld":
            case "cueHideDuplicate":
                Debounce(ref _cueDebounce, 300, () =>
                {
                    bool changed = ApplyCueLibraryTransforms();
                    if (changed) SaveNativeLibrary();
                    if (CueEnabledSetting && CueAutoSplitOldSetting)
                    {
                        _embeddedCueScanStarted = false;
                        StartEmbeddedCueScan();
                    }
                    ApplySavedSortMode();
                    BuildPlaylistNav();
                    ApplyFilter();
                });
                break;
            case "animSpeed":
            case "smoothScroll":
                // 讀取端即時讀設定，呢度唔使做嘢；列明等核查唔好
                // 誤判未接通。平滑捲動熄咗即刻行原生滾輪。
                break;
            case "lyricsFollow":
                // 啱啱開返跟隨即刻置中目前行，唔等下一句。
                if (LyricsFollowSetting && _current != null)
                    UpdateActiveLyric(force: true);
                break;
            case "spectrum":
                // 頻譜喺右面板，開咗但面板收起會以為冇反應，
                // 開嗰陣順手展開右面板俾用戶睇到。
                Debounce(ref _appearanceDebounce, 200,
                    ApplyAppearanceSettings);
                if (AppSettings.Get("spectrum") == "1" && !_lyricsVisible
                    && _uiVersion == 1)
                    SetRightPanel("lyrics");
                break;
            case "cueSkipInstrumental":
                _pendingRandomNext = null; // 下次 PeekNext 用新開關重抽
                break;
        }
    }

    private void Debounce(
        ref System.Windows.Threading.DispatcherTimer? timer,
        int ms, Action action)
    {
        if (timer == null)
        {
            timer = new System.Windows.Threading.DispatcherTimer();
            timer.Tick += DebounceTickWithTag;
        }
        timer.Stop();
        timer.Interval = TimeSpan.FromMilliseconds(ms);
        timer.Tag = action; // 永遠執行最新嗰個 action，唔疊加
        timer.Start();
    }

    private void DebounceTickWithTag(object? sender, EventArgs e)
    {
        if (sender is not System.Windows.Threading.DispatcherTimer timer)
            return;
        timer.Stop();
        (timer.Tag as Action)?.Invoke();
    }

    // ---------- 排序方式（重開套用 + baseline） ----------
    // 根源：InitBatch20 設定 SortBox.SelectedIndex 嗰陣 _batch20Ready
    // 未 true，SelectionChanged handler 直接 return；LoadLibrary 又冇
    // 補叫 ApplySortMode——存咗排序方式、重開永遠唔套用。
    // baseline = 未排序次序（DB/快照/order.txt/加入次序），所有排序
    // 由 baseline 計，唔靠 Reverse 目前次序（切兩次就亂）、返預設
    // 還原到 baseline。
    private List<Track>? _sortBaseline;

    internal void CaptureSortBaseline()
        => _sortBaseline = new List<Track>(_all);

    internal void ApplySavedSortMode()
    {
        int mode = Math.Clamp(
            (int)AppSettings.GetDouble("sortMode", 0), 0, 4);
        if (_all.Count == 0) return;
        // baseline 對唔上現況（新加/移除/CUE 變換）就先同步成員，
        // 次序保留 baseline 原有相對位，新歌排尾。
        if (_sortBaseline == null)
            _sortBaseline = new List<Track>(_all);
        else
        {
            var current = new HashSet<Track>(_all);
            _sortBaseline.RemoveAll(t => !current.Contains(t));
            var inBase = new HashSet<Track>(_sortBaseline);
            _sortBaseline.AddRange(_all.Where(t => !inBase.Contains(t)));
        }
        var rank = new Dictionary<Track, int>();
        for (int i = 0; i < _sortBaseline.Count; i++)
            rank[_sortBaseline[i]] = i;
        List<Track> sorted = mode switch
        {
            1 => _sortBaseline.AsEnumerable().Reverse().ToList(),
            2 => _sortBaseline
                .OrderBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(t => rank[t]).ToList(),
            3 => _sortBaseline
                .OrderBy(t => t.Artist, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(t => t.Album, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(t => rank[t]).ToList(),
            4 => _sortBaseline
                .OrderBy(t => t.Album, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(t => rank[t]).ToList(),
            _ => new List<Track>(_sortBaseline),
        };
        _all.Clear();
        _all.AddRange(sorted);
        _byPath = null;
    }
}
