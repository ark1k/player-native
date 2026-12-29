using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Threading;

namespace MusicPlayerNative;

// ui_V2 原本 XP/WMP9 樣（照舊 Tauri ui_V3，唔係淨係換淺藍色）：
// XP 藍標題列＋選單列＋WMP「音樂庫／正在播放」分頁；音樂庫係
// 銀藍側欄＋深藍清單面板；正在播放係視覺效果/封面/歌詞＋右邊
// 常駐播放清單（冇接下來播放分頁）；底欄銀藍金屬＋綠色 LCD
// 歌名＋圓形金屬控制掣＋綠色進度。
// 同場接返舊版「播放頁跟隨封面主色」：ui_V1 預設開、ui_V2
// 預設關並分開記住；只喺全螢幕播放頁改底欄進度/播放掣/亮起
// 歌詞，主畫面音樂庫唔受影響；冇封面沿用主題/自訂主色。
public partial class MainWindow
{
    private bool _xpNowTab;
    private string _xpTab = "library"; // library/now/visual/settings
    private string _xpPane = "visualizer"; // visualizer/cover/lyrics
    private DispatcherTimer? _xpSyncTimer;
    private string? _xpLyricTrackPath;
    private List<LyricLine> _xpLyricLines = new();
    private int _xpLyricGen;
    private readonly Dictionary<string, Color?> _coverAccentCache = new();
    private readonly HashSet<string> _coverAccentInFlight = new();
    private int _playerAccentGen;
    // 配色跟隨封面主色（設定開關，預設關）：開咗主畫面配色
    // 橙色部分（AccentBrush/AccentTextBrush/OnAccentBrush/
    // PlayingRowBrush，連播緊歌名同背景光暈）跟目前封面色，
    // 熄返還原配色/自訂主色。淨 ui_V1，XP 配色固定銀藍唔郁。
    private bool _paletteAccentApplied;
    private Color? _paletteAccentColor;

    // 主色快取鍵：歌曲路徑+封面物件身份+深淺背景。舊版淨用
    // 路徑：換釘選封面/切主題深淺都用返舊色，仲無上限增長。
    private static string AccentCacheKey(
        Track track, System.Windows.Media.Imaging.BitmapSource cover,
        bool dark)
        => track.Path + "|" + System.Runtime.CompilerServices
               .RuntimeHelpers.GetHashCode(cover)
           + "|" + cover.PixelWidth + "x" + cover.PixelHeight
           + "|" + (dark ? "dark" : "light");

    private bool TryGetAccent(string key, out Color? accent)
        => _coverAccentCache.TryGetValue(key, out accent);

    private void StoreAccent(string key, Color? accent)
    {
        _coverAccentInFlight.Remove(key);
        _coverAccentCache.Remove(key);
        _coverAccentCache[key] = accent;
        while (_coverAccentCache.Count > 128)
            _coverAccentCache.Remove(_coverAccentCache.Keys.First());
    }

    // single-flight：同一封面同時幾個請求淨計一次
    private bool BeginAccentCompute(string key)
        => _coverAccentInFlight.Add(key);

    internal void InvalidateAccentCacheFor(Track track)
    {
        string prefix = track.Path + "|";
        foreach (string key in _coverAccentCache.Keys
                     .Where(k => k.StartsWith(prefix,
                         StringComparison.Ordinal)).ToList())
            _coverAccentCache.Remove(key);
        _coverAccentInFlight.RemoveWhere(k => k.StartsWith(prefix,
            StringComparison.Ordinal));
    }
    private ControlTemplate? _modernPlayTemplate;

