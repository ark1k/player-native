using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using NAudio.Wave;

namespace MusicPlayerNative;

// 功能接通批次：之前好多模組/設定淨係存咗 key 或者寫咗引擎，
// 冇消費端（正常播放路徑冇音效鏈、靜音掣唔存在、歌詞撳句唔跳、
// 清單改名/刪除/自訂封面冇入口、自動掃描開關冇人讀、外觀/效能
// 一批開關冇人讀）。呢度集中接通，入口喺 MainWindow.xaml /
// Batch20 設定頁，唔再寫新引擎。
public partial class MainWindow
{
    private bool _wiringReady;

    private void InitWiring()
    {
        if (_wiringReady) return;
        _wiringReady = true;
        LyricsList.ContextMenu = BuildLyricsContextMenu();
        FsLyricsList.ContextMenu = BuildLyricsContextMenu();
        PlaylistPanel.ContextMenu = BuildPlaylistAreaContextMenu();
        UpdateMuteIcon();
        ApplyLyricsFontSize();
        ApplyAppearanceExtras();
    }

    // ---------- 音訊鏈（正常/背景/預載/crossfade 共用同一條） ----------
    // 舊版斷點：StartPlaybackAsync（平時撳歌/seek 行嗰條）砌鏈嗰陣
    // 冇 AudioFx 前後段，變速/移調/略過靜音/混響/防削波淨係
    // crossfade 同步路先有；SeekTo 原地重 Init 仲淨係包 EQ，
    // seek 完混響/limiter 即刻冇咗。而家一條 BuildAudioChain，
    // 鏈頭存 _chainHead，seek 重 Init 用返成條。無縫預載 deck
    // （GaplessPreload.cs）喺背景用同一函數砌鏈，換入嗰陣再
    // ApplyAudioFxSettings 重套最新設定。
    private AudioFxFrontEnd? _fxFront;
    private AudioFxBackEnd? _fxBack;
    private ISampleProvider? _chainHead;

    private (ISampleProvider Head, AudioFxFrontEnd Front,
        NormalizeSampleProvider Norm, EqSampleProvider Eq,
        AudioFxBackEnd Back) BuildAudioChain(
            ISampleProvider source, double startSecs)
    {
        var front = new AudioFxFrontEnd(source)
        {
            Speed = AppSettings.EffectivePlaySpeed,
            // 保持音高預設開（跟舊版）；熄咗音高跟速度變（黑膠式）。
            Mode = AppSettings.Get("keepPitch") == "0"
                ? SpeedMode.Resample : SpeedMode.KeepPitch,
            PitchSemitones = Math.Clamp(
                AppSettings.GetDouble("pitchSemitones", 0), -12, 12),
            SkipTrailingSilenceEnabled =
                AppSettings.Get("skipSilence") == "1",
        };
        front.Reset(startSecs);
        var norm = new NormalizeSampleProvider(front, AudioSettings.Normalize);
        var eq = new EqSampleProvider(
            norm, AudioSettings.EqGains(), AudioSettings.EqEnabled);
        double reverb = Math.Clamp(AppSettings.GetDouble("reverbMix", 0), 0, 100);
        var back = new AudioFxBackEnd(eq)
        {
            ReverbWet = reverb / 100.0,
            ReverbEnabled = reverb > 0,
            LimiterEnabled = AppSettings.Get("preventClipping") != "0",
        };
        return (new TapSampleProvider(back), front, norm, eq, back);
    }

    // 目前實際播放速度（音樂秒數/牆鐘秒數）：結尾/crossfade 判定
    // 全部用呢個換算，唔好直接用設定值猜（keepPitch 有夾範圍）。
    private double EffectivePlaySpeed => _fxFront?.EffectiveSpeed
        ?? AppSettings.EffectivePlaySpeed;

    // 設定頁改音效即時套用到播緊嗰條鏈，唔使切歌。
    private void ApplyLiveAudioFx()
        => ApplyAudioFxSettings(_fxFront, _fxBack, _current);

    // 將最新音效設定套到指定一條鏈：播緊嗰條即時生效；預載 deck
    // 砌好之後用戶可能改過速度/移調/混響，換入嗰陣用呢個重套，
    // 唔好播返預載嗰刻嘅舊設定（已預填嗰 0.3 秒除外）。
    private void ApplyAudioFxSettings(AudioFxFrontEnd? front,
        AudioFxBackEnd? back, Track? scanTrack)
    {
        if (front != null)
        {
            front.Speed = AppSettings.EffectivePlaySpeed;
            front.Mode = AppSettings.Get("keepPitch") == "0"
                ? SpeedMode.Resample : SpeedMode.KeepPitch;
            front.PitchSemitones = Math.Clamp(
                AppSettings.GetDouble("pitchSemitones", 0), -12, 12);
            bool skip = AppSettings.Get("skipSilence") == "1";
            bool wasSkip = front.SkipTrailingSilenceEnabled;
            front.SkipTrailingSilenceEnabled = skip;
            if (skip && !wasSkip && scanTrack != null)
                ScheduleTrailingSilenceScan(scanTrack, front);
        }
        if (back != null)
        {
            double reverb = Math.Clamp(
                AppSettings.GetDouble("reverbMix", 0), 0, 100);
            back.ReverbWet = reverb / 100.0;
            back.ReverbEnabled = reverb > 0;
            back.LimiterEnabled =
                AppSettings.Get("preventClipping") != "0";
        }
    }

