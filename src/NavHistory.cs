using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MusicPlayerNative;

// 導航歷史（照舊版頂欄 < > + 滑鼠側鍵 M4/M5）：
// 記錄畫面狀態——主列表（全部/專輯/歌手/讚好/播放清單/單一專輯＋
// 清單或專輯分組形式）/ 設定（分類）/ 全螢幕（封面/歌詞/接下來
// 播放）/ ui_V2 分頁。切換畫面經中央入口（SetNavKind、SetMainView、
// SettingsButton_Click、SetFullscreen、SetFsPane、SetXpTab）入棧，
// 連續相同狀態去重，棧上限 60 格同舊版。
// 每格記低離開嗰頁嘅捲動位置：離開前 NavBeforeChange() 寫入目前格，
// 返回/前往套用嗰陣還原，返到原本位置唔係去返最頂。
// 入棧用 250ms 去抖合併：撳側欄清單會連續叫 SetNavKind + SetXpTab，
// 合併成一格，唔會多出中間狀態。
public partial class MainWindow
{
    private sealed class NavEntry
    {
        public string NavKind = "all";
        public string NavTitle = "";
        // 清單用 Id 識別：同名清單/改名之後用名會去錯清單
        public string? PlaylistId;
        public List<string>? NavOrder;
        public bool AlbumView;
        public bool ArtistView;
        public bool SettingsOpen;
        public string SettingsCat = "library";
        public bool Fullscreen;
        public string FsPane = "cover";
        public bool XpNowTab;
        public string XpTab = "library";
        public string XpPane = "visualizer";
        // 捲動位置（離開嗰陣寫入）
        public double TrackScroll;
        public double AlbumScroll;
        public double SettingsScroll;
        public double FsQueueScroll;
        public double QueueScroll;

        public bool SameState(NavEntry o) =>
            NavKind == o.NavKind && NavTitle == o.NavTitle
            && (NavKind != "playlist" || PlaylistId == o.PlaylistId)
            && AlbumView == o.AlbumView && ArtistView == o.ArtistView
            && SettingsOpen == o.SettingsOpen
            // 設定分類唔入棧：轉分類只更新現格（NavRecordNow），
            // 舊版每格分類都入棧，返回要逐格退分類先出到設定。
            && Fullscreen == o.Fullscreen
            && (!Fullscreen || FsPane == o.FsPane)
            && XpNowTab == o.XpNowTab && XpTab == o.XpTab
            && (!XpNowTab || XpPane == o.XpPane);
    }

    private readonly List<NavEntry> _navStack = new();
    private int _navPos = -1;
    private bool _navApplying;
    private DispatcherTimer? _navRecordTimer;

