using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace MusicPlayerNative;

// UI 大修（版面）：
// 左欄照舊版——音樂庫得「全部歌曲」，下面即刻係播放清單區，
// 「讚好過的歌曲」係清單入面第一行（紫色心），唔再喺上面另開
// 專輯／歌手／讚好／播放清單導覽掣。所有行同一格線：圖示槽
// 34 貼齊左邊、文字同一起點、數量貼齊右邊。
// 背景照舊版：主題色漸變＋柔光暈，動態背景開住會慢慢漂移
// （舊版 bgDrift：scale 1.05→1.13、translate -14/10、26s）；
// 保持不透明。自訂背景圖片／純色贏過漸變層；ui_V2 用 XP 底。
public partial class MainWindow
{
    private TextBlock? _likedCountText;
    private Grid? _overhaulBgLayer;
    private Ellipse? _bgGlowA;
    private Ellipse? _bgGlowB;
    private Storyboard? _bgDriftStoryboard;
    private bool _bgDriftRunning;
    private bool _scrollbarMotionHooked;

    // ---------- 左欄行（統一格線） ----------
    // dropTargetId：拖檔落呢行嘅目標（"liked" 或清單 Id），放
    // DataContext 俾 FileDrop.cs 讀；Tag 保留名稱俾選中底色用。
    private Button MakeSidebarRow(FrameworkElement icon, string name,
        string count, bool selected, Action onClick,
        string dropTargetId, out TextBlock countText)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition
            { Width = new GridLength(44) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition
            { Width = GridLength.Auto });
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);
        var nameText = new TextBlock
        {
            Text = name,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        nameText.SetResourceReference(
            TextBlock.ForegroundProperty, "TextBrush");
        Grid.SetColumn(nameText, 1);
        grid.Children.Add(nameText);
        countText = new TextBlock
        {
            Text = count,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 2, 0),
        };
        countText.SetResourceReference(
            TextBlock.ForegroundProperty, "FaintBrush");
        Grid.SetColumn(countText, 2);
        grid.Children.Add(countText);
        var btn = new Button
        {
            Content = grid,
            Height = 48,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 2),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Tag = name,
            DataContext = dropTargetId,
            AllowDrop = true,
        };
        // 選中底色由滑動指示塊負責（SidebarIndicator.cs），
        // 行本身永遠透明，唔再逐行即時換底色；selected 參數
        // 保留俾呼叫方表意，實際對位睇 _navKind/_navTitle。
        _ = selected;
        btn.Background = Brushes.Transparent;
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Border SidebarGradientIcon(string c1, string c2,
        string c3, string pathData, double glyph)
    {
        var bg = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        bg.GradientStops.Add(new GradientStop(
            (Color)ColorConverter.ConvertFromString(c1), 0));
        bg.GradientStops.Add(new GradientStop(
            (Color)ColorConverter.ConvertFromString(c2), 0.55));
        bg.GradientStops.Add(new GradientStop(
            (Color)ColorConverter.ConvertFromString(c3), 1));
        bg.Freeze();
        return new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(9),
            Background = bg,
            Child = new Path
            {
                Data = Geometry.Parse(pathData),
                Fill = Brushes.White,
                Width = glyph,
                Height = glyph,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    // 讚好行圖示：舊版 .liked-cov 紫色漸變＋白心
    private static Border LikedSidebarIcon() => SidebarGradientIcon(
        "#3D1ED6", "#7D68F2", "#A794FF",
        "M12 20C7 16.5 3.5 13.2 3.5 9.6C3.5 6.8 5.6 4.6 8.2 4.6C9.8 4.6 11.2 5.4 12 6.8C12.8 5.4 14.2 4.6 15.8 4.6C18.4 4.6 20.5 6.8 20.5 9.6C20.5 13.2 17 16.5 12 20Z",
        18);

    // 空清單圖示：藍色清單圓角方塊（舊版樣）
    private static Border EmptyPlaylistIcon()
    {
        var icon = SidebarGradientIcon("#245EDB", "#5B8CFF", "#7EC8FF",
            "M8 6h13M8 12h13M8 18h13M3.5 6h.01M3.5 12h.01M3.5 18h.01", 17);
        if (icon.Child is Path p)
        {
            p.Fill = Brushes.Transparent;
            p.Stroke = Brushes.White;
            p.StrokeThickness = 2.4;
            p.StrokeStartLineCap = PenLineCap.Round;
        }
        return icon;
    }

    // 切換導覽後滑動指示塊去新選中行，唔重砌成個清單；
    // 清單重砌／捲動／轉 UI 後亦經呢度即時對返位（見
    // SidebarIndicator.cs 對位規則）。行底色保持透明。
    private void RefreshSidebarSelection()
    {
        foreach (var child in PlaylistPanel.Children)
        {
            if (child is Button btn
                && btn.Background != Brushes.Transparent)
                btn.Background = Brushes.Transparent;
        }
        if (NavAllButton.Background != Brushes.Transparent)
            NavAllButton.Background = Brushes.Transparent;
        UpdateSidebarIndicator(allowAnimate: true);
    }

    // ---------- 頂部 chip（v1，照舊版 lib-actions） ----------
    private void AddFilesTop_Click(object sender, RoutedEventArgs e)
        => _ = PickAndAddFilesAsync();

    private void AddFolderTop_Click(object sender, RoutedEventArgs e)
        => _ = PickAndAddFolderAsync();

    // ---------- 清單封面 hover 播放掣（舊版 row-play-btn） ----------
    private void CoverPlayButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button b || b.DataContext is not Track t)
            return;
        if (_current == t && _output != null)
            PlayButton_Click(sender, e); // 播緊撳暫停、暫停撳繼續
        else
            PlayFromVisible(t);
    }

    // ---------- 字體（v1 換靚，v2 Tahoma 唔改） ----------
    private void ApplyFontFamily()
    {
        if (_uiVersion == 2)
        {
            FontFamily = new FontFamily("Tahoma, Microsoft JhengHei UI");
            PageTitleText.FontFamily = FontFamily;
            return;
        }
        string custom = (AppSettings.Get("uiFont") ?? "").Trim();
        FontFamily = custom.Length > 0
            ? new FontFamily(custom + ", Microsoft JhengHei UI, Segoe UI")
            : new FontFamily(
                "Segoe UI Variable Text, Microsoft JhengHei UI, Segoe UI");
        PageTitleText.FontFamily = custom.Length > 0
            ? FontFamily
            : new FontFamily(
                "Segoe UI Variable Display, Microsoft JhengHei UI, Segoe UI");
    }

    // ---------- 背景：漸變＋光暈＋動態漂移 ----------
    private bool HasCustomBackground()
    {
        string mode = (AppSettings.Get("bgMode") ?? "").Trim()
            .ToLowerInvariant();
        if (mode == "image")
            return !string.IsNullOrWhiteSpace(AppSettings.Get("bgImage"));
        if (mode is "color" or "solid")
            return Appearance.TryParseColor(
                AppSettings.Get("bgColor"), out _);
        return !string.IsNullOrWhiteSpace(AppSettings.Get("bgImage"))
            || Appearance.TryParseColor(AppSettings.Get("bgColor"), out _);
    }

    // 窗口材質係咪真係顯示緊：ui_V1 + 揀咗材質 + 系統支援 +
    // 冇自訂背景（自訂背景圖片/純色優先於材質，見設定標籤）。
    // 漸變光暈層係不透明底，材質開住仲顯示就成幅遮住 backdrop，
    // 係之前「揀咗 mica 都透唔出」嘅主因之一。
    internal bool MaterialEffective =>
        _uiVersion == 1
        && !HasCustomBackground()
        && Appearance.ParseMaterial(
            AppSettings.Get("windowMaterial")) != WindowMaterial.None
        && Appearance.IsMaterialSupported(Appearance.ParseMaterial(
            AppSettings.Get("windowMaterial")));

    private void RefreshOverhaulBackground()
    {
        bool show = _uiVersion == 1 && !HasCustomBackground()
            && !MaterialEffective;
        if (!show)
        {
            _bgDriftStoryboard?.Stop(this);
            _bgDriftRunning = false;
            if (_overhaulBgLayer != null)
                _overhaulBgLayer.Visibility = Visibility.Collapsed;
            // 自訂背景／ui_V2：側欄底色交返原本邏輯
            // （ApplyPanelTranslucency／XP 銀藍），呢度唔搶。
            return;
        }
        EnsureOverhaulBgLayer();
        PaintOverhaulBackground();
        _overhaulBgLayer!.Visibility = Visibility.Visible;
        // 側欄半透明透出漸變（舊版磨砂卡感覺）；主區本身透明。
        // 右邊正在播放面板唔郁，保持不透明。
        Color side = Appearance.ParseColor(_theme.Side, Colors.Black);
        var sideBrush = new SolidColorBrush(
            Color.FromArgb(FrostedGlassEnabled ? (byte)0x8C : (byte)0xD9,
                side.R, side.G, side.B));
        sideBrush.Freeze();
        SidebarPanel.Background = sideBrush;
        StartOrStopBgDrift();
    }

    private void EnsureOverhaulBgLayer()
    {
        if (_overhaulBgLayer != null)
        {
            // Appearance 背景層每次都插去最底；確保漸變層喺佢上面、
            // 所有面板下面，唔好俾主題底色層遮住。
            int idx = RootGrid.Children.IndexOf(_overhaulBgLayer);
            if (idx > 1)
            {
                RootGrid.Children.RemoveAt(idx);
                RootGrid.Children.Insert(1, _overhaulBgLayer);
            }
            return;
        }
        _bgGlowA = MakeGlow();
        _bgGlowB = MakeGlow();
        _overhaulBgLayer = new Grid
        {
            Name = "OverhaulBackgroundLayer",
            IsHitTestVisible = false,
            ClipToBounds = true,
            // 舊版 #bgLayer inset:-30px：成層大過窗口，
            // 推近/平移嗰陣唔會露出邊。
            Margin = new Thickness(-30),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new TransformGroup
            {
                Children = new TransformCollection
                {
                    new ScaleTransform(1, 1),
                    new TranslateTransform(0, 0),
                },
            },
        };
        _overhaulBgLayer.Children.Add(_bgGlowA);
        _overhaulBgLayer.Children.Add(_bgGlowB);
        Grid.SetRow(_overhaulBgLayer, 0);
        Grid.SetRowSpan(_overhaulBgLayer, 4);
        Grid.SetColumn(_overhaulBgLayer, 0);
        Grid.SetColumnSpan(_overhaulBgLayer, 4); // 全窗，磨砂面板先透到光暈
        RootGrid.Children.Insert(
            Math.Min(1, RootGrid.Children.Count), _overhaulBgLayer);
    }

    private static Ellipse MakeGlow() => new()
    {
        Width = 560,
        Height = 560,
        IsHitTestVisible = false,
    };

    private void PaintOverhaulBackground()
    {
        if (_overhaulBgLayer == null) return;
        Color baseC = Appearance.ParseColor(_theme.Base, Colors.Black);
        Color sideC = Appearance.ParseColor(_theme.Side, Colors.Black);
        Color accent = Appearance.ParseColor(_theme.Accent, Colors.Gray);
        Color accentText = Appearance.ParseColor(
            _theme.AccentText, Colors.White);
        // 舊版 155deg 深紫漸變嘅結構，換成主題色：底→主色微染→側欄色
        var grad = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
        };
        grad.GradientStops.Add(new GradientStop(
            Appearance.Mix(baseC, accent, 0.16), 0));
        grad.GradientStops.Add(new GradientStop(
            Appearance.Mix(baseC, accent, 0.07), 0.45));
        grad.GradientStops.Add(new GradientStop(baseC, 0.8));
        grad.GradientStops.Add(new GradientStop(sideC, 1));
        grad.Freeze();
        _overhaulBgLayer.Background = grad;
        PaintGlow(_bgGlowA, accent, 0x59);
        PaintGlow(_bgGlowB, accentText, 0x38);
        if (_bgGlowA != null)
        {
            _bgGlowA.HorizontalAlignment = HorizontalAlignment.Left;
            _bgGlowA.VerticalAlignment = VerticalAlignment.Top;
            _bgGlowA.Margin = new Thickness(-150, -190, 0, 0); // 層 inset -30，補返保持原位
        }
        if (_bgGlowB != null)
        {
            _bgGlowB.HorizontalAlignment = HorizontalAlignment.Right;
            _bgGlowB.VerticalAlignment = VerticalAlignment.Bottom;
            _bgGlowB.Margin = new Thickness(0, 0, -170, -210);
        }
    }

    private static void PaintGlow(Ellipse? glow, Color color, byte alpha)
    {
        if (glow == null) return;
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
        };
        brush.GradientStops.Add(new GradientStop(
            Color.FromArgb(alpha, color.R, color.G, color.B), 0));
        brush.GradientStops.Add(new GradientStop(
            Color.FromArgb(0, color.R, color.G, color.B), 1));
        brush.Freeze();
        glow.Fill = brush;
    }

    // 動態背景速度滑桿拖緊即時套用：兩邊 storyboard（漸變層
    // ＋自訂背景圖片）都用 SetSpeedRatio 改行緊嘅 clock——
    // 淨改 SpeedRatio 屬性唔影響已開始嘅 clock，之前拉滑桿
    // 冇反應就係咁。唔重砌背景層、唔重新 Begin，唔跳起點。
    internal void ApplyAnimatedBackgroundSpeedLive()
    {
        if (_bgDriftStoryboard != null)
        {
            double ratio = Motion.AnimatedBackgroundEffectiveSpeed;
            _bgDriftStoryboard.SpeedRatio = ratio;
            if (_bgDriftRunning)
            {
                try { _bgDriftStoryboard.SetSpeedRatio(this, ratio); }
                catch { /* 未 Begin/已停：屬性值下次 Begin 生效 */ }
            }
        }
        Appearance.ApplyAnimatedBackgroundSpeed();
    }

    private void StartOrStopBgDrift()
    {
        bool animated = AppSettings.Get("animatedBg") != "0"
            && Motion.Enabled;
        if (!animated || _overhaulBgLayer == null)
        {
            _bgDriftStoryboard?.Stop(this);
            _bgDriftRunning = false;
            return;
        }
        if (_bgDriftStoryboard == null)
        {
            // 照舊版 bgDrift 原樣：成層背景（漸變＋光暈一齊）
            // scale 1.05→1.13、translate (0,0)→(-14,10)，
            // 26 秒 ease-in-out 來回。唔再兩粒光暈各郁各。
            _bgDriftStoryboard = new Storyboard();
            AddDrift(_bgDriftStoryboard, _overhaulBgLayer);
        }
        // storyboard 快取重用：已經行緊就唔好再 Begin——重新
        // Begin 會將漂移跳返起點（每次套用外觀都跳一次）；
        // 速度同步用 SetSpeedRatio 改行緊嘅 clock。
        double ratio = Motion.AnimatedBackgroundEffectiveSpeed;
        _bgDriftStoryboard.SpeedRatio = ratio;
        if (!_bgDriftRunning)
        {
            _bgDriftStoryboard.Begin(this, isControllable: true);
            _bgDriftRunning = true;
        }
        try { _bgDriftStoryboard.SetSpeedRatio(this, ratio); }
        catch { /* 理論上啱啱 Begin 完唔會失敗，保底唔好爆 */ }
    }

    private static void AddDrift(Storyboard sb, FrameworkElement layer)
    {
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        void Anim(string property, double from, double to)
        {
            var a = new DoubleAnimation(from, to,
                TimeSpan.FromSeconds(26))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = ease,
            };
            Storyboard.SetTarget(a, layer);
            Storyboard.SetTargetProperty(a, new PropertyPath(property));
            sb.Children.Add(a);
        }
        Anim("(UIElement.RenderTransform).(TransformGroup.Children)[1].(TranslateTransform.X)", 0, -14);
        Anim("(UIElement.RenderTransform).(TransformGroup.Children)[1].(TranslateTransform.Y)", 0, 10);
        Anim("(UIElement.RenderTransform).(TransformGroup.Children)[0].(ScaleTransform.ScaleX)", 1.05, 1.13);
        Anim("(UIElement.RenderTransform).(TransformGroup.Children)[0].(ScaleTransform.ScaleY)", 1.05, 1.13);
    }

    // ---------- 捲軸 motion（照舊版 mp-scrollbar） ----------
    // 平時淡出；捲動／懸停捲動區即淡入，停低 1.2 秒淡出。
    // thumb 長度跟可見比例（WPF Track 本身計），MinHeight 56
    // 保底——千首唔會縮到一粒，少歌就自然長／唔可捲就唔顯示。
    private void HookScrollbarMotion()
    {
        if (_scrollbarMotionHooked) return;
        _scrollbarMotionHooked = true;
        // 粗幼淨係一個來源（code 同步），XAML 模板唔再用
        // Enter/Exit Storyboard 改 Margin——兩邊一齊改，HoldEnd
        // 殘留會令 thumb 卡粗/閃幼，唔 hover 都粗（怪怪地）。
        // Class handler 覆蓋全部捲軸（清單/設定/佇列/彈出/
        // 迷你窗），唔淨係下面逐個掛嗰啲 ScrollViewer。
        EventManager.RegisterClassHandler(typeof(ScrollBar),
            UIElement.MouseEnterEvent,
            new MouseEventHandler((sender, _) =>
            {
                if (sender is ScrollBar bar) SyncScrollBarThumb(bar);
            }));
        EventManager.RegisterClassHandler(typeof(ScrollBar),
            UIElement.MouseLeaveEvent,
            new MouseEventHandler((sender, _) =>
            {
                if (sender is ScrollBar bar) SyncScrollBarThumb(bar);
            }));
        EventManager.RegisterClassHandler(typeof(ScrollBar),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is ScrollBar bar) SyncScrollBarThumb(bar);
            }));
        foreach (var list in new FrameworkElement[]
                 { TrackList, AlbumList, QueueList, FsQueueList })
        {
            // 已經 Loaded 先至嚟掛，Loaded 唔會再觸發，
            // 唔即刻掛就會成個清單冇捲軸 motion 同步。
            if (list.IsLoaded)
                HookScrollViewerMotion(FindScrollViewer(list));
            list.Loaded += (_, _) => HookScrollViewerMotion(
                FindScrollViewer(list));
        }
        HookScrollViewerMotion(SettingsScrollViewer);
        HookScrollViewerMotion(PlaylistScrollViewer);
    }

    private void HookScrollViewerMotion(ScrollViewer? viewer)
    {
        if (viewer == null || viewer.Tag as string == "sbMotion")
            return;
        viewer.Tag = "sbMotion";
        var fadeTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1200),
        };
        long lastShowMs = 0;
        fadeTimer.Tick += (_, _) =>
        {
            if (Environment.TickCount64 - lastShowMs < 1100)
                return; // 仲捲緊，唔好淡出，等下一個 Tick
            fadeTimer.Stop();
            if (!viewer.IsMouseOver)
                AnimateScrollBarOpacity(viewer, 0, 380);
        };
        void Show()
        {
            long now = Environment.TickCount64;
            bool wasIdle = now - lastShowMs > 300;
            lastShowMs = now;
            // 已淡入緊/已顯示唔重起動畫，捲動逐像素唔打斷自己
            if (wasIdle)
            {
                AnimateScrollBarOpacity(viewer, 1, 200);
                // 滾輪捲動唔等於 hover 捲軸：滑鼠唔喺捲軸上面
                // 就保持幼，唔好因為捲緊就變粗/卡粗。
                SyncScrollBarThumb(viewer);
            }
            if (!fadeTimer.IsEnabled) fadeTimer.Start();
        }
        viewer.ScrollChanged += (_, e) =>
        {
            if (Math.Abs(e.VerticalChange) > 0.01
                || Math.Abs(e.HorizontalChange) > 0.01)
                Show();
        };
        viewer.MouseEnter += (_, _) =>
        {
            Show();
            // 入返清單先校正 thumb 粗幼：之前拖放喺捲軸外放手、
            // 切換檢視嗰陣滑鼠已經喺度，XAML Enter/Exit 動畫
            // HoldEnd 殘留會令 thumb 卡住粗/幼，下次懸停就
            // 睇唔到由幼至粗。每次入嚟按實際狀態同步一次。
            SyncScrollBarThumb(viewer);
        };
        viewer.MouseLeave += (_, _) =>
        {
            lastShowMs = Environment.TickCount64;
            if (!fadeTimer.IsEnabled) fadeTimer.Start();
        };
        // 模板未套用嗰陣搵唔到 ScrollBar，Loaded/重新顯示再試；
        // 顯示返嗰刻滑鼠可能已經喺捲軸上面（冇 MouseEnter），
        // 同步一次先保證懸停狀態同粗幼對得上。
        viewer.Loaded += (_, _) => HookScrollBarThumb(viewer);
        viewer.IsVisibleChanged += (_, _) =>
        {
            if (viewer.IsVisible)
                viewer.Dispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    () => SyncScrollBarThumb(viewer));
        };
        HookScrollBarThumb(viewer);
    }

    // thumb 由幼至粗唔淨靠 XAML trigger Enter/Exit：嗰啲
    // Storyboard 預設 HoldEnd，拖動中移出捲軸再放手，Exit
    // 動畫會將 thumb 停喺粗嗰邊；切換檢視/模板重套嗰陣
    // 滑鼠已經懸停，Enter 又未必再觸發。結果有時懸停冇
    // motion 睇。呢度喺滑鼠入/出捲軸、拖動開始/放手、
    // 載入/重新顯示嗰陣，按 IsMouseOver/IsDragging 實際
    // 狀態由目前粗幼平滑同步去目標值，唔跳唔震。
    private void HookScrollBarThumb(ScrollViewer viewer)
    {
        // 入/出捲軸由 class handler 統一同步，呢度淨係即刻
        // 按實際 hover 狀態校正一次（模板啱啱套用嗰陣）。
        SyncScrollBarThumb(viewer);
    }

    private void SyncScrollBarThumb(ScrollViewer viewer)
    {
        var bar = FindVerticalScrollBar(viewer);
        if (bar != null) SyncScrollBarThumb(bar);
    }

    // 唯一粗幼規則：滑鼠喺捲軸上面先變粗（拖動中保持最粗，
    // 滑鼠滑出槽都唔變幼，放手先按實際位置決定）；其餘情況
    // 一律幼——hover 清單、滾輪捲動、啱啱顯示都唔變粗。
    private void SyncScrollBarThumb(ScrollBar bar)
    {
        if (bar.Orientation != Orientation.Vertical) return;
        if (bar.Template?.FindName("PART_Track", bar)
                is not System.Windows.Controls.Primitives.Track track
            || FindThumb(track) is not Thumb thumb
            || thumb.Template?.FindName("ThumbBd", thumb)
                is not Border thumbBd)
            return;
        if (thumb.Tag as string != "sbThumbMotion")
        {
            thumb.Tag = "sbThumbMotion";
            thumb.DragStarted += (_, _) =>
                SyncScrollBarThumb(bar);
            // 放手按實際位置同步：仲喺捲軸上面就粗，已經
            // 離開就平滑變返幼，唔卡粗。延一拍等 IsDragging
            // 同 IsMouseOver 都定咗先讀。
            thumb.DragCompleted += (_, _) =>
                bar.Dispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    () => SyncScrollBarThumb(bar));
        }
        double side = thumb.IsDragging ? 1
            : bar.IsMouseOver ? 1.5 : 4.5;
        double opacity = thumb.IsDragging ? 0.95
            : bar.IsMouseOver ? 0.85 : 0.5;
        var targetMargin = new Thickness(side, 2, side, 2);
        var fromMargin = thumbBd.Margin;
        double fromOpacity = thumbBd.Opacity;
        // 先寫底值再行 FillBehavior.Stop 動畫：播完停喺
        // 底值，唔留 HoldEnd 殘留俾下次狀態判斷。
        thumbBd.Margin = targetMargin;
        thumbBd.Opacity = opacity;
        if (!Motion.Enabled)
        {
            thumbBd.BeginAnimation(
                FrameworkElement.MarginProperty, null);
            thumbBd.BeginAnimation(
                UIElement.OpacityProperty, null);
            return;
        }
        if (Math.Abs(fromMargin.Left - side) > 0.01)
        {
            var anim = new ThicknessAnimation(fromMargin,
                targetMargin, Motion.Duration(220))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new CubicEase
                    { EasingMode = EasingMode.EaseOut },
            };
            thumbBd.BeginAnimation(
                FrameworkElement.MarginProperty, anim);
        }
        if (Math.Abs(fromOpacity - opacity) > 0.01)
        {
            var anim = new DoubleAnimation(fromOpacity, opacity,
                Motion.Duration(180))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new CubicEase
                    { EasingMode = EasingMode.EaseOut },
            };
            thumbBd.BeginAnimation(
                UIElement.OpacityProperty, anim);
        }
    }

    private static void AnimateScrollBarOpacity(
        ScrollViewer viewer, double to, double ms)
    {
        var bar = FindVerticalScrollBar(viewer);
        if (bar == null || !bar.IsEnabled) return;
        // 捲軸淡入/淡出經 Motion：熄咗即時顯示/隱藏（捲軸照用），
        // animSpeed 影響淡化時長。變粗/變幼喺 XAML storyboard
        // 固定原速（模板 storyboard 唔可以綁 DynamicResource）。
        Motion.AnimateDouble(bar, UIElement.OpacityProperty,
            null, to, ms,
            new CubicEase { EasingMode = EasingMode.EaseOut });
    }


    private static Thumb? FindThumb(DependencyObject root)
    {
        if (root is Thumb thumb) return thumb;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var hit = FindThumb(VisualTreeHelper.GetChild(root, i));
            if (hit != null) return hit;
        }
        return null;
    }

    private static ScrollBar? FindVerticalScrollBar(DependencyObject root)
    {
        if (root is ScrollBar bar
            && bar.Orientation == Orientation.Vertical)
            return bar;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var hit = FindVerticalScrollBar(
                VisualTreeHelper.GetChild(root, i));
            if (hit != null) return hit;
        }
        return null;
    }

    // ---------- 設定分類切換 motion ----------
    // 內容卡淡入＋輕微上移（唔突出），分類掣即刻換色標示。
    private void AnimateSettingsCategory(Border panel)
    {
        if (!Motion.Enabled)
        {
            // 即時顯示：清走可能進行中嘅淡入/位移，唔留半透明。
            panel.BeginAnimation(UIElement.OpacityProperty, null);
            panel.Opacity = 1;
            panel.RenderTransform = null;
            return;
        }
        var shift = new TranslateTransform(0, 10);
        panel.RenderTransform = shift;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Motion.AnimateDouble(panel, UIElement.OpacityProperty,
            0, 1, 200, ease);
        Motion.AnimateDouble(shift, TranslateTransform.YProperty,
            10, 0, 240, ease);
    }
}
