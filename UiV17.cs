using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace MusicPlayerNative;

// beta1.17：專輯分組完全照預覽圖
// （native-ui-beta115-preview-v2-rightpanel.png）：
// 左側欄導覽＋專輯列表＋配色圓點、主區專輯區塊（大封面左、
// 曲目右）、右上角清單/專輯分組切換、右邊正在播放面板、
// 底欄控制次序照預覽。大封面由原來源解碼足夠解像度，唔放大縮圖。
// 左側欄可收起/展開（狀態記住）；右面板維持底欄「歌詞」掣收起。

public sealed class AlbumBlock : INotifyPropertyChanged
{
    public string Album { get; init; } = "";
    public string Artist { get; init; } = "";
    public List<Track> Tracks { get; init; } = new();
    public Track FirstTrack => Tracks[0];

    // 側欄四格拼貼：頭 4 首封面，唔夠就重用填滿四格
    public List<Track> CollageTracks
    {
        get
        {
            var list = Tracks.Take(4).ToList();
            while (list.Count > 0 && list.Count < 4)
                list.Add(list[list.Count % Tracks.Count]);
            return list;
        }
    }
    public string Key { get; init; } = "";

    private string _yearText = "";
    public string YearText
    {
        get => _yearText;
        set
        {
            if (_yearText == value) return;
            _yearText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(YearText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MetaText)));
        }
    }

    public string MetaText =>
        string.IsNullOrWhiteSpace(Artist)
            ? $"{Tracks.Count} 首"
            : _yearText.Length > 0
                ? $"{Artist} · {_yearText} · {Tracks.Count} 首"
                : $"{Artist} · {Tracks.Count} 首";

    private BitmapImage? _coverLarge;
    public BitmapImage? CoverLarge
    {
        get => _coverLarge;
        set
        {
            if (_coverLarge == value) return;
            _coverLarge = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CoverLarge)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow
{
    private bool _albumView = true; // true=專輯分組 false=清單
    private bool _artistView; // 歌手頁：區塊按歌手分組
    private bool _sidebarCollapsed;
    private List<AlbumBlock> _albumBlocks = new();
    private List<AlbumBlock> _sidebarAlbums = new();
    private bool _albumNavRebuilding;
    private static readonly Dictionary<string, BitmapImage> _albumCoverCache = new();
    private static readonly HashSet<string> _albumCoverMissing = new();
    private static readonly HashSet<string> _albumCoverLoading = new();

    private void InitUiV17()
    {
        _albumView = AppSettings.Get("mainView") != "list";
        _sidebarCollapsed = AppSettings.Get("sidebarCollapsed") == "1";
        BuildThemeDots();
        ApplySidebarCollapsed(animate: false);
        UpdateViewToggleButtons();
        // 右邊正在播放面板預設顯示（照預覽）；用戶之前收起過就跟返
        if (AppSettings.Get("rightPanel") == null)
            SetRightPanel("lyrics", save: false);
    }

    // ---------- 左側欄收起/展開 ----------
    // 寬度一次過改（單次排版），內容用 transform/opacity 滑入，
    // 唔逐幀動畫 width 觸發全版面重排——嗰個係 motion lag 根源之一。
    private void SidebarToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        AppSettings.Set("sidebarCollapsed", _sidebarCollapsed ? "1" : "0");
        ApplySidebarCollapsed(animate: true);
    }

    private void ApplySidebarCollapsed(bool animate)
    {
        SidebarToggleButton.ToolTip = _sidebarCollapsed
            ? "展開左邊側欄" : "收起左邊側欄";
        if (!animate)
        {
            SidebarColumn.Width = new GridLength(_sidebarCollapsed ? 0 : 210);
            SidebarPanel.Visibility = _sidebarCollapsed
                ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        // 寬度補間跟主區一齊郁，唔再即刻跳位
        SidebarPanel.Visibility = Visibility.Visible;
        AnimateColumnWidth(SidebarColumn, _sidebarCollapsed ? 0 : 210,
            onDone: () =>
            {
                if (_sidebarCollapsed)
                    SidebarPanel.Visibility = Visibility.Collapsed;
            });
    }

    // ---------- 配色圓點（預覽左下） ----------
    private void BuildThemeDots()
    {
        ThemeDotsPanel.Children.Clear();
        foreach (var theme in Themes.All)
        {
            var dot = new Button
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(0, 0, 9, 0),
                ToolTip = theme.Name,
                Tag = theme,
                Background = new SolidColorBrush(
                    (Color)ColorConverter.ConvertFromString(theme.Accent)),
                BorderBrush = theme.Id == _theme.Id
                    ? (Brush)FindResource("TextBrush")
                    : (Brush)FindResource("BorderBrush"),
                BorderThickness = new Thickness(theme.Id == _theme.Id ? 2 : 1),
            };
            dot.Template = RoundDotTemplate();
            dot.Click += (_, _) => ApplyTheme(theme);
            ThemeDotsPanel.Children.Add(dot);
        }
        ThemeNameText.Text = _theme.Id == Themes.All[0].Id
            ? $"{_theme.Name}（預設）" : _theme.Name;
    }

    private static ControlTemplate RoundDotTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        border.SetBinding(Border.BackgroundProperty,
            new System.Windows.Data.Binding("Background")
            {
                RelativeSource = new System.Windows.Data.RelativeSource(
                    System.Windows.Data.RelativeSourceMode.TemplatedParent),
            });
        border.SetBinding(Border.BorderBrushProperty,
            new System.Windows.Data.Binding("BorderBrush")
            {
                RelativeSource = new System.Windows.Data.RelativeSource(
                    System.Windows.Data.RelativeSourceMode.TemplatedParent),
            });
        border.SetBinding(Border.BorderThicknessProperty,
            new System.Windows.Data.Binding("BorderThickness")
            {
                RelativeSource = new System.Windows.Data.RelativeSource(
                    System.Windows.Data.RelativeSourceMode.TemplatedParent),
            });
        template.VisualTree = border;
        return template;
    }

    private void ApplyTheme(ThemePalette theme)
    {
        _theme = theme;
        Themes.Apply(theme);
        if (_uiVersion == 2) ApplyXpPalette();
        ThemeButtonText.Text = $"主題：{theme.Name}";
        BuildThemeDots();
        BuildPlaylistNav();
        UpdateShuffleRepeatButtons();
        UpdateNowHeart();
        UpdateViewToggleButtons();
        UpdateNavSelection();
    }

    // ---------- 導覽 ----------
    private string _navKind = "albums"; // all/albums/artists/liked/playlist/album

    private void ClearAlbumNavSelection()
    {
        _albumNavRebuilding = true;
        AlbumNavList.SelectedItem = null;
        _albumNavRebuilding = false;
    }

    private void NavAlbums_Click(object sender, RoutedEventArgs e)
    {
        ClearAlbumNavSelection();
        _artistView = false;
        _albumView = true;
        AppSettings.Set("mainView", "album");
        SetNavKind("專輯分組", null, "albums");
    }

    private void NavArtists_Click(object sender, RoutedEventArgs e)
    {
        ClearAlbumNavSelection();
        _artistView = true;
        _albumView = true;
        SetNavKind("歌手", null, "artists");
    }

    private void NavPlaylists_Click(object sender, RoutedEventArgs e)
    {
        PlaylistSection.Visibility = PlaylistSection.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SetNavKind(string title, List<string>? order, string kind)
    {
        _navKind = kind;
        SetNav(title, order);
        UpdateNavSelection();
    }

    private void UpdateNavSelection()
    {
        void Mark(Button b, bool on)
        {
            b.Background = on
                ? (Brush)FindResource("SelectedBrush") : Brushes.Transparent;
        }
        Mark(NavAllButton, _navKind == "all");
        Mark(NavAlbumsButton, _navKind == "albums");
        Mark(NavArtistsButton, _navKind == "artists");
        Mark(NavLikedButton, _navKind == "liked");
    }

    private void AlbumNavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_albumNavRebuilding) return;
        if (AlbumNavList.SelectedItem is AlbumBlock block)
        {
            _artistView = false;
            _albumView = true;
            SetNavKind(block.Album,
                block.Tracks.Select(t => t.Path).ToList(), "album");
        }
    }

    private void AlbumNavCover_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image img && img.DataContext is AlbumBlock b)
            foreach (var t in b.CollageTracks) _ = EnsureCoverAsync(t);
    }

    private void AlbumNavCover_DataContextChanged(object sender,
        DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is AlbumBlock b)
            foreach (var t in b.CollageTracks) _ = EnsureCoverAsync(t);
    }

    // ---------- 清單／專輯分組切換 ----------
    private void ViewListButton_Click(object sender, RoutedEventArgs e)
        => SetMainView(album: false);

    private void ViewAlbumButton_Click(object sender, RoutedEventArgs e)
        => SetMainView(album: true);

    private void SetMainView(bool album)
    {
        _albumView = album;
        AppSettings.Set("mainView", album ? "album" : "list");
        UpdateViewToggleButtons();
        RefreshMainView();
    }

    private void UpdateViewToggleButtons()
    {
        ViewAlbumButton.Background = _albumView
            ? (Brush)FindResource("SelectedBrush") : Brushes.Transparent;
        ViewListButton.Background = !_albumView
            ? (Brush)FindResource("SelectedBrush") : Brushes.Transparent;
        ViewAlbumButton.Foreground = (Brush)FindResource(
            _albumView ? "TextBrush" : "MutedBrush");
        ViewListButton.Foreground = (Brush)FindResource(
            !_albumView ? "TextBrush" : "MutedBrush");
    }

    // 主區顯示：專輯分組區塊 / 清單。播放清單、讚好跟預覽約定
    // 轉清單形式嗰陣由切換掣控制，唔再自動變。
    private void RefreshMainView()
    {
        bool album = _albumView && _uiVersion == 1;
        AlbumList.Visibility = album ? Visibility.Visible : Visibility.Collapsed;
        TrackList.Visibility = album ? Visibility.Collapsed : Visibility.Visible;
        ListHeader.Visibility = album ? Visibility.Collapsed : Visibility.Visible;
        ListHeaderLine.Visibility = album ? Visibility.Collapsed : Visibility.Visible;
        if (album) RebuildAlbumBlocks();
    }

    private void RebuildAlbumBlocks()
    {
        var blocks = new List<AlbumBlock>();
        var byKey = new Dictionary<string, AlbumBlock>();
        foreach (var t in _visible)
        {
            string album = _artistView
                ? (string.IsNullOrWhiteSpace(t.Artist) ? "未知歌手" : t.Artist)
                : (string.IsNullOrWhiteSpace(t.Album) ? "未知專輯" : t.Album);
            string artist = _artistView ? "" : t.Artist;
            string key = _artistView
                ? "artist\n" + album.ToLowerInvariant()
                : artist.ToLowerInvariant() + "\n" + NormalizeAlbum(album);
            if (!byKey.TryGetValue(key, out var block))
            {
                block = new AlbumBlock
                {
                    Album = album,
                    Artist = artist,
                    Key = key,
                };
                byKey[key] = block;
                blocks.Add(block);
            }
            t.AlbumIndexText = (block.Tracks.Count + 1).ToString("00");
            block.Tracks.Add(t);
        }
        _albumBlocks = blocks;
        AlbumList.ItemsSource = _albumBlocks;
        // 預載頭幾個專輯大封面，捲到之前已清晰
        foreach (var b in blocks.Take(6))
            _ = EnsureAlbumCoverAsync(b);
    }

    private void BuildSidebarAlbums()
    {
        var blocks = new List<AlbumBlock>();
        var byKey = new Dictionary<string, AlbumBlock>();
        foreach (var t in _all)
        {
            if (string.IsNullOrWhiteSpace(t.Album)) continue;
            string key = t.Artist.ToLowerInvariant() + "\n" + NormalizeAlbum(t.Album);
            if (!byKey.TryGetValue(key, out var block))
            {
                block = new AlbumBlock { Album = t.Album, Artist = t.Artist, Key = key };
                byKey[key] = block;
                blocks.Add(block);
            }
            block.Tracks.Add(t);
        }
        _sidebarAlbums = blocks;
        _albumNavRebuilding = true;
        AlbumNavList.ItemsSource = _sidebarAlbums;
        AlbumNavList.SelectedItem = null;
        _albumNavRebuilding = false;
    }

    // ---------- 專輯大封面（原來源解碼 360px，唔放大 68px 縮圖） ----------
    private void AlbumCover_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image img && img.DataContext is AlbumBlock b)
            _ = EnsureAlbumCoverAsync(b);
    }

    private void AlbumCover_DataContextChanged(object sender,
        DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is AlbumBlock b)
            _ = EnsureAlbumCoverAsync(b);
    }

    private async System.Threading.Tasks.Task EnsureAlbumCoverAsync(AlbumBlock block)
    {
        if (block.CoverLarge != null && block.YearText.Length > 0) return;
        lock (_albumCoverCache)
        {
            if (_albumCoverCache.TryGetValue(block.Key, out var hit))
                block.CoverLarge = hit;
            if (_albumCoverMissing.Contains(block.Key)) return;
            if (!_albumCoverLoading.Add(block.Key)) return;
        }
        try
        {
            var (bmp, year) = await System.Threading.Tasks.Task.Run(() =>
            {
                BitmapImage? found = null;
                foreach (var track in block.Tracks.Take(4))
                {
                    foreach (var (_, bytes) in CoverCandidates(track))
                    {
                        found = TryDecodeCover(bytes, 360);
                        if (found != null) break;
                    }
                    if (found != null) break;
                }
                string yearText = "";
                try
                {
                    using var file = TagLib.File.Create(block.FirstTrack.RealPath);
                    uint y = file.Tag.Year;
                    if (y > 0) yearText = y.ToString();
                }
                catch { }
                return (found, yearText);
            });
            if (year.Length > 0) block.YearText = year;
            lock (_albumCoverCache)
            {
                if (bmp != null)
                {
                    if (_albumCoverCache.Count > 200) _albumCoverCache.Clear();
                    _albumCoverCache[block.Key] = bmp;
                }
                else if (_albumCoverMissing.Count < 5000)
                {
                    _albumCoverMissing.Add(block.Key);
                }
            }
            if (bmp != null) block.CoverLarge = bmp;
        }
        catch { }
        finally
        {
            lock (_albumCoverLoading) _albumCoverLoading.Remove(block.Key);
        }
    }

    private static BitmapImage? TryDecodeCover(byte[] bytes, int decodeWidth)
    {
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = decodeWidth;
            img.StreamSource = new MemoryStream(bytes);
            img.EndInit();
            img.Freeze();
            return img.PixelWidth > 0 ? img : null;
        }
        catch { return null; }
    }

    // ---------- 專輯區塊互動 ----------
    private void PlayAlbumButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is AlbumBlock block)
        {
            var first = block.Tracks.FirstOrDefault(t => !t.IsMissing);
            if (first == null) return;
            _queue = new List<Track>(block.Tracks);
            _pendingRandomNext = null;
            if (_shuffle) BuildShuffleQueue(first);
            PlayTrack(first);
        }
        e.Handled = true;
    }

    private void AlbumTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is Track t)
        {
            TrackList.SelectedItem = t;
            if (e.ClickCount >= 2) PlayFromVisible(t);
        }
    }

    // ---------- 格式標籤（右面板） ----------
    private void UpdateFormatPill()
    {
        if (_current == null)
        {
            PanelFormatText.Text = "—";
            PanelLyricsStateText.Text = "歌詞";
            return;
        }
        string ext = Path.GetExtension(_current.RealPath)
            .TrimStart('.').ToUpperInvariant();
        string detail = "";
        try
        {
            if (_reader != null)
            {
                var fmt = _reader.WaveFormat;
                detail = $" · {fmt.SampleRate / 1000.0:0.#} kHz";
                if (fmt.BitsPerSample > 0) detail += $" / {fmt.BitsPerSample}-bit";
            }
        }
        catch { }
        PanelFormatText.Text = ext.Length > 0 ? ext + detail : "—";
        FsFormatText.Text = PanelFormatText.Text;
        bool synced = _lyricLines.Any(l => l.TimeSecs >= 0);
        PanelLyricsStateText.Text = _lyricLines.Count == 0
            ? "歌詞"
            : _lyricLines[0].Text == "找不到歌詞" ? "歌詞：找不到"
            : synced ? "歌詞：同步" : "歌詞：純文字";
    }

    // ---------- 全螢幕分頁（舊版：封面／歌詞／接下來播放） ----------
    private string _fsPane = "cover";

    private void FsTabCover_Click(object sender, RoutedEventArgs e) => SetFsPane("cover");
    private void FsTabLyrics_Click(object sender, RoutedEventArgs e) => SetFsPane("lyrics");
    private void FsTabQueue_Click(object sender, RoutedEventArgs e) => SetFsPane("queue");

    private void SetFsPane(string pane)
    {
        _fsPane = pane;
        FsCoverPane.Visibility = pane == "cover" ? Visibility.Visible : Visibility.Collapsed;
        FsLyricsPane.Visibility = pane == "lyrics" ? Visibility.Visible : Visibility.Collapsed;
        FsQueuePane.Visibility = pane == "queue" ? Visibility.Visible : Visibility.Collapsed;
        void Mark(Button b, bool on)
        {
            b.Background = on
                ? (Brush)FindResource("SelectedBrush") : Brushes.Transparent;
            b.Foreground = (Brush)FindResource(on ? "TextBrush" : "MutedBrush");
        }
        Mark(FsTabCover, pane == "cover");
        Mark(FsTabLyrics, pane == "lyrics");
        Mark(FsTabQueue, pane == "queue");
        if (pane == "queue") RefreshQueuePanel(scrollToCurrent: true);
        if (pane == "lyrics")
        {
            if (_current != null && _lyricsPendingTrack == _current)
                _ = LoadLyricsAsync(_current);
            else
                UpdateActiveLyric(force: true);
        }
        SyncNowPlayingPanel(animate: false);
    }

    private void NowPlayingArea_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // 撳心形掣唔好同時開全螢幕（舊版行為）
        if (e.OriginalSource is DependencyObject src
            && FindAncestorButton(src) == NowHeartButton)
            return;
        if (!_fullscreen) OpenFullscreen("cover");
    }

    private static Button? FindAncestorButton(DependencyObject? src)
    {
        while (src != null)
        {
            if (src is Button b) return b;
            src = VisualTreeHelper.GetParent(src);
        }
        return null;
    }
}