    private void InitNavHistory()
    {
        // 滑鼠側鍵：XButton1 = Mouse4 返回、XButton2 = Mouse5 前往。
        // Preview 階段截，唔好俾清單行點擊/拖動食咗；側鍵唔係左鍵，
        // 本來就唔同拖動排序/文字選取衝突。MouseUp 觸發一次，
        // MouseDown 只擋預設行為，免觸發兩次（照舊版）。
        PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton is MouseButton.XButton1
                or MouseButton.XButton2)
                e.Handled = true;
        };
        PreviewMouseUp += (_, e) =>
        {
            // 歌詞編輯覆蓋彈窗開住：側鍵唔好喺彈窗底下導覽。
            if ((_lyricsEditorOverlay != null || _playlistPickerOverlay != null
                || _playlistNameOverlay != null
                || _confirmOverlay != null)
                && e.ChangedButton is MouseButton.XButton1
                    or MouseButton.XButton2)
            {
                e.Handled = true;
                return;
            }
            if (e.ChangedButton == MouseButton.XButton1)
            {
                e.Handled = true;
                NavGo(-1);
            }
            else if (e.ChangedButton == MouseButton.XButton2)
            {
                e.Handled = true;
                NavGo(1);
            }
        };
        SyncNavButtons();
    }

    private NavEntry CaptureNavState() => new()
    {
        NavKind = _navKind,
        NavTitle = _navTitle,
        PlaylistId = _navKind == "playlist"
            ? ResolveCurrentPlaylistId() : null,
        NavOrder = _navOrder == null ? null : new List<string>(_navOrder),
        AlbumView = _albumView,
        ArtistView = _artistView,
        SettingsOpen = SettingsIsOpen,
        SettingsCat = _settingsCat,
        Fullscreen = _fullscreen,
        FsPane = _fsPane,
        XpNowTab = _xpNowTab,
        XpTab = _xpTab,
        XpPane = _xpPane,
    };

    // 目前清單 Id：同名清單用名+內容次序分辨；完全同名同內容
    // 分唔到就用第一個（畫面本身亦無從分辨）。
    private string? ResolveCurrentPlaylistId()
    {
        // 導覽嗰陣存低嘅 Id 最準（同名清單唔靠名+內容估）
        if (_navPlaylistId != null
            && _playlists.Any(p => p.Id == _navPlaylistId))
            return _navPlaylistId;
        var byName = _playlists.Where(p => p.Name == _navTitle).ToList();
        if (byName.Count == 0) return null;
        if (byName.Count == 1) return byName[0].Id;
        if (_navOrder != null)
        {
            var exact = byName.FirstOrDefault(
                p => p.Paths.SequenceEqual(_navOrder));
            if (exact.Id != null) return exact.Id;
        }
        return byName[0].Id;
    }

    private static double ScrollOffsetOf(DependencyObject root)
        => FindScrollViewer(root)?.VerticalOffset ?? 0;

    // 將目前畫面捲動位置寫入目前格。設定/全螢幕收埋嗰陣冇版面，
    // 讀出嚟係 0，唔好覆寫之前記低嘅值（照舊版）。
    private void NavCaptureScroll(NavEntry st)
    {
        st.TrackScroll = ScrollOffsetOf(TrackList);
        st.AlbumScroll = ScrollOffsetOf(AlbumList);
        if (SettingsPanel.Visibility == Visibility.Visible)
        {
            st.SettingsScroll = SettingsScrollViewer.VerticalOffset;
            st.SettingsCat = _settingsCat;
        }
        if (_fullscreen && _fsPane == "queue")
            st.FsQueueScroll = ScrollOffsetOf(FsQueueList);
        if (QueuePanel.Visibility == Visibility.Visible)
            st.QueueScroll = ScrollOffsetOf(QueueList);
    }

    // 中央入口改畫面之前叫：第一次先將目前狀態種做第一格，
    // 之後每次離開前記低捲動位置。
    private void NavBeforeChange()
    {
        if (_navApplying) return;
        if (_navPos < 0)
        {
            var seed = CaptureNavState();
            NavCaptureScroll(seed);
            _navStack.Add(seed);
            _navPos = 0;
            return;
        }
        NavCaptureScroll(_navStack[_navPos]);
    }

    // 中央入口改完畫面之後叫：去抖合併連續切換，靜止 250ms 先入棧。
    private void NavRecord()
    {
        if (_navApplying || _navPos < 0) return;
        _navRecordTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _navRecordTimer.Stop();
        _navRecordTimer.Tick -= NavRecordTimer_Tick;
        _navRecordTimer.Tick += NavRecordTimer_Tick;
        _navRecordTimer.Start();
    }

    private void NavRecordTimer_Tick(object? sender, EventArgs e)
    {
        _navRecordTimer?.Stop();
        NavRecordNow();
    }

    private void NavRecordNow()
    {
        if (_navApplying || _navPos < 0) return;
        var st = CaptureNavState();
        if (st.SameState(_navStack[_navPos]))
        {
            // 同一頁（例如淨係轉設定分類）：更新嗰格分類，唔入新格
            _navStack[_navPos].SettingsCat = st.SettingsCat;
            SyncNavButtons();
            return;
        }
        _navStack.RemoveRange(_navPos + 1,
            _navStack.Count - _navPos - 1);
        _navStack.Add(st);
        if (_navStack.Count > 60) _navStack.RemoveAt(0);
        _navPos = _navStack.Count - 1;
        SyncNavButtons();
    }

    private void NavGo(int delta)
    {
        // 未入棧嘅切換先落實，先至行，免得跳過啱啱嗰頁
        if (_navRecordTimer?.IsEnabled == true)
        {
            _navRecordTimer.Stop();
            NavRecordNow();
        }
        int next = _navPos + delta;
        if (_navPos < 0 || next < 0 || next >= _navStack.Count) return;
        NavCaptureScroll(_navStack[_navPos]);
        _navPos = next;
        NavApply(_navStack[_navPos]);
        SyncNavButtons();
    }

    private void NavApply(NavEntry st)
    {
        _navApplying = true;
        try
        {
            // 主列表：清單俾人刪走就退返全部歌曲（照舊版）
            string kind = st.NavKind;
            string title = st.NavTitle;
            string? playlistId = null;
            List<string>? order = st.NavOrder == null
                ? null : new List<string>(st.NavOrder);
            if (kind == "playlist")
            {
                // Id 優先（改名都去得返啱嗰個），冇 Id 先用名；
                // 清單俾人刪走就退返全部歌曲（照舊版）
                var pl = st.PlaylistId != null
                    ? _playlists.FirstOrDefault(p => p.Id == st.PlaylistId)
                    : default;
                if (pl.Id == null)
                    pl = _playlists.FirstOrDefault(p => p.Name == title);
                if (pl.Id == null)
                {
                    kind = "all";
                    title = "全部歌曲";
                    order = null;
                }
                else
                {
                    title = pl.Name;
                    order = new List<string>(pl.Paths);
                    playlistId = pl.Id;
                }
            }
            else if (kind == "liked")
            {
                order = new List<string>(_likedOrder);
            }
            _artistView = st.ArtistView;
            _albumView = st.AlbumView;
            SetNavKind(title, order, kind, playlistId);
            // SetNav 會按 kind 強制形式；還原用戶當時揀嘅形式
            _albumView = st.AlbumView;
            UpdateViewToggleButtons();
            RefreshMainView();
            BuildPlaylistNav();

            // ui_V2 分頁
            if (_uiVersion == 2)
            {
                SetXpTab(st.XpNowTab, st.XpTab);
                if (st.XpNowTab && st.XpTab != "visual")
                    SetXpPane(st.XpPane);
            }

            // 設定
            bool settingsOpen = SettingsIsOpen;
            if (st.SettingsOpen && !settingsOpen)
                SettingsButton_Click(this, new RoutedEventArgs());
            else if (!st.SettingsOpen && settingsOpen)
                SettingsButton_Click(this, new RoutedEventArgs());
            if (st.SettingsOpen)
                ShowSettingsCategory(st.SettingsCat);

            // 全螢幕
            if (st.Fullscreen)
            {
                SetFsPane(st.FsPane);
                if (!_fullscreen) SetFullscreen(true);
            }
            else if (_fullscreen)
            {
                SetFullscreen(false);
            }
        }
        finally
        {
            _navApplying = false;
        }

        // 捲動還原要等版面計好先落 offset，唔係會俾虛擬化夾返去頂。
        // 平滑捲動狀態一齊對齊，免得下一下滾輪跳返舊目標。
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            RestoreScroll(TrackList, st.TrackScroll);
            RestoreScroll(AlbumList, st.AlbumScroll);
            if (st.SettingsOpen)
                SettingsScrollViewer.ScrollToVerticalOffset(
                    st.SettingsScroll);
            if (st.Fullscreen && st.FsPane == "queue")
                RestoreScroll(FsQueueList, st.FsQueueScroll);
            RestoreScroll(QueueList, st.QueueScroll);
        });
    }

    private void RestoreScroll(DependencyObject root, double offset)
    {
        var sv = FindScrollViewer(root);
        if (sv == null) return;
        double target = Math.Clamp(offset, 0,
            Math.Max(0, sv.ScrollableHeight));
        // 先拆走平滑捲動 handler 先跳位：淨改 Active 旗標
        // handler 仲喺度，下次滾輪會雙重推進跳格。
        CancelSmoothScroll(sv);
        sv.ScrollToVerticalOffset(target);
    }

    // ---------- 頂欄返回/前往/重新整理掣（照舊版位置） ----------
    private void NavBackButton_Click(object sender, RoutedEventArgs e)
        => NavGo(-1);

    private void NavForwardButton_Click(object sender, RoutedEventArgs e)
        => NavGo(1);

    private void NavRefreshButton_Click(object sender, RoutedEventArgs e)
    {
        // 圖示轉一圈做 feedback（motion graphic，唔好撳完冇反應）；
        // 時長經 Motion，熄咗界面動畫就唔轉、animSpeed 跟倍率。
        double spinMs = Motion.DurationMs(600);
        foreach (var t in new[]
                 { NavRefreshIconTransform, XpNavRefreshIconTransform })
        {
            if (spinMs <= 0)
            {
                t.BeginAnimation(RotateTransform.AngleProperty, null);
                t.Angle = 0;
                continue;
            }
            t.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360,
                    new Duration(TimeSpan.FromMilliseconds(spinMs)))
                {
                    EasingFunction = new CubicEase
                    {
                        EasingMode = EasingMode.EaseOut,
                    },
                });
        }
        _ = RefreshLibraryAsync();
    }

    private void SyncNavButtons()
    {
        bool canBack = _navPos > 0;
        bool canForward = _navPos >= 0
            && _navPos < _navStack.Count - 1;
        foreach (var (b, on) in new[]
                 {
                     (NavBackButton, canBack),
                     (XpNavBackButton, canBack),
                     (NavForwardButton, canForward),
                     (XpNavForwardButton, canForward),
                 })
        {
            b.IsEnabled = on;
            b.Opacity = on ? 1 : 0.35;
        }
    }
}
