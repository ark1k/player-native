using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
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
    // 年份試過讀（讀唔到/冇年份都算）：冇呢個記錄嗰陣，
    // 冇年份專輯每次容器回收都因 YearText 空而重解大封面。
    private static readonly HashSet<string> _albumYearAttempted = new();

    // 合輯拆單曲判定：同一個專輯有多位歌手，而且每一首都有
    // 自己封面、封面又全部唔同，先逐首拆成單曲區塊（歌名做
    // 標題、歌手/年份/1 首做副題）。有任何一首冇自己封面，
    // 或者有兩首封面相同，都照舊成張專輯一組——唔好淨係因為
    // 歌手唔同就拆。封面要逐首開檔核對，唔可以喺 UI 線程
    // 同步做：先照舊分組顯示，背景掃完確認先重排拆開。
    private readonly Dictionary<string, bool> _splitAlbumDecisions = new();
    private readonly HashSet<string> _splitAlbumQueued = new();
    private readonly Queue<(string Key, Track[] Tracks, int Gen)>
        _splitAlbumQueue = new();
    private bool _splitAlbumScanning;
    private int _splitAlbumScanGen;
    private int _splitAlbumDecisionVersion;
    // 逐首自己封面簽名快取（背景線程用，lock 保護）：來源
    // 指紋變咗先重掃，唔好每次切換清單都逐首開檔。
    private readonly Dictionary<string, (string Stamp, string? Signature)>
        _ownCoverSignatures = new();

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

    private void SetNavKind(string title, List<string>? order, string kind,
        string? playlistId = null)
    {
        NavBeforeChange();
        _navKind = kind;
        _navPlaylistId = kind == "playlist" ? playlistId : null;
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

    private List<Track>? _albumBlocksVisibleSnapshot;
    private bool _albumBlocksArtistView;
    private int _albumBlocksDecisionVersion = -1;

    private void RebuildAlbumBlocks()
    {
        // 可見集合+分組方式冇變就重用現有區塊，唔換
        // ItemsSource（換親捲動位置重置、封面重載）。
        // 用實際曲目序列比對唔用 int 雜湊簽名：刪歌後雜湊
        // 撞中會早退重用含已刪歌嘅舊區塊，之後封面/選取/
        // 右鍵全部對住 stale 區塊。
        if (_albumBlocksVisibleSnapshot != null
            && _albumBlocksArtistView == _artistView
            && _albumBlocksDecisionVersion
                == _splitAlbumDecisionVersion
            && _albumBlocksVisibleSnapshot.SequenceEqual(_visible)
            && (_albumBlocks.Count > 0 || _visible.Count == 0))
        {
            if (!ReferenceEquals(AlbumList.ItemsSource, _albumBlocks))
                AlbumList.ItemsSource = _albumBlocks;
            return;
        }
        _albumBlocksVisibleSnapshot = _visible.ToList();
        _albumBlocksArtistView = _artistView;
        _albumBlocksDecisionVersion = _splitAlbumDecisionVersion;
        var oldByKey = new Dictionary<string, AlbumBlock>();
        foreach (var old in _albumBlocks) oldByKey.TryAdd(old.Key, old);
        var blocks = BuildAlbumBlocks(_visible, _artistView,
            skipUnknownAlbum: false, assignIndex: true);
        // 同鍵同曲目序列嘅舊區塊重用（保留大封面/年份），
        // 淨係真係變咗嘅區塊先換新物件。
        for (int i = 0; i < blocks.Count; i++)
        {
            if (oldByKey.TryGetValue(blocks[i].Key, out var old)
                && old.Tracks.SequenceEqual(blocks[i].Tracks))
            {
                old.Artist = blocks[i].Artist;
                blocks[i] = old;
            }
        }
        foreach (var b in blocks) b.CoverSize = _albumCoverSize;
        foreach (var old in _albumBlocks)
            if (!blocks.Contains(old)) old.CoverLarge = null;
        // 換 ItemsSource 前記低捲動位置，換完還原，唔跳返頂
        var albumSv = FindScrollViewer(AlbumList);
        double scrollOffset = albumSv?.VerticalOffset ?? 0;
        _albumBlocks = blocks;
        AlbumList.ItemsSource = _albumBlocks;
        if (albumSv != null && scrollOffset > 0)
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Loaded,
                () => albumSv.ScrollToVerticalOffset(Math.Min(
                    scrollOffset, albumSv.ScrollableHeight)));
        // 預載頭幾個專輯大封面，捲到之前已清晰
        foreach (var b in blocks.Take(6))
            _ = EnsureAlbumCoverAsync(b);
    }

    // 主區/側欄共用分組：先按專輯（或歌手頁按歌手）砌原始組，
    // 合輯判定確認拆單曲先逐首展開。拆出嚟每首一個區塊，
    // 標題用歌名、副題用返自己歌手（年份照舊逐區塊讀），
    // 同正常單曲區塊一模一樣；唔拆嗰啲照舊專輯名/多位歌手。
    private List<AlbumBlock> BuildAlbumBlocks(IEnumerable<Track> source,
        bool artistView, bool skipUnknownAlbum, bool assignIndex)
    {
        var rawGroups = new List<(string Key, string Album,
            List<Track> Tracks)>();
        var rawByKey = new Dictionary<string, int>();
        // 同一 Path 重複入嚟只留一首：拆單曲區塊鍵包 Path，
        // 重複會出兩個同 Key 區塊，重用邏輯仲可能將同一個
        // 舊區塊物件塞入清單兩次，虛擬化清單 duplicate item
        // 易 crash。同名唔同檔 Path 唔同，照兩首入組。
        var seenPaths = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var t in source)
        {
            if (!seenPaths.Add(t.Path)) continue;
            if (skipUnknownAlbum && string.IsNullOrWhiteSpace(t.Album))
                continue;
            string album = artistView
                ? (string.IsNullOrWhiteSpace(t.Artist) ? "未知歌手" : t.Artist)
                : (string.IsNullOrWhiteSpace(t.Album) ? "未知專輯" : t.Album);
            // 同名專輯唔分歌手拆組（合輯唔同歌手同一張專輯）；
            // 但碟號分返開（DISC1/DISC2 兩組），鍵用 AlbumGroupKey
            // 唔好用剝碟號嘅 NormalizeAlbum（嗰個係封面共用）。
            // 未知專輯先按歌手分，免全部未知歌併成一大組。
            string key = artistView
                ? "artist\n" + album.ToLowerInvariant()
                : string.IsNullOrWhiteSpace(t.Album)
                    ? "unknown\n" + t.Artist.ToLowerInvariant()
                    : "album\n" + AlbumGroupKey(album);
            if (!rawByKey.TryGetValue(key, out int groupIndex))
            {
                groupIndex = rawGroups.Count;
                rawByKey[key] = groupIndex;
                rawGroups.Add((key, album, new List<Track>()));
            }
            rawGroups[groupIndex].Tracks.Add(t);
        }

        var blocks = new List<AlbumBlock>();
        foreach (var (key, album, tracks) in rawGroups)
        {
            if (!artistView && ShouldSplitAlbumGroup(key, tracks))
            {
                foreach (var t in tracks)
                {
                    if (assignIndex) t.AlbumIndexText = "01";
                    blocks.Add(new AlbumBlock
                    {
                        Album = string.IsNullOrWhiteSpace(t.Title)
                            ? album : t.Title,
                        Artist = string.IsNullOrWhiteSpace(t.Artist)
                            ? "未知歌手" : t.Artist,
                        Key = key + "\nsingle\n" + t.Path,
                        Tracks = new List<Track> { t },
                    });
                }
                continue;
            }
            string artist = artistView ? "" : tracks[0].Artist;
            if (!artistView && tracks.Any(t => !string.Equals(
                    tracks[0].Artist, t.Artist,
                    StringComparison.OrdinalIgnoreCase)))
                artist = "多位歌手";
            if (assignIndex)
                for (int i = 0; i < tracks.Count; i++)
                    tracks[i].AlbumIndexText = (i + 1).ToString("00");
            blocks.Add(new AlbumBlock
            {
                Album = album,
                Artist = artist,
                Key = key,
                Tracks = new List<Track>(tracks),
            });
        }
        return blocks;
    }

    // 拆單曲門檻：多過一首、專輯名齊、至少兩位唔同主歌手，
    // 而且背景掃描確認每一首都有自己封面兼全部唔同。
    // 未掃完/掃到唔合資格都照舊成組，唔預先拆。
    private bool ShouldSplitAlbumGroup(string key,
        IReadOnlyList<Track> tracks)
    {
        if (tracks.Count < 2
            || tracks.Any(t => string.IsNullOrWhiteSpace(t.Album)))
            return false;
        var artists = new HashSet<string>();
        foreach (var t in tracks)
        {
            string artist = NormalizeAlbumText(t.ArtistKey);
            if (artist.Length == 0
                || artist is "未知歌手" or "未知藝人" or "多位歌手"
                    or "合輯" or "unknown" or "unknown artist"
                    or "various" or "various artists")
                continue;
            artists.Add(artist);
            if (artists.Count >= 2) break;
        }
        if (artists.Count < 2) return false;
        string decisionKey = SplitAlbumDecisionKey(key, tracks);
        if (_splitAlbumDecisions.TryGetValue(decisionKey, out bool split))
            return split;
        QueueSplitAlbumScan(decisionKey, tracks);
        return false;
    }

    private static string SplitAlbumDecisionKey(string key,
        IReadOnlyList<Track> tracks)
    {
        // 判定跟實際曲目集合+來源指紋走：清單子集、刷新換咗
        // 封面來源、釘選唔同，都唔可以沿用舊判定。
        var sb = new StringBuilder(key);
        foreach (var t in tracks.OrderBy(t => t.Path,
                     StringComparer.Ordinal))
            sb.Append('\n').Append(t.Path)
                .Append('\n').Append(t.SourceStamp)
                .Append('\n').Append(t.PinnedCover)
                .Append('\n').Append(t.CoverPath);
        return "split\n" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(sb.ToString())))[..24];
    }

    private void QueueSplitAlbumScan(string decisionKey,
        IReadOnlyList<Track> tracks)
    {
        if (!_splitAlbumQueued.Add(decisionKey)) return;
        _splitAlbumQueue.Enqueue((decisionKey, tracks.ToArray(),
            _splitAlbumScanGen));
        if (_splitAlbumScanning) return;
        _splitAlbumScanning = true;
        _ = ProcessSplitAlbumQueueAsync();
    }

    private async Task ProcessSplitAlbumQueueAsync()
    {
        try
        {
            while (_splitAlbumQueue.Count > 0)
            {
                var item = _splitAlbumQueue.Dequeue();
                bool split = false;
                try
                {
                    split = await Task.Run(
                        () => AllOwnCoversDistinct(item.Tracks));
                }
                catch { }
                // 釘選封面失效會清判定兼升世代：舊掃描結果唔好
                // 寫返入嚟，亦唔好刪走新一輪排隊標記。
                if (item.Gen != _splitAlbumScanGen) continue;
                _splitAlbumQueued.Remove(item.Key);
                // 判定 key 跟可見子集走，session 內只加唔減；
                // 封頂清走，重掃係背景做唔阻介面。
                if (_splitAlbumDecisions.Count > 2000)
                    _splitAlbumDecisions.Clear();
                _splitAlbumDecisions[item.Key] = split;
                if (!split) continue;
                _splitAlbumDecisionVersion++;
                await WaitForSplitAlbumRebuildIdleAsync();
                if (item.Gen != _splitAlbumScanGen) continue;
                RebuildAlbumBlocksPreservingAnchor();
                if (AlbumNavList.Visibility == Visibility.Visible)
                    BuildSidebarAlbums();
            }
        }
        finally
        {
            _splitAlbumScanning = false;
            if (_splitAlbumQueue.Count > 0)
            {
                _splitAlbumScanning = true;
                _ = ProcessSplitAlbumQueueAsync();
            }
        }
    }

    private async Task WaitForSplitAlbumRebuildIdleAsync()
    {
        // 拖緊歌/專輯或者捲緊嗰陣唔重排區塊，免拖動目標同
        // 捲動位置俾拆分推走；停低先拆。
        while ((_albumDragging || _trackDragging || ListScrollActive)
               && AlbumList.Visibility == Visibility.Visible)
            await Task.Delay(120);
    }

    private void RebuildAlbumBlocksPreservingAnchor()
    {
        if (AlbumList.Visibility != Visibility.Visible) return;
        var sv = FindScrollViewer(AlbumList);
        double offset = sv?.VerticalOffset ?? 0;
        var (anchor, intra) = CaptureMainViewAnchor(album: true);
        RebuildAlbumBlocks();
        // 拆分令上面區塊變高，淨還原像素 offset 會落去第二首；
        // 有錨點就以歌做準還原。錨點量唔到又唔喺頂嗰陣唔好
        // 捲返頂，保留 RebuildAlbumBlocks 嘅像素還原。
        if (anchor != null || offset <= 0)
        {
            _mainViewSwitchGen++;
            RestoreMainViewAnchor(album: true, anchor, intra);
        }
    }

    private async Task RebuildSplitAlbumViewsAsync(int gen)
    {
        await WaitForSplitAlbumRebuildIdleAsync();
        if (gen != _splitAlbumScanGen) return;
        RebuildAlbumBlocksPreservingAnchor();
        if (AlbumNavList.Visibility == Visibility.Visible)
            BuildSidebarAlbums();
    }

    // 移除歌曲後，排緊隊嘅拆單曲掃描入面可能有已移除嗰首：
    // 掃完寫判定+重排區塊嗰陣會對住 stale 曲目集。清走含
    // 已移除歌嘅排隊掃描同佢嘅封面簽名，判定版本升一格令
    // 專輯區塊重建唔沿用舊 signature 早退。
    internal void PruneSplitAlbumScan(HashSet<Track> removed)
    {
        if (removed.Count == 0) return;
        lock (_ownCoverSignatures)
            foreach (var t in removed)
                _ownCoverSignatures.Remove(t.Path);
        if (_splitAlbumQueue.Count > 0)
        {
            var kept = _splitAlbumQueue
                .Where(item => !item.Tracks.Any(removed.Contains))
                .ToList();
            if (kept.Count != _splitAlbumQueue.Count)
            {
                _splitAlbumQueue.Clear();
                _splitAlbumQueued.Clear();
                foreach (var item in kept)
                {
                    _splitAlbumQueue.Enqueue(item);
                    _splitAlbumQueued.Add(item.Key);
                }
            }
        }
        _splitAlbumDecisionVersion++;
        // 受影響專輯嘅大封面快取失效：快取鍵係專輯名，
        // 刪走嗰首如果正係封面來源，留低會令同名專輯/
        // 同名歌繼續顯示已刪嗰首嘅封面。
        var affectedKeys = _albumBlocks.Concat(_sidebarAlbums)
            .Where(b => b.Tracks.Any(removed.Contains))
            .Select(b => b.Key)
            .Distinct()
            .ToList();
        if (affectedKeys.Count > 0)
            lock (_albumCoverCache)
                foreach (string key in affectedKeys)
                {
                    _albumCoverCache.Remove(key);
                    _albumCoverMissing.Remove(key);
                }
    }

    // 釘選/清除釘選封面後，拆分判定可能即刻唔成立或者新成立：
    // 清走判定重掃，唔好沿用舊封面嘅結論。
    internal void ClearSplitAlbumDecisions(Track track)
    {
        lock (_ownCoverSignatures)
            _ownCoverSignatures.Remove(track.Path);
        _splitAlbumScanGen++;
        _splitAlbumDecisionVersion++;
        _splitAlbumDecisions.Clear();
        _splitAlbumQueued.Clear();
        _splitAlbumQueue.Clear();
        _ = RebuildSplitAlbumViewsAsync(_splitAlbumScanGen);
    }

    private bool AllOwnCoversDistinct(Track[] tracks)
    {
        var seen = new HashSet<string>();
        foreach (var track in tracks)
        {
            string? signature = OwnCoverSignature(track);
            if (signature == null || !seen.Add(signature))
                return false;
        }
        return seen.Count == tracks.Length;
    }

    // 自己封面簽名：跟顯示次序（釘選 > DB > 內嵌 > folder/
    // 上層圖）揀第一張解到嘅圖嚟雜湊。唔計同專輯 donor 後備，
    // 冇自己封面就回 null，成組唔拆；共用同一張圖（同一
    // folder 圖/同一內嵌圖）簽名相同，一樣唔拆。
    private string? OwnCoverSignature(Track track)
    {
        string stamp = OwnCoverSourceStamp(track);
        lock (_ownCoverSignatures)
        {
            if (_ownCoverSignatures.TryGetValue(track.Path, out var hit)
                && hit.Stamp == stamp)
                return hit.Signature;
        }
        string? signature = null;
        foreach (var (_, bytes) in CoverCandidates(track))
        {
            if (TryDecodeCover(bytes, 16) == null) continue;
            signature = Convert.ToHexString(SHA256.HashData(bytes));
            break;
        }
        lock (_ownCoverSignatures)
        {
            if (_ownCoverSignatures.Count > 5000)
                _ownCoverSignatures.Clear();
            _ownCoverSignatures[track.Path] = (stamp, signature);
        }
        return signature;
    }

    private static string OwnCoverSourceStamp(Track track)
    {
        static string FileStamp(string? path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            try
            {
                var file = new FileInfo(path);
                return file.Exists
                    ? $"{path}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"
                    : path + "|missing";
            }
            catch { return path; }
        }
        static string DirStamp(string? dir)
        {
            if (string.IsNullOrEmpty(dir)) return "";
            try
            {
                return Directory.GetLastWriteTimeUtc(dir).Ticks
                    .ToString();
            }
            catch { return ""; }
        }
        string? dir = Path.GetDirectoryName(track.RealPath);
        string? parent = dir == null
            ? null : Directory.GetParent(dir)?.FullName;
        return string.Join("\n",
            track.SourceStamp ?? "",
            FileStamp(track.PinnedCover),
            FileStamp(track.CoverPath),
            FileStamp(track.RealPath),
            DirStamp(dir),
            DirStamp(parent));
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
        // 側欄同主區同一套分組（包括合輯拆單曲判定），
        // 唔好一邊拆咗另一邊仲係成張專輯。
        string? selectedKey =
            (AlbumNavList.SelectedItem as AlbumBlock)?.Key;
        var blocks = BuildAlbumBlocks(_all, artistView: false,
            skipUnknownAlbum: true, assignIndex: false);
        _sidebarAlbums = blocks;
        _albumNavRebuilding = true;
        AlbumNavList.ItemsSource = _sidebarAlbums;
        // 選中嗰張專輯拆成單曲（或單曲併返專輯）嗰陣，選取
        // 跟去對應區塊，唔好突然冇咗。
        AlbumNavList.SelectedItem = selectedKey == null
            ? null
            : blocks.FirstOrDefault(b => b.Key == selectedKey)
              ?? blocks.FirstOrDefault(b => b.Key.StartsWith(
                  selectedKey + "\nsingle\n", StringComparison.Ordinal))
              ?? blocks.FirstOrDefault(b => selectedKey.StartsWith(
                  b.Key + "\nsingle\n", StringComparison.Ordinal));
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
        // （快取保留最近 32 張俾捲返轉頭），唔好成個 _albumBlocks
        // 清單每個去過嘅專輯都留住一張大圖（100 張約 40MB）。
        if (e.OldValue is AlbumBlock old && old != e.NewValue)
            old.CoverLarge = null;
        if (e.NewValue is AlbumBlock b)
            _ = EnsureAlbumCoverAsync(b);
    }

    private async System.Threading.Tasks.Task EnsureAlbumCoverAsync(AlbumBlock block)
    {
        int coverGen = AlbumCoverGen(block.Key);
        bool needCover, needYear;
        lock (_albumCoverCache)
        {
            if (_albumCoverCache.TryGetValue(block.Key, out var hit)
                && AlbumCoverGen(block.Key) == coverGen)
            {
                block.CoverLarge = hit;
                // 真 LRU：命中搬去尾，捲返去嘅專輯唔好照俾逐出，
                // 上限 32 張先做到同之前 48 張差唔多命中率。
                _albumCoverCache.Remove(block.Key);
                _albumCoverCache[block.Key] = hit;
            }
            needYear = block.YearText.Length == 0
                && !_albumYearAttempted.Contains(block.Key);
            needCover = block.CoverLarge == null
                && !_albumCoverMissing.Contains(block.Key);
            // 封面已顯示（快取命中）兼年份試過：即刻返，唔好
            // 因冇年份每次回收重解 320px 大封面。
            if (!needCover && !needYear) return;
            if (_albumCoverLoading.Contains(block.Key))
            {
                lock (_coverGenLock)
                    _albumCoverReloadPending[block.Key] = (block, coverGen);
                return;
            }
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
            if (!_albumCoverLoading.Add(block.Key))
            {
                lock (_coverGenLock)
                    _albumCoverReloadPending[block.Key] = (block, coverGen);
                return;
            }
        }
        try
        {
            var (bmp, year) = await System.Threading.Tasks.Task.Run(() =>
            {
                BitmapImage? found = null;
                if (needCover)
                {
                    // 掃到搵到為止，唔淨頭 4 首就負快取成張專輯：
                    // 有釘選/CoverPath/縮圖嘅排先，通常第一首就中。
                    foreach (var track in block.Tracks
                                 .OrderByDescending(t =>
                                     !string.IsNullOrEmpty(t.PinnedCover))
                                 .ThenByDescending(t =>
                                     !string.IsNullOrEmpty(t.CoverPath))
                                 .ThenByDescending(t => t.CoverThumb != null))
                    {
                        foreach (var (_, bytes) in CoverCandidates(track))
                        {
                            found = TryDecodeCover(bytes, 320);
                            if (found != null) break;
                        }
                        if (found != null) break;
                    }
                }
                string yearText = "";
                if (needYear)
                {
                    try
                    {
                        using var file = TagLib.File.Create(block.FirstTrack.RealPath);
                        uint y = file.Tag.Year;
                        if (y > 0) yearText = y.ToString();
                    }
                    catch { }
                }
                return (found, yearText);
            });
            // 世代過期（釘選失效後舊載入遲到）：唔寫快取/UI
            if (AlbumCoverGen(block.Key) != coverGen) return;
            if (year.Length > 0) block.YearText = year;
            lock (_albumCoverCache)
            {
                if (AlbumCoverGen(block.Key) != coverGen) return;
                if (needYear)
                {
                    if (_albumYearAttempted.Count > 5000)
                        _albumYearAttempted.Clear();
                    _albumYearAttempted.Add(block.Key);
                }
                if (bmp != null)
                {
                    // 上限 32 張（320px 約 0.4MB/張，合共約 13MB；
                    // 可見區塊加虛擬化快取頁最多十零張，32 張夠
                    // 捲返轉頭唔重解，再多就係白留 RAM）。逐出
                    // 最舊，唔成個清晒集體重解。
                    _albumCoverCache.Remove(block.Key);
                    _albumCoverCache[block.Key] = bmp;
                    while (_albumCoverCache.Count > 32)
                        _albumCoverCache.Remove(
                            _albumCoverCache.Keys.First());
                }
                else if (needCover && _albumCoverMissing.Count < 5000)
                {
                    _albumCoverMissing.Add(block.Key);
                }
            }
            if (bmp != null && AlbumCoverGen(block.Key) == coverGen)
                block.CoverLarge = bmp;
        }
        catch { }
        finally
        {
            lock (_albumCoverCache) _albumCoverLoading.Remove(block.Key);
            (AlbumBlock Block, int Gen)? pending = null;
            lock (_coverGenLock)
            {
                if (_albumCoverReloadPending.TryGetValue(block.Key,
                        out var hit))
                {
                    pending = hit;
                    _albumCoverReloadPending.Remove(block.Key);
                }
            }
            if (pending is { } again)
                _ = EnsureAlbumCoverAsync(again.Block);
        }
    }

    private static BitmapImage? TryDecodeCover(byte[] bytes, int decodeWidth)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var img = DecodeCapped(ms, decodeWidth); // 兩維封頂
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
        AlbumList.Focus(); // 鍵盤跟返清單，唔好打字入咗搜尋框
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
        var display = DisplayTrack;
        if (display == null)
        {
            PanelFormatText.Text = "—";
            PanelLyricsStateText.Text = "歌詞";
            return;
        }
        string ext = Path.GetExtension(display.RealPath)
            .TrimStart('.').ToUpperInvariant();
        string detail = "";
        try
        {
            // 切歌預備期間 _reader 仲係舊歌，唔好將舊格式
            // detail 套落新歌；換入完成 Finish 會再更新。
            if (_reader != null && display == _current)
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

    // 全螢幕分頁 transition（跟 preview）：封面唔係兩頁各自
    // 一張圖交叉淡化，而係同一張共用封面由中間 430 縮去左邊
    // 320（歌詞/接下來播放），或者由左邊放大返中間；歌詞同
    // 接下來播放之間封面位置同 size 完全唔郁，淨係右邊內容
    // 跟分頁方向滑入滑出。快速連撳分頁嗰陣由封面當刻位置同
    // 內容當刻透明度接住行，唔跳返起點。
    private int _fsPaneTransitionGen;
    private EventHandler? _fsPaneTransitionHandler;
    private bool _fsPaneTransitioning;
    private Rect _fsTransitionCoverRect;
    private readonly ScaleTransform _fsTransitionCoverScale = new(1, 1);
    private readonly TranslateTransform _fsTransitionCoverShift = new();

    private readonly record struct FsElementState(
        double Opacity, double X, double Y);

    private void FsTabCover_Click(object sender, RoutedEventArgs e) => SetFsPane("cover");
    private void FsTabLyrics_Click(object sender, RoutedEventArgs e) => SetFsPane("lyrics");
    private void FsTabQueue_Click(object sender, RoutedEventArgs e) => SetFsPane("queue");

    private FrameworkElement FsPaneElement(string pane) => pane switch
    {
        "lyrics" => FsLyricsPane,
        "queue" => FsQueuePane,
        _ => FsCoverPane,
    };

    private FrameworkElement FsCoverBorderElement(string pane) => pane switch
    {
        "lyrics" => FsLyricsCoverBorder,
        "queue" => FsQueueCoverBorder,
        _ => FsCoverBorder,
    };

    private FrameworkElement FsMetaElement(string pane) => pane switch
    {
        "lyrics" => FsLyricsMeta,
        "queue" => FsQueueMeta,
        _ => FsCoverMeta,
    };

    // 封面＋下面 meta 嘅共同容器：歌詞/接下來播放係左欄
    // StackPanel（封面 Border 同 meta 上下疊、闊度同為 320
    // 左對齊），封面頁成頁就係嗰個 StackPanel。transition
    // 嗰陣容器唔橫移，淨係 fade out/fade in（見 ApplyFrame），
    // meta 全程留喺自己版面 area，唔俾右邊邊界切邊。
    private FrameworkElement FsLeftStackElement(string pane) =>
        pane switch
        {
            "lyrics" => FsLyricsLeft,
            "queue" => FsQueueLeft,
            _ => FsCoverPane,
        };

    private FrameworkElement? FsSideElement(string pane) => pane switch
    {
        "lyrics" => FsLyricsList,
        "queue" => FsQueueList,
        _ => null,
    };

    // 歌詞頁啲掣成組（工具掣行＋偏移膠囊）一齊由左至右
    // 移出嚟，唔逐粒彈：入歌詞頁嗰陣等封面移動差唔多完，
    // 成組由目的地左邊少少滑入原位兼淡入；撳接下來播放
    // 就鏡像走返——成組由右至左滑返去左邊兼淡出，唔再
    // 淨係跟左欄原地淡走。歌名/歌手照舊跟左欄一齊淡入淡出。
    private FrameworkElement[] FsLyricsToolUnits() =>
        new FrameworkElement[]
            { FsLyricsToolsGrid, FsLyricsOffsetCapsule };

    private Image FsCoverImageElement(string pane) => pane switch
    {
        "lyrics" => FsLyricsCoverImage,
        "queue" => FsQueueCoverImage,
        _ => FsCoverImage,
    };

    private static TranslateTransform EnsureFsTranslate(FrameworkElement el)
    {
        if (el.RenderTransform is TranslateTransform tt) return tt;
        tt = new TranslateTransform();
        el.RenderTransform = tt;
        return tt;
    }

    private static FsElementState CaptureFsState(FrameworkElement? el)
    {
        if (el == null) return new FsElementState(1, 0, 0);
        return el.RenderTransform is TranslateTransform tt
            ? new FsElementState(el.Opacity, tt.X, tt.Y)
            : new FsElementState(el.Opacity, 0, 0);
    }

    private static void ApplyFsState(FrameworkElement? el,
        FsElementState state)
    {
        if (el == null) return;
        el.BeginAnimation(UIElement.OpacityProperty, null);
        el.Opacity = Math.Clamp(state.Opacity, 0, 1);
        var tt = EnsureFsTranslate(el);
        tt.BeginAnimation(TranslateTransform.XProperty, null);
        tt.BeginAnimation(TranslateTransform.YProperty, null);
        tt.X = state.X;
        tt.Y = state.Y;
    }

    private static void ResetFsElement(FrameworkElement? el)
    {
        if (el == null) return;
        ApplyFsState(el, new FsElementState(1, 0, 0));
        el.IsHitTestVisible = true;
    }

    private void FinishFsPaneTransition(string pane)
    {
        _fsPaneTransitionGen++;
        if (_fsPaneTransitionHandler != null)
        {
            CompositionTarget.Rendering -= _fsPaneTransitionHandler;
            _fsPaneTransitionHandler = null;
        }
        _fsPaneTransitioning = false;
        FsTransitionCover.Visibility = Visibility.Collapsed;
        FsTransitionCover.SetResourceReference(
            Border.CornerRadiusProperty, "CoverCornerRadius");
        FsTransitionCoverImage.RenderTransform = null;
        foreach (string name in new[] { "cover", "lyrics", "queue" })
        {
            var el = FsPaneElement(name);
            el.Visibility = name == pane
                ? Visibility.Visible : Visibility.Collapsed;
            ResetFsElement(el);
            ResetFsElement(FsCoverBorderElement(name));
            ResetFsElement(FsMetaElement(name));
            ResetFsElement(FsLeftStackElement(name));
            ResetFsElement(FsSideElement(name));
            Panel.SetZIndex(el, 0);
            Panel.SetZIndex(FsLeftStackElement(name), 0);
            if (FsSideElement(name) is UIElement side)
                Panel.SetZIndex(side, 0);
        }
        foreach (var unit in FsLyricsToolUnits())
            ResetFsElement(unit);
        Panel.SetZIndex(FsTransitionCover, 0);
    }

    private Rect FsCoverRect(string pane)
    {
        var border = FsCoverBorderElement(pane);
        if (border.ActualWidth <= 0 || border.ActualHeight <= 0)
            return Rect.Empty;
        return border.TransformToAncestor(FsPaneHost)
            .TransformBounds(new Rect(0, 0,
                border.ActualWidth, border.ActualHeight));
    }

    private Rect FsMetaRect(string pane)
    {
        var meta = FsMetaElement(pane);
        if (meta.ActualWidth <= 0 || meta.ActualHeight <= 0)
            return Rect.Empty;
        return meta.TransformToAncestor(FsPaneHost)
            .TransformBounds(new Rect(0, 0,
                meta.ActualWidth, meta.ActualHeight));
    }

    private static double FsSmootherStep(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * t * (t * (t * 6 - 15) + 10);
    }

    private static FsElementState LerpFsState(FsElementState from,
        FsElementState to, double t) => new(
            from.Opacity + (to.Opacity - from.Opacity) * t,
            from.X + (to.X - from.X) * t,
            from.Y + (to.Y - from.Y) * t);

    private bool StartFsPaneTransition(string prevPane, string pane)
    {
        if (!Motion.Enabled || FsPaneHost.ActualWidth <= 0
            || FsPaneHost.ActualHeight <= 0)
            return false;

        int Order(string x) => x == "cover" ? 0 : x == "lyrics" ? 1 : 2;
        double dir = Order(pane) > Order(prevPane) ? 1 : -1;
        var outgoingPane = FsPaneElement(prevPane);
        var incomingPane = FsPaneElement(pane);
        var outgoingMeta = FsMetaElement(prevPane);
        var incomingMeta = FsMetaElement(pane);
        var outgoingStack = FsLeftStackElement(prevPane);
        var incomingStack = FsLeftStackElement(pane);
        var outgoingSide = FsSideElement(prevPane);
        var incomingSide = FsSideElement(pane);
        bool wasTransitioning = _fsPaneTransitioning;
        bool incomingWasVisible =
            incomingPane.Visibility == Visibility.Visible;
        Rect fromRect = wasTransitioning
            ? _fsTransitionCoverRect : Rect.Empty;

        // 中途改去另一頁：內容由當刻透明度/位置接住，唔好
        // 先 reset 再由頭淡入，嗰下會閃。未顯示過嗰頁先用
        // preview 嘅入場起點（右邊內容由分頁方向滑入）。
        // 淡入淡出而家落喺成個左欄容器度（封面 Border 本身
        // 已經 opacity 0、由共用封面代演），快速連撳嗰陣由
        // 容器當刻透明度接住，唔好由 meta 本身讀——meta 唔再
        // 自己揹 transform/opacity。
        double outgoingStackOpacityFrom =
            CaptureFsState(outgoingStack).Opacity;
        var outgoingSideFrom = CaptureFsState(outgoingSide);
        // 下面歌名/工具唔橫移：出場原位 fade out、入場喺
        // 目的地原位 fade in（見 ApplyFrame），唔伸入右邊
        // area 俾邊界切邊。
        double incomingStackOpacityFrom = incomingWasVisible
            ? CaptureFsState(incomingStack).Opacity : 0;
        var incomingSideFrom = incomingWasVisible
            ? CaptureFsState(incomingSide)
            : new FsElementState(0, dir * 46, 0);
        var outgoingSideTo = new FsElementState(0, -dir * 46, 0);
        var incomingTo = new FsElementState(1, 0, 0);
        // 入歌詞頁啲掣成組由左至右移出嚟（見 ApplyFrame）：
        // 中途改返入嚟嗰陣由當刻位置/透明度接住，唔好閃返
        // 去起點；未顯示過就由目的地左邊 32px、透明開始。
        // 透明度影原值唔乘左欄嗰份：ApplyFrame 會再乘一次，
        // 乘定先入嚟中途改向嗰下會暗一截。
        var toolUnits = pane == "lyrics"
            ? FsLyricsToolUnits() : Array.Empty<FrameworkElement>();
        var toolFrom = toolUnits.Select(unit => incomingWasVisible
            ? new FsElementState(unit.Opacity,
                CaptureFsState(unit).X, 0)
            : new FsElementState(0, -32, 0)).ToArray();
        // 歌詞頁撳接下來播放：啲掣右至左走返，成組滑返去
        // 左邊 32px 兼淡出（見 ApplyFrame），同入場鏡像。
        // 中途改向（入場未完就撳走、或者走緊又撳返嚟再走）
        // 由當刻位置/透明度接住；入場未出到嘅掣本身已經喺
        // 左邊透明，走嗰陣原地唔郁，唔會突然彈出嚟再走。
        // 去封面頁唔行呢條路，照舊跟左欄淡走。
        var outgoingToolUnits = prevPane == "lyrics" && pane == "queue"
            ? FsLyricsToolUnits() : Array.Empty<FrameworkElement>();
        var outgoingToolFrom = outgoingToolUnits.Select(unit =>
            new FsElementState(unit.Opacity,
                CaptureFsState(unit).X, 0)).ToArray();
        var outgoingToolTo = new FsElementState(0, -32, 0);

        int gen = ++_fsPaneTransitionGen;
        if (_fsPaneTransitionHandler != null)
        {
            CompositionTarget.Rendering -= _fsPaneTransitionHandler;
            _fsPaneTransitionHandler = null;
        }

        foreach (string name in new[] { "cover", "lyrics", "queue" })
        {
            var el = FsPaneElement(name);
            el.Visibility = name == prevPane || name == pane
                ? Visibility.Visible : Visibility.Collapsed;
            ResetFsElement(el);
            ResetFsElement(FsMetaElement(name));
            ResetFsElement(FsLeftStackElement(name));
            ResetFsElement(FsSideElement(name));
            var cover = FsCoverBorderElement(name);
            ResetFsElement(cover);
            if (name == prevPane || name == pane)
                cover.Opacity = 0;
        }
        foreach (var unit in FsLyricsToolUnits())
            ResetFsElement(unit);
        // 入場 pane 要喺出場 pane 上面，fade in 嗰陣唔俾
        // 出場內容蓋住：入場 pane
        // 最高、出場次之，pane 入面 meta 父層蓋過 ListBox，
        // 共用封面再喺全部上面。Finish 全部還原 0。
        Panel.SetZIndex(outgoingPane, 1);
        Panel.SetZIndex(incomingPane, 2);
        Panel.SetZIndex(FsTransitionCover, 3);
        foreach (var stack in new[] { outgoingStack, incomingStack })
            if (stack != outgoingPane && stack != incomingPane)
                Panel.SetZIndex(stack, 1);
        outgoingPane.IsHitTestVisible = false;
        // 入場內容未淡到一半之前唔接點擊，免撳中睇唔到嘅
        // 歌詞工具/接下來播放「＋」；分頁掣唔喺呢度，照撳得。
        incomingMeta.IsHitTestVisible = false;
        if (incomingSide != null) incomingSide.IsHitTestVisible = false;
        ApplyFsState(outgoingSide, outgoingSideFrom);
        ApplyFsState(incomingSide, incomingSideFrom);

        // 窄窗/大縮放嗰陣封面頁 meta 唔好闊過 host，
        // 停定嗰下先唔會跳去左邊俾窗邊切。
        FsCoverMeta.MaxWidth = Math.Min(760,
            Math.Max(0, FsPaneHost.ActualWidth));
        FsPaneHost.UpdateLayout();
        // 目的地 rect 喺呢度量一次就凍結：上面重置迴圈已經
        // 將所有左欄容器 transform 清零，量到嘅係真版面位。
        // 之後逐幀淨用呢啲凍結數加共用封面 rect 計容器要移
        // 幾多，唔再逐幀 TransformToAncestor 重度再扣當刻
        // transform——量度同 transform 互相引用嗰種計法，
        // 一有邊個假設唔成立就逐幀累積錯位。transition 得
        // 460-560ms，中途 resize/轉歌令版面變咗都唔追，
        // Finish 清零嗰下自然落返真版面位。
        Rect toRect = FsCoverRect(pane);
        Rect outgoingCoverDest = FsCoverRect(prevPane);
        Rect outgoingMetaDest = FsMetaRect(prevPane);
        Rect incomingMetaDest = FsMetaRect(pane);
        if (!wasTransitioning) fromRect = FsCoverRect(prevPane);
        if (fromRect.IsEmpty || toRect.IsEmpty
            || outgoingCoverDest.IsEmpty
            || outgoingMetaDest.IsEmpty || incomingMetaDest.IsEmpty
            || fromRect.Width <= 0 || fromRect.Height <= 0
            || toRect.Width <= 0 || toRect.Height <= 0)
            return false;

        double baseMs = prevPane == "cover" || pane == "cover"
            ? 560 : 460;
        double durationMs = Math.Max(1, Motion.DurationMs(baseMs));

        // 共用封面以起點 rect 做版面，逐幀淨改 transform
        // scale/translate，唔逐幀改 Width/Height 觸發排版。
        FsTransitionCover.Width = fromRect.Width;
        FsTransitionCover.Height = fromRect.Height;
        FsTransitionCover.Margin =
            new Thickness(fromRect.X, fromRect.Y, 0, 0);
        FsTransitionCover.RenderTransformOrigin = new Point(0, 0);
        var coverGroup = new TransformGroup();
        coverGroup.Children.Add(_fsTransitionCoverScale);
        coverGroup.Children.Add(_fsTransitionCoverShift);
        FsTransitionCover.RenderTransform = coverGroup;
        FsTransitionCoverImage.Source =
            FsCoverImageElement(pane).Source
            ?? FsCoverImageElement(prevPane).Source;
        double placeholder = Math.Max(24, fromRect.Width * 0.28);
        FsTransitionPlaceholder.Width = placeholder;
        FsTransitionPlaceholder.Height = placeholder;
        FsTransitionCover.Visibility = Visibility.Visible;
        _fsTransitionCoverRect = fromRect;
        _fsPaneTransitioning = true;

        // 封面旋轉開住嗰陣，中間封面本身係轉緊兼縮到 0.92：
        // 去左邊嗰陣順住轉返正兼放大返 1，返中間嗰陣轉去
        // 到達嗰刻真封面嘅角度，唔好交接嗰下跳一截。
        double imageScaleFrom = 1, imageScaleTo = 1;
        double imageAngleFrom = 0, imageAngleTo = 0;
        bool useImageTransform = false;
        if (FsCoverImage.RenderTransform is TransformGroup group)
        {
            var scale = group.Children.OfType<ScaleTransform>()
                .FirstOrDefault();
            var rotate = group.Children.OfType<RotateTransform>()
                .FirstOrDefault();
            if (scale != null && rotate != null
                && (prevPane == "cover" || pane == "cover"))
            {
                useImageTransform = true;
                if (prevPane == "cover")
                {
                    imageScaleFrom = scale.ScaleX;
                    imageAngleFrom = rotate.Angle;
                    imageScaleTo = 1;
                    imageAngleTo =
                        Math.Round(rotate.Angle / 360) * 360;
                }
                else
                {
                    imageScaleFrom = 1;
                    imageAngleFrom = 0;
                    imageScaleTo = scale.ScaleX;
                    double expected = rotate.Angle + 0.015 * baseMs;
                    imageAngleTo = expected
                        - Math.Round(expected / 360) * 360;
                }
            }
        }
        ScaleTransform? imageScale = null;
        RotateTransform? imageRotate = null;
        if (useImageTransform)
        {
            imageScale = new ScaleTransform(
                imageScaleFrom, imageScaleFrom);
            imageRotate = new RotateTransform(imageAngleFrom);
            var imageGroup = new TransformGroup();
            imageGroup.Children.Add(imageScale);
            imageGroup.Children.Add(imageRotate);
            FsTransitionCoverImage.RenderTransformOrigin =
                new Point(0.5, 0.5);
            FsTransitionCoverImage.RenderTransform = imageGroup;
        }
        else
        {
            FsTransitionCoverImage.RenderTransform = null;
        }

        void ApplyFrame(double t)
        {
            double coverEase = FsSmootherStep(t);
            var rect = new Rect(
                fromRect.X + (toRect.X - fromRect.X) * coverEase,
                fromRect.Y + (toRect.Y - fromRect.Y) * coverEase,
                fromRect.Width
                    + (toRect.Width - fromRect.Width) * coverEase,
                fromRect.Height
                    + (toRect.Height - fromRect.Height) * coverEase);
            _fsTransitionCoverRect = rect;
            _fsTransitionCoverScale.ScaleX = rect.Width / fromRect.Width;
            _fsTransitionCoverScale.ScaleY =
                rect.Height / fromRect.Height;
            _fsTransitionCoverShift.X = rect.X - fromRect.X;
            _fsTransitionCoverShift.Y = rect.Y - fromRect.Y;
            // transform scale 會連圓角一齊縮放：本地半徑除返
            // scale，視覺半徑全程跟右欄一樣，交接唔跳。
            double desiredRadius = FsCoverBorder.CornerRadius.TopLeft;
            if (desiredRadius > 0)
            {
                FsTransitionCover.CornerRadius = new CornerRadius(
                    desiredRadius / Math.Max(0.01,
                        _fsTransitionCoverScale.ScaleX));
                RoundedCoverClip.Refresh(FsTransitionCoverImage);
            }
            if (imageScale != null && imageRotate != null)
            {
                double s = imageScaleFrom
                    + (imageScaleTo - imageScaleFrom) * coverEase;
                imageScale.ScaleX = s;
                imageScale.ScaleY = s;
                imageRotate.Angle = imageAngleFrom
                    + (imageAngleTo - imageAngleFrom) * coverEase;
            }

            double outgoingEase = FsSmootherStep(t / 0.48);
            ApplyFsState(outgoingSide, LerpFsState(
                outgoingSideFrom, outgoingSideTo, outgoingEase));
            // 右邊內容早少少入，左邊歌名/工具等封面行到
            // 一半先淡入，照 preview 嗰種先後。下面 meta
            // 唔再跟封面橫移：橫移嗰陣成欄會伸入右邊歌詞
            // area，俾嗰邊版面邊界切走一截，點計位都仲係
            // cut。改做原位呈現——出場 meta 喺自己版面位
            // fade out，入場 meta 喺目的地版面位（封面正
            // 下面、左右同封面對齊）fade in，全程唔離開
            // 自己 area，冇得俾邊切。共用封面照舊由中間
            // 縮去左邊／放大返中間，嗰個呈現唔郁。
            double sideEase = FsSmootherStep(
                (t - (incomingWasVisible ? 0 : 0.12)) / 0.88);
            double metaEase = FsSmootherStep(
                (t - (incomingWasVisible ? 0 : 0.25)) / 0.75);
            ApplyFsState(incomingSide, LerpFsState(
                incomingSideFrom, incomingTo, sideEase));
            ApplyFsState(outgoingStack, new FsElementState(
                outgoingStackOpacityFrom * (1 - outgoingEase),
                0, 0));
            // 歌詞→接下來播放啲掣右至左走返：入場係最後
            // 38% 由左邊滑入，退場就頭 38% 鏡像滑返去左邊，
            // 唔等左欄淡晒先郁。淡出故意遲滑動少少先開始：
            // 左欄本身已經喺度淡緊，掣再同步淡嘅話滑到一半
            // 就淡到睇唔到，望落變原地淡走唔係右至左走。
            double outgoingToolSlide = FsSmootherStep(t / 0.38);
            double outgoingToolFade =
                FsSmootherStep((t - 0.12) / 0.38);
            for (int i = 0; i < outgoingToolUnits.Length; i++)
            {
                var from = outgoingToolFrom[i];
                ApplyFsState(outgoingToolUnits[i],
                    new FsElementState(
                        from.Opacity
                            + (outgoingToolTo.Opacity - from.Opacity)
                                * outgoingToolFade,
                        from.X
                            + (outgoingToolTo.X - from.X)
                                * outgoingToolSlide,
                        0));
            }
            ApplyFsState(incomingStack, new FsElementState(
                incomingStackOpacityFrom
                    + (1 - incomingStackOpacityFrom) * metaEase,
                0, 0));
            // 歌詞頁啲掣唔跟歌名一齊出，亦唔逐粒彈：等封面
            // 移動 motion 差唔多完（t=0.62 起），工具掣行同
            // 偏移膠囊成組一齊由左至右移出嚟——由目的地左邊
            // 32px 滑入原位兼淡入，t=1 啱啱到齊，唔跳。
            // 封面移動方式同接下來播放完全一樣。
            double toolEase = FsSmootherStep((t - 0.62) / 0.38);
            for (int i = 0; i < toolUnits.Length; i++)
                ApplyFsState(toolUnits[i], LerpFsState(
                    toolFrom[i], incomingTo, toolEase));
            // 歌詞工具未出齊之前唔接點擊，免撳中未 fade in
            // 完嘅掣；其他頁照舊過半就接。
            if (t >= (pane == "lyrics" ? 0.95 : 0.6))
            {
                incomingMeta.IsHitTestVisible = true;
                if (incomingSide != null)
                    incomingSide.IsHitTestVisible = true;
            }
        }

        ApplyFrame(0);
        double elapsed = 0;
        TimeSpan? lastFrame = null;
        EventHandler? handler = null;
        handler = (_, args) =>
        {
            if (gen != _fsPaneTransitionGen)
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
            if (t >= 1 || !Motion.Enabled)
            {
                CompositionTarget.Rendering -= handler;
                if (_fsPaneTransitionHandler == handler)
                    _fsPaneTransitionHandler = null;
                FinishFsPaneTransition(pane);
                return;
            }
            ApplyFrame(t);
        };
        _fsPaneTransitionHandler = handler;
        CompositionTarget.Rendering += handler;
        return true;
    }

    private void SetFsPane(string pane)
    {
        NavBeforeChange();
        string prevPane = _fsPane;
        _fsPane = pane;
        // 開全螢幕嗰下（_fullscreen 未 true）唔行分頁
        // transition，入場動畫已經包咗，唔疊兩層；熄界面
        // 動畫即時去終點。撳返目前頁唔打斷行緊嘅 transition。
        bool started = prevPane == pane && _fsPaneTransitioning
            || _fullscreen && prevPane != pane
                && StartFsPaneTransition(prevPane, pane);
        if (!started) FinishFsPaneTransition(pane);
        RefreshStaticCoverClips();
        void Mark(Button b, bool on)
        {
            // 全螢幕分頁選中跟封面主題色（PlayerAccent，設定
            // 關跟封面就係主題/自訂色）；XP 介面照舊銀藍選中底。
            if (on && _uiVersion != 2)
            {
                b.SetResourceReference(Button.BackgroundProperty,
                    "PlayerAccentBrush");
                b.SetResourceReference(Button.ForegroundProperty,
                    "PlayerOnAccentBrush");
                return;
            }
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
            if (_lyricsPendingTrack != null
                && _lyricsPendingTrack == DisplayTrack)
                _ = LoadLyricsAsync(_lyricsPendingTrack);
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
