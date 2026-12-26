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
public partial class MainWindow
{
    private static readonly string[] AudioExts =
        { ".flac", ".mp3", ".m4a", ".wav", ".ogg", ".opus", ".aac", ".wma", ".aiff", ".alac" };

    private string NativeLibraryPath => Path.Combine(NativeDataDir, "library-extra.json");
    private string NativePlaylistsPath => Path.Combine(NativeDataDir, "playlists.json");

    private void SaveNativeLibrary()
    {
        try
        {
            Directory.CreateDirectory(NativeDataDir);
            var rows = _all.Select(t => new
            {
                t.Path, t.Title, t.Artist, t.Album, t.DurationSecs,
                t.CueStartSecs, t.CueEndSecs, t.CoverPath, t.PinnedCover,
            });
            File.WriteAllText(NativeLibraryPath, JsonSerializer.Serialize(rows));
        }
        catch { }
    }

    private void SaveNativePlaylists()
    {
        try
        {
            Directory.CreateDirectory(NativeDataDir);
            var rows = _playlists.Select(p => new { p.Id, p.Name, p.Paths });
            File.WriteAllText(NativePlaylistsPath, JsonSerializer.Serialize(rows));
        }
        catch { }
    }

    internal void MergeNativeLibrary()
    {
        // 舊 DB 匯入保留；原生自己加嘅歌由 library.json 補入（路徑去重）
        try
        {
            if (!File.Exists(NativeLibraryPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(NativeLibraryPath));
            var known = new HashSet<string>(_all.Select(t => t.Path),
                StringComparer.OrdinalIgnoreCase);
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                string path = el.GetProperty("Path").GetString() ?? "";
                if (path.Length == 0 || known.Contains(path)) continue;
                string S(string n) => el.TryGetProperty(n, out var v) &&
                    v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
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
            }
            _byPath = null;
        }
        catch { }
        try
        {
            if (!File.Exists(NativePlaylistsPath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(NativePlaylistsPath));
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                string id = el.GetProperty("Id").GetString() ?? "";
                if (_playlists.Any(p => p.Id == id)) continue;
                var paths = el.GetProperty("Paths").EnumerateArray()
                    .Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
                _playlists.Add((id, el.GetProperty("Name").GetString() ?? "", paths));
            }
        }
        catch { }
    }