    // 略過結尾靜音：背景掃最後有聲位置填入前置段；掃描用獨立
    // reader，唔掂播緊嗰個。切歌/換鏈之後舊結果唔好填入新鏈。
    private readonly Dictionary<string, double> _audibleEndCache = new();
    private readonly HashSet<string> _audibleEndScanning = new();

    // 快取鍵包埋檔案大小+修改時間：同一路徑換咗檔案（重 rip/
    // 換版本）唔好用返舊掃描結果截錯尾。
    private static string AudibleEndCacheKey(string path)
    {
        try
        {
            var fi = new System.IO.FileInfo(path);
            return $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        }
        catch { return path; }
    }

    // 掃描結果套用把關：有聲結尾貼住分曲起點、或者播緊嗰條鏈
    // 已經播過咗嗰點好耐，都唔套用——前者多數係 seek 掃描出錯
    // 嘅假結尾，套用會即刻截斷成首歌跳走；後者係遲到嘅結果，
    // 唔好開無縫/結尾靜音嗰下即刻截尾。預載 deck 唔係播緊嗰條
    // 鏈，唔可以用目前歌位置判斷，淨係查起點。
    private bool AudibleEndUsable(Track track, AudioFxFrontEnd front,
        double end)
    {
        if (!double.IsFinite(end)) return true; // Infinity = 唔略過
        if (end <= (track.CueStartSecs ?? 0) + 1) return false;
        if (ReferenceEquals(_fxFront, front) && _current == track
            && end <= HeardAbsSecs() + 0.25)
            return false;
        return true;
    }

