using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NAudio.Wave;

namespace MusicPlayerNative;

// 間歇 lag 修復：首次用先做嘅重工作全部預熱/移背景。
// 設定首次開 lag 根源三樣撞埋：同步 winmm 裝置列舉、九張卡
// 第一次 layout/render/JIT、歌詞快取同步掃檔。呢度逐樣拆開：
// 裝置背景列舉快取、設定卡 idle 分片預熱 layout、快取統計
// 背景計、常用方法背景 JIT。唔減任何功能。
public partial class MainWindow
{
    private Task<string[]>? _deviceNamesTask;
    private DateTime _deviceNamesAt = DateTime.MinValue;
    private volatile int _deviceCountCache = -1;
    private DateTime _deviceCountAt = DateTime.MinValue;
    private bool _settingsPrewarmed;
    private TextBlock? _lyricsCacheSizeText;
    private static string? _lyricsCacheSizeCache;
    private static DateTime _lyricsCacheSizeAt = DateTime.MinValue;

    private int CachedDeviceCount()
    {
        int cached = _deviceCountCache;
        if (cached < 0) return WaveOut.DeviceCount;
        // 30 秒 TTL：插拔裝置後數目要跟到。過期唔喺 UI 線程同步
        // 列舉（會卡），背景重列舉更新，今次先用舊值夾裝置編號；
        // 真係夾錯 Init 失敗嗰邊會退回預設裝置重試一次。
        if (DateTime.UtcNow - _deviceCountAt >= TimeSpan.FromSeconds(30))
            _ = OutputDeviceNamesAsync();
        return cached;
    }

    // Init 失敗（裝置拔走/編號失效）：即刻令快取失效，下次重列舉。
    private void InvalidateDeviceCountCache()
    {
        _deviceCountCache = -1;
        _deviceCountAt = DateTime.MinValue;
        _deviceNamesAt = DateTime.MinValue;
    }

    // 開輸出裝置：指定裝置 Init 失敗就退回系統預設（-1）重試一次，
    // 唔好成首歌播唔到。provider 只可以 Init 一次嗰啲鏈唔受影響：
    // 失敗嗰副 output 未開始播，換新 output 用同一條鏈再 Init。
    private WaveOutEvent InitOutputWithFallback(int device, float volume,
        ISampleProvider provider)
    {
        try
        {
            var output = new WaveOutEvent
            { DesiredLatency = 200, DeviceNumber = device };
            output.Volume = volume;
            output.Init(provider);
            return output;
        }
        catch when (device != -1)
        {
            InvalidateDeviceCountCache();
            var fallback = new WaveOutEvent
            { DesiredLatency = 200, DeviceNumber = -1 };
            fallback.Volume = volume;
            fallback.Init(provider);
            return fallback;
        }
    }

    private Task<string[]> OutputDeviceNamesAsync(bool force = false)
    {
        // 快取 30 秒失效：插拔裝置後清單要跟到，舊版快取成個
        // session，新裝置永遠唔出現、拔走嘅仲喺度。
        if (!force && _deviceNamesTask != null
            && DateTime.UtcNow - _deviceNamesAt < TimeSpan.FromSeconds(30))
            return _deviceNamesTask;
        _deviceNamesAt = DateTime.UtcNow;
        // winmm 逐個問 driver 可以卡幾百 ms，永遠唔喺 UI 線程做。
        return _deviceNamesTask = Task.Run(() =>
        {
            int count = WaveOut.DeviceCount;
            _deviceCountCache = count;
            _deviceCountAt = DateTime.UtcNow;
            var names = new string[count];
            for (int i = 0; i < count; i++)
            {
                try { names[i] = WaveOut.GetCapabilities(i).ProductName; }
                catch { names[i] = $"裝置 {i + 1}"; }
            }
            return names;
        });
    }

    private async void EnsureOutputDeviceListAsync()
    {
        // 開設定嗰陣叫：清單新鮮就唔重列，過期就背景重列舉更新
        if (_deviceListReady
            && DateTime.UtcNow - _deviceNamesAt < TimeSpan.FromSeconds(30))
            return;
        string[] names;
        try { names = await OutputDeviceNamesAsync(); }
        catch { names = Array.Empty<string>(); }
        _deviceListReady = false; // 填清單期間唔觸發 SelectionChanged
        OutputDeviceBox.Items.Clear();
        OutputDeviceBox.Items.Add("系統預設");
        foreach (string name in names) OutputDeviceBox.Items.Add(name);
        int dev = AudioSettings.OutputDevice;
        OutputDeviceBox.SelectedIndex =
            dev >= 0 && dev < names.Length ? dev + 1 : 0;
        // 填清單/設初值期間唔觸發 SelectionChanged 重建管線。
        _deviceListReady = true;
    }

