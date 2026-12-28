using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MusicPlayerNative;

public sealed class LyricLine : INotifyPropertyChanged
{
    public double TimeSecs { get; init; } = -1;
    public string Text { get; init; } = "";
    // 字體大小跟設定 lyricsFontSize（右面板/全螢幕比例唔同，
    // 兩組值；設定變更即時更新現有行，唔使重載歌詞）。
    private double _fontSize = 15;
    public double FontSize
    {
        get => _fontSize;
        set { if (_fontSize != value) { _fontSize = value; Notify(nameof(FontSize)); } }
    }
    private double _lineHeight = 26;
    public double LineHeight
    {
        get => _lineHeight;
        set { if (_lineHeight != value) { _lineHeight = value; Notify(nameof(LineHeight)); } }
    }
    private double _fsFontSize = 22;
    public double FsFontSize
    {
        get => _fsFontSize;
        set { if (_fsFontSize != value) { _fsFontSize = value; Notify(nameof(FsFontSize)); } }
    }
    private double _fsLineHeight = 38;
    public double FsLineHeight
    {
        get => _fsLineHeight;
        set { if (_fsLineHeight != value) { _fsLineHeight = value; Notify(nameof(FsLineHeight)); } }
    }
    private void Notify(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow
{
    // ---------- 封面 ----------
    // 來源次序：釘選封面 > DB cover_path > 內嵌封面 > 同 folder 圖。
    // 同 folder 圖嚴格範圍：只睇歌曲自己 folder，優先 cover/folder/front/album
    // 命名；冇命名圖而 folder 只有一張圖先用嗰張，多張唔估，唔亂套其他專輯。
    // 縮圖快取放自己 AppData，唔寫歌曲資料夾；清單虛擬化，行顯示先載入，
    // 記憶體快取上限 200 張縮圖，捲動唔爆 RAM。

    private static readonly Dictionary<string, BitmapImage> _coverCache = new();
    // 值連來源專輯原文（連碟號）：共用縮圖嗰陣要碟號一致先共用，
    // DISC1/DISC2 封面唔同唔會撈亂；同碟同專輯全部歌指同一
    // BitmapImage，唔再每首一份 68px 副本（1101 首約 19MB）。
    private static readonly Dictionary<string,
        (BitmapImage Bmp, string AlbumExact)> _groupCoverCache = new();
    // 負快取：搵唔到封面嘅歌記低，唔好每次行回收/捲動/預載都重新
    // 掃 donor、逐首 TagLib 開檔、列 folder——舊版冇負快取，冇封面
    // 嘅專輯係背景 CPU/磁碟風暴主因，成個程式跟住 lag。
    private static readonly HashSet<string> _coverMissing = new();
    private static readonly HashSet<string> _groupCoverMissing = new();
    // folder 圖清單按目錄快取，唔好每首歌都 Directory.GetFiles
    private static readonly Dictionary<string, List<string>> _folderImagesCache = new();
    private readonly HashSet<string> _coverLoading = new();
    // 並發 2：封面解碼係 CPU 重工作，4 條同時解大圖會搶晒核心
    private static readonly System.Threading.SemaphoreSlim _coverGate = new(2, 2);
    private int _preloadGeneration;

    private void ClearCoverNegative(Track t)
    {
        lock (_coverCache)
        {
            _coverMissing.Remove(t.Path);
            string? gk = CoverGroupKey(t);
            if (gk != null) _groupCoverMissing.Remove(gk);
            string? dir = Path.GetDirectoryName(t.RealPath);
            if (dir != null)
                lock (_folderImagesCache) _folderImagesCache.Remove(dir);
        }
    }

    // 釘選/清除釘選後：記憶體快取、負快取、縮圖檔、512 快取
    // 全部失效，唔係縮圖檔命中會一直返舊圖（釘咗冇反應主因）。
    // 同專輯組員之前可能借用咗呢首嘅封面（縮圖檔寫咗舊圖入自己
    // 個 thumb），淨清自己嗰首唔夠：成組一齊失效重載；目前歌
    // 喺組入面就連大封面/主色/SMTC 檔/Discord 一齊強制更新，
    // 唔係三處繼續顯示舊圖（Discord 去重 key 冇變會擋重送）。
    internal void InvalidateCoverCaches(Track t)
    {
        string? gk = CoverGroupKey(t);
        var members = new List<Track> { t };
        if (gk != null)
        {
            try
            {
                foreach (var other in _all)
                    if (other != t && CoverGroupKey(other) == gk)
                        members.Add(other);
            }
            catch { /* _all 改緊就淨清自己，組員下次載入再對 */ }
        }
        foreach (var m in members)
        {
            lock (_coverCache) _coverCache.Remove(m.Path);
            lock (_cover512Cache) _cover512Cache.Remove(m.Path);
            ClearCoverNegative(m);
            m.CoverThumb = null;
            try
            {
                string thumbPath = Path.Combine(ThumbDir,
                    Convert.ToHexString(SHA256.HashData(
                        Encoding.UTF8.GetBytes(m.Path)))[..24] + ".jpg");
                if (File.Exists(thumbPath)) File.Delete(thumbPath);
                // SMTC 快取檔同名 hash：刪走免 Prepare 見檔存在唔覆寫
                string smtcPath = Path.Combine(NativeDataDir, "smtc-covers",
                    Convert.ToHexString(SHA256.HashData(
                        Encoding.UTF8.GetBytes(m.Path)))[..16] + ".jpg");
                if (File.Exists(smtcPath)) File.Delete(smtcPath);
            }
            catch { /* 刪唔到下次載入會驗證重建 */ }
        }
        lock (_coverCache)
        {
            if (gk != null)
            {
                _groupCoverCache.Remove(gk);
                _groupCoverMissing.Remove(gk);
            }
        }
        // 專輯大封面快取/區塊都要失效，唔係釘選完專輯頁仲舊圖
        lock (_albumCoverCache)
        {
            foreach (var block in _albumBlocks.Concat(_sidebarAlbums))
                if (block.Tracks.Any(members.Contains))
                {
                    block.CoverLarge = null;
                    _albumCoverCache.Remove(block.Key);
                    _albumCoverMissing.Remove(block.Key);
                }
        }
        // 組員縮圖即刻重載（清單行/清單拼貼唔使等捲動先更新）
        foreach (var m in members.Take(80))
            if (!m.IsMissing) _ = EnsureCoverAsync(m);
        if (_current != null && members.Contains(_current))
        {
            _largeCoverTrack = null;
            _ = LoadLargeCoverAsync(_current);
            NowCoverImage.Source = _current.CoverThumb;
            RefreshPlayerAccent();
            _smtcCoverPath = null;
            _smtcCoverTrackPath = null;
            _discord.ForceResend();
            UpdateIntegrations(trackChanged: true);
        }
    }

    public int CoverLoadingCount
    {
        get { lock (_coverLoading) return _coverLoading.Count; }
    }

    // 同 folder＋同專輯先共用封面，嚴格唔跨 folder／跨專輯。
    // 專輯字串先正規化（全形/半形、大小寫、多餘空格、尾隨碟號標記），
    // 免同一專輯因標籤寫法少少唔同分唔到組、補唔到圖。
    private static string NormalizeAlbumText(string album)
    {
        string a = album.Normalize(System.Text.NormalizationForm.FormKC)
            .Trim().ToLowerInvariant();
        return Regex.Replace(a, @"\s+", " ").Trim();
    }

    // 封面共用鍵：剝走尾隨碟號，DISC1/DISC2 同封面可以互補。
    private static string NormalizeAlbum(string album)
    {
        string a = NormalizeAlbumText(album);
        a = Regex.Replace(a,
            @"[\s\-–—_:/·]*[\(\[]?\s*(?:disc|disk|cd)\s*[-.#]?\s*\d+(?:\s*(?:/|of)\s*\d+)?\s*[\)\]]?\s*$",
            "");
        return a.Trim();
    }

    // 專輯分組鍵：同名合輯唔分歌手併埋，但碟號要保留——
    // 「… - DISC1」同「… - DISC2」係兩張碟，唔可以合埋一組
    // （之前分組借用上面剝碟號嘅 NormalizeAlbum，兩碟同鍵合埋）。
    // 碟號寫法統一（DISC1 / Disc 01 / (CD 1) 都當第 1 碟），
    // 同一碟唔同寫法、唔同歌手仍然併一組。
    private static string AlbumGroupKey(string album)
    {
        string a = NormalizeAlbumText(album);
        var m = Regex.Match(a,
            @"^(.*?)[\s\-–—_:/·]*[\(\[]?\s*(?:disc|disk|cd)\s*[-.#]?\s*(\d+)(?:\s*(?:/|of)\s*\d+)?\s*[\)\]]?\s*$");
        if (!m.Success) return a;
        string baseName = m.Groups[1].Value.Trim()
            .TrimEnd('-', '–', '—', '_', ':', '/', '·', ' ');
        if (baseName.Length == 0) return a;
        return baseName + "\ndisc"
            + int.Parse(m.Groups[2].Value).ToString();
    }

    private static readonly Dictionary<string, string?> _groupKeyCache = new();
    private Dictionary<string, List<Track>>? _coverGroups;
    // 分組索引失效印：庫增刪（數量變）/重新整理（Track 物件換晒）
    // 就清組 + 負快取。舊版 _coverGroups 建一次永不失效，新加
    // 同專輯歌唔入 donor、負快取擋住成組，封面一直空白。
    private (int Count, Track? First, Track? Last)? _coverGroupsStamp;

    private void EnsureCoverGroupsCurrent()
    {
        (int, Track?, Track?) stamp;
        try
        {
            stamp = (_all.Count,
                _all.Count > 0 ? _all[0] : null,
                _all.Count > 0 ? _all[^1] : null);
        }
        catch { return; }
        if (_coverGroupsStamp == stamp) return;
        bool first = _coverGroupsStamp == null;
        _coverGroupsStamp = stamp;
        _coverGroups = null;
        if (first) return; // 首次未建組，唔使清負快取
        lock (_coverCache)
        {
            _coverMissing.Clear();
            _groupCoverMissing.Clear();
        }
        lock (_groupKeyCache) _groupKeyCache.Clear();
        lock (_folderImagesCache) _folderImagesCache.Clear();
    }

    private static string? CoverGroupKey(Track t)
    {
        // 快取：舊版每次封面 miss 都對全庫千幾首重算正規化+regex，
        // 預載 80 首即幾萬次，背景 CPU 塞滿拖慢成個程式。
        lock (_groupKeyCache)
        {
            if (_groupKeyCache.TryGetValue(t.Path, out string? hit)) return hit;
        }
        string album = NormalizeAlbum(t.Album);
        string? key = null;
        if (album.Length > 0)
        {
            string dir = (Path.GetDirectoryName(t.RealPath) ?? "")
                .Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant();
            key = dir + "\n" + album;
        }
        lock (_groupKeyCache) _groupKeyCache[t.Path] = key;
        return key;
    }

    private List<Track> CoverDonors(string groupKey, Track exclude)
    {
        EnsureCoverGroupsCurrent();
        // 同專輯分組索引建一次重用，唔好每次全庫掃描；庫有增刪/
        // 刷新就由 EnsureCoverGroupsCurrent 清走重建。
        if (_coverGroups == null)
        {
            _coverGroups = new Dictionary<string, List<Track>>();
            foreach (var t in _all)
            {
                string? k = CoverGroupKey(t);
                if (k == null) continue;
                if (!_coverGroups.TryGetValue(k, out var list))
                    _coverGroups[k] = list = new List<Track>();
                list.Add(t);
            }
        }
        return _coverGroups.TryGetValue(groupKey, out var donors)
            ? donors.Where(t => t != exclude && !t.IsMissing).ToList()
            : new List<Track>();
    }

    // thumbs-v2：舊版快取可能存低解唔到/空白縮圖，換目錄即失效重建。
    private static string ThumbDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native", "thumbs-v2");

    private void CoverImage_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image img && img.DataContext is Track t)
            _ = EnsureCoverAsync(t);
    }