    private void ScheduleTrailingSilenceScan(Track track, AudioFxFrontEnd front)
    {
        if (AppSettings.Get("skipSilence") != "1") return;
        string path = track.RealPath;
        string cacheKey = AudibleEndCacheKey(path);
        lock (_audibleEndCache)
        {
            if (_audibleEndCache.TryGetValue(cacheKey, out double cached))
            {
                // 遲到結果之前因為播過咗嗰點俾拒絕、seek 返轉頭
                // 之後再叫到呢度會重新判定套用，唔會永遠唔略過。
                front.AudibleEndSeconds = AudibleEndUsable(track, front, cached)
                    ? cached : double.PositiveInfinity;
                return;
            }
            if (!_audibleEndScanning.Add(cacheKey)) return; // 掃緊唔重複掃
        }
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var info = TrailingSilenceDetector.FindAudibleEnd(path);
                // 成首靜音（AudibleEnd=0）/靜音尾短過 0.5 秒都唔略過，
                // 照播到自然結尾，唔好為咗少少尾提早截斷觸發跳歌。
                double end = info.ShouldSkip()
                    ? info.AudibleEndSeconds
                    : double.PositiveInfinity;
                lock (_audibleEndCache)
                {
                    if (_audibleEndCache.Count > 2000) _audibleEndCache.Clear();
                    _audibleEndCache[cacheKey] = end;
                }
                if (ReferenceEquals(_fxFront, front) && _current == track
                    && AudibleEndUsable(track, front, end))
                    front.AudibleEndSeconds = end;
            }
            catch { /* 掃唔到就照播到尾，唔阻播放 */ }
            finally
            {
                lock (_audibleEndCache) _audibleEndScanning.Remove(cacheKey);
            }
        });
    }

    // ---------- 靜音掣 ----------
    // 舊版底欄喇叭圖示係靜態 Path，撳唔到；_preMuteVolume 存咗
    // 冇人用。而家係掣：撳靜音記低音量、再撳還原；拖音量去 0
    // 圖示同步變靜音樣（跟舊版）。
    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        if (VolumeSlider.Value > 0)
        {
            _preMuteVolume = VolumeSlider.Value;
            VolumeSlider.Value = 0;
        }
        else
        {
            VolumeSlider.Value = _preMuteVolume > 0 ? _preMuteVolume : 80;
        }
        UpdateMuteIcon();
    }

    private bool? _muteIconState;

    private void UpdateMuteIcon()
    {
        bool muted = VolumeSlider.Value <= 0;
        // 靜音圖示 shape morph：聲波弧線變交叉/交叉彎返聲波；
        // 第一次同步即時定形，拖音量期間重複叫、狀態冇變唔重播
        if (_muteIconState == null)
            Motion.MorphMute(MuteMorphPath, MuteIcon, muted,
                immediate: true);
        else if (_muteIconState != muted)
            Motion.MorphMute(MuteMorphPath, MuteIcon, muted);
        _muteIconState = muted;
        MuteButton.ToolTip = muted ? "取消靜音" : "靜音";
    }

    // ---------- 播放時保持螢幕開啟 ----------
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    private void UpdateKeepScreenOn()
    {
        bool want = AppSettings.Get("keepScreenOn") == "1" && IsPlayingState;
        // ES_CONTINUOUS | ES_DISPLAY_REQUIRED | ES_SYSTEM_REQUIRED；
        // 唔要嗰陣淨 ES_CONTINUOUS 清走要求，唔好成日唔俾熄屏。
        SetThreadExecutionState(want ? 0x80000003u : 0x80000000u);
    }

    // ---------- 歌詞：撳句跳轉 / 右鍵 / 字體 / 跟隨 ----------
    // 撳有時間戳嘅行即 seek 去嗰句（減返逐首偏移，先同高亮對齊）；
    // 無時間戳（純文字歌詞/狀態行）撳咗冇反應，唔亂跳。
    private void LyricsList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_current == null) return;
        if (e.OriginalSource is not FrameworkElement fe
            || fe.DataContext is not LyricLine line
            || line.TimeSecs < 0)
            return;
        double rel = Math.Max(0,
            line.TimeSecs - LyricsExtra.GetLyricsOffset(_current));
        double dur = CurrentRelDuration();
        if (dur > 0) rel = Math.Min(rel, Math.Max(0, dur - 0.05));
        SeekTo(rel + (_current.CueStartSecs ?? 0));
        e.Handled = true;
    }

    private ContextMenu BuildLyricsContextMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string text, Action act)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) => act();
            return mi;
        }
        menu.Items.Add(Item("編輯歌詞…", EditCurrentLyrics));
        menu.Items.Add(Item("匯出歌詞…", ExportCurrentLyrics));
        menu.Items.Add(Item("手動載入歌詞…", LoadLyricsManually));
        menu.Items.Add(Item("重新搜尋歌詞", ResearchCurrentLyrics));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("偏移 −0.5 秒", () => AdjustCurrentLyricsOffset(-0.5)));
        menu.Items.Add(Item("偏移 +0.5 秒", () => AdjustCurrentLyricsOffset(0.5)));
        menu.Items.Add(Item("重設偏移", ResetCurrentLyricsOffset));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("清除歌詞快取", ClearLyricsCache));
        return menu;
    }

    private void LyricsEditButton_Click(object sender, RoutedEventArgs e)
        => EditCurrentLyrics();

    private void LyricsResearchButton_Click(object sender, RoutedEventArgs e)
        => ResearchCurrentLyrics();

    // 全螢幕「取消同步」掣（舊版歌詞頁跟隨掣）：停同步跟隨捲動，
    // 自由捲去其他段落唔俾拉返目前句，高亮照跟唱到邊句。
    // 同設定「跟隨捲動」同一個 lyricsFollow 開關，兩邊即時同步
    // （watcher 負責更新掣字/設定勾選，開返即刻置中目前行）；
    // 選擇存設定檔，重開程式記得。
    private void LyricsSyncButton_Click(object sender, RoutedEventArgs e)
    {
        bool on = !LyricsFollowSetting;
        AppSettings.Set("lyricsFollow", on ? "1" : "0");
        RefreshLyricsSyncButton();
        StatusText.Text = on
            ? "歌詞同步跟隨已恢復"
            : "已取消歌詞同步跟隨，可自由捲動";
    }

    private void RefreshLyricsSyncButton()
    {
        if (FsLyricsSyncButton != null)
            FsLyricsSyncButton.Content =
                LyricsFollowSetting ? "取消同步" : "恢復同步";
    }

    private void LyricsOffsetMinus_Click(object sender, RoutedEventArgs e)
        => AdjustCurrentLyricsOffset(-0.5);

    private void LyricsOffsetPlus_Click(object sender, RoutedEventArgs e)
        => AdjustCurrentLyricsOffset(0.5);

    private void LyricsOffsetReset_Click(object sender, RoutedEventArgs e)
        => ResetCurrentLyricsOffset();

    // 「清除歌詞」：清目前顯示，唔刪歌詞檔／快取／編輯版，
    // 同時記低呢首唔再自動載入/線上搜尋/預載（重開都記得）；
    // 用戶親手重新搜尋、編輯儲存、手動載入先解除。
    // generation 令清除前未返嘅載入唔好將歌詞塞返出嚟。
    private void LyricsClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) { StatusText.Text = "未播放歌曲"; return; }
        LyricsExtra.SetLyricsCleared(_current, true);
        _lyricsLoadGen++;
        CancelLyricsLoad(); // 進行中搜尋即刻取消，唔好寫返快取
        InvalidateXpLyricCache();
        _currentLyricsRaw = null;
        _currentLyricsRawPath = null;
        ClearActiveLyricHighlight();
        _lyricLines = new List<LyricLine>
            { new() { Text = "找不到歌詞" } };
        _lyricLinesTrackPath = _current.Path;
        ApplyLyricsFontSize();
        LyricsList.ItemsSource = _lyricLines;
        FsLyricsList.ItemsSource = _lyricLines;
        ResetLyricsScrollToStart();
        UpdateFormatPill();
        StatusText.Text = "歌詞已清除，不會再自動搜尋";
    }

    // 重新搜尋唔預先清線上快取：forceOnlineSearch 已保證上網，
    // 搵到同步會覆寫快取，搵唔到/得純文字就保留舊同步詞唔降級。
    // 之前先刪快取再搜，評分一時搵唔返就永久失去之前嗰份動態詞。
    // 編輯版保留：有編輯版嗰陣讀取次序第一位仍然係佢，狀態列講明。
    private void ResearchCurrentLyrics()
    {
        // 目標用畫面顯示緊嗰首：切歌預備期間 _current 仲係舊歌，
        // 用舊歌做目標會俾 LoadLyricsAsync 嘅 DisplayTrack guard
        // 截走，搜尋根本冇開始、狀態列停喺「重新搜尋歌詞中…」。
        var track = DisplayTrack ?? _current;
        if (track == null) { StatusText.Text = "未播放歌曲"; return; }
        // 線上歌詞熄咗：唔好刪快取/解除清除記號之後又搜唔到，
        // 白白唔見咗原本嗰份詞。
        if (AppSettings.Get("onlineLyrics") == "0")
        {
            StatusText.Text = "線上歌詞已關閉，未重新搜尋（快取保留）";
            return;
        }
        // 親手重新搜尋即解除清除記號，之後照常自動載入。
        LyricsExtra.SetLyricsCleared(track, false);
        bool hasEdited = LyricsExtra.TryReadEditedLyrics(track) != null;
        InvalidateXpLyricCache();
        StatusText.Text = hasEdited
            ? "目前顯示編輯版歌詞（優先），未覆蓋"
            : "重新搜尋歌詞中…";
        _ = LoadLyricsAsync(track, forceOnlineSearch: true);
    }

    // 歌詞字體大小設定消費端：右面板跟設定，全螢幕按比例放大。
    internal static double LyricsFontSizeSetting =>
        Math.Clamp(AppSettings.GetDouble("lyricsFontSize", 15), 12, 32);

    private void ApplyLyricsFontSize()
    {
        // 設定只讀一次，唔好逐行入鎖+解析四次
        double size = LyricsFontSizeSetting;
        foreach (var line in _lyricLines)
        {
            line.FontSize = size;
            line.LineHeight = size * 1.75;
            line.FsFontSize = size * 1.45;
            line.FsLineHeight = size * 1.45 * 1.75;
        }
    }

    internal static bool LyricsFollowSetting =>
        AppSettings.Get("lyricsFollow") != "0";

    // ---------- 播放清單：右鍵改名/刪除/自訂封面/加入歌曲 ----------
    // 舊版側欄清單右鍵可新增/刪除，清單頁可改名+自訂圖片；
    // 原生 Rename/Delete 函數寫好但冇入口。而家側欄每行右鍵選單
    // 齊晒，空白位右鍵新增（跟舊版）。
    private ContextMenu BuildPlaylistAreaContextMenu()
    {
        var menu = new ContextMenu();
        var add = new MenuItem { Header = "新增播放清單" };
        add.Click += (_, _) => CreatePlaylistPrompt();
        menu.Items.Add(add);
        return menu;
    }

    internal void AttachPlaylistContextMenu(Button btn, string playlistId)
    {
        var menu = new ContextMenu();
        MenuItem Item(string text, Action act)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) => act();
            return mi;
        }
        menu.Items.Add(Item("加入歌曲…",
            () => _ = PickAndAddToPlaylistAsync(playlistId)));
        menu.Items.Add(Item("加入資料夾…",
            () => _ = PickFolderAndAddToPlaylistAsync(playlistId)));
        menu.Items.Add(Item("改名…", () => RenamePlaylist(playlistId)));
        menu.Items.Add(Item("自訂封面…", () => PickPlaylistCover(playlistId)));
        menu.Items.Add(Item("清除自訂封面", () => ClearPlaylistCover(playlistId)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("刪除播放清單", () =>
        {
            int i = _playlists.FindIndex(p => p.Id == playlistId);
            if (i < 0) return;
            ShowConfirmDialog("刪除播放清單",
                $"確定刪除播放清單「{_playlists[i].Name}」？歌曲檔案不會被刪除。",
                "刪除", () =>
                {
                    DeletePlaylist(playlistId);
                    if (_navKind == "playlist")
                        SetNavKind("全部歌曲", null, "all");
                });
        }));
        btn.ContextMenu = menu;
    }

    private async System.Threading.Tasks.Task PickAndAddToPlaylistAsync(string id)
    {
        var dlg = new OpenFileDialog
        {
            Multiselect = true, Title = "加入歌曲到播放清單",
            Filter = "音樂檔案|*.flac;*.mp3;*.m4a;*.wav;*.ogg;*.opus;*.aac;*.wma;*.aiff;*.cue|所有檔案|*.*",
        };
        if (dlg.ShowDialog() == true)
            await AddPathsToPlaylistAsync(id, dlg.FileNames);
    }

    private async System.Threading.Tasks.Task PickFolderAndAddToPlaylistAsync(string id)
    {
        var dlg = new OpenFolderDialog { Title = "加入資料夾到播放清單" };
        if (dlg.ShowDialog() == true)
            await AddPathsToPlaylistAsync(id, new[] { dlg.FolderName });
    }

    // 入庫之後邊啲歌屬於今次俾嘅路徑：新入庫嘅歌 + 本來已喺庫、
    // 路徑啱啱揀中（檔案本身、資料夾入面、或者同名 .cue 嘅分曲）
    // 嘅歌。beforePaths 係入庫前 _all 嘅路徑集——唔可以用序號判
    // 新歌，AddPathsToLibraryAsync 之後 ApplySavedSortMode 會重排
    // _all，序號尾段唔再係新歌，會加錯歌入清單/讚好。
    private List<Track> TracksMatchingPaths(
        string[] paths, HashSet<string> beforePaths)
    {
        var wanted = new HashSet<string>(
            paths.Where(File.Exists), StringComparer.OrdinalIgnoreCase);
        // 拖 .cue 而分曲已喺庫：分曲 Path 係音訊檔#cue:N，同 .cue
        // 檔路徑對唔上；用同資料夾同名（stem）對照返成組分曲。
        var cueStems = new HashSet<string>(
            wanted.Where(LibraryMgmt.IsCuePath).Select(p =>
                Path.Combine(Path.GetDirectoryName(p) ?? "",
                    Path.GetFileNameWithoutExtension(p))),
            StringComparer.OrdinalIgnoreCase);
        var folders = paths.Where(Directory.Exists)
            .Select(f => Path.GetFullPath(f).TrimEnd(
                Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .ToList();
        var result = new List<Track>();
        foreach (var t in _all)
        {
            bool isNew = !beforePaths.Contains(t.Path);
            if (!isNew
                && !wanted.Contains(t.Path)
                && !wanted.Contains(t.RealPath)
                && !folders.Any(f => t.RealPath.StartsWith(
                    f, StringComparison.OrdinalIgnoreCase))
                && !(cueStems.Count > 0
                    && t.Path.Contains("#cue:")
                    && cueStems.Contains(Path.Combine(
                        Path.GetDirectoryName(t.RealPath) ?? "",
                        Path.GetFileNameWithoutExtension(t.RealPath)))))
                continue;
            result.Add(t);
        }
        return result;
    }

    private HashSet<string> LibraryPathSnapshot() => new(
        _all.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);

    // 加入清單同時入音樂庫（跟舊版），清單內唔重複。
    // anchorPath 非 null = 拖入清單頁主清單揀咗插入位置（舊版
    // applyDropInsert 清單分支）：拖入嘅歌（已在清單嘅一樣）
    // 搬去錨點之前/之後，音樂庫次序唔郁。
    private async System.Threading.Tasks.Task AddPathsToPlaylistAsync(
        string id, string[] paths,
        string? anchorPath = null, bool anchorAfter = false)
    {
        var beforePaths = LibraryPathSnapshot();
        await AddPathsToLibraryAsync(paths);
        int i = _playlists.FindIndex(p => p.Id == id);
        if (i < 0) return;
        var tracks = TracksMatchingPaths(paths, beforePaths);
        if (tracks.Count == 0) return; // 保留入庫嗰邊嘅狀態提示
        int added = 0;
        foreach (var t in tracks)
        {
            if (!_playlists[i].Paths.Contains(t.Path,
                    StringComparer.OrdinalIgnoreCase))
            {
                _playlists[i].Paths.Add(t.Path);
                added++;
            }
        }
        if (anchorPath != null)
            MovePathsToAnchor(_playlists[i].Paths,
                tracks.Select(t => t.Path).ToList(),
                anchorPath, anchorAfter);
        bool ok = SaveNativePlaylists();
        BuildPlaylistNav();
        if (_navKind == "playlist" && _navPlaylistId == _playlists[i].Id)
        {
            _navOrder = new List<string>(_playlists[i].Paths);
            ApplyFilter();
        }
        ReportSaveResult(ok, added > 0
            ? $"已加入 {added} 首到「{_playlists[i].Name}」"
            : anchorPath != null
                ? $"已將 {tracks.Count} 首歌曲移到「{_playlists[i].Name}」指定位置"
                : $"已在「{_playlists[i].Name}」中，沒有重複加入");
    }

    // 加入讚好同時入音樂庫，已經讚好嘅唔重複、唔會俾 Toggle 反轉
    // 取消。讚好記錄跟 ToggleLiked 同一套（_likedAdded/_likedRemoved/
    // _likedOrder + SaveLikedFiles），重開跟到。
    private async System.Threading.Tasks.Task AddPathsToLikedAsync(
        string[] paths)
    {
        var beforePaths = LibraryPathSnapshot();
        await AddPathsToLibraryAsync(paths);
        var tracks = TracksMatchingPaths(paths, beforePaths);
        if (tracks.Count == 0) return; // 保留入庫嗰邊嘅狀態提示
        int added = 0;
        foreach (var t in tracks)
        {
            bool wasLiked = t.IsLiked
                && _likedOrder.Contains(
                    t.Path, StringComparer.OrdinalIgnoreCase);
            t.IsLiked = true;
            _likedRemoved.Remove(t.Path);
            _likedAdded.Add(t.Path);
            if (!_likedOrder.Contains(
                    t.Path, StringComparer.OrdinalIgnoreCase))
                _likedOrder.Add(t.Path);
            if (!wasLiked) added++;
        }
        SaveLikedFiles();
        BuildPlaylistNav(); // 讚好行數量 + _likedCountText 一齊更新
        UpdateNowHeart();
        if (_navKind == "liked")
        {
            _navOrder = new List<string>(_likedOrder);
            ApplyFilter();
        }
        StatusText.Text = added > 0
            ? $"已加入 {added} 首到「讚好過的歌曲」"
            : "已在「讚好過的歌曲」中，沒有重複加入";
    }

    // 自訂清單封面：複製去自己資料夾，路徑存設定 plCover:<id>；
    // 側欄圖示位顯示佢，唔再係藍色清單圖示（RestylePlaylistNav 讀）。
    internal static string? PlaylistCoverPath(string id)
    {
        string? p = AppSettings.Get("plCover:" + id);
        return !string.IsNullOrWhiteSpace(p) && File.Exists(p) ? p : null;
    }

    private void PickPlaylistCover(string id)
    {
        var dlg = new OpenFileDialog
        {
            Title = "自訂播放清單封面",
            Filter = "圖片|*.jpg;*.jpeg;*.png;*.webp;*.bmp",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            string dir = Path.Combine(NativeDataDir, "plcovers");
            Directory.CreateDirectory(dir);
            string dest = Path.Combine(dir,
                Convert.ToHexString(
                    System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(id)))[..16]
                + Path.GetExtension(dlg.FileName));
            File.Copy(dlg.FileName, dest, overwrite: true);
            AppSettings.Set("plCover:" + id, dest);
            BuildPlaylistNav();
            StatusText.Text = "播放清單封面已更新";
        }
        catch (Exception ex) { StatusText.Text = $"封面設定失敗：{ex.Message}"; }
    }

    private void ClearPlaylistCover(string id)
    {
        AppSettings.Set("plCover:" + id, "");
        BuildPlaylistNav();
        StatusText.Text = "已清除自訂封面";
    }

    // 從目前播放清單移除（唔刪音樂庫）；讚好頁就取消讚好。
    internal void RemoveTracksFromCurrentPlaylist(List<Track> tracks)
    {
        // 去重認物件唔認名：同名唔同檔刪一首唔掂另一首。
        tracks = tracks.Distinct().ToList();
        if (tracks.Count == 0) return;
        if (_navKind == "liked")
        {
            foreach (var t in tracks.Where(t => t.IsLiked))
                ToggleLiked(t);
            return;
        }
        var pl = CurrentPlaylist();
        if (pl.Id == null) return;
        var remove = new HashSet<string>(
            tracks.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);
        int n = pl.Paths.RemoveAll(p => remove.Contains(p));
        if (n == 0) return;
        bool ok = SaveNativePlaylists();
        _navOrder = new List<string>(pl.Paths);
        _queue = NavTracks();
        if (_shuffle) SyncShuffleQueue(syncBaseMembership: true);
        InvalidateGaplessPreload();
        RefreshQueuePanel();
        BuildPlaylistNav();
        ApplyFilter();
        ReportSaveResult(ok, $"已從「{pl.Name}」移除 {n} 首");
    }

    // ---------- 自動掃描已加入資料夾 ----------
    // 開關預設關（跟舊版）：關閉時重新整理唔掃資料夾（舊原生版
    // 無條件掃，違反預設）；開啟時啟動+重新整理掃全部已知資料夾，
    // 已移除嘅歌唔復活（respectRemoved）。
    internal List<string> KnownScanFolders()
    {
        var folders = new List<string>();
        try
        {
            string? json = AppSettings.Get("scanFolders");
            if (!string.IsNullOrWhiteSpace(json))
                folders.AddRange(
                    JsonSerializer.Deserialize<List<string>>(json)
                    ?? new List<string>());
        }
        catch { /* 壞咗當冇 */ }
        string? single = AppSettings.Get("scanFolder");
        if (!string.IsNullOrWhiteSpace(single)
            && !folders.Contains(single, StringComparer.OrdinalIgnoreCase))
            folders.Add(single);
        return folders.Where(Directory.Exists).ToList();
    }

    internal void RememberScanFolder(string folder)
    {
        var folders = KnownScanFolders();
        if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase))
            folders.Add(folder);
        AppSettings.Set("scanFolders", JsonSerializer.Serialize(folders));
        AppSettings.Set("scanFolder", folder);
    }

    internal async System.Threading.Tasks.Task AutoScanKnownFoldersAsync()
    {
        if (AppSettings.Get("autoScanFolders") != "1") return;
        var folders = KnownScanFolders();
        if (folders.Count == 0) return;
        await AddPathsToLibraryAsync(folders, respectRemoved: true);
    }

    // ---------- 外觀/效能開關消費端 ----------
    // uiFont / searchCentered / frostedGlass / spectrum / coverRotate /
    // animations / animSpeed / smoothScroll 之前全部淨存 key。
    private bool _searchLayoutHooked;

    // 搜尋欄版面：置中 440 置中；熄置中貼左、闊度上限 520
    // 跟欄寬收窄。父 Grid 大細變（拉窗/側欄收展）即時重夾，
    // 唔使等重開或者切頁先還原。
    private void UpdateSearchBorderLayout()
    {
        if (!_searchLayoutHooked
            && SearchBorder.Parent is Grid searchRow)
        {
            _searchLayoutHooked = true;
            searchRow.SizeChanged += (_, _) => UpdateSearchBorderLayout();
        }
        bool centered = AppSettings.Get("searchCentered") == "1";
        double colWidth = SearchBorder.Parent is Grid row
            && row.ColumnDefinitions.Count > 0
            ? row.ColumnDefinitions[0].ActualWidth
            : 0;
        // Margin 右 12 留返同排序框距離；欄寬未量到（啟動首幀）
        // 就用上限值，SizeChanged 之後會再夾一次。
        double available = colWidth > 0
            ? Math.Max(0, colWidth - 12)
            : double.PositiveInfinity;
        SearchBorder.HorizontalAlignment = centered
            ? HorizontalAlignment.Center
            : HorizontalAlignment.Left;
        SearchBorder.Width = Math.Min(centered ? 440 : 520, available);
    }

    private void ApplyAppearanceExtras()
    {
        // 字體統一行 ApplyFontFamily（ui_V2 強制 Tahoma、清空還原
        // Segoe UI Variable）；呢度再寫一次會蓋走佢，ui_V2 都跟住變。
        // 搜尋欄置中：置中收窄，熄返即刻貼左還原。
        // 唔可以用 Stretch + MaxWidth 還原：WPF 喺可用闊度大過
        // MaxWidth 嗰陣會將 Stretch 當 Center 排，熄咗置中都
        // 留喺中間（用戶回報開完關唔返貼左根源）。改明確 Left
        // 對齊，闊度跟欄寬夾返上限 520，窄窗唔溢出。
        UpdateSearchBorderLayout();
        // 頻譜：右面板封面下細頻譜，開先畫（timer 喺下面）。
        bool spectrum = AppSettings.Get("spectrum") == "1";
        SpectrumCanvas.Visibility = spectrum
            ? Visibility.Visible : Visibility.Collapsed;
        if (spectrum) StartSpectrumTimer();
        else _spectrumTimer?.Stop();
        UpdateCoverRotation();
    }

    // 舊入口保留俾既有呼叫方（AlbumDrag 等），實際統一行 Motion。
    internal static bool AnimationsEnabled => Motion.Enabled;

    internal static double AnimSpeedFactor => Motion.Speed;

    internal static bool SmoothScrollEnabled =>
        AppSettings.Get("smoothScroll") != "0";

    // 預設開：未存過 frostedGlass 嘅新用戶即開；已存 0/1
    // 嘅用戶跟返自己選擇，唔覆蓋。
    internal static bool FrostedGlassEnabled =>
        AppSettings.GetBool("frostedGlass", true);

    // 頻譜：32 頻帶柱，AudioTap 供應；面板收起/暫停唔畫。
    private System.Windows.Threading.DispatcherTimer? _spectrumTimer;
    private readonly List<System.Windows.Shapes.Rectangle> _spectrumBars = new();
    private readonly List<System.Windows.Media.ScaleTransform>
        _spectrumScales = new();
    private double _spectrumLayoutW = double.NaN;
    private double _spectrumLayoutH = double.NaN;

    // 頻譜或視覺效果顯示緊先開音訊抽頭；收起/暫停/視窗隱藏即直通
    private void UpdateAudioTapEnabled()
    {
        AudioTap.Enabled = IsPlayingState && IsVisible
            && WindowState != WindowState.Minimized
            && ((SpectrumCanvas.Visibility == Visibility.Visible
                    && NowPanel.Visibility == Visibility.Visible)
                || _visualiserVisible);
    }

    private void StartSpectrumTimer()
    {
        _spectrumTimer ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        _spectrumTimer.Tick -= SpectrumTimer_Tick;
        _spectrumTimer.Tick += SpectrumTimer_Tick;
        _spectrumTimer.Start();
    }

    private void SpectrumTimer_Tick(object? sender, EventArgs e)
    {
        UpdateAudioTapEnabled();
        if (SpectrumCanvas.Visibility != Visibility.Visible
            || NowPanel.Visibility != Visibility.Visible || !IsPlayingState
            || !IsVisible || WindowState == WindowState.Minimized)
            return;
        double w = SpectrumCanvas.ActualWidth;
        double h = SpectrumCanvas.ActualHeight;
        if (w < 40 || h < 10) return;
        // 元素池重用：舊版每 50ms 清晒重建 32 個 Rectangle，
        // 每秒 640 個新元素製造 GC burst 拖音訊。
        var brush = (Brush)FindResource("AccentBrush");
        int bars = AudioTap.Bands.Length;
        double barW = w / bars;
        if (_spectrumBars.Count != bars
            || SpectrumCanvas.Children.Count != bars)
        {
            SpectrumCanvas.Children.Clear();
            _spectrumBars.Clear();
            _spectrumScales.Clear();
            _spectrumLayoutW = double.NaN;
            for (int i = 0; i < bars; i++)
            {
                var scale = new System.Windows.Media.ScaleTransform(1, 0);
                var r = new System.Windows.Shapes.Rectangle
                {
                    Fill = brush,
                    Opacity = 0.85,
                    RenderTransformOrigin = new System.Windows.Point(0.5, 1),
                    RenderTransform = scale,
                };
                _spectrumBars.Add(r);
                _spectrumScales.Add(scale);
                SpectrumCanvas.Children.Add(r);
            }
        }
        // 柱高用 RenderTransform ScaleY（底邊做原點向上縮），
        // 唔再每 50ms 改 32 條柱嘅 Width/Height/Left/Top 觸發
        // Canvas 重新排版；尺寸淨係畫布大細變咗先重排一次。
        // 視覺同舊版一樣：柱闊 barW-2、最低 2px、貼底。
        if (w != _spectrumLayoutW || h != _spectrumLayoutH)
        {
            _spectrumLayoutW = w;
            _spectrumLayoutH = h;
            for (int i = 0; i < bars; i++)
            {
                var rect = _spectrumBars[i];
                rect.Width = Math.Max(2, barW - 2);
                rect.Height = h;
                Canvas.SetLeft(rect, i * barW + 1);
                Canvas.SetTop(rect, 0);
            }
        }
        for (int i = 0; i < bars; i++)
        {
            double band = Math.Clamp(AudioTap.Bands[i] * 2.4, 0, 1);
            double scaleY = Math.Max(2, band * h) / h;
            var rect = _spectrumBars[i];
            if (!ReferenceEquals(rect.Fill, brush)) rect.Fill = brush;
            var scale = _spectrumScales[i];
            if (Math.Abs(scale.ScaleY - scaleY) > 0.001)
                scale.ScaleY = scaleY;
        }
    }

    // 封面旋轉：播放時右面板+全螢幕封面緩慢轉（黑膠式），
    // 暫停/熄開關即停返正。方形封面轉起嚟邊角會掃過邊框，
    // 所以同時縮到 0.92 內切，唔好穿出圓角框。
    private bool _coverRotating;
    private double _coverRotateSpeed;

    private void UpdateCoverRotation()
    {
        // 界面動畫熄咗封面唔轉（停返正）；animSpeed 改咗重啟
        // 動畫跟新速度，唔係轉緊嗰圈永遠舊時長。
        bool want = AppSettings.Get("coverRotate") == "1"
            && IsPlayingState && Motion.Enabled;
        bool speedChanged = want && _coverRotating
            && Math.Abs(_coverRotateSpeed - Motion.Speed) > 0.001;
        foreach (var img in new[] { PanelCoverImage, FsCoverImage })
        {
            if (want && (!_coverRotating || speedChanged))
            {
                var rotate = new RotateTransform();
                var scale = new ScaleTransform(0.92, 0.92);
                var group = new TransformGroup();
                group.Children.Add(scale);
                group.Children.Add(rotate);
                img.RenderTransformOrigin = new Point(0.5, 0.5);
                img.RenderTransform = group;
                rotate.BeginAnimation(RotateTransform.AngleProperty,
                    new DoubleAnimation(0, 360,
                        new Duration(TimeSpan.FromSeconds(
                            24 / Motion.Speed)))
                    {
                        RepeatBehavior = RepeatBehavior.Forever,
                    });
            }
            else if (!want && _coverRotating)
            {
                img.RenderTransform = null;
            }
        }
        _coverRotating = want;
        _coverRotateSpeed = Motion.Speed;
    }

}