    internal void RefreshLyricsCacheSizeAsync()
    {
        var target = _lyricsCacheSizeText;
        if (target == null) return;
        if (_lyricsCacheSizeCache != null
            && DateTime.UtcNow - _lyricsCacheSizeAt < TimeSpan.FromSeconds(30))
        {
            target.Text = _lyricsCacheSizeCache;
            return;
        }
        target.Text = "歌詞快取大小：計算中…";
        _ = Task.Run(() =>
        {
            string text;
            try
            {
                text = $"歌詞快取大小：{LyricsExtra.FormatCacheSize(LyricsExtra.GetCacheStats())}";
            }
            catch { text = "歌詞快取大小：無法計算"; }
            _lyricsCacheSizeCache = text;
            _lyricsCacheSizeAt = DateTime.UtcNow;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (_lyricsCacheSizeText == target) target.Text = text;
            });
        });
    }

    internal static void InvalidateLyricsCacheSize()
    {
        _lyricsCacheSizeCache = null;
        _lyricsCacheSizeAt = DateTime.MinValue;
    }

    // 首幀之後 idle 分片預熱：逐張設定卡 Measure 一次，template/
    // 文字排版/EQ 滑桿/光暈預覽喺用戶撳之前完成。一次一張、
    // ApplicationIdle 排程，用戶一操作就讓路；設定已開就唔使預熱。
    private void ScheduleSettingsPrewarm()
    {
        if (_settingsPrewarmed) return;
        _settingsPrewarmed = true;
        var panels = new Queue<Border>(new[]
        {
            SettingsCatLibrary, SettingsCatPlaylists, SettingsCatPlayback,
            SettingsCatLyrics, SettingsCatAppearance, SettingsCatAudio,
            SettingsCatDiscord, SettingsCatPerformance,
            SettingsCatDiagnostics,
        });
        void Step()
        {
            if (panels.Count == 0) return;
            if (SettingsPanel.Visibility == Visibility.Visible) return;
            var panel = panels.Dequeue();
            var old = panel.Visibility;
            try
            {
                panel.Visibility = Visibility.Hidden;
                double width = Math.Max(640, ActualWidth * 0.62);
                panel.Measure(new Size(width, double.PositiveInfinity));
                panel.Arrange(new Rect(0, 0, width, panel.DesiredSize.Height));
            }
            catch { /* 預熱失敗唔阻正常開設定 */ }
            finally { panel.Visibility = old; }
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, Step);
        }
        // 等音樂庫載入同首幀穩定先預熱，唔好同啟動爭 CPU。
        _ = Task.Run(async () =>
        {
            await Task.Delay(2500);
            _ = Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle, Step);
        });
        // 裝置列舉同 JIT 預熱背景做，唔等開設定/切歌先第一次行。
        _ = OutputDeviceNamesAsync();
        _ = Task.Run(() =>
        {
            try
            {
                Prepare(typeof(MainWindow), nameof(SettingsButton_Click));
                Prepare(typeof(MainWindow), nameof(ShowSettingsCategory));
                Prepare(typeof(MainWindow), nameof(BuildCategorizedSettings));
                Prepare(typeof(DiscordPresence), "BuildActivity");
                Prepare(typeof(DiscordPresence), "SendActivity");
                Prepare(typeof(MainWindow), "LoadCoverThumb");
                Prepare(typeof(MainWindow), "EnsureCoverAsync");
                Prepare(typeof(MainWindow), "LoadLyricsAsync");
            }
            catch { /* JIT 預熱失敗唔阻任何功能 */ }
        });
    }

    // 記憶體診斷（設定→診斷截圖可見）：工作集/私人位元組/
    // GC heap 分開顯示，先分得清係真保留定 heap 未還俾 OS；
    // 封面各快取張數乘解碼尺寸估算，邊個桶爆一睇就知。
    internal string MemoryDiagLine()
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            double ws = proc.WorkingSet64 / 1048576.0;
            double priv = proc.PrivateMemorySize64 / 1048576.0;
            double heap = GC.GetTotalMemory(false) / 1048576.0;
            int albumCached, albumHeld, thumbDistinct, cover512;
            lock (_albumCoverCache) albumCached = _albumCoverCache.Count;
            albumHeld = _albumBlocks.Count(b => b.CoverLarge != null);
            thumbDistinct = _all.Where(t => t.CoverThumb != null)
                .Select(t => t.CoverThumb).Distinct().Count();
            lock (_cover512Cache) cover512 = _cover512Cache.Count;
            double albumMb = albumHeld * 320.0 * 320 * 4 / 1048576;
            double thumbMb = thumbDistinct * 68.0 * 68 * 4 / 1048576;
            return $"記憶體：工作集 {ws:0} MB，私人 {priv:0} MB，"
                + $"GC heap {heap:0} MB\n"
                + $"專輯大封面：區塊持有 {albumHeld} 張"
                + $"（約 {albumMb:0.0} MB），快取 {albumCached}/48；"
                + $"細封面 {thumbDistinct} 張（約 {thumbMb:0.0} MB）；"
                + $"512 快取 {cover512}/32";
        }
        catch { return "記憶體：無法讀取"; }
    }

    // 最小化/收埋系統匣嗰陣背景回收一次：封面解碼短命大陣列
    // 令 heap 漲完唔還，閒置時 aggressive GC 還返俾 OS；
    // 唔喺使用中途做，唔會令操作卡一下。音樂照播（音訊線程
    // 分開），只係 UI 可能喺還原嗰刻慢少少。
    private int _idleTrimGen;
    internal void ScheduleIdleMemoryTrim()
    {
        int gen = ++_idleTrimGen;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(2000);
            if (gen != _idleTrimGen) return;
            bool hidden = false;
            try
            {
                hidden = Dispatcher.Invoke(() =>
                    WindowState == System.Windows.WindowState.Minimized
                    || !IsVisible);
            }
            catch { return; }
            if (!hidden) return;
            TrimMemoryNow();
        });
    }

    private static void TrimMemoryNow()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Aggressive,
                blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive,
                blocking: true, compacting: true);
        }
        catch { /* 回收失敗唔影響任何功能 */ }
    }

    // 重新整理完成後自動清 RAM 快取+還 heap（後台，唔卡介面）：
    // 批量重讀標籤嘅短命大陣列（封面/歌詞）令工作集升到
    // 400MB+，GC 平時唔還俾 OS。延 1.5 秒等 UI 套用完先背景
    // 做；連撳刷新淨係最後一次生效（generation 合併），唔疊加
    // 回收。清嘅係可重載快取：512 封面 bytes（Discord/大封面
    // 用，唔清畫面縮圖免重載風暴）、folder 圖清單；之後單次
    // aggressive GC 還 heap（舊版做兩次+等 finalizer，停頓雙倍）。
    // heap 細嗰陣淨清快取唔 GC，免無謂停頓。
    private int _refreshTrimGen;
    internal void ScheduleMemoryTrimAfterRefresh()
    {
        int gen = System.Threading.Interlocked.Increment(
            ref _refreshTrimGen);
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(1500);
            if (gen != System.Threading.Volatile.Read(
                    ref _refreshTrimGen)) return;
            lock (_cover512Cache) _cover512Cache.Clear();
            lock (_folderImagesCache) _folderImagesCache.Clear();
            if (GC.GetTotalMemory(false) < 120L * 1048576) return;
            try
            {
                GC.Collect(2, GCCollectionMode.Aggressive,
                    blocking: true, compacting: true);
            }
            catch { /* 回收失敗唔影響任何功能 */ }
        });
    }

    private static void Prepare(Type type, string method)
    {
        foreach (var m in type.GetMethods(
                     System.Reflection.BindingFlags.Instance
                     | System.Reflection.BindingFlags.Static
                     | System.Reflection.BindingFlags.Public
                     | System.Reflection.BindingFlags.NonPublic))
        {
            if (m.Name != method || m.IsGenericMethodDefinition) continue;
            try { RuntimeHelpers.PrepareMethod(m.MethodHandle); }
            catch { }
        }
    }
}