    private async System.Threading.Tasks.Task AddPathsToLibraryAsync(
        IEnumerable<string> paths, int insertAt = -1)
    {
        var files = new List<string>();
        foreach (string p in paths)
        {
            if (Directory.Exists(p))
                files.AddRange(Directory.EnumerateFiles(p, "*",
                        SearchOption.AllDirectories)
                    .Where(f => AudioExts.Contains(
                        Path.GetExtension(f).ToLowerInvariant())));
            else if (File.Exists(p) && AudioExts.Contains(
                         Path.GetExtension(p).ToLowerInvariant()))
                files.Add(p);
        }
        var known = new HashSet<string>(_all.Select(t => t.Path),
            StringComparer.OrdinalIgnoreCase);
        var added = await System.Threading.Tasks.Task.Run(() =>
        {
            var list = new List<Track>();
            foreach (string f in files)
            {
                if (known.Contains(f)) continue;
                // CUE 拆分經 LibraryMgmt（外部 .cue/內嵌，已分好唔拆）
                var scanned = LibraryMgmt.ReadTrackFile(f);
                if (scanned.Count > 0)
                { list.AddRange(scanned.Select(t => t.ToTrack())); continue; }
                list.Add(ReadTrackTags(f));
            }
            return list;
        });
        if (insertAt < 0 || insertAt > _all.Count) insertAt = _all.Count;
        _all.InsertRange(insertAt, added);
        _byPath = null;
        SaveNativeLibrary();
        BuildPlaylistNav();
        ApplyFilter();
        StatusText.Text = $"已加入 {added.Count} 首歌曲";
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
            Filter = "音樂檔案|*.flac;*.mp3;*.m4a;*.wav;*.ogg;*.opus;*.aac;*.wma;*.aiff|所有檔案|*.*",
        };
        if (dlg.ShowDialog() == true)
            await AddPathsToLibraryAsync(dlg.FileNames);
    }

    private async System.Threading.Tasks.Task PickAndAddFolderAsync()
    {
        var dlg = new OpenFolderDialog { Title = "加入資料夾" };
        if (dlg.ShowDialog() == true)
        {
            AppSettings.Set("scanFolder", dlg.FolderName);
            await AddPathsToLibraryAsync(new[] { dlg.FolderName });
        }
    }

    private async System.Threading.Tasks.Task RefreshLibraryAsync()
    {
        string? folder = AppSettings.Get("scanFolder");
        if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            await AddPathsToLibraryAsync(new[] { folder });
        ApplyFilter();
        StatusText.Text = "音樂庫已重新整理";
    }

    private void ClearLibraryWithConfirm()
    {
        if (MessageBox.Show("確定清空音樂庫？歌曲檔案不會被刪除。",
                "清空音樂庫", MessageBoxButton.OKCancel,
                MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        _all.Clear(); _byPath = null;
        SaveNativeLibrary();
        BuildPlaylistNav(); ApplyFilter();
    }

    private void RemoveTrackFromLibrary(Track t)
    {
        _all.Remove(t); _byPath = null;
        SaveNativeLibrary();
        BuildPlaylistNav(); ApplyFilter();
        StatusText.Text = $"已移除：{t.Title}";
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
        SaveNativePlaylists(); BuildPlaylistNav();
    }

    private void AddTrackToPlaylist(string id, Track t)
    {
        int i = _playlists.FindIndex(p => p.Id == id);
        if (i < 0) return;
        if (!_playlists[i].Paths.Contains(t.Path))
            _playlists[i].Paths.Add(t.Path);
        SaveNativePlaylists(); BuildPlaylistNav();
        StatusText.Text = $"已加入「{_playlists[i].Name}」：{t.Title}";
    }

    internal void RenamePlaylist(string id)
    {
        int i = _playlists.FindIndex(p => p.Id == id);
        if (i < 0) return;
        string? name = PromptText("改名播放清單", _playlists[i].Name);
        if (name == null) return;
        _playlists[i] = (id, name, _playlists[i].Paths);
        SaveNativePlaylists(); BuildPlaylistNav();
    }

    internal void DeletePlaylist(string id)
    {
        _playlists.RemoveAll(p => p.Id == id);
        SaveNativePlaylists(); BuildPlaylistNav();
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
        if (dlg.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            File.WriteAllText(dlg.FileName, JsonSerializer.Serialize(
                new { pl.Name, pl.Paths }));
        else
            File.WriteAllLines(dlg.FileName,
                new[] { "#EXTM3U" }.Concat(pl.Paths.Select(p => p.Split("#cue:")[0])));
        StatusText.Text = $"已匯出「{pl.Name}」";
    }

    private async System.Threading.Tasks.Task ImportPlaylistAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "匯入播放清單", Filter = "播放清單|*.m3u;*.m3u8;*.json",
        };
        if (dlg.ShowDialog() != true) return;
        string name = Path.GetFileNameWithoutExtension(dlg.FileName);
        List<string> paths;
        if (dlg.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(dlg.FileName));
            name = doc.RootElement.GetProperty("Name").GetString() ?? name;
            paths = doc.RootElement.GetProperty("Paths").EnumerateArray()
                .Select(x => x.GetString() ?? "").ToList();
        }
        else
        {
            paths = File.ReadAllLines(dlg.FileName)
                .Where(l => l.Trim().Length > 0 && !l.StartsWith("#"))
                .Select(l => l.Trim()).ToList();
        }
        await AddPathsToLibraryAsync(paths.Where(File.Exists));
        _playlists.Add((Guid.NewGuid().ToString("N"), name, paths));
        SaveNativePlaylists(); BuildPlaylistNav();
        StatusText.Text = $"已匯入「{name}」（{paths.Count} 首）";
    }

    // ---------- 封面釘選 ----------
    private void PinCoverFor(Track t)
    {
        var dlg = new OpenFileDialog
        {
            Title = "釘選封面", Filter = "圖片|*.jpg;*.jpeg;*.png;*.webp;*.bmp",
        };
        if (dlg.ShowDialog() != true) return;
        string dir = Path.Combine(NativeDataDir, "pinned");
        Directory.CreateDirectory(dir);
        string dest = Path.Combine(dir,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(t.Path)))[..16] +
            Path.GetExtension(dlg.FileName));
        File.Copy(dlg.FileName, dest, overwrite: true);
        AppSettings.Set("pinned:" + t.Path, dest);
        t.CoverThumb = null;
        StatusText.Text = $"已釘選封面：{t.Title}";
        ApplyFilter();
    }

    // ---------- 歌詞 ----------
    private string LyricsCacheDir => Path.Combine(NativeDataDir, "lyrics-cache");

    private string LyricsCacheSizeText()
    {
        try
        {
            if (!Directory.Exists(LyricsCacheDir)) return "0 KB";
            long bytes = Directory.EnumerateFiles(LyricsCacheDir, "*",
                SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
            return bytes < 1024 * 1024
                ? $"{bytes / 1024.0:0.#} KB" : $"{bytes / 1048576.0:0.##} MB";
        }
        catch { return "—"; }
    }

    private void ClearLyricsCache()
    {
        try
        {
            if (Directory.Exists(LyricsCacheDir))
                Directory.Delete(LyricsCacheDir, recursive: true);
        }
        catch { }
        StatusText.Text = "歌詞快取已清除";
    }

    private void EditCurrentLyrics()
    {
        if (_current == null) { StatusText.Text = "未播放歌曲"; return; }
        var box = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(14), FontSize = 14,
            Text = _current.LyricsText ?? "",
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
            Title = $"編輯歌詞 — {_current.Title}", Width = 560, Height = 520,
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel,
        };
        save.Click += (_, _) => win.DialogResult = true;
        cancel.Click += (_, _) => win.DialogResult = false;
        if (win.ShowDialog() == true)
        {
            Directory.CreateDirectory(LyricsCacheDir);
            File.WriteAllText(Path.Combine(LyricsCacheDir,
                $"{_current.Artist} - {_current.Title}.lrc"), box.Text);
            _ = LoadLyricsAsync(_current);
        }
    }

    private void ExportCurrentLyrics()
    {
        if (_current == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "匯出歌詞", Filter = "LRC 歌詞|*.lrc|文字|*.txt",
            FileName = $"{_current.Artist} - {_current.Title}",
        };
        if (dlg.ShowDialog() == true)
            File.WriteAllText(dlg.FileName, _current.LyricsText ?? "");
    }

    private void LoadLyricsManually()
    {
        if (_current == null) return;
        var dlg = new OpenFileDialog
        {
            Title = "載入歌詞", Filter = "歌詞|*.lrc;*.txt",
        };
        if (dlg.ShowDialog() != true) return;
        Directory.CreateDirectory(LyricsCacheDir);
        File.Copy(dlg.FileName, Path.Combine(LyricsCacheDir,
            $"{_current.Artist} - {_current.Title}.lrc"), overwrite: true);
        _ = LoadLyricsAsync(_current);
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

    // ---------- 外觀 ----------
    private void PickBackgroundImage()
    {
        var dlg = new OpenFileDialog
        {
            Title = "自訂背景圖片", Filter = "圖片|*.jpg;*.jpeg;*.png;*.webp;*.bmp",
        };
        if (dlg.ShowDialog() != true) return;
        AppSettings.Set("bgImage", dlg.FileName);
        ApplyAppearanceSettings();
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
        string? bg = AppSettings.Get("bgImage");
        if (!string.IsNullOrWhiteSpace(bg) && File.Exists(bg))
        {
            try
            {
                var img = new BitmapImage(new Uri(bg));
                Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
            }
            catch { }
        }
        string? accent = AppSettings.Get("accentColor");
        if (!string.IsNullOrWhiteSpace(accent))
        {
            try
            {
                var brush = new SolidColorBrush(
                    (Color)ColorConverter.ConvertFromString(accent));
                Application.Current.Resources["AccentBrush"] = brush;
                Application.Current.Resources["AccentTextBrush"] = brush;
            }
            catch { }
        }
        string? icon = AppSettings.Get("appIcon");
        if (!string.IsNullOrWhiteSpace(icon) && File.Exists(icon))
        {
            try { Icon = new BitmapImage(new Uri(icon)); } catch { }
        }
        double scale = Math.Clamp(AppSettings.GetDouble("uiScale", 1.0), 0.8, 1.4);
        FontSize = 14 * scale;
    }
}
