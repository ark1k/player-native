using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using Velopack;
using Velopack.Sources;
using NAudio.Wave;

namespace MusicPlayerNative;

public sealed class Track : INotifyPropertyChanged
{
    public string Path { get; init; } = "";
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public double DurationSecs { get; init; }
    public double? CueStartSecs { get; init; }
    public double? CueEndSecs { get; init; }
    public bool IsMissing { get; init; }
    public string SearchText { get; init; } = "";
    public string IndexText { get; set; } = "";

    public string RealPath
    {
        get
        {
            int i = Path.IndexOf("#cue:", StringComparison.Ordinal);
            return i >= 0 ? Path[..i] : Path;
        }
    }

    public string Subtitle =>
        string.IsNullOrWhiteSpace(Album) ? Artist : $"{Artist} · {Album}";

    public string DurationText => FormatTime(DurationSecs);
    public Visibility MissingVisibility => IsMissing ? Visibility.Visible : Visibility.Collapsed;

    private bool _isCurrent;
    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value) return;
            _isCurrent = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCurrent)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static string FormatTime(double secs)
    {
        if (secs <= 0 || double.IsNaN(secs)) return "0:00";
        var t = TimeSpan.FromSeconds(secs);
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes}:{t.Seconds:00}";
    }
}

public partial class MainWindow : Window
{
    private readonly List<Track> _all = new();
    private readonly ObservableCollection<Track> _visible = new();
    private WaveOutEvent? _output;
    private MediaFoundationReader? _reader;
    private Track? _current;
    private bool _manualStop;
    private bool _seekDragging;
    private DateTime _seekSuppressUntil = DateTime.MinValue;
    private ThemePalette _theme = Themes.All[0];
    private HashSet<string>? _navFilter; // null=全部歌曲
    private readonly List<(string Id, string Name, List<string> Paths)> _playlists = new();
    private readonly DispatcherTimer _timer;

    public MainWindow()
    {
        _theme = Themes.LoadSaved();
        Themes.Apply(_theme, save: false);
        InitializeComponent();
        ThemeButtonText.Text = $"主題：{_theme.Name}";
        TrackList.ItemsSource = _visible;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += Timer_Tick;
        _timer.Start();
        Loaded += (_, _) => { LoadLibrary(); _ = CheckForUpdatesAsync(manual: false); };
        Closed += (_, _) => StopPlayback(manual: true);
    }

    // ---------- 音樂庫（只讀現有 library.db） ----------

    private void LoadLibrary()
    {
        string dbPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Music Player", "library.db");
        if (!File.Exists(dbPath))
        {
            StatusText.Text = $"找不到音樂庫：{dbPath}（請先用現有版加入歌曲）";
            return;
        }
        try
        {
            ReadTracks(dbPath, readOnly: true);
        }
        catch
        {
            // WAL 模式下只讀開啟可能失敗（例如現有版開住）：複製一份去暫存再讀，
            // 原檔完全唔掂。
            try
            {
                string copyDir = Path.Combine(Path.GetTempPath(), "MusicPlayerNative");
                Directory.CreateDirectory(copyDir);
                string copyPath = Path.Combine(copyDir, "library-copy.db");
                File.Copy(dbPath, copyPath, overwrite: true);
                foreach (string suffix in new[] { "-wal", "-shm" })
                {
                    string side = dbPath + suffix;
                    if (File.Exists(side)) File.Copy(side, copyPath + suffix, overwrite: true);
                    else if (File.Exists(copyPath + suffix)) File.Delete(copyPath + suffix);
                }
                ReadTracks(copyPath, readOnly: false);
            }
            catch (Exception ex)
            {
                StatusText.Text = $"讀取音樂庫失敗：{ex.Message}";
                return;
            }
        }
        for (int i = 0; i < _all.Count; i++) _all[i].IndexText = (i + 1).ToString();
        BuildPlaylistNav();
        ApplyFilter();
    }

