using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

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
    private string _artist = "";
    public string Artist
    {
        get => _artist;
        set
        {
            if (_artist == value) return;
            _artist = value;
            PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(nameof(Artist)));
            PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(nameof(MetaText)));
        }
    }
    public List<Track> Tracks { get; init; } = new();
    public Track FirstTrack => Tracks[0];

    // 專輯封面尺寸：左右欄都開 180；任一邊收起（或兩邊都
    // 收起）放大到 220，兩邊同時收起都係同一個 220，唔再加碼。
    // MainWindow 逐幀改呢個值做 motion，模板綁 CoverSize /
    // CoverColumnWidth，區塊定高跟住計。
    private double _coverSize = 180;
    public double CoverSize
    {
        get => _coverSize;
        set
        {
            if (Math.Abs(_coverSize - value) < 0.01) return;
            double oldBlockHeight = BlockHeight;
            _coverSize = value;
            PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(nameof(CoverSize)));
            PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(nameof(CoverColumnWidth)));
            // 大專輯區塊高由曲目數決定，封面放大唔改高：唔好
            // 逐幀通知 BlockHeight 令虛擬化面板以為高度變咗
            // 重計 extent／重排，淨係真係變高變矮先通知。
            if (Math.Abs(BlockHeight - oldBlockHeight) >= 0.01)
                PropertyChanged?.Invoke(this,
                    new PropertyChangedEventArgs(nameof(BlockHeight)));
        }
    }
    // 左欄闊 = 封面 + 26 間距（180→206、220→246）
    public GridLength CoverColumnWidth => new(_coverSize + 26);

    // 區塊定高（照模板計）：容器上下 padding 24＋左欄封面
    // CoverSize（封面下面唔再寫專輯名，右欄標題已有），或者
    // 右欄標題/歌手約 58＋每首 49（48 行高＋1 分隔線，歌名下
    // 加歌手名兩行），取大者。定高令虛擬化實現嗰陣唔使逐個
    // 量度、高度唔會因封面載入/文字而變，捲動 extent 修正同
    // 跳位少好多。
    public double BlockHeight =>
        24 + Math.Max(_coverSize, 58 + 49.0 * Tracks.Count);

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
    private double _albumCoverSize = 180;
    private int _albumCoverAnimGen;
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
        AlbumNavList.IsVisibleChanged += (_, _) =>
        {
            if (AlbumNavList.Visibility == Visibility.Visible)
                BuildSidebarAlbums();
        };
        ApplySidebarCollapsed(animate: false);
        UpdateAlbumCoverSize(animate: false);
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
        UpdateAlbumCoverSize(animate);
        if (!animate)
        {
            // 直接定寬前取消進行中欄寬動畫，唔好俾佢逐幀覆寫返
            // 同留低定寬裁剪（內容擠埋／食邊）。
            CancelColumnWidthAnimation(SidebarColumn);
            SidebarColumn.Width = new GridLength(_sidebarCollapsed ? 0 : 232);
            SidebarPanel.Visibility = _sidebarCollapsed
                ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        // 寬度補間跟主區一齊郁，唔再即刻跳位
        SidebarPanel.Visibility = Visibility.Visible;
        AnimateColumnWidth(SidebarColumn, _sidebarCollapsed ? 0 : 232,
            onDone: () =>
            {
                if (_sidebarCollapsed)
                    SidebarPanel.Visibility = Visibility.Collapsed;
            },
            panel: SidebarPanel);
    }

    // 封面放大 motion：左右欄都開 180，任一邊收起放大 220
    // （兩邊同時收起都係 220）。同欄寬動畫同節奏（320ms
    // smootherstep），逐幀改全部區塊 CoverSize，模板綁定跟住
    // 變；整數像素免亞像素震。界面動畫熄咗即時到位。
    private void UpdateAlbumCoverSize(bool animate)
    {
        double target = (_sidebarCollapsed || !_lyricsVisible) ? 220 : 180;
        int gen = ++_albumCoverAnimGen;
        double from = _albumCoverSize;
        // 清單檢視（或全螢幕蓋住主區）嗰陣專輯清單收起咗，
        // 封面放大根本睇唔到；之前照逐幀改晒百幾張專輯區塊
        // CoverSize（每張三個 PropertyChanged，隱藏容器綁定
        // 跟住失效），同清單逐幀重排疊埋——用戶回報清單收起
        // 左右欄 lag、專輯分組冇事，正係呢截多出嚟嘅白做。
        // 睇唔到就即時到位，切返專輯分組已經係啱尺寸。
        bool albumVisible = AlbumList.Visibility == Visibility.Visible
            && !_fullscreen;
        double ms = animate && albumVisible
            ? Motion.DurationMs(320) : 0;
        if (!IsLoaded || ms <= 0 || Math.Abs(from - target) < 0.5)
        {
            SetAlbumCoverSize(target);
            SetAlbumCoverScalingMode(animating: false);
            return;
        }
        // 動畫期間封面圖改 Linear 縮放：HighQuality（Fant）
        // 逐幀跟住尺寸重縮幾張大圖係專輯收欄 lag 嘅一截；
        // 完咗還原 HighQuality，靜止嗰陣清晰度不變。
        SetAlbumCoverScalingMode(animating: true);
        TimeSpan? lastFrame = null;
        double elapsed = 0;
        EventHandler? handler = null;
        handler = (_, args) =>
        {
            if (gen != _albumCoverAnimGen)
            {
                CompositionTarget.Rendering -= handler;
                return;
            }
            // 同欄寬動畫同一逐幀 dt 上限 20ms：幀遲到唔行
            // 雙倍路程跳一格（收起欄彈一下根源），封面同
            // 欄寬保持同步。
            var now = ((RenderingEventArgs)args).RenderingTime;
            if (lastFrame.HasValue)
                elapsed += Math.Min(
                    (now - lastFrame.Value).TotalMilliseconds, 20);
            lastFrame = now;
            double t = elapsed / ms;
            if (t >= 1)
            {
                CompositionTarget.Rendering -= handler;
                SetAlbumCoverSize(target);
                SetAlbumCoverScalingMode(animating: false);
                return;
            }
            double eased = EasePanelSlide(t);
            // 2px 一步：40px 路程 320ms，逐幀 1px 改尺寸即係
            // 逐幀通知全部區塊重排右欄曲目；2px 一步通知減半，
            // 欄寬本身逐幀行緊，封面步距睇唔出分別。尾段
            // 上面直接落 target，唔會停喺差 1px。
            SetAlbumCoverSize(
                Math.Round((from + (target - from) * eased) / 2) * 2);
        };
        CompositionTarget.Rendering += handler;
    }

    private void SetAlbumCoverSize(double size)
    {
        // 同一整數尺寸唔重寫百幾張區塊（動畫頭尾幾幀 eased
        // 值四捨五入後不變，之前照逐張通知）。
        if (Math.Abs(_albumCoverSize - size) < 0.01) return;
        _albumCoverSize = size;
        foreach (var b in _albumBlocks) b.CoverSize = size;
    }

    // 已實現專輯封面圖嘅縮放模式：動畫期間 Linear、靜止
    // HighQuality（模板預設）。專輯區塊入面得封面一張 Image
    // （曲目行冇細圖），行視覺樹搵 Image 就係封面。淨喺
    // 動畫開始／完結各行一次，唔逐幀行。
    private bool _albumCoverScalingLinear;

    private void SetAlbumCoverScalingMode(bool animating)
    {
        if (_albumCoverScalingLinear == animating) return;
        _albumCoverScalingLinear = animating;
        var mode = animating
            ? BitmapScalingMode.Linear
            : BitmapScalingMode.HighQuality;
        void Walk(DependencyObject node)
        {
            if (node is Image img
                && RenderOptions.GetBitmapScalingMode(img) != mode)
                RenderOptions.SetBitmapScalingMode(img, mode);
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
                Walk(VisualTreeHelper.GetChild(node, i));
        }
        Walk(AlbumList);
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
                Tag = theme,
                Background = new SolidColorBrush(
                    (Color)ColorConverter.ConvertFromString(theme.Accent)),
                BorderBrush = theme.Id == _theme.Id
                    ? (Brush)FindResource("TextBrush")
                    : (Brush)FindResource("BorderBrush"), // BuildThemeDots 轉 UI 時重建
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
        if (_uiVersion == 2) { ApplyXpPalette(); StyleXpChrome(); }
        else ApplyTitleBarStyle(); // 頂欄漸變深淺跟返新主題
        ThemeButtonText.Text = $"主題：{theme.Name}";
        BuildThemeDots();
        BuildPlaylistNav();
        UpdateShuffleRepeatButtons();
        UpdateNowHeart();
        UpdateViewToggleButtons();
        UpdateNavSelection();
        RefreshPlayerAccent();
        // 轉主題要重套外觀：材質/磨砂/自訂背景嘅半透明面板係
        // 主題色快照，淨 RefreshOverhaulBackground 會留舊主題色
        // 面板；ApplyAppearanceSettings 會跟新主題重計（連
        // backdrop 深淺色同主色）。啟動早期未 ready 就淨刷背景。
        if (_batch20Ready) ApplyAppearanceSettings();
        else RefreshOverhaulBackground();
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

    private void SetNavKind(string title, List<string>? order, string kind)
    {
        NavBeforeChange();
        _navKind = kind;
        SetNav(title, order);
        UpdateNavSelection();
        NavRecord();
    }

    private void UpdateNavSelection()
    {
        // 全部歌曲／讚好／清單行選中底色統一由滑動指示塊顯示
        // （SelectedBrush 資源引用，轉 UI/主題即刻跟新色，
        // 唔存舊色快照）；行本身透明底。
        RefreshSidebarSelection();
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
        // 轉清單/專輯分組停返同一個位，唔返最上：切換前記低
        // 畫面頂嗰首歌做錨點（連佢俾頂邊切走幾多），切換後
        // 捲到同一首歌返同一個畫面位置。兩邊行高唔同（清單
        // 55/首、專輯行 49/首加區塊標題），淨還原像素 offset
        // 會落咗去第二首歌，要以歌做錨。
        bool switching = album != _albumView && _uiVersion == 1;
        (Track? anchor, double intra) = switching
            ? CaptureMainViewAnchor(_albumView)
            : (null, 0.0);
        NavBeforeChange();
        _albumView = album;
        AppSettings.Set("mainView", album ? "album" : "list");
        UpdateViewToggleButtons();
        RefreshMainView();
        NavRecord();
        if (switching)
        {
            _mainViewSwitchGen++;
            RestoreMainViewAnchor(album, anchor, intra);
        }
    }

    private int _mainViewSwitchGen;
    // 專輯行 49（48+分隔線），區塊內第一行頂 = 上 padding 14
    // + 標題區約 56。清單行高 55，錨點直接量容器唔使常數。
    private const double AlbumRowH = 49;
    private const double AlbumRowTop = 70;

    // 錨點：畫面頂邊切緊嗰首歌 + 佢行頂俾切走嘅距離
    // （intra 正數=行頂喺畫面頂之上；專輯標題區嗰陣 intra
    // 負數=第一行仲喺畫面頂之下）。用已實現容器嘅實際位置
    // 量，唔用 offset+估高累計——虛擬化 offset 係估算空間，
    // 同真高度累計可以差幾千 px（專輯拖動偏移同一根源）。
    // 捲到最頂回 null，切換後照樣去返最頂。
    private (Track?, double) CaptureMainViewAnchor(bool album)
    {
        var list = album ? AlbumList : TrackList;
        var sv = FindScrollViewer(list);
        if (sv == null || sv.VerticalOffset <= 0
            || _visible.Count == 0)
            return (null, 0);
        CancelSmoothScroll(sv); // 飛輪滑行中途切換，停喺而家位置做錨
        for (int i = 0; i < list.Items.Count; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i)
                    is not FrameworkElement c
                || c.ActualHeight <= 0)
                continue;
            double top = c.TranslatePoint(new Point(0, 0), list).Y;
            if (top + c.ActualHeight <= 0) continue; // 快取區，喺畫面之上
            if (!album)
                return (c.DataContext as Track, -top);
            if (c.DataContext is not AlbumBlock block
                || block.Tracks.Count == 0)
                return (null, 0);
            double y = -top; // 畫面頂喺區塊入面幾深
            if (y < AlbumRowTop)
                return (block.Tracks[0], y - AlbumRowTop);
            int row = Math.Min(block.Tracks.Count - 1,
                (int)((y - AlbumRowTop) / AlbumRowH));
            return (block.Tracks[row],
                y - AlbumRowTop - row * AlbumRowH);
        }
        return (null, 0);
    }

    private void RestoreMainViewAnchor(bool album, Track? anchor,
        double intra)
    {
        var list = album ? AlbumList : TrackList;
        object? item = anchor;
        double rowTopInItem = 0;
        if (album && anchor != null)
        {
            item = null;
            foreach (var block in _albumBlocks)
            {
                int row = block.Tracks.IndexOf(anchor);
                if (row < 0) continue;
                item = block;
                rowTopInItem = AlbumRowTop + row * AlbumRowH;
                break;
            }
            if (item == null) return; // 錨點歌唔喺目前分組，唔亂捲
        }
        void Apply()
        {
            if (list.Visibility != Visibility.Visible) return;
            var sv = FindScrollViewer(list);
            if (sv == null) return;
            CancelSmoothScroll(sv);
            if (anchor == null || item == null)
            {
                // 切換前喺最頂：目標清單可能留住上次捲動位置
                // （清單收起唔重置 offset），明確捲返最頂。
                sv.ScrollToVerticalOffset(0);
                return;
            }
            // 先 ScrollIntoView 令目標容器實現，再量佢實際位置
            // 校正：唔可以直接 ScrollToVerticalOffset(真高度累計)，
            // 虛擬化 offset 係估算空間，落點會差好遠。
            list.ScrollIntoView(item!);
            list.UpdateLayout();
            for (int pass = 0; pass < 2; pass++)
            {
                if (list.ItemContainerGenerator.ContainerFromItem(item!)
                        is not FrameworkElement c)
                    break;
                double itemTop =
                    c.TranslatePoint(new Point(0, 0), list).Y;
                // 想錨點行頂停喺畫面頂之上 intra px，即 shift 咁多
                double shift = itemTop + rowTopInItem + intra;
                if (Math.Abs(shift) < 1) break;
                double next = Math.Clamp(sv.VerticalOffset + shift,
                    0, Math.Max(0, sv.ScrollableHeight));
                if (Math.Abs(next - sv.VerticalOffset) < 0.5) break;
                sv.ScrollToVerticalOffset(next);
                list.UpdateLayout();
            }
        }
        Apply();
        // 版面未計好嗰陣即時校正可能俾夾住，Loaded 再校一次；
        // 世代守衛免快速來回切換嗰陣舊校正覆寫新位置。
        int gen = _mainViewSwitchGen;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (gen == _mainViewSwitchGen) Apply();
        });
    }

    private void UpdateViewToggleButtons() => SlideViewToggleIndicator();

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
            // 同名專輯唔分歌手拆組（合輯唔同歌手同一張專輯）；
            // 但碟號分返開（DISC1/DISC2 兩組），鍵用 AlbumGroupKey
            // 唔好用剝碟號嘅 NormalizeAlbum（嗰個係封面共用）。
            // 未知專輯先按歌手分，免全部未知歌併成一大組。
            string key = _artistView
                ? "artist\n" + album.ToLowerInvariant()
                : string.IsNullOrWhiteSpace(t.Album)
                    ? "unknown\n" + artist.ToLowerInvariant()
                    : "album\n" + AlbumGroupKey(album);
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
            if (!_artistView && block.Tracks.Count > 0
                && !string.Equals(block.Artist, t.Artist,
                    StringComparison.OrdinalIgnoreCase)
                && block.Artist != "多位歌手")
                block.Artist = "多位歌手";
            block.Tracks.Add(t);
        }
        foreach (var b in blocks) b.CoverSize = _albumCoverSize;
        foreach (var old in _albumBlocks) old.CoverLarge = null;
        _albumBlocks = blocks;
        AlbumList.ItemsSource = _albumBlocks;
        // 預載頭幾個專輯大封面，捲到之前已清晰
        foreach (var b in blocks.Take(6))
            _ = EnsureAlbumCoverAsync(b);
    }

    private void BuildSidebarAlbums()
    {
        // AlbumNavList 目前收起唔顯示：唔好每次載入都砌成批
        // AlbumBlock 綁住。日後顯示返嗰陣 IsVisibleChanged 會重建。
        if (AlbumNavList.Visibility != Visibility.Visible)
        {
            _sidebarAlbums = new List<AlbumBlock>();
            return;
        }
        var blocks = new List<AlbumBlock>();
        var byKey = new Dictionary<string, AlbumBlock>();
        foreach (var t in _all)
        {
            if (string.IsNullOrWhiteSpace(t.Album)) continue;
            // 側欄同主區一致：同名專輯唔分歌手拆組，碟號分返開
            string key = "album\n" + AlbumGroupKey(t.Album);
            if (!byKey.TryGetValue(key, out var block))
            {
                block = new AlbumBlock { Album = t.Album, Artist = t.Artist, Key = key };
                byKey[key] = block;
                blocks.Add(block);
            }
            if (block.Tracks.Count > 0
                && !string.Equals(block.Artist, t.Artist,
                    StringComparison.OrdinalIgnoreCase)
                && block.Artist != "多位歌手")
                block.Artist = "多位歌手";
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
        // 容器回收換咗專輯：舊區塊嘅 320px 大封面即刻放手
        // （快取保留最近 48 張俾捲返轉頭），唔好成個 _albumBlocks
        // 清單每個去過嘅專輯都留住一張大圖（100 張約 40MB）。
        if (e.OldValue is AlbumBlock old && old != e.NewValue)
            old.CoverLarge = null;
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
            if (_albumCoverLoading.Contains(block.Key)) return;
        }
        // 捲動中途唔解碼 360px 大封面（同細封面同一理由）：
        // 快取命中上面已顯示，未命中延到停低先載。
        if (ListScrollActive)
        {
            DeferAlbumCover(block);
            return;
        }
        lock (_albumCoverCache)
        {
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
                        found = TryDecodeCover(bytes, 320);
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
                    // 上限 48 張（320px 約 0.4MB/張，合共約 19MB）；
                    // 之前 200 張上限約 99MB，Clear 又因區塊仲引用
                    // 住實際冇釋放。逐出最舊，唔成個清晒集體重解。
                    _albumCoverCache.Remove(block.Key);
                    _albumCoverCache[block.Key] = bmp;
                    while (_albumCoverCache.Count > 48)
                        _albumCoverCache.Remove(
                            _albumCoverCache.Keys.First());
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
        // 拖專輯/拖歌放手嗰下唔當撳播放掣，免播錯嗰個位置。
        if (DragJustEnded) { e.Handled = true; return; }
        if (sender is Button b && b.Tag is AlbumBlock block)
        {
            var first = block.Tracks.FirstOrDefault(t => !t.IsMissing);
            if (first == null) return;
            _queue = new List<Track>(block.Tracks);
            _pendingRandomNext = null;
            if (_shuffle) BuildShuffleQueue(first);
            PlayTrack(first, manualNav: true);
        }
        e.Handled = true;
    }

    // 專輯分組行多選：之前寫死 SelectedItem=t，Ctrl/Shift 點揀
    // 都淨係一首。選取集合共用 TrackList.SelectedItems（清單檢視
    // 同右鍵選單同一批），底色靠 Track.IsMultiSelected 顯示。
    private void AlbumTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not Track t)
            return;
        if (FindAncestorButton(e.OriginalSource as DependencyObject) != null)
        {
            _dblClickCandidate = null;
            return; // 心心掣唔改選取
        }
        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;
        if (shift && TrySelectShiftRange(t, t, ctrl))
        {
            // 錨點可以係成張專輯嗰段：Shift 撳專輯上面/下面
            // 嘅歌都連埋成張專輯，唔清走專輯其餘歌。
        }
        else if (ctrl && e.ClickCount == 1)
        {
            if (TrackList.SelectedItems.Contains(t))
                TrackList.SelectedItems.Remove(t);
            else
                TrackList.SelectedItems.Add(t);
            SetSelectionAnchor(t);
        }
        else if (e.ClickCount == 1)
        {
            TrackList.SelectedItems.Clear();
            TrackList.SelectedItem = t;
            SetSelectionAnchor(t);
        }
        SyncMultiSelectedVisual();
        // 雙擊唔即刻播：撳一下選歌、即刻再撳住想拉嗰下會俾
        // 系統當雙擊，未拉就播咗。記候選，放手冇拖先播。
        _dblClickCandidate =
            e.ClickCount >= 2 && !ctrl && !shift && !DragJustEnded
                ? t : null;
        _dblClickPos = e.GetPosition(AlbumList);
    }

    private void AlbumTrack_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not Track t)
            return;
        if (_dblClickCandidate != t) return;
        _dblClickCandidate = null;
        Point upPos = e.GetPosition(AlbumList);
        if (DragJustEnded || _albumDragging) return;
        if (Math.Abs(upPos.X - _dblClickPos.X) >= 12
            || Math.Abs(upPos.Y - _dblClickPos.Y) >= 12)
            return;
        PlayFromVisible(t);
        e.Handled = true;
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
    // 上次全螢幕頁面只記喺今次執行期間（底欄歌位同右下全螢幕掣
    // 共用），唔寫入設定檔；重開程式還原預設封面頁。
    private string _fsPane = "cover";

    private void FsTabCover_Click(object sender, RoutedEventArgs e) => SetFsPane("cover");
    private void FsTabLyrics_Click(object sender, RoutedEventArgs e) => SetFsPane("lyrics");
    private void FsTabQueue_Click(object sender, RoutedEventArgs e) => SetFsPane("queue");

    private void SetFsPane(string pane)
    {
        NavBeforeChange();
        string prevPane = _fsPane;
        _fsPane = pane;
        FsCoverPane.Visibility = pane == "cover" ? Visibility.Visible : Visibility.Collapsed;
        FsLyricsPane.Visibility = pane == "lyrics" ? Visibility.Visible : Visibility.Collapsed;
        FsQueuePane.Visibility = pane == "queue" ? Visibility.Visible : Visibility.Collapsed;
        // 全螢幕分頁切換：入嗰頁跟分頁次序方向輕滑淡入，
        // 唔再硬跳。開全螢幕嗰下（_fullscreen 未 true）唔行，
        // 入場動畫已經包咗，唔疊兩層。
        if (_fullscreen && prevPane != pane)
        {
            int Order(string x) => x == "cover" ? 0 : x == "lyrics" ? 1 : 2;
            double dir = Order(pane) > Order(prevPane) ? 1 : -1;
            FrameworkElement incoming = pane == "cover" ? FsCoverPane
                : pane == "lyrics" ? FsLyricsPane : FsQueuePane;
            FadeSlideIn(incoming, fromY: 8, fromX: dir * 16,
                ms: 240, fromOpacity: 0.2);
        }
        RefreshStaticCoverClips();
        void Mark(Button b, bool on)
        {
            if (on) b.SetResourceReference(Button.BackgroundProperty, "SelectedBrush");
            else b.Background = Brushes.Transparent;
            b.SetResourceReference(Button.ForegroundProperty,
                on ? "TextBrush" : "MutedBrush");
        }
        Mark(FsTabCover, pane == "cover");
        Mark(FsTabLyrics, pane == "lyrics");
        Mark(FsTabQueue, pane == "queue");
        if (pane == "queue") RefreshQueuePanel(scrollToCurrent: true);
        if (pane == "lyrics")
        {
            // 取消同步掣字跟設定開關（開機嗰陣設定可能已經係熄，
            // XAML 預設字未必啱，入頁先對一次）。
            RefreshLyricsSyncButton();
            if (_current != null && _lyricsPendingTrack == _current)
                _ = LoadLyricsAsync(_current);
            else
                UpdateActiveLyric(force: true);
        }
        SyncNowPlayingPanel(animate: false);
        NavRecord();
    }

    private void NowPlayingArea_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // 撳心形掣唔好同時開全螢幕（舊版行為）
        if (e.OriginalSource is DependencyObject src
            && FindAncestorButton(src) == NowHeartButton)
            return;
        ToggleFullscreenFromBar();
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
