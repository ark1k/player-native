using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace MusicPlayerNative;

public sealed class LyricLine : INotifyPropertyChanged
{
    public double TimeSecs { get; init; } = -1;
    public string Text { get; init; } = "";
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
    private readonly HashSet<string> _coverLoading = new();
    private static readonly System.Threading.SemaphoreSlim _coverGate = new(4, 4);
    private int _preloadGeneration;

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
            .Skip(Math.Max(0, firstIndex - 20)).Take(80)
            .Where(t => t.CoverThumb == null && !t.IsMissing)
            .ToList();
        if (targets.Count == 0) return;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            foreach (var t in targets)
            {
                if (generation != _preloadGeneration) return; // 已捲去第二度
                await EnsureCoverAsync(t);
            }
        });
    }

    private async System.Threading.Tasks.Task EnsureCoverAsync(Track track)
    {
        if (track.CoverThumb != null || track.IsMissing) return;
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
            BitmapImage? bmp;
            try { bmp = await System.Threading.Tasks.Task.Run(() => LoadCoverThumb(track)); }
            finally { _coverGate.Release(); }
            if (bmp != null)
            {
                track.CoverThumb = bmp;
                if (_current == track)
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_current == track) NowCoverImage.Source = bmp;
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
        if (result != null)
        {
            lock (_coverCache)
            {
                if (_coverCache.Count > 300) _coverCache.Clear();
                _coverCache[key] = result;
                if (groupKey != null)
                {
                    if (_groupCoverCache.Count > 300) _groupCoverCache.Clear();
                    _groupCoverCache[groupKey] = result;
                }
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
            return images
                .OrderByDescending(Score)
                .ThenByDescending(f => { try { return new FileInfo(f).Length; } catch { return 0L; } })
                .Take(4)
                .ToList();
        }
        catch { return new List<string>(); }
    }

    private static void SaveThumbnail(byte[] bytes, string path, int maxSize)
    {
        using var ms = new MemoryStream(bytes);
        var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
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
    private byte[]? GetCoverJpeg512(Track track)
    {
        var sources = new List<Track> { track };
        string? gk = CoverGroupKey(track);
        if (gk != null)
            sources.AddRange(CoverDonors(gk, track).Take(3));
        foreach (var src in sources)
        {
            foreach (var (_, bytes) in CoverCandidates(src))
            {
                try
                {
                    using var ms = new MemoryStream(bytes);
                    var decoder = BitmapDecoder.Create(ms,
                        BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    var frame = decoder.Frames[0];
                    int side = Math.Min(frame.PixelWidth, frame.PixelHeight);
                    if (side <= 0) continue;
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
                    return outMs.ToArray();
                }
                catch { /* 試下一個來源 */ }
            }
        }
        return null;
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

    private readonly ObservableCollection<LyricLine> _lyricLines = new();
    private bool _lyricsVisible;
    private int _activeLyricIndex = -1;

    private void LyricsButton_Click(object sender, RoutedEventArgs e)
        => SetRightPanel(_lyricsVisible ? "none" : "lyrics");

    private void InitLyricsPanel()
    {
        LyricsList.ItemsSource = _lyricLines;
        // 舊設定 lyricsVisible 遷移到 rightPanel
        string panel = AppSettings.Get("rightPanel")
            ?? (AppSettings.Get("lyricsVisible") == "1" ? "lyrics" : "none");
        _lyricsVisible = panel == "lyrics";
        LyricsColumn.Width = new GridLength(_lyricsVisible ? 300 : 0);
    }

    private Track? _lyricsPendingTrack;

    private async System.Threading.Tasks.Task LoadLyricsAsync(Track track)
    {
        // 面板收起唔載歌詞（讀檔+解析+逐行入集合都係切歌成本），
        // 開面板嗰陣先載目前嗰首。
        if (!_lyricsVisible)
        {
            _lyricsPendingTrack = track;
            return;
        }
        _lyricsPendingTrack = null;
        _lyricLines.Clear();
        _activeLyricIndex = -1;
        var parsed = await System.Threading.Tasks.Task.Run(
            () => ParseLyrics(ReadLyricsText(track)));
        if (_current != track) return; // 已切歌
        if (parsed.Count == 0)
            parsed.Add(new LyricLine { Text = "找不到本地歌詞" });
        _lyricLines.Clear();
        foreach (var line in parsed) _lyricLines.Add(line);
        LyricsScroll.ScrollToTop();
        UpdateActiveLyric(force: true);
    }

    private static string? ReadLyricsText(Track track)
    {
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
                    lines.Add(new LyricLine { TimeSecs = t, Text = content });
            }
            return lines.OrderBy(l => l.TimeSecs).ToList();
        }
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length > 0 && !Regex.IsMatch(line, @"^\[(ti|ar|al|by|offset):"))
                lines.Add(new LyricLine { Text = line });
        }
        return lines;
    }

    private void UpdateActiveLyric(bool force = false)
    {
        if (_lyricLines.Count == 0 || _current == null) return;
        double pos = CurrentRelSecs() + (_current.LyricsOffset ?? 0);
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
        if (_activeLyricIndex >= 0 && _activeLyricIndex < _lyricLines.Count)
            _lyricLines[_activeLyricIndex].IsActive = false;
        _activeLyricIndex = idx;
        if (idx >= 0)
        {
            _lyricLines[idx].IsActive = true;
            if (_lyricsVisible && LyricsList.ItemContainerGenerator
                    .ContainerFromIndex(idx) is FrameworkElement el)
            {
                double y = el.TranslatePoint(new Point(0, 0), LyricsScroll).Y
                         + LyricsScroll.VerticalOffset
                         - LyricsScroll.ViewportHeight / 2 + el.ActualHeight / 2;
                LyricsScroll.ScrollToVerticalOffset(Math.Max(0, y));
            }
        }
    }
}