    // 虛擬化行回收：容器換咗歌（DataContext 變）但 Loaded 唔會再觸發，
    // 舊版只靠 Loaded 觸發載入，回收行就會一直空白。DataContext 一變即載。
    private void CoverImage_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is Track t)
            _ = EnsureCoverAsync(t);
    }

    // 背景預載可見範圍附近封面：捲到之前已入快取，唔使等讀檔。
    // 範圍有限（約 80 首）＋並發上限 4＋記憶體快取上限，唔爆 RAM。
    private void PreloadCoversAround(int firstIndex)
    {
        // 專輯分組頁曲目行唔顯示細封面，預載 48 首細圖淨係
        // 食 RAM 同解碼；大封面由 EnsureAlbumCoverAsync 負責，
        // 底欄/拼貼需要嗰陣按需載入。清單頁先預載。
        if (_albumView && _uiVersion == 1) return;
        int generation = ++_preloadGeneration;
        var targets = _visible
            .Skip(Math.Max(0, firstIndex - 12)).Take(48)
            .Where(t => t.CoverThumb == null && !t.IsMissing)
            .ToList();
        if (targets.Count == 0) return;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            foreach (var t in targets)
            {
                if (generation != _preloadGeneration) return; // 已捲去第二度
                await EnsureCoverAsync(t, generation);
            }
        });
    }

    private async System.Threading.Tasks.Task EnsureCoverAsync(Track track,
        int generation = -1)
    {
        if (track.CoverThumb != null || track.IsMissing) return;
        EnsureCoverGroupsCurrent(); // 庫增刪後負快取先清，唔好擋新歌封面
        lock (_coverCache)
        {
            if (_coverMissing.Contains(track.Path)) return;
            string? gk0 = CoverGroupKey(track);
            if (gk0 != null && _groupCoverMissing.Contains(gk0)) return;
        }
        // 快取命中即顯示，唔經背景讀檔
        lock (_coverCache)
        {
            if (_coverCache.TryGetValue(track.Path, out var hit))
            {
                track.CoverThumb = hit;
                return;
            }
            string? gk = CoverGroupKey(track);
            if (gk != null && string.IsNullOrEmpty(track.PinnedCover)
                && _groupCoverCache.TryGetValue(gk, out var groupHit)
                && groupHit.AlbumExact == NormalizeAlbumText(track.Album))
            {
                track.CoverThumb = groupHit.Bmp;
                return;
            }
        }
        // 捲動中途未命中快取唔即刻讀檔解碼：每行回收都開
        // 一次會同實現新行爭幀，捲到跳格。延到停低先載；
        // 快取命中上面已即刻顯示，唔受影響。預載（generation）
        // 本身已去抖，照舊行。
        if (generation < 0 && ListScrollActive)
        {
            DeferTrackCover(track);
            return;
        }
        lock (_coverLoading)
        {
            if (!_coverLoading.Add(track.Path)) return;
        }
        try
        {
            await _coverGate.WaitAsync();
            // 排隊期間已捲走（預載世代過期）就唔好再做，免積壓
            if (generation >= 0 && generation != _preloadGeneration)
            {
                _coverGate.Release();
                return;
            }
            // 排隊期間同專輯另一首可能已載好入 group 快取，
            // 再查一次共用，唔好平行解多份副本。
            lock (_coverCache)
            {
                string? gk2 = CoverGroupKey(track);
                if (gk2 != null && string.IsNullOrEmpty(track.PinnedCover)
                    && _groupCoverCache.TryGetValue(gk2, out var hit2)
                    && hit2.AlbumExact == NormalizeAlbumText(track.Album))
                {
                    track.CoverThumb = hit2.Bmp;
                    _coverGate.Release();
                    return;
                }
            }
            BitmapImage? bmp;
            try { bmp = await System.Threading.Tasks.Task.Run(() => LoadCoverThumb(track)); }
            finally { _coverGate.Release(); }
            if (bmp != null)
            {
                track.CoverThumb = bmp;
                if (_current == track)
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_current == track)
                        {
                            NowCoverImage.Source = bmp;
                            RefreshPlayerAccent();
                            // 面板/全螢幕大封面由 LoadLargeCoverAsync 原來源解碼，
                            // 唔好用 68px 縮圖覆寫（會 blur）
                        }
                    });
            }
        }
        catch (Exception ex) { track.CoverDiag = $"封面載入失敗：{ex.Message}"; }
        finally
        {
            lock (_coverLoading) _coverLoading.Remove(track.Path);
        }
    }

    private BitmapImage? LoadCoverThumb(Track track)
    {
        string key = track.Path;
        string? groupKey = CoverGroupKey(track);
        lock (_coverCache)
        {
            if (_coverCache.TryGetValue(key, out var cached)) return cached;
        }
        var notes = new List<string>();
        BitmapImage? result = null;
        // 同碟同專輯已有共用縮圖就直接用同一物件，唔讀自己
        // thumb 檔再解一份副本（釘選封面除外，逐首跟自己）。
        if (groupKey != null && string.IsNullOrEmpty(track.PinnedCover))
        {
            lock (_coverCache)
            {
                if (_groupCoverCache.TryGetValue(groupKey, out var shared)
                    && shared.AlbumExact
                        == NormalizeAlbumText(track.Album))
                {
                    track.CoverDiag = "封面來源：同專輯共用（快取）";
                    return shared.Bmp;
                }
            }
        }
        string thumbPath = Path.Combine(ThumbDir,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24] + ".jpg");
        // 快取縮圖要驗證：檔案存在唔代表解到，解唔到就刪走重新搵來源，
        // 舊版一見檔案存在就唔再試其他來源，爛快取會永久空白。
        if (File.Exists(thumbPath))
        {
            // 來源換咗內容（換內嵌封面/folder 圖/釘選檔）而 thumb
            // 舊過來源：刪走重建，唔好一直顯示舊圖。
            try
            {
                var thumbTime = File.GetLastWriteTimeUtc(thumbPath);
                bool sourceNewer = new[]
                    { track.PinnedCover, track.CoverPath, track.RealPath }
                    .Concat(FolderImageCandidates(track.RealPath))
                    .Any(src => !string.IsNullOrEmpty(src)
                        && File.Exists(src)
                        && File.GetLastWriteTimeUtc(src)
                            > thumbTime.AddSeconds(1));
                if (sourceNewer) File.Delete(thumbPath);
            }
            catch { }
        }
        if (File.Exists(thumbPath))
        {
            try
            {
                if (new FileInfo(thumbPath).Length > 0)
                {
                    result = LoadBitmap(thumbPath, 68);
                    if (result.PixelWidth <= 0) result = null;
                    else notes.Add("來源：縮圖快取");
                }
            }
            catch { result = null; }
            if (result == null)
            {
                notes.Add("縮圖快取損壞，已刪除重建");
                try { File.Delete(thumbPath); } catch { }
            }
        }
        if (result == null)
        {
            // 自己嘅來源逐個試：一個解唔到（爛檔/webp 無 codec/內嵌圖損壞）
            // 就試下一個，唔好一失敗就空白。
            foreach (var (label, bytes) in CoverCandidates(track))
            {
                result = TryMakeThumb(bytes, thumbPath, label, notes);
                if (result != null) break;
            }
        }
        if (result == null && groupKey != null)
        {
            lock (_coverCache)
            {
                if (_groupCoverCache.TryGetValue(groupKey, out var groupCached)
                    && groupCached.AlbumExact
                        == NormalizeAlbumText(track.Album))
                {
                    result = groupCached.Bmp;
                    notes.Add("來源：同專輯共用（快取）");
                }
            }
            if (result == null)
            {
                var donors = CoverDonors(groupKey, track)
                    .OrderByDescending(t => t.CoverThumb != null)
                    .ThenByDescending(t => !string.IsNullOrEmpty(t.PinnedCover))
                    .ThenByDescending(t => !string.IsNullOrEmpty(t.CoverPath));
                foreach (var donor in donors)
                {
                    if (donor.CoverThumb != null)
                    {
                        result = donor.CoverThumb;
                        notes.Add($"來源：同專輯共用（{donor.Title}）");
                        break;
                    }
                    foreach (var (label, bytes) in CoverCandidates(donor))
                    {
                        result = TryMakeThumb(bytes, thumbPath,
                            $"同專輯共用（{donor.Title}）· {label}", notes);
                        if (result != null) break;
                    }
                    if (result != null) break;
                }
            }
        }
        track.CoverDiag = result != null
            ? "封面" + string.Join("；", notes)
            : "封面找不到：" + (notes.Count > 0 ? string.Join("；", notes) : "無釘選/DB/內嵌/folder 圖，同專輯亦無");
        lock (_coverCache)
        {
            if (result != null)
            {
                _coverCache.Remove(key);
                _coverCache[key] = result;
                while (_coverCache.Count > 300)
                    _coverCache.Remove(_coverCache.Keys.First());
                _coverMissing.Remove(key);
                if (groupKey != null
                    && string.IsNullOrEmpty(track.PinnedCover))
                {
                    _groupCoverCache.Remove(groupKey);
                    _groupCoverCache[groupKey] =
                        (result, NormalizeAlbumText(track.Album));
                    while (_groupCoverCache.Count > 300)
                        _groupCoverCache.Remove(
                            _groupCoverCache.Keys.First());
                    _groupCoverMissing.Remove(groupKey);
                }
            }
            else
            {
                // 記低搵唔到，之後唔再重掃；右鍵該行可清負快取重試
                if (_coverMissing.Count > 5000) _coverMissing.Clear();
                _coverMissing.Add(key);
                if (groupKey != null) _groupCoverMissing.Add(groupKey);
            }
        }
        return result;
    }

    // 解碼驗證＋存縮圖：解唔到回 null 俾呼叫方試下一個來源，唔拋例外中斷成條鏈。
    private static BitmapImage? TryMakeThumb(byte[]? bytes, string thumbPath,
        string label, List<string> notes)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            Directory.CreateDirectory(ThumbDir);
            string tmp = thumbPath + ".tmp";
            SaveThumbnail(bytes, tmp, 96);
            File.Move(tmp, thumbPath, overwrite: true);
            var bmp = LoadBitmap(thumbPath, 68);
            if (bmp.PixelWidth <= 0) throw new InvalidOperationException("縮圖尺寸為零");
            notes.Add($"來源：{label}");
            return bmp;
        }
        catch (Exception ex)
        {
            notes.Add($"{label} 解碼失敗（{ex.GetType().Name}）");
            try { File.Delete(thumbPath + ".tmp"); } catch { }
            return null;
        }
    }

    // 封面候選來源（按次序）：釘選 > DB cover_path > 內嵌（全部圖，封面優先）
    // > 同 folder 圖（評分揀選）。每個候選獨立，失敗逐個 fallback。
    private static IEnumerable<(string Label, byte[] Bytes)> CoverCandidates(Track track)
    {
        foreach (var (label, p) in new[] { ("釘選封面", track.PinnedCover), ("DB 封面", track.CoverPath) })
        {
            byte[]? bytes = null;
            try
            {
                if (!string.IsNullOrEmpty(p) && File.Exists(p))
                    bytes = File.ReadAllBytes(p);
            }
            catch { }
            if (bytes is { Length: > 0 }) yield return (label, bytes);
        }
        // 內嵌圖逐張 lazy yield：之前全部圖（封面/背面/小冊子）
        // 一次過讀入 list 先逐個試，第一張成功都已分配晒成批
        // 大陣列入 LOH，heap 高水位俾佢推高。呼叫方成功即 break，
        // enumerator dispose 會連 TagLib 檔一齊關。
        TagLib.File? tagFile = null;
        TagLib.IPicture[] pics = Array.Empty<TagLib.IPicture>();
        try
        {
            tagFile = TagLib.File.Create(track.RealPath);
            pics = (tagFile.Tag.Pictures
                    ?? Array.Empty<TagLib.IPicture>())
                .OrderByDescending(
                    p => p.Type == TagLib.PictureType.FrontCover)
                .ToArray();
        }
        catch { }
        if (tagFile != null)
        {
            using (tagFile)
            {
                foreach (var pic in pics)
                {
                    // APIC 連結型（mime "-->"，data 係 URL）唔係圖
                    if (pic.MimeType == "-->") continue;
                    byte[]? data = null;
                    try { data = pic.Data?.Data; } catch { }
                    if (data is { Length: > 0 }
                        && !System.Text.Encoding.ASCII.GetString(
                            data, 0, Math.Min(4, data.Length))
                            .StartsWith("http"))
                        yield return ($"內嵌封面（{pic.Type}）", data);
                }
            }
        }
        foreach (string imgPath in FolderImageCandidates(track.RealPath))
        {
            byte[]? bytes = null;
            try { bytes = File.ReadAllBytes(imgPath); } catch { }
            if (bytes is { Length: > 0 })
                yield return ($"folder 圖 {Path.GetFileName(imgPath)}", bytes);
        }
    }

    // 同 folder 圖評分：封面命名優先，避開背面/小冊子/碟面；
    // 多張圖唔再直接放棄（舊版多張唔估係空白主因之一），
    // 同分揀檔案較大嗰張（通常係封面原圖）。
    private static List<string> FolderImageCandidates(string realPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(realPath);
            if (dir == null || !Directory.Exists(dir)) return new List<string>();
            lock (_folderImagesCache)
            {
                if (_folderImagesCache.TryGetValue(dir, out var hit))
                    return hit;
            }
            string[] exts = { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };
            var images = Directory.GetFiles(dir)
                .Where(f => exts.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .ToList();
            int Score(string f)
            {
                string n = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                int score = 0;
                if (n is "cover" or "folder" or "front" or "album" or "artwork" or "jacket") score += 100;
                else if (n.Contains("cover") || n.Contains("front") || n.Contains("jacket")
                         || n.Contains("artwork") || n.Contains("album")) score += 60;
                if (n.Contains("back") || n.Contains("booklet") || n.Contains("disc")
                    || n.Contains("cd") || n.Contains("label") || n.Contains("inlay")
                    || n.Contains("obi") || n.Contains("spine")) score -= 80;
                return score;
            }
            var ranked = images
                .OrderByDescending(Score)
                .ThenByDescending(f => { try { return new FileInfo(f).Length; } catch { return 0L; } })
                .Take(4)
                .ToList();
            lock (_folderImagesCache)
            {
                if (_folderImagesCache.Count > 2000) _folderImagesCache.Clear();
                _folderImagesCache[dir] = ranked;
            }
            return ranked;
        }
        catch { return new List<string>(); }
    }

    private static void SaveThumbnail(byte[] bytes, string path, int maxSize)
    {
        // 解碼嗰陣就縮到約 2 倍縮圖尺寸，唔好全尺寸解 3000x3000
        // 原圖再縮——舊版每張封面都全解，CPU 成本高幾十倍。
        using var ms = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = maxSize * 2;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        BitmapSource frame = bmp;
        if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0)
            throw new InvalidOperationException("圖片尺寸為零");
        double scale = Math.Min(1.0, (double)maxSize / Math.Max(frame.PixelWidth, frame.PixelHeight));
        int w = Math.Max(1, (int)Math.Round(frame.PixelWidth * scale));
        int h = Math.Max(1, (int)Math.Round(frame.PixelHeight * scale));
        // 合成到白底再存 JPEG：透明 PNG 直接入 JPEG encoder 會變黑/空白。
        var visual = new System.Windows.Media.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(System.Windows.Media.Brushes.White, null, new Rect(0, 0, w, h));
            dc.DrawImage(frame, new Rect(0, 0, w, h));
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(visual);
        var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    // Discord 封面上載用：中心裁正方形縮 512 JPEG（跟舊版）。
    // 逐個來源試，解唔到試下一個；同專輯 donor 都試。
    private static readonly Dictionary<string, byte[]?> _cover512Cache = new();
    // single-flight：SMTC 同 Discord 切歌同時要同一張 512，
    // 舊版兩個都 cache miss 各開 STA 線程重解；而家共用一個 Task。
    private static readonly Dictionary<string,
        System.Threading.Tasks.Task<(byte[]? Jpeg, string Diag)>>
        _cover512InFlight = new();

    private byte[]? GetCoverJpeg512(Track track)
        => GetCoverJpeg512WithDiag(track).Jpeg;

    // Discord 用：連來源診斷一齊回，失敗原因入設定診斷，唔再靜默空白。
    private (byte[]? Jpeg, string Diag) GetCoverJpeg512WithDiag(Track track)
    {
        System.Threading.Tasks.Task<(byte[]? Jpeg, string Diag)> task;
        lock (_cover512Cache)
        {
            if (_cover512Cache.TryGetValue(track.Path, out var hit) && hit != null)
                return (hit, "封面來源：512 快取");
            if (!_cover512InFlight.TryGetValue(track.Path, out task!))
            {
                // WPF DrawingVisual/RenderTargetBitmap 有線程親和性：
                // 專用 STA 線程做，唔阻塞 UI 都唔會出事。
                task = System.Threading.Tasks.Task.Run(() =>
                {
                    (byte[]? result, string diag) =
                        RunOnSta(() => GetCoverJpeg512Core(track));
                    lock (_cover512Cache)
                    {
                        if (result != null)
                        {
                            // 逐出最舊一部分，唔好成個快取清晒集體重解
                            if (_cover512Cache.Count > 32)
                                foreach (string k in _cover512Cache.Keys
                                    .Take(8).ToList())
                                    _cover512Cache.Remove(k);
                            _cover512Cache[track.Path] = result;
                        }
                        _cover512InFlight.Remove(track.Path);
                    }
                    // 失敗唔入快取：第一次拎唔到唔好永遠冇封面
                    return (result, diag);
                });
                _cover512InFlight[track.Path] = task;
            }
        }
        // 呼叫方全部係背景線程（Discord/SMTC），等共用結果唔堵 UI
        return task.GetAwaiter().GetResult();
    }

    private static T RunOnSta<T>(Func<T> func)
    {
        if (System.Threading.Thread.CurrentThread.GetApartmentState()
            == System.Threading.ApartmentState.STA)
            return func();
        T result = default!;
        Exception? error = null;
        var thread = new System.Threading.Thread(() =>
        {
            try { result = func(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        if (error != null) throw error;
        return result;
    }

    private (byte[]? Jpeg, string Diag) GetCoverJpeg512Core(Track track)
    {
        var notes = new List<string>();
        var sources = new List<Track> { track };
        string? gk = CoverGroupKey(track);
        if (gk != null)
            sources.AddRange(CoverDonors(gk, track).Take(3));
        foreach (var src in sources)
        {
            foreach (var (label, bytes) in CoverCandidates(src))
            {
                byte[]? jpeg = TryMakeJpeg512(bytes, out string error);
                if (jpeg != null)
                    return (jpeg, src == track
                        ? $"封面來源：{label}"
                        : $"封面來源：同專輯共用 · {label}");
                notes.Add($"{label} 解碼失敗（{error}）");
            }
        }
        // 後備：清單縮圖快取（96px，放大到 512 有少少朦好過冇圖）。
        // 原來源檔案搬走/讀唔到嗰陣，清單仲有圖但 Discord 冇圖就係咁。
        try
        {
            string thumbPath = Path.Combine(ThumbDir,
                Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(track.Path)))[..24] + ".jpg");
            if (File.Exists(thumbPath))
            {
                byte[]? jpeg = TryMakeJpeg512(
                    File.ReadAllBytes(thumbPath), out string error);
                if (jpeg != null)
                    return (jpeg, "封面來源：縮圖快取（後備）");
                notes.Add($"縮圖快取解碼失敗（{error}）");
            }
        }
        catch (Exception ex) { notes.Add($"縮圖快取讀取失敗（{ex.GetType().Name}）"); }
        return (null, notes.Count > 0
            ? string.Join("；", notes)
            : "無釘選/DB/內嵌/folder 圖，同專輯亦無");
    }

    private static byte[]? TryMakeJpeg512(byte[] bytes, out string error)
    {
        error = "";
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 768; // 輸出 512，解 768 已夠，唔全尺寸解
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            BitmapSource frame = bmp;
            int side = Math.Min(frame.PixelWidth, frame.PixelHeight);
            if (side <= 0) { error = "尺寸為零"; return null; }
            var cropped = new CroppedBitmap(frame, new Int32Rect(
                (frame.PixelWidth - side) / 2, (frame.PixelHeight - side) / 2,
                side, side));
            var visual = new System.Windows.Media.DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(System.Windows.Media.Brushes.White, null,
                    new Rect(0, 0, 512, 512));
                dc.DrawImage(cropped, new Rect(0, 0, 512, 512));
            }
            var rtb = new RenderTargetBitmap(512, 512, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(visual);
            var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var outMs = new MemoryStream();
            encoder.Save(outMs);
            byte[] result = outMs.ToArray();
            if (result.Length == 0) { error = "JPEG 為空"; return null; }
            return result;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name} {ex.Message}";
            return null;
        }
    }

    private static BitmapImage LoadBitmap(string path, int decodeWidth)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = decodeWidth;
        bmp.UriSource = new Uri(path);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    // ---------- 歌詞（本地優先，今批唔做在線搜尋） ----------
    // 次序跟舊版：中央歌詞資料夾 > 同名 .lrc/.txt > DB 快取（編輯過）> 內嵌。

    private List<LyricLine> _lyricLines = new();
    // _lyricLines 屬於邊首歌：切歌載入期間清單仲係上一首，
    // XP 歌詞條要核對先用亮起行，唔好顯示上一首行。
    private string? _lyricLinesTrackPath;
    private bool _lyricsVisible;
    private int _activeLyricIndex = -1;
    private readonly Dictionary<ListBox, int> _lyricScrollGen = new();

    private void LyricsButton_Click(object sender, RoutedEventArgs e)
    {
        // ui_V2 正在播放分頁：右欄面板係中央內容，撳歌詞掣
        // 照舊去歌詞版面；音樂庫／設定分頁右欄係側欄，同
        // ui_V1 一樣撳歌詞掣收起／展開，唔再跳去正在播放。
        if (_uiVersion == 2 && !_fullscreen && _xpNowTab)
        {
            SetXpTab(true);
            SetXpPane("lyrics");
            return;
        }
        SetRightPanel(_lyricsVisible ? "none" : "lyrics");
    }

    private void InitLyricsPanel()
    {
        LyricsList.ItemsSource = _lyricLines;
            FsLyricsList.ItemsSource = _lyricLines;
        // 舊設定 lyricsVisible 遷移到 rightPanel
        string panel = AppSettings.Get("rightPanel")
            ?? (AppSettings.Get("lyricsVisible") == "0" ? "none" : "lyrics");
        _lyricsVisible = panel == "lyrics";
        LyricsColumn.Width = new GridLength(_lyricsVisible ? 292 : 0);
    }

    private Track? _lyricsPendingTrack;
    private string? _currentLyricsRaw; // 未轉繁原文，編輯/匯出用
    // 原文屬於邊首歌：面板收起切歌只記 pending、唔清原文，
    // 編輯/匯出前要核對路徑，唔係會攞上一首詞覆寫目前首。
    private string? _currentLyricsRawPath;
    private int _lyricsLoadGen; // 清除歌詞後令未返嘅載入失效

    // forceOnlineSearch：用戶親手重新搜尋。本地得純文字（內嵌/
    // 同名檔/DB）嗰陣平時唔上網，撳重新搜尋都係即刻返本地純文字，
    // 永遠搵唔到動態版；強制搜尋就照上網，搵到同步先換，
    // 搵唔到/得純文字就保留本地，唔降級。編輯版優先，唔覆蓋。
    private async System.Threading.Tasks.Task LoadLyricsAsync(
        Track track, bool forceOnlineSearch = false)
    {
        // 面板收起唔載歌詞（讀檔+解析+逐行入集合都係切歌成本），
        // 開面板嗰陣先載目前嗰首。迷你窗歌詞區開住都算要載，
        // 唔係主窗收起咗迷你窗展開都冇詞。
        if (!_lyricsVisible && !_fullscreen && !_miniLyricsWanted)
        {
            _lyricsPendingTrack = track;
            return;
        }
        _lyricsPendingTrack = null;
        int loadGen = ++_lyricsLoadGen;
        // 用戶清除過呢首歌詞：唔自動載入本地、唔線上搜尋，
        // 切歌返嚟/開面板/重開都照顯示找不到；親手重新搜尋、
        // 編輯儲存、手動載入先解除（Wiring/LyricsExtra 處理）。
        if (LyricsExtra.IsLyricsCleared(track))
        {
            _currentLyricsRaw = null;
            _currentLyricsRawPath = null;
            _activeLyricIndex = -1;
            _lyricLines = new List<LyricLine>
                { new() { Text = "找不到歌詞" } };
            _lyricLinesTrackPath = track.Path;
            ApplyLyricsFontSize();
            LyricsList.ItemsSource = _lyricLines;
            FsLyricsList.ItemsSource = _lyricLines;
            UpdateFormatPill();
            return;
        }
        _activeLyricIndex = -1;
        RefreshLyricsOffsetLabel();
        string? localText;
        if (LyricsExtra.TryGetPreloadedLyrics(track, out string? pre, out _))
            localText = pre;
        else
            localText = await System.Threading.Tasks.Task.Run(
                () => ReadLyricsText(track));
        if (_current != track || loadGen != _lyricsLoadGen) return; // 已切歌
        string? text = localText;
        bool localPlainOnly = !string.IsNullOrWhiteSpace(text)
            && !HasSyncedTimestamps(text);
        bool hasEdited = forceOnlineSearch
            && LyricsExtra.TryReadEditedLyrics(track) != null;
        if ((string.IsNullOrWhiteSpace(text)
                || (forceOnlineSearch && localPlainOnly && !hasEdited))
            && AppSettings.Get("onlineLyrics") != "0")
        {
            // 本地冇先上網：來源次序同嚴格配對跟舊版（OnlineLyrics），
            // 搜尋期間顯示狀態，搵到快取去中央歌詞資料夾，下次本地讀。
            _lyricLines = new List<LyricLine>
                { new() { Text = "線上搜尋歌詞中…" } };
            _lyricLinesTrackPath = null;
            LyricsList.ItemsSource = _lyricLines;
            FsLyricsList.ItemsSource = _lyricLines;
            try
            {
                var (online, source, _) =
                    await OnlineLyrics.SearchWithDiagnosticsAsync(track);
                if (_current != track || loadGen != _lyricsLoadGen) return;
                // 本地已有純文字嗰陣，線上搵到同步先換；線上都係
                // 純文字就保留本地嗰份，唔寫快取遮住佢。
                if (!string.IsNullOrWhiteSpace(online)
                    && (string.IsNullOrWhiteSpace(text)
                        || HasSyncedTimestamps(online)))
                {
                    text = online;
                    // 線上歌詞快取開關（預設開）：熄咗唔寫中央資料夾，
                    // 舊版呢度無條件寫，開關得個擺字。
                    if (AppSettings.Get("lyricsCache") != "0")
                        _ = System.Threading.Tasks.Task.Run(
                            () => CacheOnlineLyrics(track, online));
                }
            }
            catch { /* 線上失敗照顯示找不到 */ }
        }
        if (_current != track || loadGen != _lyricsLoadGen) return;
        _currentLyricsRaw = text;
        _currentLyricsRawPath = track.Path;
        // 解析+簡繁轉換背景做，唔喺 UI 線程逐行 Replace 幾千次
        var parsed = await System.Threading.Tasks.Task.Run(
            () => ParseLyrics(text));
        if (_current != track || loadGen != _lyricsLoadGen) return;
        if (parsed.Count == 0)
            parsed.Add(new LyricLine { Text = "找不到歌詞" });
        // 一次過換清單（虛擬化 ListBox），唔逐行 Add 觸發通知；
        // 舊版 ItemsControl 非虛擬化，成首歌詞行全部實體化排版。
        _lyricLines = parsed;
        _lyricLinesTrackPath = track.Path;
        ApplyLyricsFontSize();
        LyricsList.ItemsSource = _lyricLines;
            FsLyricsList.ItemsSource = _lyricLines;
        // 唔好先捲去第一行：未載入過嘅歌詞（線上搜尋等幾秒）
        // 載入完成嗰陣首歌已經唱到中段，先跳返開頭再置中，
        // 置中嗰步一俾虛擬化估算／舊捲動動畫干擾就停喺開頭。
        // 直接 force 對目前行；未唱到第一行／純文字歌詞就
        // UpdateActiveLyric 入面捲返頂（右欄同全螢幕一致）。
        UpdateActiveLyric(force: true);
        UpdateFormatPill();
    }

    // 線上快取寫入同讀取共用 LyricsExtra 檔名/標記規則：
    // 舊版呢度用 Safe 清洗名寫、ReadLyricsText 用原名讀，歌名有
    // 特殊字元就寫咗讀唔返；撞名/同名唔同歌手又會套錯詞。
    private static void CacheOnlineLyrics(Track track, string text)
        => LyricsExtra.CacheOnlineLyrics(track, text);

    private static string? ReadLyricsText(Track track)
    {
        // 0. 編輯/手動載入版（標記路徑相符，優先過一切）
        string? edited = LyricsExtra.TryReadEditedLyrics(track);
        if (!string.IsNullOrWhiteSpace(edited)) return edited;
        // 1. 中央歌詞資料夾（檔名/標記核對喺 LyricsExtra，
        // 唔再用淨歌名檔套落唔同歌手同名歌）
        string? central = LyricsExtra.TryReadCentralLyrics(track);
        if (!string.IsNullOrWhiteSpace(central)) return central;
        // 2. 同名 .lrc/.txt（CUE 分曲唔用整檔同名檔，免成張專輯歌詞套落分曲）
        if (track.CueStartSecs == null)
        {
            foreach (string ext in new[] { ".lrc", ".txt" })
            {
                try
                {
                    string p = Path.ChangeExtension(track.RealPath, ext);
                    if (File.Exists(p)) return LyricsExtra.ReadSidecarLyricsFile(p);
                }
                catch { }
            }
        }
        // 3. DB 快取（舊版編輯/匯出過）
        if (!string.IsNullOrWhiteSpace(track.LyricsText))
            return StripSongPathMarker(track.LyricsText);
        // 4. 內嵌歌詞（CUE 分曲唔用整檔內嵌）
        if (track.CueStartSecs == null)
        {
            try
            {
                using var file = TagLib.File.Create(track.RealPath);
                if (!string.IsNullOrWhiteSpace(file.Tag.Lyrics))
                    return file.Tag.Lyrics;
            }
            catch { }
        }
        return null;
    }

    // 有冇同步時間戳（≥2 個先算動態歌詞，單戳唔算）。
    private static bool HasSyncedTimestamps(string? text)
        => !string.IsNullOrEmpty(text)
           && Regex.Matches(text, @"\[\d+:\d+(?:[.:]\d+)?\]").Count >= 2;

    private static string StripSongPathMarker(string text)
        => Regex.Replace(text,
            @"\[(x-song-path|x-online-cache):[^\]]*\]\r?\n?", "");

    private static List<LyricLine> ParseLyrics(string? text)
    {
        var lines = new List<LyricLine>();
        if (string.IsNullOrWhiteSpace(text)) return lines;
        // [offset:±毫秒] 整體偏移（跟舊版：正數歌詞提早，即時間減 offset）
        var offM = Regex.Match(text, @"\[offset:\s*([+-]?\d+)\s*\]",
            RegexOptions.IgnoreCase);
        double offsetSecs = offM.Success
            ? int.Parse(offM.Groups[1].Value) / 1000.0 : 0;
        // 逐字標籤 <mm:ss.xx> 同殘留 [..] 標籤唔顯示（跟舊版剝走）
        string Clean(string content) => Regex.Replace(
            Regex.Replace(content, @"<\d+:\d+(?:[.:]\d+)?>", ""),
            @"\[[^\]]*\]", "").Trim();
        // 支援無換行 inline LRC：[00:01]第一句[00:05]第二句；
        // 單一時間戳都係同步歌詞（舊版要 >=2 先當同步，單戳原樣顯示）
        var matches = Regex.Matches(text, @"\[(\d+):(\d+(?:[.:]\d+)?)\]");
        if (matches.Count >= 1)
        {
            for (int i = 0; i < matches.Count; i++)
            {
                var m = matches[i];
                double t = int.Parse(m.Groups[1].Value) * 60
                         + double.Parse(m.Groups[2].Value.Replace(':', '.'),
                               System.Globalization.CultureInfo.InvariantCulture)
                         - offsetSecs;
                int start = m.Index + m.Length;
                int end = i + 1 < matches.Count ? matches[i + 1].Index : text.Length;
                string content = Clean(text[start..end]);
                // 同一句多個時間戳 [00:01][00:05]同一句：中間冇字嗰啲跳過，
                // 內容會喺最後一個時間戳出現；為咗重複段都高亮，空內容沿用下一段
                if (content.Length == 0)
                {
                    for (int j = i + 1; j < matches.Count; j++)
                    {
                        int s2 = matches[j].Index + matches[j].Length;
                        int e2 = j + 1 < matches.Count ? matches[j + 1].Index : text.Length;
                        content = Clean(text[s2..e2]);
                        if (content.Length > 0) break;
                    }
                }
                if (content.Length > 0)
                    lines.Add(new LyricLine
                    {
                        TimeSecs = Math.Max(0, t),
                        Text = LyricsExtra.ToTraditionalIfEnabled(content),
                    });
            }
            if (lines.Count > 0)
                return lines.OrderBy(l => l.TimeSecs).ToList();
            // 有時間戳但冇內容：跌落純文字處理（標籤行會俾下面濾走）
        }
        foreach (string raw in text.Split('\n'))
        {
            string line = Clean(raw.Trim());
            if (line.Length > 0)
                lines.Add(new LyricLine { Text = LyricsExtra.ToTraditionalIfEnabled(line) });
        }
        return lines;
    }

    private void UpdateActiveLyric(bool force = false)
    {
        if (_lyricLines.Count == 0 || _current == null) return;
        double pos = CurrentRelSecs() + LyricsExtra.GetLyricsOffset(_current);
        // 二分搜尋，唔好每 100ms 由頭線性掃成首歌詞
        int idx = -1, lo = 0, hi = _lyricLines.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            double t = _lyricLines[mid].TimeSecs;
            if (t >= 0 && t <= pos) { idx = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        if (idx == _activeLyricIndex && !force) return;
        int prevIdx = _activeLyricIndex;
        // 改延遲／重播同一首會先將 _activeLyricIndex 設 -1 再 force
        // 更新，淨清 prevIdx 嗰行會漏清舊高亮行：每撳一次 +0.5 秒
        // 高亮行向前移一格、舊嗰行橙色留低，撳多幾次成版都係
        // 橙色。呢度只喺高亮行變／force 先行到，清晒新行以外
        // 所有 IsActive，保證同一時間得一行高亮。
        for (int i = 0; i < _lyricLines.Count; i++)
            if (i != idx && _lyricLines[i].IsActive)
                _lyricLines[i].IsActive = false;
        _activeLyricIndex = idx;
        if (idx >= 0)
        {
            _lyricLines[idx].IsActive = true;
            // 照舊版：自然唱到新行先閃光暈，跳轉（seek/切歌/開面板，
            // force 或跳過 8 行）唔閃；上一行光暈唔截斷，淡完自己清。
            bool jumped = force || prevIdx < 0 || Math.Abs(idx - prevIdx) > 8;
            if (!jumped) PlayLyricGlow(idx);
            // 跟隨捲動開關（預設開）：熄咗唔自動捲，用戶自己捲；
            // 高亮照跟。舊版冇消費端，熄咗照捲。
            // force（開返右欄/seek/載入完成）即刻對位，唔等下一行；
            // 跟隨捲動熄咗都一樣，開面板要見到當前行。
            if (force || LyricsFollowSetting)
            {
                if (_lyricsVisible)
                    CenterLyricLine(LyricsList, idx, instant: force,
                        respectFollow: !force);
                if (_fullscreen)
                    CenterLyricLine(FsLyricsList, idx, instant: force,
                        respectFollow: !force);
            }
        }
        else if (force)
        {
            // 未唱到第一行／純文字歌詞冇目前行：捲返頂。
            // 舊版淨係右欄載入嗰陣 ScrollIntoView 第一行，
            // 全螢幕清單保留上一首捲到邊就停喺邊。
            if (_lyricsVisible) ScrollLyricsToTop(LyricsList);
            if (_fullscreen) ScrollLyricsToTop(FsLyricsList);
        }
    }

    private void ScrollLyricsToTop(ListBox list)
    {
        // 取消進行中嘅平滑捲動／置中重試，唔好捲頂之後
        // 俾舊動畫逐幀拉返去舊位置。
        _lyricScrollGen[list] =
            _lyricScrollGen.TryGetValue(list, out int g) ? g + 1 : 1;
        FindScrollViewer(list)?.ScrollToVerticalOffset(0);
    }

    // 置中目前行。每次新請求先升世代，取消同一清單進行中嘅
    // 平滑捲動同重試鏈：舊版即時置中冇升世代，上一首／上一行
    // 嘅平滑捲動會喺置中之後繼續逐幀覆寫捲動位置，將清單拉
    // 返去舊目標（載入完成嗰下最易中招，睇落跳返開頭）。
    // respectFollow：自然唱到新行嘅跟隨捲動，用戶中途取消
    // 同步就即刻停；force 對位（載入完成／開面板／seek）唔受
    // 跟隨開關影響，照舊即刻見到目前行。
    private void CenterLyricLine(ListBox list, int idx,
        bool instant = false, bool respectFollow = false)
    {
        int gen = _lyricScrollGen.TryGetValue(list, out int g) ? g + 1 : 1;
        _lyricScrollGen[list] = gen;
        CenterLyricLineCore(list, idx, instant, respectFollow,
            gen, attempt: 0, expectedOffset: null);
    }

    private void CenterLyricLineCore(ListBox list, int idx,
        bool instant, bool respectFollow, int gen, int attempt,
        double? expectedOffset)
    {
        if (respectFollow && !LyricsFollowSetting) return;
        var sv = FindScrollViewer(list);
        // 開返右欄嗰陣欄寬仲動畫緊、行未實體化、viewport 係 0；
        // 載入完成嗰陣目前行喺中段，虛擬化清單未實現嗰行容器。
        // ScrollIntoView 令佢實現，再重試量實際位置置中。
        // 舊版淨係 instant 先重試：重試期間唱到下一行、改行
        // 平滑置中嗰陣容器未實現，就淨係貼邊顯示唔置中。
        if (sv == null || sv.ViewportHeight <= 0
            || list.ItemContainerGenerator.ContainerFromIndex(idx)
                is not FrameworkElement el)
        {
            if (idx >= 0 && idx < _lyricLines.Count)
                list.ScrollIntoView(_lyricLines[idx]);
            ScheduleLyricCenterRetry(list, idx, respectFollow,
                gen, attempt, expectedOffset: null);
            return;
        }
        double from = sv.VerticalOffset;
        // 校正輪次：我哋捲完之後位置俾人改過（用戶自己捲／
        // 其他捲動接手）就唔好再拉返，免同用戶爭。
        if (expectedOffset is double expected
            && Math.Abs(from - expected) > 2)
            return;
        double y = el.TranslatePoint(new Point(0, 0), sv).Y
                 + from
                 - sv.ViewportHeight / 2 + el.ActualHeight / 2;
        double target = Math.Round(Math.Max(0, y));
        if (instant)
        {
            // 即刻對位，唔行 450ms 平滑捲動。捲完要校正幾輪：
            // 虛擬化清單行高唔一（長行摺行），未實現嘅行用估算
            // 高度計位置，捲過去實現咗新行之後實際位置會漂移，
            // 淨捲一次有時目前行唔喺中間甚至出咗畫面，之後
            // idx 冇變就冇人再對位。校正到置中穩定先停，
            // 最多跟重試上限一齊封頂，唔無限追。
            if (Math.Abs(target - from) >= 1)
                sv.ScrollToVerticalOffset(target);
            bool centered = Math.Abs(target - from) < 2;
            // 尾段捲到盡都置唔到中（下面冇咁多行）：捲唔郁
            // 就唔好校正到上限，試幾輪確認唔係漂移就停。
            bool clamped = Math.Abs(sv.VerticalOffset - from) < 1;
            if ((!centered && !(clamped && attempt >= 3))
                || attempt < 3)
                ScheduleLyricCenterRetry(list, idx, respectFollow,
                    gen, attempt,
                    expectedOffset: sv.VerticalOffset);
            return;
        }
        if (Math.Abs(target - from) < 2) return;
        // 時長經 Motion：animSpeed<1 拉長到 450/Speed，曲線行足
        // 全程。舊版固定 450ms 完、EaseOld 內部再乘 Speed，
        // Speed=0.5 嗰陣曲線只行到一半就跳去終值（尾段跳）。
        double durationMs = Motion.DurationMs(450);
        if (durationMs <= 0)
        {
            // 動畫熄咗即時對位，照行上面校正輪次，唔好淨捲一次
            // 俾虛擬化估算漂移走。
            CenterLyricLineCore(list, idx, instant: true,
                respectFollow, gen, attempt, expectedOffset: null);
            return;
        }
        // RenderingTime 同幀同步：DateTime.UtcNow 約 15.6ms 粒度，
        // 歌詞置中捲動會幾幀唔郁跟住跳一格（同欄寬動畫之前
        // 震嘅成因一樣）。逐幀 dt 上限 33ms，幀遲到唔瞬移。
        TimeSpan? lastFrame = null;
        double elapsed = 0;
        EventHandler? handler = null;
        handler = (_, args) =>
        {
            if (!_lyricScrollGen.TryGetValue(list, out int cur) || cur != gen
                || (respectFollow && !LyricsFollowSetting))
            {
                CompositionTarget.Rendering -= handler;
                return;
            }
            var now = ((RenderingEventArgs)args).RenderingTime;
            if (lastFrame.HasValue)
                elapsed += Math.Min(
                    (now - lastFrame.Value).TotalMilliseconds, 33);
            lastFrame = now;
            double t = elapsed / durationMs;
            if (t >= 1)
            {
                CompositionTarget.Rendering -= handler;
                sv.ScrollToVerticalOffset(target);
                return;
            }
            sv.ScrollToVerticalOffset(Math.Round(
                from + (target - from) * EaseTension(Math.Clamp(t, 0, 1))));
        };
        CompositionTarget.Rendering += handler;
    }

    private void ScheduleLyricCenterRetry(ListBox list, int idx,
        bool respectFollow, int gen, int attempt,
        double? expectedOffset)
    {
        if (attempt >= 16) return;
        _ = System.Threading.Tasks.Task.Delay(40).ContinueWith(
            _ => Dispatcher.BeginInvoke(new Action(() =>
            {
                // 世代俾新請求升咗（切歌／seek／唱到下一行／
                // 捲頂）或者目前行已經唔係呢行，舊重試作廢。
                if (!_lyricScrollGen.TryGetValue(list, out int cur)
                    || cur != gen || idx != _activeLyricIndex)
                    return;
                // 重試一律即時對位：ScrollIntoView 已經跳咗去
                // 嗰行附近，唔使再平滑行一次。
                CenterLyricLineCore(list, idx, instant: true,
                    respectFollow, gen, attempt + 1, expectedOffset);
            })));
    }
}
