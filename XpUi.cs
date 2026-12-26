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
    private string _xpTab = "library"; // now/library/playlists/settings
    private string _xpPane = "visualizer"; // visualizer/cover/lyrics
    private DispatcherTimer? _xpSyncTimer;
    private string? _xpLyricTrackPath;
    private List<LyricLine> _xpLyricLines = new();
    private int _xpLyricGen;
    private readonly Dictionary<string, Color?> _coverAccentCache = new();
    private int _playerAccentGen;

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

    // ApplyUiVersion 尾叫：切入 ui_V2 砌返 XP 樣，切返 ui_V1 還原。
    private void ApplyXpUi()
    {
        bool xp = _uiVersion == 2;
        XpChromeRow.Height = new GridLength(xp ? 64 : 0);
        XpChromeBar.Visibility = xp ? Visibility.Visible : Visibility.Collapsed;
        XpVisualSection.Visibility = xp
            ? Visibility.Visible : Visibility.Collapsed;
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
            LyricsColumn.Width = new GridLength(_lyricsVisible ? 292 : 0);
            NowPanel.Visibility = _lyricsVisible
                ? Visibility.Visible : Visibility.Collapsed;
            SidebarPanel.Visibility = _sidebarCollapsed
                ? Visibility.Collapsed : Visibility.Visible;
            SidebarColumn.Width = new GridLength(_sidebarCollapsed ? 0 : 210);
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
        SetPanelScope(NowPanel);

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
        NowCoverBorder.CornerRadius = new CornerRadius(3);
        foreach (var b in new[]
                 {
                     ShuffleButton, PrevButton, NextButton, RepeatButton,
                     LyricsButton, QueueButton, VisualiserButton, MiniButton,
                     FullscreenButton, NowHeartButton,
                 })
        {
            b.Background = Metal();
            b.Foreground = B("#17365D");
            b.BorderBrush = B("#7D95B2");
            b.BorderThickness = new Thickness(1);
        }
        TimeCurText.Foreground = B("#1C2F4A");
        TimeDurText.Foreground = B("#1C2F4A");
        TimeCurText.FontFamily = new FontFamily("Courier New");
        TimeDurText.FontFamily = new FontFamily("Courier New");
        SeekTrack.Height = 5; // 舊 ui_V3 進度軌 5px
        SeekFill.Height = 5;
        StyleXpTabs();
        StyleXpPresets();
        SyncXpNowInfo();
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
        TitleBar.SetResourceReference(Border.BackgroundProperty, "SideBrush");
        TitleBar.BorderThickness = new Thickness(0, 0, 0, 1);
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
            b.ClearValue(Button.BackgroundProperty);
            b.ClearValue(Button.BorderBrushProperty);
            b.BorderThickness = new Thickness(0);
            b.SetResourceReference(Button.ForegroundProperty, "SubBrush");
        }
        SidebarPanel.SetResourceReference(Border.BackgroundProperty, "SideBrush");
        SidebarPanel.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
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
        BottomBar.SetResourceReference(Border.BackgroundProperty, "SideBrush");
        BottomBar.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        NowPlayingArea.Background = NowPlayingHoverBrush;
        NowPlayingArea.BorderThickness = new Thickness(0);
        NowPlayingArea.CornerRadius = new CornerRadius(14);
        NowTitleText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        NowTitleText.ClearValue(TextBlock.FontFamilyProperty);
        NowTitleText.FontSize = 15.5;
        NowArtistText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        NowArtistText.ClearValue(TextBlock.FontFamilyProperty);
        NowArtistText.FontSize = 12.5;
        NowChevron.SetResourceReference(
            System.Windows.Shapes.Shape.StrokeProperty, "FaintBrush");
        NowCoverBorder.Width = 52;
        NowCoverBorder.Height = 52;
        SeekTrack.Height = 3;
        SeekFill.Height = 3;
        NowCoverBorder.CornerRadius = new CornerRadius(12);
        foreach (var b in new[]
                 {
                     ShuffleButton, PrevButton, NextButton, RepeatButton,
                     LyricsButton, QueueButton, VisualiserButton, MiniButton,
                     FullscreenButton, NowHeartButton,
                 })
        {
            b.ClearValue(Button.BackgroundProperty);
            b.ClearValue(Button.ForegroundProperty);
            b.ClearValue(Button.BorderBrushProperty);
            b.BorderThickness = new Thickness(0);
        }
        TimeCurText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        TimeDurText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        TimeCurText.ClearValue(TextBlock.FontFamilyProperty);
        TimeDurText.ClearValue(TextBlock.FontFamilyProperty);
        PlayButton.ClearValue(Button.BackgroundProperty);
        PlayButton.SetResourceReference(Button.BackgroundProperty, "PlayerAccentBrush");
    }

    private void StyleXpTabs()
    {
        foreach (var (btn, key) in new[]
                 {
                     (XpTabNow, "now"), (XpTabLibrary, "library"),
                     (XpTabPlaylists, "playlists"), (XpTabSettings, "settings"),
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

    private void StyleXpPresets()
    {
        foreach (var btn in new[]
                 { XpPresetSpectrum, XpPresetTunnel, XpPresetStardust })
        {
            bool active = btn.Tag is string t
                && int.TryParse(t, out int idx) && idx == _visualPreset;
            if (active)
            {
                btn.SetResourceReference(Button.BackgroundProperty, "SelectedBrush");
                btn.SetResourceReference(Button.ForegroundProperty, "AccentTextBrush");
                btn.FontWeight = FontWeights.Bold;
            }
            else
            {
                btn.Background = Brushes.Transparent;
                btn.SetResourceReference(Button.ForegroundProperty, "SubBrush");
                btn.FontWeight = FontWeights.Normal;
            }
        }
    }

    // WMP 分頁（照預覽）：正在播放（左導覽＋中央視覺效果＋右清單）／
    // 音樂庫／播放清單／設定。顏色跟返現有 XP 色，唔跟預覽米色。
    private void SetXpTab(bool now, string? tab = null)
    {
        if (_uiVersion != 2) return;
        _xpNowTab = now;
        _xpTab = tab ?? (now ? "now" : "library");
        StyleXpTabs();
        // 左導覽兩個分頁都常駐（照預覽），除非用戶自己收起側欄
        SidebarColumn.Width = new GridLength(_sidebarCollapsed ? 0 : 210);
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
                SettingsPanel.Visibility = Visibility.Collapsed;
            if (_xpTab == "playlists")
                PlaylistSection.Visibility = Visibility.Visible;
            RefreshMainView();
        }
        else
        {
            MainPanel.Visibility = Visibility.Collapsed;
            SettingsPanel.Visibility = Visibility.Collapsed;
            LyricsColumn.Width = new GridLength(0);
            QueueColumn.Width = new GridLength(260);
            QueuePanel.Visibility = Visibility.Visible;
            RefreshQueuePanel(scrollToCurrent: true);
            SetXpPane(_xpPane);
            SyncXpNowInfo();
        }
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
            SyncNowPlayingPanel(animate: false);
            if (_current != null)
                _ = LoadLyricsAsync(_current);
        }
    }

    private void XpTabLibrary_Click(object sender, RoutedEventArgs e)
        => SetXpTab(false, "library");
    private void XpTabNow_Click(object sender, RoutedEventArgs e)
        => SetXpTab(true, "now");
    private void XpTabPlaylists_Click(object sender, RoutedEventArgs e)
        => SetXpTab(false, "playlists");
    private void XpTabSettings_Click(object sender, RoutedEventArgs e)
        => OpenXpSettings(sender, e);

    private void OpenXpSettings(object sender, RoutedEventArgs e)
    {
        SetXpTab(false, "settings");
        if (SettingsPanel.Visibility != Visibility.Visible)
            SettingsButton_Click(sender, e);
    }

    // 左下「設定」掣＋設定頁關閉掣共用：原 handler 照叫，
    // ui_V2 開設定先切去設定分頁版面，關咗返音樂庫分頁標示。
    private void SettingsToggleWrap_Click(object sender, RoutedEventArgs e)
    {
        if (_uiVersion == 2
            && SettingsPanel.Visibility != Visibility.Visible)
        {
            OpenXpSettings(sender, e);
            return;
        }
        SettingsButton_Click(sender, e);
        if (_uiVersion == 2)
        {
            _xpTab = SettingsPanel.Visibility == Visibility.Visible
                ? "settings" : "library";
            StyleXpTabs();
        }
    }

    // 側欄導覽包裝：原 handler 照叫；ui_V2 喺正在播放分頁撳導覽
    // 即刻切返音樂庫睇結果，唔好撳完冇反應。
    private void XpNavAll_Click(object sender, RoutedEventArgs e)
    { NavAll_Click(sender, e); if (_uiVersion == 2) SetXpTab(false, "library"); }
    private void XpNavAlbums_Click(object sender, RoutedEventArgs e)
    { NavAlbums_Click(sender, e); if (_uiVersion == 2) SetXpTab(false, "library"); }
    private void XpNavArtists_Click(object sender, RoutedEventArgs e)
    { NavArtists_Click(sender, e); if (_uiVersion == 2) SetXpTab(false, "library"); }
    private void XpNavLiked_Click(object sender, RoutedEventArgs e)
    { NavLiked_Click(sender, e); if (_uiVersion == 2) SetXpTab(false, "library"); }
    private void XpNavPlaylists_Click(object sender, RoutedEventArgs e)
    {
        NavPlaylists_Click(sender, e);
        if (_uiVersion == 2 && !_xpNowTab)
        {
            _xpTab = PlaylistSection.Visibility == Visibility.Visible
                ? "playlists" : "library";
            StyleXpTabs();
        }
    }

    private void XpPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string t
            || !int.TryParse(t, out int idx)) return;
        _visualPreset = Math.Clamp(idx, 0, VisualPresets.Length - 1);
        _visualPresetAt = DateTime.Now;
        VisualiserPresetText.Text = VisualPresets[_visualPreset];
        SetXpTab(true, "now");
        SetXpPane("visualizer");
        StyleXpPresets();
    }

    // 頂欄搜尋：同步去主搜尋框（即時篩選），Enter 切去音樂庫睇結果
    private void XpSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        XpSearchHint.Visibility = string.IsNullOrEmpty(XpSearchBox.Text)
            ? Visibility.Visible : Visibility.Collapsed;
        if (SearchBox.Text != XpSearchBox.Text)
            SearchBox.Text = XpSearchBox.Text;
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
        StyleXpPresets();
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

    private string CurrentXpLyricLine()
    {
        if (_current == null) return "";
        // 主歌詞面板已載入目前歌：用佢嘅亮起行（連線上歌詞）
        if (_lyricsPendingTrack == null)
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
                    if (gen != _xpLyricGen || _current?.Path != track.Path)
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
    { SetXpTab(true); SetXpPane("visualizer"); }
    private void XpCover_Click(object sender, RoutedEventArgs e)
    { SetXpTab(true); SetXpPane("cover"); }
    private void XpLyrics_Click(object sender, RoutedEventArgs e)
    { SetXpTab(true); SetXpPane("lyrics"); }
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
            ToolTip = "全螢幕播放頁嘅進度條、播放掣同亮起歌詞跟目前封面主色；冇封面沿用主題主色，主畫面唔受影響。",
        };
        cb.Click += (_, _) =>
        {
            AppSettings.Set(_uiVersion == 2 ? "accentFromCoverXp" : "accentFromCover",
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

    // 只改 Player* 資源（底欄進度/播放掣/全螢幕亮起歌詞），
    // 主畫面 AccentBrush 唔郁。唔喺全螢幕或設定關就用返基本色。
    private void RefreshPlayerAccent()
    {
        int gen = ++_playerAccentGen;
        Color baseAccent = BasePlayerAccent();
        bool follow = _fullscreen && CoverAccentEnabled && _current != null;
        BitmapSource? cover = follow
            ? (FsCoverImage.Source as BitmapSource
               ?? PanelCoverImage.Source as BitmapSource
               ?? _current!.CoverThumb)
            : null;
        if (!follow || cover == null)
        {
            ApplyPlayerAccent(baseAccent);
            return;
        }
        string key = _current!.Path;
        if (_coverAccentCache.TryGetValue(key, out Color? cached))
        {
            ApplyPlayerAccent(cached ?? baseAccent);
            return;
        }
        bool dark = _uiVersion == 2 || Appearance.IsDarkTheme(_theme);
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            Color? accent = Appearance.ExtractAccentColor(cover, dark);
            Dispatcher.BeginInvoke(() =>
            {
                _coverAccentCache[key] = accent;
                if (gen == _playerAccentGen && _fullscreen
                    && CoverAccentEnabled && _current?.Path == key)
                    ApplyPlayerAccent(accent ?? baseAccent);
            });
        });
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
        // XP 播放掣平時銀色金屬，跟封面嗰陣先用封面色
        if (_uiVersion == 2 && !(_fullscreen && CoverAccentEnabled))
        {
            PlayButton.Background = Metal();
            PlayIcon.Fill = B("#17365D");
            PauseIcon.Fill = B("#17365D");
        }
        else
        {
            PlayButton.SetResourceReference(
                Button.BackgroundProperty, "PlayerAccentBrush");
            PlayIcon.SetResourceReference(
                System.Windows.Shapes.Shape.FillProperty, "PlayerOnAccentBrush");
            PauseIcon.SetResourceReference(
                System.Windows.Shapes.Shape.FillProperty, "PlayerOnAccentBrush");
        }
    }
}
