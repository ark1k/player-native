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
    private static readonly Dictionary<string, BitmapImage> _groupCoverCache = new();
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
    internal void InvalidateCoverCaches(Track t)
    {
        lock (_coverCache)
        {
            _coverCache.Remove(t.Path);
            string? gk = CoverGroupKey(t);
            if (gk != null) _groupCoverCache.Remove(gk);
        }
        lock (_cover512Cache) _cover512Cache.Remove(t.Path);
        ClearCoverNegative(t);
        t.CoverThumb = null;
        try
        {
            string thumbPath = Path.Combine(ThumbDir,
                Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(t.Path)))[..24] + ".jpg");
            if (File.Exists(thumbPath)) File.Delete(thumbPath);
        }
        catch { /* 刪唔到下次載入會驗證重建 */ }
    }

    public int CoverLoadingCount
    {
        get { lock (_coverLoading) return _coverLoading.Count; }
    }

    // 同 folder＋同專輯先共用封面，嚴格唔跨 folder／跨專輯。
    // 專輯字串先正規化（全形/半形、大小寫、多餘空格、尾隨碟號標記），
    // 免同一專輯因標籤寫法少少唔同分唔到組、補唔到圖。
    private static string NormalizeAlbum(string album)
    {
        string a = album.Normalize(System.Text.NormalizationForm.FormKC).Trim().ToLowerInvariant();
        a = Regex.Replace(a, @"\s+", " ");
        a = Regex.Replace(a, @"[\s\-–—]*[\(\[]?\s*(disc|disk|cd)\s*\d+\s*[\)\]]?\s*$", "");
        return a.Trim();
    }

    private static readonly Dictionary<string, string?> _groupKeyCache = new();
    private Dictionary<string, List<Track>>? _coverGroups;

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
        // 同專輯分組索引建一次重用，唔好每次全庫掃描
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
            if (gk != null && _groupCoverCache.TryGetValue(gk, out var groupHit))
            {
                track.CoverThumb = groupHit;
                return;
            }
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
        string thumbPath = Path.Combine(ThumbDir,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24] + ".jpg");
        // 快取縮圖要驗證：檔案存在唔代表解到，解唔到就刪走重新搵來源，
        // 舊版一見檔案存在就唔再試其他來源，爛快取會永久空白。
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
                if (_groupCoverCache.TryGetValue(groupKey, out var groupCached))
                {
                    result = groupCached;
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
                if (_coverCache.Count > 300) _coverCache.Clear();
                _coverCache[key] = result;
                _coverMissing.Remove(key);
                if (groupKey != null)
                {
                    if (_groupCoverCache.Count > 300) _groupCoverCache.Clear();
                    _groupCoverCache[groupKey] = result;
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
        List<(string, byte[])> embedded = new();
        try
        {
            using var file = TagLib.File.Create(track.RealPath);
            var pics = file.Tag.Pictures ?? Array.Empty<TagLib.IPicture>();
            foreach (var pic in pics
                         .OrderByDescending(p => p.Type == TagLib.PictureType.FrontCover))
            {
                // APIC 連結型（mime "-->"，data 係 URL）唔係圖，跳過
                if (pic.MimeType == "-->") continue;
                if (pic.Data?.Data is { Length: > 0 } data
                    && !System.Text.Encoding.ASCII.GetString(
                        data, 0, Math.Min(4, data.Length)).StartsWith("http"))
                    embedded.Add(($"內嵌封面（{pic.Type}）", data));
            }
        }
        catch { }
        foreach (var e in embedded) yield return e;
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

    private byte[]? GetCoverJpeg512(Track track)
        => GetCoverJpeg512WithDiag(track).Jpeg;

    // Discord 用：連來源診斷一齊回，失敗原因入設定診斷，唔再靜默空白。
    private (byte[]? Jpeg, string Diag) GetCoverJpeg512WithDiag(Track track)
    {
        lock (_cover512Cache)
        {
            if (_cover512Cache.TryGetValue(track.Path, out var hit) && hit != null)
                return (hit, "封面來源：512 快取");
        }
        // WPF DrawingVisual/RenderTargetBitmap 有線程親和性：背景
        // threadpool 線程直接做可能靜默拋例外，封面永遠上載唔到。
        // 專用 STA 線程做，唔阻塞 UI 都唔會出事。
        (byte[]? result, string diag) = RunOnSta(() => GetCoverJpeg512Core(track));
        if (result != null)
        {
            lock (_cover512Cache)
            {
                if (_cover512Cache.Count > 100) _cover512Cache.Clear();
                _cover512Cache[track.Path] = result;
            }
        }
        // 失敗唔入快取：舊版 null 都快取，第一次拎唔到就永遠冇封面
        return (result, diag);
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
            bmp.DecodePixelWidth = 1024; // 解碼即縮，唔全尺寸解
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
    private bool _lyricsVisible;
    private int _activeLyricIndex = -1;
    private readonly Dictionary<ListBox, int> _lyricScrollGen = new();

    private void LyricsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_uiVersion == 2 && !_fullscreen)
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

    private async System.Threading.Tasks.Task LoadLyricsAsync(Track track)
    {
        // 面板收起唔載歌詞（讀檔+解析+逐行入集合都係切歌成本），
        // 開面板嗰陣先載目前嗰首。
        if (!_lyricsVisible && !_fullscreen)
        {
            _lyricsPendingTrack = track;
            return;
        }
        _lyricsPendingTrack = null;
        _activeLyricIndex = -1;
        RefreshLyricsOffsetLabel();
        string? localText;
        if (LyricsExtra.TryGetPreloadedLyrics(track, out string? pre, out _))
            localText = pre;
        else
            localText = await System.Threading.Tasks.Task.Run(
                () => ReadLyricsText(track));
        if (_current != track) return; // 已切歌
        string? text = localText;
        if (string.IsNullOrWhiteSpace(text)
            && AppSettings.Get("onlineLyrics") != "0")
        {
            // 本地冇先上網：來源次序同嚴格配對跟舊版（OnlineLyrics），
            // 搜尋期間顯示狀態，搵到快取去中央歌詞資料夾，下次本地讀。
            _lyricLines = new List<LyricLine>
                { new() { Text = "線上搜尋歌詞中…" } };
            LyricsList.ItemsSource = _lyricLines;
            FsLyricsList.ItemsSource = _lyricLines;
            try
            {
                var (online, source, _) =
                    await OnlineLyrics.SearchWithDiagnosticsAsync(track);
                if (_current != track) return;
                if (!string.IsNullOrWhiteSpace(online))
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
        if (_current != track) return;
        _currentLyricsRaw = text;
        var parsed = ParseLyrics(text);
        if (parsed.Count == 0)
            parsed.Add(new LyricLine { Text = "找不到歌詞" });
        // 一次過換清單（虛擬化 ListBox），唔逐行 Add 觸發通知；
        // 舊版 ItemsControl 非虛擬化，成首歌詞行全部實體化排版。
        _lyricLines = parsed;
        ApplyLyricsFontSize();
        LyricsList.ItemsSource = _lyricLines;
            FsLyricsList.ItemsSource = _lyricLines;
        if (_lyricLines.Count > 0) LyricsList.ScrollIntoView(_lyricLines[0]);
        UpdateActiveLyric(force: true);
        UpdateFormatPill();
    }

    private static void CacheOnlineLyrics(Track track, string text)
    {
        try
        {
            string central = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Music Player", "lyrics");
            Directory.CreateDirectory(central);
            string Safe(string v) => string.Concat(v.Select(c =>
                Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
            string name = string.IsNullOrWhiteSpace(track.Artist)
                ? $"{Safe(track.Title)}.lrc"
                : $"{Safe(track.Artist)} - {Safe(track.Title)}.lrc";
            string path = Path.Combine(central, name);
            if (!File.Exists(path)) File.WriteAllText(path, text);
        }
        catch { /* 快取失敗唔阻顯示 */ }
    }

    private static string? ReadLyricsText(Track track)
    {
        // 0. 編輯/手動載入版（標記路徑相符，優先過一切）
        string? edited = LyricsExtra.TryReadEditedLyrics(track);
        if (!string.IsNullOrWhiteSpace(edited)) return edited;
        // 1. 中央歌詞資料夾
        try
        {
            string central = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Music Player", "lyrics");
            if (Directory.Exists(central))
            {
                string[] candidates =
                {
                    $"{track.Artist} - {track.Title}.lrc",
                    $"{track.Title}.lrc",
                };
                foreach (string name in candidates)
                {
                    string p = Path.Combine(central, name);
                    if (File.Exists(p)) return StripSongPathMarker(File.ReadAllText(p));
                }
            }
        }
        catch { }
        // 2. 同名 .lrc/.txt（CUE 分曲唔用整檔同名檔，免成張專輯歌詞套落分曲）
        if (track.CueStartSecs == null)
        {
            foreach (string ext in new[] { ".lrc", ".txt" })
            {
                try
                {
                    string p = Path.ChangeExtension(track.RealPath, ext);
                    if (File.Exists(p)) return File.ReadAllText(p);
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

    private static string StripSongPathMarker(string text)
        => Regex.Replace(text, @"\[x-song-path:[^\]]*\]\r?\n?", "");

    private static List<LyricLine> ParseLyrics(string? text)
    {
        var lines = new List<LyricLine>();
        if (string.IsNullOrWhiteSpace(text)) return lines;
        // 支援無換行 inline LRC：[00:01]第一句[00:05]第二句
        var matches = Regex.Matches(text, @"\[(\d+):(\d+(?:\.\d+)?)\]");
        if (matches.Count >= 2)
        {
            for (int i = 0; i < matches.Count; i++)
            {
                var m = matches[i];
                double t = int.Parse(m.Groups[1].Value) * 60
                         + double.Parse(m.Groups[2].Value,
                               System.Globalization.CultureInfo.InvariantCulture);
                int start = m.Index + m.Length;
                int end = i + 1 < matches.Count ? matches[i + 1].Index : text.Length;
                string content = text[start..end].Trim();
                // 同一句多個時間戳 [00:01][00:05]同一句：中間冇字嗰啲跳過，
                // 內容會喺最後一個時間戳出現；為咗重複段都高亮，空內容沿用下一段
                if (content.Length == 0)
                {
                    for (int j = i + 1; j < matches.Count; j++)
                    {
                        int s2 = matches[j].Index + matches[j].Length;
                        int e2 = j + 1 < matches.Count ? matches[j + 1].Index : text.Length;
                        content = text[s2..e2].Trim();
                        if (content.Length > 0) break;
                    }
                }
                if (content.Length > 0)
                    lines.Add(new LyricLine { TimeSecs = t, Text = LyricsExtra.ToTraditionalIfEnabled(content) });
            }
            return lines.OrderBy(l => l.TimeSecs).ToList();
        }
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length > 0 && !Regex.IsMatch(line, @"^\[(ti|ar|al|by|offset):"))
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
        if (prevIdx >= 0 && prevIdx < _lyricLines.Count)
            _lyricLines[prevIdx].IsActive = false;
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
            if (LyricsFollowSetting)
            {
                if (_lyricsVisible) CenterLyricLine(LyricsList, idx);
                if (_fullscreen) CenterLyricLine(FsLyricsList, idx);
            }
        }
    }

    private void CenterLyricLine(ListBox list, int idx)
    {
        var sv = FindScrollViewer(list);
        if (sv == null) return;
        // 行未實體化（跳好遠）先 ScrollIntoView；平時唔預跳，
        // 直接由目前 offset 平滑捲去置中，唔閃跳。
        if (list.ItemContainerGenerator.ContainerFromIndex(idx)
                is not FrameworkElement el)
        {
            list.ScrollIntoView(_lyricLines[idx]);
            return;
        }
        double y = el.TranslatePoint(new Point(0, 0), sv).Y
                 + sv.VerticalOffset
                 - sv.ViewportHeight / 2 + el.ActualHeight / 2;
        double target = Math.Max(0, y);
        double from = sv.VerticalOffset;
        if (Math.Abs(target - from) < 2) return;
        // 逐清單世代守衛：右面板同全螢幕互唔取消
        int gen = _lyricScrollGen.TryGetValue(list, out int g) ? g + 1 : 1;
        _lyricScrollGen[list] = gen;
        var start = DateTime.UtcNow;
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            if (!_lyricScrollGen.TryGetValue(list, out int cur) || cur != gen)
            {
                CompositionTarget.Rendering -= handler;
                return;
            }
            double t = (DateTime.UtcNow - start).TotalMilliseconds / 450;
            if (t >= 1)
            {
                CompositionTarget.Rendering -= handler;
                sv.ScrollToVerticalOffset(target);
                return;
            }
            sv.ScrollToVerticalOffset(from + (target - from) * EaseOld(t));
        };
        CompositionTarget.Rendering += handler;
    }
}
