using System.Globalization;
using System.IO;

namespace MusicPlayerNative;

// 自己嘅設定檔：%APPDATA%\Music Player Native\settings.ini（key=value）
// 記主題、音量、視窗大細/位置/最大化。唔寫舊版 library.db。
public static class AppSettings
{
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native", "settings.ini");

    private static Dictionary<string, string>? _cache;

    private static Dictionary<string, string> Load()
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
                // 舊版 settings.txt 只存主題 id，遷移過嚟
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

    public static string? Get(string key)
        => Load().TryGetValue(key, out string? v) ? v : null;

    public static double GetDouble(string key, double fallback)
        => double.TryParse(Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
            ? v : fallback;

    public static void Set(string key, string value)
    {
        var dict = Load();
        dict[key] = value;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllLines(SettingsPath,
                dict.Select(kv => $"{kv.Key}={kv.Value}"));
        }
        catch { /* 存唔到唔阻使用 */ }
    }

    public static void SetDouble(string key, double value)
        => Set(key, value.ToString(CultureInfo.InvariantCulture));
}