    private static Color C(string hex)
        => (Color)ColorConverter.ConvertFromString(hex);
    private static SolidColorBrush B(string hex)
    {
        var b = new SolidColorBrush(C(hex));
        b.Freeze();
        return b;
    }
    private static LinearGradientBrush Grad(params (string Hex, double Off)[] stops)
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        foreach (var (hex, off) in stops) g.GradientStops.Add(new GradientStop(C(hex), off));
        g.Freeze();
        return g;
    }
    private static RadialGradientBrush Metal()
    {
        var g = new RadialGradientBrush
        {
            Center = new Point(0.35, 0.28),
            GradientOrigin = new Point(0.35, 0.28),
            RadiusX = 0.85,
            RadiusY = 0.85,
        };
        g.GradientStops.Add(new GradientStop(Colors.White, 0));
        g.GradientStops.Add(new GradientStop(C("#D7E1EE"), 0.55));
        g.GradientStops.Add(new GradientStop(C("#AEBFD4"), 1));
        g.Freeze();
        return g;
    }
    // 舊版 ui-v3 .ctl-btn.active：淺藍漸變底（隨機/循環開住嗰陣）
    private static LinearGradientBrush XpActiveMetal()
        => Grad(("#BFE0FF", 0), ("#6FA8DC", 1));
    // 播放掣橢圓金屬（舊版 radial ellipse，唔係藍色 orb）
    private static RadialGradientBrush MetalPlay()
    {
        var g = new RadialGradientBrush
        {
            Center = new Point(0.34, 0.24),
            GradientOrigin = new Point(0.34, 0.24),
            RadiusX = 0.9,
            RadiusY = 0.9,
        };
        g.GradientStops.Add(new GradientStop(Colors.White, 0));
        g.GradientStops.Add(new GradientStop(C("#E6EEF7"), 0.42));
        g.GradientStops.Add(new GradientStop(C("#B9C9DC"), 0.78));
        g.GradientStops.Add(new GradientStop(C("#93A9C2"), 1));
        g.Freeze();
        return g;
    }

    // ApplyUiVersion 尾叫：切入 ui_V2 砌返 XP 樣，切返 ui_V1 還原。
    private void ApplyXpUi()
    {
        SyncXpSearchBox(); // 切入 XP 搜尋框跟返主框
        bool xp = _uiVersion == 2;
        XpChromeRow.Height = new GridLength(xp ? 64 : 0);
        XpChromeBar.Visibility = xp ? Visibility.Visible : Visibility.Collapsed;
        // ui_V2 唔畀清單／專輯分組切換、唔用 v1 頂部 chip
        // （加入／設定喺 XP 選單列同設定分頁）
        ViewToggleBar.Visibility = xp
            ? Visibility.Collapsed : Visibility.Visible;
        TopActionBar.Visibility = xp
            ? Visibility.Collapsed : Visibility.Visible;
        if (xp)
        {
            ApplyXpPalette();
            StyleXpChrome();
            SetXpTab(_xpNowTab, _xpTab);
            _xpSyncTimer ??= new DispatcherTimer
            { Interval = TimeSpan.FromMilliseconds(400) };
            _xpSyncTimer.Tick -= XpSyncTimer_Tick;
            _xpSyncTimer.Tick += XpSyncTimer_Tick;
            _xpSyncTimer.Start();
        }
        else
        {
            _xpSyncTimer?.Stop();
            _xpTab = "library";
            RestoreModernChrome();
            _xpNowTab = false;
            QueuePanel.Visibility = Visibility.Collapsed;
            QueueColumn.Width = new GridLength(0);
            Grid.SetColumn(NowPanel, 2);
            CancelColumnWidthAnimation(LyricsColumn);
            CancelColumnWidthAnimation(SidebarColumn);
            LyricsColumn.Width = new GridLength(_lyricsVisible ? 292 : 0);
            NowPanel.Visibility = _lyricsVisible
                ? Visibility.Visible : Visibility.Collapsed;
            SidebarPanel.Visibility = _sidebarCollapsed
                ? Visibility.Collapsed : Visibility.Visible;
            SidebarColumn.Width = new GridLength(_sidebarCollapsed ? 0 : 232);
            MainPanel.Visibility = Visibility.Visible;
        }
        RefreshPlayerAccent();
    }

    private void StyleXpChrome()
    {
        // XP 標題列：藍色漸變、白字陰影、方形視窗掣、紅色關閉掣
        TitleBar.Background = Grad(("#0997FF", 0), ("#0053EE", 0.08),
            ("#0050EE", 0.4), ("#0066FF", 0.88), ("#005BFF", 0.95), ("#003DD7", 1));
        TitleBar.BorderThickness = new Thickness(0);
        TitleBarText.FontFamily = new FontFamily("Trebuchet MS, Tahoma, Microsoft JhengHei UI");
        TitleBarText.FontSize = 14;
        TitleBarText.Foreground = Brushes.White;
        TitleBarText.Effect = new DropShadowEffect
        { Color = Colors.Black, BlurRadius = 2, ShadowDepth = 1, Opacity = 0.6 };
        TitleBarSubText.Foreground = B("#C9D7F2");
        TitleDot.Fill = Brushes.White;
        foreach (var b in new[] { SidebarToggleButton, MinButton, MaxButton })
            StyleXpCaptionButton(b, Grad(("#7AA5FF", 0), ("#2F6BE8", 1)));
        StyleXpCaptionButton(CloseButton,
            Grad(("#F3A08F", 0), ("#E97B68", 0.45), ("#D94F30", 1)));

        // 銀藍側欄＋深藍清單面板（主區 scoped 資源，白字唔影響側欄/設定）
        SidebarPanel.Background = Grad(("#F2F6FB", 0), ("#C3D2E3", 1));
        SidebarPanel.BorderBrush = B("#7D95B2");
        SidebarPanel.CornerRadius = new CornerRadius(0); // XP 直角
        MainPanel.Background = Grad(("#1D4E89", 0), ("#123A6B", 0.55), ("#0B2A52", 1));
        MainPanel.Margin = new Thickness(10, 10, 10, 10);
        SetPanelScope(MainPanel);
        SetPanelScope(QueuePanel);
        QueuePanel.Background = Grad(("#1D4E89", 0), ("#0B2A52", 1));
        QueuePanel.BorderBrush = B("#5A718C");
        QueuePanel.BorderThickness = new Thickness(1, 0, 0, 0);
        VisualiserPanel.Background = Grad(("#E8EFF7", 0), ("#B9C9DC", 0.55), ("#93A9C2", 1));
        FullscreenPanel.Background = Grad(("#E8EFF7", 0), ("#B9C9DC", 0.55), ("#93A9C2", 1));
        QueueTitleText.Text = "正在播放清單";
        NowPanel.Background = Grad(("#1D4E89", 0), ("#0B2A52", 1));
        NowPanel.CornerRadius = new CornerRadius(0); // XP 直角
        SettingsPanel.CornerRadius = new CornerRadius(0); // XP 直角
        // 所有封面圓角跟右欄 XP 樣 3px（ui_V1 6px）：改共用
        // 資源，唔逐個 Border 覆寫；大細唔變，clip 要主動重剪。
        Application.Current.Resources["CoverCornerRadius"] =
            new CornerRadius(3);
        RefreshAllCoverClips();
        SetPanelScope(NowPanel);
        // 右欄深藍底：共用淡藍 Muted/Faint 同底色太接近，
        // 歌詞／歌手／標籤字俾底色食咗。右欄專用加光近白，
        // 亮起行改暖黃，同未亮起行同深藍底都分得開。
        // 返 ui_V1 RestoreModernChrome 會清走成個 Resources。
        NowPanel.Resources["MutedBrush"] = B("#EAF3FF");
        NowPanel.Resources["FaintBrush"] = B("#C9DFF7");
        NowPanel.Resources["AccentTextBrush"] = B("#FFD75E");

        // 底欄銀藍金屬＋綠色 LCD＋圓形金屬掣
        BottomBar.Background = Grad(("#F2F6FB", 0), ("#C3D2E3", 0.55), ("#9DB2C9", 1));
        BottomBar.BorderBrush = B("#7D95B2");
        NowPlayingArea.Background = Grad(("#0A1A12", 0), ("#06120B", 1));
        NowPlayingArea.BorderBrush = B("#5A718C");
        NowPlayingArea.BorderThickness = new Thickness(2);
        NowPlayingArea.CornerRadius = new CornerRadius(6);
        NowTitleText.Foreground = B("#7DFF8A");
        NowTitleText.FontFamily = new FontFamily("Courier New, Microsoft JhengHei UI");
        NowTitleText.FontSize = 13;
        NowArtistText.Foreground = B("#4FAE5F");
        NowArtistText.FontFamily = new FontFamily("Courier New, Microsoft JhengHei UI");
        NowArtistText.FontSize = 11.5;
        NowChevron.Stroke = B("#4FAE5F");
        NowCoverBorder.Width = 46; // 舊版底欄封面 52／XP 原本 40 中間值
        NowCoverBorder.Height = 46;
        // 圓角跟 CoverCornerRadius（XP 已改 3px），唔寫死覆寫。
        // 底欄 WMP 金屬圓掣＋舊版線條圖示：真圓模板（預設模板
        // 圓角 10 又唔綁邊框，之前係圓角方形金屬嚿，好核突），
        // 圖示色照舊版 #245EDB，播放掣橢圓金屬配 #17365D。
        var metalRound = (Style)FindResource("XpMetalRoundButton");
        foreach (var b in new[]
                 {
                     ShuffleButton, PrevButton, NextButton, RepeatButton,
                     LyricsButton, QueueButton, VisualiserButton, MiniButton,
                     FullscreenButton, MuteButton, NowHeartButton,
                 })
        {
            b.Style = metalRound;
            b.Background = Metal();
            b.Foreground = B("#245EDB");
            b.BorderBrush = B("#7D95B2");
            b.BorderThickness = new Thickness(1);
        }
        _modernPlayTemplate ??= PlayButton.Template;
        PlayButton.Template =
            (ControlTemplate)FindResource("XpMetalPlayTemplate");
        PlayButton.Width = 44;
        PlayButton.Height = 40;
        PlayButton.Margin = new Thickness(8, 0, 8, 0);
        PlayButton.BorderBrush = B("#7D95B2");
        PlayButton.BorderThickness = new Thickness(1);
        TimeCurText.Foreground = B("#1C2F4A");
        TimeDurText.Foreground = B("#1C2F4A");
        TimeCurText.FontFamily = new FontFamily("Courier New");
        TimeDurText.FontFamily = new FontFamily("Courier New");
        SeekTrack.Height = 5; // 舊 ui_V3 進度軌 5px
        SeekFill.Height = 5;
        StyleXpTabs();
        SyncXpNowInfo();
        // 上面覆寫咗隨機/循環/心形前景色，套返 active 狀態
        UpdateShuffleRepeatButtons();
        UpdateNowHeart();
        RefreshPlayerAccent();
    }

    private static void StyleXpCaptionButton(Button b, Brush bg)
    {
        b.Width = 26;
        b.Height = 22;
        b.Margin = new Thickness(0, 0, 3, 0);
        b.VerticalAlignment = VerticalAlignment.Center;
        b.Background = bg;
        b.Foreground = Brushes.White;
        b.BorderBrush = Brushes.White;
        b.BorderThickness = new Thickness(1);
    }

    private static void SetPanelScope(FrameworkElement el)
    {
        el.Resources["TextBrush"] = B("#FFFFFF");
        el.Resources["SubBrush"] = B("#EAF3FF");
        el.Resources["MutedBrush"] = B("#BCD4F2");
        el.Resources["FaintBrush"] = B("#A9C6E8");
        el.Resources["BorderBrush"] = B("#5A718C");
        el.Resources["HoverBrush"] = new SolidColorBrush(
            Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        el.Resources["SelectedBrush"] = B("#316AC5");
        el.Resources["PlayingRowBrush"] = new SolidColorBrush(
            Color.FromArgb(0x47, 0x7E, 0xC8, 0xFF));
        el.Resources["AccentBrush"] = B("#7EC8FF");
        el.Resources["AccentTextBrush"] = B("#FFFFFF");
        el.Resources["InputBrush"] = B("#FFFFFF");
        el.Resources["TrackBrush"] = B("#5A718C");
    }

    private void RestoreModernChrome()
    {
        // 返 ui_V1：頂欄透明漸變照舊版，唔好留 XP 藍/實色底
        TitleBar.Background = TitleBarGradientBrush();
        TitleBar.BorderThickness = new Thickness(0);
        TitleBarText.ClearValue(TextBlock.FontFamilyProperty);
        TitleBarText.FontSize = 13;
        TitleBarText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        TitleBarText.Effect = null;
        TitleBarSubText.SetResourceReference(TextBlock.ForegroundProperty, "FaintBrush");
        TitleDot.SetResourceReference(
            System.Windows.Shapes.Shape.FillProperty, "AccentBrush");
        foreach (var b in new[] { SidebarToggleButton, MinButton, MaxButton, CloseButton })
        {
            b.Width = b == SidebarToggleButton ? 30 : 46;
            b.Height = b == SidebarToggleButton ? 30 : double.NaN;
            b.Margin = new Thickness(0);
            // XP caption 掣置中對齊要還原，唔好返 ui_V1 仲縮喺中間
            b.ClearValue(Button.VerticalAlignmentProperty);
            b.ClearValue(Button.HorizontalAlignmentProperty);
            b.ClearValue(Button.BackgroundProperty);
            b.ClearValue(Button.BorderBrushProperty);
            b.BorderThickness = new Thickness(0);
            b.SetResourceReference(Button.ForegroundProperty, "SubBrush");
        }
        SidebarPanel.SetResourceReference(Border.BackgroundProperty, "SideBrush");
        SidebarPanel.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        SidebarPanel.CornerRadius = new CornerRadius(0, 8, 0, 0);
        MainPanel.Background = Brushes.Transparent;
        MainPanel.Margin = new Thickness(0);
        MainPanel.Resources.Clear();
        QueuePanel.Resources.Clear();
        NowPanel.Resources.Clear();
        QueuePanel.SetResourceReference(Border.BackgroundProperty, "SideBrush");
        QueuePanel.BorderThickness = new Thickness(0);
        VisualiserPanel.Background = B("#0B1020");
        FullscreenPanel.SetResourceReference(Border.BackgroundProperty, "BaseBrush");
        QueueTitleText.Text = "佇列";
        NowPanel.SetResourceReference(Border.BackgroundProperty, "SideBrush");
        NowPanel.CornerRadius = new CornerRadius(8, 0, 0, 0);
        SettingsPanel.CornerRadius = new CornerRadius(8, 8, 0, 0);
        // 所有封面圓角返 ui_V1 跟右欄少少圓 6px（XP 3px）：
        // 還原共用資源，clip 主動重剪。
        Application.Current.Resources["CoverCornerRadius"] =
            new CornerRadius(6);
        RefreshAllCoverClips();
        BottomBar.SetResourceReference(Border.BackgroundProperty, "SideBrush");
        BottomBar.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        NowPlayingArea.Background = NowPlayingHoverBrush;
        NowPlayingArea.BorderThickness = new Thickness(0);
        NowPlayingArea.CornerRadius = new CornerRadius(14);
        NowTitleText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        NowTitleText.ClearValue(TextBlock.FontFamilyProperty);
        NowTitleText.FontSize = 14;
        NowArtistText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        NowArtistText.ClearValue(TextBlock.FontFamilyProperty);
        NowArtistText.FontSize = 12.5;
        NowChevron.SetResourceReference(
            System.Windows.Shapes.Shape.StrokeProperty, "FaintBrush");
        NowCoverBorder.Width = 56;
        NowCoverBorder.Height = 56;
        SeekTrack.Height = 3;
        SeekFill.Height = 3;
        // 圓角跟 CoverCornerRadius（已還原 ui_V1 6px），唔寫死覆寫。
        foreach (var b in new[]
                 {
                     ShuffleButton, PrevButton, NextButton, RepeatButton,
                     LyricsButton, QueueButton, VisualiserButton, MiniButton,
                     FullscreenButton, MuteButton, NowHeartButton,
                 })
        {
            b.ClearValue(Button.StyleProperty);
            b.ClearValue(Button.BackgroundProperty);
            b.ClearValue(Button.ForegroundProperty);
            b.ClearValue(Button.BorderBrushProperty);
            b.BorderThickness = new Thickness(0);
        }
        TimeCurText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        TimeDurText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        TimeCurText.ClearValue(TextBlock.FontFamilyProperty);
        TimeDurText.ClearValue(TextBlock.FontFamilyProperty);
        if (_modernPlayTemplate != null)
            PlayButton.Template = _modernPlayTemplate;
        PlayButton.Width = 36;
        PlayButton.Height = 36;
        PlayButton.Margin = new Thickness(10, 0, 10, 0);
        PlayButton.ClearValue(Button.BorderBrushProperty);
        PlayButton.BorderThickness = new Thickness(0);
        PlayButton.ClearValue(Button.BackgroundProperty);
        PlayButton.SetResourceReference(Button.BackgroundProperty, "PlayerAccentBrush");
    }

    private void StyleXpTabs()
    {
        foreach (var (btn, key) in new[]
                 {
                     (XpTabLibrary, "library"), (XpTabNow, "now"),
                     (XpTabVisual, "visual"), (XpTabSettings, "settings"),
                 })
        {
            bool active = _xpTab == key;
            btn.Background = active
                ? Grad(("#5B8CFF", 0), ("#245EDB", 1))
                : Grad(("#F2F6FB", 0), ("#C3D2E3", 1));
            btn.Foreground = active ? Brushes.White : B("#1C2F4A");
            btn.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
            btn.BorderBrush = B("#7D95B2");
            btn.BorderThickness = new Thickness(1, 1, 1, 0);
        }
    }

    // WMP 分頁（照舊版 XP）：音樂庫／正在播放（中央封面歌詞＋
    // 右邊正在播放清單）／視覺效果（整合入分頁 bar）／設定。
    // 冇播放清單分頁——清單喺左欄。右邊面板兩個分頁都保留。
    // v2 分頁即時切換：清走任何進行中淡入留低嘅透明度/位移，
    // 唔好切完仲半透明閃一下。
    private static void ResetXpPanelMotion(FrameworkElement el)
    {
        el.BeginAnimation(OpacityProperty, null);
        el.Opacity = 1;
        if (el.RenderTransform is TranslateTransform tt)
        {
            tt.BeginAnimation(TranslateTransform.XProperty, null);
            tt.BeginAnimation(TranslateTransform.YProperty, null);
            tt.X = 0;
            tt.Y = 0;
        }
    }

    private void SetXpTab(bool now, string? tab = null)
    {
        if (_uiVersion != 2) return;
        NavBeforeChange();
        _xpNowTab = now;
        _xpTab = tab ?? (now ? "now" : "library");
        StyleXpTabs();
        // 左導覽兩個分頁都常駐（照預覽），除非用戶自己收起側欄；
        // 直接定寬前取消欄寬動畫，唔留定寬裁剪／逐幀覆寫。
        CancelColumnWidthAnimation(SidebarColumn);
        CancelColumnWidthAnimation(LyricsColumn);
        SidebarColumn.Width = new GridLength(_sidebarCollapsed ? 0 : 232);
        SidebarPanel.Visibility = _sidebarCollapsed
            ? Visibility.Collapsed : Visibility.Visible;
        if (!now)
        {
            MainPanel.Visibility = Visibility.Visible;
            SetVisualiserVisible(false);
            Grid.SetColumn(NowPanel, 2);
            LyricsColumn.Width = new GridLength(_lyricsVisible ? 292 : 0);
            NowPanel.Visibility = _lyricsVisible
                ? Visibility.Visible : Visibility.Collapsed;
            QueuePanel.Visibility = Visibility.Collapsed;
            QueueColumn.Width = new GridLength(0);
            if (_xpTab == "library")
                ForceCloseSettingsPanel();
            RefreshMainView();
            // v2 轉分頁唔行 motion：淡入會閃，用戶講明唔搞。
            ResetXpPanelMotion(MainPanel);
        }
        else
        {
            MainPanel.Visibility = Visibility.Collapsed;
            ForceCloseSettingsPanel();
            LyricsColumn.Width = new GridLength(0);
            QueueColumn.Width = new GridLength(260);
            QueuePanel.Visibility = Visibility.Visible;
            RefreshQueuePanel(scrollToCurrent: true);
            SetXpPane(_xpTab == "visual" ? "visualizer"
                : _xpPane == "visualizer" ? "cover" : _xpPane);
            SyncXpNowInfo();
            // v2 轉分頁唔行 motion（淡入閃），即時切換。
            ResetXpPanelMotion(NowPanel);
            ResetXpPanelMotion(QueuePanel);
        }
        NavRecord();
    }

    private void SetXpPane(string pane)
    {
        _xpPane = pane;
        if (_uiVersion != 2 || !_xpNowTab) return;
        if (pane == "visualizer")
        {
            Grid.SetColumn(NowPanel, 2);
            NowPanel.Visibility = Visibility.Collapsed;
            SetVisualiserVisible(true);
        }
        else
        {
            SetVisualiserVisible(false);
            Grid.SetColumn(NowPanel, 1);
            NowPanel.Visibility = Visibility.Visible;
            // v2 轉分頁唔行 motion（淡入閃），即時切換。
            ResetXpPanelMotion(NowPanel);
            SyncNowPlayingPanel(animate: false);
            // 切歌預備期間入嚟：載畫面顯示緊嗰首新歌，唔好
            // 載返舊歌取消咗新歌嗰次載入，之後停喺舊位置。
            if (DisplayTrack is { } shown)
                _ = LoadLyricsAsync(shown);
        }
    }

    private void XpTabLibrary_Click(object sender, RoutedEventArgs e)
        => SetXpTab(false, "library");
    private void XpTabNow_Click(object sender, RoutedEventArgs e)
        => SetXpTab(true, "now");
    private void XpTabVisual_Click(object sender, RoutedEventArgs e)
        => SetXpTab(true, "visual");
    private void XpTabSettings_Click(object sender, RoutedEventArgs e)
        => OpenXpSettings(sender, e);

    private void OpenXpSettings(object sender, RoutedEventArgs e)
    {
        SetXpTab(false, "settings");
        if (!SettingsIsOpen)
            SettingsButton_Click(sender, e);
    }

    // 左下「設定」掣＋設定頁關閉掣共用：原 handler 照叫，
    // ui_V2 開設定先切去設定分頁版面，關咗返音樂庫分頁標示。
    private void SettingsToggleWrap_Click(object sender, RoutedEventArgs e)
    {
        if (_uiVersion == 2 && !SettingsIsOpen)
        {
            OpenXpSettings(sender, e);
            return;
        }
        SettingsButton_Click(sender, e);
        if (_uiVersion == 2)
        {
            _xpTab = SettingsIsOpen ? "settings" : "library";
            StyleXpTabs();
        }
    }

    // 側欄導覽包裝：原 handler 照叫；ui_V2 喺正在播放分頁撳導覽
    // 即刻切返音樂庫睇結果，唔好撳完冇反應。
    private void XpNavAll_Click(object sender, RoutedEventArgs e)
    { NavAll_Click(sender, e); if (_uiVersion == 2) SetXpTab(false, "library"); }

    private bool _syncingSearchBoxes;

    // 主搜尋框 -> XP 搜尋框：導覽/清除搜尋改咗主框，XP 嗰邊
    // 要跟返，唔好兩邊唔同字。守衛免互相觸發循環。
    internal void SyncXpSearchBox()
    {
        if (_syncingSearchBoxes) return;
        if (XpSearchBox.Text == SearchBox.Text) return;
        _syncingSearchBoxes = true;
        try
        {
            XpSearchBox.Text = SearchBox.Text;
            XpSearchHint.Visibility = string.IsNullOrEmpty(XpSearchBox.Text)
                ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _syncingSearchBoxes = false; }
    }

    // 頂欄搜尋：同步去主搜尋框（即時篩選），Enter 切去音樂庫睇結果
    private void XpSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        XpSearchHint.Visibility = string.IsNullOrEmpty(XpSearchBox.Text)
            ? Visibility.Visible : Visibility.Collapsed;
        if (_syncingSearchBoxes) return;
        if (SearchBox.Text != XpSearchBox.Text)
        {
            _syncingSearchBoxes = true;
            try { SearchBox.Text = XpSearchBox.Text; }
            finally { _syncingSearchBoxes = false; }
        }
    }

    private void XpSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        SetXpTab(false, "library");
    }

    private void QueueCover_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image img && img.DataContext is QueueItem q)
            _ = EnsureCoverAsync(q.Track);
    }

    private void QueueCover_DataContextChanged(object sender,
        DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is QueueItem q)
            _ = EnsureCoverAsync(q.Track);
    }

    private void XpSyncTimer_Tick(object? sender, EventArgs e)
    {
        if (_uiVersion != 2 || !_xpNowTab) return;
        SyncXpNowInfo();
    }

    // 中央視覺效果下面資訊卡＋歌詞條同步（冇星星評分、冇提示文字）
    private void SyncXpNowInfo()
    {
        if (_uiVersion != 2) return;
        XpNowTitleText.Text = _current?.Title ?? "未播放";
        XpNowArtistText.Text = _current?.Subtitle ?? "";
        XpNowCoverImage.Source = PanelCoverImage.Source ?? _current?.CoverThumb;
        string fmt = PanelFormatText.Text;
        XpNowFormatText.Text = fmt == "—" ? "" : fmt;
        QueueCountText.Text = _queueItems.Count > 0
            ? $"{_queueItems.Count:N0} 首" : "";
        XpNowLyricText.Text = CurrentXpLyricLine();
    }

    // 主面板歌詞載入/編輯/清除後，XP 自己嗰份 cache 要失效，
    // 唔係面板收起嗰陣 XP 歌詞條繼續顯示舊詞/已清除歌詞。
    private void InvalidateXpLyricCache()
    {
        _xpLyricGen++;
        _xpLyricTrackPath = null;
        _xpLyricLines = new List<LyricLine>();
    }

    private string CurrentXpLyricLine()
    {
        if (_current == null) return "";
        // 用戶清除過呢首歌詞：XP 條唔可以經 fallback cache
        // 繼續顯示（主面板已顯示找不到，XP 之前冇呢個檢查）。
        if (LyricsExtra.IsLyricsCleared(_current))
        {
            if (_xpLyricTrackPath == _current.Path
                || _xpLyricLines.Count > 0)
                InvalidateXpLyricCache();
            return "";
        }
        // 主歌詞面板已載入目前歌：用佢嘅亮起行（連線上歌詞）。
        // 要核對清單屬於目前歌：切歌載入期間 _lyricLines 仲係
        // 上一首，淨睇 pending 會顯示上一首行。
        if (_lyricsPendingTrack == null
            && _lyricLinesTrackPath == _current.Path)
        {
            var active = _lyricLines.FirstOrDefault(l => l.IsActive);
            if (active != null) return active.Text;
        }
        // 未載入主面板：自己讀本地/快取歌詞計目前行，唔顯示上一首
        if (_xpLyricTrackPath != _current.Path)
        {
            _xpLyricTrackPath = _current.Path;
            _xpLyricLines = new List<LyricLine>();
            int gen = ++_xpLyricGen;
            var track = _current;
            _ = System.Threading.Tasks.Task.Run(() => ReadLyricsText(track))
                .ContinueWith(t =>
                {
                    if (gen != _xpLyricGen || _current?.Path != track.Path
                        || LyricsExtra.IsLyricsCleared(track))
                        return;
                    _xpLyricLines = ParseLyrics(
                        t.Status == System.Threading.Tasks.TaskStatus.RanToCompletion
                            ? t.Result : null);
                    Dispatcher.BeginInvoke(new Action(SyncXpNowInfo));
                }, System.Threading.Tasks.TaskScheduler.FromCurrentSynchronizationContext());
            return "";
        }
        double pos = CurrentRelSecs() + LyricsExtra.GetLyricsOffset(_current);
        string line = "";
        foreach (var l in _xpLyricLines)
        {
            if (l.TimeSecs >= 0 && l.TimeSecs <= pos) line = l.Text;
            else if (l.TimeSecs > pos) break;
        }
        return line;
    }

    private void XpAddFiles_Click(object sender, RoutedEventArgs e) => _ = PickAndAddFilesAsync();
    private void XpAddFolder_Click(object sender, RoutedEventArgs e) => _ = PickAndAddFolderAsync();
    private void XpSettings_Click(object sender, RoutedEventArgs e)
        => OpenXpSettings(sender, e);
    private void XpUiV1_Click(object sender, RoutedEventArgs e)
    {
        _uiVersion = 1;
        UiVersionBox.SelectedIndex = 0;
        ApplyUiVersion(save: true);
    }
    private void XpVisualiser_Click(object sender, RoutedEventArgs e)
        => SetXpTab(true, "visual");
    private void XpCover_Click(object sender, RoutedEventArgs e)
    { SetXpTab(true, "now"); SetXpPane("cover"); }
    private void XpLyrics_Click(object sender, RoutedEventArgs e)
    { SetXpTab(true, "now"); SetXpPane("lyrics"); }
    private void XpPlayPause_Click(object sender, RoutedEventArgs e)
        => PlayButton_Click(sender, e);
    private void XpPrev_Click(object sender, RoutedEventArgs e) => PlayRelative(-1);
    private void XpNext_Click(object sender, RoutedEventArgs e) => PlayRelative(1);

    // ---------- 播放頁跟隨封面主色（舊版行為） ----------
    private bool CoverAccentEnabled => _uiVersion == 2
        ? AppSettings.Get("accentFromCoverXp") == "1"
        : AppSettings.Get("accentFromCover") != "0";

    private CheckBox CoverAccentSettingCheck()
    {
        var cb = new CheckBox
        {
            Content = _uiVersion == 2
                ? "播放頁跟隨封面主色（ui_V2 分開記住，預設關）"
                : "播放頁跟隨封面主色",
            FontSize = 14,
            Margin = new Thickness(0, 12, 0, 0),
            Foreground = (Brush)FindResource("TextBrush"),
            IsChecked = CoverAccentEnabled,
        };
        cb.Click += (_, _) =>
        {
            AppSettings.Set(_uiVersion == 2 ? "accentFromCoverXp" : "accentFromCover",
                cb.IsChecked == true ? "1" : "0");
            RefreshPlayerAccent();
        };
        return cb;
    }

    private bool PaletteAccentEnabled => _uiVersion != 2
        && AppSettings.Get("paletteFromCover") == "1";

    private CheckBox PaletteAccentSettingCheck()
    {
        var cb = new CheckBox
        {
            Content = "配色跟隨封面主色（主畫面，ui_V1）",
            FontSize = 14,
            Margin = new Thickness(0, 12, 0, 0),
            Foreground = (Brush)FindResource("TextBrush"),
            IsChecked = PaletteAccentEnabled,
        };
        cb.Click += (_, _) =>
        {
            AppSettings.Set("paletteFromCover",
                cb.IsChecked == true ? "1" : "0");
            RefreshPlayerAccent();
        };
        return cb;
    }

    private Color BasePlayerAccent()
    {
        if (_uiVersion == 2) return C("#7CBE46"); // WMP 綠色進度
        string? custom = AppSettings.Get("accentColor");
        if (Appearance.TryParseColor(custom, out Color c)) return c;
        return Appearance.ParseColor(_theme.Accent, C("#C85A32"));
    }

    // Player* 資源（底欄進度/播放掣/全螢幕亮起歌詞/分頁/
    // 接下來播放目前行歌名/隨機循環 active 色）全螢幕跟封面
    // （播放頁開關）或者配色開關開住嗰陣跟封面；主畫面配色
    // Accent* 資源淨係配色開關開住先跟，熄咗還原配色/自訂
    // 主色，唔留上一首封面色。冇封面/提取唔到用返基本色。
    private void RefreshPlayerAccent()
    {
        int gen = ++_playerAccentGen;
        Color baseAccent = BasePlayerAccent();
        var display = DisplayTrack;
        bool follow = display != null
            && ((_fullscreen && CoverAccentEnabled)
                || PaletteAccentEnabled);
        BitmapSource? cover = follow
            ? (FsCoverImage.Source as BitmapSource
               ?? PanelCoverImage.Source as BitmapSource
               ?? display!.CoverThumb)
            : null;
        if (!follow || cover == null)
        {
            ApplyPlayerAccent(baseAccent);
            ApplyPaletteAccent(null);
            return;
        }
        bool dark = _uiVersion == 2 || Appearance.IsDarkTheme(_theme);
        string key = AccentCacheKey(display!, cover, dark);
        string trackPath = display!.Path;
        if (TryGetAccent(key, out Color? cached))
        {
            ApplyPlayerAccent(cached ?? baseAccent);
            ApplyPaletteAccent(cached);
            return;
        }
        if (!BeginAccentCompute(key))
        {
            // 同一封面已有人計緊：還原世代俾嗰次回調套用，
            // 唔好今次加咗世代令回調作廢、顏色永遠唔更新。
            _playerAccentGen--;
            return;
        }
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            Color? accent = Appearance.ExtractAccentColor(cover, dark);
            Dispatcher.BeginInvoke(() =>
            {
                StoreAccent(key, accent);
                if (gen == _playerAccentGen
                    && DisplayTrack?.Path == trackPath
                    && ((_fullscreen && CoverAccentEnabled)
                        || PaletteAccentEnabled))
                {
                    ApplyPlayerAccent(accent ?? BasePlayerAccent());
                    ApplyPaletteAccent(accent);
                }
            });
        });
    }

    // 配色開關開住＋有封面色：主畫面 Accent* 跟封面色（播緊
    // 歌名 AccentTextBrush 一齊跟）。關咗/冇封面色：還原返
    // 自訂主色，冇自訂就還原配色原值（唔用計出嚟嘅近似色）。
    private void ApplyPaletteAccent(Color? coverAccent)
    {
        if (_uiVersion == 2)
        {
            _paletteAccentApplied = false;
            _paletteAccentColor = null;
            return;
        }
        if (PaletteAccentEnabled && coverAccent != null)
        {
            Appearance.ApplyAccent(coverAccent.Value, _theme);
            _paletteAccentApplied = true;
            if (_paletteAccentColor != coverAccent)
            {
                _paletteAccentColor = coverAccent;
                PaintOverhaulBackground(); // 背景光暈一齊跟
            }
            return;
        }
        if (!_paletteAccentApplied) return; // 未套過，配色本身啱
        _paletteAccentApplied = false;
        string? custom = AppSettings.Get("accentColor");
        if (Appearance.TryParseColor(custom, out Color c))
            Appearance.ApplyAccent(c, _theme);
        else
        {
            var res = Application.Current.Resources;
            void Set(string key, string hex)
                => res[key] = new SolidColorBrush(
                    (Color)ColorConverter.ConvertFromString(hex));
            Set("AccentBrush", _theme.Accent);
            Set("AccentTextBrush", _theme.AccentText);
            Set("OnAccentBrush", _theme.OnAccent);
            Set("PlayingRowBrush", _theme.Hover);
        }
        if (_paletteAccentColor != null)
        {
            _paletteAccentColor = null;
            PaintOverhaulBackground();
        }
    }

    private void ApplyPlayerAccent(Color accent)
    {
        var res = Application.Current.Resources;
        Color text = accent;
        Color bg = _uiVersion == 2 ? C("#0B2A52") : Appearance.ParseColor(_theme.Base, Colors.Black);
        for (int i = 0; i < 10; i++)
        {
            double l1 = Appearance.Luminance(text), l2 = Appearance.Luminance(bg);
            double ratio = (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
            if (ratio >= 3.0) break;
            text = Appearance.Mix(text, Colors.White, 0.18);
        }
        res["PlayerAccentBrush"] = B(Appearance.ToHex(accent));
        res["PlayerAccentTextBrush"] = B(Appearance.ToHex(text));
        res["PlayerOnAccentBrush"] = B(Appearance.ToHex(
            Appearance.ContrastTextColor(accent)));
        res["PlayerAccentColor"] = accent;
        // 全螢幕接下來播放目前行底色都跟封面主題色溝出嚟，
        // 唔再用主畫面主題嘅 PlayingRowBrush。
        res["PlayerPlayingRowBrush"] = B(Appearance.ToHex(
            Appearance.Mix(bg, accent, 0.18)));
        // XP 播放掣平時銀色金屬，跟封面嗰陣先用封面色
        if (_uiVersion == 2 && !(_fullscreen && CoverAccentEnabled))
        {
            PlayButton.Background = MetalPlay();
            PlayIcon.Fill = B("#17365D");
        }
        else
        {
            PlayButton.SetResourceReference(
                Button.BackgroundProperty, "PlayerAccentBrush");
            PlayIcon.SetResourceReference(
                System.Windows.Shapes.Shape.FillProperty, "PlayerOnAccentBrush");
        }
    }
}
