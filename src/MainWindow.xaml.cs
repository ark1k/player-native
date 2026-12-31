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
    public string? CoverPath { get; init; }
    // settable：釘選封面要即時套用到現有 Track（舊版 init-only，
    // PinCoverFor 淨存設定冇人讀，釘咗等於冇釘）。
    public string? PinnedCover { get; set; }
    public string? LyricsText { get; init; }
    public double? LyricsOffset { get; init; }
    // 來源檔指紋（音訊檔大小/修改時間+同資料夾 .cue+同名歌詞檔
    // +CUE 開關）：重新整理時指紋未變就唔再逐首開 TagLib 重讀。
    // 舊版每次刷新全庫重讀標籤，內嵌封面/歌詞大陣列 churn 令
    // heap 漲到 400MB+ 唔還。settable：刷新後原地更新指紋。
    public string? SourceStamp { get; set; }

    private System.Windows.Media.Imaging.BitmapImage? _coverThumb;
    public System.Windows.Media.Imaging.BitmapImage? CoverThumb
    {
        get => _coverThumb;
        set
        {
            if (_coverThumb == value) return;
            _coverThumb = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CoverThumb)));
        }
    }
    public string IndexText { get; set; } = "";
    public string AlbumIndexText { get; set; } = "";

    private string _currentMarkText = "▶";
    public string CurrentMarkText
    {
        get => _currentMarkText;
        set
        {
            if (_currentMarkText == value) return;
            _currentMarkText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentMarkText)));
        }
    }

    private string _coverDiag = "封面未載入";
    public string CoverDiag
    {
        get => _coverDiag;
        set
        {
            if (_coverDiag == value) return;
            _coverDiag = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CoverDiag)));
        }
    }

    public string RealPath
    {
        get
        {
            int i = Path.IndexOf("#cue:", StringComparison.Ordinal);
            return i >= 0 ? Path[..i] : Path;
        }
    }

    private string? _artistKey;
    // 舊版相鄰同歌手判定用主歌手：「A feat. B」「A/B」「A & B」
    // 都當 A，唔好 A 唱完即刻又 A feat. B 當唔同人。
    public string ArtistKey => _artistKey ??= PrimaryArtistKey(Artist);

    private static string PrimaryArtistKey(string? raw)
    {
        string a = (raw ?? "").Trim().ToLowerInvariant();
        foreach (string marker in new[]
                 { " feat. ", " feat ", " ft. ", " ft ", " featuring " })
        {
            int i = a.IndexOf(marker, StringComparison.Ordinal);
            if (i >= 0) a = a[..i];
        }
        int cut = a.IndexOfAny(new[] { '/', '&', '、', ',', ';', '+', '×' });
        if (cut >= 0) a = a[..cut];
        return a.Trim();
    }

    public string AlbumGroup =>
        string.IsNullOrWhiteSpace(Album) ? Artist : $"{Artist} – {Album}";
    public string Subtitle =>
        string.IsNullOrWhiteSpace(Album) ? Artist : $"{Artist} · {Album}";

    public string DurationText => FormatTime(DurationSecs);

    // 格式標籤（舊版清單右邊 FLAC 嗰個 box）：跟來源檔副檔名，
    // CUE 分曲用 RealPath 計，顯示實際音訊格式。
    public string FormatText
    {
        get
        {
            string ext = System.IO.Path.GetExtension(RealPath)
                .TrimStart('.').ToUpperInvariant();
            return ext;
        }
    }
    public Visibility FormatVisibility =>
        FormatText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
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

    private bool _isPlayingNow;
    public bool IsPlayingNow
    {
        get => _isPlayingNow;
        set
        {
            if (_isPlayingNow == value) return;
            _isPlayingNow = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPlayingNow)));
        }
    }

    private bool _isMultiSelected;
    // 專輯分組行冇 ListBoxItem 選取樣式，靠呢個旗顯示多選底色；
    // 真選取集合仍然係 TrackList.SelectedItems（兩種檢視共用）。
    public bool IsMultiSelected
    {
        get => _isMultiSelected;
        set
        {
            if (_isMultiSelected == value) return;
            _isMultiSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsMultiSelected)));
        }
    }

    private bool _isLiked;
    public bool IsLiked
    {
        get => _isLiked;
        set
        {
            if (_isLiked == value) return;
            _isLiked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLiked)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HeartText)));
        }
    }
    public string HeartText => _isLiked ? "♥" : "♡";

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


// 解碼跳過包裝：由頭讀、丟棄頭 N bytes 先出聲，位置報告 = 跳過量 + 已讀量。
// 唔依賴 MediaFoundation seek（實機三次跳轉失敗，CurrentTime/Position 設定後
// 播放位置不變），改為自己丟棄解碼數據，保證出聲位置係目標位置。
public sealed class SkipWaveStream : WaveStream
{
    private readonly WaveStream _inner;
    private long _skipRemaining;
    private readonly long _skipTotal;
    private long _readTotal;
    private readonly byte[] _scratch = new byte[262144];

    public SkipWaveStream(WaveStream inner, long skipBytes)
    {
        _inner = inner;
        int block = Math.Max(1, inner.WaveFormat.BlockAlign);
        _skipTotal = Math.Max(0, skipBytes - skipBytes % block);
        _skipRemaining = _skipTotal;
    }

