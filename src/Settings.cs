using System.Globalization;
using System.IO;

namespace MusicPlayerNative;

// 自己嘅設定檔：%APPDATA%\Music Player Native\settings.ini（key=value）
// 記主題、音量、視窗大細/位置/最大化。唔寫舊版 library.db。
// 寫入去抖+背景：音量/EQ/淡入淡出滑桿拖動每秒觸發幾十次 ValueChanged，
// 舊版每次同步 File.WriteAllLines 喺 UI 線程，拖滑桿即凍結。
// 而家 Set 只更新記憶體快取，400ms 冇新寫入先喺背景一次過寫檔；
// 關閉/更新重開前 Flush 同步寫埋尾。
// Changed 事件：設定頁好多控件（Batch20 SettingText/SettingSlider/
// SettingCheck）淨係 Set 冇 onChanged 回呼，消費端（外觀/Discord/CUE）
// 靠呢個事件先知要即時套用，唔使等重開或者切歌先生效。
public static class AppSettings
{
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native", "settings.ini");

    private static Dictionary<string, string>? _cache;
    private static readonly object _lock = new();
    private static readonly object _writeLock = new();
    private static int _version;
    public static int Version => System.Threading.Volatile.Read(ref _version);
    private static System.Threading.Timer? _writeTimer;
    private static bool _dirty;
    // 暫時性 IO 讀取失敗（檔案鎖住/磁碟忙）：唔可以當空設定，
    // 之後 Flush 會成份覆寫真設定。讀唔到就記低，Flush 之前
    // 重讀成功先准寫；期間 Set 嘅值疊加喺重讀結果上面。
    private static bool _loadFailed;
    private static DateTime _loadRetryAfter = DateTime.MinValue;

    // key 嘅值真係變咗先觸發（同值 Set 唔觸發）。觸發喺 Set 呼叫線程，
    // 訂閱者要自己 marshal 去 UI 線程；事件喺鎖外觸發，處理入面可以
    // 安全 Get/Set 其他 key（唔好無條件 Set 返同一個 key，會遞迴）。
    public static event Action<string>? Changed;

