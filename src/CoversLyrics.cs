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
    // 來源次序：釘選封面 > DB cover_path > 內嵌封面 > 同 folder 圖
    // > 上層專輯根目錄圖。同 folder 圖優先 cover/folder/front/album
    // 命名；上層只睇 cover/folder/front 等封面命名，而且歌曲要喺
    // Disc/CD 等子資料夾入面，或者上層資料夾名對得上專輯名，
    // 先當上層係專輯根目錄——唔係收藏/歌手根目錄有張 cover.jpg
    // 就亂套落成批唔同專輯（截圖嗰種 Disc 1/Disc 2/Scans 同層
    // 放 cover.jpg 之前就係咁讀唔到）。
    // 縮圖快取放自己 AppData，唔寫歌曲資料夾；清單虛擬化，行顯示先載入。
    // 每首歌用返自己封面，唔共用同專輯第一首載入嗰張：同專輯
    // 每首內嵌圖可以唔同（Disc 2 每首一個角色圖嗰種），之前
    // group 快取排喺自己來源之前，成張專輯俾第一首嗰張蓋晒。
    // 同專輯 donor 只係自己來源全部冇/解唔到先做後備。

    // 逐首路徑做鍵：每首自己一張縮圖，唔同專輯組員共用物件。
    private static readonly Dictionary<string, BitmapImage> _coverCache = new();
    // 負快取：搵唔到封面嘅歌記低，唔好每次行回收/捲動/預載都重新
    // 掃 donor、逐首 TagLib 開檔、列 folder——舊版冇負快取，冇封面
    // 嘅專輯係背景 CPU/磁碟風暴主因，成個程式跟住 lag。
    private static readonly HashSet<string> _coverMissing = new();
    // folder 圖清單按目錄快取，唔好每首歌都 Directory.GetFiles
    private static readonly Dictionary<string,
        (DateTime DirTime, List<string> Images)> _folderImagesCache = new();
    private readonly HashSet<string> _coverLoading = new();
    // 釘選/取消釘選失效世代（per-path / per-album-key）：載入
    // 中途失效嗰陣，舊載入完成唔可以再寫快取/thumb/UI 令舊
    // 封面復活。失效時 bump，寫入前核對世代。
    private readonly object _coverGenLock = new();
    private readonly Dictionary<string, int> _coverGenByPath = new();
    private readonly Dictionary<string, int> _albumCoverGenByKey = new();
    // 載入中俾失效重排嗰啲：loading 集合擋住即刻重載，記低
    // 待重載（連世代），舊載入收尾先再排，唔好唔見咗。
    private readonly Dictionary<string, (Track Track, int Gen)>
        _coverReloadPending = new();
    private readonly Dictionary<string, (AlbumBlock Block, int Gen)>
        _albumCoverReloadPending = new();

    private int CoverGen(string path)
    {
        lock (_coverGenLock)
            return _coverGenByPath.TryGetValue(path, out int g) ? g : 0;
    }

    private int BumpCoverGen(string path)
    {
        lock (_coverGenLock)
        {
            int g = (_coverGenByPath.TryGetValue(path, out int old)
                ? old : 0) + 1;
            _coverGenByPath[path] = g;
            return g;
        }
    }

    private int AlbumCoverGen(string key)
    {
        lock (_coverGenLock)
            return _albumCoverGenByKey.TryGetValue(key, out int g) ? g : 0;
    }

    private int BumpAlbumCoverGen(string key)
    {
        lock (_coverGenLock)
        {
            int g = (_albumCoverGenByKey.TryGetValue(key, out int old)
                ? old : 0) + 1;
            _albumCoverGenByKey[key] = g;
            return g;
        }
    }
    // 並發 2：封面解碼係 CPU 重工作，4 條同時解大圖會搶晒核心
    private static readonly System.Threading.SemaphoreSlim _coverGate = new(2, 2);
    private int _preloadGeneration;

    private void ClearCoverNegative(Track t)
    {
        lock (_coverCache)
        {
            _coverMissing.Remove(t.Path);
            string? dir = Path.GetDirectoryName(t.RealPath);
            if (dir != null)
                lock (_folderImagesCache)
                {
                    _folderImagesCache.Remove(dir);
                    // 上層 cover.jpg 新加/換咗都要重掃，唔係右鍵
                    // 重試仲用返舊清單，永遠讀唔到新圖。
                    string? parent = Directory.GetParent(dir)?.FullName;
                    if (parent != null) _folderImagesCache.Remove(parent);
                }
        }
    }

    // 釘選/清除釘選後：記憶體快取、負快取、縮圖檔、512 快取
    // 全部失效，唔係縮圖檔命中會一直返舊圖（釘咗冇反應主因）。
    // 每首封面唔共用，失效淨清呢首自己；目前歌係呢首就連
    // 大封面/主色/SMTC 檔/Discord 一齊強制更新，唔係三處繼續
    // 顯示舊圖（Discord 去重 key 冇變會擋重送）。專輯區塊大
    // 封面可能用咗呢首做來源，下面照失效重載。
    internal void InvalidateCoverCaches(Track t)
    {
        // 釘選封面變咗，合輯拆單曲判定要跟新封面重掃。
        ClearSplitAlbumDecisions(t);
        var members = new List<Track> { t };
        foreach (var m in members)
        {
            BumpCoverGen(m.Path);
            lock (_coverCache) _coverCache.Remove(m.Path);
            lock (_cover512Cache)
            {
                _cover512Cache.Remove(m.Path);
                // 在途 512 載入唔好再俾新請求 join 返舊圖；
                // 舊 task 完成嗰陣世代核對會擋住寫快取。
                _cover512InFlight.Remove(m.Path);
            }
            ClearCoverNegative(m);
            InvalidateAccentCacheFor(m);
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
        // 專輯大封面快取/區塊都要失效，唔係釘選完專輯頁仲舊圖
        var albumReload = new List<AlbumBlock>();
        lock (_albumCoverCache)
        {
            foreach (var block in _albumBlocks.Concat(_sidebarAlbums))
                if (block.Tracks.Any(members.Contains))
                {
                    BumpAlbumCoverGen(block.Key);
                    block.CoverLarge = null;
                    _albumCoverCache.Remove(block.Key);
                    _albumCoverMissing.Remove(block.Key);
                    albumReload.Add(block);
                }
        }
        // 專輯封面即刻重載（載入中就入待重載，舊載入收尾再排）
        foreach (var block in albumReload)
            _ = EnsureAlbumCoverAsync(block);
        // 呢首縮圖即刻重載（清單行/清單拼貼唔使等捲動先更新）
        foreach (var m in members)
            if (!m.IsMissing) _ = EnsureCoverAsync(m);
        if (_current != null && members.Contains(_current))
        {
            _largeCoverTrack = null;
            // 清除釘選/換封面即刻清走大封面出佔位等重載，
            // 唔好重載結果係冇封面嗰陣仲留住舊圖。
            ClearLargeCoverImages();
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
    private readonly object _coverGroupsLock = new();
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
        bool first;
        lock (_coverGroupsLock)
        {
            if (_coverGroupsStamp == stamp) return;
            first = _coverGroupsStamp == null;
            _coverGroupsStamp = stamp;
            _coverGroups = null;
        }
        if (first) return; // 首次未建組，唔使清負快取
        lock (_coverCache) _coverMissing.Clear();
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
            // 歌手入鍵（有歌手先）：同 folder 同專輯名但唔同
            // 歌手係唔同專輯，donor 封面唔好互相套。未知/合輯
            // 歌手唔入鍵，照同組互補。
            string artist = NormalizeAlbumText(t.Artist ?? "");
            if (artist is "未知歌手" or "未知藝人" or "unknown"
                or "unknown artist" or "various artists" or "various")
                artist = "";
            key = dir + "\n" + album
                + (artist.Length > 0 ? "\n" + artist : "");
        }
        lock (_groupKeyCache) _groupKeyCache[t.Path] = key;
        return key;
    }

    private List<Track> CoverDonors(string groupKey, Track exclude)
    {
        // 同專輯分組索引建一次重用，唔好每次全庫掃描；庫有增刪/
        // 刷新就由 EnsureCoverGroupsCurrent 清走重建。索引要喺
        // 本地建好先一次過發布：舊版先將空 dict 塞入欄位再逐個
        // 填，並發讀到半成品會當冇 donor 寫負快取，成組永久空白。
        for (int attempt = 0; attempt < 2; attempt++)
        {
            EnsureCoverGroupsCurrent();
            Dictionary<string, List<Track>>? groups;
            (int, Track?, Track?)? stamp;
            lock (_coverGroupsLock)
            {
                groups = _coverGroups;
                stamp = _coverGroupsStamp;
            }
            if (groups == null)
            {
                List<Track> snapshot;
                try { snapshot = _all.ToList(); }
                catch { return new List<Track>(); }
                var built = new Dictionary<string, List<Track>>();
                foreach (var t in snapshot)
                {
                    string? k = CoverGroupKey(t);
                    if (k == null) continue;
                    if (!built.TryGetValue(k, out var list))
                        built[k] = list = new List<Track>();
                    list.Add(t);
                }
                lock (_coverGroupsLock)
                {
                    if (_coverGroups != null)
                        groups = _coverGroups;
                    else if (_coverGroupsStamp == stamp)
                    {
                        _coverGroups = built;
                        groups = built;
                    }
                    // stamp 期間變咗（庫增刪）：唔發布舊索引，
                    // 迴圈重建一次。
                }
                if (groups == null) continue;
            }
            return groups.TryGetValue(groupKey, out var donors)
                ? donors.Where(t => t != exclude && !t.IsMissing).ToList()
                : new List<Track>();
        }
        return new List<Track>();
    }

    // thumbs-v2：舊版快取可能存低解唔到/空白縮圖，換目錄即失效重建。
    private static string ThumbDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native", "thumbs-v2");

    // CoverThumb LRU：顯示過嘅歌逐首留住縮圖，捲一萬首就
    // 一萬張（約 185MB）。封頂 256，逐出最耐冇顯示嗰啲
    // （目前歌唔逐出），捲返去行回收會由 thumbs-v2 嘅
    // 68px jpg 重解，唔係開原檔。逐出時同步清 _coverCache
    // 同一張：兩邊各存一份引用、各自逐出互唔通知嗰陣，
    // union 可以疊到兩邊上限之和，白留幾 MB。
    private readonly LinkedList<Track> _coverThumbLru = new();
    private readonly Dictionary<Track, LinkedListNode<Track>>
        _coverThumbLruNodes = new();

    private void TouchCoverThumb(Track track)
    {
        if (track.CoverThumb == null) return;
        if (_coverThumbLruNodes.TryGetValue(track, out var node))
        {
            _coverThumbLru.Remove(node);
            _coverThumbLru.AddLast(node);
            return;
        }
        _coverThumbLruNodes[track] = _coverThumbLru.AddLast(track);
        while (_coverThumbLru.Count > 256)
        {
            var oldest = _coverThumbLru.First;
            if (oldest == null) break;
            if (oldest.Value == _current)
            {
                // 目前歌唔逐出：搬去尾，逐出下一個
                _coverThumbLru.Remove(oldest);
                _coverThumbLru.AddLast(oldest);
                oldest = _coverThumbLru.First;
                if (oldest == null || oldest.Value == _current) break;
            }
            _coverThumbLru.Remove(oldest);
            _coverThumbLruNodes.Remove(oldest.Value);
            var evicted = oldest.Value.CoverThumb;
            oldest.Value.CoverThumb = null;
            if (evicted != null)
                lock (_coverCache)
                {
                    if (_coverCache.TryGetValue(oldest.Value.Path,
                            out var cached)
                        && ReferenceEquals(cached, evicted))
                        _coverCache.Remove(oldest.Value.Path);
                }
        }
    }

    // 右鍵重試封面：強制重載縮圖（刪 thumb 檔+記憶體快取，
    // 唔好 thumb 存在就當成功唔重掃來源），清埋專輯大封面
    // 負快取，目前歌連大封面一齊重載。
    internal void RetryCover(Track t)
    {
        BumpCoverGen(t.Path);
        lock (_coverCache)
        {
            _coverCache.Remove(t.Path);
            _coverMissing.Remove(t.Path);
        }
        ClearCoverNegative(t);
        InvalidateAccentCacheFor(t);
        try
        {
            string thumbPath = Path.Combine(ThumbDir,
                Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(t.Path)))[..24] + ".jpg");
            if (File.Exists(thumbPath)) File.Delete(thumbPath);
        }
        catch { /* 刪唔到下次載入驗證重建 */ }
        t.CoverThumb = null;
        lock (_albumCoverCache)
        {
            foreach (var block in _albumBlocks.Concat(_sidebarAlbums))
                if (block.Tracks.Contains(t))
                    _albumCoverMissing.Remove(block.Key);
        }
        foreach (var block in _albumBlocks.Concat(_sidebarAlbums))
            if (block.Tracks.Contains(t) && block.CoverLarge == null)
                _ = EnsureAlbumCoverAsync(block);
        _ = EnsureCoverAsync(t);
        if (_current == t)
        {
            _largeCoverTrack = null;
            _ = LoadLargeCoverAsync(t);
        }
    }

    private void CoverImage_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image img && img.DataContext is Track t)
        {
            TouchCoverThumb(t);
            _ = EnsureCoverAsync(t);
        }
    }

    // 虛擬化行回收：容器換咗歌（DataContext 變）但 Loaded 唔會再觸發，
    // 舊版只靠 Loaded 觸發載入，回收行就會一直空白。DataContext 一變即載。
    private void CoverImage_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is Track t)
        {
            TouchCoverThumb(t);
            _ = EnsureCoverAsync(t);
        }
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

    // 縮圖載好/快取命中嗰陣，目前歌底欄細封面即刻跟返：
    // 切歌嗰下 CoverThumb 未載好係 null 出佔位，之後快取命中
    // 之前淨係寫 CoverThumb 唔寫 NowCoverImage，底欄同迷你窗
    // 會一直停喺佔位。面板/全螢幕大封面由 LoadLargeCoverAsync
    // 原來源解碼，唔好用縮圖覆寫（會 blur）。
    private void SyncNowCoverThumb(Track track, BitmapImage bmp,
        int coverGen = -1)
    {
        if (DisplayTrack != track) return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            // 失效世代過期（釘選/取消釘選後舊載入遲到）唔寫 UI
            if (DisplayTrack == track
                && (coverGen < 0 || CoverGen(track.Path) == coverGen))
            {
                NowCoverImage.Source = bmp;
                RefreshPlayerAccent();
            }
        });
    }

    private async System.Threading.Tasks.Task EnsureCoverAsync(Track track,
        int generation = -1)
    {
        if (track.CoverThumb != null || track.IsMissing) return;
        int coverGen = CoverGen(track.Path);
        EnsureCoverGroupsCurrent(); // 庫增刪後負快取先清，唔好擋新歌封面
        lock (_coverCache)
        {
            if (_coverMissing.Contains(track.Path)) return;
        }
        // 快取命中即顯示，唔經背景讀檔
        lock (_coverCache)
        {
            if (_coverCache.TryGetValue(track.Path, out var hit))
            {
                if (CoverGen(track.Path) != coverGen) return;
                // 真 LRU：命中搬去尾，唔好捲返去睇過嘅歌照樣
                // 俾新載入逐出（之前係 FIFO，上限縮細會傷命中率）。
                _coverCache.Remove(track.Path);
                _coverCache[track.Path] = hit;
                track.CoverThumb = hit;
                TouchCoverThumb(track);
                SyncNowCoverThumb(track, hit, coverGen);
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
            if (!_coverLoading.Add(track.Path))
            {
                // 載入中重排（尤其失效後）：記低待重載，舊載入
                // 收尾再排，唔好俾 loading 集合吞咗新請求。
                lock (_coverGenLock)
                    _coverReloadPending[track.Path] = (track, coverGen);
                return;
            }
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
            BitmapImage? bmp;
            try { bmp = await System.Threading.Tasks.Task.Run(
                () => LoadCoverThumb(track, coverGen)); }
            finally { _coverGate.Release(); }
            // 世代過期：舊圖唔寫 UI（失效重排喺 finally 處理）
            if (bmp != null && CoverGen(track.Path) == coverGen)
            {
                track.CoverThumb = bmp;
                TouchCoverThumb(track);
                SyncNowCoverThumb(track, bmp, coverGen);
            }
        }
        catch (Exception ex)
        {
            if (CoverGen(track.Path) == coverGen)
                track.CoverDiag = $"封面載入失敗：{ex.Message}";
        }
        finally
        {
            lock (_coverLoading) _coverLoading.Remove(track.Path);
            (Track Track, int Gen)? pending = null;
            lock (_coverGenLock)
            {
                if (_coverReloadPending.TryGetValue(track.Path, out var hit))
                {
                    pending = hit;
                    _coverReloadPending.Remove(track.Path);
                }
            }
            if (pending is { } again)
                _ = EnsureCoverAsync(again.Track);
        }
    }

    private BitmapImage? LoadCoverThumb(Track track, int coverGen)
    {
        bool StillCurrent() => CoverGen(track.Path) == coverGen;
        string key = track.Path;
        string? groupKey = CoverGroupKey(track);
        lock (_coverCache)
        {
            if (_coverCache.TryGetValue(key, out var cached))
            {
                _coverCache.Remove(key);
                _coverCache[key] = cached; // 命中搬尾，真 LRU
                return cached;
            }
        }
        var notes = new List<string>();
        BitmapImage? result = null;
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
                    .Concat(FolderImageCandidates(track))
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
                result = TryMakeThumb(bytes, thumbPath, label, notes,
                    StillCurrent);
                if (result != null) break;
            }
        }
        // 自己來源全部冇/解唔到，先借同專輯 donor 做後備；
        // 有自己內嵌圖嘅歌永遠唔會行到呢度俾人哋嗰張蓋住。
        if (result == null && groupKey != null)
        {
            var donors = CoverDonors(groupKey, track)
                .OrderByDescending(t => t.CoverThumb != null
                    && string.IsNullOrEmpty(t.PinnedCover))
                .ThenByDescending(t => !string.IsNullOrEmpty(t.CoverPath));
            foreach (var donor in donors)
            {
                // donor 縮圖可能係佢釘選封面：唔套落另一首
                if (donor.CoverThumb != null
                    && string.IsNullOrEmpty(donor.PinnedCover))
                {
                    result = donor.CoverThumb;
                    notes.Add($"來源：同專輯共用（{donor.Title}）");
                    break;
                }
                foreach (var (label, bytes) in CoverCandidates(
                             donor, includePinned: false))
                {
                    result = TryMakeThumb(bytes, thumbPath,
                        $"同專輯共用（{donor.Title}）· {label}", notes,
                        StillCurrent);
                    if (result != null) break;
                }
                if (result != null) break;
            }
        }
        if (!StillCurrent()) return null; // 失效後舊結果唔寫任何快取
        track.CoverDiag = result != null
            ? "封面" + string.Join("；", notes)
            : "封面找不到：" + (notes.Count > 0 ? string.Join("；", notes) : "無釘選/DB/內嵌/folder 圖，同專輯亦無");
        lock (_coverCache)
        {
            if (!StillCurrent()) return null;
            if (result != null)
            {
                _coverCache.Remove(key);
                _coverCache[key] = result;
                while (_coverCache.Count > 256)
                    _coverCache.Remove(_coverCache.Keys.First());
                _coverMissing.Remove(key);
            }
            else
            {
                // 記低呢首搵唔到，之後唔再重掃；右鍵該行可清
                // 負快取重試。唔寫成組負快取擋住同專輯其他歌，
                // 人哋可能有自己內嵌圖。
                if (_coverMissing.Count > 5000) _coverMissing.Clear();
                _coverMissing.Add(key);
            }
        }
        return result;
    }

    // 解碼驗證＋存縮圖：解唔到回 null 俾呼叫方試下一個來源，唔拋例外中斷成條鏈。
    private static BitmapImage? TryMakeThumb(byte[]? bytes, string thumbPath,
        string label, List<string> notes, Func<bool>? stillCurrent = null)
    {
        if (bytes == null || bytes.Length == 0) return null;
        try
        {
            Directory.CreateDirectory(ThumbDir);
            // 唯一 temp 名：並發同專輯多首寫同一 thumb 唔互相踩
            string tmp = thumbPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            SaveThumbnail(bytes, tmp, 96);
            // 失效世代過期：唔好將舊 thumb 搬返去蓋住失效刪除
            if (stillCurrent != null && !stillCurrent())
            {
                try { File.Delete(tmp); } catch { }
                return null;
            }
            File.Move(tmp, thumbPath, overwrite: true);
            var bmp = LoadBitmap(thumbPath, 68);
            if (bmp.PixelWidth <= 0) throw new InvalidOperationException("縮圖尺寸為零");
            notes.Add($"來源：{label}");
            return bmp;
        }
        catch (Exception ex)
        {
            notes.Add($"{label} 解碼失敗（{ex.GetType().Name}）");
            return null;
        }
    }

    // 封面候選來源（按次序）：釘選 > DB cover_path > 內嵌（全部圖，封面優先）
    // > 同 folder／上層專輯根目錄圖（評分揀選）。每個候選獨立，失敗逐個 fallback。
    // includePinned=false 用喺 donor：釘選係逐首指定，唔可以
    // 套落同專輯另一首歌。
    private static IEnumerable<(string Label, byte[] Bytes)> CoverCandidates(
        Track track, bool includePinned = true)
    {
        foreach (var (label, p) in new[]
                 {
                     ("釘選封面", includePinned ? track.PinnedCover : null),
                     ("DB 封面", track.CoverPath),
                 })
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
        string? ownDir = Path.GetDirectoryName(track.RealPath);
        foreach (string imgPath in FolderImageCandidates(track))
        {
            byte[]? bytes = null;
            try { bytes = File.ReadAllBytes(imgPath); } catch { }
            if (bytes is { Length: > 0 })
                yield return (Path.GetDirectoryName(imgPath) == ownDir
                    ? $"folder 圖 {Path.GetFileName(imgPath)}"
                    : $"上層 folder 圖 {Path.GetFileName(imgPath)}", bytes);
        }
    }

    // folder 圖評分：封面命名優先，避開背面/小冊子/碟面；
    // 多張圖唔再直接放棄（舊版多張唔估係空白主因之一），
    // 同分揀檔案較大嗰張（通常係封面原圖）。
    // 上層專輯根目錄：專輯資料夾入面分 Disc 1/Disc 2/Scans，
    // cover.jpg 放喺根目錄嗰種，歌曲自己嗰層冇圖，要上一層先有。
    // 把關兩重，免亂套：上層淨認 cover/folder/front 等封面命名
    // （唔掃任意圖），而且歌曲要喺 Disc/CD/格式子資料夾入面，
    // 或者上層資料夾名對得上專輯名，先當上層係專輯根目錄；
    // 收藏根目錄（例如 FLAC 資料夾）/歌手資料夾有張 cover.jpg
    // 唔會套落入面成批唔同專輯。上層封面命名分數低過同層同名
    // （同層有自己嗰張就用同層，碟面專屬封面唔俾根目錄蓋過），
    // 但高過同層背面/隨意圖（同層得 back.jpg 嗰陣用返根目錄封面）。
    private static readonly HashSet<string> CoverImageNames = new()
    {
        "cover", "folder", "front", "album", "artwork", "jacket",
        "coverart", "albumart", "frontcover",
    };

    // 單一目錄嘅圖檔清單（未評分）按目錄快取：評分結果跟專輯名
    // 有關（上層把關），唔可以成個結果按目錄快取，唔係同目錄
    // 唔同專輯會共用第一首嘅上層判定。
    private static List<string> FolderImages(string dir)
    {
        // 目錄修改時間驗證：加/刪/改名圖檔會改目錄時間，
        // 快取即失效重掃，唔好成個 session 用舊清單。
        DateTime dirTime;
        try { dirTime = Directory.GetLastWriteTimeUtc(dir); }
        catch { dirTime = DateTime.MinValue; }
        lock (_folderImagesCache)
        {
            if (_folderImagesCache.TryGetValue(dir, out var hit)
                && hit.DirTime == dirTime)
                return hit.Images;
        }
        string[] exts = { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };
        var images = Directory.GetFiles(dir)
            .Where(f => exts.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .ToList();
        lock (_folderImagesCache)
        {
            if (_folderImagesCache.Count > 2000) _folderImagesCache.Clear();
            _folderImagesCache[dir] = (dirTime, images);
        }
        return images;
    }

    // Disc/CD/格式子資料夾：上層先係專輯根目錄。
    private static bool IsAlbumSubfolder(string dirName)
    {
        string n = dirName.Trim().ToLowerInvariant();
        if (n is "flac" or "mp3" or "m4a" or "wav" or "ogg" or "aac"
            or "alac" or "bonus disc" or "extra disc" or "bonus cd")
            return true;
        return Regex.IsMatch(n,
            @"^[\(\[]?\s*(?:disc|disk|cd|part|vol(?:ume)?)\s*[-_#.]?\s*\d+(?:\s*(?:/|of)\s*\d+)?\s*[\)\]]?(?:\s*[-–—:].*)?$");
    }

    // 上層資料夾名對唔對得上專輯名（日期/歌手前綴都得，
    // 例如「[241023] 歌手 - 專輯名 [初回限定盤]」）。
    // 淨留文字數字嚟比，標點空格全形半形唔影響；專輯名太短
    // （少過 4 字）唔用呢招，免短名撞中收藏資料夾名亂套。
    private static bool ParentNameMatchesAlbum(string parentName, string album)
    {
        // 詞界比對：專輯名要喺上層名入面成詞出現，唔好子字串
        // 撞中（專輯 Love 撞入 Glovebox 之類收藏資料夾）。
        static string Words(string s)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char c in NormalizeAlbum(s))
                sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
            return " " + Regex.Replace(sb.ToString(), @"\s+", " ").Trim() + " ";
        }
        string albumWords = Words(album);
        if (albumWords.Trim().Length < 4) return false;
        return Words(parentName).Contains(albumWords);
    }

    private static List<string> FolderImageCandidates(Track track)
    {
        try
        {
            string? dir = Path.GetDirectoryName(track.RealPath);
            if (dir == null || !Directory.Exists(dir)) return new List<string>();
            int Score(string f)
            {
                string n = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                int score = 0;
                if (CoverImageNames.Contains(n)) score += 100;
                else if (n.Contains("cover") || n.Contains("front") || n.Contains("jacket")
                         || n.Contains("artwork") || n.Contains("album")) score += 60;
                if (n.Contains("back") || n.Contains("booklet") || n.Contains("disc")
                    || n.Contains("cd") || n.Contains("label") || n.Contains("inlay")
                    || n.Contains("obi") || n.Contains("spine")) score -= 80;
                return score;
            }
            var ranked = FolderImages(dir)
                .Select(f => (Path: f, Score: Score(f)))
                .ToList();
            string? parent = Directory.GetParent(dir)?.FullName;
            if (parent != null && Directory.Exists(parent)
                && (IsAlbumSubfolder(Path.GetFileName(dir))
                    || ParentNameMatchesAlbum(
                        Path.GetFileName(parent), track.Album)))
            {
                foreach (string f in FolderImages(parent))
                {
                    string n = Path.GetFileNameWithoutExtension(f)
                        .ToLowerInvariant();
                    if (CoverImageNames.Contains(n))
                        // 上層封面命名（100-50=50）要低過同層
                        // cover-ish 名（60），同層有自己嗰張就用
                        // 同層；但高過同層背面/隨意圖。
                        ranked.Add((f, Score(f) - 50));
                }
            }
            return ranked
                .OrderByDescending(x => x.Score)
                .ThenByDescending(x => { try { return new FileInfo(x.Path).Length; } catch { return 0L; } })
                .Take(6)
                .Select(x => x.Path)
                .ToList();
        }
        catch { return new List<string>(); }
    }

    private static void SaveThumbnail(byte[] bytes, string path, int maxSize)
    {
        // 解碼嗰陣就縮到約 2 倍縮圖尺寸，唔好全尺寸解 3000x3000
        // 原圖再縮——舊版每張封面都全解，CPU 成本高幾十倍。
        using var ms = new MemoryStream(bytes);
        var bmp = DecodeCapped(ms, maxSize * 2);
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
        int coverGen = CoverGen(track.Path);
        System.Threading.Tasks.Task<(byte[]? Jpeg, string Diag)> task = null!;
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
                        // 失效世代過期：舊 512 唔寫快取，唔移除
                        // 失效後新請求嘅 in-flight 記錄。
                        if (result != null
                            && CoverGen(track.Path) == coverGen)
                        {
                            // 逐出最舊一部分，唔好成個快取清晒集體重解。
                            // 上限 8 張：512 JPEG 每張約 40–90KB，
                            // Discord URL 快取已有 128 條避免重上載，
                            // bytes 只係 URL 過期/未上載先需要，
                            // 留最近 8 首就夠。
                            if (_cover512Cache.Count > 8)
                                foreach (string k in _cover512Cache.Keys
                                    .Take(2).ToList())
                                    _cover512Cache.Remove(k);
                            _cover512Cache[track.Path] = result;
                        }
                        if (_cover512InFlight.TryGetValue(track.Path,
                                out var current)
                            && ReferenceEquals(current, task))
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
            // donor 掃到搵到為止（唔淨頭 3 首就放棄）：有
            // CoverPath/縮圖嘅排先，釘選唔套落另一首。
            sources.AddRange(CoverDonors(gk, track)
                .OrderByDescending(t => !string.IsNullOrEmpty(t.CoverPath))
                .ThenByDescending(t => t.CoverThumb != null));
        foreach (var src in sources)
        {
            foreach (var (label, bytes) in CoverCandidates(
                         src, includePinned: src == track))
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
            // 輸出 512，解 768 已夠，唔全尺寸解；兩維都封頂
            var bmp = DecodeCapped(ms, 768);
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

    // 解碼兩維封頂：淨封寬嗰陣超高圖（100x20000）會全高解碼
    // 爆記憶體。先用 decoder 讀原尺寸，按比例計 decode 寬高。
    internal static BitmapImage DecodeCapped(Stream stream, int maxDim)
    {
        int srcW = 0, srcH = 0;
        try
        {
            long pos = stream.CanSeek ? stream.Position : 0;
            var decoder = BitmapDecoder.Create(stream,
                BitmapCreateOptions.DelayCreation,
                BitmapCacheOption.None);
            if (decoder.Frames.Count > 0)
            {
                srcW = decoder.Frames[0].PixelWidth;
                srcH = decoder.Frames[0].PixelHeight;
            }
            if (stream.CanSeek) stream.Position = pos;
        }
        catch { /* 讀唔到尺寸就淨封寬，照舊解 */ }
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        if (srcW > 0 && srcH > 0 && Math.Max(srcW, srcH) > maxDim)
        {
            double scale = (double)maxDim / Math.Max(srcW, srcH);
            bmp.DecodePixelWidth = Math.Max(1, (int)Math.Round(srcW * scale));
            bmp.DecodePixelHeight = Math.Max(1, (int)Math.Round(srcH * scale));
        }
        else if (srcW > maxDim || srcW == 0)
            bmp.DecodePixelWidth = maxDim;
        bmp.StreamSource = stream;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static BitmapImage LoadBitmap(string path, int decodeWidth)
    {
        using var fs = File.OpenRead(path);
        return DecodeCapped(fs, decodeWidth);
    }

    // ---------- 歌詞（本地優先，今批唔做在線搜尋） ----------
    // 次序跟舊版：中央歌詞資料夾 > 同名 .lrc/.txt > DB 快取（編輯過）> 內嵌。

    private List<LyricLine> _lyricLines = new();
    // _lyricLines 屬於邊首歌：切歌載入期間清單仲係上一首，
    // XP 歌詞條要核對先用亮起行，唔好顯示上一首行。
    private string? _lyricLinesTrackPath;
    private bool _lyricsVisible;
    // 右欄歌詞清單實際見唔見到：ui_V1 右欄展開，或者 ui_V2
    // 正在播放分頁（NowPanel 搬去中央，_lyricsVisible 仍然係
    // 右欄開關、可以係 false）。淨睇 _lyricsVisible 嗰陣 XP
    // 正在播放頁明明見到歌詞，載入俾當面板收起記 pending、
    // 切歌又唔捲返開始，要等開關右欄先郁。
    private bool LyricsPanelVisible => _lyricsVisible
        || (_uiVersion == 2 && _xpNowTab && _xpPane != "visualizer");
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
    // 今次開程式已經試升級過嘅純文字歌詞（路徑，任何來源）：
    // 每首每 session 試一次，搵唔到同步唔好每次播都再搜。
    private readonly HashSet<string> _plainCacheUpgradeTried =
        new(StringComparer.OrdinalIgnoreCase);
    // 目前歌線上搜尋進行中數量：預載下一首唔好同時上網衝
    // 請求俾 LRCLIB 限流，決定性查詢一俾 429 就出純文字。
    private int _lyricsOnlineSearchCount;
    private System.Threading.CancellationTokenSource? _lyricsLoadCts;
    // 親手重新搜尋進行中嘅歌路徑：之後任何一次非強制載入
    // （XP 切 pane、開迷你窗、掂設定開關、切歌返嚟）唔好
    // 取消佢——之前入口無條件取消，搜尋俾打斷、純文字顯示
    // 返出嚟、狀態列永久停喺「重新搜尋歌詞中…」，明明鏈
    // 本身搵到同步都出純文字。
    private string? _forceLyricsSearchPath;

    // 取消進行中線上搜尋（切歌/清除/新載入）：舊搜尋唔好繼續
    // 發請求同寫快取，跳歌快嗰陣唔好疊成堆搜尋。
    internal void CancelLyricsLoad()
    {
        _lyricsLoadCts?.Cancel();
        _lyricsLoadCts = null;
        _lyricsPreloadCts?.Cancel();
    }

    private void ClearActiveLyricHighlight()
    {
        _activeLyricIndex = -1;
        foreach (var line in _lyricLines)
            if (line.IsActive) line.IsActive = false;
    }

    // forceOnlineSearch：用戶親手重新搜尋。本地得純文字（內嵌/
    // 同名檔/DB）嗰陣平時唔上網，撳重新搜尋都係即刻返本地純文字，
    // 永遠搵唔到動態版；強制搜尋就照上網，搵到同步先換，
    // 搵唔到/得純文字就保留本地，唔降級。編輯版優先，唔覆蓋。
    private async System.Threading.Tasks.Task LoadLyricsAsync(
        Track track, bool forceOnlineSearch = false)
    {
        // 同一首歌親手重新搜尋進行中：非強制載入直接讓路，
        // 唔取消搜尋、唔顯示返本地純文字遮住結果。
        if (!forceOnlineSearch
            && _forceLyricsSearchPath != null
            && string.Equals(_forceLyricsSearchPath, track.Path,
                StringComparison.OrdinalIgnoreCase))
            return;
        if (!forceOnlineSearch)
        {
            await LoadLyricsCoreAsync(track, false);
            return;
        }
        _forceLyricsSearchPath = track.Path;
        try
        {
            await LoadLyricsCoreAsync(track, true);
        }
        finally
        {
            if (string.Equals(_forceLyricsSearchPath, track.Path,
                    StringComparison.OrdinalIgnoreCase))
                _forceLyricsSearchPath = null;
        }
    }

    private async System.Threading.Tasks.Task LoadLyricsCoreAsync(
        Track track, bool forceOnlineSearch)
    {
        // 新載入取消舊搜尋（包括面板收起淨記 pending 嗰種切歌）
        _lyricsLoadCts?.Cancel();
        var loadCts = new System.Threading.CancellationTokenSource();
        _lyricsLoadCts = loadCts;
        // 面板收起唔載歌詞（讀檔+解析+逐行入集合都係切歌成本），
        // 開面板嗰陣先載目前嗰首。迷你窗歌詞區開住都算要載，
        // 唔係主窗收起咗迷你窗展開都冇詞。用戶親手重新搜尋
        // 例外：面板收起都照搜（設定頁/右鍵選單撳嗰陣面板未必
        // 開住），唔好淨記 pending 將 force 旗標吞咗，之後開
        // 面板變返普通載入、本地純文字就永遠唔上網。
        if (!forceOnlineSearch
            && !LyricsPanelVisible && !_fullscreen && !_miniLyricsWanted)
        {
            _lyricsPendingTrack = track;
            return;
        }
        _lyricsPendingTrack = null;
        // 換咗另一首歌嘅歌詞：載入一開始就清高亮兼將右欄同
        // 全螢幕清單捲返頂（取消進行中平滑捲動/置中重試），
        // 唔等載入完成先郁。舊版淨係載入完成嗰下 force 對位：
        // 本地/預載詞載得快過音訊換入嗰陣，_current 仲係舊歌，
        // 對位用舊歌播到邊嘅時間計新歌歌詞，將新詞置中去
        // 中段；換入完成又冇再對位，之後 timer 見未唱到第一
        // 行（idx=-1）非 force 唔捲頂，跟隨同步熄咗又唔置中，
        // 就停喺舊位置唔跳返開始——「有時」唔跳就係呢個競態。
        // 同一首重新搜尋/升級唔重置，唔好唱到中段跳返開頭。
        bool newLyricsTrack = !string.Equals(
            _lyricLinesTrackPath, track.Path,
            StringComparison.OrdinalIgnoreCase);
        if (newLyricsTrack)
        {
            ClearActiveLyricHighlight();
            ResetLyricsScrollToStart();
        }
        int loadGen = ++_lyricsLoadGen;
        // 用戶清除過呢首歌詞：唔自動載入本地、唔線上搜尋，
        // 切歌返嚟/開面板/重開都照顯示找不到；親手重新搜尋、
        // 編輯儲存、手動載入先解除（Wiring/LyricsExtra 處理）。
        if (LyricsExtra.IsLyricsCleared(track))
        {
            _currentLyricsRaw = null;
            _currentLyricsRawPath = null;
            ClearActiveLyricHighlight();
            _lyricLines = new List<LyricLine>
                { new() { Text = "找不到歌詞" } };
            _lyricLinesTrackPath = track.Path;
            InvalidateXpLyricCache();
            ApplyLyricsFontSize();
            LyricsList.ItemsSource = _lyricLines;
            FsLyricsList.ItemsSource = _lyricLines;
            ResetLyricsScrollToStart();
            UpdateFormatPill();
            return;
        }
        ClearActiveLyricHighlight();
        RefreshLyricsOffsetLabel();
        // 親手重新搜尋唔用預載槽：槽入面可能係之前搜尋留低嘅
        // 純文字，中央快取已經有同步版都俾佢遮住，搜尋失敗/
        // 取消嗰陣又顯示返舊純文字。
        if (forceOnlineSearch)
            LyricsExtra.ClearPreloadedLyrics(track);
        string? localText;
        if (LyricsExtra.TryGetPreloadedLyrics(track, out string? pre, out _))
            localText = pre;
        else
            localText = await System.Threading.Tasks.Task.Run(
                () => ReadLyricsText(track));
        if (DisplayTrack != track || loadGen != _lyricsLoadGen) return; // 已切歌
        string? text = localText;
        bool localPlainOnly = !string.IsNullOrWhiteSpace(text)
            && !HasSyncedTimestamps(text);
        bool hasEdited = LyricsExtra.TryReadEditedLyrics(track) != null;
        // 純文字自動升級：本地得純文字嗰陣唔好鎖死首歌——
        // 無論純文字嚟自線上快取、中央無標記檔、同名檔、DB
        // 定內嵌，之前淨認線上快取標記嗰陣，其餘來源永遠唔
        // 上網，同步版明明搵得到都永久出純文字。而家再播嗰
        // 陣自動上網試一次（每 session 一次，背景行，先顯示
        // 本地純文字），搵到同步先換、搵唔到保留純文字，
        // 本地檔本身唔改寫（同步版入線上快取，讀取次序優先）。
        // 編輯版係用戶親手改嘅，唔掂；線上歌詞熄咗唔試，
        // 亦唔好食咗今次 session 嘅一次機會。
        // 「已試」只喺搜尋真正行完（得純文字/冇結果）先記：
        // 之前喺搜尋開始前就 Add，搜尋中途俾下一次載入取消
        // （切歌、重複載入同一首）就食咗今個 session 唯一
        // 一次升級機會，之後再播都唔上網，永久純文字。
        bool upgradePlainCache = localPlainOnly && !hasEdited
            && !forceOnlineSearch
            && AppSettings.Get("onlineLyrics") != "0"
            && !_plainCacheUpgradeTried.Contains(track.Path);
        if (localPlainOnly && hasEdited && !forceOnlineSearch)
            OnlineLyrics.NoteDiagnostics(
                $"「{track.Title}」目前係編輯版純文字歌詞，編輯版優先，"
                + "唔自動上網升級做同步版；要搵同步版請先處理編輯版。");
        if (DisplayTrack != track || loadGen != _lyricsLoadGen) return;
        // 親手重新搜尋：本地已有同步詞（可能係錯詞）都照上網，
        // 唔好 no-op；編輯版優先保留，唔搜尋唔覆蓋。
        bool searchRateLimited = false;
        bool searchFoundSynced = false;
        if ((string.IsNullOrWhiteSpace(text)
                || upgradePlainCache
                || (forceOnlineSearch && !hasEdited))
            && AppSettings.Get("onlineLyrics") != "0")
        {
            // 本地冇先上網：來源次序同嚴格配對跟舊版（OnlineLyrics），
            // 搜尋期間顯示狀態，搵到快取去中央歌詞資料夾，下次本地讀。
            // 自動升級嗰陣本地已有純文字，唔好遮住佢顯示搜尋中。
            if (upgradePlainCache)
            {
                // 先顯示本地純文字，背景升級搵到同步先換。
                var plainParsed = await System.Threading.Tasks.Task.Run(
                    () => ParseLyrics(text));
                if (DisplayTrack != track
                    || loadGen != _lyricsLoadGen) return;
                _lyricLines = plainParsed;
                _lyricLinesTrackPath = track.Path;
                LyricsList.ItemsSource = _lyricLines;
                FsLyricsList.ItemsSource = _lyricLines;
                // 換清單嗰下虛擬化 extent 變，offset 可能俾夾返
                // 去舊位；新歌中途顯示純文字都要由開始出。
                if (newLyricsTrack) ResetLyricsScrollToStart();
            }
            else
            {
                _lyricLines = new List<LyricLine>
                    { new() { Text = "線上搜尋歌詞中…" } };
                _lyricLinesTrackPath = null;
                LyricsList.ItemsSource = _lyricLines;
                FsLyricsList.ItemsSource = _lyricLines;
                if (newLyricsTrack) ResetLyricsScrollToStart();
            }
            // 目前歌搜尋優先：取消預載下一首嘅線上搜尋，唔好
            // 兩條鏈一齊衝請求俾限流；搜尋完下面會再預載返。
            CancelLyricsPreload();
            _lyricsOnlineSearchCount++;
            try
            {
                var (online, source, _, cacheable, rateLimited) =
                    await OnlineLyrics.SearchWithDiagnosticsAsync(
                        track, loadCts.Token);
                searchRateLimited = rateLimited;
                searchFoundSynced = HasSyncedTimestamps(online);
                if (DisplayTrack != track || loadGen != _lyricsLoadGen
                    || loadCts.IsCancellationRequested)
                {
                    // 已切歌唔顯示，但搵到嘅同步版照入預載槽同
                    // 寫快取，唔好成份結果丟棄，下次播又由零搜
                    // 過。弱證據（cacheable=false）唔寫中央快取，
                    // 但預載槽照入，切返嚟即刻顯示同步版。
                    if (searchFoundSynced)
                    {
                        LyricsExtra.SetPreloadedLyrics(
                            track, online!, source);
                        if (cacheable
                            && AppSettings.Get("lyricsCache") != "0")
                            _ = System.Threading.Tasks.Task.Run(
                                () => CacheOnlineLyrics(track, online!));
                    }
                    return;
                }
                // 本地已有純文字嗰陣，線上搵到同步先換；本地已有
                // 同步而親手重搜，線上同步先換（唔降級做純文字）；
                // 線上都係純文字就保留本地嗰份，唔寫快取遮住佢。
                if (!string.IsNullOrWhiteSpace(online)
                    && (string.IsNullOrWhiteSpace(text)
                        || HasSyncedTimestamps(online)))
                {
                    text = online;
                    // 預載槽同步更新：唔更新嘅話切歌返嚟讀返槽
                    // 入面舊純文字，啱啱搵到嘅同步版又唔見咗。
                    if (HasSyncedTimestamps(online))
                        LyricsExtra.SetPreloadedLyrics(
                            track, online, source);
                    else if (!rateLimited)
                        // 今次搜尋行完得純文字：今個 session 唔好
                        // 自動再搜同一首（親手重新搜尋照得）。
                        // 限流未行完唔記，下次再播再試。
                        _plainCacheUpgradeTried.Add(track.Path);
                    // 線上歌詞快取開關（預設開）：熄咗唔寫中央資料夾，
                    // 舊版呢度無條件寫，開關得個擺字。
                    // 弱證據後備照顯示唔寫快取，免毒快取
                    if (cacheable && AppSettings.Get("lyricsCache") != "0")
                        _ = System.Threading.Tasks.Task.Run(
                            () => CacheOnlineLyrics(track, online));
                }
                else if (!HasSyncedTimestamps(online) && !rateLimited)
                    // 線上行完得純文字/冇結果而保留本地：今個
                    // session 唔好自動再搜同一首轟炸來源，
                    // 親手重新搜尋仍然照搜。限流未行完唔記。
                    _plainCacheUpgradeTried.Add(track.Path);
            }
            catch (OperationCanceledException)
            {
                // 親手重新搜尋俾取消又冇新載入接手嗰陣，狀態列
                // 唔好永久停喺「重新搜尋歌詞中…」。
                if (forceOnlineSearch && DisplayTrack == track
                    && loadGen == _lyricsLoadGen)
                    StatusText.Text = "重新搜尋已取消，保留目前歌詞";
                return;
            }
            catch { /* 線上失敗照顯示找不到 */ }
            finally
            {
                _lyricsOnlineSearchCount--;
                // 目前歌搜尋完先預載下一首，請求唔重疊。
                if (_lyricsOnlineSearchCount == 0
                    && DisplayTrack == track)
                    _ = PreloadNextLyricsAsync(
                        PeekNext(auto: true, out _));
            }
        }
        if (DisplayTrack != track || loadGen != _lyricsLoadGen) return;
        _currentLyricsRaw = text;
        _currentLyricsRawPath = track.Path;
        // 解析+簡繁轉換背景做，唔喺 UI 線程逐行 Replace 幾千次
        var parsed = await System.Threading.Tasks.Task.Run(
            () => ParseLyrics(text));
        if (DisplayTrack != track || loadGen != _lyricsLoadGen) return;
        if (parsed.Count == 0)
            parsed.Add(new LyricLine { Text = "找不到歌詞" });
        // 一次過換清單（虛擬化 ListBox），唔逐行 Add 觸發通知；
        // 舊版 ItemsControl 非虛擬化，成首歌詞行全部實體化排版。
        _lyricLines = parsed;
        _lyricLinesTrackPath = track.Path;
        // 主面板載入新詞（編輯/線上/重新搜尋）後 XP cache 失效，
        // 面板收起嗰陣 XP 條唔好用返舊嗰份。
        InvalidateXpLyricCache();
        ApplyLyricsFontSize();
        LyricsList.ItemsSource = _lyricLines;
            FsLyricsList.ItemsSource = _lyricLines;
        // 載入完成對位要分清楚邊首播緊：
        // - 已經係目前歌（載得慢、線上搜尋等幾秒，首歌唱到
        //   中段先有詞）：直接 force 對目前行，唔好先捲去
        //   第一行再置中，置中一俾虛擬化估算/舊動畫干擾就
        //   停喺開頭；未唱到第一行/純文字就捲返頂。
        // - 仲預備緊未換入（本地/預載載得快）：_current 仲係
        //   舊歌，唔可以用舊歌時間計新歌歌詞置中去中段；
        //   先捲返頂清高亮，換入完成 FinishStartPlayback
        //   再按新歌實際位置 force 對位。
        if (_current == track)
            UpdateActiveLyric(force: true);
        else
        {
            ClearActiveLyricHighlight();
            ResetLyricsScrollToStart();
        }
        UpdateFormatPill();
        // 親手重新搜尋要有結果回覆，唔好狀態列永久停喺
        // 「重新搜尋歌詞中…」，用戶唔知搜完未、點解仲純文字。
        if (forceOnlineSearch && DisplayTrack == track)
            StatusText.Text = searchFoundSynced
                ? "已找到同步歌詞"
                : searchRateLimited
                    ? "歌詞來源限流，未搜完，稍後再重新搜尋"
                    : HasSyncedTimestamps(text)
                        ? "未找到更好版本，保留目前同步歌詞"
                        : "未找到同步歌詞，保留純文字";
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
                    // 內嵌歌詞大小上限：異常大嘅 tag 唔好成份入解析
                    return file.Tag.Lyrics.Length > 1_000_000
                        ? file.Tag.Lyrics[..1_000_000]
                        : file.Tag.Lyrics;
            }
            catch { }
        }
        return null;
    }

    // 有冇同步時間戳（≥2 個先算動態歌詞，單戳唔算）。
    private static bool HasSyncedTimestamps(string? text)
        => !string.IsNullOrEmpty(text)
           && Regex.Matches(text, @"\[\d+:\d+(?:[.:]\d+)?\]").Count >= 2;

    // 標記行整行剝：路徑入面有 ]（例如 [241023] 資料夾）嗰陣
    // 舊 regex 喺第一個 ] 截斷，剩低半截路徑當歌詞顯示。
    // 第一行成行係 [x-song-path:<路徑>] 先剝，尾 ] 為準；
    // 舊格式（標記唔喺行首）先退回 regex。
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
        // 清單唔屬於目前播緊嗰首（新歌詞載好但音訊未換入，
        // 或者換入咗但新詞未載好）：唔可以用目前歌時間計
        // 另一首嘅歌詞行，唔係新歌一開始就俾置中去中段、
        // 或者舊詞俾新歌時間亂亮。等載入/換入完成再對位。
        if (_lyricLinesTrackPath != null
            && !string.Equals(_lyricLinesTrackPath, _current.Path,
                StringComparison.OrdinalIgnoreCase))
            return;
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
                if (LyricsPanelVisible)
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
            // 兩張清單一齊捲（包括而家收起嗰張）：淨捲見到
            // 嗰張嘅話，之後開另一張又見返上一首停低嘅位置。
            ResetLyricsScrollToStart();
        }
    }

    // 右欄同全螢幕歌詞清單一齊捲返開始（迷你窗自己嗰張
    // 經 CenterMiniLyric 捲頂，見 Integrations）。
    private void ResetLyricsScrollToStart()
    {
        ScrollLyricsToTop(LyricsList);
        ScrollLyricsToTop(FsLyricsList);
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
