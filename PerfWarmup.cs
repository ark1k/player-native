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
    private bool _settingsPrewarmed;
    private TextBlock? _lyricsCacheSizeText;
    private static string? _lyricsCacheSizeCache;
    private static DateTime _lyricsCacheSizeAt = DateTime.MinValue;

    private int CachedDeviceCount()
    {
        int cached = _deviceCountCache;
        return cached >= 0 ? cached : WaveOut.DeviceCount;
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
