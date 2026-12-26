using System.Globalization;
using System.IO;

namespace MusicPlayerNative;

// 自己嘅設定檔：%APPDATA%\Music Player Native\settings.ini（key=value）
// 記主題、音量、視窗大細/位置/最大化。唔寫舊版 library.db。
// 寫入去抖+背景：音量/EQ/淡入淡出滑桿拖動每秒觸發幾十次 ValueChanged，
// 舊版每次同步 File.WriteAllLines 喺 UI 線程，拖滑桿即凍結。
// 而家 Set 只更新記憶體快取，400ms 冇新寫入先喺背景一次過寫檔；
// 關閉/更新重開前 Flush 同步寫埋尾。
public static class AppSettings
{
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native", "settings.ini");

    private static Dictionary<string, string>? _cache;
    private static readonly object _lock = new();
    private static int _version;
    public static int Version => System.Threading.Volatile.Read(ref _version);
    private static System.Threading.Timer? _writeTimer;
    private static bool _dirty;

    private static Dictionary<string, string> Load()
    {
        lock (_lock)
        {
            if (_cache != null) return _cache;
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(SettingsPath))
                {
                    foreach (string line in File.ReadAllLines(SettingsPath))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0) dict[line[..eq].Trim()] = line[(eq + 1)..].Trim();
                    }
                }
                else
                {
                    string legacy = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "Music Player Native", "settings.txt");
                    if (File.Exists(legacy))
                        dict["theme"] = File.ReadAllText(legacy).Trim();
                }
            }
            catch { /* 讀唔到就用預設 */ }
            _cache = dict;
            return dict;
        }
    }

    public static string? Get(string key)
    {
        lock (_lock)
            return Load().TryGetValue(key, out string? v) ? v : null;
    }

    public static double GetDouble(string key, double fallback)
        => double.TryParse(Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            ? v : fallback;

    public static void Set(string key, string value)
    {
        lock (_lock)
        {
            var dict = Load();
            if (dict.TryGetValue(key, out string? old) && old == value) return;
            dict[key] = value;
            System.Threading.Interlocked.Increment(ref _version);
            _dirty = true;
            // 去抖：拖滑桿期間不斷重置，停低 400ms 先背景寫一次
            _writeTimer ??= new System.Threading.Timer(
                _ => Flush(), null,
                System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            _writeTimer.Change(400, System.Threading.Timeout.Infinite);
        }
    }

    public static void SetDouble(string key, double value)
        => Set(key, value.ToString(CultureInfo.InvariantCulture));

    // 將未寫嘅設定寫落檔（背景 timer 同關閉/重開前呼叫）。
    public static void Flush()
    {
        string[] lines;
        lock (_lock)
        {
            if (!_dirty || _cache == null) return;
            _dirty = false;
            lines = _cache.Select(kv => $"{kv.Key}={kv.Value}").ToArray();
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllLines(SettingsPath, lines);
        }
        catch { /* 存唔到唔阻使用 */ }
    }
}