    public override WaveFormat WaveFormat => _inner.WaveFormat;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _skipTotal + _readTotal;
        set { /* 跳轉靠重建管線，唔支援原地改位置 */ }
    }

    // 丟棄目標位置之前嘅解碼數據。seek 近結尾要丟棄近乎成首歌，
    // 必須喺背景線程做（見 StartPlaybackSkipAsync）；Read 入面只係
    // 保底，正常情況 PreSkip 已喺背景做完，呢度即刻返。
    public void PreSkip()
    {
        while (_skipRemaining > 0)
        {
            int want = (int)Math.Min(_scratch.Length, _skipRemaining);
            int got = _inner.Read(_scratch, 0, want);
            if (got <= 0) { _skipRemaining = 0; break; }
            _skipRemaining -= got;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        PreSkip();
        int read = _inner.Read(buffer, offset, count);
        _readTotal += read;
        return read;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}

public partial class MainWindow : Window
{
    private readonly List<Track> _all = new();
    private ObservableCollection<Track> _visible = new();
    private Dictionary<string, Track>? _byPath;
    private System.Windows.Threading.DispatcherTimer? _searchDebounce;
    private WaveOutEvent? _output;
    private WaveStream? _reader;
    private Track? _current;
    private bool _manualStop;
    private bool _seekDragging;
    private bool _volumeReady; // 初始化完成先准寫音量，免 XAML 預設值 80 覆寫存檔
    private double _seekFraction;
    private DateTime _seekSuppressUntil = DateTime.MinValue;
    private string _lastSeekRoute = "";
    // 右鍵嗰首嘅封面來源診斷（設定→診斷顯示，唔寫狀態列）。
    private Track? _lastCoverDiagTrack;
    private int _playbackGen; // 背景 seek 預備世代，過期結果丟棄
    private bool _seekPreparing; // 背景預備緊 seek 管線
    private bool _pendingAutoplay; // 預備期間用戶撳播放/暫停嘅意願
    private Track? _preparingTrack; // 背景預備緊邊首（_current 仲係舊嗰首）
    // 畫面顯示邊首：切歌背景預備期間即刻顯示新歌（底欄/全螢幕/
    // 接下來播放清單同撳掣同時換），唔等開檔完成先郁；音訊
    // _current 要等新管線 ready 換入先轉，舊歌播到嗰刻先停，
    // 撳下一首唔再靜一段等開檔。
    private Track? DisplayTrack => _preparingTrack ?? _current;
    private double? _pendingSeekSecs; // 預備期間用戶 seek 嘅目標，換入後套用
    private ThemePalette _theme = Themes.All[0];
    private List<string>? _navOrder; // null=全部歌曲；否則按清單本身次序
    private string _navTitle = "全部歌曲";
    // 目前播放清單 Id（導覽嗰陣存低）：同名清單唔可以用名搵，
    // 拖動/drop/移除/指示塊一律認 Id，名淨係顯示。
    private string? _navPlaylistId;

    // 目前清單（Id 優先，舊導覽紀錄冇 Id 先退回用名搵第一個）
    private (string Id, string Name, List<string> Paths) CurrentPlaylist()
    {
        if (_navPlaylistId != null)
        {
            var byId = _playlists.FirstOrDefault(p => p.Id == _navPlaylistId);
            if (byId.Id != null) return byId;
        }
        return _playlists.FirstOrDefault(p => p.Name == _navTitle);
    }

    // 可見次序合併返入原清單：可見嗰啲按新次序填返原位，
    // 非可見（不在庫/隱藏）保留原相對位置，唔好成批推去尾
    // 或者直接唔見咗（讚好拖動舊版就係咁刪走非可見項）。
    private static List<string> MergeVisibleOrder(
        List<string> original, List<string> visibleNewOrder)
    {
        var visibleSet = new HashSet<string>(visibleNewOrder,
            StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>(visibleNewOrder);
        var result = new List<string>(original.Count);
        foreach (string path in original)
            result.Add(visibleSet.Contains(path) && queue.Count > 0
                ? queue.Dequeue() : path);
        while (queue.Count > 0) result.Add(queue.Dequeue());
        return result;
    }
    private readonly List<(string Id, string Name, List<string> Paths)> _playlists = new();
    private List<Track> _queue = new(); // 目前播放所屬清單次序
    private bool _shuffle;
    // 隨機兩種行法（用戶定）：淨開隨機、循環關嗰陣下一首
    // 即時隨機——撳下一首嗰刻先即時抽一首，唔跟預先抽定嘅
    // 清單次序行；成份隨機清單淨係俾用戶睇後面啲歌隨機得
    // 啱唔啱，每次切歌重新抽過，唔係排好等住跟。只要開咗
    // 循環（全部或者單首）就播已隨機嘅 playlist——開隨機
    // 嗰刻洗好嗰份固定佇列沿住行、到尾繞返頭同一份次序，
    // 手動下一首唔再每下即時抽。單首循環自動播完照重播
    // 目前嗰首，淨係手動下一首沿 playlist 行下一格。
    // _shuffleQueue 就係嗰份已洗好嘅 playlist，即時模式唔用
    // 佢定下一首，但照維護（位置對準目前歌），中途開循環
    // 即刻接得上。_shuffleBase 係隨機跟邊批歌，
    // _shuffleRoundLens 切分輪次邊界（舊無限接輪遺留）。
    private List<Track> _shuffleQueue = new();
    private List<Track> _shuffleBase = new();
    private bool _shuffleBaseIsAll;
    private int _shufflePos = -1;
    private List<int> _shuffleRoundLens = new();
    private int _shuffleRoundIdx;
    private readonly HashSet<Track> _manualShuffleTracks = new();
    // 即時隨機嘅成份隨機清單：逐首即時抽（有放回、唔抽返
    // 前一首、有其他歌手避開同一主歌手，隔一首可以再抽返
    // 播過嘅）成份俾用戶睇後面啲歌隨機得啱唔啱。清單唔係
    // 播放次序：手動下一首撳嗰刻先即時抽（DrawInstantNextFresh，
    // 唔用清單第一首），每次切歌成份清單重新抽過，唔好逐首
    // 消費移位——跟住清單行用戶會覺得下一首唔係隨機，係預先
    // 排好。自動播完嗰首要用清單第一首：無縫/淡入淡出要提早
    // 預載 deck，嗰首係目前歌開始嗰陣即時抽定嘅。預載對照
    // 約 100ms 一次，唔可以 PeekNext 每叫一次就重抽。
    private List<Track> _instantUpcoming = new();
    private Track? _instantUpcomingFor;
    // 循環熄返嗰陣先 hold 住畫面顯示緊嗰份序列，唔即刻重抽
    // 成份打散佢：_instantUpcoming 嗰陣存嘅係循環 playlist
    // 目前位置之後嘅次序（繞返頭）。再隨機就撳下一首（嗰刻
    // 即時抽新一首、切歌後成份序列重新抽）；撳隨機掣永遠係
    // 直接熄隨機，唔可以先重抽一次。自然播完就沿 hold 住
    // 嗰份嘅第一首接（預載 deck 要提早定下一首），切咗歌
    // 之後同樣重新抽。其他切歌（揀歌/上一首去到另一首）
    // 都係切歌後重新抽，唔留住舊序列對住新歌。
    private bool _holdShuffleSequence;
    private int _repeatMode; // 0=關 1=全部 2=單首
    private readonly Random _rng = new();
    private List<string> _likedOrder = new();
    private readonly HashSet<string> _likedAdded = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _likedRemoved = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _timer;
    private readonly List<Track> _history = new(); // 實際播放歷史，上一首跟返轉
    private int _historyPos = -1;
    private EqSampleProvider? _eq;
    private NormalizeSampleProvider? _norm;
    private WaveOutEvent? _fadingOutput; // crossfade 中淡出緊嘅舊 deck
    private WaveStream? _fadingReader;
    // 每副 deck 自己嘅淡入淡出增益：唔可以用 WaveOut.Volume
    // 做 crossfade（同一程序兩副 WaveOut 共用工作階段音量，
    // 後寫覆寫先寫，舊歌一開始就俾壓冇聲，見 Audio.cs）。
    private FadeGainSampleProvider? _fadeGain;   // 目前 deck
    private FadeGainSampleProvider? _fadingGain; // 淡出緊舊 deck
    private DateTime _fadeStart;
    private double _fadeDuration;
    // 結尾自動下一首保底（見 Timer_TickCore）：略過結尾靜音將串流
    // 喺最後有聲位置截斷成 EOF，正常靠 PlaybackStopped 切歌；事件
    // 冇嚟/俾人吞咗嗰陣歌停喺度唔轉。計時器監察輸出已停、或者
    // 生成位置已到有聲結尾再等緩衝播完，照樣自動下一首。
    private WaveOutEvent? _endWatchOutput;
    private DateTime _endWatchDeadline = DateTime.MaxValue;
    private WaveOutEvent? _endWatchAdvancedOutput;
    // 播放中斷（例外）唔好當自然播完自動跳下一首：開淡入淡出嗰陣
    // 預載 deck 一出事就自動向前跳，撳上一首就會彈返去下一首。
    // 記低用戶手動揀嘅歌、邊副輸出出事、重試過邊首，例外嗰陣
    // 先用正常管線重試一次，唔得就停喺嗰首，唔向前彈。
    private Track? _manualNavTarget;
    private DateTime _manualNavAt = DateTime.MinValue;
    private WaveOutEvent? _failedOutput;
    private Track? _retryTrack;
    private DateTime _retryAt = DateTime.MinValue;
    private int _consecutivePlaybackFailures;
    private bool _outputFromPreloadDeck;
    private DateTime _outputStartedAt = DateTime.MinValue;
    private WaveOutEvent? _stoppedSeenOutput;
    private DateTime _stoppedSeenAt = DateTime.MinValue;
    private bool _settingsReady;
    private static MainWindow? _secondInstanceOwner;
    private static bool _secondInstanceHooked;

    public MainWindow()
    {
        _theme = Themes.LoadSaved();
        Themes.Apply(_theme, save: false);
        InitializeComponent();
        // 播放掣 shape morph 圖示喺 code 起 geometry，開機未播
        // 歌嗰陣 SyncPlayState 未行過，先定播放三角免空白掣。
        Motion.MorphPlayPause(PlayIcon, playing: false, immediate: true);
        _playIconState = false;
        ThemeButtonText.Text = $"主題：{_theme.Name}";
        // 注意：InitializeComponent 期間 XAML Value="80" 會觸發 ValueChanged，
        // 舊版即刻將 80 寫入設定檔覆寫存低嘅音量，之後讀返嚟永遠係 80，
        // 所以音量一直唔記低。_volumeReady 守住，初始化完先准寫。
        VolumeSlider.Value = Math.Clamp(AppSettings.GetDouble("volume", 80), 0, 100);
        _volumeReady = true;
        RestoreWindowBounds();
        TrackList.ItemsSource = _visible;
        InitLyricsPanel();
        InitQueuePanel();
        InitSettingsPanel();
        InitUiVersions();
        InitUiV17();
        InitFrameless();
        InitMotion();
        InitNavHistory();
        InitBatch20();
        InitWiring();
        // 第二次啟動帶檔案參數（檔案總管開歌/拖去圖標）：聚焦之餘
        // 將檔案加入音樂庫，舊版參數傳到嚟冇人用，淨係聚焦。
        // 安全模式會第二次建構 MainWindow，訂閱只做一次並指向最新
        // 嗰個實例，免半成品視窗都收到通知重複加檔。
        _secondInstanceOwner = this;
        if (!_secondInstanceHooked)
        {
            _secondInstanceHooked = true;
            App.SecondInstanceActivated += args =>
            {
                MainWindow? owner = _secondInstanceOwner;
                if (owner == null) return;
                owner.ShowMainWindow();
                var files = args.Where(a =>
                    File.Exists(a) || Directory.Exists(a)).ToList();
                if (files.Count > 0)
                    _ = owner.AddPathsToLibraryAsync(files);
            };
        }
        // 自訂背景/主色重開還原：舊版冇人喺啟動叫 ApplyAppearanceSettings，
        // 存咗都唔套用。要喺 InitUiVersions（Themes.Apply 覆寫主色）同
        // InitBatch20（設定頁建成）之後先套，watcher 負責之後即時變更。
        ApplyAppearanceSettings();
        HookSettingsWatcher();
        _shuffle = AppSettings.Get("shuffle") == "1";
        _repeatMode = Math.Clamp((int)AppSettings.GetDouble("repeatMode", 0), 0, 2);
        UpdateShuffleRepeatButtons();
        // 循環圖示定格返還原模式嘅姿勢（全部/單首掉轉咗、
        // 單首「1」出定），之後撳先由嗰度接住郁。
        Motion.SyncRepeatIcon(RepeatTopRotate, RepeatBottomRotate,
            RepeatOneBadge, RepeatOneBadgeScale, _repeatMode);
        // 33ms：進度條約 30fps 平滑，重工作下面節流返
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += Timer_Tick;
        _timer.Start();
        Loaded += (_, _) =>
        {
            // 每步獨立保護：一步拋例外唔好拖死成個啟動（之前 Loaded
            // 任一步衰都係視窗閃一閃就冇，冇任何訊息）。
            void Step(string name, Action action)
            {
                try { action(); }
                catch (Exception ex) { CrashLog.Write($"Loaded:{name}", ex); }
            }
            Step("LoadLibrary", LoadLibrary);
            Step("CoverClips", RefreshStaticCoverClips);
            Step("HookTrackListScroll", HookTrackListScroll);
            Step("StartPerfProbe", StartPerfProbe);
            // 整合初始化（SMTC COM/hook/系統匣）同更新檢查唔好同首幀
            // 渲染+音樂庫載入爭 UI 線程，延到背景優先級先做。
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                () => Step("InitIntegrations", InitIntegrations));
            Step("ScheduleSettingsPrewarm", ScheduleSettingsPrewarm);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                async () =>
                {
                    await System.Threading.Tasks.Task.Delay(3000);
                    await CheckForUpdatesAsync(manual: false);
                });
        };
        Closing += (_, _) =>
        {
            // 先真關迷你窗：佢平時 Hide 唔 Close，主窗關咗
            // 隱藏迷你窗仲吊住程序，重開捷徑只通知舊程序
            // Show 已關閉主窗，主畫面返唔到出嚟。
            OnMainWindowClosing();
            SaveWindowBounds();
            bool likedFlushed = FlushLikedFiles();
            bool savesFlushed = FlushNativeSaves();
            if (!likedFlushed || !savesFlushed)
                StatusText.Text =
                    "存檔未在限時內寫完，本次變更可能不會保留";
            AppSettings.Flush();
        };
        Closed += (_, _) =>
        {
            OnMainWindowClosed();
            StopPlayback(manual: true);
            DisposeIntegrations();
        };
    }


    private void RestoreWindowBounds()
    {
        double w = AppSettings.GetDouble("winWidth", 0);
        double h = AppSettings.GetDouble("winHeight", 0);
        if (w >= MinWidth && h >= MinHeight)
        {
            Width = Math.Min(w, SystemParameters.VirtualScreenWidth);
            Height = Math.Min(h, SystemParameters.VirtualScreenHeight);
        }
        // 記大細同最大化，但每次開置中（用戶要求），唔還原舊位置；
        // 舊位置只用嚟判斷上次喺邊個螢幕，置中嗰個螢幕範圍。
        double vsL = SystemParameters.VirtualScreenLeft;
        double vsT = SystemParameters.VirtualScreenTop;
        double vsW = SystemParameters.VirtualScreenWidth;
        double vsH = SystemParameters.VirtualScreenHeight;
        double savedLeft = AppSettings.GetDouble("winLeft", double.NaN);
        double savedTop = AppSettings.GetDouble("winTop", double.NaN);
        double centerX = double.IsNaN(savedLeft) ? vsL + vsW / 2 : savedLeft + Width / 2;
        double centerY = double.IsNaN(savedTop) ? vsT + vsH / 2 : savedTop + Height / 2;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Math.Clamp(centerX - Width / 2, vsL, Math.Max(vsL, vsL + vsW - Width));
        Top = Math.Clamp(centerY - Height / 2, vsT, Math.Max(vsT, vsT + vsH - Height));
        if (AppSettings.Get("winState") == "maximized")
            WindowState = WindowState.Maximized;
    }

    private void SaveWindowBounds()
    {
        AppSettings.Set("winState", WindowState == WindowState.Maximized ? "maximized" : "normal");
        // 最大化/最小化時存 RestoreBounds，唔好存全螢幕尺寸
        Rect b = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (b.Width >= MinWidth && b.Height >= MinHeight)
        {
            AppSettings.SetDouble("winLeft", b.Left);
            AppSettings.SetDouble("winTop", b.Top);
            AppSettings.SetDouble("winWidth", b.Width);
            AppSettings.SetDouble("winHeight", b.Height);
        }
    }

    // ---------- 音樂庫（只讀現有 library.db） ----------

    private async void LoadLibrary()
    {
        // async void 例外冇人接會冧成個程式：成段包 try/catch，
        // 載入失敗顯示狀態，程式照開（_libraryLoaded 保持 false，
        // 破壞性動作繼續俾佢擋住）。
        try { await LoadLibraryCoreAsync(); }
        catch (Exception ex)
        {
            StatusText.Text = $"載入音樂庫失敗：{ex.Message}";
        }
    }

    private async System.Threading.Tasks.Task LoadLibraryCoreAsync()
    {
        // DB 讀取+千幾次 File.Exists 喺背景做，開程式唔凍結介面
        StatusText.Text = "載入音樂庫中…";
        string? loadNote = null;
        string? migrationNote = null;
        _libraryMigrated = LibraryMigration.IsMigrated;
        if (_libraryMigrated)
        {
            // 已定格分家：只讀定格檔，完全唔讀舊 DB/overlay。
            var likedPaths = await LoadFrozenLibraryAsync();
            if (likedPaths == null)
            {
                loadNote = "音樂庫定格檔讀取失敗，已暫停存檔，"
                    + "請檢查資料夾後重新開啟";
                InitLikedFromFrozen(new List<string>());
            }
            else
            {
                // 讚好先初始化：CUE 變換入面會存檔，定格檔捕捉
                // 嗰陣 _likedOrder 要已經係定格嗰份，唔好寫空。
                InitLikedFromFrozen(likedPaths);
                bool cueChanged = ApplyCueLibraryTransforms();
                _byPath = null;
                CaptureSortBaseline();
                ApplySavedSortMode();
                // 變換可能換咗 Track 物件，讚好旗標跟返新物件。
                InitLikedFromFrozen(_likedOrder);
                if (cueChanged) SaveFrozenLibrary();
            }
        }
        else
        {
            string dbPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Music Player", "library.db");
            (List<Track> Tracks, List<(string Id, string Name, List<string> Paths)> Playlists) data
                = (new List<Track>(),
                   new List<(string Id, string Name, List<string> Paths)>());
            bool dbReadFailed = false;
            if (!File.Exists(dbPath))
            {
                // 冇舊 DB 都要載原生自己嘅音樂庫/清單（舊版直接 return，
                // 原生加嘅歌同清單成批唔見）。
                loadNote = "未找到舊版音樂庫，只載入原生音樂庫";
            }
            else
            {
                try
                {
                    data = await System.Threading.Tasks.Task.Run(() =>
                    {
                        try { return ReadTracks(dbPath, readOnly: true); }
                        catch
                        {
                            // WAL 只讀失敗：複製一份去暫存再讀，原檔完全唔掂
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
                            return ReadTracks(copyPath, readOnly: false);
                        }
                    });
                }
                catch (Exception ex)
                {
                    dbReadFailed = true;
                    loadNote = $"讀取舊版音樂庫失敗（{ex.Message}），只載入原生音樂庫";
                }
            }
            _all.Clear();
            _all.AddRange(data.Tracks);
            // 次序關鍵：先放 DB 清單、再 merge 原生 overlay。舊版 merge 完
            // 先 _playlists.Clear()+DB，自己存嘅清單俾自己清走。
            _playlists.Clear();
            _playlists.AddRange(data.Playlists);
            MergeNativeLibrary();
            // CUE 開關套用喺現有庫：舊整檔自動拆 / 總開關熄收返整檔。
            bool cueChanged = ApplyCueLibraryTransforms();
            if (cueChanged) SaveNativeLibrary();
            _byPath = null;
            ApplySavedOrder();
            CaptureSortBaseline();
            ApplySavedSortMode(); // 排序方式重開套用（舊版冇人叫）
            InitLiked();
            // 定格合併畫面：合併唔完整（舊 DB 讀唔到/overlay 損壞
            // 或暫時讀唔到）就唔定格，免將殘缺畫面定格分家。
            if (dbReadFailed || _nativeLibraryLoadFailed
                || _nativePlaylistsLoadFailed
                || _nativeLibraryCorrupt || _nativePlaylistsCorrupt)
            {
                migrationNote = "音樂庫搬移未完成，仍可繼續使用，"
                    + "下次開啟將再試";
            }
            else
            {
                StatusText.Text = "正在搬移音樂庫…";
                await System.Windows.Threading.Dispatcher.Yield(
                    System.Windows.Threading.DispatcherPriority.Background);
                migrationNote = await TryFreezeMergedLibraryAsync()
                    ? "音樂庫搬移完成"
                    : "音樂庫搬移未完成，仍可繼續使用，下次開啟將再試";
            }
        }
        _queue = new List<Track>(NavTracks());
        // 隨機狀態記低咗就要重建已洗好 playlist 同隨機跟邊批
        // 歌，唔好重開後跌返順序清單。載入完即重建。
        if (_shuffle) BuildShuffleQueue(_current);
        BuildPlaylistNav();
        BuildSidebarAlbums();
        ApplyFilter();
        UpdateNavSelection();
        _libraryLoaded = true;
        if (migrationNote != null)
            StatusText.Text = migrationNote;
        else if (loadNote != null && _all.Count == 0)
            StatusText.Text = loadNote;
        StartEmbeddedCueScan();
        // 自動掃描開關開咗先啟動掃已知資料夾（預設關，跟舊版）。
        _ = AutoScanKnownFoldersAsync();
    }

    private static (List<Track>, List<(string Id, string Name, List<string> Paths)>)
        ReadTracks(string dbPath, bool readOnly)
    {
        var tracks = new List<Track>();
        var playlists = new List<(string Id, string Name, List<string> Paths)>();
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
            SELECT path, title, artist, album, duration_secs, cue_start_secs, cue_end_secs,
                   cover_path, pinned_cover, lyrics_text, lyrics_offset
            FROM tracks
            ORDER BY COALESCE(sort_order, 9223372036854775807), COALESCE(added_at, 0), title
            """;
        using var reader = cmd.ExecuteReader();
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
            tracks.Add(new Track
            {
                Path = path,
                Title = title,
                Artist = artist,
                Album = album,
                SearchText = NormalizeForSearch($"{title} {artist} {album}"),
                DurationSecs = reader.IsDBNull(4) ? 0 : reader.GetDouble(4),
                CueStartSecs = reader.IsDBNull(5) ? null : reader.GetDouble(5),
                CueEndSecs = reader.IsDBNull(6) ? null : reader.GetDouble(6),
                CoverPath = reader.IsDBNull(7) ? null : reader.GetString(7),
                PinnedCover = reader.IsDBNull(8) ? null : reader.GetString(8),
                LyricsText = reader.IsDBNull(9) ? null : reader.GetString(9),
                LyricsOffset = reader.IsDBNull(10) ? null : reader.GetDouble(10),
                IsMissing = !File.Exists(realPath),
            });
        }
        try
        {
            using var pcmd = conn.CreateCommand();
            pcmd.CommandText = "SELECT p.id, p.name, pt.track_path FROM playlists p LEFT JOIN playlist_tracks pt ON pt.playlist_id = p.id ORDER BY p.name, pt.position";
            using var pr = pcmd.ExecuteReader();
            while (pr.Read())
            {
                string id = pr.GetString(0);
                string name = pr.IsDBNull(1) ? "" : pr.GetString(1);
                var entry = playlists.FirstOrDefault(p => p.Id == id);
                if (entry.Id == null) { entry = (id, name, new List<string>()); playlists.Add(entry); }
                if (!pr.IsDBNull(2)) entry.Paths.Add(pr.GetString(2));
            }
        }
        catch { /* 冇播放清單表就當冇 */ }
        return (tracks, playlists);
    }

    // 搜尋比對前統一正規化：全形/半形、unicode 組合字都對得上。
    // 歌名/歌手/專輯連括號內容一齊搜（用戶要求放返）；路徑唔搜，免資料夾名假命中。
    private static string NormalizeForSearch(string? text)
        => (text ?? "").Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant();

    private List<Track> NavTracks()
    {
        List<Track> list;
        if (_navOrder == null)
        {
            list = _all;
        }
        else
        {
            // 路徑對照表建一次重用，唔好每次篩選重建千幾項字典
            if (_byPath == null)
            {
                _byPath = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in _all) _byPath.TryAdd(t.Path, t);
            }
            list = new List<Track>(_navOrder.Count);
            foreach (string p in _navOrder)
                if (_byPath.TryGetValue(p, out var t)) list.Add(t);
        }
        // 同一 Path 重複出現（清單加咗兩次/舊資料重複行）會令
        // 同一個 Track 物件入 _visible 兩次，Recycling 虛擬化
        // 清單對 duplicate item 好脆弱，選取/容器回收易拋例外
        // 變 crash。同名唔同檔 Path 唔同，唔受影響照兩首顯示。
        {
            var seenPaths = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);
            bool hasDuplicate = false;
            foreach (var t in list)
                if (!seenPaths.Add(t.Path))
                {
                    hasDuplicate = true;
                    break;
                }
            if (hasDuplicate)
            {
                seenPaths.Clear();
                list = list.Where(t => seenPaths.Add(t.Path))
                    .ToList();
            }
        }
        // cueHideDuplicate：同一檔案已有 CUE 分曲嗰陣，隱藏重複嘅整檔行
        // （顯示+播放次序都隱藏，唔刪庫、唔郁清單引用，熄返即出返嚟）。
        if (!CueHideDuplicateSetting) return list;
        var realsWithSubs = new HashSet<string>(
            _all.Where(t => t.Path.Contains("#cue:")).Select(t => t.RealPath),
            StringComparer.OrdinalIgnoreCase);
        if (realsWithSubs.Count == 0) return list;
        return list.Where(t => t.Path.Contains("#cue:")
            || !realsWithSubs.Contains(t.RealPath)).ToList();
    }

    private void ApplyFilter()
    {
        // 搜尋/導覽/排序重篩唔好洗走選取：記低已選同錨點，
        // 篩完仲可見嗰啲還原，錨點唔可見就清走免 Shift 亂選。
        var prevSelected = TrackList.SelectedItems.Cast<Track>().ToList();
        string[] tokens = NormalizeForSearch(SearchBox.Text)
            .Split(new[] { ' ', '\t', '　' }, StringSplitOptions.RemoveEmptyEntries);
        // 一次過換成個集合，唔好逐行 Add 觸發千幾次集合通知重排版
        var filtered = new List<Track>();
        foreach (var t in NavTracks())
        {
            if (tokens.Length == 0 || tokens.All(tok => t.SearchText.Contains(tok)))
            {
                t.IndexText = (filtered.Count + 1).ToString();
                filtered.Add(t);
            }
        }
        _visible = new ObservableCollection<Track>(filtered);
        TrackList.ItemsSource = _visible;
        if (prevSelected.Count > 0)
        {
            var visibleSet = new HashSet<Track>(filtered);
            BatchSelectTracks(prevSelected.Where(visibleSet.Contains));
        }
        if (_selectionAnchor != null
            && !filtered.Contains(_selectionAnchor))
            SetSelectionAnchor(null);
        SyncXpSearchBox();
        int missing = _visible.Count(t => t.IsMissing);
        StatusText.Text = missing > 0
            ? $"{_visible.Count} 首歌曲（{missing} 首檔案不存在）"
            : $"{_visible.Count} 首歌曲";
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        PreloadCoversAround(0);
        RefreshMainView();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // 去抖：打字期間唔好每個字元重篩千幾首+重排清單，停低 180ms 先篩
        _searchDebounce ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(180),
        };
        _searchDebounce.Stop();
        _searchDebounce.Tick -= SearchDebounce_Tick;
        _searchDebounce.Tick += SearchDebounce_Tick;
        _searchDebounce.Start();
    }

    private void SearchDebounce_Tick(object? sender, EventArgs e)
    {
        _searchDebounce?.Stop();
        ApplyFilter();
    }

    // ---------- 播放 ----------

    // 歷史統一入口：封頂 500，PlayTrack/SwapToNext 共用，
    // 唔好一邊有封頂一邊無限增長。
    private void AddHistory(Track track)
    {
        if (_historyPos >= 0 && _historyPos < _history.Count
            && _history[_historyPos] == track) return;
        if (_historyPos < _history.Count - 1)
            _history.RemoveRange(_historyPos + 1, _history.Count - _historyPos - 1);
        _history.Add(track);
        while (_history.Count > 500) _history.RemoveAt(0);
        _historyPos = _history.Count - 1;
    }

    private void PlayTrack(Track track, bool recordHistory = true,
        bool manualNav = false)
    {
        if (manualNav)
        {
            _manualNavTarget = track;
            _manualNavAt = DateTime.UtcNow;
            _consecutivePlaybackFailures = 0;
            _retryTrack = null; // 用戶親手揀，提早停照俾重試一次
        }
        // 切歌將已洗好 playlist 位置對準呢首，唔重新洗牌；
        // 即時隨機清單喺 StartPlaybackAsync 撳掣嗰下即刻以
        // 新歌做頭成份重新抽（ShowTrackImmediately），唔等
        // 換入完成，呢度唔再重建多次清單。開循環就由
        // playlist 呢個位置繼續行。唔喺 playlist 先以佢做
        // 起點重新洗牌（AlignShuffleToTrack）。
        if (_shuffle) AlignShuffleToTrack(track);
        if (StartPlayback(track, track.CueStartSecs ?? 0, autoplay: true)
            && recordHistory)
            AddHistory(track);
    }

    // 用戶喺目前頁面揀歌：播放次序跟目前清單（播放清單本身次序／讚好／全部）。
    private void PlayFromVisible(Track track)
    {
        if (_visible.Contains(track))
        {
            // 同一批歌就唔好重新洗牌打亂已洗好 playlist；換咗
            // 清單（成員唔同）先按新清單以揀中嗰首做起點洗牌，
            // 即時隨機跟住新嗰批歌抽。
            bool sameBase = _shuffle
                && SameTrackSet(_visible, _shuffleBase);
            _queue = new List<Track>(_visible);
            if (_shuffle && !sameBase) BuildShuffleQueue(track);
        }
        PlayTrack(track, manualNav: true);
    }

    // 建立 reader/output 並由指定位置開始。seek 亦用呢條路：
    // MediaFoundationReader 播緊嗰陣改 Position/CurrentTime 喺實機唔生效
    // （beta1.1 直接設、beta1.2 暫停+byte 對齊都係撳位閃一下唔跳，異常仲被靜默吞），
    // 但未播之前設定始位置係 work 嘅（CUE 分曲就係咁播），所以跳轉改為
    // 拆走舊管線、重建新管線由目標位置播，唔再依賴播緊改位置。
    private bool StartPlayback(Track track, double startSecs, bool autoplay,
        bool useSkip = false, bool prepareInBackground = true,
        double initialGain = 1)
    {
        if (track.IsMissing)
        {
            StatusText.Text = $"檔案不存在，無法播放：{track.RealPath}";
            return false;
        }
        // 管線預備全部背景做：開檔、MediaFoundation 初始化、WaveOut Init
        // 預緩衝（seek 仲要解碼丟棄到目標，拉去最後幾秒即解近乎成首歌）
        // 舊版全部喺 UI 線程同步做，任何切歌/seek 都凍結介面。
        // 背景預備好先換入嚟播，UI 即刻返。無縫/crossfade 平時用
        // 背景預載好嘅 deck 換入（GaplessPreload.cs）；預載唔到嗰陣
        // SwapToNext fallback 傳 prepareInBackground:false 同步砌。
        if (prepareInBackground)
        {
            StartPlaybackAsync(track, startSecs, autoplay, useSkip);
            return true;
        }
        _playbackGen++; // 取消任何背景 seek 預備
        _seekPreparing = false;
        _preparingTrack = null;
        _pendingSeekSecs = null;
        // 同一首重播（單首循環/seek）：封面、歌詞、序列、Discord/SMTC
        // 封面都唔使重做，舊版每次重播同步解碼 512 封面+寫檔+重建歌詞
        // +捲序列，介面凍結幾秒。
        bool sameTrack = _current == track;
        StopPlayback(manual: true);
        try
        {
            _reader = AudioReaders.Create(track.RealPath, startSecs,
                out _lastSeekRoute);
            _outputFromPreloadDeck = false;
            _outputStartedAt = DateTime.UtcNow;
            // 音訊鏈三條路共用 BuildAudioChain（Wiring.cs）
            var built = BuildAudioChain(_reader.ToSampleProvider(), startSecs);
            _fxFront = built.Front;
            _norm = built.Norm;
            _eq = built.Eq;
            _fxBack = built.Back;
            _chainHead = built.Head;
            // 淡入嗰陣增益由 0 開始，Init/Play 之前定好，
            // 唔好全音量出咗一截先俾 UpdateFade 壓返。
            _fadeGain = new FadeGainSampleProvider(_chainHead)
            {
                Gain = (float)Math.Clamp(initialGain, 0, 1),
            };
            // 指定裝置 Init 失敗退回預設重試一次（見 PerfWarmup）
            _output = InitOutputWithFallback(
                Math.Clamp(AudioSettings.OutputDevice, -1,
                    Math.Max(-1, CachedDeviceCount() - 1)),
                (float)(VolumeSlider.Value / 100.0), _fadeGain);
            _output.PlaybackStopped += Output_PlaybackStopped;
            _manualStop = false;
            if (autoplay) _output.Play();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"播放失敗：{track.Title}（{ex.Message}）";
            StopPlayback(manual: true);
            return false;
        }
        FinishStartPlayback(track, autoplay, sameTrack);
        return true;
    }

    // 管線已就緒（_reader/_output 已換入）之後嘅 UI 更新，同步/背景共用。
    private void FinishStartPlayback(Track track, bool autoplay, bool sameTrack,
        bool uiAlreadyShown = false)
    {
        if (_current != null && _current != track)
        { _current.IsCurrent = false; _current.IsPlayingNow = false; }
        _current = track;
        _current.IsCurrent = true;
        _current.IsPlayingNow = autoplay;
        NowTitleText.Text = track.Title;
        NowArtistText.Text = track.Subtitle;
        NowCoverImage.Source = track.CoverThumb;
        // 撳掣嗰下已即刻顯示新歌/清單（ShowTrackImmediately）：
        // 換入完成唔再重播入場動畫、唔取消重載歌詞封面。
        if (!uiAlreadyShown)
        {
            SyncNowPlayingPanel(animate: !sameTrack);
            UpdateNowHeart();
        }
        if (!sameTrack)
        {
            if (!uiAlreadyShown)
            {
                _ = EnsureCoverAsync(track);
                _ = LoadLyricsAsync(track);
            }
            var nextForPreload = PeekNext(auto: true, out _);
            _ = PreloadNextLyricsAsync(nextForPreload);
            // 下一首封面一齊預載（入現有封面快取，封頂照舊）：
            // 切過去嗰陣封面即刻出，唔使等讀檔解碼。
            if (nextForPreload != null && nextForPreload != track)
                _ = EnsureCoverAsync(nextForPreload);
        }
        else
        {
            // 歌詞唔重載：清走舊高亮行，未唱到第一行之前唔好
            // 留住上一輪嗰行亮住；timer 會由頭高亮。
            ClearActiveLyricHighlight();
        }
        // 換入完成先係新歌真正開始嗰刻：歌詞已經載好就即刻
        // 按新歌實際位置 force 對位（前奏/純文字捲返頂、第一
        // 行已唱就置中第一行），唔受跟隨同步開關影響。舊版
        // 淨靠載入完成嗰下對位：詞載得快過換入嗰陣用舊歌
        // 時間置中去中段，換入後 timer 見 idx=-1 又唔捲頂，
        // 就停喺中段唔跳返開始。同一首由頭重播/單首循環/
        // seek 返開頭（位置近 0）一樣對位；seek 去中段唔
        // force，照 timer 跟隨平滑置中，唔搶用戶捲動。
        if (_lyricLinesTrackPath == track.Path
            && (!sameTrack || CurrentRelSecs() <= 1.0))
            UpdateActiveLyric(force: true);
        SyncPlayState(autoplay);
        if (_fxFront != null)
            ScheduleTrailingSilenceScan(track, _fxFront);
        UpdateFormatPill();
        if (!sameTrack) RefreshQueuePanel();
        UpdateIntegrations(trackChanged: !sameTrack);
        // 短歌/ seek 去尾：剩餘時間已入預載窗就即刻背景預備下一首，
        // 唔使等計時器下一個慢 tick。長歌未入窗，呢度只係對照。
        UpdateGaplessPreload();
        // 唔自動捲頁/選取下一首，畫面留喺原位，只更新播放中標示同底欄。
    }

    // 切歌撳掣嗰下即刻顯示新歌：底欄/全螢幕歌名封面、接下來
    // 播放清單（隨機成份重新抽）同撳下一首同時換，封面歌詞
    // 即刻開始載，唔等背景開檔完成先郁。音訊舊歌照播到新
    // 管線 ready 先停（StartPlaybackAsync），冇靜一段嘅 delay。
    private void ShowTrackImmediately(Track track, bool autoplay)
    {
        if (_current != null && _current != track)
        { _current.IsCurrent = false; _current.IsPlayingNow = false; }
        track.IsCurrent = true;
        track.IsPlayingNow = autoplay;
        NowTitleText.Text = track.Title;
        NowArtistText.Text = track.Subtitle;
        NowCoverImage.Source = track.CoverThumb;
        SyncNowPlayingPanel(animate: true);
        UpdateNowHeart();
        _ = EnsureCoverAsync(track);
        _ = LoadLyricsAsync(track);
        RefreshQueuePanel();
        TimeCurText.Text = FsTimeCurText.Text = Track.FormatTime(0);
        string dur = Track.FormatTime(track.DurationSecs);
        TimeDurText.Text = FsTimeDurText.Text = dur;
        SetSeekVisual(0);
        SyncPlayState(autoplay);
        if (_mini?.IsVisible == true) _mini.SyncFromMain();
    }

    // 新歌開唔到：畫面還原返舊歌（清單/歌名/封面/歌詞），
    // 舊歌冇停過就照播，唔好畫面新歌聲音舊歌對唔上。
    private void RestoreShownTrack(Track? previous, Track failed)
    {
        failed.IsCurrent = false;
        failed.IsPlayingNow = false;
        if (previous == null)
        {
            RefreshQueuePanel();
            SyncPlayState(false);
            return;
        }
        bool playing = _output?.PlaybackState == PlaybackState.Playing;
        previous.IsCurrent = true;
        previous.IsPlayingNow = playing;
        NowTitleText.Text = previous.Title;
        NowArtistText.Text = previous.Subtitle;
        NowCoverImage.Source = previous.CoverThumb;
        SyncNowPlayingPanel(animate: false);
        UpdateNowHeart();
        _ = EnsureCoverAsync(previous);
        _ = LoadLyricsAsync(previous);
        RefreshQueuePanel();
        SyncPlayState(playing);
        if (_mini?.IsVisible == true) _mini.SyncFromMain();
    }

    // 背景預備管線：建立 reader、WaveOut Init 預緩衝全部喺
    // 背景線程，UI 唔凍結。切去另一首嗰陣畫面/清單即刻換新歌，
    // 舊歌照播到新管線 ready 先停，撳下一首唔再靜一段等開檔；
    // 同一首 seek 先停舊管線。用戶再 seek/切歌會令世代過期，
    // 過期管線直接釋放唔換入。播唔播等換入 UI 線程先 Play，
    // 免播完事件喺換入之前發生而遺失。
    private async void StartPlaybackAsync(Track track, double startSecs, bool autoplay, bool useSkip)
    {
        bool sameTrack = _current == track;
        var previousTrack = _current;
        bool keepOldUntilReady = !sameTrack
            && _output != null && _reader != null;
        // 快速連撳：上一首預備中嗰首標示清走，唔好兩首一齊亮。
        if (_preparingTrack != null && _preparingTrack != track)
        {
            _preparingTrack.IsCurrent = false;
            _preparingTrack.IsPlayingNow = false;
        }
        int gen = ++_playbackGen;
        _seekPreparing = true;
        _preparingTrack = track;
        _pendingSeekSecs = null; // 新預備取代舊 seek 意願
        _pendingAutoplay = autoplay;
        if (keepOldUntilReady)
        {
            // 舊下一首預載失效、淡出中舊 deck 即停；目前 deck
            // 增益返 1 照播到換入嗰刻。
            InvalidateGaplessPreload();
            StopFadingDeck();
            if (_fadeGain != null) _fadeGain.Gain = 1;
        }
        else StopPlayback(manual: true);
        if (!sameTrack) ShowTrackImmediately(track, autoplay);
        // 設定喺 UI 線程先拎，背景唔掂 UI 控件
        float volume = (float)(VolumeSlider.Value / 100.0);
        int device = Math.Clamp(AudioSettings.OutputDevice, -1,
            Math.Max(-1, CachedDeviceCount() - 1));
        WaveStream? reader = null;
        string route = "";
        WaveOutEvent? output = null;
        NormalizeSampleProvider? norm = null;
        EqSampleProvider? eq = null;
        AudioFxFrontEnd? fxFront = null;
        AudioFxBackEnd? fxBack = null;
        ISampleProvider? chainHead = null;
        FadeGainSampleProvider? fadeGain = null;
        Exception? error = null;
        await System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                reader = AudioReaders.Create(track.RealPath, startSecs,
                    out route);
                // 同同步路同一條鏈：舊版呢度冇 AudioFx，變速/移調/
                // 混響/防削波/略過靜音平時播歌全部唔生效。
                var built = BuildAudioChain(
                    reader.ToSampleProvider(), startSecs);
                fxFront = built.Front;
                norm = built.Norm;
                eq = built.Eq;
                fxBack = built.Back;
                chainHead = built.Head;
                fadeGain = new FadeGainSampleProvider(chainHead);
                // 指定裝置 Init 失敗退回預設重試一次（見 PerfWarmup）
                output = InitOutputWithFallback(device, volume, fadeGain);
            }
            catch (Exception ex) { error = ex; }
        });
        if (gen != _playbackGen)
        {
            // 已被新 seek/切歌取代，釋放過期管線
            var staleOutput = output;
            var staleReader = reader;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try { staleOutput?.Dispose(); } catch { }
                try { staleReader?.Dispose(); } catch { }
            });
            return;
        }
        _seekPreparing = false;
        _preparingTrack = null;
        if (error != null || reader == null || output == null)
        {
            _pendingSeekSecs = null;
            StatusText.Text = $"播放失敗：{track.Title}（{error?.Message}）";
            try { output?.Dispose(); } catch { }
            try { reader?.Dispose(); } catch { }
            // 舊歌冇停過：畫面還原舊歌照播，唔好停低成個播放。
            if (!sameTrack)
                RestoreShownTrack(previousTrack, track);
            else SyncPlayState(false);
            return;
        }
        var oldOutput = keepOldUntilReady ? _output : null;
        var oldReader = keepOldUntilReady ? _reader : null;
        var oldGain = keepOldUntilReady ? _fadeGain : null;
        if (oldOutput != null)
            oldOutput.PlaybackStopped -= Output_PlaybackStopped;
        try
        {
        _reader = reader;
        _lastSeekRoute = route;
        _output = output;
        _norm = norm;
        _eq = eq;
        _fxFront = fxFront;
        _fxBack = fxBack;
        _chainHead = chainHead;
        _fadeGain = fadeGain;
        _manualStop = false;
        _outputFromPreloadDeck = false;
        _outputStartedAt = DateTime.UtcNow;
        // 預備期間改過嘅音量/EQ/正常化/音效即刻套用返
        _output.Volume = (float)(VolumeSlider.Value / 100.0);
        _norm?.SetEnabled(AudioSettings.Normalize);
        _eq?.Update(AudioSettings.EqGains(), AudioSettings.EqEnabled);
        ApplyAudioFxSettings(_fxFront, _fxBack, track);
        _output.PlaybackStopped += Output_PlaybackStopped;
        bool play = _pendingAutoplay;
        if (play) _output.Play();
        // 新歌出聲嗰刻先停舊歌：增益即刻 0 免重疊，釋放背景做。
        if (oldGain != null) oldGain.Gain = 0;
        if (oldOutput != null || oldReader != null)
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try { oldOutput?.Stop(); } catch { }
                try { oldOutput?.Dispose(); } catch { }
                try { oldReader?.Dispose(); } catch { }
            });
        _seekSuppressUntil = DateTime.Now.AddMilliseconds(250);
        FinishStartPlayback(track, play, sameTrack,
            uiAlreadyShown: !sameTrack);
        }
        catch (Exception ex)
        {
            // 換入中途失敗（Play/Finish 拋例外）：唔好留半換入
            // 狀態俾 dispatcher handler 吞咗之後假播放。清走
            // 管線欄位、停低狀態、顯示失敗，撳播放可以重試 _current。
            if (oldGain != null) oldGain.Gain = 0;
            if (oldOutput != null || oldReader != null)
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try { oldOutput?.Stop(); } catch { }
                    try { oldOutput?.Dispose(); } catch { }
                    try { oldReader?.Dispose(); } catch { }
                });
            _current = track;
            StopPlayback(manual: true);
            _fxFront = null; _fxBack = null; _norm = null; _eq = null;
            _chainHead = null; _fadeGain = null;
            _pendingSeekSecs = null;
            StatusText.Text = $"播放失敗：{track.Title}（{ex.Message}）";
            SyncPlayState(false);
            return;
        }
        // 預備期間用戶 seek 過：換入完成先套用去目標位置，
        // 播放/暫停意願跟 _pendingAutoplay，唔會變暫停。
        if (_pendingSeekSecs is double pendingSeek)
        {
            _pendingSeekSecs = null;
            if (Math.Abs(pendingSeek - startSecs) > 0.5)
                SeekTo(pendingSeek);
        }
    }

    private void StopPlayback(bool manual)
    {
        _manualStop = manual;
        // 切歌/seek 重建/關閉：舊下一首預載即刻失效，唔好之後
        // 誤用。無縫換入預載 deck 嗰條路唔經呢度（deck 已拎走）。
        InvalidateGaplessPreload();
        StopFadingDeck();
        var output = _output;
        var reader = _reader;
        _output = null;
        _reader = null;
        if (output == null && reader == null) return;
        if (output != null) output.PlaybackStopped -= Output_PlaybackStopped;
        // WaveOut Stop/Dispose 會等播放線程收尾，喺 UI 線程同步做
        // 係單首循環重播凍結主因之一；抽走引用後背景釋放。
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { output?.Stop(); } catch { /* 忽略停止時錯誤 */ }
            try { output?.Dispose(); } catch { }
            try { reader?.Dispose(); } catch { }
        });
    }

    private void Output_PlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (_manualStop) return;
        Dispatcher.BeginInvoke(() =>
        {
            // 過期 deck 嘅停止事件（用戶已切歌）唔好誤觸自動下一首。
            if (!ReferenceEquals(sender, _output)) return;
            // 切去新歌預備期間舊歌播完/出事：新歌就嚟換入，
            // 唔好自動再跳多一首搶走用戶撳嗰首。
            if (_seekPreparing && _preparingTrack != null
                && _preparingTrack != _current) return;
            if (e.Exception == null)
            {
                // 自然 EOF 但啱啱開始就停、離結尾仲遠：唔係播完，
                // 係預載 deck/結尾靜音截斷等提早 EOF。舊版照
                // AutoAdvanceOnce，成首歌俾跳過（開無縫換入預載
                // deck 之後先現形，熄無縫自然 EOF 都行預載接歌，
                // 所以熄咗都 keep 住）。重試同一首一次，唔跳歌。
                if (TryHandleEarlyStop()) return;
                _consecutivePlaybackFailures = 0;
                _retryTrack = null; // 自然播完：重試窗口唔好留俾下一首/單首循環
                AutoAdvanceOnce();
                return;
            }
            StatusText.Text =
                $"播放中斷：{e.Exception.GetType().Name} {e.Exception.Message}";
            // 例外中斷唔係自然播完：舊版照 AutoAdvanceOnce 向前跳，
            // 開淡入淡出用預載 deck 嗰陣一出事就跳歌，撳上一首去
            // 嗰首出事仲會即刻彈返去下一首，好似上一首掣調轉咗。
            // 早期出事（尤其預載 deck／用戶啱啱手動揀）先用正常
            // 管線重試同一首一次；重試都唔得、或者係手動揀嘅歌，
            // 就停喺嗰首俾用戶決定，唔向前彈。自動序列連續出事
            // 最多跳三首就停，唔好成個清單逐首跳晒。
            _failedOutput = _output;
            bool early = DateTime.UtcNow - _outputStartedAt
                < TimeSpan.FromSeconds(15);
            bool manualRecent = _current != null
                && _current == _manualNavTarget
                && DateTime.UtcNow - _manualNavAt < TimeSpan.FromSeconds(30);
            bool alreadyRetried = _current != null
                && _retryTrack == _current
                && DateTime.UtcNow - _retryAt < TimeSpan.FromSeconds(60);
            if (early && _current != null && !alreadyRetried
                && (_outputFromPreloadDeck || manualRecent))
            {
                _retryTrack = _current;
                _retryAt = DateTime.UtcNow;
                var track = _current;
                double cueStart = track.CueStartSecs ?? 0;
                double pos = Math.Max(cueStart, HeardAbsSecs() - 0.25);
                if (track.CueEndSecs is double cueEnd)
                    pos = Math.Min(pos, Math.Max(cueStart, cueEnd - 0.5));
                _failedOutput = null;
                StartPlayback(track, pos, autoplay: true);
                return;
            }
            if (manualRecent)
            {
                SyncPlayState(false);
                return;
            }
            if (++_consecutivePlaybackFailures >= 3)
            {
                SyncPlayState(false);
                return;
            }
            _failedOutput = null;
            AutoAdvanceOnce();
        });
    }

    // 提早停（啱啱開始、離有效結尾仲遠）唔當播完：用正常管線
    // 重試同一首一次；重試過都提早停就停喺嗰首俾用戶決定，
    // 唔好自動跳過成首。真短歌/短分曲（剩餘唔遠）唔受影響，
    // 照常自動下一首。回傳 true 表示已處理、唔好再推進。
    private bool TryHandleEarlyStop()
    {
        if (_current == null || _output == null) return false;
        if (DateTime.UtcNow - _outputStartedAt > TimeSpan.FromSeconds(3))
            return false;
        if (RemainingSourceSecs(out _, out double segment)
                is not double remaining
            || segment <= 5 || remaining <= 3)
            return false;
        _failedOutput = _output;
        bool alreadyRetried = _retryTrack == _current
            && DateTime.UtcNow - _retryAt < TimeSpan.FromSeconds(60);
        if (alreadyRetried)
        {
            StatusText.Text = $"播放提早中斷：{_current.Title}";
            SyncPlayState(false);
            return true;
        }
        _retryTrack = _current;
        _retryAt = DateTime.UtcNow;
        var track = _current;
        double cueStart = track.CueStartSecs ?? 0;
        double pos = Math.Max(cueStart, HeardAbsSecs() - 0.25);
        if (track.CueEndSecs is double cueEnd)
            pos = Math.Min(pos, Math.Max(cueStart, cueEnd - 0.5));
        _failedOutput = null;
        StartPlayback(track, pos, autoplay: true);
        return true;
    }

    // 自然播完自動下一首（事件/計時器保底共用）：有預載 deck 就
    // 即刻接上（無縫保底，唔使等背景開檔）；冇先行返舊路。
    // 同一副輸出只准推進一次：PlaybackStopped 同計時器保底邊個
    // 先到都得，另一個唔好再跳多一首；冇下一首嗰陣 PlayRelative
    // 會停低播放狀態，唔會俾計時器重複觸發。
    private void AutoAdvanceOnce()
    {
        if (_output == null
            || ReferenceEquals(_endWatchAdvancedOutput, _output))
            return;
        _endWatchAdvancedOutput = _output;
        _endWatchOutput = null;
        _endWatchDeadline = DateTime.MaxValue;
        if (TryAutoAdvanceWithPreload()) return;
        PlayRelative(1, auto: true);
    }

    // 結尾保底監察（計時器每 tick 叫）：回傳 true 表示已推進、
    // 呢個 tick 唔使再更新舊歌畫面。
    // 1) 輸出已停但播放狀態仲係播放中：EOF 事件冇嚟/俾吞咗，
    //    直接自動下一首（暫停係 Paused+播放狀態關，唔會誤觸；
    //    seek/切歌預備期間 _output 係 null 或者 _seekPreparing）。
    // 2) 略過結尾靜音：生成位置已到最後有聲位置（串流俾截斷、
    //    之後淨係播緊輸出緩衝入面嘅尾巴），等緩衝時長加寬限
    //    俾 PlaybackStopped 自然切歌；過咗都未切就自己推進。
    //    聽緊位置永遠差一個緩衝到唔到有聲結尾，唔可以淨用
    //    HeardAbsSecs() >= 結尾判，嗰樣永遠唔成立。
    private bool CheckEndWatchdog()
    {
        if (_current == null || _output == null || _seekPreparing
            || _manualStop || _fadingOutput != null || !IsPlayingState)
        {
            _endWatchOutput = null;
            _endWatchDeadline = DateTime.MaxValue;
            return false;
        }
        if (_output.PlaybackState == PlaybackState.Stopped)
        {
            // 例外中斷已決定停喺嗰首／重試，唔好俾保底又向前跳。
            if (ReferenceEquals(_failedOutput, _output)) return false;
            // 等 PlaybackStopped 事件先分類係自然播完定例外中斷：
            // 舊版計時器見輸出停就即刻自動下一首，事件未到已經跳咗，
            // 例外嗰陣一樣彈去下一首。事件真係俾吞咗，先喺寬限後保底。
            if (!ReferenceEquals(_stoppedSeenOutput, _output))
            {
                _stoppedSeenOutput = _output;
                _stoppedSeenAt = DateTime.UtcNow;
                return false;
            }
            if (DateTime.UtcNow - _stoppedSeenAt
                < TimeSpan.FromMilliseconds(600))
                return false;
            // 提早停離結尾仲遠：同 PlaybackStopped 一樣重試同一首，
            // 保底唔好搶先跳過成首。
            if (TryHandleEarlyStop()) return true;
            AutoAdvanceOnce();
            return true;
        }
        _stoppedSeenOutput = null;
        if (_output.PlaybackState != PlaybackState.Playing
            || _fxFront is not { SkipTrailingSilenceEnabled: true } front
            || !double.IsFinite(front.AudibleEndSeconds)
            || front.AudibleEndSeconds <= (_current.CueStartSecs ?? 0) + 1)
        {
            _endWatchOutput = null;
            _endWatchDeadline = DateTime.MaxValue;
            return false;
        }
        double end = front.AudibleEndSeconds;
        // 生成位置近似值（WSOLA 窗長/移調換算）容許 50ms 誤差；
        // 未到結尾（包括 seek 返轉頭、啱啱切歌）即刻解除監察。
        if (front.SourcePositionSeconds < end - 0.05)
        {
            _endWatchOutput = null;
            _endWatchDeadline = DateTime.MaxValue;
            return false;
        }
        if (!ReferenceEquals(_endWatchOutput, _output))
        {
            // 啱啱生成到結尾：尾巴仲喺輸出緩衝入面，等緩衝播完
            // （牆鐘 = 緩衝長度/速度）再加寬限，先唔截走最後尾巴。
            _endWatchOutput = _output;
            double bufferWallSecs = _output.DesiredLatency / 1000.0
                / Math.Max(0.1, EffectivePlaySpeed);
            _endWatchDeadline = DateTime.UtcNow
                .AddSeconds(bufferWallSecs + 0.35);
            return false;
        }
        if (DateTime.UtcNow < _endWatchDeadline) return false;
        AutoAdvanceOnce();
        return true;
    }

    // 即時隨機：淨開隨機、循環關嗰陣，下一首每首重新抽；
    // 開咗循環（全部/單首）就沿已洗好嘅 playlist 行，手動
    // 下一首唔再每下隨機抽。單首循環自動播完重播目前嗰首
    // 嗰條路喺 PeekNext(auto) 先處理，唔受呢度影響。
    private bool IsInstantShuffle => _shuffle && _repeatMode == 0;
    private bool IsPlaylistShuffle => _shuffle && _repeatMode > 0;

    private void ClearInstantUpcoming()
    {
        _instantUpcoming = new List<Track>();
        _instantUpcomingFor = null;
        _holdShuffleSequence = false;
    }

    private List<Track> ActiveOrder()
    {
        // 循環+隨機：已洗好嘅 playlist 就係播放次序，面板、
        // 預載、實際下一首全部沿同一份佇列行。即時隨機用成份
        // 即時抽清單（EnsureInstantUpcoming），唔經呢度定下一首。
        if (IsPlaylistShuffle)
        {
            SyncShuffleQueue();
            if (_shuffleQueue.Count > 0) return _shuffleQueue;
        }
        if (_queue.Count > 0) return _queue;
        return _all;
    }

    // 即時隨機逐首抽：喺隨機跟緊嗰批歌入面均勻抽一首，
    // 唔抽返前一首（得一首先重播佢），有其他歌手揀嗰陣
    // 避開同前一首同一主歌手（跟洗牌相鄰修復同一原則），
    // 唔推後最近播過嘅歌——抽中邊首就邊首，隔一首可以再
    // 抽返之前播過嘅，呢個就係「下一首 keep 住隨機」。
    // 略過伴奏開住嗰陣抽嗰陣已經避開伴奏，唔會抽中又俾
    // 略過邏輯跳走。
    private Track? DrawInstantAfter(
        Track? prev, List<Track> pool, bool multipleArtists,
        Track? exclude = null)
    {
        bool Eligible(Track t)
            => (pool.Count <= 1 || t != prev)
               && (pool.Count <= 2 || t != exclude)
               && !(CueSkipInstrumentalSetting
                    && IsCueInstrumental(t))
               && !(multipleArtists && prev != null
                    && prev.ArtistKey.Length > 0
                    && t.ArtistKey == prev.ArtistKey);
        // 拒絕抽樣：均勻抽中合資格嗰啲，唔使逐首砌候選清單
        // （成份清單千幾首，逐首過濾成個 pool 係 O(n^2) 配置）。
        for (int attempt = 0; attempt < 64; attempt++)
        {
            var cand = pool[_rng.Next(pool.Count)];
            if (Eligible(cand)) return cand;
        }
        var candidates = pool.Where(Eligible).ToList();
        return candidates.Count == 0
            ? null
            : candidates[_rng.Next(candidates.Count)];
    }

    // 即時隨機跟緊嗰批歌（有效、未刪走）同係咪多過一位歌手。
    private List<Track> InstantPool(out bool multipleArtists)
    {
        SyncShuffleQueue();
        var allSet = new HashSet<Track>(_all);
        var pool = _shuffleBase
            .Where(t => !t.IsMissing && allSet.Contains(t))
            .Distinct().ToList();
        multipleArtists = pool
            .Select(t => t.ArtistKey)
            .Where(a => a.Length > 0)
            .Distinct().Take(2).Count() > 1;
        return pool;
    }

    // 手動下一首真隨機：撳嗰刻先即時抽，唔用預先抽定清單嘅
    // 第一首（跟清單行就係預先排好，唔係 keep 住隨機），
    // 連清單第一首都避開，免抽中同一首望落似跟清單。
    // 快速連撳嗰陣目前歌未換入完成，以預備緊嗰首做前一首，
    // 唔會抽返啱啱撳去嗰首/同歌手。
    private Track? DrawInstantNextFresh()
    {
        var pool = InstantPool(out bool multipleArtists);
        if (pool.Count == 0) return null;
        if (pool.Count == 1) return pool[0];
        var prev = _preparingTrack ?? _current;
        var listHead = _instantUpcomingFor == _current
            && _instantUpcoming.Count > 0
            ? _instantUpcoming[0] : null;
        return DrawInstantAfter(prev, pool, multipleArtists,
            exclude: listHead);
    }

    // 維護成份即時隨機清單俾用戶睇：目前歌一換，成份清單
    // 重新逐首即時抽過，唔消費清單頭逐首移位（移位即係跟
    // 住預先排好嘅次序行）。刪走/移出嘅歌剔走，尾巴逐首
    // 即時抽補返到成份長度（目前歌加清單 = 隨機跟緊嗰批
    // 歌嘅首數）。清單第一首淨係自動播完嗰首（預載用），
    // 手動下一首唔跟佢。開咗循環唔經呢度，沿已洗好
    // playlist 行。
    private List<Track> EnsureInstantUpcoming(bool validate = true,
        Track? forTrack = null)
    {
        if (!IsInstantShuffle) return _instantUpcoming;
        // forTrack：切歌預備期間以新歌做清單頭即刻重抽，
        // 清單同撳掣同時換，唔等音訊換入先郁。
        var owner = forTrack ?? _current;
        if (_holdShuffleSequence)
        {
            // 切歌預備期間畫面歌係 _preparingTrack、音訊仲係
            // _current，預載對照以 _current 叫入嚟唔好當切咗
            // 歌清走 hold；換入完成 owner 對返先算。
            if (_instantUpcomingFor == owner
                || (_preparingTrack != null
                    && _instantUpcomingFor == _preparingTrack
                    && owner == _current))
            {
                // hold 住循環熄返嗰陣嘅序列：唔重抽、唔補尾、
                // 唔截短，淨剔走已移除/唔再喺隨機嗰批入面嘅
                // 歌，免顯示同預載到已刪走嗰首。第一首就係
                // 自然播完接嗰首，預載對照唔會令佢變。
                if (validate)
                {
                    var heldPool = new HashSet<Track>(
                        InstantPool(out _));
                    _instantUpcoming.RemoveAll(
                        t => t.IsMissing || !heldPool.Contains(t));
                }
                return _instantUpcoming;
            }
            // 切咗歌（下一首/揀歌/上一首去到另一首）：hold
            // 完結，照即時隨機成份重新抽過俾新歌。
            _holdShuffleSequence = false;
        }
        // 預載約 100ms 對照一次：目前歌冇換、清單頭有效就
        // 直接用返，唔使成份清單重驗/重砌 pool 集合；面板
        // 刷新同切歌嗰啲叫法先完整驗證刪走/移出嘅歌。
        if (!validate
            && _instantUpcomingFor == owner
            && _instantUpcoming.Count > 0
            && !_instantUpcoming[0].IsMissing)
            return _instantUpcoming;
        var pool = InstantPool(out bool multipleArtists);
        if (pool.Count <= 1)
        {
            ClearInstantUpcoming();
            return _instantUpcoming;
        }
        if (_instantUpcomingFor != owner)
        {
            // 切咗歌：舊清單成份作廢重新抽，唔留低跟住行。
            _instantUpcoming.Clear();
            _instantUpcomingFor = owner;
        }
        var poolSet = new HashSet<Track>(pool);
        _instantUpcoming.RemoveAll(
            t => t.IsMissing || !poolSet.Contains(t));
        int target = pool.Count - 1;
        if (_instantUpcoming.Count > target)
            _instantUpcoming.RemoveRange(
                target, _instantUpcoming.Count - target);
        while (_instantUpcoming.Count < target)
        {
            var prev = _instantUpcoming.Count > 0
                ? _instantUpcoming[^1] : owner;
            var drawn = DrawInstantAfter(
                prev, pool, multipleArtists);
            if (drawn == null) break;
            _instantUpcoming.Add(drawn);
        }
        return _instantUpcoming;
    }

    // 下一首（唔郁播放狀態）：crossfade/無縫預載同 PlayRelative
    // 共用同一邏輯，保證序列面板、預載、實際下一首一致。
    // 即時隨機自動下一首：清單第一首（目前歌開始嗰陣即時
    // 抽定，俾預載 deck 用；切歌後成份清單重新抽過）。
    // 手動下一首唔經呢度定，撳嗰刻 DrawInstantNextFresh
    // 即時抽。循環+隨機
    // 沿已洗好 playlist 行去
    // _shufflePos + 1、到尾繞返頭。endlessNewRound 係舊無限
    // 接輪遺留參數，而家永遠 false，保留俾呼叫方簽名。
    private Track? PeekNext(bool auto, out bool endlessNewRound)
    {
        endlessNewRound = false;
        if (_manualQueue.Count > 0) return _manualQueue[0];
        if (auto && _repeatMode == 2) return _current;
        if (IsInstantShuffle)
        {
            var upcoming = EnsureInstantUpcoming(validate: false);
            if (upcoming.Count > 0) return upcoming[0];
            // 得一首/全部都係要略過嘅伴奏：冇下一首俾自動
            // 推進就停，手動下一首重播目前嗰首。
            return auto ? null : _current;
        }
        if (_shuffle)
        {
            // 循環+隨機：播已隨機嘅 playlist，沿固定次序
            // 行、到尾繞返頭同一份次序，唔重新洗牌。快速連撳
            // 下一首嗰陣新歌仲預備緊、_current 仲係舊歌，要以
            // 畫面顯示緊嗰首（DisplayTrack）做起點行下一格，
            // 唔好對返舊歌令每下都由同一格重新計。
            SyncShuffleQueue();
            if (_shuffleQueue.Count == 0) return null;
            var baseTrack = DisplayTrack ?? _current;
            if (baseTrack != null
                && (_shufflePos < 0 || _shufflePos >= _shuffleQueue.Count
                    || _shuffleQueue[_shufflePos] != baseTrack))
                AlignShuffleToTrack(baseTrack);
            for (int step = 1; step <= _shuffleQueue.Count; step++)
            {
                int idx = (_shufflePos + step) % _shuffleQueue.Count;
                var cand = _shuffleQueue[idx];
                if (cand.IsMissing) continue;
                // cueSkipInstrumental 淨係自動推進略過；手動下一首
                // 照播（用戶明確想聽）。
                if (auto && CueSkipInstrumentalSetting
                    && IsCueInstrumental(cand))
                    continue;
                return cand;
            }
            return null;
        }
        // 手動下一首：如果之前按過上一首，沿歷史向前返
        if (!auto && _historyPos >= 0 && _historyPos < _history.Count - 1)
            return _history[_historyPos + 1];
        var order = ActiveOrder();
        if (order.Count == 0) return null;
        int idx2 = _current == null ? -1 : order.IndexOf(_current);
        for (int step = 0; step < order.Count; step++)
        {
            idx2++;
            if (idx2 >= order.Count)
            {
                // loopListAtEnd：清單播完自動由頭播（設定頁開關，
                // 舊版冇消費端）。唔開就跟循環模式：關=停。
                if (_repeatMode == 0 && auto
                    && AppSettings.Get("loopListAtEnd") != "1")
                    return null;
                idx2 = 0; // 全部循環行完由頭同一序列；手動下一首到尾都返頭
            }
            if (order[idx2].IsMissing) continue;
            if (auto && CueSkipInstrumentalSetting
                && IsCueInstrumental(order[idx2]))
                continue;
            return order[idx2];
        }
        return null;
    }

    private void PlayRelative(int delta, bool auto = false)
    {
        if (delta < 0)
        {
            // 上一首跟實際播放歷史返轉（隨機模式都係）
            if (_historyPos > 0)
            {
                _historyPos--;
                PlayTrack(_history[_historyPos], recordHistory: false,
                    manualNav: true);
                return;
            }
            var order = ActiveOrder();
            if (order.Count == 0) return;
            // 即時隨機上一首跟歷史，歷史到頭就重播目前嗰首，
            // 唔好繞去已洗好 playlist 尾嗰啲未播嘅歌扮上一首。
            // 開咗循環+隨機先沿 playlist 次序退返上一格。
            if (IsInstantShuffle && _current != null)
            {
                PlayTrack(_current, recordHistory: false,
                    manualNav: true);
                return;
            }
            if (IsPlaylistShuffle && DisplayTrack != null
                && (_shufflePos < 0
                    || _shufflePos >= _shuffleQueue.Count
                    || _shuffleQueue[_shufflePos] != DisplayTrack))
                AlignShuffleToTrack(DisplayTrack);
            int idx = IsPlaylistShuffle
                ? _shufflePos
                : _current == null ? 0 : order.IndexOf(_current);
            for (int step = 0; step < order.Count; step++)
            {
                idx--;
                if (idx < 0) idx = order.Count - 1;
                if (!order[idx].IsMissing)
                {
                    // 歷史到頭 wrap 去清單尾嗰步唔記入歷史：
                    // 記咗嘅話再撳上一首會沿歷史彈返 wrap 前
                    // 嗰首，兩首之間乒乓；唔記就繼續沿清單次序行。
                    PlayTrack(order[idx], recordHistory: false,
                        manualNav: true);
                    return;
                }
            }
            return;
        }
        // 手動下一首：如果啱啱撳過上一首，下一首先沿歷史向前
        // 返去啱啱嗰首（撤銷上一首）。即時隨機唔行歷史向前：
        // 下一首 keep 住隨機，撳嗰刻即時抽新一首，唔返去
        // 啱啱嗰首、唔跟預先抽定清單第一首。循環+隨機沿
        // playlist 行，位置 +1 就係下一首，唔俾歷史向前搶走
        // 改去第二首（歷史入面可能係即時隨機時期抽嘅歌）。
        // 手動佇列有歌嗰陣佢優先，唔俾歷史/隨機搶。
        if (!auto && !IsInstantShuffle && !IsPlaylistShuffle
            && _manualQueue.Count == 0
            && _historyPos >= 0 && _historyPos < _history.Count - 1)
        {
            _historyPos++;
            PlayTrack(_history[_historyPos], recordHistory: false,
                manualNav: !auto);
            return;
        }
        // hold 住序列嗰陣撳下一首就係再隨機嗰下：hold 完結，
        // 嗰刻即時抽新一首（連 hold 序列第一首都避開，唔跟
        // 住行），切歌後成份序列重新抽。自然播完唔經呢度，
        // 沿 hold 序列第一首接、切歌後先重新抽。
        if (!auto && IsInstantShuffle && _manualQueue.Count == 0)
            _holdShuffleSequence = false;
        var next = !auto && IsInstantShuffle
                && _manualQueue.Count == 0
            ? DrawInstantNextFresh() ?? _current
            : PeekNext(auto, out _);
        if (next == null)
        {
            if (auto) SyncPlayState(false);
            return;
        }
        // 有預載好嘅下一首 deck 就即刻換入（手動下一首/自動下一首
        // 都係），唔使等背景開檔；SwapToNext 自己消費手動佇列、
        // 對準隨機佇列位置、記歷史。deck 唔啱身份/未砌好就照
        // 舊路，佇列消費喺下面做返，唔好兩邊都消費。
        if (!auto) { _manualNavTarget = next; _manualNavAt = DateTime.UtcNow; }
        if (SwapToNext(next, wantFade: false, remainingSource: 0,
                EffectivePlaySpeed, requirePreloaded: true,
                manual: !auto))
            return;
        if (_manualQueue.Count > 0 && _manualQueue[0] == next)
            ConsumeManualQueue();
        PlayTrack(next, manualNav: !auto);
    }

    // ---------- 已隨機 playlist（開循環用） ----------
    // 開隨機嗰刻將目前清單一次過洗牌生成一份 playlist，播緊
    // 嗰首做起點唔切走。淨開隨機、循環關嗰陣下一首即時抽、
    // 唔跟呢份次序行（見 PeekNext/EnsureInstantUpcoming），
    // 但 playlist 照維護、位置對準目前歌；開咗循環（全部/
    // 單首）就沿呢份次序行、到尾繞返頭，唔重新洗牌。
    // 閂咗隨機再開先生成新一份。
    // 洗牌質素跟舊版：真隨機均勻排列、唔推後最近播過、相鄰
    // 同一主歌手交換修復。

    private static bool SameTrackSet(
        IEnumerable<Track> a, IEnumerable<Track> b)
    {
        var setA = new HashSet<Track>(a.Where(t => !t.IsMissing));
        var setB = new HashSet<Track>(b.Where(t => !t.IsMissing));
        return setA.SetEquals(setB);
    }

    private void NormalizeShuffleRounds()
    {
        if (_shuffleRoundLens.Sum() != _shuffleQueue.Count)
        {
            _shuffleRoundLens = _shuffleQueue.Count > 0
                ? new List<int> { _shuffleQueue.Count }
                : new List<int>();
            _shuffleRoundIdx = 0;
        }
        if (_shuffleRoundIdx < 0) _shuffleRoundIdx = 0;
        if (_shuffleRoundIdx >= _shuffleRoundLens.Count)
            _shuffleRoundIdx = Math.Max(0, _shuffleRoundLens.Count - 1);
    }

    private (int Start, int End) ShuffleRoundBounds(int idx)
    {
        NormalizeShuffleRounds();
        int start = 0;
        for (int i = 0; i < idx && i < _shuffleRoundLens.Count; i++)
            start += _shuffleRoundLens[i];
        int len = idx >= 0 && idx < _shuffleRoundLens.Count
            ? _shuffleRoundLens[idx] : 0;
        return (start, start + len);
    }

    private int ShuffleRoundIndexAt(int pos)
    {
        NormalizeShuffleRounds();
        if (pos < 0 || _shuffleRoundLens.Count == 0) return 0;
        int start = 0;
        for (int i = 0; i < _shuffleRoundLens.Count; i++)
        {
            if (pos < start + _shuffleRoundLens[i]) return i;
            start += _shuffleRoundLens[i];
        }
        return _shuffleRoundLens.Count - 1;
    }

    private void UpdateShuffleRoundIdxFromPos()
    {
        if (_shufflePos < 0 || _shuffleRoundLens.Count == 0) return;
        _shuffleRoundIdx = ShuffleRoundIndexAt(_shufflePos);
    }

    private void SetShuffleSingleRound()
    {
        _shuffleRoundLens = _shuffleQueue.Count > 0
            ? new List<int> { _shuffleQueue.Count }
            : new List<int>();
        _shuffleRoundIdx = 0;
    }

    // 按 keep(track, pos) 過濾佇列，同步重算輪次邊界同位置。
    // 目前位置嗰首被剔走嗰陣，位置退去佢前面一格，下一首
    // 就係原本跟住佢嗰首，唔跳返佇列頭。
    private void FilterShuffleQueue(Func<Track, int, bool> keep)
    {
        NormalizeShuffleRounds();
        var segOfPos = new List<int>(_shuffleQueue.Count);
        for (int seg = 0; seg < _shuffleRoundLens.Count; seg++)
            for (int i = 0; i < _shuffleRoundLens[seg]; i++)
                segOfPos.Add(seg);
        var kept = new List<Track>(_shuffleQueue.Count);
        var newLens = _shuffleRoundLens.Select(_ => 0).ToList();
        int oldPos = _shufflePos;
        int newPos = -1;
        int keptBeforePos = 0;
        for (int pos = 0; pos < _shuffleQueue.Count; pos++)
        {
            if (!keep(_shuffleQueue[pos], pos)) continue;
            if (pos < oldPos) keptBeforePos++;
            if (pos == oldPos) newPos = kept.Count;
            kept.Add(_shuffleQueue[pos]);
            if (pos < segOfPos.Count) newLens[segOfPos[pos]]++;
        }
        _shuffleQueue = kept;
        _shuffleRoundLens = newLens.Where(n => n > 0).ToList();
        _shufflePos = newPos >= 0 ? newPos : keptBeforePos - 1;
        if (_shufflePos >= _shuffleQueue.Count)
            _shufflePos = _shuffleQueue.Count - 1;
        UpdateShuffleRoundIdxFromPos();
    }

    private void InsertIntoShuffleRound(
        int insertAt, int seg, List<Track> tracks)
    {
        if (tracks.Count == 0) return;
        NormalizeShuffleRounds();
        if (_shuffleRoundLens.Count == 0)
        {
            _shuffleRoundLens = new List<int> { 0 };
            seg = 0;
        }
        if (seg < 0 || seg >= _shuffleRoundLens.Count)
            seg = _shuffleRoundIdx;
        insertAt = Math.Clamp(insertAt, 0, _shuffleQueue.Count);
        _shuffleQueue.InsertRange(insertAt, tracks);
        _shuffleRoundLens[seg] += tracks.Count;
        if (insertAt <= _shufflePos) _shufflePos += tracks.Count;
        UpdateShuffleRoundIdxFromPos();
    }

    // 開循環：捨棄預接嘅未來輪次同之前輪次，淨返本輪
    // 隨機次序循環，唔重新洗牌、唔跟原本次序。
    private bool TruncateShuffleToCurrentRound()
    {
        NormalizeShuffleRounds();
        UpdateShuffleRoundIdxFromPos();
        if (_shuffleRoundLens.Count <= 1) return false;
        var (start, end) = ShuffleRoundBounds(_shuffleRoundIdx);
        _shuffleQueue = _shuffleQueue.GetRange(start, end - start);
        if (_shufflePos >= 0) _shufflePos -= start;
        SetShuffleSingleRound();
        return true;
    }

    // 真隨機：Fisher-Yates 均勻洗牌，再修復相鄰同一主歌手。
    // keepFirst 保留做佇列頭；avoidFirst 唔做新一輪第一首，
    // 洗完其餘先隨機插返去唔同歌手鄰居之間。
    private List<Track> ShuffleTracks(
        List<Track> baseTracks, Track? keepFirst, Track? avoidFirst)
    {
        var rest = baseTracks.Where(t => t != keepFirst).ToList();
        Track? insertLater = null;
        if (avoidFirst != null && rest.Count > 1
            && rest.Contains(avoidFirst))
        {
            insertLater = avoidFirst;
            rest.RemoveAll(t => t == avoidFirst);
        }
        for (int i = rest.Count - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (rest[i], rest[j]) = (rest[j], rest[i]);
        }
        var seq = new List<Track>(rest.Count
            + (keepFirst != null ? 1 : 0)
            + (insertLater != null ? 1 : 0));
        if (keepFirst != null) seq.Add(keepFirst);
        seq.AddRange(rest);

        var distinctArtists = new HashSet<string>(
            seq.Select(t => t.ArtistKey).Where(a => a.Length > 0));
        if (distinctArtists.Count > 1)
        {
            int firstMovable = keepFirst != null ? 1 : 0;
            string ArtistAtAfterSwap(int pos, int i, int j)
                => (pos == i ? seq[j]
                    : pos == j ? seq[i] : seq[pos]).ArtistKey;
            bool SwapKeepsClean(int i, int j)
            {
                foreach (int pos in new[]
                         { i - 1, i, i + 1, j - 1, j, j + 1 })
                {
                    if (pos <= 0 || pos >= seq.Count) continue;
                    string a = ArtistAtAfterSwap(pos, i, j);
                    if (a.Length > 0
                        && a == ArtistAtAfterSwap(pos - 1, i, j))
                        return false;
                }
                return true;
            }
            for (int i = 1; i < seq.Count; i++)
            {
                string cur = seq[i].ArtistKey;
                if (cur.Length == 0 || cur != seq[i - 1].ArtistKey)
                    continue;
                int found = -1;
                for (int attempt = 0; attempt < 96
                     && seq.Count - firstMovable > 1; attempt++)
                {
                    int j = firstMovable
                        + _rng.Next(seq.Count - firstMovable);
                    if (j == i || seq[j].ArtistKey == cur) continue;
                    if (SwapKeepsClean(i, j)) { found = j; break; }
                }
                if (found < 0)
                {
                    for (int j = firstMovable; j < seq.Count; j++)
                    {
                        if (j == i || seq[j].ArtistKey == cur) continue;
                        if (SwapKeepsClean(i, j)) { found = j; break; }
                    }
                }
                if (found >= 0)
                    (seq[i], seq[found]) = (seq[found], seq[i]);
            }
        }

        if (insertLater != null)
        {
            string avoidArtist = insertLater.ArtistKey;
            bool CleanInsertAt(int pos)
            {
                string prev = seq[pos - 1].ArtistKey;
                string? next = pos < seq.Count
                    ? seq[pos].ArtistKey : null;
                return prev != avoidArtist && next != avoidArtist;
            }
            int insertAt = seq.Count;
            for (int attempt = 0; attempt < 96; attempt++)
            {
                int pos = 1 + _rng.Next(seq.Count);
                if (CleanInsertAt(pos)) { insertAt = pos; break; }
            }
            if (insertAt == seq.Count && !CleanInsertAt(insertAt))
            {
                for (int pos = 1; pos <= seq.Count; pos++)
                    if (CleanInsertAt(pos)) { insertAt = pos; break; }
            }
            seq.Insert(insertAt, insertLater);
        }
        return seq;
    }

    private void BuildShuffleQueue(Track? first, Track? avoidFirst = null)
    {
        var baseTracks = _queue.Where(t => !t.IsMissing).ToList();
        bool baseIsAll = baseTracks.Count == 0
            || (_navOrder == null && SameTrackSet(baseTracks, _all));
        if (baseTracks.Count == 0)
            baseTracks = _all.Where(t => !t.IsMissing).ToList();
        if (first != null && !first.IsMissing
            && !baseTracks.Contains(first) && _all.Contains(first))
        {
            // 目前歌唔喺睇緊/播放緊嘅清單：跟舊版用成個歌庫
            // 洗牌，唔好令目前嗰首跌出佇列。
            baseTracks = _all.Where(t => !t.IsMissing).ToList();
            baseIsAll = true;
        }
        _shuffleBase = new List<Track>(baseTracks);
        _shuffleBaseIsAll = baseIsAll;
        _manualShuffleTracks.Clear();
        _shuffleQueue = ShuffleTracks(baseTracks, first, avoidFirst);
        _shufflePos = first != null ? 0 : -1;
        SetShuffleSingleRound();
        // 跟邊批歌/起點變咗，成份即時隨機清單作廢重抽。
        ClearInstantUpcoming();
    }

    // 舊無限隨機滾動佇列（預接下一輪洗牌）：即時隨機有自己
    // 成份清單之後唔再需要，開循環又係沿同一份 playlist
    // 繞返頭，所以而家永遠唔接輪；保留函數同輪次結構俾
    // 還原/同步邏輯用，唔好再喺度加返接輪行為。
    private bool EnsureEndlessShuffleQueue(bool force = false)
    {
        if (!_shuffle || _repeatMode != 0 || IsInstantShuffle
            || _shuffleQueue.Count == 0 || _shuffleBase.Count < 2)
            return false;
        NormalizeShuffleRounds();
        if (_shufflePos > 200)
        {
            int trim = _shufflePos - 100;
            _shuffleQueue.RemoveRange(0, trim);
            _shufflePos -= trim;
            int left = trim;
            while (left > 0 && _shuffleRoundLens.Count > 0)
            {
                int take = Math.Min(left, _shuffleRoundLens[0]);
                _shuffleRoundLens[0] -= take;
                left -= take;
                if (_shuffleRoundLens[0] == 0)
                {
                    _shuffleRoundLens.RemoveAt(0);
                    if (_shuffleRoundIdx > 0) _shuffleRoundIdx--;
                }
            }
            UpdateShuffleRoundIdxFromPos();
        }
        int remaining = _shuffleQueue.Count - 1 - _shufflePos;
        int threshold = Math.Min(_shuffleBase.Count, 20);
        if (!force && remaining >= threshold) return false;
        var allSet = new HashSet<Track>(_all);
        var baseValid = _shuffleBase
            .Where(t => !t.IsMissing && allSet.Contains(t)).ToList();
        if (baseValid.Count < 2) return false;
        var cycle = ShuffleTracks(
            baseValid, null, _shuffleQueue[^1]);
        if (cycle.Count == 0) return false;
        _shuffleQueue.AddRange(cycle);
        _shuffleRoundLens.Add(cycle.Count);
        return true;
    }

    // 佇列同歌庫/清單同步：刪走嘅歌剔走；新加入屬於原本
    // 清單嘅歌排入本輪尾，唔重新洗牌打亂排好嘅次序。
    // syncBaseMembership 用喺清單成員真係改咗嗰陣（清單編輯、
    // 拖放加入目前清單）；平時淨同步成個歌庫嗰種 base。
    private void SyncShuffleQueue(bool syncBaseMembership = false)
    {
        if (!_shuffle) return;
        if (_shuffleQueue.Count == 0)
        {
            if (_all.Any(t => !t.IsMissing))
                BuildShuffleQueue(_current);
            return;
        }
        var allSet = new HashSet<Track>(_all);
        List<Track>? source = syncBaseMembership
            ? _queue.Where(t => !t.IsMissing).ToList()
            : _shuffleBaseIsAll
                ? _all.Where(t => !t.IsMissing).ToList()
                : null;
        var sourceSet = source == null
            ? null : new HashSet<Track>(source);
        FilterShuffleQueue((t, pos) =>
            pos == _shufflePos
            || _manualShuffleTracks.Contains(t)
            || (allSet.Contains(t)
                && (sourceSet == null || sourceSet.Contains(t))));
        if (source != null && sourceSet != null)
        {
            _shuffleBase.RemoveAll(t =>
                !sourceSet.Contains(t) && t != _current
                && !_manualShuffleTracks.Contains(t));
            var inBase = new HashSet<Track>(_shuffleBase);
            var newTracks = source
                .Where(t => !inBase.Contains(t))
                .Distinct().ToList();
            if (newTracks.Count > 0)
            {
                int roundEnd = ShuffleRoundBounds(_shuffleRoundIdx).End;
                InsertIntoShuffleRound(
                    roundEnd, _shuffleRoundIdx, newTracks);
                _shuffleBase.AddRange(newTracks);
            }
            if (syncBaseMembership)
                _shuffleBaseIsAll = _navOrder == null
                    && SameTrackSet(source, _all);
        }
        if (_repeatMode > 0) TruncateShuffleToCurrentRound();
        EnsureEndlessShuffleQueue();
    }

    // 將佇列位置對準呢首：經下一首嚟嘅係位置 +1 嗰個出現；
    // 自己揀嘅揀最接近目前位置嗰個出現（滾動佇列同一首會喺
    // 唔同輪出現，唔好用 IndexOf 跳返上一輪）；唔喺佇列先
    // 以佢做起點重新洗牌。
    private void AlignShuffleToTrack(Track track)
    {
        SyncShuffleQueue();
        if (_shuffleQueue.Count == 0)
        {
            BuildShuffleQueue(track);
            return;
        }
        if (_shufflePos >= 0 && _shufflePos < _shuffleQueue.Count
            && _shuffleQueue[_shufflePos] == track)
        {
            EnsureEndlessShuffleQueue();
            return;
        }
        int best = -1;
        int bestDist = int.MaxValue;
        for (int i = 0; i < _shuffleQueue.Count; i++)
        {
            if (_shuffleQueue[i] != track) continue;
            int dist = _shufflePos < 0 ? i : Math.Abs(i - _shufflePos);
            // 距離一樣優先揀前面嗰個（下一首候選），唔退返上一首。
            if (dist < bestDist
                || (dist == bestDist && i > _shufflePos && best < _shufflePos))
            {
                best = i;
                bestDist = dist;
            }
        }
        if (best >= 0)
        {
            _shufflePos = best;
            UpdateShuffleRoundIdxFromPos();
            EnsureEndlessShuffleQueue();
            return;
        }
        // 唔喺凍結序列入面：插入目前位置，唔好成份重新洗牌
        // 打散用戶認可咗嘅次序；之後照沿原序列行。
        int insertAt = _shufflePos >= 0
            ? Math.Min(_shufflePos + 1, _shuffleQueue.Count) : 0;
        _shuffleQueue.Insert(insertAt, track);
        if (!_shuffleBase.Contains(track)) _shuffleBase.Add(track);
        _shufflePos = insertAt;
        SetShuffleSingleRound();
    }

    // 新增至佇列：循環+隨機先插入已洗好 playlist 目前
    // 位置之後（原本喺 playlist 其他位置嘅先剔走再插入唔
    // 重複）；即時隨機同閂隨機一樣入手動佇列，播晒手動嗰啲
    // 先跟隨機清單/原本次序。回傳實際排入首數。
    private int AddToQueueNext(List<Track> tracks)
    {
        var valid = tracks.Where(t => !t.IsMissing).ToList();
        if (valid.Count == 0) return 0;
        if (!_shuffle || IsInstantShuffle)
        {
            _manualQueue.AddRange(valid);
            InvalidateGaplessPreload();
            RefreshQueuePanel();
            return valid.Count;
        }
        SyncShuffleQueue();
        if (_shuffleQueue.Count == 0) BuildShuffleQueue(_current);
        var idSet = new HashSet<Track>(valid);
        FilterShuffleQueue((t, pos) =>
            pos == _shufflePos || !idSet.Contains(t));
        int insertAt = _shufflePos < 0
            ? 0
            : Math.Min(_shufflePos + 1, _shuffleQueue.Count);
        var toInsert = valid.Where(t => t != _current).ToList();
        InsertIntoShuffleRound(insertAt, _shuffleRoundIdx, toInsert);
        _shuffleBase.RemoveAll(t =>
            idSet.Contains(t) && t != _current);
        foreach (var t in toInsert)
        {
            _manualShuffleTracks.Add(t);
            if (!_shuffleBase.Contains(t)) _shuffleBase.Add(t);
        }
        InvalidateGaplessPreload();
        RefreshQueuePanel();
        return toInsert.Count;
    }

    private void ClearShuffleQueue()
    {
        _shuffleQueue = new List<Track>();
        _shuffleBase = new List<Track>();
        _shuffleBaseIsAll = false;
        _shufflePos = -1;
        _shuffleRoundLens = new List<int>();
        _shuffleRoundIdx = 0;
        _manualShuffleTracks.Clear();
        ClearInstantUpcoming();
    }

    // 離開循環 playlist（循環關/閂隨機）嗰陣，之前插入 playlist
    // 目前位置之後、仲未播嘅手動佇列歌要攞返入手動佇列，
    // 唔好一切模式就唔見咗用戶排好嘅下一首。手動插入嗰批
    // 係連續排喺目前位置之後，淨攞嗰段連續嘅；已經播過/
    // 散落其他位置嘅標記唔當未播手動佇列。
    private void ExtractManualShuffleToQueue()
    {
        if (_manualQueue.Count > 0 || _shufflePos < 0) return;
        for (int i = _shufflePos + 1; i < _shuffleQueue.Count; i++)
        {
            var t = _shuffleQueue[i];
            if (!_manualShuffleTracks.Contains(t)) break;
            if (!t.IsMissing) _manualQueue.Add(t);
        }
    }

    // ArtistKey 已快取主歌手，洗牌修復比較唔再逐次配置字串。
    private static bool SameArtist(Track a, Track b)
        => a.ArtistKey.Length > 0 && a.ArtistKey == b.ArtistKey;

    private void ShuffleButton_Click(object sender, RoutedEventArgs e)
    {
        // 隨機掣永遠只做開/關切換。循環熄返 hold 住序列嗰陣
        // 都係一撳直接熄隨機，唔先重抽序列，免要撳多一下先熄到。
        _shuffle = !_shuffle;
        AppSettings.Set("shuffle", _shuffle ? "1" : "0");
        InvalidateGaplessPreload(); // 下一首跟新次序，舊預載唔啱用
        if (_shuffle)
        {
            if (_queue.Count == 0) _queue = new List<Track>(_all);
            BuildShuffleQueue(_current);
            // 開隨機之前排入嘅手動佇列：循環開住就插入
            // 已洗好 playlist 目前位置之後；即時隨機就留返
            // 手動佇列優先播，播晒先再抽。
            if (_manualQueue.Count > 0)
            {
                var manual = new List<Track>(_manualQueue);
                _manualQueue.Clear();
                AddToQueueNext(manual);
            }
        }
        else
        {
            // 閂隨機丟棄 playlist，之後跟返原本歌單次序，由
            // 目前歌曲喺原本歌單嘅位置繼續行。循環開住嗰陣
            // 插入 playlist 未播嘅手動歌先攞返入手動佇列。
            if (_repeatMode > 0) ExtractManualShuffleToQueue();
            ClearShuffleQueue();
        }
        UpdateShuffleRepeatButtons();
        if (ShuffleButton.Content is FrameworkElement shuffleIcon)
            Motion.Pop(shuffleIcon, _shuffle ? 1.18 : 1.08);
        // 撳開隨機即刻開佇列面板：開循環睇到成份已洗好
        // playlist，即時隨機睇到成份即時抽嘅隨機清單。
        if (_shuffle) SetRightPanel("queue");
        else RefreshQueuePanel();
    }

    private void RepeatButton_Click(object sender, RoutedEventArgs e)
    {
        int wasRepeatMode = _repeatMode;
        // 開循環之前先影低畫面顯示緊嗰份即時隨機序列：用戶
        // 望到啱先撳循環，循環要跟嗰份，唔係跟開隨機嗰陣
        // 另外洗好、從來冇顯示過嘅 playlist。改模式之後
        // EnsureInstantUpcoming 就唔再補齊，所以要喺度 snapshot。
        Track? freezeOwner = null;
        List<Track>? freezeSeen = null;
        if (_shuffle && wasRepeatMode == 0)
        {
            freezeOwner = DisplayTrack ?? _current;
            freezeSeen = EnsureInstantUpcoming(
                forTrack: freezeOwner).ToList();
        }
        _repeatMode = (_repeatMode + 1) % 3;
        AppSettings.SetDouble("repeatMode", _repeatMode);
        InvalidateGaplessPreload(); // 循環規則變咗，下一首可能唔同
        // 入循環 playlist 先作廢成份即時隨機清單，改沿
        // playlist 行；單首返循環關唔即刻重新抽，下面影低
        // 目前序列 hold 住先。全部同單首之間切換同一份
        // playlist，唔作廢、唔重新洗牌。
        if ((wasRepeatMode == 0) != (_repeatMode == 0))
            ClearInstantUpcoming();
        if (_shuffle)
        {
            bool frozeSeen = false;
            if (wasRepeatMode == 0 && _repeatMode > 0
                && freezeSeen is { Count: > 0 })
            {
                // 將顯示緊嘅序列凍結成循環 playlist：即時清單
                // 有放回抽取會有重複/漏歌，去重保留首次出現
                // 次序（用戶望到嘅相對次序唔變），漏咗嘅按舊
                // playlist 次序補喺尾，全部循環先播得齊。
                var pool = InstantPool(out _);
                var seq = new List<Track>();
                var inSeq = new HashSet<Track>();
                if (freezeOwner != null && !freezeOwner.IsMissing)
                {
                    seq.Add(freezeOwner);
                    inSeq.Add(freezeOwner);
                }
                foreach (var t in freezeSeen)
                    if (!t.IsMissing && inSeq.Add(t)) seq.Add(t);
                foreach (var t in _shuffleQueue)
                    if (!t.IsMissing && pool.Contains(t)
                        && inSeq.Add(t)) seq.Add(t);
                foreach (var t in pool)
                    if (inSeq.Add(t)) seq.Add(t);
                if (seq.Count > 0)
                {
                    _shuffleQueue = seq;
                    _shufflePos = freezeOwner != null ? 0 : -1;
                    _manualShuffleTracks.Clear();
                    SetShuffleSingleRound();
                    frozeSeen = true;
                }
            }
            if (!frozeSeen
                && (_shuffleQueue.Count == 0
                    || (_current != null
                        && !_shuffleQueue.Contains(_current))))
            {
                if (_queue.Count == 0) _queue = new List<Track>(_all);
                BuildShuffleQueue(_current);
            }
            if (wasRepeatMode == 0 && _repeatMode > 0)
            {
                // 中途開循環：沿凍結咗嘅顯示序列行；冇序列可
                // 凍結先沿已洗好 playlist 本輪次序，唔重新
                // 洗牌。即時模式排入嘅手動佇列插入目前位置
                // 之後跟住播（面板本身都係手動行先）。
                if (!frozeSeen) TruncateShuffleToCurrentRound();
                if (_manualQueue.Count > 0)
                {
                    var manual = new List<Track>(_manualQueue);
                    _manualQueue.Clear();
                    AddToQueueNext(manual);
                }
            }
            else if (wasRepeatMode > 0 && _repeatMode == 0)
            {
                // 離開循環返即時隨機：插入 playlist 未播
                // 嘅手動歌攞返入手動佇列優先，播晒先再抽。
                ExtractManualShuffleToQueue();
                // 熄返循環先 hold 住當前序列，唔即刻重抽成份
                // 打散佢：影低 playlist 目前位置之後嘅次序
                // （繞返頭，同熄之前面板顯示一致，手動佇列
                // 嗰啲唔重複入序列）。再隨機等撳下一首先發生；
                // 撳隨機掣就直接熄隨機，唔會先 random 多一下。
                var holdOwner = DisplayTrack ?? _current;
                int holdIdx = holdOwner != null
                    ? _shuffleQueue.IndexOf(holdOwner) : -1;
                var held = (holdIdx >= 0
                        ? _shuffleQueue.Skip(holdIdx + 1)
                            .Concat(_shuffleQueue.Take(holdIdx))
                        : _shuffleQueue.Where(t => t != holdOwner))
                    .Where(t => !t.IsMissing
                        && !_manualQueue.Contains(t))
                    .ToList();
                if (held.Count > 0)
                {
                    _instantUpcoming = held;
                    _instantUpcomingFor = holdOwner;
                    _holdShuffleSequence = true;
                }
            }
        }
        UpdateShuffleRepeatButtons();
        // 跟 preview v4：上下箭嘴順時針掉轉/返正位、「1」
        // 右上角彈出縮走，唔再成個圖示 pop 一下。
        Motion.AnimateRepeatIcon(RepeatTopRotate, RepeatBottomRotate,
            RepeatOneBadge, RepeatOneBadgeScale,
            wasRepeatMode, _repeatMode);
        RefreshQueuePanel();
    }

    private void UpdateShuffleRepeatButtons()
    {
        if (_uiVersion == 2)
        {
            // WMP 金屬圓掣 active 樣照舊版：淺藍漸變底＋深藍圖示
            ShuffleButton.Background = _shuffle ? XpActiveMetal() : Metal();
            ShuffleButton.Foreground = B(_shuffle ? "#0831D9" : "#245EDB");
            RepeatButton.Background = _repeatMode > 0 ? XpActiveMetal() : Metal();
            RepeatButton.Foreground = B(_repeatMode > 0 ? "#0831D9" : "#245EDB");
        }
        else
        {
            ShuffleButton.ClearValue(Button.BackgroundProperty);
            RepeatButton.ClearValue(Button.BackgroundProperty);
            // 全螢幕入面 active 色跟封面主題色，同播放掣/進度
            // 一致；退出全螢幕還原主畫面主題色（SetFullscreen
            // 會再叫呢度）。
            string activeBrush = _fullscreen
                ? "PlayerAccentBrush" : "AccentBrush";
            ShuffleButton.SetResourceReference(Button.ForegroundProperty,
                _shuffle ? activeBrush : "MutedBrush");
            RepeatButton.SetResourceReference(Button.ForegroundProperty,
                _repeatMode > 0 ? activeBrush : "MutedBrush");
        }
        ShuffleButton.ToolTip = _shuffle ? "隨機播放：開" : "隨機播放：關";
        // 「1」同箭嘴姿勢由 Motion.Sync/AnimateRepeatIcon 管，
        // 呢度唔掂，免轉主題/介面/撳隨機嗰陣打斷進行中嘅
        // 循環 motion 或者令「1」跳出跳入。
        RepeatButton.ToolTip = _repeatMode switch
        {
            1 => "循環：全部",
            2 => "循環：單首",
            _ => "循環：關",
        };
    }

    // ---------- 讚好 ----------
    // 舊 DB「讚好的歌曲」清單只讀匯入；原生版增刪存自己檔案
    // （liked-added.txt / liked-removed.txt），唔改舊 library.db。

    private static string NativeDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native");

    // 舊版讚好清單固定 Id "liked-songs"（名「讚好的歌曲」）。
    // 唔可以用 Name.Contains("讚好") 認：用戶自訂清單名含「讚好」
    // 會俾當讚好來源兼喺側欄消失。Id 對唔到先退回精確名。
    private (string Id, string Name, List<string> Paths)?
        LegacyLikedPlaylist()
    {
        foreach (var p in _playlists)
            if (p.Id == "liked-songs") return p;
        foreach (var p in _playlists)
            if (p.Name == "讚好的歌曲") return p;
        return null;
    }

    private bool _likedInitialized; // InitLiked 之前唔准寫讚好檔（會寫空）

    private void InitLiked()
    {
        _likedAdded.Clear();
        _likedRemoved.Clear();
        foreach (string p in ReadPathFile("liked-added.txt")) _likedAdded.Add(p);
        foreach (string p in ReadPathFile("liked-removed.txt")) _likedRemoved.Add(p);
        var old = LegacyLikedPlaylist();
        _likedOrder = new List<string>();
        foreach (string p in old?.Paths ?? new List<string>())
            if (!_likedRemoved.Contains(p) && !_likedOrder.Contains(p, StringComparer.OrdinalIgnoreCase))
                _likedOrder.Add(p);
        foreach (string p in _likedAdded)
            if (!_likedOrder.Contains(p, StringComparer.OrdinalIgnoreCase))
                _likedOrder.Add(p);
        // 拖動排過嘅讚好次序（liked-order.txt）優先，冇記錄嘅排尾。
        var savedOrder = ReadPathFile("liked-order.txt");
        if (savedOrder.Count > 0)
        {
            var rank = new Dictionary<string, int>(
                StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < savedOrder.Count; i++)
                rank.TryAdd(savedOrder[i], i);
            _likedOrder = _likedOrder
                .Select((p, i) => (p, i))
                .OrderBy(x => rank.TryGetValue(x.p, out int r)
                    ? r : int.MaxValue)
                .ThenBy(x => x.i)
                .Select(x => x.p)
                .ToList();
        }
        var likedSet = new HashSet<string>(_likedOrder, StringComparer.OrdinalIgnoreCase);
        foreach (var t in _all) t.IsLiked = likedSet.Contains(t.Path);
        _likedInitialized = true;
        UpdateNowHeart();
    }

    private static List<string> ReadPathFile(string name)
    {
        try
        {
            string p = Path.Combine(NativeDataDir, name);
            if (File.Exists(p))
                return File.ReadAllLines(p).Where(l => l.Trim().Length > 0).ToList();
        }
        catch { }
        return new List<string>();
    }

    // 讚好三檔串行寫：舊版每次 Task.Run 直接寫原檔，快速連撳
    // 並發互寫、舊快照可以蓋新快照，寫到一半閂程式仲留半截檔。
    // 而家入隊定序逐個寫，每檔暫存+換名原子寫；Closing 同步 flush。
    private readonly object _likedSaveLock = new();
    private System.Threading.Tasks.Task _likedSaveChain =
        System.Threading.Tasks.Task.CompletedTask;

    private void SaveLikedFiles()
    {
        if (!_likedInitialized) return; // 未載入就寫會用空集合蓋走舊檔
        if (_libraryMigrated)
        {
            // 定格後讚好存入定格檔，liked-*.txt 唔再寫。
            SaveFrozenLibraryInBackground();
            return;
        }
        string[] added = _likedAdded.ToArray();
        string[] removed = _likedRemoved.ToArray();
        string[] order = _likedOrder.ToArray();
        lock (_likedSaveLock)
        {
            _likedSaveChain = _likedSaveChain.ContinueWith(
                _ => WriteLikedFiles(added, removed, order),
                System.Threading.Tasks.TaskScheduler.Default);
        }
    }

    private static void WriteLikedFiles(
        string[] added, string[] removed, string[] order)
    {
        try
        {
            Directory.CreateDirectory(NativeDataDir);
            WriteLinesAtomic("liked-added.txt", added);
            WriteLinesAtomic("liked-removed.txt", removed);
            WriteLinesAtomic("liked-order.txt", order);
        }
        catch { }
    }

    private static void WriteLinesAtomic(string name, string[] lines)
        => AtomicFile.WriteAllLines(
            Path.Combine(NativeDataDir, name), lines);

    // 閂程式前同步等排隊中嘅寫檔完成（再入隊一次最新狀態，
    // 保證最後狀態一定寫到）。UI 線程等背景寫，唔會死鎖。
    private bool FlushLikedFiles()
    {
        if (!_likedInitialized) return true;
        SaveLikedFiles();
        System.Threading.Tasks.Task chain;
        lock (_likedSaveLock) chain = _likedSaveChain;
        try
        {
            if (chain.Wait(TimeSpan.FromSeconds(5))) return true;
            CrashLog.Write("FlushLikedFiles 逾時（5 秒），"
                + "讚好存檔未寫完就關閉", null);
            return false;
        }
        catch (Exception ex)
        {
            CrashLog.Write("FlushLikedFiles 失敗", ex);
            return false;
        }
    }

    private void ToggleLiked(Track track)
    {
        if (track.IsLiked)
        {
            track.IsLiked = false;
            _likedAdded.Remove(track.Path);
            _likedRemoved.Add(track.Path);
            _likedOrder.RemoveAll(p => string.Equals(p, track.Path, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            track.IsLiked = true;
            _likedRemoved.Remove(track.Path);
            _likedAdded.Add(track.Path);
            if (!_likedOrder.Contains(track.Path, StringComparer.OrdinalIgnoreCase))
                _likedOrder.Add(track.Path);
        }
        SaveLikedFiles();
        if (_likedCountText != null)
            _likedCountText.Text = _likedOrder.Count.ToString("N0");
        UpdateNowHeart();
        if (_navTitle == "讚好過的歌曲")
        {
            _navOrder = new List<string>(_likedOrder);
            ApplyFilter();
        }
    }

    private void UpdateNowHeart()
    {
        if (DisplayTrack?.IsLiked == true)
        {
            var red = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xD6, 0x45, 0x45));
            NowHeartButton.Foreground = red;
            NowHeartPath.Fill = red;
        }
        else
        {
            NowHeartButton.SetResourceReference(
                Button.ForegroundProperty, "MutedBrush");
            NowHeartPath.Fill = System.Windows.Media.Brushes.Transparent;
        }
        NowHeartButton.ToolTip = DisplayTrack?.IsLiked == true
            ? "從「讚好過的歌曲」移除" : "加入「讚好過的歌曲」";
    }

    private void NowHeartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        ToggleLiked(_current);
        // 讚好彈一下做 feedback，取消細啲，唔誇張
        Motion.Pop(NowHeartPath, _current.IsLiked ? 1.3 : 1.12);
    }

    private void RowHeartButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.DataContext is Track t)
        {
            ToggleLiked(t);
            if (b.Content is FrameworkElement icon)
                Motion.Pop(icon, t.IsLiked ? 1.3 : 1.12);
        }
        e.Handled = true;
    }


    // 右鍵歌行：狀態列顯示封面來源/失敗原因，方便截圖診斷。
    // 同時記低右鍵嗰首做選單目標：舊版選單用 SelectedItem，
    // 右鍵未選中嘅行會對另一首歌操作（移除/釘封面中錯歌）。
    internal Track? _contextTrack;

    private void TrackList_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        // 專輯曲目行右鍵先喺行 Border 處理，再冒泡到 AlbumList：
        // 嗰次跳過，免重複；標題區冇行處理，靠 AlbumList 呢次。
        if (sender == AlbumList
            && e.OriginalSource is FrameworkElement rfe
            && rfe.DataContext is Track)
            return;
        if (e.OriginalSource is FrameworkElement fe && fe.DataContext is Track t)
        {
            _contextAlbumTracks = null;
            _contextTrack = t;
            // 右鍵嗰行唔喺選取入面就選佢（跟正常軟件行為）；
            // 已多選就保留多選，選單對成批操作。清單同專輯
            // 分組共用同一選取集合，兩邊都要同步：之前淨係
            // 清單 sender 先選，專輯嗰邊右鍵未選中嘅歌，選單
            // 目標係嗰首、畫面高亮仲係舊選取，睇落好似選單
            // 會對舊嗰批操作（同一個位嘅 bug 喺專輯嗰邊）。
            if (!TrackList.SelectedItems.Contains(t))
            {
                TrackList.SelectedItems.Clear();
                TrackList.SelectedItem = t;
                SetSelectionAnchor(t);
                SyncMultiSelectedVisual();
            }
            // 封面來源係純診斷：記低俾設定→診斷顯示（讀返
            // CoverDiag 現值，重試完自動更新），唔寫狀態列。
            _lastCoverDiagTrack = t;
            RetryCover(t); // 右鍵即強制重試（刪 thumb 重掃來源）
        }
        else if (e.OriginalSource is FrameworkElement afe
            && afe.DataContext is AlbumBlock block)
        {
            // 右鍵專輯標題/封面區：成張專輯做選單目標，唔好用
            // 上次右鍵嗰首（stale _contextTrack 會加錯歌）。
            _contextAlbumTracks = new List<Track>(block.Tracks);
            _contextTrack = block.Tracks.FirstOrDefault();
            // 選取跟返選單目標：成張專輯高亮（同左鍵撳標題
            // 全選一樣），唔好選單對成張專輯操作、畫面仲
            // 高亮住之前選嗰批歌。已經啱啱選晒呢張就唔重選，
            // 免無謂 SelectionChanged 同錨點俾洗走。
            bool exactlyAlbum = block.Tracks.Count > 0
                && TrackList.SelectedItems.Count == block.Tracks.Count
                && block.Tracks.All(
                    tr => TrackList.SelectedItems.Contains(tr));
            if (!exactlyAlbum)
            {
                BatchSelectTracks(block.Tracks);
                SetSelectionAnchor(block.Tracks.FirstOrDefault(),
                    block.Tracks.LastOrDefault());
            }
            StatusText.Text =
                $"已選取專輯「{block.Album}」共 {block.Tracks.Count} 首歌曲";
        }
        else
        {
            // 右鍵空白位（唔係歌行、唔係專輯區塊）：清走上次
            // 選單目標，唔好喺空白位開選單都對住 stale 嗰首/
            // 嗰張專輯操作。選取本身保留，ContextTracks 會
            // 用返目前選取（冇選取就唔操作）。
            _contextAlbumTracks = null;
            _contextTrack = null;
        }
    }

    // 專輯封面右鍵選單（模板入面嗰個兩項選單）閂咗就清走
    // 成批目標：佢唔經 BuildTrackContextMenu，之前冇 Closed
    // 清理，右鍵封面之後再右鍵空白位，選單仲會用返嗰張
    // 專輯做目標（stale）。標題/歌行嗰個選單本身有 Closed
    // 清理，封面呢個要補返同一手。
    private void AlbumCoverContextMenu_Closed(
        object sender, RoutedEventArgs e)
        => _contextAlbumTracks = null;

    // ---------- 播放序列（接下來播放） ----------
    // 顯示真實播放次序：隨機用洗牌佇列，否則目前清單次序；
    // 目前歌標示，撳歌跳播（唔改次序）。同歌詞面板互斥，共用右欄。

    public sealed class QueueItem : INotifyPropertyChanged
    {
        public Track Track { get; init; } = null!;
        private string _posText = "";
        public string PosText
        {
            get => _posText;
            set
            {
                if (_posText == value) return;
                _posText = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PosText)));
            }
        }
        private string _subText = "";
        public string SubText
        {
            get => _subText;
            set
            {
                if (_subText == value) return;
                _subText = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SubText)));
            }
        }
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
    }

    private List<QueueItem> _queueItems = new();
    private QueueItem? _queueCurrentItem;
    private bool _queueVisible;

    private void InitQueuePanel()
    {
        QueueList.ItemsSource = _queueItems;
        _queueVisible = false; // 序列喺全螢幕覆蓋層，開機唔自動開
        RefreshQueuePanel();
    }

    // 右欄互斥：歌詞/播放序列/收起，記住選擇。
    private void SetRightPanel(string panel, bool save = true)
    {
        if (panel == "queue")
        {
            // 接下來播放照舊版：全螢幕覆蓋層分頁，唔再開右欄
            OpenFullscreen("queue");
            return;
        }
        _queueVisible = false;
        _lyricsVisible = panel == "lyrics";
        // 右欄收起/展開：專輯封面跟住放大/還原（motion）
        UpdateAlbumCoverSize(animate: true);
        // 寬度補間，主區跟住平滑讓位，唔即刻跳
        NowPanel.Visibility = Visibility.Visible;
        AnimateColumnWidth(LyricsColumn, _lyricsVisible ? 292 : 0,
            onDone: () =>
            {
                if (!_lyricsVisible)
                    NowPanel.Visibility = Visibility.Collapsed;
            },
            panel: NowPanel, anchorRight: true);
        if (save) AppSettings.Set("rightPanel", panel);
        if (_queueVisible) RefreshQueuePanel(scrollToCurrent: true);
        if (_lyricsVisible)
        {
            if (_lyricsPendingTrack != null && _lyricsPendingTrack == DisplayTrack)
                _ = LoadLyricsAsync(_lyricsPendingTrack);
            else
                UpdateActiveLyric(force: true);
        }
    }

    private void QueueButton_Click(object sender, RoutedEventArgs e)
    {
        // ui_V2 冇接下來播放分頁：右邊清單常駐喺正在播放分頁
        if (_uiVersion == 2 && !_fullscreen) { SetXpTab(true); return; }
        // 舊版分頁切換：開住接下來播放再撳返去封面頁，唔收起
        if (_fullscreen && _fsPane == "queue") SetFsPane("cover");
        else OpenFullscreen("queue");
    }

    private bool _queueDirty = true;

    private void RefreshQueuePanel(bool scrollToCurrent = false)
    {
        // 面板收起嗰陣唔重建千幾行序列（舊版每次切歌/隨機重抽都
        // Clear+逐行 Add 觸發千幾次通知，面板冇開都凍結介面）；
        // 標記 dirty，開面板嗰陣 SetRightPanel 會 refresh。
        if (!(_fullscreen && _fsPane == "queue") && !(_uiVersion == 2 && _xpNowTab)) { _queueDirty = true; return; }
        _queueDirty = false;
        // 照舊版接下來播放：正在播放嗰首去返第一首個位置，
        // 後面就係實際接住播嘅次序（其後第 1 首、第 2 首…）。
        // 切歌預備期間以新歌做第一行：清單同撳下一首同時換，
        // 唔等背景開檔完成先郁（音訊 _current 嗰陣仲係舊歌）。
        var displayCurrent = DisplayTrack;
        List<Track> order = new();
        if (displayCurrent != null) order.Add(displayCurrent);
        var manual = _manualQueue.Distinct()
            .Where(t => t != displayCurrent).ToList();
        if (IsInstantShuffle)
        {
            // 成份即時隨機清單俾用戶睇後面啲歌隨機得啱唔啱：
            // 手動佇列優先，之後係逐首即時抽嘅清單，每次切歌
            // 重新抽過。手動下一首撳嗰刻先抽，唔跟清單第一首；
            // 自動播完先用第一首（預載 deck 嗰首）。
            order.AddRange(manual);
            order.AddRange(EnsureInstantUpcoming(forTrack: displayCurrent));
        }
        else
        {
            var active = ActiveOrder();
            var following = new List<Track>();
            int idx = -1;
            if (displayCurrent != null)
                idx = IsPlaylistShuffle
                    && _shufflePos >= 0
                    && _shufflePos < active.Count
                    && active[_shufflePos] == displayCurrent
                    ? _shufflePos
                    : active.IndexOf(displayCurrent);
            if (idx >= 0)
            {
                following.AddRange(active.Skip(idx + 1));
                // 全部循環、或者隨機開循環（手動下一首沿
                // playlist 到尾繞返頭）先繞返頭顯示成份
                // playlist；其餘淨顯示餘下嗰截。
                if (_repeatMode == 1 || IsPlaylistShuffle)
                    following.AddRange(active.Take(idx));
            }
            else
            {
                following.AddRange(active
                    .Where(t => t != displayCurrent));
            }
            order.AddRange(manual);
            order.AddRange(following
                .Where(t => !_manualQueue.Contains(t)));
        }
        bool same = _queueItems.Count == order.Count;
        if (same)
            for (int i = 0; i < order.Count; i++)
                if (_queueItems[i].Track != order[i]) { same = false; break; }
        if (!same)
        {
            // 一次過換成個清單（單一重置通知），唔好逐行 Add 千幾次
            // 集合通知令面板反覆排版。QueueItem 按出現位置重用，
            // 唔按歌重用——跨輪同一首歌兩個出現係兩行，唔可以
            // 共用同一個 item 令目前標示黐去另一輪。
            var next = new List<QueueItem>(order.Count);
            for (int i = 0; i < order.Count; i++)
            {
                var item = i < _queueItems.Count
                        && _queueItems[i].Track == order[i]
                    ? _queueItems[i]
                    : new QueueItem { Track = order[i] };
                next.Add(item);
            }
            _queueItems = next;
            QueueList.ItemsSource = _queueItems;
            FsQueueList.ItemsSource = _queueItems;
            _queueCurrentItem = null;
        }
        // 位置/副題照舊版：第一行正在播放，之後其後第 N 首。
        // 次序冇變嗰陣都要更新，免目前歌換咗副題仲係舊嘅。
        bool headIsCurrent = displayCurrent != null
            && _queueItems.Count > 0
            && _queueItems[0].Track == displayCurrent;
        for (int i = 0; i < _queueItems.Count; i++)
        {
            int rank = headIsCurrent ? i : i + 1;
            var item = _queueItems[i];
            item.PosText = rank == 0 ? "" : rank.ToString();
            string artist = item.Track.Artist;
            string status = rank == 0
                ? "正在播放" : $"其後第 {rank} 首";
            item.SubText = artist.Length > 0
                ? $"{artist} · {status}" : status;
        }
        // 目前歌喺第一行，唔用後面同名/重複出現嗰行。
        QueueItem? currentItem = headIsCurrent
            ? _queueItems[0] : null;
        if (_queueCurrentItem != currentItem)
        {
            if (_queueCurrentItem != null) _queueCurrentItem.IsCurrent = false;
            if (currentItem != null) currentItem.IsCurrent = true;
            _queueCurrentItem = currentItem;
        }
        QueueModeText.Text = FsQueueModeText.Text =
            (_manualQueue.Count > 0
                ? $"手動佇列 {_manualQueue.Count} 首優先 · " : "")
            + (_repeatMode == 2 && _shuffle
                ? "單首循環中（手動下一首跟隨機清單）"
                : _repeatMode == 2 ? "單首循環中"
                : _shuffle && _repeatMode == 1
                    ? "隨機播放清單（全部循環）"
                : _holdShuffleSequence
                    ? "隨機播放"
                : _shuffle ? "隨機播放（下一首撳嗰刻即時抽）"
                : "清單佇列")
            + $" · {order.Count:N0} 首";
        if (_fullscreen && _fsPane == "queue" && currentItem != null && scrollToCurrent)
        {
            // 只捲面板本身，唔郁主清單；每次切歌都 ScrollIntoView
            // 會令千幾行虛擬清單反覆佈局，係重播 lag 來源之一。
            FsQueueList.ScrollIntoView(currentItem);
        }
    }

    // 佇列行撳放先播：記低按下嗰行同位置，放手要同一行、
    // 移動細先算撳。舊版淨睇放手位置，撳住捲軸拉完喺某行
    // 放手都會播嗰首。
    private QueueItem? _queuePressItem;
    private Point _queuePressPos;
    private object? _queuePressList;

    private void QueueList_PreviewMouseLeftButtonDown(
        object sender, MouseButtonEventArgs e)
    {
        _queuePressList = sender;
        _queuePressPos = e.GetPosition(sender as IInputElement);
        _queuePressItem = e.OriginalSource is FrameworkElement fe
            && fe.DataContext is QueueItem item ? item : null;
    }

    private void QueueList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var pressItem = _queuePressItem;
        var pressPos = _queuePressPos;
        var pressList = _queuePressList;
        _queuePressItem = null;
        _queuePressList = null;
        // 行尾「＋」加入播放清單掣唔好順手播嗰首。
        if (e.OriginalSource is DependencyObject src
            && FindAncestorButton(src) != null)
            return;
        if (pressItem == null || !ReferenceEquals(pressList, sender))
            return;
        Point pos = e.GetPosition(sender as IInputElement);
        if (Math.Abs(pos.X - pressPos.X)
                > SystemParameters.MinimumHorizontalDragDistance
            || Math.Abs(pos.Y - pressPos.Y)
                > SystemParameters.MinimumVerticalDragDistance)
            return;
        if (e.OriginalSource is FrameworkElement fe && fe.DataContext is QueueItem item
            && item == pressItem && !item.Track.IsMissing)
        {
            PlayTrack(item.Track, manualNav: true);
        }
    }

    public bool IsPlayingState { get; private set; }
    private bool? _playIconState;

    private void SyncPlayState(bool playing)
    {
        IsPlayingState = playing;
        if (_current != null) _current.IsPlayingNow = playing;
        // 播放/暫停圖示 shape morph：三角形頂點逐格行成兩條
        // 暫停柱（反之亦然），唔係兩張圖交叉淡化。狀態冇變
        // （切歌重入）唔重播動畫。
        if (_playIconState != playing)
            Motion.MorphPlayPause(PlayIcon, playing);
        _playIconState = playing;
        UpdateKeepScreenOn();
        UpdateCoverRotation();
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_seekPreparing)
        {
            // 背景預備緊管線：記低意願，換入嗰陣照做，唔好誤觸切歌。
            // 切歌期間舊歌仲播緊，撳暫停即刻停舊歌、撳播放即刻
            // 繼續，唔好畫面停咗聲音照行。
            _pendingAutoplay = !_pendingAutoplay;
            if (_preparingTrack != null && _preparingTrack != _current
                && _output != null)
            {
                if (_pendingAutoplay) _output.Play();
                else _output.Pause();
            }
            SyncPlayState(_pendingAutoplay);
            return;
        }
        if (_output == null || _reader == null)
        {
            // 上次播放失敗 _current 仲係嗰首：撳播放重試佢，
            // 唔好跳去選取/第一首好似唔見咗首歌。
            if (_current != null && !_current.IsMissing)
            {
                _retryTrack = null;
                _manualNavTarget = _current;
                _manualNavAt = DateTime.UtcNow;
                StartPlayback(_current, _current.CueStartSecs ?? 0,
                    autoplay: true);
                return;
            }
            var target = TrackList.SelectedItem as Track ?? _visible.FirstOrDefault(t => !t.IsMissing);
            if (target != null) PlayFromVisible(target);
            return;
        }
        if (_current != null && _output != null
            && ReferenceEquals(_failedOutput, _output))
        {
            // 中斷後停喺嗰首：撳播放用正常管線由頭／目前位置重試，
            // 唔好對已死輸出再 Play、又唔好自動跳去下一首。
            _failedOutput = null;
            _retryTrack = null;
            _manualNavTarget = _current;
            _manualNavAt = DateTime.UtcNow;
            double cueStart = _current.CueStartSecs ?? 0;
            StartPlayback(_current,
                Math.Max(cueStart, HeardAbsSecs() - 0.25), autoplay: true);
            return;
        }
        if (_output.PlaybackState == PlaybackState.Playing)
        {
            // crossfade 中暫停：舊 deck 唔停會自己播埋尾巴
            // （最長成段淡出），暫停咗都仲有聲。停舊 deck，
            // 目前 deck 增益即刻返 1，唔好停喺淡入中段。
            StopFadingDeck();
            if (_fadeGain != null) _fadeGain.Gain = 1;
            _output.Pause();
            SyncPlayState(false);
        }
        else
        {
            if (_output.PlaybackState == PlaybackState.Stopped)
            {
                // 清單播完 claim 咗呢副輸出之後再撳播放（例如
                // seek 返轉頭再播）：唔清 claim，呢副輸出再播完
                // 都唔會自動下一首，停喺度唔郁。
                if (ReferenceEquals(_endWatchAdvancedOutput, _output))
                    _endWatchAdvancedOutput = null;
                if (ReferenceEquals(_stoppedSeenOutput, _output))
                    _stoppedSeenOutput = null;
                _endWatchOutput = null;
                _endWatchDeadline = DateTime.MaxValue;
            }
            _output.Play();
            SyncPlayState(true);
        }
        UpdateIntegrations();
    }

    private void PrevButton_Click(object sender, RoutedEventArgs e) => PlayRelative(-1);
    private void NextButton_Click(object sender, RoutedEventArgs e) => PlayRelative(1);

    private void TrackList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && TrackList.SelectedItem is Track t)
        {
            PlayFromVisible(t);
            e.Handled = true;
        }
    }

    // ---------- 進度 / 音量 ----------

    private double CurrentRelSecs()
    {
        if (_reader == null || _current == null) return 0;
        // 聽緊位置（音樂秒數）：用音訊鏈已生成輸出對應嘅來源位置
        // 扣輸出緩衝（HeardAbsSecs，緩衝換音樂秒數要乘速度）。
        // 舊版用 reader 解碼位置扣固定 200ms，變速嗰陣緩衝入面
        // 嘅音樂長度唔同、解碼仲行前 FX 緩衝，位置同結尾都偏。
        return Math.Max(0, HeardAbsSecs() - (_current.CueStartSecs ?? 0));
    }

    private double CurrentRelDuration()
    {
        if (_current == null) return 0;
        if (_current.DurationSecs > 0) return _current.DurationSecs;
        return _reader?.TotalTime.TotalSeconds ?? 0;
    }

    // ---------- 效能診斷 ----------
    // 背景線程每 250ms 向 UI 線程投遞一個空工作量度延遲：
    // UI 線程被同步工作塞住嗰陣延遲即停頓時間，截圖有證據。
    private double _uiStallMaxMs;
    private long _tickCount;
    private double _tickTotalMs;
    private double _tickMaxMs;
    private int _perfDiagTick;
    private System.Threading.Timer? _perfProbe;

    private void StartPerfProbe()
    {
        _perfProbe = new System.Threading.Timer(_ =>
        {
            long sent = System.Diagnostics.Stopwatch.GetTimestamp();
            Dispatcher.BeginInvoke(() =>
            {
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - sent)
                    * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (ms > _uiStallMaxMs) _uiStallMaxMs = ms;
            });
        }, null, 1000, 250);
    }

    private void PerfReset_Click(object sender, RoutedEventArgs e)
    {
        _uiStallMaxMs = 0;
        _tickCount = 0;
        _tickTotalMs = 0;
        _tickMaxMs = 0;
        PerfDiagText.Text = "已重置，請稍後再查看。";
    }

    private DateTime _timerErrorLoggedAt = DateTime.MinValue;

    private void Timer_Tick(object? sender, EventArgs e)
    {
        // 33ms 一 tick：入面任何一步拋例外之前都係成個程式死。
        // 而家記錄低（節流，唔好每 tick 寫檔）照行下一 tick。
        try { Timer_TickInner(); }
        catch (Exception ex)
        {
            if (DateTime.UtcNow - _timerErrorLoggedAt
                > TimeSpan.FromSeconds(30))
            {
                _timerErrorLoggedAt = DateTime.UtcNow;
                CrashLog.Write("Timer_Tick", ex);
            }
        }
    }

    private void Timer_TickInner()
    {
        long tickStart = System.Diagnostics.Stopwatch.GetTimestamp();
        Timer_TickCore();
        if (SettingsPanel.Visibility == Visibility.Visible
            && _settingsCat == "discord"
            && ++_discordPreviewTick >= 30)
        {
            _discordPreviewTick = 0;
            RefreshDiscordPreviewProgress();
        }
        double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - tickStart)
            * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        _tickCount++;
        _tickTotalMs += ms;
        if (ms > _tickMaxMs) _tickMaxMs = ms;
        if (SettingsPanel.Visibility == Visibility.Visible
            && ++_perfDiagTick >= 30)
        {
            _perfDiagTick = 0;
            PerfDiagText.Text =
                $"UI 線程最長停頓：{_uiStallMaxMs:0} ms（探測每 250ms）\n" +
                $"計時器 tick：平均 {(_tickCount > 0 ? _tickTotalMs / _tickCount : 0):0.0} ms，最長 {_tickMaxMs:0.0} ms\n" +
                $"封面載入中：{CoverLoadingCount}，可見歌曲：{_visible.Count}，音樂庫：{_all.Count}\n" +
                MemoryDiagLine() + "\n" +
                $"媒體鍵：系統分派 {(_smtcOk ? "已註冊" : "未註冊")}（暫停後仍可由系統派回，無全域 hook），最近 {_lastMediaKeyDiag}" +
                (!_smtcOk && _smtc.LastError.Length > 0
                    ? $"，失敗原因：{_smtc.LastError}" : "") + "\n" +
                $"最近封面：{(_lastCoverDiagTrack == null ? "未右鍵查看" : $"{_lastCoverDiagTrack.Title}：{_lastCoverDiagTrack.CoverDiag}")}\n" +
                $"Discord 封面：{_discord.CoverDiag}\n" +
                $"淡入淡出：{_lastCrossfadeDiag}\n" +
                $"跳轉路線：{(_lastSeekRoute.Length > 0 ? _lastSeekRoute : "未跳轉")}\n" +
                $"外觀錯誤：{(Appearance.LastError.Length > 0 ? Appearance.LastError : "無")}\n" +
                $"桌面捷徑圖示：{(ShortcutIcon.LastResult.Length > 0 ? ShortcutIcon.LastResult : "未更新")}";
        }
    }

    private int _discordPreviewTick;

    private int _tickPhase;

    private void Timer_TickCore()
    {
        UpdateFade();
        bool slowTick = (++_tickPhase % 3) == 0; // 約 100ms 嘅工作
        if (slowTick && _mini?.IsVisible == true) _mini.SyncFromMain();
        if (++_smtcTick >= 150) // SMTC timeline 約每 5 秒同步（系統自己推算位置）
        {
            _smtcTick = 0;
            // 無歌都要 Update：清走歌曲嗰陣要停用工作階段；
            // 暫停就保持啟用標 Paused，等系統派 play 返嚟 resume。
            _smtc.Update(_current,
                _output?.PlaybackState == PlaybackState.Playing,
                CurrentRelSecs(), CurrentRelDuration(), _smtcCoverPath);
        }
        if (_reader == null || _current == null) return;
        // 切歌預備期間畫面已係新歌、舊歌播到換入先停：
        // 唔好用舊歌位置更新進度/歌詞，唔好 crossfade/結尾
        // 保底搶住自動切走用戶撳嗰首。
        if (_seekPreparing && _preparingTrack != null
            && _preparingTrack != _current) return;
        // 成功播過 10 秒：提早停重試窗口使命完成，清走佢，
        // 唔好 60 秒內單首循環/再出事嗰陣殺咗正常重試。
        if (_retryTrack == _current
            && _output?.PlaybackState == PlaybackState.Playing
            && DateTime.UtcNow - _outputStartedAt > TimeSpan.FromSeconds(10))
        {
            _retryTrack = null;
            _consecutivePlaybackFailures = 0;
        }
        // 預載對照約 100ms 一次就夠；結尾觸發要密啲（33ms），
        // 高速播放嗰陣 100ms 牆鐘已經行咗 200ms 音樂，淡出點
        // 同無縫接點都會遲。MaybeStartCrossfade 未入觸發窗只係
        // 計剩餘時間，早退好平。
        if (slowTick) UpdateGaplessPreload();
        var beforeAdvance = _current;
        MaybeStartCrossfade();
        // CUE 分曲播到結尾自動下一首（無縫/crossfade 開咗嘅話上面
        // 已換入下一首，呢度唔好再跳）。用聽緊位置判，唔好用
        // reader 解碼位置：解碼行前一個輸出緩衝，舊版分曲尾會
        // 俾人截走緩衝咁長，變速嗰陣截得仲多（緩衝音樂長度乘速度）。
        if (_current == beforeAdvance
            && _current.CueEndSecs is double end
            && _output?.PlaybackState == PlaybackState.Playing
            && HeardAbsSecs() >= end)
        {
            PlayRelative(1, auto: true);
            return;
        }
        // 結尾保底：略過結尾靜音截斷串流之後 PlaybackStopped
        // 冇嚟嗰陣，靠呢度自動下一首，唔好停喺度。crossfade/
        // 無縫上面已換入新歌嗰陣唔好再監察舊輸出。
        if (_current == beforeAdvance && CheckEndWatchdog()) return;
        double dur = CurrentRelDuration();
        double pos = CurrentRelSecs();
        if (slowTick) UpdateActiveLyric();
        // 文字冇變唔寫，免每 100ms 觸發排版
        string cur = Track.FormatTime(pos);
        if (TimeCurText.Text != cur) TimeCurText.Text = cur;
        if (FsTimeCurText.Text != cur) FsTimeCurText.Text = cur;
        string durText = Track.FormatTime(dur);
        if (TimeDurText.Text != durText) TimeDurText.Text = durText;
        if (FsTimeDurText.Text != durText) FsTimeDurText.Text = durText;
        if (!_seekDragging && DateTime.Now >= _seekSuppressUntil && dur > 0)
            SetSeekVisual(pos / dur);
    }

    // 自訂進度條：Slider 版四次實機撳位唔跳轉（事件/捕獲/template 邊段出事
    // 無法喺 Linux 驗證），改為 Border/Grid 自己收滑鼠事件計比例，
    // 撳落即顯示嗰點，拖動跟住走，放手即 seek，唔經 Slider 任何機制。
    private double _seekVisualFraction = double.NaN;
    private double _seekVisualWidth = double.NaN;
    private double _fsSeekVisualWidth = double.NaN;

    private void SetSeekVisual(double fraction)
    {
        // RenderTransform 唔觸發排版；舊版每 100ms 改 Width+Margin
        // 令底欄成個 Grid 重新排版，係持續卡頓來源之一。
        fraction = Math.Clamp(fraction, 0, 1);
        double width = SeekBar.ActualWidth;
        double fsWidth = FsSeekBar.ActualWidth;
        // 主計時器 33ms 叫一次，但進度條郁得好慢（1100px 闊、
        // 240 秒歌每 tick 郁約 0.15px），照寫四個 transform
        // 即係每 33ms 令底欄重合成一次，暫停嗰陣仲係寫同值。
        // 按像素閘住：thumb 郁夠 0.5px 先寫，播放中約每
        // 100ms 寫一次，步距封頂 0.5px 肉眼唔覺；暫停差=0
        // 自動唔寫。拖動/撳位跳轉差遠大過門檻即時跟手；
        // 闊度變咗（拉窗/入全螢幕）照寫，位置唔會錯。
        if (width == _seekVisualWidth
            && fsWidth == _fsSeekVisualWidth
            && Math.Abs(fraction - _seekVisualFraction)
                * Math.Max(width, fsWidth) < 0.5)
            return;
        _seekVisualFraction = fraction;
        _seekVisualWidth = width;
        _fsSeekVisualWidth = fsWidth;
        SeekFillScale.ScaleX = fraction;
        SeekThumbShift.X = Math.Max(0, width * fraction - 6);
        FsSeekFillScale.ScaleX = fraction;
        FsSeekThumbShift.X = Math.Max(0, fsWidth * fraction - 7);
    }

    private void SeekBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double dur = CurrentRelDuration();
        if (dur > 0 && !_seekDragging) SetSeekVisual(CurrentRelSecs() / dur);
    }

    private double SeekFractionFromMouse(MouseEventArgs e)
        => SeekFractionFromMouse(e, SeekBar);

    private double SeekFractionFromMouse(MouseEventArgs e, FrameworkElement bar)
    {
        double width = bar.ActualWidth;
        if (width <= 0) return 0;
        return Math.Clamp(e.GetPosition(bar).X / width, 0, 1);
    }

    private void SeekBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        HookSeekCaptureLoss();
        _seekDragging = true;
        _seekFraction = SeekFractionFromMouse(e);
        SetSeekVisual(_seekFraction);
        SeekBar.CaptureMouse();
        e.Handled = true;
    }

    private bool _seekCaptureHooked;

    private void HookSeekCaptureLoss()
    {
        if (_seekCaptureHooked) return;
        _seekCaptureHooked = true;
        // capture 俾人搶走（彈窗/切視窗）唔好留低拖動狀態，
        // 之後滑鼠經過進度條就自己跳位。
        SeekBar.LostMouseCapture += (_, _) => _seekDragging = false;
        FsSeekBar.LostMouseCapture += (_, _) => _seekDragging = false;
    }

    private void SeekBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_seekDragging) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _seekDragging = false;
            return;
        }
        _seekFraction = SeekFractionFromMouse(e,
            sender is FrameworkElement fe && fe.Name == "FsSeekBar" ? FsSeekBar : SeekBar);
        SetSeekVisual(_seekFraction);
        double dur = CurrentRelDuration();
        if (dur > 0)
        {
            TimeCurText.Text = Track.FormatTime(_seekFraction * dur);
            FsTimeCurText.Text = TimeCurText.Text;
        }
    }

    private void SeekBar_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seekDragging) return;
        _seekDragging = false;
        _seekFraction = SeekFractionFromMouse(e,
            sender is FrameworkElement fe2 && fe2.Name == "FsSeekBar" ? FsSeekBar : SeekBar);
        SetSeekVisual(_seekFraction);
        SeekBar.ReleaseMouseCapture();
        FsSeekBar.ReleaseMouseCapture();
        e.Handled = true;
        // 預備期間目標歌係 _preparingTrack，時長/起點用佢計，
        // 唔好用舊 _current 計出錯位置再排隊。
        var seekTrack = _seekPreparing ? _preparingTrack : _current;
        if (seekTrack == null)
        {
            StatusText.Text = "未播放歌曲，無法跳轉";
            return;
        }
        double dur = _seekPreparing
            ? seekTrack.DurationSecs : CurrentRelDuration();
        if (dur <= 0)
        {
            StatusText.Text = "無法取得歌曲時長，無法跳轉";
            return;
        }
        double target = _seekFraction * dur + (seekTrack.CueStartSecs ?? 0);
        SeekTo(target);
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // 用戶音量行裝置/工作階段音量，crossfade 期間兩副 deck
        // 共用同一個值啱啱好；淡入淡出比例由每副 deck 自己嘅
        // FadeGain 乘，唔經呢度，拖音量唔會打亂淡出。
        if (_output != null)
            _output.Volume = (float)(e.NewValue / 100.0);
        if (_volumeReady) AppSettings.SetDouble("volume", e.NewValue);
        // 拖到 0 圖示變靜音樣；InitializeComponent 期間掣未砌好要守。
        if (MuteButton != null) UpdateMuteIcon();
    }

    // 跳轉：原地 seek，唔重建管線、唔解碼丟棄（beta1.13）。
    // reader 係可 seek 解碼器（見 AudioReaders），改位置即刻跳；
    // 拉去最後幾秒唔使等解碼成首歌。暫停狀態 seek 保持暫停。
    private void SeekTo(double targetSecs)
    {
        if (!double.IsFinite(targetSecs)) return;
        if (_seekPreparing && _preparingTrack != null)
        {
            // 預備期間 _current/_output 仲係舊歌/空：舊版照行會
            // 當暫停兼 seek 去舊歌。改排隊：目標用預備緊嗰首嘅
            // 範圍夾，換入完成套用；播放意願唔郁。
            var prep = _preparingTrack;
            double prepStart = prep.CueStartSecs ?? 0;
            double prepUpper = prep.CueEndSecs
                ?? (prep.DurationSecs > 0
                    ? prepStart + prep.DurationSecs
                    : double.PositiveInfinity);
            if (prepUpper < prepStart) prepUpper = prepStart;
            _pendingSeekSecs = Math.Clamp(targetSecs, prepStart, prepUpper);
            return;
        }
        if (_current == null) return;
        bool wasPlaying = _output?.PlaybackState == PlaybackState.Playing;
        var track = _current;
        double cueStart = track.CueStartSecs ?? 0;
        // SMTC/外部 seek 可能俾負數或者長過成首嘅位置：clamp
        // 入分曲範圍 [cueStart, cueEnd]，冇 cue 就 [0, 時長]。
        double upper = track.CueEndSecs
            ?? (track.DurationSecs > 0 ? cueStart + track.DurationSecs
                : double.PositiveInfinity);
        if (upper < cueStart) upper = cueStart;
        targetSecs = Math.Clamp(targetSecs, cueStart, upper);
        double rel = Math.Max(0, targetSecs - cueStart);
        // crossfade 中途 seek：舊 deck 即刻停（唔停會繼續播尾巴
        // 同 seek 後位置重疊），目前 deck 增益返 1。
        StopFadingDeck();
        if (_fadeGain != null) _fadeGain.Gain = 1;
        string route = "";
        bool rebuild = _reader == null || _output == null
            || _reader is SkipWaveStream;
        if (!rebuild)
        {
            try
            {
                // 停輸出清走舊緩衝，改 reader 位置，重新 Init 同一條
                // 音訊鏈（EQ/正常化保持），再按原狀態播/暫停。
                _manualStop = true;
                _output!.Stop();
                route = AudioReaders.SeekInPlace(_reader!, targetSecs,
                    out double actualSecs);
                _lastSeekRoute = route;
                // MF 原地 seek 有啲檔案靜默唔生效：實際位置差
                // 目標 >2 秒就唔好照播（會由錯位置繼續），改重建
                // 管線，Create 嗰邊驗證唔到會行解碼丟棄保底。
                if (_reader is MediaFoundationReader
                    && Math.Abs(actualSecs - targetSecs) > 2)
                {
                    rebuild = true;
                }
                else
                {
                    // 用返成條鏈重 Init：舊版淨包 EQ，seek 完混響/
                    // limiter/變速即刻冇咗。Fx 狀態 reset 免舊尾巴。
                    _fxFront?.Reset(targetSecs);
                    _fxBack?.Reset();
                    // 經返目前 deck 嘅 FadeGain 重 Init（預載 deck
                    // 原本包住 Prefill，換源做鏈頭免重播預填舊樣本）。
                    var seekHead = _chainHead ?? new TapSampleProvider(_eq!);
                    if (_fadeGain == null)
                        _fadeGain = new FadeGainSampleProvider(seekHead);
                    else
                        _fadeGain.Source = seekHead;
                    _output.Init(_fadeGain);
                    _manualStop = false;
                    if (wasPlaying) _output.Play();
                    else SyncPlayState(false);
                }
            }
            catch (Exception ex)
            {
                // 原地 seek 失敗唔可以留低 _manualStop=true +
                // IsPlayingState=true + 輸出已停嘅假播放狀態：
                // 還原旗標、清結尾 claim，用正常管線由目標位置
                // 重建；重建都唔得就停低播放狀態俾用戶再撳。
                _manualStop = false;
                _endWatchAdvancedOutput = null;
                _stoppedSeenOutput = null;
                _failedOutput = null;
                _endWatchOutput = null;
                _endWatchDeadline = DateTime.MaxValue;
                StatusText.Text = $"跳轉失敗，正在重建播放：{ex.Message}";
                if (!StartPlayback(track, targetSecs, autoplay: wasPlaying))
                    SyncPlayState(false);
                return;
            }
        }
        if (rebuild)
        {
            // 未有管線/保底路線/MF seek 未生效：重建（新 reader
            // 本身可 seek，快；MF 驗證唔到 Create 會解碼丟棄）。
            _manualStop = false;
            if (!StartPlayback(track, targetSecs, autoplay: wasPlaying))
            {
                SyncPlayState(false);
                StatusText.Text = $"跳轉失敗：{track.Title}";
                return;
            }
            route = _lastSeekRoute;
        }
        // seek 成功：清走呢副輸出嘅結尾 claim。清單播完 claim
        // 咗之後 seek 返轉頭再播同一副輸出，唔清就永遠唔會
        // 再自動下一首。
        if (ReferenceEquals(_endWatchAdvancedOutput, _output))
            _endWatchAdvancedOutput = null;
        if (ReferenceEquals(_stoppedSeenOutput, _output))
            _stoppedSeenOutput = null;
        if (ReferenceEquals(_failedOutput, _output))
            _failedOutput = null;
        _endWatchOutput = null;
        _endWatchDeadline = DateTime.MaxValue;
        _seekSuppressUntil = DateTime.Now.AddMilliseconds(250);
        // 結尾靜音掃描結果之前遲到俾拒絕（播過咗有聲結尾）：
        // seek 返轉頭重新調度，命中快取會重新判定套用。
        if (_fxFront != null) ScheduleTrailingSilenceScan(track, _fxFront);
        TimeCurText.Text = Track.FormatTime(rel);
        double dur = CurrentRelDuration();
        if (dur > 0) SetSeekVisual(rel / dur);
        _ = route; // 路線只作內部記錄，唔再喺狀態列顯示診斷
        UpdateIntegrations();
        // seek 唔改變下一首，已預載 deck 保持有效；seek 去尾令
        // 剩餘入窗就即刻開始預備，唔等計時器。重建管線嗰條路
        // StartPlayback 已失效舊預載，呢度按新位置重新調度。
        UpdateGaplessPreload();
    }

    // ---------- 側欄導覽 / 主題 / 更新 ----------

    // 左欄播放清單區（照舊版）：「讚好過的歌曲」永遠第一行，
    // 之後逐個自訂清單（四格封面拼貼；空清單用藍色清單圖示）。
    // 所有行經 MakeSidebarRow 統一格線，圖示貼齊對齊。
    private void BuildPlaylistNav()
    {
        AllCountText.Text = _all.Count.ToString("N0");
        PlaylistPanel.Children.Clear();
        PlaylistPanel.Children.Add(MakeSidebarRow(
            LikedSidebarIcon(), "讚好過的歌曲",
            _likedOrder.Count.ToString("N0"),
            _navKind == "liked",
            () =>
            {
                ClearAlbumNavSelection();
                _artistView = false;
                SetNavKind("讚好過的歌曲",
                    new List<string>(_likedOrder), "liked");
                if (_uiVersion == 2) SetXpTab(false, "library");
            },
            "liked", out _likedCountText));
        if (_byPath == null)
        {
            _byPath = new Dictionary<string, Track>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var t in _all) _byPath.TryAdd(t.Path, t);
        }
        // 只排除舊版讚好清單本身（固定 Id/精確名認，見
        // LegacyLikedPlaylist）：名含「讚好」嘅自訂清單照顯示。
        string? legacyLikedId = LegacyLikedPlaylist()?.Id;
        foreach (var p in _playlists.Where(p => p.Id != legacyLikedId))
        {
            var plTracks = p.Paths
                .Select(path => _byPath.TryGetValue(path, out var t) ? t : null)
                .Where(t => t != null).Cast<Track>().ToList();
            // 自訂清單封面優先過拼貼：舊版揀完封面存咗 plCover
            // 但呢度永遠砌拼貼，揀完唔顯示。
            FrameworkElement? icon = null;
            string? plCover = PlaylistCoverPath(p.Id);
            if (plCover != null)
            {
                try
                {
                    icon = new Border
                    {
                        Width = 34, Height = 34,
                        CornerRadius = new CornerRadius(9),
                        ClipToBounds = true,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new Image
                        {
                            Source = LoadBitmap(plCover, 68),
                            Stretch = System.Windows.Media.Stretch.UniformToFill,
                        },
                    };
                }
                catch { icon = null; /* 圖壞跌返拼貼 */ }
            }
            icon ??= plTracks.Count > 0
                ? BuildCollage(plTracks, 34)
                : EmptyPlaylistIcon();
            var playlist = p;
            PlaylistPanel.Children.Add(MakeSidebarRow(
                icon, playlist.Name,
                playlist.Paths.Count.ToString("N0"),
                _navKind == "playlist" && _navPlaylistId == playlist.Id,
                () =>
                {
                    SetNavKind(playlist.Name,
                        new List<string>(playlist.Paths), "playlist",
                        playlist.Id);
                    if (_uiVersion == 2) SetXpTab(false, "library");
                },
                playlist.Id, out _));
        }
    }

    private void SetNav(string title, List<string>? order)
    {
        // 轉播放清單/讚好變清單形式，專輯/歌手/單一專輯用分組形式
        if (_navKind is "playlist" or "liked") _albumView = false;
        else if (_navKind is "albums" or "artists" or "album") _albumView = true;
        UpdateViewToggleButtons();
        _navTitle = title;
        _navOrder = order;
        PageTitleText.Text = title;
        ApplyFilter();
        // 切清單後播放次序跟新清單；成員真係唔同先按新清單
        // 洗牌。全部歌曲↔專輯分組/歌手呢啲同一批歌嘅切換
        // 唔好打散已凍結嘅循環序列。
        _queue = NavTracks();
        if (_shuffle && !SameTrackSet(_queue, _shuffleBase))
            BuildShuffleQueue(_current != null && _queue.Contains(_current)
                ? _current : null);
        InvalidateGaplessPreload();
        RefreshQueuePanel();
        PreloadCoversAround(0);
    }

    private void NavAll_Click(object sender, RoutedEventArgs e)
    {
        ClearAlbumNavSelection();
        _artistView = false;
        SetNavKind("全部歌曲", null, "all");
    }

    private void NavLiked_Click(object sender, RoutedEventArgs e)
    {
        ClearAlbumNavSelection();
        _artistView = false;
        SetNavKind("讚好過的歌曲", new List<string>(_likedOrder), "liked");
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
            item.Click += (_, _) => ApplyTheme(theme);
            menu.Items.Add(item);
        }
        menu.PlacementTarget = ThemeButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        menu.IsOpen = true;
    }

    private bool _updateChecking;

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
        => await CheckForUpdatesAsync(manual: true);

    // 靜默更新：背景檢查+下載，下載完唔問、自動重開套用（用戶揀即刻重開）。
    // 防 loop：重開前記低試過邊個版本同時間；如果更新失敗、重開後仲係舊版，
    // 24 小時內唔再自動試同一版本（手動撳檢查更新先再試），唔會無限重開。
    private async System.Threading.Tasks.Task CheckForUpdatesAsync(bool manual)
    {
        if (_updateChecking) return;
        _updateChecking = true;
        try
        {
            // 正式版 channel：prerelease=false，只認正式 release，
            // 唔會俾之後嘅 beta prerelease 拉走。beta 版碼係 true
            // （prerelease 亦會考慮正式版），所以 beta 用戶會更新到正式版。
            var mgr = new UpdateManager(new GithubSource(
                "https://github.com/ark1k/player-native", null, false));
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
            string target = update.TargetFullRelease.Version.ToString();
            if (!manual
                && AppSettings.Get("updateAttemptedVersion") == target
                && DateTime.TryParse(AppSettings.Get("updateAttemptedAt"),
                       System.Globalization.CultureInfo.InvariantCulture,
                       System.Globalization.DateTimeStyles.RoundtripKind, out DateTime attemptedAt)
                && DateTime.UtcNow - attemptedAt < TimeSpan.FromHours(24))
            {
                // 之前試過呢個版本但未成功套用，唔好自動再重開 loop
                return;
            }
            UpdateStatusText.Text = $"下載更新 {target} 中…";
            await mgr.DownloadUpdatesAsync(update);
            UpdateStatusText.Text = $"更新 {target} 已下載，正在重開套用…";
            AppSettings.Set("updateAttemptedVersion", target);
            AppSettings.Set("updateAttemptedAt",
                DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
            SaveWindowBounds(); // 重開前存低視窗大細/位置（音量/主題已即時存）
            // 靜默套用：WaitExitThenApplyUpdates silent=true 唔彈更新進度視窗，
            // 背景套用完自己重開。ApplyUpdatesAndRestart 無 silent 參數會彈窗。
            // 注意 beta1.7 本身仲係舊碼，更新上 beta1.8 嗰次仍會彈一次，
            // beta1.8 之後先完全靜默。
            mgr.WaitExitThenApplyUpdates(update.TargetFullRelease,
                silent: true, restart: true);
            StopPlayback(manual: true);
            // 經 ExitApplication 標記退出真關迷你窗，唔好
            // Shutdown 俾迷你窗 Closing 取消還原擋住，
            // 更新套用等極都等唔到程序退出。
            ExitApplication();
        }
        catch (Exception ex)
        {
            // 更新失敗唔彈錯誤阻使用，但要留記錄：之前 catch-all 吞晒，
            // 靜默更新出事用戶同我哋都完全冇證據。
            CrashLog.Write("CheckForUpdatesAsync", ex);
            if (manual) UpdateStatusText.Text = "檢查更新失敗，稍後再試";
        }
        finally
        {
            _updateChecking = false;
        }
    }

    // ---------- 無縫 / 淡入淡出 ----------
    // 下一首 deck 提早喺背景預載好（GaplessPreload.cs），結尾即刻
    // 換入：crossfade 秒數 >0 就重疊淡入淡出，無縫開而 crossfade=0
    // 就喺結尾接上。下一首用 PeekNext，同手動下一首/序列面板同一
    // 邏輯（隨機跟抽定嗰首、循環跟模式、手動佇列優先、CUE 次序）。
    //
    // 變速計法：觸發點用音樂位置——剩餘音樂秒數入到 crossfade
    // 窗先開始淡出，邊段音樂淡出唔受速度影響；ramp 牆鐘時長 =
    // crossfade 音樂秒數 / 速度（用足設定秒數，唔用觸發嗰刻
    // 剩餘秒數：計時器遲到/UI 塞住令觸發遲咗嗰陣，舊版 ramp
    // 跟住縮短到得返少少，聽落就係硬切跳歌；用足秒數嗰陣舊歌
    // 自然播完嗰刻增益未落到 0 都唔緊要，嗰個係自然結尾唔係
    // cut，新歌照足秒數淡入）。觸發加輸出緩衝裕量：ramp 喺
    // 生成樣本嗰邊行，聽到嗰陣已經遲一個緩衝，提早一個緩衝
    // 觸發先對齊聽緊嘅結尾。
    private string _lastCrossfadeDiag = "未觸發";

    private void MaybeStartCrossfade()
    {
        if (_output?.PlaybackState != PlaybackState.Playing || _current == null
            || _reader == null || _fadingOutput != null) return;
        double crossfade = AudioSettings.CrossfadeSecs;
        if (crossfade <= 0 && !AudioSettings.Gapless) return;
        if (RemainingSourceSecs(out double speed, out double segment)
            is not double remaining)
            return;
        // 時長 metadata 短過實際檔案、或者結尾靜音掃描結果已經
        // 過咗好耐先套用（開無縫嗰下剩餘已經負好多）：唔好即刻
        // 換入截走成段尾，真正 EOF 嗰陣 Output_PlaybackStopped
        // 會用預載 deck 接。淨係剩餘喺觸發窗附近先無縫換入。
        if (remaining < -0.25) return;
        // 短歌/短分曲：淡出唔好長過成段一半，唔好一開始就重疊晒。
        double effectiveCrossfade = crossfade > 0
            ? Math.Min(crossfade, Math.Max(0.1, segment * 0.5)) : 0;
        // 無縫觸發用牆鐘剩餘約 60ms（換音樂秒數乘速度），計時器
        // 33ms 一查，截尾最多幾十毫秒；錯過咗 EOF 保底即刻接。
        // crossfade 觸發加輸出緩衝（牆鐘）換返音樂秒數嘅裕量。
        double bufferMusicSecs = _output.DesiredLatency / 1000.0 * speed;
        double trigger = crossfade > 0
            ? effectiveCrossfade + bufferMusicSecs : 0.06 * speed;
        if (remaining > trigger) return;
        var next = PeekNext(auto: true, out _);
        if (next == null || (next == _current && _repeatMode != 2)) return;
        // 換入啱啱失敗過（壞檔）：冷卻 2 秒唔好每 tick 重試開檔，
        // 之後再試或者等 EOF 行 PlayRelative 背景路。
        if (next == _swapFailedNext
            && DateTime.UtcNow - _swapFailedAt < TimeSpan.FromSeconds(2))
            return;
        // seek 入觸發窗、預載仲砌緊：剩餘牆鐘仲有 0.75 秒以上就等
        // 佢完成先換，唔好即刻同步砌；等到得返 0.2 秒先換嗰陣
        // 淡出窗已經俾等待食晒，聽落硬切。等唔切就 fallback
        // 同步砌，舊 deck ramp 喺砌之前已經起咗，砌嗰陣照淡出。
        if (remaining / speed > 0.75 && IsPreparingPreloadFor(next)) return;
        EffectiveEndAbsSecs(out string endSource);
        _lastCrossfadeDiag =
            $"設定 {crossfade:0} 秒，觸發剩餘 {remaining:0.00} 秒，" +
            $"ramp {effectiveCrossfade / speed:0.00} 秒（牆鐘，Spotify 式平滑 S 曲線一升一跌），" +
            $"結尾跟{endSource}，速度 {speed:0.00}×";
        SwapToNext(next, wantFade: crossfade > 0, remaining, speed,
            fadeMusicSecs: effectiveCrossfade);
    }

    // 自然播完（EOF）保底：有啱身份嘅預載 deck 就即刻換入，唔使
    // 等背景開檔。冇預載/設定關咗就回傳 false，行返 PlayRelative。
    private bool TryAutoAdvanceWithPreload()
    {
        // 一般播放都預載下一首 deck，自然播完即刻接上。
        if (_current == null || _reader == null || _fadingOutput != null)
            return false;
        var next = PeekNext(auto: true, out _);
        if (next == null || (next == _current && _repeatMode != 2))
            return false;
        return SwapToNext(next, wantFade: false, remainingSource: 0,
            EffectivePlaySpeed, requirePreloaded: true);
    }

    // 換入下一首：優先用背景預載好嘅 deck（即刻 Play，UI 唔阻塞）；
    // 冇預載/預載失敗/身份唔啱就 fallback 同步砌 deck 舊路。
    // fadeMusicSecs 係淡入淡出音樂秒數（用足設定值夾短歌上限），
    // ramp 牆鐘時長由此除速度，sample 級喺兩副 deck 自己行。
    private bool SwapToNext(Track next, bool wantFade,
        double remainingSource, double speed, bool requirePreloaded = false,
        bool manual = false, double fadeMusicSecs = 0)
    {
        var oldTrack = _current;
        if (oldTrack == null) return false;
        if (manual)
        {
            // 手動換入同 PlayTrack(manualNav) 一致：清重試窗口
            // 同連續失敗計數，唔好俾 60 秒窗口殺咗提早停重試。
            _retryTrack = null;
            _consecutivePlaybackFailures = 0;
            _manualNavTarget = next;
            _manualNavAt = DateTime.UtcNow;
        }
        var deck = TakePreloadedDeck(next);
        if (deck == null && requirePreloaded) return false;
        // 上一輪 crossfade 仲淡出緊嗰副舊 deck 要即刻停：手動
        // 下一首唔停會三首重疊，而且 UpdateFade 之後會將 ramp
        // 寫落新 _fadeGain。目前 deck（即將變舊 deck）增益返 1。
        StopFadingDeck();
        if (_fadeGain != null) _fadeGain.Gain = 1;
        // 先消費佇列狀態，FinishStartPlayback 入面 PeekNext（歌詞
        // 預載/下一首預載）先會睇到再下一首，唔係啱啱換入呢首。
        // 舊版 crossfade 路冇消費手動佇列，佇列頭會重複播。
        bool consumedManual = _manualQueue.Count > 0 && _manualQueue[0] == next;
        if (consumedManual) ConsumeManualQueue();
        // 隨機佇列位置先行去換入嗰首；換入失敗要成份還原，
        // 唔好位置行咗但歌冇播到，下一首跳過一首。
        var shuffleQueueWas = _shuffle
            ? new List<Track>(_shuffleQueue) : null;
        var shuffleBaseWas = _shuffle
            ? new List<Track>(_shuffleBase) : null;
        var shuffleRoundsWas = _shuffle
            ? new List<int>(_shuffleRoundLens) : null;
        var manualShuffleWas = _shuffle
            ? new HashSet<Track>(_manualShuffleTracks) : null;
        bool shuffleBaseIsAllWas = _shuffleBaseIsAll;
        int shufflePosWas = _shufflePos;
        int shuffleRoundIdxWas = _shuffleRoundIdx;
        var instantUpcomingWas = new List<Track>(_instantUpcoming);
        var instantUpcomingForWas = _instantUpcomingFor;
        bool holdShuffleSequenceWas = _holdShuffleSequence;
        if (_shuffle) AlignShuffleToTrack(next);
        // 保存舊 deck：淡出用，或者新 deck 起唔到嗰陣還原繼續播。
        var oldOutput = _output;
        var oldReader = _reader;
        var oldFront = _fxFront;
        var oldBack = _fxBack;
        var oldNorm = _norm;
        var oldEq = _eq;
        var oldChainHead = _chainHead;
        var oldGain = _fadeGain;
        if (oldOutput != null) oldOutput.PlaybackStopped -= Output_PlaybackStopped;
        _output = null;
        _reader = null;
        // 舊 deck 淡出 ramp 即刻起（sample 級，唔等換入完成先起）：
        // 之後砌 fallback deck/FinishStartPlayback 做幾耐 UI 工作
        // 都唔影響淡出形狀，舊歌唔會全音量播到尾先俾硬停。
        // 換入失敗還原嗰陣 Gain=1 會取消 ramp，舊歌照全音量。
        double rampWallSecs = wantFade
            ? Math.Max(0.08, fadeMusicSecs / Math.Max(0.1, speed)) : 0;
        if (wantFade && oldOutput != null)
            oldGain?.StartFade(fadeIn: false, rampWallSecs);
        bool started;
        if (deck != null)
        {
            _reader = deck.Reader;
            _output = deck.Output;
            _norm = deck.Norm;
            _eq = deck.Eq;
            _fxFront = deck.Front;
            _fxBack = deck.Back;
            _chainHead = deck.ChainHead;
            _fadeGain = deck.FadeGain;
            _lastSeekRoute = deck.Route;
            _manualStop = false;
            _outputFromPreloadDeck = true;
            _outputStartedAt = DateTime.UtcNow;
            // 預載之後改過嘅設定（速度/移調/keepPitch/混響/EQ/
            // 正常化/略過靜音）換入嗰刻重套，唔播舊設定。
            ApplyAudioFxSettings(deck.Front, deck.Back, next);
            deck.Norm.SetEnabled(AudioSettings.Normalize);
            deck.Eq.Update(AudioSettings.EqGains(), AudioSettings.EqEnabled);
            float userVol = (float)(VolumeSlider.Value / 100.0);
            // 裝置音量兩副 deck 共用，照寫用戶音量；淡入 ramp
            // Play 之前起好（sample 級），FinishStartPlayback
            // 嘅 UI 工作塞住都唔影響淡入形狀。
            deck.Output.Volume = userVol;
            if (wantFade) deck.FadeGain.StartFade(true, rampWallSecs);
            else deck.FadeGain.Gain = 1;
            deck.Output.PlaybackStopped += Output_PlaybackStopped;
            try
            {
                deck.Output.Play();
                started = true;
            }
            catch (Exception ex)
            {
                StatusText.Text = $"播放失敗：{next.Title}（{ex.Message}）";
                deck.Output.PlaybackStopped -= Output_PlaybackStopped;
                DisposePreparedDeck(deck);
                started = false;
            }
            if (started)
                FinishStartPlayback(next, autoplay: true,
                    sameTrack: next == oldTrack);
        }
        else
        {
            // Fallback：同步砌 deck（舊路）。StartPlayback 會
            // StopPlayback，所以上面先抽走舊 deck 引用。舊 deck
            // 淡出 ramp 已喺砌之前起咗，砌嗰陣照淡出；新 deck
            // 砌好即刻起淡入 ramp（砌嗰段新歌未出聲，唔會爆音量）。
            started = StartPlayback(next, next.CueStartSecs ?? 0,
                autoplay: true, prepareInBackground: false,
                initialGain: wantFade ? 0 : 1);
            if (started && wantFade)
                _fadeGain?.StartFade(true, rampWallSecs);
        }
        if (!started)
        {
            // 還原舊 deck 繼續播，佇列狀態都還原，唔好唔見咗一首。
            _output = oldOutput;
            _reader = oldReader;
            _fxFront = oldFront;
            _fxBack = oldBack;
            _norm = oldNorm;
            _eq = oldEq;
            _chainHead = oldChainHead;
            _fadeGain = oldGain;
            if (_fadeGain != null) _fadeGain.Gain = 1;
            if (oldOutput != null) oldOutput.PlaybackStopped += Output_PlaybackStopped;
            _manualStop = false;
            if (consumedManual) _manualQueue.Insert(0, next);
            if (shuffleQueueWas != null && shuffleBaseWas != null
                && shuffleRoundsWas != null && manualShuffleWas != null)
            {
                _shuffleQueue = shuffleQueueWas;
                _shuffleBase = shuffleBaseWas;
                _shuffleRoundLens = shuffleRoundsWas;
                _manualShuffleTracks.Clear();
                _manualShuffleTracks.UnionWith(manualShuffleWas);
                _shuffleBaseIsAll = shuffleBaseIsAllWas;
                _shufflePos = shufflePosWas;
                _shuffleRoundIdx = shuffleRoundIdxWas;
                // 成份即時隨機清單還原返，唔好換入失敗一次就
                // 重抽成份（Align 可能重建 playlist 清走咗佢）。
                _instantUpcoming = instantUpcomingWas;
                _instantUpcomingFor = instantUpcomingForWas;
                _holdShuffleSequence = holdShuffleSequenceWas;
            }
            _swapFailedNext = next;
            _swapFailedAt = DateTime.UtcNow;
            return false;
        }
        _swapFailedNext = null;
        // 換入成功即 claim 舊輸出：之後舊 deck 嘅停止事件/結尾
        // 保底唔可以再推進多一次跳過啱啱換入嗰首。失敗還原嗰條
        // 路唔 claim，舊歌播完照常自動下一首。
        _endWatchAdvancedOutput = oldOutput;
        _endWatchOutput = null;
        _endWatchDeadline = DateTime.MaxValue;
        _stoppedSeenOutput = null;
        // 記錄歷史（同自動下一首一致，封頂共用 AddHistory）
        AddHistory(next);
        if (wantFade && oldOutput != null)
        {
            // 兩邊 ramp 已喺換入前/Play 前起咗（sample 級），
            // 呢度淨係記低舊 deck 等 ramp 完先釋放，唔好再寫
            // 增益（寫 Gain 會取消 ramp，變返硬切）。
            _fadingOutput = oldOutput;
            _fadingReader = oldReader;
            _fadingGain = oldGain;
            _fadeStart = DateTime.Now;
            _fadeDuration = rampWallSecs;
        }
        else if (!manual && oldOutput != null
            && oldTrack.CueEndSecs == null
            && oldOutput.PlaybackState == PlaybackState.Playing)
        {
            // 自動接歌（無縫/EOF 保底）舊 deck 仲播緊緩衝入面
            // 嘅尾巴：即刻 Stop 會 cut 走嗰截尾。留低佢播到自己
            // EOF 停先釋放（UpdateFade 跟 outputStopped/寬限
            // 清理），新歌照全音量入，兩邊短暫重疊好過 cut 尾。
            // 手動下一首唔行呢度，用戶親手跳就即刻停舊歌；
            // CUE 分曲都唔行，舊 reader 過咗分曲結尾會繼續播
            // 下一分曲，同新 deck 同一段聲重疊出回音。
            if (_fadeGain != null) _fadeGain.Gain = 1;
            _fadingOutput = oldOutput;
            _fadingReader = oldReader;
            _fadingGain = oldGain;
            _fadeStart = DateTime.Now;
            _fadeDuration = 0;
        }
        else
        {
            // 冇舊 deck 淡出（wantFade 但舊輸出已冇）新 deck
            // 增益即刻返 1，唔好停喺淡入起點 0 冇聲。
            if (_fadeGain != null) _fadeGain.Gain = 1;
            // 舊 deck 背景釋放，唔好喺 UI 線程等 WaveOut 收尾
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try { oldOutput?.Stop(); } catch { }
                try { oldOutput?.Dispose(); } catch { }
                try { oldReader?.Dispose(); } catch { }
            });
        }
        return true;
    }

    private void UpdateFade()
    {
        if (_fadingOutput == null) return;
        // ramp 本身 sample 級喺兩副 deck 自己行（見 Audio.cs），
        // 呢度淨係負責 ramp 完之後釋放舊 deck。唔好用牆鐘進度
        // 寫增益/硬停：UI 線程塞住嗰陣牆鐘照行、增益冇跟，
        // 塞完一跳到尾就硬切舊歌尾巴同新歌音量。
        // 舊 deck ramp 完（增益已 0）或者自己播完停咗，先停佢；
        // 硬上限 ramp 時長加 3 秒寬限，免舊 deck 出事吊住唔釋放
        // （嗰陣增益一早係 0，停佢都唔會聽到 cut）。
        bool rampDone = _fadingGain?.FadeComplete ?? true;
        bool outputStopped =
            _fadingOutput.PlaybackState == PlaybackState.Stopped;
        double elapsed = (DateTime.Now - _fadeStart).TotalSeconds;
        // _fadeDuration=0 係無縫留尾（冇 ramp）：等舊 deck 自己
        // 播完停先釋放，唔好 rampDone 即刻停 cut 走緩衝尾巴；
        // 寬限 0.6 秒夠緩衝播完，舊 deck 唔停都唔好重疊太耐。
        double hardCap = _fadeDuration > 0 ? _fadeDuration + 3 : 0.6;
        if ((_fadeDuration > 0 && rampDone && elapsed >= _fadeDuration)
            || outputStopped
            || elapsed >= hardCap)
            StopFadingDeck();
        // 新 deck 淡入 ramp 自己行完定死增益 1，唔使呢度寫；
        // 寫 Gain 會取消 ramp 令音量跳一截。
    }

    private void StopFadingDeck()
    {
        var output = _fadingOutput;
        var reader = _fadingReader;
        _fadingOutput = null;
        _fadingReader = null;
        _fadingGain = null;
        if (output == null && reader == null) return;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { output?.Stop(); } catch { }
            try { output?.Dispose(); } catch { }
            try { reader?.Dispose(); } catch { }
        });
    }

    // ---------- 設定頁 ----------
    private readonly List<Slider> _eqSliders = new();

    private bool _deviceListReady;

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        NavBeforeChange();
        if (!SettingsIsOpen)
        {
            // 淡出中途再撳：取消收起即重開，由當刻透明度接返，
            // 唔跳返去 96% 先再淡入。
            bool reopening = _settingsClosing;
            double fromOpacity = reopening ? SettingsPanel.Opacity : 0.96;
            CancelSettingsClose();
            SettingsPanel.Visibility = Visibility.Visible;
            // v2 設定係分頁之一，轉分頁唔行 motion（淡入閃）；
            // ui_V1 照舊淡入輕升，唔由 25% 透穿後面。
            if (_uiVersion == 2)
                ResetXpPanelMotion(SettingsPanel);
            else
                FadeSlideIn(SettingsPanel, fromY: 10, fromOpacity: fromOpacity);
            EnsureOutputDeviceListAsync(); // 背景列舉+過期失效，唔卡開設定嗰下
        }
        else
        {
            CloseSettingsPanelAnimated();
        }
        NavRecord();
    }

    private void InitSettingsPanel()
    {
        DiscordCheck.IsChecked = DiscordEnabled;
        DiscordPausedCheck.IsChecked = DiscordShowPaused;
        DiscordCoverCheck.IsChecked = DiscordUploadCover;
        GaplessCheck.IsChecked = AudioSettings.Gapless;
        NormalizeCheck.IsChecked = AudioSettings.Normalize;
        EqCheck.IsChecked = AudioSettings.EqEnabled;
        CrossfadeSlider.Value = AudioSettings.CrossfadeSecs;
        UpdateCrossfadeText();
        // 輸出裝置清單延到第一次開設定先枚舉（見 SettingsButton_Click）
        // EQ 十段滑桿
        var gains = AudioSettings.EqGains();
        for (int i = 0; i < AudioSettings.EqFreqs.Length; i++)
        {
            int band = i;
            var grid = new Grid { Margin = new Thickness(0, 4, 0, 4) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
            string freq = AudioSettings.EqFreqs[i] >= 1000
                ? $"{AudioSettings.EqFreqs[i] / 1000.0:0.#}kHz"
                : $"{AudioSettings.EqFreqs[i]}Hz";
            var label = new TextBlock
            {
                Text = freq, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
            };
            // 資源引用跟主題變色，唔好 FindResource 快照舊色
            label.SetResourceReference(
                TextBlock.ForegroundProperty, "MutedBrush");
            var value = new TextBlock
            {
                Text = $"{gains[i]:+0;-0;0} dB", FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            value.SetResourceReference(
                TextBlock.ForegroundProperty, "MutedBrush");
            var slider = new Slider
            {
                Minimum = -12, Maximum = 12, Value = Math.Round(gains[i]),
                Style = (Style)FindResource("FlatSlider"),
                IsMoveToPointEnabled = true,
                TickFrequency = 1, IsSnapToTickEnabled = true,
            };
            slider.ValueChanged += (_, e) =>
            {
                value.Text = $"{e.NewValue:+0;-0;0} dB";
                if (!_settingsReady) return;
                AppSettings.SetDouble($"eq{band}", e.NewValue);
                _eq?.Update(AudioSettings.EqGains(), AudioSettings.EqEnabled);
            };
            Grid.SetColumn(label, 0);
            var reset = SliderResetButton(22, () => slider.Value = 0);
            Grid.SetColumn(reset, 1);
            Grid.SetColumn(slider, 2);
            Grid.SetColumn(value, 3);
            grid.Children.Add(label);
            grid.Children.Add(reset);
            grid.Children.Add(slider);
            grid.Children.Add(value);
            EqPanel.Children.Add(grid);
            _eqSliders.Add(slider);
        }
        _settingsReady = true;
    }

    private void UpdateCrossfadeText()
    {
        double v = CrossfadeSlider.Value;
        CrossfadeValueText.Text = v <= 0 ? "關" : $"{v:0} 秒";
    }

    private void AudioSetting_Click(object sender, RoutedEventArgs e)
    {
        if (!_settingsReady) return;
        AppSettings.Set("gapless", GaplessCheck.IsChecked == true ? "1" : "0");
        AppSettings.Set("normalize", NormalizeCheck.IsChecked == true ? "1" : "0");
        AppSettings.Set("eqEnabled", EqCheck.IsChecked == true ? "1" : "0");
        _norm?.SetEnabled(AudioSettings.Normalize);
        _eq?.Update(AudioSettings.EqGains(), AudioSettings.EqEnabled);
    }

    private void CrossfadeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateCrossfadeText();
        if (_settingsReady) AppSettings.SetDouble("crossfadeSecs", e.NewValue);
    }

    private void CrossfadeReset_Click(object sender, RoutedEventArgs e)
        => CrossfadeSlider.Value = 0;

    private void EqReset_Click(object sender, RoutedEventArgs e)
    {
        foreach (var slider in _eqSliders) slider.Value = 0;
    }

    private void OutputDeviceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsReady || !_deviceListReady) return;
        AppSettings.SetDouble("outputDevice", OutputDeviceBox.SelectedIndex - 1);
        // 即時生效：播緊就由目前位置重建管線去新裝置
        if (_current != null && _reader != null)
        {
            bool wasPlaying = _output?.PlaybackState == PlaybackState.Playing;
            double pos = _reader.CurrentTime.TotalSeconds;
            StartPlayback(_current, pos, autoplay: wasPlaying, useSkip: pos > 0);
        }
    }

    // 捲動時預載附近封面（行高 42px 估算首行 index）
    private void HookTrackListScroll()
    {
        TrackList.ApplyTemplate();
        var sv = FindScrollViewer(TrackList);
        if (sv == null) return;
        // 去抖：捲動每郁一像素都觸發 ScrollChanged，舊版每次都開
        // 一條預載 loop，排隊封面工作塞滿背景。停低 150ms 先預載。
        var debounce = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(150),
        };
        int pendingFirst = 0;
        debounce.Tick += (_, _) =>
        {
            debounce.Stop();
            PreloadCoversAround(pendingFirst);
        };
        sv.ScrollChanged += (_, e) =>
        {
            if (Math.Abs(e.VerticalChange) < 1) return;
            pendingFirst = (int)(e.VerticalOffset / 42);
            debounce.Stop();
            debounce.Start();
        };
    }

    private static ScrollViewer? FindScrollViewer(System.Windows.DependencyObject root)
    {
        if (root is ScrollViewer self) return self;
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv) return sv;
            var found = FindScrollViewer(child);
            if (found != null) return found;
        }
        return null;
    }
}
