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
    // 明確清除過釘選封面嘅歌曲路徑（tombstone）：快照 PinnedCover
    // 空分唔到「未釘」定「清除咗」，冇 tombstone 重開 merge 唔清
    // DB 嗰個 pinned_cover，清除咗嘅封面會復活。
    private readonly HashSet<string> _pinnedCoverCleared =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _libraryLoaded; // LoadLibrary 完成先准清空等破壞性動作
    private string _lastSaveError = "";
    // 原生檔暫時性 IO 讀取失敗：唔可以當冇存過，之後 Save
    // 會覆寫真檔。記低，Save 之前重試合併，成功先准寫。
    private bool _nativeLibraryLoadFailed;
    private bool _nativePlaylistsLoadFailed;
    // overlay 損壞（已備份 .bak、合併當冇）：合併畫面唔完整，
    // 呢次唔定格，免將殘缺狀態定格分家。
    private bool _nativeLibraryCorrupt;
    private bool _nativePlaylistsCorrupt;

    // 快照次序用 baseline（自訂次序本體），唔用 _all：排序
    // 方式開住嗰陣 _all 係排序後次序，存入快照重開就洗走
    // 自訂次序。baseline 未有嘅新歌跟 _all 相對位排尾。
    private List<Track> OrderedTracksForSnapshot()
    {
        if (_sortBaseline == null) return new List<Track>(_all);
        var inAll = new HashSet<Track>(_all);
        var result = _sortBaseline.Where(inAll.Contains).ToList();
        var seen = new HashSet<Track>(result);
        result.AddRange(_all.Where(t => !seen.Contains(t)));
        return result;
    }

    private bool WriteJsonAtomic(string path, string json)
    {
        try
        {
            Directory.CreateDirectory(NativeDataDir);
            AtomicFile.WriteAllText(path, json);
            _lastSaveError = "";
            return true;
        }
        catch (Exception ex)
        {
            _lastSaveError = ex.Message;
            return false;
        }
    }

    // 背景存檔（重新整理用）：UI 線程淨定格快照，序列化+寫檔
    // 入定序佇列喺背景做，唔卡介面。每份快照拎序號，同步存檔
    // （用戶即時操作）序號較新，背景舊快照寫之前會核對，唔會
    // 蓋走新狀態；實際寫檔同同步版共用同一把鎖，唔會並發互寫。
    private readonly object _nativeSaveLock = new();
    private long _nativeSaveSeq;
    private long _libraryWrittenSeq;
    private long _playlistsWrittenSeq;
    private System.Threading.Tasks.Task _nativeSaveChain =
        System.Threading.Tasks.Task.CompletedTask;

    private string CaptureNativeLibraryJson() =>
        JsonSerializer.Serialize(new
        {
            tracks = OrderedTracksForSnapshot().Select(t => new
            {
                t.Path, t.Title, t.Artist, t.Album, t.DurationSecs,
                t.CueStartSecs, t.CueEndSecs, t.CoverPath,
                t.PinnedCover, t.SourceStamp,
            }).ToArray(),
            removedPaths = _removedPaths.OrderBy(p => p).ToArray(),
            pinnedCoverCleared =
                _pinnedCoverCleared.OrderBy(p => p).ToArray(),
        });

    private string CaptureNativePlaylistsJson() =>
        JsonSerializer.Serialize(new
        {
            playlists = _playlists.Select(p => new
            {
                p.Id, p.Name, Paths = p.Paths.ToArray(),
            }).ToArray(),
            deletedIds = _deletedPlaylistIds.OrderBy(p => p).ToArray(),
        });

    private bool SaveNativeLibrary()
    {
        if (_libraryMigrated) return SaveFrozenLibrary();
        if (_nativeLibraryLoadFailed)
        {
            MergeNativeLibrary(); // 重試讀+合併，成功先准寫
            if (_nativeLibraryLoadFailed)
            {
                _lastSaveError = "音樂庫存檔讀取失敗，已暫停存檔以免覆寫";
                return false;
            }
        }
        long seq = System.Threading.Interlocked.Increment(
            ref _nativeSaveSeq);
        string json = CaptureNativeLibraryJson();
        lock (_nativeSaveLock)
        {
            if (seq < _libraryWrittenSeq) return true;
            bool ok = WriteJsonAtomic(NativeLibraryPath, json);
            if (ok) _libraryWrittenSeq = Math.Max(_libraryWrittenSeq, seq);
            return ok;
        }
    }

    private bool SaveNativePlaylists()
    {
        if (_libraryMigrated) return SaveFrozenLibrary();
        if (_nativePlaylistsLoadFailed)
        {
            MergeNativeLibrary();
            if (_nativePlaylistsLoadFailed)
            {
                _lastSaveError = "播放清單存檔讀取失敗，已暫停存檔以免覆寫";
                return false;
            }
        }
        long seq = System.Threading.Interlocked.Increment(
            ref _nativeSaveSeq);
        string json = CaptureNativePlaylistsJson();
        lock (_nativeSaveLock)
        {
            if (seq < _playlistsWrittenSeq) return true;
            bool ok = WriteJsonAtomic(NativePlaylistsPath, json);
            if (ok)
                _playlistsWrittenSeq = Math.Max(_playlistsWrittenSeq, seq);
            return ok;
        }
    }

    // 快照喺 UI 線程定格（淨複製字串引用/陣列，千首都係毫秒級），
    // 序列化同寫檔去背景定序佇列；失敗出聲，唔靜默。
    private void QueueNativeSaveInBackground(
        Func<object> captureJson, string path, bool isLibrary)
    {
        if (isLibrary ? _nativeLibraryLoadFailed
                      : _nativePlaylistsLoadFailed)
        {
            // 定格後 loadFailed 即定格檔讀唔到，唔可以 merge
            // overlay 入嚟，更加唔可以覆寫定格檔。
            if (!_libraryMigrated) MergeNativeLibrary();
            if (isLibrary ? _nativeLibraryLoadFailed
                          : _nativePlaylistsLoadFailed)
            {
                StatusText.Text =
                    "存檔讀取失敗，已暫停存檔以免覆寫原檔";
                return;
            }
        }
        long seq = System.Threading.Interlocked.Increment(
            ref _nativeSaveSeq);
        // 定格資料行（唔好背景讀 _all/_playlists，嗰陣可能已變）：
        // captureJson 喺呢度同步行淨係複製引用，序列化留背景。
        object snapshot = captureJson();
        lock (_nativeSaveLock)
        {
            _nativeSaveChain = _nativeSaveChain.ContinueWith(_ =>
            {
                string json = JsonSerializer.Serialize(snapshot);
                bool ok;
                lock (_nativeSaveLock)
                {
                    long written = isLibrary
                        ? _libraryWrittenSeq : _playlistsWrittenSeq;
                    if (seq < written) return; // 已有更新狀態寫咗
                    if (isLibrary ? _nativeLibraryLoadFailed
                                  : _nativePlaylistsLoadFailed)
                    {
                        _lastSaveError =
                            "存檔讀取失敗，已暫停存檔以免覆寫原檔";
                        ok = false;
                    }
                    else
                        ok = WriteJsonAtomic(path, json);
                    if (ok && isLibrary) _libraryWrittenSeq = seq;
                    if (ok && !isLibrary) _playlistsWrittenSeq = seq;
                }
                if (!ok)
                {
                    string error = _lastSaveError;
                    Dispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background,
                        () => StatusText.Text =
                            $"存檔失敗（重新開啟後本次變更將不會保留）：{error}");
                }
            }, System.Threading.Tasks.TaskScheduler.Default);
        }
    }

    private void SaveNativeLibraryInBackground()
    {
        if (_libraryMigrated)
        {
            SaveFrozenLibraryInBackground();
            return;
        }
        QueueNativeSaveInBackground(
            () => new
            {
                tracks = OrderedTracksForSnapshot().Select(t => new
                {
                    t.Path, t.Title, t.Artist, t.Album, t.DurationSecs,
                    t.CueStartSecs, t.CueEndSecs, t.CoverPath,
                    t.PinnedCover, t.SourceStamp,
                }).ToArray(),
                removedPaths = _removedPaths.OrderBy(p => p).ToArray(),
                pinnedCoverCleared =
                    _pinnedCoverCleared.OrderBy(p => p).ToArray(),
            },
            NativeLibraryPath, isLibrary: true);
    }

    private void SaveNativePlaylistsInBackground()
    {
        if (_libraryMigrated)
        {
            SaveFrozenLibraryInBackground();
            return;
        }
        QueueNativeSaveInBackground(
            () => new
            {
                playlists = _playlists.Select(p => new
                {
                    p.Id, p.Name, Paths = p.Paths.ToArray(),
                }).ToArray(),
                deletedIds =
                    _deletedPlaylistIds.OrderBy(p => p).ToArray(),
            },
            NativePlaylistsPath, isLibrary: false);
    }

    // 閂程式前等背景存檔寫完（同讚好 flush 一樣），唔好刷新完
    // 即閂就唔見指紋/變更。
    // 回傳有冇喺限時內寫完；逾時/失敗要出聲（狀態列+記錄），
    // 舊版靜默吞，用戶唔知今次變更可能冇存到。
    internal bool FlushNativeSaves()
    {
        System.Threading.Tasks.Task chain;
        lock (_nativeSaveLock) chain = _nativeSaveChain;
        try
        {
            if (chain.Wait(TimeSpan.FromSeconds(5))) return true;
            CrashLog.Write("FlushNativeSaves 逾時（5 秒），"
                + "背景存檔未寫完就關閉", null);
            return false;
        }
        catch (Exception ex)
        {
            CrashLog.Write("FlushNativeSaves 失敗", ex);
            return false;
        }
    }

    // 存檔失敗要出聲：舊版全吞，用戶以為存咗，重開唔見先知。
    private void ReportSaveResult(bool ok, string okText)
    {
        StatusText.Text = ok ? okText
            : $"存檔失敗（重新開啟後本次變更將不會保留）：{_lastSaveError}";
    }

    // 原生 JSON 損壞處理：解析/型別驗證全有或全無——先成份驗證，
    // 有一處型別唔啱就成份唔合併（舊版合併到一半拋例外，殘缺
    // 狀態之後俾 Save 覆寫原檔，救唔返），同時備份 .bak-<時間>
    // 保留殘檔俾用戶/診斷救，之後 Save 覆寫都唔會唔見。
    private static void BackupCorruptJson(string path)
    {
        try
        {
            string backup = path + ".bak-"
                + DateTime.Now.ToString("yyyyMMdd-HHmmss",
                    System.Globalization.CultureInfo.InvariantCulture);
            if (!File.Exists(backup)) File.Copy(path, backup);
        }
        catch { /* 備份唔到都照用 DB 底，唔阻開程式 */ }
    }

    private static void RequireJsonKind(JsonElement el,
        params JsonValueKind[] kinds)
    {
        if (!kinds.Contains(el.ValueKind))
            throw new JsonException($"JSON 型別不符：{el.ValueKind}");
    }

    private static void ValidateStringArray(JsonElement el)
    {
        RequireJsonKind(el, JsonValueKind.Array);
        foreach (var item in el.EnumerateArray())
            RequireJsonKind(item, JsonValueKind.String, JsonValueKind.Null);
    }

    private static void ValidateNativeLibraryJson(JsonElement root)
    {
        RequireJsonKind(root, JsonValueKind.Array, JsonValueKind.Object);
        JsonElement tracks = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("removedPaths", out var rem))
                ValidateStringArray(rem);
            if (root.TryGetProperty("pinnedCoverCleared", out var pcc))
                ValidateStringArray(pcc);
            if (!root.TryGetProperty("tracks", out tracks)) return;
        }
        RequireJsonKind(tracks, JsonValueKind.Array);
        foreach (var el in tracks.EnumerateArray())
        {
            RequireJsonKind(el, JsonValueKind.Object);
            foreach (string n in new[]
                     { "Path", "Title", "Artist", "Album",
                       "CoverPath", "PinnedCover", "SourceStamp" })
                if (el.TryGetProperty(n, out var v))
                    RequireJsonKind(v, JsonValueKind.String,
                        JsonValueKind.Null);
            foreach (string n in new[]
                     { "DurationSecs", "CueStartSecs", "CueEndSecs" })
                if (el.TryGetProperty(n, out var v))
                    RequireJsonKind(v, JsonValueKind.Number,
                        JsonValueKind.Null);
        }
    }

    private static void ValidateNativePlaylistsJson(JsonElement root)
    {
        RequireJsonKind(root, JsonValueKind.Array, JsonValueKind.Object);
        JsonElement lists = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("deletedIds", out var del))
                ValidateStringArray(del);
            if (!root.TryGetProperty("playlists", out lists)) return;
        }
        RequireJsonKind(lists, JsonValueKind.Array);
        foreach (var el in lists.EnumerateArray())
        {
            RequireJsonKind(el, JsonValueKind.Object);
            foreach (string n in new[] { "Id", "Name" })
                if (el.TryGetProperty(n, out var v))
                    RequireJsonKind(v, JsonValueKind.String,
                        JsonValueKind.Null);
            if (el.TryGetProperty("Paths", out var paths))
                ValidateStringArray(paths);
        }
    }

    // 讀原生 JSON：暫時性 IO 失敗重試，仲唔得拋出俾呼叫方
    // 標記 loadFailed 擋 Save，唔好當損壞備份完就覆寫。
    private static string ReadNativeJsonWithRetry(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return File.ReadAllText(path); }
            catch (Exception ex) when ((ex is IOException
                    or UnauthorizedAccessException) && attempt < 2)
            {
                System.Threading.Thread.Sleep(50);
            }
        }
    }

    // DB 底 + 原生 overlay 合併。呼叫前 _all/_playlists 要已經係 DB 內容
    // （冇 DB 就空）。舊格式（純陣列）照讀，新格式（物件+tombstone）都讀。
    internal void MergeNativeLibrary()
    {
        try
        {
            _nativeLibraryLoadFailed = false;
            if (File.Exists(NativeLibraryPath))
            {
                using var doc = JsonDocument.Parse(
                    ReadNativeJsonWithRetry(NativeLibraryPath));
                JsonElement root = doc.RootElement;
                ValidateNativeLibraryJson(root); // 唔啱成份唔合併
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
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("pinnedCoverCleared", out var pcc)
                    && pcc.ValueKind == JsonValueKind.Array)
                    foreach (var el in pcc.EnumerateArray())
                        if (el.GetString() is { Length: > 0 } cp)
                            _pinnedCoverCleared.Add(cp);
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
                            // 釘完重開就唔見（舊版成首跳過）。明確清除
                            // 過（tombstone）就要清走 DB 嗰個，唔好復活；
                            // 快照空但冇 tombstone = 未釘，保留 DB 嗰個。
                            if (byPath.TryGetValue(path, out var existing))
                            {
                                if (_pinnedCoverCleared.Contains(path))
                                    existing.PinnedCover = null;
                                else if (S("PinnedCover") is { Length: > 0 } pinned)
                                    existing.PinnedCover = pinned;
                                if (S("SourceStamp") is { Length: > 0 } stamp)
                                    existing.SourceStamp = stamp;
                            }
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
                            SourceStamp = S("SourceStamp") is { Length: > 0 } ss ? ss : null,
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
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException)
        {
            // 暫時性 IO 失敗唔係損壞：唔備份、唔俾 Save 覆寫，
            // 等下次 Save 前重試合併成功先解除。
            _nativeLibraryLoadFailed = true;
        }
        catch
        {
            // 原生檔壞就用 DB 底，唔好成個音樂庫開唔到；殘檔備份
            // .bak，之後 Save 覆寫原檔都仲救得返。
            _nativeLibraryLoadFailed = false;
            _nativeLibraryCorrupt = true;
            BackupCorruptJson(NativeLibraryPath);
        }
        try
        {
            _nativePlaylistsLoadFailed = false;
            if (File.Exists(NativePlaylistsPath))
            {
                using var doc = JsonDocument.Parse(
                    ReadNativeJsonWithRetry(NativePlaylistsPath));
                JsonElement root = doc.RootElement;
                ValidateNativePlaylistsJson(root); // 唔啱成份唔合併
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
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException)
        {
            _nativePlaylistsLoadFailed = true;
        }
        catch
        {
            // 同上：壞檔唔阻開程式，殘檔備份 .bak 先俾 Save 覆寫
            _nativePlaylistsLoadFailed = false;
            _nativePlaylistsCorrupt = true;
            BackupCorruptJson(NativePlaylistsPath);
        }
        _byPath = null;
        // tombstone 套用埋快照冇行嘅歌（例如 DB 之後先出現嗰啲），
        // 同埋唔好俾下面舊設定後備將清除咗嘅釘選讀返出嚟。
        if (_pinnedCoverCleared.Count > 0)
            foreach (var t in _all)
                if (_pinnedCoverCleared.Contains(t.Path))
                    t.PinnedCover = null;
        // 舊版釘選淨存設定 "pinned:<path>" 冇人讀：補讀返做後備，
        // 之前釘過嘅封面唔使重新釘。
        foreach (var t in _all)
        {
            if (!string.IsNullOrEmpty(t.PinnedCover)) continue;
            if (_pinnedCoverCleared.Contains(t.Path)) continue;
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
        // 路徑先喺 UI 線程定格（呼叫端可能俾 lazy enumerable），
        // 之後枚舉+掃描成段去背景：大資料夾同步 EnumerateFiles
        // 會凍結介面，無權限子資料夾拋例外仲會冧成個加入流程。
        var pathList = paths.ToList();
        var known = new HashSet<string>(_all.Select(t => t.Path),
            StringComparer.OrdinalIgnoreCase);
        var removed = new HashSet<string>(_removedPaths,
            StringComparer.OrdinalIgnoreCase);
        bool cueEnabled = CueEnabledSetting;
        var (scannedAll, skippedRoots) =
            await System.Threading.Tasks.Task.Run(() =>
        {
            var files = new List<string>();
            int skipped = 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                // 唔跟 reparse point（junction/symlink）：避免掃入
                // 循環連結無限遞迴同重複掃同一批歌；Hidden/System
                // 跟 EnumerateFiles 預設照跳過。
                AttributesToSkip = FileAttributes.Hidden
                    | FileAttributes.System | FileAttributes.ReparsePoint,
            };
            foreach (string p in pathList)
            {
                try
                {
                    if (Directory.Exists(p))
                        files.AddRange(Directory.EnumerateFiles(p, "*", options)
                            .Where(f => AudioExts.Contains(
                                Path.GetExtension(f).ToLowerInvariant())));
                    // 明確俾嘅 .cue 檔都要收（舊版俾 AudioExts 濾走，拖 .cue 冇反應）；
                    // 資料夾掃描唔收 .cue，音訊檔本身會經 cue 索引拆分，免重複。
                    else if (File.Exists(p) && (AudioExts.Contains(
                                 Path.GetExtension(p).ToLowerInvariant())
                             || LibraryMgmt.IsCuePath(p)))
                        files.Add(p);
                }
                catch { skipped++; } // 單一根路徑讀唔到唔好冧成批
            }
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
            return (list, skipped);
        });
        // 逐首去重：舊版淨係查整檔路徑，庫入面得 #cue: 分曲嗰陣整檔唔喺
        // known，再加同一張碟就成組分曲重複入庫。掃描結果逐路徑對照。
        // 掃描期間另一批加入（自動掃描+拖放重疊）可能已入咗
        // 同一首：known 係 await 前定格，插入前要對返目前 _all
        // 再去重，唔好重複入庫。
        foreach (var t in _all) known.Add(t.Path);
        var added = new List<Track>();
        foreach (Track t in scannedAll)
        {
            if (!known.Add(t.Path)) continue;
            if (respectRemoved && _removedPaths.Contains(t.Path)) continue;
            added.Add(t);
        }
        if (added.Count == 0)
        {
            // respectRemoved = 背景自動掃描（開程式/重新整理）：
            // 冇新歌唔出聲，唔好蓋住首數/搬移提示；重新整理
            // 之後有自己嘅結果訊息。用戶親手加入照舊即時回饋。
            if (!respectRemoved)
                StatusText.Text = skippedRoots > 0
                    ? "沒有新歌曲加入（部分資料夾無法讀取，已略過）"
                    : "沒有新歌曲加入（已在音樂庫中或已移除）";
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
        {
            // baseline 係自訂次序本體：新歌要插入 baseline 同一
            // 位置，唔可以一律排尾，否則 ApplySavedSortMode
            // 一還原就蓋走插入位置（拖入揀位冇反應根源）。
            var fresh = added.Where(t => !_sortBaseline.Contains(t))
                .ToList();
            _sortBaseline.InsertRange(
                Math.Clamp(insertAt, 0, _sortBaseline.Count), fresh);
        }
        _byPath = null;
        // 重新整理自動掃描（respectRemoved）存檔去背景唔卡介面，
        // 失敗會由背景存檔出聲；用戶明確加入就同步存即時報結果。
        bool ok = true;
        if (respectRemoved) SaveNativeLibraryInBackground();
        else ok = SaveNativeLibrary();
        BuildPlaylistNav();
        ApplySavedSortMode(); // 排序方式開住嗰陣新歌即刻入啱位，唔等重開
        ApplyFilter();
        ReportSaveResult(ok, $"已加入 {added.Count} 首歌曲"
            + (skippedRoots > 0 ? "（部分資料夾無法讀取，已略過）" : ""));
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

    private bool _refreshingLibrary;
    private bool _refreshRerun;
    private int _refreshRerunCount;

    private async System.Threading.Tasks.Task RefreshLibraryAsync()
    {
        if (_refreshingLibrary) return;
        _refreshingLibrary = true;
        try
        {
            // 成個刷新後台行：撳掣即刻出狀態、讓路俾介面畫一幀，
            // 掃描/重讀/存檔/清 RAM 全部背景，淨套用結果返 UI。
            StatusText.Text = "重新整理中…";
            await System.Windows.Threading.Dispatcher.Yield(
                System.Windows.Threading.DispatcherPriority.Background);
            // 自動掃描開關（預設關）開咗先掃已知資料夾；舊版無條件掃，
            // 關閉狀態下重新整理都會自動加新歌，違反舊版預設行為。
            await AutoScanKnownFoldersAsync();
            // 重新整理要重讀標籤：舊版淨係套 CUE 變換+重篩，改咗
            // 標籤/封面/時長永遠唔更新。逐檔重掃喺背景做（千首唔凍
            // UI），用戶欄位（釘選封面/已存歌詞/偏移）由
            // LibraryMgmt.Refresh 保留，CUE 拆/收引用一齊 remap。
            var data = new LibraryData
            {
                Tracks = _all.Select(t => new LibTrack
                {
                    Path = t.Path, Title = t.Title, Artist = t.Artist,
                    Album = t.Album, DurationSecs = t.DurationSecs,
                    CueStartSecs = t.CueStartSecs, CueEndSecs = t.CueEndSecs,
                    CueTrackNo = LibraryMgmt.CueTrackNoOf(t.Path),
                    CoverPath = t.CoverPath, PinnedCover = t.PinnedCover,
                    LyricsText = t.LyricsText, LyricsOffset = t.LyricsOffset,
                    SourceStamp = t.SourceStamp,
                    IsMissing = t.IsMissing,
                }).ToList(),
                Playlists = _playlists.Select(pl => new LibPlaylist
                {
                    Id = pl.Id, Name = pl.Name,
                    Paths = new List<string>(pl.Paths),
                }).ToList(),
                LikedPaths = new List<string>(_likedOrder),
            };
            // 刷新期間用戶編輯偵測：快照定格嗰陣記低庫狀態，
            // 背景掃完套用之前對返，變咗就唔好用舊快照覆寫
            // 期間嘅加入/移除/改名/讚好/釘選/重排，改為重跑
            // 一次用新狀態刷新（最多重跑兩次，仲變就保留編輯
            // 唔套用，俾用戶再撳重新整理）。
            var snapPaths = _all.Select(t => t.Path).ToList();
            var snapPinned = _all
                .Select(t => t.Path + "\n" + (t.PinnedCover ?? ""))
                .ToList();
            var snapPlaylists = _playlists
                .Select(pl => (pl.Id, pl.Name,
                    Paths: new List<string>(pl.Paths))).ToList();
            var snapLiked = new List<string>(_likedOrder);
            var snapRemoved = new HashSet<string>(_removedPaths,
                StringComparer.OrdinalIgnoreCase);
            bool LibraryEditedDuringRefresh() =>
                !_all.Select(t => t.Path).SequenceEqual(snapPaths)
                || !_all.Select(t => t.Path + "\n"
                        + (t.PinnedCover ?? ""))
                    .SequenceEqual(snapPinned)
                || !_likedOrder.SequenceEqual(snapLiked)
                || !_removedPaths.SetEquals(snapRemoved)
                || _playlists.Count != snapPlaylists.Count
                || _playlists.Zip(snapPlaylists).Any(pair =>
                    pair.First.Id != pair.Second.Id
                    || pair.First.Name != pair.Second.Name
                    || !pair.First.Paths.SequenceEqual(pair.Second.Paths));
            var removed = new HashSet<string>(_removedPaths,
                StringComparer.OrdinalIgnoreCase);
            bool cueEnabled = CueEnabledSetting;
            bool cueAutoSplit = CueAutoSplitOldSetting;
            var result = await System.Threading.Tasks.Task.Run(() =>
                LibraryMgmt.Refresh(data, new ScanOptions
                {
                    CueEnabled = cueEnabled,
                    CueAutoSplitOld = cueAutoSplit,
                    SaveStore = false,
                    Progress = (done, total, _) =>
                    {
                        if (done % 100 == 0 || done == total)
                            Dispatcher.BeginInvoke(
                                System.Windows.Threading.DispatcherPriority.Background,
                                () => StatusText.Text =
                                    $"重新整理中… {done}/{total}");
                    },
                }));
            await System.Windows.Threading.Dispatcher.Yield(
                System.Windows.Threading.DispatcherPriority.Background);
            if (LibraryEditedDuringRefresh())
            {
                if (_refreshRerunCount < 2)
                {
                    _refreshRerunCount++;
                    _refreshRerun = true;
                    StatusText.Text =
                        "重新整理期間音樂庫有變更，正在重新整理…";
                }
                else
                {
                    _refreshRerunCount = 0;
                    StatusText.Text =
                        "重新整理期間音樂庫有變更，已保留變更，請再按重新整理";
                }
                return;
            }
            _refreshRerunCount = 0;
            // 套返 UI 狀態：資料未變嘅歌重用舊 Track 物件（連封面
            // 縮圖/選取/歷史引用一齊保留），唔好每次刷新成庫換新
            // 物件——舊物件俾歷史/選取/封面分組留住、負快取俾清走
            // 重掃，係刷新後 RAM 漲嘅另一半根源。
            var oldByPath = new Dictionary<string, Track>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var t in _all) oldByPath.TryAdd(t.Path, t);
            var fresh = data.Tracks
                .Where(t => !removed.Contains(t.Path))
                .Select(t =>
                {
                    if (oldByPath.TryGetValue(t.Path, out var old)
                        && old.Title == t.Title
                        && old.Artist == t.Artist
                        && old.Album == t.Album
                        && old.DurationSecs == t.DurationSecs
                        && old.CueStartSecs == t.CueStartSecs
                        && old.CueEndSecs == t.CueEndSecs
                        && old.CoverPath == t.CoverPath
                        && old.PinnedCover == t.PinnedCover
                        && old.LyricsText == t.LyricsText
                        && old.LyricsOffset == t.LyricsOffset
                        // IsMissing 已由背景 Refresh 逐檔核對，
                        // 唔好喺 UI 線程再逐首 File.Exists 卡介面。
                        && old.IsMissing == t.IsMissing)
                    {
                        old.SourceStamp = t.SourceStamp;
                        return old;
                    }
                    var track = t.ToTrack();
                    if (old != null)
                    {
                        track.CoverThumb = old.CoverThumb;
                        track.IsLiked = old.IsLiked;
                    }
                    return track;
                }).ToList();
            var newPlaylists = data.Playlists
                .Select(pl => (pl.Id, pl.Name,
                    Paths: pl.Paths
                        .Where(p => !removed.Contains(p)).ToList()))
                .ToList();
            var newLiked = data.LikedPaths
                .Where(p => !removed.Contains(p)).ToList();
            bool unchanged = fresh.Count == _all.Count
                && fresh.SequenceEqual(_all)
                && newLiked.SequenceEqual(_likedOrder)
                && newPlaylists.Count == _playlists.Count
                && newPlaylists.Zip(_playlists).All(pair =>
                    pair.First.Id == pair.Second.Id
                    && pair.First.Name == pair.Second.Name
                    && pair.First.Paths.SequenceEqual(pair.Second.Paths));
            if (unchanged)
            {
                // 全庫未變：淨存指紋（首次刷新建立），唔重建清單/
                // 專輯區塊/封面分組，RAM 唔郁。存檔去背景。
                SaveNativeLibraryInBackground();
            }
            else
            {
                var freshByPath = new Dictionary<string, Track>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (var t in fresh) freshByPath.TryAdd(t.Path, t);
                string? currentPath = _current?.Path;
                string? currentReal = _current?.RealPath;
                _all.Clear();
                _all.AddRange(fresh);
                _sortBaseline = new List<Track>(_all);
                _byPath = null;
                _playlists.Clear();
                _playlists.AddRange(newPlaylists);
                _likedOrder = newLiked;
                var likedSet = new HashSet<string>(_likedOrder,
                    StringComparer.OrdinalIgnoreCase);
                foreach (var t in _all)
                    t.IsLiked = likedSet.Contains(t.Path);
                _likedAdded.Clear();
                foreach (string pth in _likedOrder) _likedAdded.Add(pth);
                _likedRemoved.RemoveWhere(pth => likedSet.Contains(pth));
                if (_current != null)
                {
                    _current = currentPath != null
                            && freshByPath.TryGetValue(currentPath,
                                out var cur)
                        ? cur
                        : _all.FirstOrDefault(t => t.RealPath.Equals(
                            currentReal,
                            StringComparison.OrdinalIgnoreCase))
                          ?? _current;
                    _current.IsCurrent = true;
                }
                // 全部持有舊 Track 嘅清單一齊 remap，唔好留住舊
                // 物件（歷史上限 500 首，唔 remap 即成批舊 Track
                // 連封面引用長駐）。
                List<Track> RemapTracks(List<Track> list) => list
                    .Select(t => freshByPath.TryGetValue(t.Path,
                        out var q) ? q : null)
                    .Where(t => t != null).Cast<Track>().ToList();
                _queue = RemapTracks(_queue);
                // 已洗好 playlist remap 要保住位置同輪次邊界：
                // 刪走嘅歌令位置移位，全部循環下一首會跳/重播。
                NormalizeShuffleRounds();
                var shuffleSegOfPos = new List<int>(_shuffleQueue.Count);
                for (int seg = 0; seg < _shuffleRoundLens.Count; seg++)
                    for (int i = 0; i < _shuffleRoundLens[seg]; i++)
                        shuffleSegOfPos.Add(seg);
                var shuffleNewLens =
                    _shuffleRoundLens.Select(_ => 0).ToList();
                int shuffleKeptBeforePos = 0;
                bool shuffleCurrentKept = false;
                for (int i = 0; i < _shuffleQueue.Count; i++)
                {
                    if (!freshByPath.ContainsKey(_shuffleQueue[i].Path))
                        continue;
                    if (i < _shufflePos) shuffleKeptBeforePos++;
                    if (i == _shufflePos) shuffleCurrentKept = true;
                    if (i < shuffleSegOfPos.Count)
                        shuffleNewLens[shuffleSegOfPos[i]]++;
                }
                _shuffleQueue = RemapTracks(_shuffleQueue);
                _shuffleBase = RemapTracks(_shuffleBase);
                _shuffleRoundLens =
                    shuffleNewLens.Where(n => n > 0).ToList();
                _shufflePos = shuffleCurrentKept
                    ? shuffleKeptBeforePos
                    : shuffleKeptBeforePos - 1;
                if (_shufflePos >= _shuffleQueue.Count)
                    _shufflePos = _shuffleQueue.Count - 1;
                UpdateShuffleRoundIdxFromPos();
                var manualShuffle =
                    RemapTracks(_manualShuffleTracks.ToList());
                _manualShuffleTracks.Clear();
                _manualShuffleTracks.UnionWith(manualShuffle);
                var manual = RemapTracks(_manualQueue);
                _manualQueue.Clear();
                _manualQueue.AddRange(manual);
                // 成份即時隨機清單 remap 去新物件，唔好 refresh
                // 一次就無端端重抽成份；唔見咗嘅歌剔走，尾巴
                // 之後 EnsureInstantUpcoming 逐首抽補返。
                _instantUpcoming = RemapTracks(_instantUpcoming);
                if (_instantUpcomingFor != null)
                    _instantUpcomingFor = freshByPath.TryGetValue(
                        _instantUpcomingFor.Path, out var rf)
                        ? rf : null;
                int removedBeforePos = 0;
                for (int i = 0; i < _history.Count; i++)
                {
                    if (freshByPath.TryGetValue(_history[i].Path,
                            out var h))
                        _history[i] = h;
                    else
                    {
                        if (i <= _historyPos) removedBeforePos++;
                        _history[i] = null!;
                    }
                }
                _history.RemoveAll(t => t == null);
                _historyPos = Math.Clamp(
                    _historyPos - removedBeforePos,
                    _history.Count == 0 ? -1 : 0, _history.Count - 1);
                if (_selectionAnchor != null)
                    _selectionAnchor = freshByPath.TryGetValue(
                        _selectionAnchor.Path, out var anchor)
                        ? anchor : null;
                if (_selectionAnchorEnd != null)
                    _selectionAnchorEnd = freshByPath.TryGetValue(
                        _selectionAnchorEnd.Path, out var anchorEnd)
                        ? anchorEnd : null;
                if (_contextTrack != null)
                    _contextTrack = freshByPath.TryGetValue(
                        _contextTrack.Path, out var ctx) ? ctx : null;
                if (_largeCoverTrack != null)
                    _largeCoverTrack = freshByPath.TryGetValue(
                        _largeCoverTrack.Path, out var large)
                        ? large : null;
                if (_navOrder != null)
                    _navOrder = _navOrder
                        .Where(pth => freshByPath.ContainsKey(pth))
                        .ToList();
                SaveNativeLibraryInBackground();
                SaveNativePlaylistsInBackground();
                SaveLikedFiles(); // 本身已係背景定序寫
                ApplySavedSortMode();
                BuildPlaylistNav();
                ApplyFilter();
            }
            StatusText.Text = result.UpdatedCount > 0
                    || result.AddedCount > 0 || result.RemovedCount > 0
                ? $"音樂庫已重新整理（更新 {result.UpdatedCount} 首）"
                : "音樂庫已重新整理";
            // 批量重讀（首次/有變更）產生嘅短命大陣列令 heap 漲完
            // 唔還；刷新完成後背景還返俾 OS，唔等最小化。
            ScheduleMemoryTrimAfterRefresh();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"重新整理失敗：{ex.Message}";
        }
        finally
        {
            _refreshingLibrary = false;
            if (_refreshRerun)
            {
                _refreshRerun = false;
                _ = RefreshLibraryAsync();
            }
        }
    }

    // 清單/讚好引用重映射（CUE 拆/收用）：舊路徑 -> 新路徑清單，
    // 原位展開、去重保留第一次出現；讚好增刪集合一齊跟，
    // 唔係重開又變返幽靈引用。冇變動唔存檔。
    private void RemapPlaylistLikedReferences(
        Dictionary<string, List<string>> remap)
    {
        if (remap.Count == 0) return;
        List<string>? Remapped(List<string> paths)
        {
            bool changed = false;
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                if (remap.TryGetValue(path, out var targets))
                {
                    changed = true;
                    foreach (string target in targets)
                        if (seen.Add(target)) result.Add(target);
                }
                else
                {
                    seen.Add(path);
                    result.Add(path);
                }
            }
            return changed ? result : null;
        }
        bool playlistsChanged = false;
        for (int i = 0; i < _playlists.Count; i++)
        {
            var mapped = Remapped(_playlists[i].Paths);
            if (mapped == null) continue;
            _playlists[i] = (_playlists[i].Id, _playlists[i].Name, mapped);
            playlistsChanged = true;
        }
        if (playlistsChanged) SaveNativePlaylists();
        var liked = Remapped(_likedOrder);
        bool likedChanged = liked != null;
        if (liked != null) _likedOrder = liked;
        foreach (var (oldPath, targets) in remap)
        {
            if (_likedAdded.Remove(oldPath))
            {
                foreach (string t in targets) _likedAdded.Add(t);
                likedChanged = true;
            }
            if (_likedRemoved.Remove(oldPath))
            {
                foreach (string t in targets) _likedRemoved.Add(t);
                likedChanged = true;
            }
        }
        if (likedChanged) SaveLikedFiles();
        if (_navOrder != null)
        {
            var nav = Remapped(_navOrder);
            if (nav != null) _navOrder = nav;
        }
    }

    // 移除/清空後同步清走清單/讚好幽靈引用：舊版淨移除 _all，
    // 側欄首數（Paths.Count）同開入去見到嘅首數唔一致。
    private void RemoveGhostReferences(IReadOnlyCollection<string> paths)
    {
        if (paths.Count == 0) return;
        var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        bool playlistsChanged = false;
        for (int i = 0; i < _playlists.Count; i++)
        {
            var kept = _playlists[i].Paths
                .Where(p => !set.Contains(p)).ToList();
            if (kept.Count == _playlists[i].Paths.Count) continue;
            _playlists[i] = (_playlists[i].Id, _playlists[i].Name, kept);
            playlistsChanged = true;
        }
        if (playlistsChanged) SaveNativePlaylists();
        int likedBefore = _likedOrder.Count;
        _likedOrder.RemoveAll(p => set.Contains(p));
        bool likedChanged = _likedOrder.Count != likedBefore;
        foreach (string path in paths)
        {
            if (_likedAdded.Remove(path)) likedChanged = true;
            // 記低移除過讚好，DB 舊清單重開唔好讀返出嚟
            if (_likedRemoved.Add(path)) likedChanged = true;
        }
        if (likedChanged) SaveLikedFiles();
        _navOrder?.RemoveAll(p => set.Contains(p));
    }

    private void ClearLibraryWithConfirm()
    {
        if (!_libraryLoaded)
        {
            StatusText.Text = "音樂庫載入中，請稍候再清空";
            return;
        }
        ShowConfirmDialog("清空音樂庫",
            "確定清空音樂庫？歌曲檔案不會被刪除。", "清空",
            ClearLibraryConfirmed);
    }

    private void ClearLibraryConfirmed()
    {
        // 全部入 tombstone：淨係清 _all 重開會俾 DB 讀返晒入嚟（舊版 bug）。
        foreach (Track t in _all) _removedPaths.Add(t.Path);
        // 清單/讚好引用一齊清（清單本身保留變空），首數先一致
        RemoveGhostReferences(_all.Select(t => t.Path).ToList());
        for (int i = 0; i < _playlists.Count; i++)
            if (_playlists[i].Paths.Count > 0)
                _playlists[i] = (_playlists[i].Id, _playlists[i].Name,
                    new List<string>());
        SaveNativePlaylists();
        _likedOrder.Clear();
        _likedAdded.Clear();
        SaveLikedFiles();
        var cleared = new HashSet<Track>(_all);
        _all.Clear(); _sortBaseline?.Clear(); _byPath = null;
        _queue = new List<Track>();
        ClearShuffleQueue();
        _manualQueue.Clear();
        // 同移除單首一樣清 stale 引用，唔好清空後上一首/
        // 右鍵/Shift 仲對住已清走嘅歌。
        _history.Clear(); _historyPos = -1;
        _navOrder?.Clear();
        _contextTrack = null;
        _contextAlbumTracks = null;
        SetSelectionAnchor(null);
        _deferredTrackCovers.Clear();
        PruneSplitAlbumScan(cleared);
        InvalidateGaplessPreload();
        SaveCustomOrder(); // 空庫刪走 order.txt，唔好之後復活舊次序
        bool ok = SaveNativeLibrary();
        BuildPlaylistNav();
        BuildSidebarAlbums();
        ApplyFilter();
        RefreshQueuePanel();
        ReportSaveResult(ok, "音樂庫已清空");
    }

    private void RemoveTrackFromLibrary(Track t)
        => RemoveTracksFromLibrary(new List<Track> { t });

    // 批次移除：舊版逐首行完整流程——每首存一次音樂庫 JSON、
    // 重建導覽、重篩清單，移除幾百首即凍結幾百次。而家成批
    // 清走（包括手動佇列，唔好之後播返已移除嘅歌），存檔/
    // 重建/重篩各一次。
    private void RemoveTracksFromLibrary(List<Track> tracks)
    {
        if (tracks.Count == 0) return;
        // 目標去重（同一首經選取+右鍵目標重複入嚟唔好計兩次）；
        // 認物件本身唔認歌名：兩首同名唔同檔係兩首唔同歌，
        // 刪其中一首唔可以掂另一首任何引用。
        tracks = tracks.Distinct().ToList();
        var set = new HashSet<Track>(tracks);
        var pathSet = new HashSet<string>(
            tracks.Select(t => t.Path),
            StringComparer.OrdinalIgnoreCase);
        _all.RemoveAll(set.Contains);
        _sortBaseline?.RemoveAll(set.Contains);
        _queue.RemoveAll(set.Contains);
        // 移除播緊嗰首保留 playlist 目前位置嗰個出現，全部
        // 循環下一首照沿原本 playlist 行；其他出現同 base
        // 成員剔走，即時隨機之後唔再抽到已移除嗰首。
        FilterShuffleQueue(
            (x, pos) => !set.Contains(x) || pos == _shufflePos);
        _shuffleBase.RemoveAll(set.Contains);
        foreach (Track t in tracks) _manualShuffleTracks.Remove(t);
        _manualQueue.RemoveAll(set.Contains);
        // 即時隨機清單入面俾人刪走嘅出現全部剔走，尾巴之後
        // 逐首抽補返，唔好留 stale 引用播返已移除嗰首。
        _instantUpcoming.RemoveAll(set.Contains);
        // 播放歷史、導覽次序、右鍵目標、選取錨點、延遲封面、
        // 拆單曲掃描入面嘅已移除引用一齊清：留低 stale 引用，
        // 之後上一首/Shift 選取/右鍵選單/背景掃描會對住已刪
        // 嗰首操作，同名另一首仲喺度嗰陣最易認錯同出事。
        int removedBeforeHistoryPos = 0;
        for (int i = 0; i < _history.Count; i++)
            if (set.Contains(_history[i]) && i < _historyPos)
                removedBeforeHistoryPos++;
        _history.RemoveAll(set.Contains);
        _historyPos = _history.Count == 0 || _historyPos < 0
            ? -1
            : Math.Clamp(_historyPos - removedBeforeHistoryPos,
                0, _history.Count - 1);
        _navOrder?.RemoveAll(pathSet.Contains);
        if (_contextTrack != null && set.Contains(_contextTrack))
            _contextTrack = null;
        _contextAlbumTracks?.RemoveAll(set.Contains);
        if (_contextAlbumTracks is { Count: 0 })
            _contextAlbumTracks = null;
        if (_selectionAnchor != null
            && set.Contains(_selectionAnchor))
            SetSelectionAnchor(null);
        else if (_selectionAnchorEnd != null
            && set.Contains(_selectionAnchorEnd))
            _selectionAnchorEnd = _selectionAnchor;
        _deferredTrackCovers.RemoveWhere(set.Contains);
        PruneSplitAlbumScan(set);
        foreach (Track t in tracks)
            _removedPaths.Add(t.Path); // tombstone，重開唔復活
        RemoveGhostReferences(tracks.Select(t => t.Path).ToList());
        _byPath = null;
        // 下一首可能就係已移除嗰首：預載 deck 失效，唔好播返。
        InvalidateGaplessPreload();
        SaveCustomOrder(); // order.txt 同步移除，唔留幽靈次序
        bool ok = SaveNativeLibrary();
        BuildPlaylistNav();
        // 側欄專輯區塊之前唔跟住重建，刪咗嗰首仲留喺側欄
        // 區塊入面，撳落去/封面載入都對住 stale 區塊。
        BuildSidebarAlbums();
        ApplyFilter();
        RefreshQueuePanel();
        ReportSaveResult(ok, tracks.Count == 1
            ? $"已移除：{tracks[0].Title}"
            : $"已移除 {tracks.Count} 首歌曲");
    }

    // ---------- CUE 庫內變換 ----------
    // 回傳有冇改 _all（改咗要存檔+重篩）。兩個方向：
    // - cueEnabled 開 + cueAutoSplitOld 開：舊整檔（有外置 .cue 配對）拆分曲。
    // - cueEnabled 熄：現有分曲收返做整檔一首，清單/讚好引用
    //   跟住收返整檔（開返拆嗰陣再展開做分曲）。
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
        var remap = new Dictionary<string, List<string>>(
            StringComparer.OrdinalIgnoreCase);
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
                // 釘選/DB 封面搬去分曲，清單/讚好整檔引用展開做分曲，
                // 唔好拆完封面唔見、引用變幽靈。
                foreach (var sub in subs)
                {
                    if (string.IsNullOrEmpty(sub.PinnedCover)
                        && !string.IsNullOrEmpty(t.PinnedCover))
                        sub.PinnedCover = t.PinnedCover;
                }
                remap[t.Path] = subs.Select(x => x.Path).ToList();
                result.AddRange(subs);
                changed = true;
            }
            else result.Add(t);
        }
        if (!changed) return false;
        _all.Clear();
        _all.AddRange(result);
        RemapPlaylistLikedReferences(remap);
        return true;
    }

    private bool CollapseCueSubTracks()
    {
        if (!_all.Any(t => t.Path.Contains("#cue:"))) return false;
        var result = new List<Track>(_all.Count);
        var seenReal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var remap = new Dictionary<string, List<string>>(
            StringComparer.OrdinalIgnoreCase);
        foreach (Track t in _all)
        {
            if (!t.Path.Contains("#cue:"))
            {
                result.Add(t);
                seenReal.Add(t.RealPath);
                continue;
            }
            // 清單/讚好分曲引用收返做整檔（去重），唔留幽靈
            remap[t.Path] = new List<string> { t.RealPath };
            if (!seenReal.Add(t.RealPath)) continue; // 同碟其餘分曲收走
            var subs = _all.Where(x => x.RealPath.Equals(t.RealPath,
                StringComparison.OrdinalIgnoreCase)).ToList();
            // 整檔時長：分曲 CueEnd 最大值估算，冇就讀 tag。
            double dur = subs.Max(x => x.CueEndSecs ?? 0);
            // 釘選可能喺任何一首分曲度，唔好淨睇第一首就唔見
            string? pinned = subs.Select(x => x.PinnedCover)
                .FirstOrDefault(c => !string.IsNullOrEmpty(c));
            string? cover = subs.Select(x => x.CoverPath)
                .FirstOrDefault(c => !string.IsNullOrEmpty(c));
            Track whole = dur > 0
                ? new Track
                {
                    Path = t.RealPath,
                    Title = Path.GetFileNameWithoutExtension(t.RealPath),
                    Artist = t.Artist, Album = t.Album,
                    DurationSecs = dur,
                    CoverPath = cover, PinnedCover = pinned,
                    SearchText = NormalizeForSearch(
                        $"{Path.GetFileNameWithoutExtension(t.RealPath)} {t.Artist} {t.Album}"),
                    IsMissing = t.IsMissing,
                }
                : ReadTrackTags(t.RealPath);
            if (string.IsNullOrEmpty(whole.PinnedCover))
                whole.PinnedCover = pinned;
            if (!_removedPaths.Contains(whole.Path)) result.Add(whole);
        }
        _all.Clear();
        _all.AddRange(result);
        RemapPlaylistLikedReferences(remap);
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
                var remap = new Dictionary<string, List<string>>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (Track t in _all)
                {
                    if (t.CueStartSecs == null
                        && !t.Path.Contains("#cue:")
                        && found.TryGetValue(t.RealPath, out var foundSubs))
                    {
                        var subs = foundSubs.Where(
                            x => !_removedPaths.Contains(x.Path)).ToList();
                        // 分曲全部俾移除記錄擋住就保留整檔，唔好成檔消失
                        if (subs.Count > 1)
                        {
                            foreach (var sub in subs)
                                if (string.IsNullOrEmpty(sub.PinnedCover)
                                    && !string.IsNullOrEmpty(t.PinnedCover))
                                    sub.PinnedCover = t.PinnedCover;
                            remap[t.Path] = subs.Select(x => x.Path).ToList();
                            result.AddRange(subs);
                            changed = true;
                            continue;
                        }
                    }
                    result.Add(t);
                }
                if (!changed) return;
                _all.Clear();
                _all.AddRange(result);
                RemapPlaylistLikedReferences(remap);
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
    // 新增／改名用覆蓋式彈窗（PlaylistNamePrompt.cs），唔再
    // 開系統視窗。
    private void CreatePlaylistPrompt()
    {
        OpenPlaylistNamePrompt("新增播放清單", "", name =>
        {
            _playlists.Add((Guid.NewGuid().ToString("N"), name,
                new List<string>()));
            bool ok = SaveNativePlaylists();
            BuildPlaylistNav();
            ReportSaveResult(ok, $"已新增播放清單「{name}」");
        });
    }

    internal void RenamePlaylist(string id)
    {
        int i = _playlists.FindIndex(p => p.Id == id);
        if (i < 0) return;
        OpenPlaylistNamePrompt("改名播放清單", _playlists[i].Name, name =>
        {
            int j = _playlists.FindIndex(p => p.Id == id);
            if (j < 0) return; // 彈窗開住嗰陣清單俾人刪咗
            _playlists[j] = (id, name, _playlists[j].Paths);
            bool ok = SaveNativePlaylists();
            BuildPlaylistNav();
            ReportSaveResult(ok, $"播放清單已改名「{name}」");
        });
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

    private static string SanitizeExportFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        string cleaned = new string((name ?? "")
            .Select(c => invalid.Contains(c) || c < ' ' ? '_' : c)
            .ToArray()).Trim().TrimEnd('.');
        if (cleaned.Length == 0) cleaned = "播放清單";
        if (cleaned.Length > 100) cleaned = cleaned[..100].TrimEnd();
        // Windows 保留裝置名加底線，免儲存失敗。
        string stem = cleaned.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && stem[3] is >= '1' and <= '9'
                && (stem.StartsWith("COM") || stem.StartsWith("LPT"))))
            cleaned = "_" + cleaned;
        return cleaned;
    }

    private void ExportPlaylistPrompt()
    {
        if (_playlists.Count == 0) { StatusText.Text = "沒有播放清單"; return; }
        // 用目前清單 Id 揀，唔好用名配對（同名清單會匯錯；唔喺
        // 清單頁嗰陣舊版靜默匯出第一個清單）。
        string? currentId = _navKind == "playlist"
            ? ResolveCurrentPlaylistId() : null;
        var pl = _playlists.FirstOrDefault(p => p.Id == currentId);
        if (pl.Id == null)
        {
            StatusText.Text = "請先開啟要匯出的播放清單";
            return;
        }
        var dlg = new SaveFileDialog
        {
            Title = "匯出播放清單", Filter = "M3U 播放清單|*.m3u|JSON|*.json",
            // 清單名可以有 / : * ? 等非法檔名字元甚至 ../，
            // 直接做建議檔名會令對話框出錯/指去第二度。
            FileName = SanitizeExportFileName(pl.Name),
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            if (dlg.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                AtomicFile.WriteAllText(dlg.FileName,
                    JsonSerializer.Serialize(new
                    {
                        pl.Name, pl.Paths,
                        Cover = PlaylistCoverPath(pl.Id),
                    }));
            else
            {
                // CUE 分曲寫 #MPN:CUE 註解（同 LibraryMgmt 格式），
                // 匯入還原分曲；舊版剝走 #cue: 再 Distinct，成張碟
                // 變整檔一首。
                var byPath = new Dictionary<string, Track>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (var t in _all) byPath.TryAdd(t.Path, t);
                var lines = new List<string> { "#EXTM3U", $"#PLAYLIST:{pl.Name}" };
                foreach (string path in pl.Paths)
                {
                    byPath.TryGetValue(path, out var track);
                    string real = path.Split("#cue:")[0];
                    int secs = track != null && track.DurationSecs > 0
                        ? (int)Math.Round(track.DurationSecs) : -1;
                    string label = track == null
                        ? Path.GetFileNameWithoutExtension(real)
                        : string.IsNullOrWhiteSpace(track.Artist)
                            ? track.Title : $"{track.Artist} - {track.Title}";
                    lines.Add($"#EXTINF:{secs},{label.Replace('\n', ' ')}");
                    int? cueNo = LibraryMgmt.CueTrackNoOf(path);
                    if (cueNo.HasValue)
                    {
                        double cueStart = track?.CueStartSecs ?? 0;
                        double cueEnd = track?.CueEndSecs ?? -1;
                        lines.Add(string.Create(
                            System.Globalization.CultureInfo.InvariantCulture,
                            $"#MPN:CUE {cueNo.Value} {cueStart:0.###} {cueEnd:0.###}"));
                    }
                    lines.Add(real);
                }
                AtomicFile.WriteAllLines(dlg.FileName, lines);
            }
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
        string fallbackName = Path.GetFileNameWithoutExtension(dlg.FileName);
        // 一個檔可以有多個清單（全部匯出 JSON {playlists:[...]}）：
        // 舊版唔認呢個格式，建一個空清單當匯入成功。
        var imported = new List<(string Name, List<string> Paths, string? Cover)>();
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
                static string? JsonStr(JsonElement el, string n) =>
                    el.ValueKind == JsonValueKind.Object
                    && el.TryGetProperty(n, out var v)
                    && v.ValueKind == JsonValueKind.String
                        ? v.GetString() : null;
                static List<string> JsonPaths(JsonElement el)
                {
                    JsonElement arr = default;
                    foreach (string key in new[] { "Paths", "paths", "tracks", "items" })
                        if (el.ValueKind == JsonValueKind.Object
                            && el.TryGetProperty(key, out var v)
                            && v.ValueKind == JsonValueKind.Array)
                        { arr = v; break; }
                    if (el.ValueKind == JsonValueKind.Array) arr = el;
                    return arr.ValueKind == JsonValueKind.Array
                        ? arr.EnumerateArray().Select(x =>
                            x.ValueKind == JsonValueKind.String
                                ? x.GetString() ?? ""
                                : JsonStr(x, "Path") ?? JsonStr(x, "path") ?? "")
                            .Where(x => x.Length > 0).ToList()
                        : new List<string>();
                }
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("playlists", out var lists)
                    && lists.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in lists.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        imported.Add((
                            JsonStr(item, "Name") ?? JsonStr(item, "name")
                                ?? fallbackName,
                            JsonPaths(item),
                            JsonStr(item, "Cover") ?? JsonStr(item, "cover")));
                    }
                }
                else
                {
                    imported.Add((
                        JsonStr(root, "Name") ?? JsonStr(root, "name")
                            ?? fallbackName,
                        JsonPaths(root),
                        JsonStr(root, "Cover") ?? JsonStr(root, "cover")));
                }
            }
            else
            {
                // M3U：#MPN:CUE 註解還原分曲路徑，URL 條目濾走
                var paths = new List<string>();
                string name = fallbackName;
                int? pendingCue = null;
                foreach (string raw in File.ReadAllLines(dlg.FileName))
                {
                    string line = raw.Trim();
                    if (line.Length == 0) continue;
                    if (line.StartsWith("#PLAYLIST:",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        string v = line["#PLAYLIST:".Length..].Trim();
                        if (v.Length > 0) name = v;
                    }
                    else if (line.StartsWith("#MPN:CUE ",
                                 StringComparison.OrdinalIgnoreCase))
                    {
                        var parts = line["#MPN:CUE ".Length..].Split(
                            new[] { ' ', '\t' },
                            StringSplitOptions.RemoveEmptyEntries);
                        pendingCue = parts.Length > 0
                            && int.TryParse(parts[0], out int no) ? no : null;
                    }
                    else if (line.StartsWith("#")) continue;
                    else
                    {
                        if (!line.Contains("://"))
                            paths.Add(pendingCue.HasValue
                                ? $"{line}#cue:{pendingCue.Value}" : line);
                        pendingCue = null;
                    }
                }
                imported.Add((name, paths, null));
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"匯入失敗：{ex.Message}";
            return;
        }
        // 相對路徑跟播放清單檔所在資料夾解（M3U 常見寫法，舊版當絕對
        // 路徑查唔到檔，清單入面全部變不存在）。URL/非音訊檔濾走，
        // 唔好入清單做幽靈；重複條目去重保留第一次出現。
        string baseDir = Path.GetDirectoryName(
            Path.GetFullPath(dlg.FileName)) ?? "";
        var cleaned = new List<(string Name, List<string> Paths, string? Cover)>();
        foreach (var (name, rawPaths, cover) in imported)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var paths = new List<string>();
            foreach (string rawPath in rawPaths)
            {
                string p = rawPath.Trim();
                if (p.Length == 0 || p.Contains("://")) continue;
                string real = p.Split("#cue:")[0];
                if (!AudioExts.Contains(
                        Path.GetExtension(real).ToLowerInvariant()))
                    continue;
                string suffix = p.Length > real.Length ? p[real.Length..] : "";
                string full = Path.IsPathRooted(real) || baseDir.Length == 0
                    ? p
                    : Path.GetFullPath(Path.Combine(baseDir, real)) + suffix;
                if (seen.Add(full)) paths.Add(full);
            }
            cleaned.Add((name, paths, cover));
        }
        await AddPathsToLibraryAsync(cleaned
            .SelectMany(x => x.Paths)
            .Select(p => p.Split("#cue:")[0])
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase));
        // 整檔路徑而庫入面係 CUE 分曲：展開成分曲路徑先對得上，
        // 否則匯入清單睇落有首數、開入去一首歌都冇（舊版斷點）。
        var knownPaths = new HashSet<string>(_all.Select(t => t.Path),
            StringComparer.OrdinalIgnoreCase);
        int totalTracks = 0;
        foreach (var (name, paths, cover) in cleaned)
        {
            var expanded = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddExpanded(string p)
            {
                if (seen.Add(p)) expanded.Add(p);
            }
            foreach (string p in paths)
            {
                if (knownPaths.Contains(p)) { AddExpanded(p); continue; }
                var subs = _all.Where(t => t.Path.Contains("#cue:")
                        && t.RealPath.Equals(p, StringComparison.OrdinalIgnoreCase))
                    .Select(t => t.Path).ToList();
                if (subs.Count > 0)
                    foreach (string sub in subs) AddExpanded(sub);
                else AddExpanded(p); // 檔案唔喺度都保留引用，搵返檔即有效
            }
            string newId = Guid.NewGuid().ToString("N");
            _playlists.Add((newId, name, expanded));
            totalTracks += expanded.Count;
            if (!string.IsNullOrWhiteSpace(cover) && File.Exists(cover))
                AppSettings.Set("plCover:" + newId, cover);
        }
        bool ok = SaveNativePlaylists();
        BuildPlaylistNav();
        ReportSaveResult(ok, cleaned.Count == 1
            ? $"已匯入「{cleaned[0].Name}」（{totalTracks} 首）"
            : $"已匯入 {cleaned.Count} 個播放清單（{totalTracks} 首）");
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
            _pinnedCoverCleared.Remove(t.Path); // 重新釘選解除 tombstone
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
            StatusText.Text = $"「{t.Title}」沒有釘選封面";
            return;
        }
        t.PinnedCover = null;
        // tombstone 入快照：淨清 Track+快照空值，merge 唔會清 DB
        // pinned_cover，重開就復活。
        _pinnedCoverCleared.Add(t.Path);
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
    private void ClearLyricsCache()
    {
        var r = LyricsExtra.ClearOnlineLyricsCache();
        InvalidateLyricsCacheSize();
        RefreshLyricsCacheSizeAsync();
        StatusText.Text = $"歌詞快取已清除（{r.DeletedFiles} 首，編輯版保留）";
        if (_current != null) _ = LoadLyricsAsync(_current);
    }

    private string CurrentLyricsRawText()
    {
        if (_current == null) return "";
        // 原文只可以用返屬於目前首嗰陣：面板收起切歌冇載入新詞，
        // _currentLyricsRaw 仲係上一首，唔核對就編輯/匯出錯詞。
        if (_currentLyricsRaw != null
            && string.Equals(_currentLyricsRawPath, _current.Path,
                StringComparison.OrdinalIgnoreCase))
            return _currentLyricsRaw;
        return LyricsExtra.TryReadEditedLyrics(_current)
            ?? ReadLyricsText(_current) ?? "";
    }

    // 歌詞編輯器（原文／逐行時間軸兩種模式）喺 LyricsEditor.cs。
    private void EditCurrentLyrics() => OpenLyricsEditor();

    private async void ExportCurrentLyrics()
    {
        if (_current == null) { StatusText.Text = "未播放歌曲"; return; }
        var track = _current;
        string text = CurrentLyricsRawText();
        if (string.IsNullOrWhiteSpace(text)) { StatusText.Text = "目前歌曲沒有歌詞可匯出"; return; }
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
    // 設定「跟隨捲動」勾選框：全螢幕取消同步掣改同一個開關，
    // watcher 要更新返勾選狀態，唔好兩邊顯示唔一致。
    private CheckBox? _lyricsFollowCheck;

    private void RefreshLyricsOffsetLabel()
    {
        double offset = DisplayTrack == null
            ? 0 : LyricsExtra.GetLyricsOffset(DisplayTrack);
        // 全螢幕膠囊中間照舊版顯示秒數，設定頁保留毫秒講法
        if (FsLyricsOffsetValue != null)
            FsLyricsOffsetValue.Text = offset.ToString("0.0",
                System.Globalization.CultureInfo.InvariantCulture) + " 秒";
        if (_lyricsOffsetLabel == null) return;
        _lyricsOffsetLabel.Text = DisplayTrack == null
            ? "目前歌曲偏移：未播放"
            : $"目前歌曲偏移：{offset * 1000:+0;-0;0} 毫秒";
    }

    private void AdjustCurrentLyricsOffset(double delta)
    {
        if (_current == null) { StatusText.Text = "未播放歌曲"; return; }
        double v = LyricsExtra.AdjustLyricsOffset(_current, delta);
        RefreshLyricsOffsetLabel();
        _activeLyricIndex = -1;
        UpdateActiveLyric(force: true);
        StatusText.Text = "歌詞偏移 " + v.ToString("0.0",
            System.Globalization.CultureInfo.InvariantCulture) + " 秒";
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
        // 只保存原檔完整路徑，直接讀取原檔；不複製圖片、不建立
        // 磁碟快取。換圖先釋放上一張記憶體解碼結果。
        Appearance.ClearBackgroundImageCache();
        AppSettings.Set("bgMode", "image");
        AppSettings.Set("bgImage", Path.GetFullPath(dlg.FileName));
        ApplyAppearanceSettings(); // 揀完即生效，唔等 watcher 去抖
        StatusText.Text = _uiVersion == 2
            ? "自訂背景已儲存原檔位置（ui_V2 不顯示，返回 ui_V1 才會顯示）"
            : Appearance.LastError.Length > 0
                ? Appearance.LastError : "自訂背景已套用（直接讀取原檔）";
    }

    private void PickAppIcon()
    {
        var dlg = new OpenFileDialog
        {
            Title = "自訂程式圖標", Filter = "圖標/圖片|*.ico;*.png;*.jpg",
        };
        if (dlg.ShowDialog() != true) return;
        // 先驗證載入到先儲存，壞檔唔會寫入設定令選擇狀態講大話。
        if (Appearance.LoadIconSource(dlg.FileName) == null)
        {
            StatusText.Text = Appearance.LastError.Length > 0
                ? Appearance.LastError : "圖標載入失敗";
            RefreshAppIconChoice();
            return;
        }
        AppSettings.Set("appIcon", dlg.FileName);
        // 舊 key 一齊清，免之後讀返舊路徑；即刻落檔，揀完即
        // 更新重開都唔會唔見（去抖寫入未落檔就重開嗰種）。
        AppSettings.Set("customIcon", "");
        AppSettings.Set("iconPath", "");
        AppSettings.Flush();
        // 捷徑更新過程/結果入設定→診斷（桌面捷徑圖示一行），
        // 唔寫狀態列。回呼保留：非空先強制重寫捷徑。
        ApplyAppearanceSettings(_ => { });
        RefreshAppIconChoice();
    }

    private bool _bgDecodePending;

    internal void ApplyAppearanceSettings(
        Action<ShortcutIcon.Result>? iconDone = null)
    {
        AppearanceSettings settings = Appearance.Reload();
        // 背景圖未入快取：背景解碼，解完再套用，UI 唔同步解大圖。
        if (_uiVersion != 2
            && settings.Mode == BackgroundMode.Image
            && !Appearance.IsBackgroundImageCached(settings)
            && !_bgDecodePending)
        {
            _bgDecodePending = true;
            var snapshot = settings;
            _ = Task.Run(() =>
            {
                var bmp = Appearance.LoadBackgroundImage(snapshot);
                string error = bmp == null ? Appearance.LastError : "";
                Dispatcher.BeginInvoke(() =>
                {
                    _bgDecodePending = false;
                    ApplyAppearanceSettings();
                    // 解碼失敗原因留喺 Appearance.LastError，
                    // 設定→診斷「外觀錯誤」一行睇到；唔寫狀態列，
                    // 免開程式背景解碼失敗蓋住首數。用戶親手揀圖
                    // 嗰下嘅即時結果照舊喺 PickBackgroundImage 顯示。
                    _ = error;
                });
            });
        }
        bool xp = _uiVersion == 2;
        // 先還原主題底先再覆寫：清除自訂背景/主色嗰陣先返得去主題，
        // 唔會留住舊圖/舊色（舊版清除冇反應根源）。ui_V2 再疊 XP 配色。
        Themes.Apply(_theme, save: false);
        if (xp) ApplyXpPalette();
        bool customBg = !xp &&
            ((settings.Mode == BackgroundMode.Image
                && settings.BackgroundImagePath.Trim().Length > 0
                && File.Exists(settings.BackgroundImagePath.Trim()))
            || (settings.Mode == BackgroundMode.SolidColor
                && Appearance.TryParseColor(
                    settings.BackgroundColorHex, out _)));
        // 優先次序（設定標籤有寫明）：自訂背景圖片/純色 > 窗口
        // 材質 > 主題漸變。ui_V2 唔顯示自訂背景/材質，保留 XP
        // 原本底色；存低嘅設定唔郁，返 ui_V1 即刻照顯示。
        // 有自訂背景嗰陣材質連 DWM backdrop 都唔開（唔係開咗
        // 俾不透明背景圖遮住白做），清除背景即自動返材質。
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
            : customBg
            ? new AppearanceSettings
            {
                Mode = settings.Mode,
                BackgroundImagePath = settings.BackgroundImagePath,
                BackgroundColorHex = settings.BackgroundColorHex,
                BackgroundDarkness = settings.BackgroundDarkness,
                BackgroundBlur = settings.BackgroundBlur,
                BackgroundOpacity = settings.BackgroundOpacity,
                Fit = settings.Fit,
                Material = WindowMaterial.None,
                AccentColorHex = settings.AccentColorHex,
                AccentFromCover = settings.AccentFromCover,
                CustomIconPath = settings.CustomIconPath,
                Discord = settings.Discord,
            }
            : settings;
        Appearance.ApplyAll(this, RootGrid, _theme, effective, iconDone);
        // 材質係咪真啟用（唔支援/失敗 fallback 主題底，面板唔好
        // 跟住變半透明穿窿）。啟動未 Loaded 嗰陣 hwnd 可能未建立、
        // MaterialActive 未更新，用「揀咗+支援」做預期值先套
        // 面板，backdrop 由 SourceInitialized 延後套上。
        bool materialOn = !xp && !customBg
            && settings.Material != WindowMaterial.None
            && Appearance.IsMaterialSupported(settings.Material)
            && (Appearance.MaterialActive || !IsLoaded);
        // 介面縮放全介面 LayoutTransform（UiPolish.ApplyUiScale），
        // 唔再淨縮字體；動畫開關/速度即時更新 XAML 資源。
        ApplyUiScale();
        Motion.ApplyToResources();
        ApplyAppearanceExtras();
        RefreshPlayerAccent();
        RefreshOverhaulBackground();
        // 磨砂/自訂背景/材質半透明最後套，唔俾 RefreshOverhaulBackground
        // 嘅側欄底色覆寫返（之前磨砂開咗都冇反應根源之一）。
        // ui_V2 連磨砂半透明都唔套，唔好透出自訂背景/整走 XP 樣；
        // 半透明還原嗰步會將側欄/底欄等寫返資源色，最後重套
        // StyleXpChrome 先至係 XP 銀藍漸變原本樣。
        ApplyPanelTranslucency(
            customBg || materialOn || (!xp && FrostedGlassEnabled),
            materialOn);
        if (xp) StyleXpChrome();
        // 材質開關改變四角剪法（區域剪/內容 Clip），即時重套，
        // 唔等下次改窗大細先至冇黑邊/方形材質角。
        ApplyWindowCorners();
    }

    // 背景層喺 RootGrid 最底，主清單區透明透到；側欄/底欄/歌詞/佇列
    // 係不透明 Side 色，會遮住背景。自訂背景開住嗰陣將呢啲面板轉
    // 半透明（保留主題色調、透出背景），清除即還原資源引用。
    // 設定頁例外：佢疊喺歌單上面，半透明會睇穿後面歌名/封面，
    // 文字同控件全部糊埋一齊。無論磨砂/自訂背景/材質，設定面板
    // 同分類卡永遠用不透明主題底色，效果只套其他面板同主區。
    private void ApplyPanelTranslucency(bool translucent,
        bool materialOn = false)
    {
        SettingsPanel.SetResourceReference(
            Border.BackgroundProperty, "BaseBrush");
        // 全螢幕覆蓋層：材質開住底色全透明，封面模糊圖（0.55）
        // 疊喺 backdrop 上面；冇封面就直接透材質。關材質還原
        // 主題底，唔留透明穿窿。
        if (materialOn)
            FullscreenPanel.Background = Brushes.Transparent;
        else
            FullscreenPanel.SetResourceReference(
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
        // 漸變光暈/自訂背景/材質；淨材質用 60%（主區已全透，
        // 面板留少少主題色調分層）；淨自訂背景維持 78% 保清晰。
        byte alpha = FrostedGlassEnabled ? (byte)0x8C
            : materialOn ? (byte)0x99 : (byte)0xC8;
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
            if (!translucent)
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
        // 縮放同動畫開關/速度唔等去抖：拖緊滑桿即刻見到效果，
        // 之後去抖嗰次 ApplyAppearanceSettings 再對齊背景/面板。
        if (key == "uiScale") ApplyUiScale();
        if (key is "animations" or "animSpeed")
            Motion.ApplyToResources();
        // 背景速度拖緊即時生效：逐幀驅動每幀讀速度，唔等
        // 去抖、唔重砌背景層，漂移唔跳返起點。照舊版背景
        // 速度同 animSpeed 分開，animSpeed 唔影響背景。
        if (key == "animatedBgSpeed")
            ApplyAnimatedBackgroundSpeedLive();
        switch (key)
        {
            case "bgImage":
                // 路徑有變就釋放上一張記憶體解碼結果；磁碟上從來
                // 冇副本要清，設定只記原檔位置。
                if (string.IsNullOrWhiteSpace(AppSettings.Get("bgImage")))
                    Appearance.ClearBackgroundImageCache();
                // 揀圖/清除即同步模式：清除後有純色就用純色，冇就跟主題。
                if (string.IsNullOrWhiteSpace(AppSettings.Get("bgImage")))
                    AppSettings.Set("bgMode",
                        Appearance.TryParseColor(
                            AppSettings.Get("bgColor"), out _)
                            ? "color" : "theme");
                else
                    AppSettings.Set("bgMode", "image");
                Debounce(ref _appearanceDebounce, 200,
                    () => ApplyAppearanceSettings());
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
                    () => ApplyAppearanceSettings());
                break;
            case "bgMode":
            case "bgDarkness":
            case "bgBlur":
            case "bgFit":
            case "bgOpacity":
            case "accentColor":
            case "appIcon":
            case "customIcon":
            case "iconPath":
            case "uiScale":
            case "animatedBg":
            case "animations":
            case "windowMaterial":
            case "uiFont":
            case "frostedGlass":
            case "coverRotate":
            case "theme": // 轉主題會覆寫自訂主色，套返一次
                Debounce(ref _appearanceDebounce, 200,
                    () => ApplyAppearanceSettings());
                break;
            case "searchCentered":
                // 即時還原/置中，唔等外觀去抖，撳完即刻郁。
                UpdateSearchBorderLayout();
                break;
            case "playSpeed":
            case "playSpeedEnabled":
                ApplyLiveAudioFx();
                // 變速要更新 Discord 時間軸（去重 key 包倍率/錨點）
                Debounce(ref _discordDebounce, 600, () => UpdateIntegrations());
                break;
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
            case "discordShowCover":
                Debounce(ref _discordDebounce, 600, () => { UpdateIntegrations(); RefreshDiscordPreview(); });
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
                    // 佇列跟返變換後嘅歌：隱藏/收返嘅分曲唔好照播
                    _queue = NavTracks();
                    if (_shuffle)
                        BuildShuffleQueue(
                            _current != null && _queue.Contains(_current)
                                ? _current : null);
                    else
                        ClearShuffleQueue();
                    InvalidateGaplessPreload();
                    RefreshQueuePanel();
                });
                break;
            case "animatedBgSpeed":
                // 上面已即時生效；唔好行 ApplyAppearanceSettings
                // 重砌背景層，唔係拖緊滑桿背景會跳返起點。
                break;
            case "animSpeed":
                // XAML 資源已即時更新（上面，背景速度唔跟 animSpeed）；
                // 封面旋轉時長直接重套，唔使重砌成個外觀/背景層。
                UpdateCoverRotation();
                break;
            case "smoothScroll":
                // 讀取端即時讀設定，呢度唔使做嘢；列明等核查唔好
                // 誤判未接通。平滑捲動熄咗即刻行原生滾輪。
                break;
            case "lyricsFollow":
                // 全螢幕取消同步掣同設定勾選框共用呢個開關，邊邊改
                // 都更新返另一邊顯示（直接 set IsChecked 唔觸發 Click，
                // 唔會遞迴 Set）。
                RefreshLyricsSyncButton();
                if (_lyricsFollowCheck != null)
                    _lyricsFollowCheck.IsChecked = LyricsFollowSetting;
                // 啱啱開返跟隨即刻置中目前行，唔等下一句。
                if (LyricsFollowSetting && _current != null)
                    UpdateActiveLyric(force: true);
                break;
            case "spectrum":
                // 頻譜喺右面板，開咗但面板收起會以為冇反應，
                // 開嗰陣順手展開右面板俾用戶睇到。
                Debounce(ref _appearanceDebounce, 200,
                    () => ApplyAppearanceSettings());
                if (AppSettings.Get("spectrum") == "1" && !_lyricsVisible
                    && _uiVersion == 1)
                    SetRightPanel("lyrics");
                break;
            case "lyricsPreloadNext":
            case "onlineLyrics":
                if (AppSettings.Get("lyricsPreloadNext") == "0"
                    || AppSettings.Get("onlineLyrics") == "0")
                {
                    _lyricsPreloadCts?.Cancel();
                    LyricsExtra.ClearPreloadedLyrics();
                }
                else if (_current != null)
                    _ = PreloadNextLyricsAsync(PeekNext(auto: true, out _));
                break;
            case "cueSkipInstrumental":
                // 自動下一首候選會跳過伴奏（即時隨機抽嗰陣都
                // 避開），預載身份要跟住換，唔好播返伴奏分曲。
                InvalidateGaplessPreload();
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
            // 同專輯保留 baseline 次序（CUE 分曲曲號次序），唔好
            // 再按歌名排亂分曲次序
            4 => _sortBaseline
                .OrderBy(t => t.Album, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(t => rank[t]).ToList(),
            _ => new List<Track>(_sortBaseline),
        };
        _all.Clear();
        _all.AddRange(sorted);
        _byPath = null;
    }
}