    private void ReadTracks(string dbPath, bool readOnly)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
            Pooling = false,
        };
        using var conn = new SqliteConnection(builder.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT path, title, artist, album, duration_secs, cue_start_secs, cue_end_secs
            FROM tracks
            ORDER BY COALESCE(sort_order, 9223372036854775807), COALESCE(added_at, 0), title
            """;
        using var reader = cmd.ExecuteReader();
        _all.Clear();
        while (reader.Read())
        {
            string path = reader.GetString(0);
            string realPath = path;
            int cueIdx = path.IndexOf("#cue:", StringComparison.Ordinal);
            if (cueIdx >= 0) realPath = path[..cueIdx];
            string title = reader.IsDBNull(1) || string.IsNullOrWhiteSpace(reader.GetString(1))
                ? Path.GetFileNameWithoutExtension(realPath)
                : reader.GetString(1);
            string artist = reader.IsDBNull(2) ? "" : reader.GetString(2);
            string album = reader.IsDBNull(3) ? "" : reader.GetString(3);
            _all.Add(new Track
            {
                Path = path,
                Title = title,
                Artist = artist,
                Album = album,
                SearchText = NormalizeForSearch($"{StripBrackets(title)} {StripBrackets(artist)} {StripBrackets(album)}"),
                DurationSecs = reader.IsDBNull(4) ? 0 : reader.GetDouble(4),
                CueStartSecs = reader.IsDBNull(5) ? null : reader.GetDouble(5),
                CueEndSecs = reader.IsDBNull(6) ? null : reader.GetDouble(6),
                IsMissing = !File.Exists(realPath),
            });
        }
        _playlists.Clear();
        try
        {
            using var pcmd = conn.CreateCommand();
            pcmd.CommandText = "SELECT p.id, p.name, pt.track_path FROM playlists p LEFT JOIN playlist_tracks pt ON pt.playlist_id = p.id ORDER BY p.name, pt.position";
            using var pr = pcmd.ExecuteReader();
            while (pr.Read())
            {
                string id = pr.GetString(0);
                string name = pr.IsDBNull(1) ? "" : pr.GetString(1);
                var entry = _playlists.FirstOrDefault(p => p.Id == id);
                if (entry.Id == null) { entry = (id, name, new List<string>()); _playlists.Add(entry); }
                if (!pr.IsDBNull(2)) entry.Paths.Add(pr.GetString(2));
            }
        }
        catch { /* 冇播放清單表就當冇 */ }
    }

    // 搜尋比對前統一正規化：全形/半形、unicode 組合字（例如日文濁點
    // 分開定合埋）唔同寫法都對得上；DB 入面歌手/專輯欄有啲歌可能係空，
    // 所以連檔案路徑（通常包含歌手/專輯資料夾名）一齊搜，保證搵到。
    // 標題/歌手/專輯括號入面嘅內容唔計入搜尋比對，免得搵到其他歌；
    // 路徑亦唔再搜（資料夾名會造成假命中），歌手/專輯欄本身已足夠。
    private static string StripBrackets(string text)
        => System.Text.RegularExpressions.Regex.Replace(
            text, @"\([^)]*\)|\[[^\]]*\]|（[^）]*）|【[^】]*】|「[^」]*」", " ");

    private static string NormalizeForSearch(string? text)
        => (text ?? "").Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant();

    private void ApplyFilter()
    {
        string[] tokens = NormalizeForSearch(SearchBox.Text)
            .Split(new[] { ' ', '\t', '　' }, StringSplitOptions.RemoveEmptyEntries);
        _visible.Clear();
        foreach (var t in _all)
        {
            if (_navFilter != null && !_navFilter.Contains(t.Path)) continue;
            if (tokens.Length == 0 || tokens.All(tok => t.SearchText.Contains(tok)))
                _visible.Add(t);
        }
        int missing = _visible.Count(t => t.IsMissing);
        StatusText.Text = missing > 0
            ? $"{_visible.Count} 首歌曲（{missing} 首檔案不存在）· 原生試用版 beta1.2"
            : $"{_visible.Count} 首歌曲 · 原生試用版 beta1.2";
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    // ---------- 播放 ----------

    private void PlayTrack(Track track)
    {
        if (track.IsMissing)
        {
            StatusText.Text = $"檔案不存在，無法播放：{track.RealPath}";
            return;
        }
        StopPlayback(manual: true);
        try
        {
            _reader = new MediaFoundationReader(track.RealPath);
            if (track.CueStartSecs is double start && start > 0)
                _reader.CurrentTime = TimeSpan.FromSeconds(start);
            _output = new WaveOutEvent { DesiredLatency = 200 };
            _output.Volume = (float)(VolumeSlider.Value / 100.0);
            _output.Init(_reader);
            _output.PlaybackStopped += Output_PlaybackStopped;
            _manualStop = false;
            _output.Play();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"播放失敗：{track.Title}（{ex.Message}）";
            StopPlayback(manual: true);
            return;
        }
        if (_current != null) _current.IsCurrent = false;
        _current = track;
        _current.IsCurrent = true;
        NowTitleText.Text = track.Title;
        NowArtistText.Text = track.Subtitle;
        PlayButton.Content = "⏸";
        // 唔自動捲頁/選取下一首，畫面留喺原位，只更新播放中標示同底欄。
    }

    private void StopPlayback(bool manual)
    {
        _manualStop = manual;
        if (_output != null)
        {
            _output.PlaybackStopped -= Output_PlaybackStopped;
            try { _output.Stop(); } catch { /* 忽略停止時錯誤 */ }
            _output.Dispose();
            _output = null;
        }
        _reader?.Dispose();
        _reader = null;
    }

    private void Output_PlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (_manualStop) return;
        Dispatcher.Invoke(() =>
        {
            if (e.Exception != null)
                StatusText.Text = $"播放中斷：{e.Exception.Message}";
            PlayRelative(1, auto: true);
        });
    }

    private void PlayRelative(int delta, bool auto = false)
    {
        if (_all.Count == 0) return;
        int idx = _current == null ? -1 : _all.IndexOf(_current);
        for (int step = 0; step < _all.Count; step++)
        {
            idx += delta;
            if (idx < 0 || idx >= _all.Count)
            {
                if (auto)
                {
                    PlayButton.Content = "▶";
                    return;
                }
                idx = delta > 0 ? 0 : _all.Count - 1;
            }
            if (!_all[idx].IsMissing)
            {
                PlayTrack(_all[idx]);
                return;
            }
        }
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_output == null || _reader == null)
        {
            var target = TrackList.SelectedItem as Track ?? _visible.FirstOrDefault(t => !t.IsMissing);
            if (target != null) PlayTrack(target);
            return;
        }
        if (_output.PlaybackState == PlaybackState.Playing)
        {
            _output.Pause();
            PlayButton.Content = "▶";
        }
        else
        {
            _output.Play();
            PlayButton.Content = "⏸";
        }
    }

    private void PrevButton_Click(object sender, RoutedEventArgs e) => PlayRelative(-1);
    private void NextButton_Click(object sender, RoutedEventArgs e) => PlayRelative(1);

    private void TrackList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TrackList.SelectedItem is Track t) PlayTrack(t);
    }

    private void TrackList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && TrackList.SelectedItem is Track t)
        {
            PlayTrack(t);
            e.Handled = true;
        }
    }

    // ---------- 進度 / 音量 ----------

    private double CurrentRelSecs()
    {
        if (_reader == null || _current == null) return 0;
        double pos = _reader.CurrentTime.TotalSeconds - (_current.CueStartSecs ?? 0);
        return Math.Max(0, pos);
    }

    private double CurrentRelDuration()
    {
        if (_current == null) return 0;
        if (_current.DurationSecs > 0) return _current.DurationSecs;
        return _reader?.TotalTime.TotalSeconds ?? 0;
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        if (_reader == null || _current == null) return;
        // CUE 分曲播到結尾自動下一首
        if (_current.CueEndSecs is double end
            && _output?.PlaybackState == PlaybackState.Playing
            && _reader.CurrentTime.TotalSeconds >= end)
        {
            PlayRelative(1, auto: true);
            return;
        }
        double dur = CurrentRelDuration();
        double pos = CurrentRelSecs();
        TimeCurText.Text = Track.FormatTime(pos);
        TimeDurText.Text = Track.FormatTime(dur);
        if (!_seekDragging && DateTime.Now >= _seekSuppressUntil && dur > 0)
            SeekSlider.Value = Math.Clamp(pos / dur * 1000, 0, 1000);
    }

    // WPF Slider 預設撳軌道只會逐格移動、唔係跳去撳嗰點，而且
    // PreviewMouseUp 讀 Value 嗰陣 Slider 未更新，舊版因此跳返起點。
    // 改為自己按滑鼠位置計比例：撳落即去嗰點，拖動跟住走，放手先 seek。
    private double SeekFractionFromMouse(MouseEventArgs e)
    {
        double width = SeekSlider.ActualWidth;
        if (width <= 0) return 0;
        double x = e.GetPosition(SeekSlider).X;
        return Math.Clamp(x / width, 0, 1);
    }

    private void SeekSlider_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _seekDragging = true;
        SeekSlider.Value = SeekFractionFromMouse(e) * 1000;
        SeekSlider.CaptureMouse();
        e.Handled = true;
    }

    private void SeekSlider_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_seekDragging) return;
        SeekSlider.Value = SeekFractionFromMouse(e) * 1000;
        double dur = CurrentRelDuration();
        if (dur > 0) TimeCurText.Text = Track.FormatTime(SeekSlider.Value / 1000.0 * dur);
    }

    private void SeekSlider_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seekDragging) return;
        _seekDragging = false;
        SeekSlider.Value = SeekFractionFromMouse(e) * 1000;
        SeekSlider.ReleaseMouseCapture();
        e.Handled = true;
        if (_reader == null || _current == null) return;
        double dur = CurrentRelDuration();
        if (dur <= 0) return;
        double target = SeekSlider.Value / 1000.0 * dur + (_current.CueStartSecs ?? 0);
        SeekTo(target);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_output != null) _output.Volume = (float)(e.NewValue / 100.0);
    }

    // MediaFoundationReader 播緊嗰陣直接設 CurrentTime 經常唔生效（撳位淨閃唔跳）：
    // 先暫停 output、按 byte 位置對齊 block 設定，再恢復播放。
    private void SeekTo(double targetSecs)
    {
        if (_reader == null) return;
        bool wasPlaying = _output?.PlaybackState == PlaybackState.Playing;
        try
        {
            _output?.Pause();
            long bytes = (long)(targetSecs * _reader.WaveFormat.AverageBytesPerSecond);
            int block = Math.Max(1, _reader.WaveFormat.BlockAlign);
            bytes -= bytes % block;
            _reader.Position = Math.Clamp(bytes, 0, _reader.Length);
            _seekSuppressUntil = DateTime.Now.AddMilliseconds(600);
            TimeCurText.Text = Track.FormatTime(Math.Max(0, targetSecs - (_current?.CueStartSecs ?? 0)));
            if (wasPlaying) _output?.Play();
        }
        catch { /* seek 失敗就保持原位 */ }
    }

    // ---------- 側欄導覽 / 主題 / 更新 ----------

    private void BuildPlaylistNav()
    {
        AllCountText.Text = _all.Count.ToString("N0");
        var liked = _playlists.FirstOrDefault(p => p.Name.Contains("讚好"));
        LikedCountText.Text = (liked.Paths?.Count ?? 0).ToString("N0");
        PlaylistPanel.Children.Clear();
        foreach (var p in _playlists.Where(p => !p.Name.Contains("讚好")))
        {
            var btn = new Button
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 2),
                Tag = p,
            };
            var grid = new Grid();
            grid.Children.Add(new TextBlock
            {
                Text = p.Name, FontSize = 14,
                Foreground = (System.Windows.Media.Brush)FindResource("SubBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            grid.Children.Add(new TextBlock
            {
                Text = p.Paths.Count.ToString("N0"), FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Right,
                Foreground = (System.Windows.Media.Brush)FindResource("FaintBrush"),
            });
            btn.Content = grid;
            btn.Click += (_, _) => SetNav(p.Name, new HashSet<string>(p.Paths));
            PlaylistPanel.Children.Add(btn);
        }
    }

    private void SetNav(string title, HashSet<string>? filter)
    {
        _navFilter = filter;
        PageTitleText.Text = title;
        ApplyFilter();
    }

    private void NavAll_Click(object sender, RoutedEventArgs e) => SetNav("全部歌曲", null);

    private void NavLiked_Click(object sender, RoutedEventArgs e)
    {
        var liked = _playlists.FirstOrDefault(p => p.Name.Contains("讚好"));
        SetNav("讚好過的歌曲", new HashSet<string>(liked.Paths ?? new List<string>()));
    }

    private void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var theme in Themes.All)
        {
            var item = new MenuItem
            {
                Header = (theme.Id == _theme.Id ? "✓ " : "　") + theme.Name,
                Tag = theme,
            };
            item.Click += (_, _) =>
            {
                _theme = theme;
                Themes.Apply(theme);
                ThemeButtonText.Text = $"主題：{theme.Name}";
                BuildPlaylistNav();
            };
            menu.Items.Add(item);
        }
        menu.PlacementTarget = ThemeButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.IsOpen = true;
    }

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
        => await CheckForUpdatesAsync(manual: true);

    private async System.Threading.Tasks.Task CheckForUpdatesAsync(bool manual)
    {
        try
        {
            var mgr = new UpdateManager(new GithubSource(
                "https://github.com/ark1k/player-native", null, true));
            if (!mgr.IsInstalled)
            {
                if (manual) UpdateStatusText.Text = "開發版不支援自動更新";
                return;
            }
            if (manual) UpdateStatusText.Text = "檢查更新中…";
            var update = await mgr.CheckForUpdatesAsync();
            if (update == null)
            {
                if (manual) UpdateStatusText.Text = "已是最新版本";
                return;
            }
            UpdateStatusText.Text = $"下載更新 {update.TargetFullRelease.Version} 中…";
            await mgr.DownloadUpdatesAsync(update);
            UpdateStatusText.Text = "更新已下載，重開程式後套用";
            var answer = MessageBox.Show(
                $"新版本 {update.TargetFullRelease.Version} 已下載，現在重開套用？",
                "Music Player Native", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes)
                mgr.ApplyUpdatesAndRestart(update);
        }
        catch
        {
            // 更新失敗唔彈錯誤阻使用
            if (manual) UpdateStatusText.Text = "檢查更新失敗，稍後再試";
        }
    }
}