    // 讀設定檔：成功（包括檔案唔存在）回 true；暫時性 IO
    // 失敗重試幾次都唔得回 false，呼叫方唔好當空設定寫返。
    private static bool TryReadSettingsFile(
        out Dictionary<string, string> dict)
    {
        dict = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    foreach (string line in File.ReadAllLines(SettingsPath))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0)
                            dict[DecodeKey(line[..eq].Trim())] =
                                line[(eq + 1)..].Trim();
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
                return true;
            }
            catch (Exception ex) when (ex is IOException
                or UnauthorizedAccessException)
            {
                dict.Clear();
                if (attempt < 2)
                    System.Threading.Thread.Sleep(50);
            }
            catch { return true; } // 其他錯誤當損壞，用預設
        }
        return false;
    }

    private static Dictionary<string, string> Load()
    {
        lock (_lock)
        {
            if (_cache != null && !_loadFailed) return _cache;
            if (_cache != null && DateTime.UtcNow < _loadRetryAfter)
                return _cache; // 失敗後唔好每次 Get 都重讀撞牆
            bool ok = TryReadSettingsFile(out var dict);
            if (!ok)
            {
                _loadFailed = true;
                _loadRetryAfter = DateTime.UtcNow.AddSeconds(5);
                _cache ??= dict;
                return _cache;
            }
            if (_cache != null)
                foreach (var kv in _cache) dict[kv.Key] = kv.Value;
            _loadFailed = false;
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
    {
        // NaN/Infinity 都要當壞值：Math.Clamp(NaN) 返 NaN，之後寫入
        // WPF Opacity/Width/Slider.Value 會拋例外，啟動即死而且冇訊息。
        if (!double.TryParse(Get(key), NumberStyles.Float,
                CultureInfo.InvariantCulture, out double v)
            || double.IsNaN(v) || double.IsInfinity(v))
            return fallback;
        return v;
    }

    // 播放速度開關＋倍率：開關未存過預設開（舊存檔已拉好嘅
    // 倍率照舊生效，唔會升級後靜默變返正常速度）；熄咗實際
    // 1.00×，拉桿存低嘅倍率保留，開返即刻用返。所有消費端
    // （音效鏈、結尾判定、Discord 時間軸）共用呢度，唔好各自
    // 讀 playSpeed，免開關熄咗仲有邊度照用倍率。
    public static bool PlaySpeedEnabled => Get("playSpeedEnabled") != "0";
    public static double EffectivePlaySpeed => PlaySpeedEnabled
        ? Math.Clamp(GetDouble("playSpeed", 1.0), 0.5, 2.0) : 1.0;

    // 安全模式啟動用：刪走指定 key（例如令啟動崩潰嘅外觀設定），
    // 即時寫檔。刪之前呼叫端要先備份成個 settings.ini。
    public static void Remove(params string[] keys)
    {
        lock (_lock)
        {
            var dict = Load();
            bool changed = false;
            foreach (string key in keys)
                changed |= dict.Remove(key);
            if (!changed) return;
            System.Threading.Interlocked.Increment(ref _version);
            _dirty = true;
        }
        Flush();
    }

    // 備份目前設定檔（安全模式改設定之前用，俾用戶/我哋還原）。
    // 回傳備份路徑；冇設定檔或備份失敗回傳 null，唔拋例外。
    public static string? BackupSettingsFile()
    {
        try
        {
            Flush();
            if (!File.Exists(SettingsPath)) return null;
            string backup = SettingsPath + ".crash-backup-" +
                DateTime.Now.ToString("yyyyMMdd-HHmmss",
                    CultureInfo.InvariantCulture);
            File.Copy(SettingsPath, backup, overwrite: true);
            return backup;
        }
        catch { return null; }
    }

    // 開關型設定：存 "1"/"0"；未存過用 def。CUE/Discord 消費端共用，
    // 免每個位自己寫 Get(...) == "1" 又寫錯預設值。
    public static bool GetBool(string key, bool def = false)
        => Get(key) is string v ? v == "1" : def;

    public static void Set(string key, string value)
    {
        // ini 一行一個 key：值入面嘅換行會拆爛格式（之後讀返變另一 key），
        // 入口即剝走。路徑/顏色/ID/模板文字都唔需要換行。
        value = (value ?? "").Replace("\r", " ").Replace("\n", " ");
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
        // 鎖外觸發：訂閱者讀設定/套用唔會同 Set 死鎖。
        try { Changed?.Invoke(key); } catch { /* 訂閱者出錯唔阻存檔 */ }
    }

    public static void SetDouble(string key, double value)
        => Set(key, value.ToString(CultureInfo.InvariantCulture));

    // key 入面可以有路徑（pinned:<歌曲路徑>），路徑有 '=' 嗰陣
    // ini 行會喺路徑中間俾第一個 '=' 截斷，讀返變錯 key、釘選
    // 封面重開唔見。寫檔時 escape key 入面嘅 % 同 =，讀返還原；
    // 普通 key 冇呢兩個字元，舊檔照讀。
    private static string EncodeKey(string key)
        => key.Replace("%", "%25").Replace("=", "%3D");

    private static string DecodeKey(string key)
        => key.Replace("%3D", "=", StringComparison.OrdinalIgnoreCase)
              .Replace("%25", "%");

    // 將未寫嘅設定寫落檔（背景 timer 同關閉/重開前呼叫）。
    public static void Flush()
    {
        // 寫檔串行化：timer 背景 Flush 同關閉時 Flush 可以同時入嚟，
        // 舊版兩個一齊 WriteAllLines 會撞檔拋例外，而 _dirty 已清，
        // 嗰次寫入就靜默唔見（重開唔還原嘅其中一條路）。
        lock (_writeLock)
        {
            string[] lines;
            int version;
            lock (_lock)
            {
                if (!_dirty || _cache == null) return;
                if (_loadFailed)
                {
                    // 寫之前強制重讀一次：成功先准寫（期間 Set
                    // 嘅值疊加），仲失敗就保留 dirty 唔覆寫原檔。
                    _loadRetryAfter = DateTime.MinValue;
                    Load();
                    if (_loadFailed) return;
                }
                lines = _cache.Select(
                    kv => $"{EncodeKey(kv.Key)}={kv.Value}").ToArray();
                version = _version;
            }
            try
            {
                // 唯一 temp + fsync 先換名：寫到一半斷電/被殺都唔會
                // 留半截 ini，半截檔下次 Load 會讀到殘缺設定
                // （好似存檔俾清走）；冇 fsync 換名成功內容都可能
                // 仲喺快取，斷電變空檔。
                AtomicFile.WriteAllLines(SettingsPath, lines);
                lock (_lock)
                {
                    // 寫檔期間有新 Set 就保留 dirty，等 timer 再寫尾；
                    // 冇新寫先清，唔好清走未落檔嘅變更。
                    if (_version == version) _dirty = false;
                }
            }
            catch { /* 存唔到唔阻使用；dirty 保留，下次 Set/Flush 再試 */ }
        }
    }
}
