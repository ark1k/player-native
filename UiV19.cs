using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace MusicPlayerNative;

// beta1.19：motion 順滑化 + 側欄四格封面拼貼。
// Motion 根源（用戶：好唔 smooth 好樣衰）：
// 1. 進度條跟 100ms timer 更新 = 10fps 跳格；改 33ms（重工作節流）。
// 2. 動畫用 CubicEase EaseOut 同舊版 cubic-bezier(.32,.72,.24,1)
//    手感唔同，又由硬編碼 From 值開始，中斷/重觸發即跳。
//    改用舊版曲線 KeySpline，From 用目前值。
// 3. 側欄/右面板寬度一次過改，主區即刻跳位；改寬度補間
//    （CompositionTarget.Rendering 逐幀，280ms 舊版曲線）。
// 4. 歌詞置中先 ScrollIntoView 即跳再動畫，兩張清單共用一個
//    timer 互相取消；改逐清單動畫、唔預跳。
// 5. 滾輪原生一格跳三行；改累積目標平滑捲動（舊版手感）。
// 6. 掣按壓線性縮到 0.92 太深太硬；改 0.96 + 舊版曲線，
//    懸停透明度即 snap 改 120ms 淡化（App.xaml）。
public partial class MainWindow
{
    // 舊版 --ease-out: cubic-bezier(.32,.72,.24,1)
    private static readonly KeySpline OldEaseSpline =
        new(0.32, 0.72, 0.24, 1.0);

    private static double EaseOld(double t)
    {
        // 歌詞跟隨捲動（CoversLyrics.CenterLyricLine）用呢條曲線：
        // 界面動畫熄咗第一幀就去到終點（即時置中）；animSpeed
        // 經 t 倍率反映（快過 1 提早到、慢過 1 曲線拉長，
        // 尾段由呼叫方 450ms 到時直接落終值）。
        if (!Motion.Enabled) return 1;
        t = Math.Clamp(t * Motion.Speed, 0, 1);
        // cubic-bezier(.32,.72,.24,1) 數值近似（easeOutQuart 形）
        return EaseTension(t);
    }

    private static void AnimateSpline(DependencyObject target,
        DependencyProperty prop, double from, double to, double ms)
    {
        // 全螢幕開關/淡入滑入統一經 Motion：熄咗即寫終值。
        if (!Motion.Enabled)
        {
            if (target is UIElement el0) el0.BeginAnimation(prop, null);
            else if (target is Animatable a0) a0.BeginAnimation(prop, null);
            target.SetValue(prop, to);
            return;
        }
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new SplineDoubleKeyFrame(from,
            KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new SplineDoubleKeyFrame(to,
            KeyTime.FromTimeSpan(Motion.Duration(ms)),
            OldEaseSpline));
        if (target is UIElement el) el.BeginAnimation(prop, anim);
        else if (target is Animatable a) a.BeginAnimation(prop, anim);
    }

    // ---------- 欄寬補間（側欄/右面板收起/展開） ----------
    // 收起動畫震下震下根源（用戶回報）：
    // 1. EaseTension 起步斜率 3.35，首幀（t≈1/18）已行咗約 17%
    //    路程（側欄約 40px）一跳，之後先慢落嚟，睇落震一震。
    // 2. DateTime.UtcNow 喺 Windows 預設得約 15.6ms 粒度，60fps
    //    逐幀攞到嘅 t 幾幀唔變、跟住跳一格，步距唔均勻。
    // 3. 欄寬係分數像素，主區文字逐幀亞像素移位重新光柵化，
    //    同平滑捲動之前震嘅成因一樣。
    // 4. 面板內容跟住欄寬逐幀重排（文字截斷/置中位移），
    //    虛擬清單亦逐幀重排，幀時間唔穩。
    // 修法：RenderingTime（同幀同步）計時、smootherstep 兩端
    // 斜率為零唔跳、欄寬對齊整數像素、面板內容定寬裁剪唔重排
    // （側欄靠左、右面板靠右，收起即係滑出畫面嗰種感覺）。
    private readonly Dictionary<ColumnDefinition, int> _colAnimGen = new();
    private readonly Dictionary<ColumnDefinition, Action> _colAnimCleanup = new();
    // 定寬裁剪用嘅展開全闊：動畫中途反向（收起一半再展開／
    // 展開一半再收起）from 係半截闊，max(from,to) 唔係全闊，
    // 用佢定寬會將面板內容擠到半截再裁剪（左欄食邊根源之一）。
    // 記住上次定寬嘅全闊，反向嗰陣沿用，內容永遠全闊滑出入。
    private readonly Dictionary<ColumnDefinition, double> _colFrozenFullWidth = new();

