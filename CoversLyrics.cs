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

    // 同 folder＋同專輯先共用封面，嚴格唔跨 folder／跨專輯。
    // 專輯標籤空白唔分組（免同 folder 唔同專輯亂套）。
    private static string? CoverGroupKey(Track t)
    {
        string album = t.Album.Trim().ToLowerInvariant();
        if (album.Length == 0) return null;
        string dir = (Path.GetDirectoryName(t.RealPath) ?? "").ToLowerInvariant();
        return dir + "\n" + album;
    }

    private static string ThumbDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native", "thumbs");

    private void CoverImage_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image img && img.DataContext is Track t)
            _ = EnsureCoverAsync(t);
    }

    private async System.Threading.Tasks.Task EnsureCoverAsync(Track track)
    {
        if (track.CoverThumb != null || track.IsMissing) return;
        lock (_coverLoading)
        {
            if (!_coverLoading.Add(track.Path)) return;
        }
        try
        {
            var bmp = await System.Threading.Tasks.Task.Run(() => LoadCoverThumb(track));
            if (bmp != null)
            {
                track.CoverThumb = bmp;
                if (_current == track) NowCoverImage.Source = bmp;
            }
        }
        catch { /* 封面失敗唔阻播放 */ }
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
        BitmapImage? result = null;
        try
        {
            string thumbPath = Path.Combine(ThumbDir,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24] + ".jpg");
            if (!File.Exists(thumbPath))
            {
                byte[]? bytes = ReadCoverBytes(track);
                // 自己冇封面：同 folder＋同專輯其他歌有就共用
                // （實機同專輯有啲有封面有啲空白，就係逐首內嵌唔齊）。
                if ((bytes == null || bytes.Length == 0) && groupKey != null)
                {
                    lock (_coverCache)
                    {
                        if (_groupCoverCache.TryGetValue(groupKey, out var groupCached))
                            result = groupCached;
                    }
                    var donors = result != null
                        ? Enumerable.Empty<Track>()
                        : _all
                        .Where(t => t != track && CoverGroupKey(t) == groupKey)
                        .OrderByDescending(t => !string.IsNullOrEmpty(t.PinnedCover))
                        .ThenByDescending(t => !string.IsNullOrEmpty(t.CoverPath));
                    foreach (var donor in donors)
                    {
                        if (donor.CoverThumb != null) { result = donor.CoverThumb; break; }
                        bytes = ReadCoverBytes(donor);
                        if (bytes != null && bytes.Length > 0) break;
                    }
                }
                if (result == null && bytes != null && bytes.Length > 0)
                {
                    Directory.CreateDirectory(ThumbDir);
                    SaveThumbnail(bytes, thumbPath, 160);
                }
            }
            if (result == null && File.Exists(thumbPath))
                result = LoadBitmap(thumbPath, 96);
        }
        catch { result = null; }
        // 空白結果唔入快取，免之後補到圖都俾舊空白擋住。
        if (result != null)
        {
            lock (_coverCache)
            {
                if (_coverCache.Count > 200) _coverCache.Clear();
                _coverCache[key] = result;
                if (groupKey != null)
                {
                    if (_groupCoverCache.Count > 200) _groupCoverCache.Clear();
                    _groupCoverCache[groupKey] = result;
                }
            }
        }
        return result;
    }

    private static byte[]? ReadCoverBytes(Track track)
    {
        foreach (string? p in new[] { track.PinnedCover, track.CoverPath })
        {
            try
            {
                if (!string.IsNullOrEmpty(p) && File.Exists(p))
                    return File.ReadAllBytes(p);
            }
            catch { }
        }
        // 內嵌封面
        try
        {
            using var file = TagLib.File.Create(track.RealPath);
            var pic = file.Tag.Pictures?.FirstOrDefault();
            if (pic?.Data?.Data is { Length: > 0 } data) return data;
        }
        catch { }
        // 同 folder 圖（嚴格範圍）
        try
        {
            string? dir = Path.GetDirectoryName(track.RealPath);
            if (dir != null && Directory.Exists(dir))
            {
                string[] exts = { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };
                var images = Directory.GetFiles(dir)
                    .Where(f => exts.Contains(Path.GetExtension(f).ToLowerInvariant()))
                    .ToList();
                string[] preferred = { "cover", "folder", "front", "album", "artwork" };
                string? pick = images.FirstOrDefault(f =>
                    preferred.Contains(Path.GetFileNameWithoutExtension(f).ToLowerInvariant()));
                pick ??= images.Count == 1 ? images[0] : null;
                if (pick != null) return File.ReadAllBytes(pick);
            }
        }
        catch { }
        return null;
    }

    private static void SaveThumbnail(byte[] bytes, string path, int maxSize)
    {
        using var ms = new MemoryStream(bytes);
        var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        double scale = Math.Min(1.0, (double)maxSize / Math.Max(frame.PixelWidth, frame.PixelHeight));
        BitmapSource source = frame;
        if (scale < 1.0)
            source = new TransformedBitmap(frame,
                new System.Windows.Media.ScaleTransform(scale, scale));
        var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var fs = File.Create(path);
        encoder.Save(fs);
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
    {
        _lyricsVisible = !_lyricsVisible;
        LyricsColumn.Width = new GridLength(_lyricsVisible ? 300 : 0);
        AppSettings.Set("lyricsVisible", _lyricsVisible ? "1" : "0");
        if (_lyricsVisible) UpdateActiveLyric(force: true);
    }

    private void InitLyricsPanel()
    {
        LyricsList.ItemsSource = _lyricLines;
        _lyricsVisible = AppSettings.Get("lyricsVisible") == "1";
        LyricsColumn.Width = new GridLength(_lyricsVisible ? 300 : 0);
    }

    private async System.Threading.Tasks.Task LoadLyricsAsync(Track track)
    {
        _lyricLines.Clear();
        _activeLyricIndex = -1;
        string? text = await System.Threading.Tasks.Task.Run(() => ReadLyricsText(track));
        if (_current != track) return; // 已切歌
        foreach (var line in ParseLyrics(text))
            _lyricLines.Add(line);
        if (_lyricLines.Count == 0)
            _lyricLines.Add(new LyricLine { Text = "找不到本地歌詞" });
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
        int idx = -1;
        for (int i = 0; i < _lyricLines.Count; i++)
        {
            if (_lyricLines[i].TimeSecs >= 0 && _lyricLines[i].TimeSecs <= pos)
                idx = i;
            else if (_lyricLines[i].TimeSecs > pos)
                break;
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
