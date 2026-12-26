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
        HookSeekHover(SeekBar);
        HookSeekHover(FsSeekBar);
        UpdateMuteIcon();
        ApplyLyricsFontSize();
        ApplyAppearanceExtras();
    }

    // ---------- 音訊鏈（正常/背景/crossfade 三條路共用同一條） ----------
    // 舊版斷點：StartPlaybackAsync（平時撳歌/seek 行嗰條）砌鏈嗰陣
    // 冇 AudioFx 前後段，變速/移調/略過靜音/混響/防削波淨係
    // crossfade 同步路先有；SeekTo 原地重 Init 仲淨係包 EQ，
    // seek 完混響/limiter 即刻冇咗。而家一條 BuildAudioChain，
    // 鏈頭存 _chainHead，seek 重 Init 用返成條。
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
            Speed = Math.Clamp(AppSettings.GetDouble("playSpeed", 1.0), 0.5, 2.0),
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

    // 設定頁改音效即時套用到播緊嗰條鏈，唔使切歌。
    private void ApplyLiveAudioFx()
    {
        if (_fxFront != null)
        {
            _fxFront.Speed = Math.Clamp(
                AppSettings.GetDouble("playSpeed", 1.0), 0.5, 2.0);
            _fxFront.Mode = AppSettings.Get("keepPitch") == "0"
                ? SpeedMode.Resample : SpeedMode.KeepPitch;
            _fxFront.PitchSemitones = Math.Clamp(
                AppSettings.GetDouble("pitchSemitones", 0), -12, 12);
            bool skip = AppSettings.Get("skipSilence") == "1";
            bool wasSkip = _fxFront.SkipTrailingSilenceEnabled;
            _fxFront.SkipTrailingSilenceEnabled = skip;
            if (skip && !wasSkip && _current != null)
                ScheduleTrailingSilenceScan(_current, _fxFront);
        }
        if (_fxBack != null)
        {
            double reverb = Math.Clamp(
                AppSettings.GetDouble("reverbMix", 0), 0, 100);
            _fxBack.ReverbWet = reverb / 100.0;
            _fxBack.ReverbEnabled = reverb > 0;
            _fxBack.LimiterEnabled =
                AppSettings.Get("preventClipping") != "0";
        }
    }

    // 略過結尾靜音：背景掃最後有聲位置填入前置段；掃描用獨立
    // reader，唔掂播緊嗰個。切歌/換鏈之後舊結果唔好填入新鏈。
    private readonly Dictionary<string, double> _audibleEndCache = new();

    private void ScheduleTrailingSilenceScan(Track track, AudioFxFrontEnd front)
    {
        if (AppSettings.Get("skipSilence") != "1") return;
        string path = track.RealPath;
        lock (_audibleEndCache)
        {
            if (_audibleEndCache.TryGetValue(path, out double cached))
            {
                front.AudibleEndSeconds = cached;
                return;
            }
        }
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var info = TrailingSilenceDetector.FindAudibleEnd(path);
                // 成首靜音（AudibleEnd=0）唔好即刻切歌，當冇靜音尾。
                double end = info.AudibleEndSeconds > 0
                    ? info.AudibleEndSeconds
                    : double.PositiveInfinity;
                lock (_audibleEndCache)
                {
                    if (_audibleEndCache.Count > 2000) _audibleEndCache.Clear();
                    _audibleEndCache[path] = end;
                }
                if (ReferenceEquals(_fxFront, front) && _current == track)
                    front.AudibleEndSeconds = end;
            }
            catch { /* 掃唔到就照播到尾，唔阻播放 */ }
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

    private void UpdateMuteIcon()
    {
        bool muted = VolumeSlider.Value <= 0;
        MuteVolIcon.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
        MuteOffIcon.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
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

    private void LyricsOffsetMinus_Click(object sender, RoutedEventArgs e)
        => AdjustCurrentLyricsOffset(-0.5);

    private void LyricsOffsetPlus_Click(object sender, RoutedEventArgs e)
        => AdjustCurrentLyricsOffset(0.5);

    // 重新搜尋要先清呢首嘅線上快取先真係上網搵（舊版設定掣淨係
    // LoadLyricsAsync，快取命中即返，撳極都係舊詞）。編輯版保留：
    // 有編輯版嗰陣讀取次序第一位仍然係佢，狀態列講明。
    private void ResearchCurrentLyrics()
    {
        if (_current == null) { StatusText.Text = "未播放歌曲"; return; }
        var track = _current;
        bool hasEdited = LyricsExtra.TryReadEditedLyrics(track) != null;
        LyricsExtra.ClearLyricsCacheForTrack(track);
        StatusText.Text = hasEdited
            ? "已清線上快取；目前顯示編輯版歌詞（優先）"
            : "重新搜尋歌詞中…";
        _ = LoadLyricsAsync(track);
    }

    // 歌詞字體大小設定消費端：右面板跟設定，全螢幕按比例放大。
    internal static double LyricsFontSizeSetting =>
        Math.Clamp(AppSettings.GetDouble("lyricsFontSize", 15), 12, 32);

    private void ApplyLyricsFontSize()
    {
        foreach (var line in _lyricLines)
        {
            line.FontSize = LyricsFontSizeSetting;
            line.LineHeight = LyricsFontSizeSetting * 1.75;
            line.FsFontSize = LyricsFontSizeSetting * 1.45;
            line.FsLineHeight = LyricsFontSizeSetting * 1.45 * 1.75;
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
            if (MessageBox.Show(
                    $"確定刪除播放清單「{_playlists[i].Name}」？歌曲檔案不會被刪除。",
                    "刪除播放清單", MessageBoxButton.OKCancel,
                    MessageBoxImage.Warning) != MessageBoxResult.OK)
                return;
            DeletePlaylist(playlistId);
            if (_navKind == "playlist")
                SetNavKind("全部歌曲", null, "all");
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

    // 加入清單同時入音樂庫（跟舊版），清單內唔重複。
    private async System.Threading.Tasks.Task AddPathsToPlaylistAsync(
        string id, string[] paths)
    {
        int before = _all.Count;
        await AddPathsToLibraryAsync(paths);
        int i = _playlists.FindIndex(p => p.Id == id);
        if (i < 0) return;
        // 新入庫嘅歌 + 本來已喺庫、路徑啱啱揀中（檔案或資料夾入面）
        // 嘅歌都入清單。
        var wanted = new HashSet<string>(
            paths.Where(File.Exists), StringComparer.OrdinalIgnoreCase);
        var folders = paths.Where(Directory.Exists)
            .Select(f => Path.GetFullPath(f).TrimEnd(
                Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar)
            .ToList();
        int added = 0;
        for (int idx = 0; idx < _all.Count; idx++)
        {
            var t = _all[idx];
            bool isNew = idx >= before;
            if (!isNew && !wanted.Contains(t.RealPath)
                && !wanted.Contains(t.Path)
                && !folders.Any(f => t.RealPath.StartsWith(
                    f, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (!_playlists[i].Paths.Contains(t.Path,
                    StringComparer.OrdinalIgnoreCase))
            {
                _playlists[i].Paths.Add(t.Path);
                added++;
            }
        }
        bool ok = SaveNativePlaylists();
        BuildPlaylistNav();
        if (_navKind == "playlist" && _navTitle == _playlists[i].Name)
        {
            _navOrder = new List<string>(_playlists[i].Paths);
            ApplyFilter();
        }
        ReportSaveResult(ok,
            $"已加入 {added} 首到「{_playlists[i].Name}」");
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
        if (_navKind == "liked")
        {
            foreach (var t in tracks.Where(t => t.IsLiked))
                ToggleLiked(t);
            return;
        }
        var pl = _playlists.FirstOrDefault(p => p.Name == _navTitle);
        if (pl.Id == null) return;
        var remove = new HashSet<string>(
            tracks.Select(t => t.Path), StringComparer.OrdinalIgnoreCase);
        int n = pl.Paths.RemoveAll(p => remove.Contains(p));
        if (n == 0) return;
        bool ok = SaveNativePlaylists();
        _navOrder = new List<string>(pl.Paths);
        _queue = NavTracks();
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
    private void ApplyAppearanceExtras()
    {
        // 字體：填咗就用用戶字體（後備跟 UI 版本預設），清空還原。
        string uiFont = (AppSettings.Get("uiFont") ?? "").Trim();
        FontFamily = new FontFamily(uiFont.Length > 0
            ? uiFont + ", Microsoft JhengHei UI, Segoe UI"
            : _uiVersion == 2
                ? "Tahoma, Microsoft JhengHei UI"
                : "Microsoft JhengHei UI, Segoe UI");
        // 搜尋欄置中：搜尋框收窄置中，熄返拉滿。
        bool centered = AppSettings.Get("searchCentered") == "1";
        SearchBorder.HorizontalAlignment = centered
            ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        SearchBorder.Width = centered ? 440 : double.NaN;
        // 頻譜：右面板封面下細頻譜，開先畫（timer 喺下面）。
        bool spectrum = AppSettings.Get("spectrum") == "1";
        SpectrumCanvas.Visibility = spectrum
            ? Visibility.Visible : Visibility.Collapsed;
        if (spectrum) StartSpectrumTimer();
        else _spectrumTimer?.Stop();
        UpdateCoverRotation();
    }

    internal static bool AnimationsEnabled =>
        AppSettings.Get("animations") != "0";

    internal static double AnimSpeedFactor =>
        Math.Clamp(AppSettings.GetDouble("animSpeed", 1.0), 0.5, 2.0);

    internal static bool SmoothScrollEnabled =>
        AppSettings.Get("smoothScroll") != "0";

    internal static bool FrostedGlassEnabled =>
        AppSettings.Get("frostedGlass") == "1";

    // 頻譜：32 頻帶柱，AudioTap 供應；面板收起/暫停唔畫。
    private System.Windows.Threading.DispatcherTimer? _spectrumTimer;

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
        if (SpectrumCanvas.Visibility != Visibility.Visible
            || !_lyricsVisible || !IsPlayingState)
            return;
        double w = SpectrumCanvas.ActualWidth;
        double h = SpectrumCanvas.ActualHeight;
        if (w < 40 || h < 10) return;
        SpectrumCanvas.Children.Clear();
        var brush = (Brush)FindResource("AccentBrush");
        int bars = AudioTap.Bands.Length;
        double barW = w / bars;
        for (int i = 0; i < bars; i++)
        {
            double band = Math.Clamp(AudioTap.Bands[i] * 2.4, 0, 1);
            double barH = Math.Max(2, band * h);
            var rect = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(2, barW - 2), Height = barH,
                Fill = brush, Opacity = 0.85,
            };
            Canvas.SetLeft(rect, i * barW + 1);
            Canvas.SetTop(rect, h - barH);
            SpectrumCanvas.Children.Add(rect);
        }
    }

    // 封面旋轉：播放時右面板+全螢幕封面緩慢轉（黑膠式），
    // 暫停/熄開關即停返正。方形封面轉起嚟邊角會掃過邊框，
    // 所以同時縮到 0.92 內切，唔好穿出圓角框。
    private bool _coverRotating;

    private void UpdateCoverRotation()
    {
        bool want = AppSettings.Get("coverRotate") == "1" && IsPlayingState;
        foreach (var img in new[] { PanelCoverImage, FsCoverImage })
        {
            if (want && !_coverRotating)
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
                        new Duration(TimeSpan.FromSeconds(24)))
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
    }

    // ---------- 進度條懸停時間 ----------
    private readonly Dictionary<FrameworkElement, ToolTip> _seekTips = new();

    private void HookSeekHover(FrameworkElement bar)
    {
        var tip = new ToolTip
        {
            Placement = System.Windows.Controls.Primitives.PlacementMode.Top,
            PlacementTarget = bar,
        };
        _seekTips[bar] = tip;
        bar.MouseMove += (_, e) =>
        {
            if (_seekDragging || _current == null) { tip.IsOpen = false; return; }
            double dur = CurrentRelDuration();
            if (dur <= 0) { tip.IsOpen = false; return; }
            double frac = SeekFractionFromMouse(e, bar);
            tip.Content = Track.FormatTime(frac * dur);
            tip.HorizontalOffset = e.GetPosition(bar).X - 18;
            tip.IsOpen = true;
        };
        bar.MouseLeave += (_, _) => tip.IsOpen = false;
    }
}