    // ---------- 主清單重排節流（欄寬動畫／拉窗期間） ----------
    // 欄寬逐幀變，主清單每幀全寬重排：虛擬化快取 0.5 版上下
    // 令已實現行約係可見兩倍（清單約 30 行），快取嗰半睇唔到
    // 都照逐幀量度文字截斷／星號欄分配。動畫期間暫時將清單
    // 快取縮到 0，逐幀淨重排可見行；完咗還原 0.5 版，捲動
    // 手感不變。背景漂移同時暫停相位（全窗層逐幀重合成唔同
    // 清單重排爭幀）。左右欄同時動畫／拉窗疊加用計數，最後
    // 一個完先還原。
    // 專輯分組唔縮快取：區塊入面曲目唔虛擬化，縮快取即係
    // 動畫開始拆走快取區塊、完咗再重砌成張專輯嘅行加封面
    // 載入，嗰兩下重過逐幀重排快取區塊——清單 lag 修好之後
    // 專輯收欄反而 lag，正係呢截（專輯原本冇事）。保留快取
    // 仲免封面放大令區塊變高嗰陣中途實現新區塊。
    private int _mainListThrottleCount;
    private readonly List<ListBox> _throttledMainLists = new();
    private System.Windows.Threading.DispatcherTimer? _cacheRestoreTimer;

    private void BeginMainListLayoutThrottle()
    {
        // 上次動畫完咗未還原快取又再收放：取消延遲還原，
        // 快取本身仲係 0，唔好重複加入清單。
        _cacheRestoreTimer?.Stop();
        if (_mainListThrottleCount++ > 0) return;
        if (TrackList.Visibility == Visibility.Visible
            && !_throttledMainLists.Contains(TrackList))
        {
            VirtualizingPanel.SetCacheLength(TrackList,
                new VirtualizationCacheLength(0));
            _throttledMainLists.Add(TrackList);
        }
        BackgroundDrift.Hold();
    }

    private void EndMainListLayoutThrottle()
    {
        if (_mainListThrottleCount <= 0) return;
        if (--_mainListThrottleCount > 0) return;
        BackgroundDrift.Release();
        if (_throttledMainLists.Count == 0) return;
        // 快取還原延遲到動畫完咗之後先做：還原即係一幀
        // 實現返上下半版快取行，之前同欄寬落終值、面板
        // 收起、內容解凍全部疊喺同一幀，用戶見到收起
        // 尾段彈一下。延遲 150ms，嗰陣仲捲緊清單就再等，
        // 唔好喺捲動中途實現快取行爭幀；延遲期間再收放
        // 欄，Begin 會取消計時、快取照舊 0。
        _cacheRestoreTimer ??=
            new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(150),
            };
        _cacheRestoreTimer.Tick -= CacheRestoreTimer_Tick;
        _cacheRestoreTimer.Tick += CacheRestoreTimer_Tick;
        _cacheRestoreTimer.Stop();
        _cacheRestoreTimer.Start();
    }

    private void CacheRestoreTimer_Tick(object? sender, EventArgs e)
    {
        if (ListScrollActive) return; // 捲緊就下一格再試
        _cacheRestoreTimer?.Stop();
        foreach (var list in _throttledMainLists)
            VirtualizingPanel.SetCacheLength(list,
                new VirtualizationCacheLength(0.5, 0.5));
        _throttledMainLists.Clear();
    }

    // 直接定欄寬（轉 UI／收起側欄唔動畫）前取消進行中動畫：
    // 唔取消嘅話逐幀 handler 會覆寫返新闊度，定寬裁剪
    // （child 固定 Width + ClipToBounds）亦會留低唔還原。
    private void CancelColumnWidthAnimation(ColumnDefinition col)
    {
        _colAnimGen[col] = _colAnimGen.TryGetValue(col, out int g)
            ? g + 1 : 1;
        if (_colAnimCleanup.TryGetValue(col, out var cleanup))
        {
            _colAnimCleanup.Remove(col);
            cleanup();
        }
        _colFrozenFullWidth.Remove(col);
    }

    private static double EasePanelSlide(double t)
    {
        t = Math.Clamp(t, 0, 1);
        // smootherstep：兩端斜率 0，中段最快約 1.875 倍平均速，
        // 唔會首幀跳、尾段亦唔會硬停。
        return t * t * t * (t * (t * 6 - 15) + 10);
    }

    private void AnimateColumnWidth(ColumnDefinition col, double to,
        double ms = 320, Action? onDone = null,
        Border? panel = null, bool anchorRight = false)
    {
        // 界面動畫開關/動畫速度（設定頁，經 Motion 統一計）
        ms = Motion.DurationMs(ms);
        // 上一個動畫未完就俾新嘅取代：先記住佢定寬嘅全闊
        // （反向嗰陣 from 係半截，唔記住會定錯寬擠壓內容），
        // 再還原定寬內容，唔好留低固定 Width 令版面錯位。
        double prevFullWidth = _colFrozenFullWidth.TryGetValue(
            col, out double pf) ? pf : 0;
        if (_colAnimCleanup.TryGetValue(col, out var prevCleanup))
        {
            _colAnimCleanup.Remove(col);
            prevCleanup();
        }
        // 先令舊 handler 失效，先至早退都唔會俾佢逐幀覆寫返
        int gen = _colAnimGen.TryGetValue(col, out int g) ? g + 1 : 1;
        _colAnimGen[col] = gen;
        double from = col.ActualWidth;
        if (!IsLoaded || ms <= 0 || Math.Abs(from - to) < 1)
        {
            col.Width = new GridLength(to);
            onDone?.Invoke();
            return;
        }

        // 面板內容定寬：用展開嗰陣嘅闊度，動畫期間只裁剪唔重排。
        FrameworkElement? child = panel?.Child as FrameworkElement;
        double fullWidth = Math.Max(Math.Max(from, to), prevFullWidth);
        bool frozeChild = false;
        if (panel != null && child != null && fullWidth > 0)
        {
            double inner = fullWidth
                - panel.BorderThickness.Left - panel.BorderThickness.Right
                - child.Margin.Left - child.Margin.Right;
            if (inner > 0)
            {
                child.Width = inner;
                child.HorizontalAlignment = anchorRight
                    ? HorizontalAlignment.Right
                    : HorizontalAlignment.Left;
                panel.ClipToBounds = true;
                frozeChild = true;
                _colFrozenFullWidth[col] = fullWidth;
            }
        }
        BeginMainListLayoutThrottle();
        bool throttleHeld = true;
        void Cleanup()
        {
            _colFrozenFullWidth.Remove(col);
            if (throttleHeld)
            {
                throttleHeld = false;
                EndMainListLayoutThrottle();
            }
            if (!frozeChild || child == null || panel == null) return;
            frozeChild = false;
            child.Width = double.NaN;
            child.HorizontalAlignment = HorizontalAlignment.Stretch;
            panel.ClipToBounds = false;
        }
        _colAnimCleanup[col] = Cleanup;

        TimeSpan? lastFrame = null;
        double elapsed = 0;
        double lastWidth = from;
        EventHandler? handler = null;
        handler = (_, args) =>
        {
            if (!_colAnimGen.TryGetValue(col, out int cur) || cur != gen)
            {
                CompositionTarget.Rendering -= handler;
                return;
            }
            // RenderingTime 同幀同步，唔受系統計時器粒度影響；
            // 首幀 t=0，唔會一開始就跳一截。逐幀 dt 上限 20ms：
            // 清單逐幀全寬重排成本唔穩，中段有一幀遲到，之前
            // 上限 33ms 即係遲到嗰幀行雙倍路程（影片逐幀量到
            // 速度一幀跌半、下一幀跳雙倍，睇落彈一下）。上限
            // 收到 20ms，遲到幀最多行約一幀二份量，動畫拉長
            // 少少都唔瞬移；60fps 正常幀 16.7ms 唔受影響。
            // 封面放大用同一上限，兩邊同步。
            var now = ((RenderingEventArgs)args).RenderingTime;
            if (lastFrame.HasValue)
                elapsed += Math.Min(
                    (now - lastFrame.Value).TotalMilliseconds, 20);
            lastFrame = now;
            double t = elapsed / ms;
            if (t >= 1)
            {
                CompositionTarget.Rendering -= handler;
                _colAnimCleanup.Remove(col);
                col.Width = new GridLength(to);
                Cleanup();
                onDone?.Invoke();
                return;
            }
            // 整數像素：主區文字唔亞像素移位，唔閃唔震；
            // 同一闊度唔重寫，免無謂重排。
            double width = Math.Round(
                from + (to - from) * EasePanelSlide(t));
            if (Math.Abs(width - lastWidth) >= 1)
            {
                lastWidth = width;
                col.Width = new GridLength(width);
            }
        };
        CompositionTarget.Rendering += handler;
    }

    // ---------- 平滑滾輪捲動 ----------
    // 捲動怪/跳格根源（影片逐幀量度：大跳一幀、跟住靜止幾幀）：
    // 1. 舊版 dt 上限 50ms、一步行剩低距離約一半——專輯區塊
    //    實現/封面解碼令幀遲到嗰陣，一幀就瞬移半程，睇落跳格。
    //    改 dt 上限 33ms＋最高速度上限，遲到幀只行兩幀份量，
    //    動畫拉長少少都唔瞬移。
    // 2. 平滑動畫進行中拖捲軸/鍵盤/拖動邊緣捲動，舊動畫會拉返
    //    去舊目標（橡筋跳返）。外部捲動一出現即取消平滑動畫；
    //    還原捲動位置亦要真正拆走 handler，唔好留低同新動畫
    //    雙重推進。
    // 3. 捲動中途每行回收都觸發封面讀檔/解碼（專輯大封面
    //    360px），同實現新行爭 UI 幀。快取命中即顯示照舊，
    //    未命中延到捲動停低先載，唔再邊捲邊解碼。
    private sealed class SmoothScrollState
    {
        public double Target;
        public bool Active;
        public bool Applying;
        public double LastOffset;
        public long LastTickMs;
        public EventHandler? Handler;
    }

    private readonly Dictionary<ScrollViewer, SmoothScrollState> _smoothScroll = new();
    private readonly HashSet<ScrollViewer> _scrollStampHooked = new();
    private long _lastListScrollMs;
    private readonly HashSet<Track> _deferredTrackCovers = new();
    private readonly HashSet<AlbumBlock> _deferredAlbumCovers = new();
    private System.Windows.Threading.DispatcherTimer? _deferredCoverTimer;

    private bool ListScrollActive =>
        _lastListScrollMs > 0
        && Environment.TickCount64 - _lastListScrollMs < 180;

    private bool _resizeThrottled;
    private System.Windows.Threading.DispatcherTimer? _resizeThrottleTimer;

    private void InitSmoothScroll()
    {
        // 拉窗改大細同欄寬動畫同一病：主清單逐幀全寬重排，
        // 快取行白量度。拉緊嗰陣節流，停低 180ms 先還原快取
        // （還原嗰下實現返快取行，唔好喺拉緊中途做）。
        RootGrid.SizeChanged += (_, _) =>
        {
            if (!_resizeThrottled)
            {
                _resizeThrottled = true;
                BeginMainListLayoutThrottle();
            }
            _resizeThrottleTimer ??=
                new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(180),
                };
            _resizeThrottleTimer.Tick -= ResizeThrottleTimer_Tick;
            _resizeThrottleTimer.Tick += ResizeThrottleTimer_Tick;
            _resizeThrottleTimer.Stop();
            _resizeThrottleTimer.Start();
        };
        foreach (var list in new ListBox[]
                 { AlbumList, TrackList, AlbumNavList, FsQueueList, QueueList })
        {
            list.PreviewMouseWheel += SmoothWheel_Handler;
            // 模板未套用嗰陣搵唔到 ScrollViewer，Loaded 再掛；
            // 即刻試一次，已經載入嘅唔使等。
            HookScrollStamp(FindScrollViewer(list));
            list.Loaded += (_, _) =>
                HookScrollStamp(FindScrollViewer(list));
        }
    }

    private void ResizeThrottleTimer_Tick(object? sender, EventArgs e)
    {
        _resizeThrottleTimer?.Stop();
        if (!_resizeThrottled) return;
        _resizeThrottled = false;
        EndMainListLayoutThrottle();
    }

    private void HookScrollStamp(ScrollViewer? sv)
    {
        if (sv == null || !_scrollStampHooked.Add(sv)) return;
        sv.ScrollChanged += (_, e) =>
        {
            if (Math.Abs(e.VerticalChange) < 0.01) return;
            _lastListScrollMs = Environment.TickCount64;
            // 外部捲動（拖捲軸/鍵盤/程式跳位）同平滑動畫打架：
            // 唔係我哋自己推嘅 offset 變化，一出現即取消動畫，
            // 唔好俾舊目標拉返轉頭。
            if (_smoothScroll.TryGetValue(sv, out var st)
                && st.Active && !st.Applying
                && Math.Abs(e.VerticalOffset - st.LastOffset) > 3)
                CancelSmoothScroll(sv);
        };
    }

    private void CancelSmoothScroll(ScrollViewer sv)
    {
        if (!_smoothScroll.TryGetValue(sv, out var st)) return;
        st.Active = false;
        st.Target = sv.VerticalOffset;
        st.LastOffset = sv.VerticalOffset;
        if (st.Handler != null)
        {
            CompositionTarget.Rendering -= st.Handler;
            st.Handler = null;
        }
    }

    private void DeferTrackCover(Track track)
    {
        // 封頂：捲好耐唔好積幾千個延遲載入，停低嗰下爆發。
        if (_deferredTrackCovers.Count >= 256
            && !_deferredTrackCovers.Contains(track))
            _deferredTrackCovers.Remove(_deferredTrackCovers.First());
        _deferredTrackCovers.Add(track);
        ScheduleDeferredCovers();
    }

    private void DeferAlbumCover(AlbumBlock block)
    {
        if (_deferredAlbumCovers.Count >= 128
            && !_deferredAlbumCovers.Contains(block))
            _deferredAlbumCovers.Remove(_deferredAlbumCovers.First());
        _deferredAlbumCovers.Add(block);
        ScheduleDeferredCovers();
    }

    private void ScheduleDeferredCovers()
    {
        if (_deferredCoverTimer == null)
        {
            _deferredCoverTimer =
                new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(90),
                };
            _deferredCoverTimer.Tick += (_, _) =>
            {
                // 仲捲緊就再等，停低先一次過載返可見嗰啲。
                if (ListScrollActive) return;
                _deferredCoverTimer!.Stop();
                var tracks = _deferredTrackCovers.ToList();
                var albums = _deferredAlbumCovers.ToList();
                _deferredTrackCovers.Clear();
                _deferredAlbumCovers.Clear();
                // 爆發載入前再查可見性：已捲走/篩走嘅唔載，
                // 免停低嗰下為幾百首唔喺畫面嘅歌解碼。
                var visibleSet = new HashSet<Track>(_visible);
                foreach (var t in tracks)
                    if (visibleSet.Contains(t) || t == _current)
                        _ = EnsureCoverAsync(t);
                var blockSet = new HashSet<AlbumBlock>(
                    _albumBlocks.Concat(_sidebarAlbums));
                foreach (var b in albums)
                    if (blockSet.Contains(b))
                        _ = EnsureAlbumCoverAsync(b);
            };
        }
        _deferredCoverTimer.Stop();
        _deferredCoverTimer.Start();
    }

    private void SmoothWheel_Handler(object sender, MouseWheelEventArgs e)
    {
        if (sender is not DependencyObject root) return;
        var sv = FindScrollViewer(root);
        if (sv == null || sv.ScrollableHeight <= 0) return;
        // 拉住歌/專輯碌滾輪：照行下面平滑捲動，落點由拖動
        // timer 每幀跟捲動量重計，插入線跟住走；邊緣自動捲動
        // 一郁 offset，ScrollChanged 會取消飛輪目標，唔打架。
        // 舊法即時跳一格 120px，拉拉下碌一格成個清單突然
        // 上咗去（用戶影片）。平滑開關熄咗先即時捲，照用戶設定。
        bool draggingHere = (_trackDragging && root == TrackList)
            || (_albumDragging && root == AlbumList);
        if (draggingHere && !SmoothScrollEnabled)
        {
            e.Handled = true;
            CancelSmoothScroll(sv);
            sv.ScrollToVerticalOffset(Math.Clamp(
                sv.VerticalOffset - e.Delta, 0, sv.ScrollableHeight));
            return;
        }
        // 平滑捲動開關熄咗、或者界面動畫熄咗，就唔攔截，
        // 行原生滾輪即時捲（功能照用，唔係捲唔到）。
        if (!SmoothScrollEnabled || !Motion.Enabled) return;
        e.Handled = true;
        HookScrollStamp(sv);
        if (!_smoothScroll.TryGetValue(sv, out var st))
        {
            st = new SmoothScrollState { Target = sv.VerticalOffset };
            _smoothScroll[sv] = st;
        }
        if (!st.Active) st.Target = sv.VerticalOffset;
        // 一格滾輪約 120px（舊版手感），累積目標連續滾唔跳；
        // 自由飛輪一次過累積太遠會滑行好耐先停，目標夾喺
        // 目前位置上下約兩版半之內，停得切又唔失控。
        double cur0 = sv.VerticalOffset;
        double maxDist = Math.Max(600, sv.ViewportHeight * 2.5);
        st.Target = Math.Clamp(st.Target - e.Delta * 1.0,
            Math.Max(0, cur0 - maxDist),
            Math.Min(sv.ScrollableHeight, cur0 + maxDist));
        if (st.Active) return;
        st.Active = true;
        st.LastOffset = cur0;
        TimeSpan? lastFrame = null;
        EventHandler? handler = null;
        handler = (_, args) =>
        {
            // dt 用 RenderingTime（同幀同步）：TickCount64 粒度
            // 約 15.6ms，逐幀 dt 跳動令捲動速度忽快忽慢（judder）。
            var now = ((System.Windows.Media.RenderingEventArgs)args)
                .RenderingTime;
            double dt = lastFrame.HasValue
                ? Math.Clamp((now - lastFrame.Value).TotalMilliseconds,
                    1, 33)
                : 16;
            lastFrame = now;
            double cur = sv.VerticalOffset;
            double diff = st.Target - cur;
            if (Math.Abs(diff) < 1.0)
            {
                ApplySmoothOffset(sv, st, Math.Round(st.Target));
                CancelSmoothScroll(sv);
                return;
            }
            // 時間基準指數趨近（時間常數約 70ms）：幀率唔同
            // 手感都一樣；offset 對齊整數像素，文字唔逐幀
            // 重新光柵化，唔再震下震下。animSpeed 縮放時間常數。
            double step = diff * (1 - Math.Exp(
                -dt / (70.0 / Motion.Speed)));
            // 最高速度上限：目標再遠都逐幀行，唔一幀跳半版。
            double maxStep = Math.Max(18,
                2400 * Motion.Speed * dt / 1000.0);
            step = Math.Clamp(step, -maxStep, maxStep);
            double next = Math.Round(cur + step);
            if (Math.Abs(next - cur) < 1)
                next = cur + Math.Sign(diff);
            ApplySmoothOffset(sv, st, next);
        };
        st.Handler = handler;
        CompositionTarget.Rendering += handler;
    }

    private static void ApplySmoothOffset(
        ScrollViewer sv, SmoothScrollState st, double offset)
    {
        st.Applying = true;
        try { sv.ScrollToVerticalOffset(offset); }
        finally
        {
            st.Applying = false;
            // 讀返實際 offset：虛擬化 extent 修正可能令實際
            // 位置同要求唔同，外部捲動判斷要以實際為準。
            st.LastOffset = sv.VerticalOffset;
        }
    }

    // ---------- 四格封面拼貼（舊版 playlist collage） ----------
    // 1 張全格、2 張左右、3-4 張 2x2；按歌手+專輯去重，
    // 唔夠唔同封面就用已有嘅填滿四格（側欄細圖）。
    private static List<Track> CollageTracks(IEnumerable<Track> tracks)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var picked = new List<Track>();
        foreach (var t in tracks)
        {
            string key = string.IsNullOrWhiteSpace(t.Album)
                ? "path\n" + t.RealPath
                : t.Artist + "\n" + t.Album;
            if (!seen.Add(key)) continue;
            picked.Add(t);
            if (picked.Count >= 4) break;
        }
        return picked;
    }

    private Border BuildCollage(IEnumerable<Track> tracks, double size)
    {
        var picked = CollageTracks(tracks);
        var border = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(9),
            Background = (Brush)FindResource("SelectedBrush"),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (picked.Count == 0) return border;
        var grid = new Grid();
        int cols = picked.Count == 1 ? 1 : 2;
        int rows = picked.Count <= 2 ? 1 : 2;
        for (int i = 0; i < cols; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < rows; i++)
            grid.RowDefinitions.Add(new RowDefinition());
        for (int i = 0; i < picked.Count; i++)
        {
            var track = picked[i];
            var img = new Image
            {
                Stretch = Stretch.UniformToFill,
                DataContext = track,
            };
            img.SetBinding(Image.SourceProperty,
                new System.Windows.Data.Binding(nameof(Track.CoverThumb)));
            RenderOptions.SetBitmapScalingMode(img,
                BitmapScalingMode.HighQuality);
            img.Loaded += (_, _) => _ = EnsureCoverAsync(track);
            int col = cols == 1 ? 0 : i % 2;
            int row = rows == 1 ? 0 : i / 2;
            // 3 張：第一張跨兩行（舊版 c3）
            if (picked.Count == 3)
            {
                if (i == 0) { col = 0; row = 0; Grid.SetRowSpan(img, 2); }
                else { col = 1; row = i - 1; }
            }
            Grid.SetColumn(img, col);
            Grid.SetRow(img, row);
            grid.Children.Add(img);
            _ = EnsureCoverAsync(track);
        }
        border.Child = grid;
        return border;
    }
}
