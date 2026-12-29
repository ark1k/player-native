using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace MusicPlayerNative;

// 外觀自訂：自訂背景圖/純色、暗度/模糊、主色（自訂或跟封面）、
// 窗口材質（Mica/Acrylic）、自訂圖標，同 Discord 細節設定模型。
// 設定 key 跟設定頁（Batch20）對齊，全部經 AppSettings 存 settings.ini，
// 唔寫舊版 library.db。用法：Themes.Apply 之後叫 Appearance.ApplyFromSettings，
// 切歌嗰陣叫 Appearance.ApplyCoverAccent（只喺開咗跟封面主色先有效）。

public enum BackgroundMode
{
    Theme,      // 跟主題 Base 色（預設）
    SolidColor, // 自訂純色 bgColor
    Image,      // 自訂背景圖 bgImage
}

public enum BackgroundFit
{
    Fill,    // 填滿裁剪（UniformToFill，預設）
    Fit,     // 完整顯示留邊（Uniform）
    Stretch, // 拉伸填滿（Fill）
    Center,  // 原尺寸置中（None）
}

public enum AccentMode
{
    Theme,  // 跟主題主色（預設）
    Custom, // 自訂主色 accentColor
    Cover,  // 跟目前封面主色 accentFromCover
}

public enum WindowMaterial
{
    None,    // 唔用材質（預設）
    Mica,    // Windows 11 Mica
    MicaAlt, // Windows 11 Mica Alt（Tabbed）
    Acrylic, // Acrylic（Win11 22H2+ 用 DWM backdrop，Win10 用合成屬性後備）
}

// ---------- Discord 細節自訂設定模型 ----------
// key 跟設定頁對齊，照舊版：狀態文本揀會員名單第一行、
// 三行各揀歌名/歌手/專輯/無、AppName 送 activity.name、
// Badge 送 small_image、HideDetails 只顯示「正在播放音樂」、
// ClientId 非空用自訂（改咗重連）、AssetKey 做預設圖。
public sealed class DiscordDetailsSettings
{
    public bool Enabled { get; set; } = true;          // discordEnabled（預設開）
    public bool ShowWhenPaused { get; set; }            // discordShowPaused（預設關）
    public bool UploadCover { get; set; } = true;       // discordUploadCover（預設開）
    public string StatusText { get; set; } = "line1";   // discordStatusText: line1/line2/line3/app
    public string Line1 { get; set; } = "title";       // discordLine1 → details
    public string Line2 { get; set; } = "artist";      // discordLine2 → state
    public string Line3 { get; set; } = "album";       // discordLine3 → large_text
    public string AppName { get; set; } = "Music Player"; // discordAppName → activity.name
    public bool HideDetails { get; set; }               // discordHideDetails
    public bool ShowTime { get; set; } = true;          // discordShowTime（預設開）
    public string ClientId { get; set; } = "";          // discordClientId（留空用內置）
    public string AssetKey { get; set; } = "";          // discordAssetKey（留空用預設圖）
    public string Badge { get; set; } = "none";         // discordBadge: none/app/playing/自訂key
    public bool ShowCover { get; set; } = true;        // discordShowCover（專輯封面，預設開）

    public static DiscordDetailsSettings Load() => new()
    {
        Enabled = AppSettings.Get("discordEnabled") != "0",
        ShowWhenPaused = AppSettings.Get("discordShowPaused") == "1",
        UploadCover = AppSettings.Get("discordUploadCover") != "0",
        StatusText = AppSettings.Get("discordStatusText") ?? "line1",
        Line1 = AppSettings.Get("discordLine1") ?? "title",
        Line2 = AppSettings.Get("discordLine2") ?? "artist",
        Line3 = AppSettings.Get("discordLine3") ?? "album",
        AppName = AppSettings.Get("discordAppName") ?? "Music Player",
        HideDetails = AppSettings.Get("discordHideDetails") == "1",
        ShowTime = AppSettings.Get("discordShowTime") != "0",
        ClientId = AppSettings.Get("discordClientId") ?? "",
        AssetKey = SanitizeAssetKey(
            AppSettings.Get("discordAssetKey") ?? ""),
        Badge = AppSettings.Get("discordBadge") ?? "none",
        ShowCover = AppSettings.Get("discordShowCover") != "0",
    };

    // 舊版 placeholder 文字曾經當真值存入：讀到就當留空。
    internal static string SanitizeAssetKey(string value)
    {
        string v = value.Trim();
        return v == "留空用預設圖，填 none 不顯示" ? "" : v;
    }

    public void Save()
    {
        AppSettings.Set("discordEnabled", Enabled ? "1" : "0");
        AppSettings.Set("discordShowPaused", ShowWhenPaused ? "1" : "0");
        AppSettings.Set("discordUploadCover", UploadCover ? "1" : "0");
        AppSettings.Set("discordStatusText", StatusText.Trim());
        AppSettings.Set("discordLine1", Line1);
        AppSettings.Set("discordLine2", Line2);
        AppSettings.Set("discordLine3", Line3);
        AppSettings.Set("discordAppName", AppName.Trim());
        AppSettings.Set("discordHideDetails", HideDetails ? "1" : "0");
        AppSettings.Set("discordShowTime", ShowTime ? "1" : "0");
        AppSettings.Set("discordClientId", ClientId.Trim());
        AppSettings.Set("discordAssetKey", AssetKey.Trim());
        AppSettings.Set("discordBadge", Badge.Trim());
        AppSettings.Set("discordShowCover", ShowCover ? "1" : "0");
    }

    // 模板代入：{title} {artist} {album} {status}（播放中/已暫停）。
    // 代入完trim、截到 Discord 上限 128 字；空就回 null（唔送嗰欄）。
    public string? FormatLine(string? template, Track? track, bool paused)
    {
        if (string.IsNullOrWhiteSpace(template) || track == null) return null;
        string text = template
            .Replace("{title}", track.Title)
            .Replace("{artist}", track.Artist)
            .Replace("{album}", track.Album)
            .Replace("{status}", paused ? "已暫停" : "播放中")
            .Trim();
        if (text.Length == 0) return null;
        return text.Length <= 128 ? text : text[..127] + "…";
    }

    // 舊版專輯名尾技術後綴（[48-24]/(FLAC) 等）唔顯示喺卡片。
    public static string CleanAlbum(string? name)
    {
        string outText = (name ?? "").Trim();
        var tech = new System.Text.RegularExpressions.Regex(
            @"^([\d\s\-_/.:xX]+|.*(khz|bit|flac|wav|mp3|aac|alac|dsd|hi-?res|lossless).*)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        for (int i = 0; i < 3; i++)
        {
            var m = System.Text.RegularExpressions.Regex.Match(outText,
                @"^(.*?)\s*[\[\(【]([^\[\]\(\)【】]{1,40})[\]\)】]\s*$");
            if (!m.Success || m.Groups[1].Value.Trim().Length == 0
                || !tech.IsMatch(m.Groups[2].Value.Trim())) break;
            outText = m.Groups[1].Value.Trim();
        }
        return outText;
    }

    private string? FieldLine(string? value, Track track, bool paused)
    {
        string v = (value ?? "").Trim();
        string? text = v switch
        {
            "title" => track.Title,
            "artist" => track.Artist.Length > 0 ? track.Artist : "未知歌手",
            "album" => CleanAlbum(track.Album),
            "none" or "" => null,
            // 舊原生版自訂模板（{title} 等）照樣代入送出。
            _ => FormatLine(v, track, paused),
        };
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        return text.Length <= 128 ? text : text[..127] + "…";
    }

    // 砌 Discord activity 三行。HideDetails 照舊版：details 只顯示
    // 「正在播放音樂」，state/large_text/封面/時間全部唔送。
    public (string? Details, string? State, string? LargeText) BuildLines(
        Track? track, bool paused)
    {
        if (track == null) return (null, null, null);
        if (HideDetails) return ("正在播放音樂", null, null);
        return (FieldLine(Line1, track, paused),
                FieldLine(Line2, track, paused),
                FieldLine(Line3, track, paused));
    }

    // 設定合理性檢查，回傳問題清單（空 = 冇問題），俾設定頁顯示。
    public List<string> Validate()
    {
        var problems = new List<string>();
        string clientId = ClientId.Trim();
        if (clientId.Length > 0 && !clientId.All(char.IsDigit))
            problems.Add("自訂 Client ID 應該係純數字，留空即用內置。");
        string asset = AssetKey.Trim();
        if (asset.Length > 0 && asset.Any(char.IsWhiteSpace))
            problems.Add("圖片 Asset Key 不應包含空格。");
        if (!HideDetails
            && Line1.Trim() is "" or "none"
            && Line2.Trim() is "" or "none"
            && Line3.Trim() is "" or "none")
            problems.Add("三行內容都係空，Discord 只會顯示封面。");
        return problems;
    }
}

// ---------- 外觀設定模型 ----------
public sealed class AppearanceSettings : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private BackgroundMode _mode = BackgroundMode.Theme;
    public BackgroundMode Mode
    {
        get => _mode;
        set => SetField(ref _mode, value);
    }

    private string _backgroundImagePath = "";
    public string BackgroundImagePath // bgImage
    {
        get => _backgroundImagePath;
        set => SetField(ref _backgroundImagePath, value ?? "");
    }

    private string _backgroundColorHex = "";
    public string BackgroundColorHex // bgColor，留空跟主題
    {
        get => _backgroundColorHex;
        set => SetField(ref _backgroundColorHex, value ?? "");
    }

    private double _backgroundDarkness = 40;
    // bgDarkness：背景圖暗度 0–100（%），只對背景圖有效。
    public double BackgroundDarkness
    {
        get => _backgroundDarkness;
        set => SetField(ref _backgroundDarkness, Math.Clamp(value, 0, 100));
    }

    private double _backgroundBlur = 24;
    // bgBlur：背景圖模糊半徑 0–60（px），只對背景圖有效。
    public double BackgroundBlur
    {
        get => _backgroundBlur;
        set => SetField(ref _backgroundBlur, Math.Clamp(value, 0, 60));
    }

    private double _backgroundOpacity = 1;
    // bgOpacity：背景層不透明度 0–1，調低可以透出窗口材質。
    public double BackgroundOpacity
    {
        get => _backgroundOpacity;
        set => SetField(ref _backgroundOpacity, Math.Clamp(value, 0, 1));
    }

    private BackgroundFit _fit = BackgroundFit.Fill;
    public BackgroundFit Fit // bgFit：fill/fit/stretch/center
    {
        get => _fit;
        set => SetField(ref _fit, value);
    }

    private string _accentColorHex = "";
    public string AccentColorHex // accentColor，留空跟主題
    {
        get => _accentColorHex;
        set => SetField(ref _accentColorHex, value ?? "");
    }

    private bool _accentFromCover;
    public bool AccentFromCover // accentFromCover
    {
        get => _accentFromCover;
        set => SetField(ref _accentFromCover, value);
    }

    // 自訂色優先：accentFromCover 預設開、而且只管全螢幕播放頁
    // （XpUi.RefreshPlayerAccent），唔應該擋住主介面自訂主色——
    // 舊版跟封面優先 + 預設開 = 用戶填咗主色永遠唔生效（重開唔還原
    // 嘅其中一條根源）。冇自訂色先至到跟封面/主題。
    public AccentMode EffectiveAccentMode =>
        Appearance.TryParseColor(AccentColorHex, out _)
            ? AccentMode.Custom
            : AccentFromCover
                ? AccentMode.Cover
                : AccentMode.Theme;

    private WindowMaterial _material = WindowMaterial.None;
    public WindowMaterial Material // windowMaterial：none/mica/mica-alt/acrylic
    {
        get => _material;
        set => SetField(ref _material, value);
    }

    private string _customIconPath = "";
    public string CustomIconPath // appIcon（相容 customIcon/iconPath 舊 key）
    {
        get => _customIconPath;
        set => SetField(ref _customIconPath, value ?? "");
    }

    public DiscordDetailsSettings Discord { get; set; } = new();

    private void SetField<T>(ref T field, T value,
        [System.Runtime.CompilerServices.CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    // appIcon 空字串唔可以遮住舊 key：之前用 ??，appIcon 存過
    // 空值（還原預設寫入）就永遠讀唔返 customIcon/iconPath 入面
    // 嘅自訂路徑，明明揀咗自訂都當預設，桌面唔轉。
    // 一律攞第一個非空值，設定頁標示同套用共用同一條路。
    public static string ResolveCustomIconPath()
    {
        foreach (string key in new[] { "appIcon", "customIcon", "iconPath" })
        {
            string value = (AppSettings.Get(key) ?? "").Trim();
            if (value.Length > 0) return value;
        }
        return "";
    }

    public static AppearanceSettings Load()
    {
        string image = AppSettings.Get("bgImage") ?? "";
        string color = AppSettings.Get("bgColor") ?? "";
        // bgMode 係新 key；冇存過就由 bgImage/bgColor 推斷，
        // 同設定頁而家嘅行為一致（有圖用圖、冇圖有色用色、都冇跟主題）。
        BackgroundMode mode = (AppSettings.Get("bgMode") ?? "").Trim().ToLowerInvariant() switch
        {
            "image" => BackgroundMode.Image,
            "color" or "solid" => BackgroundMode.SolidColor,
            "theme" => BackgroundMode.Theme,
            _ => image.Trim().Length > 0 ? BackgroundMode.Image
                : color.Trim().Length > 0 ? BackgroundMode.SolidColor
                : BackgroundMode.Theme,
        };
        return new AppearanceSettings
        {
            Mode = mode,
            BackgroundImagePath = image,
            BackgroundColorHex = color,
            BackgroundDarkness = Math.Clamp(AppSettings.GetDouble("bgDarkness", 40), 0, 100),
            BackgroundBlur = Math.Clamp(AppSettings.GetDouble("bgBlur", 24), 0, 60),
            BackgroundOpacity = Math.Clamp(AppSettings.GetDouble("bgOpacity", 1), 0, 1),
            Fit = Appearance.ParseFit(AppSettings.Get("bgFit")),
            AccentColorHex = AppSettings.Get("accentColor") ?? "",
            AccentFromCover = AppSettings.Get("accentFromCover") != "0", // ui_V1 預設開（舊版）
            Material = Appearance.ParseMaterial(AppSettings.Get("windowMaterial")),
            CustomIconPath = ResolveCustomIconPath(),
            Discord = DiscordDetailsSettings.Load(),
        };
    }

    public void Save()
    {
        AppSettings.Set("bgMode", Mode switch
        {
            BackgroundMode.Image => "image",
            BackgroundMode.SolidColor => "color",
            _ => "theme",
        });
        AppSettings.Set("bgImage", BackgroundImagePath.Trim());
        AppSettings.Set("bgColor", BackgroundColorHex.Trim());
        AppSettings.SetDouble("bgDarkness", BackgroundDarkness);
        AppSettings.SetDouble("bgBlur", BackgroundBlur);
        AppSettings.SetDouble("bgOpacity", BackgroundOpacity);
        AppSettings.Set("bgFit", Fit switch
        {
            BackgroundFit.Fit => "fit",
            BackgroundFit.Stretch => "stretch",
            BackgroundFit.Center => "center",
            _ => "fill",
        });
        AppSettings.Set("accentColor", AccentColorHex.Trim());
        AppSettings.Set("accentFromCover", AccentFromCover ? "1" : "0");
        AppSettings.Set("windowMaterial", Material switch
        {
            WindowMaterial.Mica => "mica",
            WindowMaterial.MicaAlt => "mica-alt",
            WindowMaterial.Acrylic => "acrylic",
            _ => "none",
        });
        AppSettings.Set("appIcon", CustomIconPath.Trim());
        Discord.Save();
    }
}

// ---------- 外觀套用 ----------
public static class Appearance
{
    public const string BackgroundLayerName = "AppearanceBackgroundLayer";

    // 最近一次失敗原因（背景圖/圖標讀唔到、材質唔支援），設定頁診斷用。
    public static string LastError { get; private set; } = "";

    // 設定改完（Save 之後）通知，俾主視窗即時重新套用。
    public static event Action<AppearanceSettings>? Changed;

    private static AppearanceSettings? _current;
    public static AppearanceSettings Current => _current ??= AppearanceSettings.Load();

    // 由 AppSettings 重新讀（設定頁直接寫 key 嗰陣用呢個先攞到新值）。
    public static AppearanceSettings Reload()
    {
        _current = AppearanceSettings.Load();
        return _current;
    }

    public static void Save(AppearanceSettings? settings = null)
    {
        settings ??= Current;
        settings.Save();
        _current = settings;
        Changed?.Invoke(settings);
    }

    // 一站式套用：重新讀設定 → 背景層 → 主色（自訂）→ 材質 → 圖標。
    // 主題要先 Themes.Apply，呢度先覆寫主色/背景。封面主色要切歌嗰陣
    // 另外叫 ApplyCoverAccent。root 傳 RootGrid；傳 null 就淨係改
    // window.Background（冇暗度/模糊效果）。
    public static AppearanceSettings ApplyFromSettings(
        Window window, Grid? root, ThemePalette theme)
    {
        AppearanceSettings settings = Reload();
        ApplyAll(window, root, theme, settings);
        return settings;
    }

    public static void ApplyAll(Window window, Grid? root,
        ThemePalette theme, AppearanceSettings? settings = null,
        Action<ShortcutIcon.Result>? iconDone = null)
    {
        settings ??= Current;
        if (root != null)
            AttachBackgroundLayer(root, settings, theme);
        else
            window.Background = CreateBackgroundBrush(settings, theme);
        ApplyAccentFromSettings(settings, theme);
        ApplyWindowMaterial(window, settings.Material, IsDarkTheme(theme));
        ApplyCustomIcon(window, settings.CustomIconPath, iconDone);
    }

    // ---------- 顏色工具 ----------
    public static bool TryParseColor(string? text, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            color = (Color)ColorConverter.ConvertFromString(text.Trim());
            return true;
        }
        catch { return false; }
    }

    public static Color ParseColor(string? text, Color fallback)
        => TryParseColor(text, out Color c) ? c : fallback;

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    // 相對亮度（sRGB 線性化），0=黑 1=白。
    public static double Luminance(Color c)
    {
        static double Lin(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    public static bool IsDarkTheme(ThemePalette theme)
        => Luminance(ParseColor(theme.Base, Colors.Black)) < 0.18;

    // 喺呢個底色上面用黑字定白字清楚啲。
    public static Color ContrastTextColor(Color background)
        => Luminance(background) > 0.35
            ? Color.FromRgb(0x1A, 0x1A, 0x1A)
            : Colors.White;

    // ---------- 背景 ----------
    // 自訂背景只保存原檔完整路徑，每次直接讀取原檔；不複製到
    // AppData、不建立磁碟快取，避免浪費儲存空間。以下只保留一張
    // 已解碼圖片於記憶體，令調整暗度／模糊時不用反覆解碼；換圖或
    // 清除背景時會即時釋放。原檔被移動或刪除後，背景會失效。
    private static string _bgCacheKey = "";
    private static BitmapImage? _bgCache;
    // 解碼失敗 key（路徑+mtime+解碼寬）：唔記低嘅話套用流程
    // 解完失敗再套用、再解、無限重試循環。同一 key 唔再試，
    // 檔案換咗（mtime 變）或者清除快取先再試。
    private static string _bgFailedKey = "";
    private static readonly object _bgCacheLock = new();

    // 解碼寬按模糊度分桶：模糊越大越唔使高解像（預設模糊 24
    // 之前照解 2560 闊，約 14MB 一張再加即時 BlurEffect 全窗
    // 中間表面）。模糊調返低嗰陣桶唔同會重新解碼，畫質跟返。
    private static int BackgroundDecodeWidth(AppearanceSettings settings)
        => settings.BackgroundBlur >= 16 ? 1280
            : settings.BackgroundBlur >= 8 ? 1600 : 2048;

    private static string BackgroundCacheKey(
        AppearanceSettings settings, string path)
        => path + "|" + File.GetLastWriteTimeUtc(path).Ticks
            + "|" + BackgroundDecodeWidth(settings);

    public static bool IsBackgroundImageCached(AppearanceSettings settings)
    {
        string path = settings.BackgroundImagePath.Trim();
        if (path.Length == 0 || !File.Exists(path)) return true;
        try
        {
            string key = BackgroundCacheKey(settings, path);
            lock (_bgCacheLock)
                return (_bgCache != null && _bgCacheKey == key)
                    || _bgFailedKey == key;
        }
        catch { return true; }
    }

    // 由原檔位置載入背景圖（凍結、解碼寬上限 2560 慳記憶體；
    // 只按路徑＋修改時間保留記憶體解碼結果，不寫任何副本）。
    // 讀唔到回 null 並寫 LastError。
    public static BitmapImage? LoadBackgroundImage(AppearanceSettings settings)
    {
        string path = settings.BackgroundImagePath.Trim();
        if (path.Length == 0 || !File.Exists(path))
        {
            if (path.Length > 0) LastError = $"背景圖片不存在：{path}";
            return null;
        }
        string key = "";
        try
        {
            key = BackgroundCacheKey(settings, path);
            lock (_bgCacheLock)
            {
                if (_bgCache != null && _bgCacheKey == key) return _bgCache;
                if (_bgFailedKey == key) return null;
            }
            // UI 線程唔同步解大圖（啟動/改外觀 lag 來源）：回 null，
            // 呼叫方背景解完再套用。背景線程先真解碼入快取。
            if (Application.Current?.Dispatcher.CheckAccess() == true)
                return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.DecodePixelWidth = BackgroundDecodeWidth(settings);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            // 直度圖淨 cap 寬會解到好高（1080x1920 按寬 2048
            // 解約 2048x3640，約 28MB）。高過寬 1.2 倍就按高
            // 1600 重解，總像素封頂，顯示裁剪結果不變。
            if (bmp.PixelHeight > bmp.PixelWidth * 1.2
                && bmp.PixelHeight > 1600)
            {
                var tall = new BitmapImage();
                tall.BeginInit();
                tall.UriSource = new Uri(path, UriKind.Absolute);
                tall.DecodePixelHeight = 1600;
                tall.CacheOption = BitmapCacheOption.OnLoad;
                tall.EndInit();
                tall.Freeze();
                bmp = tall;
            }
            lock (_bgCacheLock)
            {
                _bgCache = bmp;
                _bgCacheKey = key;
                if (_bgFailedKey == key) _bgFailedKey = "";
            }
            LastError = "";
            return bmp;
        }
        catch (Exception ex)
        {
            if (key.Length > 0)
                lock (_bgCacheLock) _bgFailedKey = key;
            LastError = $"背景圖片載入失敗：{ex.Message}";
            return null;
        }
    }

    public static void ClearBackgroundImageCache()
    {
        lock (_bgCacheLock)
        {
            _bgCache = null;
            _bgCacheKey = "";
            _bgFailedKey = "";
            _bgBlurCache = null;
            _bgBlurCacheKey = "";
        }
    }

    // 預模糊：即時 BlurEffect 掛喺全窗背景圖上面，WPF 要留
    // 全窗中間表面，動畫背景逐幀郁仲要逐幀重算模糊，RAM/CPU
    // 都食。模糊結果本身唔變，一次過喺細圖上面焗好（模糊咗
    // 嘅圖放大顯示同即時模糊肉眼一樣），之後淨係貼圖+transform。
    private static BitmapSource? _bgBlurCache;
    private static string _bgBlurCacheKey = "";

    public static BitmapSource MakeBlurredBitmap(
        BitmapSource source, int targetWidth, double radius)
    {
        if (source.PixelWidth <= 0 || source.PixelHeight <= 0
            || radius <= 0)
            return source;
        int w = Math.Min(targetWidth, source.PixelWidth);
        int h = Math.Max(1, (int)Math.Round(
            source.PixelHeight * (double)w / source.PixelWidth));
        // 半徑按縮放比例換算，顯示返全窗嗰陣模糊程度不變。
        double scaledRadius = Math.Max(1,
            radius * w / Math.Max(1.0, source.PixelWidth));
        var image = new Image
        {
            Source = source,
            Width = w,
            Height = h,
            Stretch = Stretch.Fill,
            Effect = new BlurEffect
            {
                Radius = scaledRadius,
                KernelType = KernelType.Gaussian,
                RenderingBias = RenderingBias.Performance,
            },
        };
        image.Measure(new Size(w, h));
        image.Arrange(new Rect(0, 0, w, h));
        var rtb = new RenderTargetBitmap(
            w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(image);
        rtb.Freeze();
        return rtb;
    }

    private static BitmapSource BlurredBackground(
        AppearanceSettings settings, BitmapImage img)
    {
        double blur = settings.BackgroundBlur;
        string key = _bgCacheKey + "|blur" + Math.Round(blur);
        lock (_bgCacheLock)
        {
            if (_bgBlurCache != null && _bgBlurCacheKey == key)
                return _bgBlurCache;
        }
        int target = blur >= 16 ? 720 : blur >= 8 ? 960 : 1280;
        // 顯示寬約以 1600 估：半徑換算去原圖座標再由
        // MakeBlurredBitmap 按縮圖比例縮返，顯示模糊度一致。
        var blurred = MakeBlurredBitmap(img, target,
            blur * img.PixelWidth / 1600.0);
        lock (_bgCacheLock)
        {
            _bgBlurCache = blurred;
            _bgBlurCacheKey = key;
        }
        return blurred;
    }

    // 簡單版背景 brush（俾 window.Background 直接用）。
    // 暗度/模糊喺 brush 度做唔到，要嗰啲效果請用背景層。
    public static Brush CreateBackgroundBrush(
        AppearanceSettings settings, ThemePalette theme)
    {
        switch (settings.Mode)
        {
            case BackgroundMode.Image:
                BitmapImage? img = LoadBackgroundImage(settings);
                if (img != null)
                {
                    var brush = new ImageBrush(img)
                    {
                        Stretch = ToStretch(settings.Fit),
                        Opacity = settings.BackgroundOpacity,
                    };
                    brush.Freeze();
                    return brush;
                }
                break;
            case BackgroundMode.SolidColor:
                if (TryParseColor(settings.BackgroundColorHex, out Color solid))
                {
                    var brush = new SolidColorBrush(solid)
                    { Opacity = settings.BackgroundOpacity };
                    brush.Freeze();
                    return brush;
                }
                break;
        }
        // 跟主題（或自訂值無效）：用主題 Base 色；
        // 有窗口材質嗰陣要透明，先透到 Mica/Acrylic。
        if (settings.Material != WindowMaterial.None)
            return Brushes.Transparent;
        var themeBrush = new SolidColorBrush(ParseColor(theme.Base, Colors.Black));
        themeBrush.Freeze();
        return themeBrush;
    }

    // 自訂背景圖片漂移：逐幀驅動見 BackgroundDrift.cs（唔用
    // Storyboard，實機靜止唔郁）。呢度只記住目前嗰張圖元素，
    // 背景層重砌／拆走嗰陣註銷舊圖，唔好繼續寫已拆走嘅元素。
    private static FrameworkElement? _bgImageDriftElement;

    private static void StopAnimatedBackgroundDrift()
    {
        BackgroundDrift.Unregister(_bgImageDriftElement);
        _bgImageDriftElement = null;
    }

    // 砌背景層：底圖（可模糊）+ 黑色暗度遮罩，唔截滑鼠。
    // 暗度/模糊只對背景圖有效；純色就係原色，唔會俾預設暗度改暗。
    public static Grid CreateBackgroundLayer(
        AppearanceSettings settings, ThemePalette theme)
    {
        // 新層取代舊層：舊漂移先停，唔好喺已拆走嘅圖上面白行。
        StopAnimatedBackgroundDrift();
        var layer = new Grid
        {
            Name = BackgroundLayerName,
            IsHitTestVisible = false,
            ClipToBounds = true,
            Opacity = settings.BackgroundOpacity,
        };

        bool handled = false;
        if (settings.Mode == BackgroundMode.Image)
        {
            BitmapImage? img = LoadBackgroundImage(settings);
            if (img != null)
            {
                double blur = settings.BackgroundBlur;
                // 「動畫背景」係獨立選項（照舊版分開），唔受
                // 「界面動畫」開關影響。
                bool animated = BackgroundDrift.Enabled;
                var image = new Image
                {
                    // 模糊預先焗入細圖，唔掛即時 BlurEffect
                    // （全窗中間表面+逐幀重算係 RAM 大頭）。
                    Source = blur >= 4
                        ? BlurredBackground(settings, img) : img,
                    Stretch = ToStretch(settings.Fit),
                    // 模糊會令邊緣變淡，放大少少遮住淡邊；動畫背景
                    // 慢速推近/平移都要預留邊，唔好露出底色。
                    Margin = new Thickness(
                        -(blur * 1.2 + (animated ? 30 : 0))),
                    RenderTransformOrigin = new Point(0.5, 0.5),
                };
                if (animated)
                {
                    // 舊版動畫背景原樣（bgDrift）：成層背景
                    // scale 1.05→1.13、translate (0,0)→(-14,10)，
                    // 26 秒 ease-in-out 來回；inset -30 預留邊。
                    // 逐幀寫 transform（BackgroundDrift），
                    // 「背景速度」滑桿即時改變推進率，唔跳起點。
                    var scale = new ScaleTransform(1.05, 1.05);
                    var move = new TranslateTransform(0, 0);
                    image.RenderTransform = new TransformGroup
                    { Children = new TransformCollection { scale, move } };
                    _bgImageDriftElement = image;
                    BackgroundDrift.Register(image, scale, move);
                }
                if (blur > 0 && blur < 4)
                {
                    // 輕微模糊保留即時效果保邊緣細節；表面細。
                    image.Effect = new BlurEffect
                    {
                        Radius = blur,
                        RenderingBias = RenderingBias.Performance,
                    };
                }
                layer.Children.Add(image);
                double darkness = settings.BackgroundDarkness / 100.0;
                if (darkness > 0)
                {
                    layer.Children.Add(new Border
                    {
                        Background = new SolidColorBrush(
                            Color.FromArgb((byte)Math.Round(darkness * 255), 0, 0, 0)),
                    });
                }
                handled = true;
            }
        }
        else if (settings.Mode == BackgroundMode.SolidColor
                 && TryParseColor(settings.BackgroundColorHex, out Color solid))
        {
            layer.Children.Add(new Border
            {
                Background = new SolidColorBrush(solid),
            });
            handled = true;
        }

        if (!handled)
        {
            if (settings.Material != WindowMaterial.None)
            {
                // 材質模式：背景層全透明，俾 DWM backdrop 透出嚟。
                layer.Background = Brushes.Transparent;
            }
            else
            {
                // 跟主題：綁 DynamicResource，主題切換自動跟，唔使重砌。
                var border = new Border();
                border.SetResourceReference(Border.BackgroundProperty, "BaseBrush");
                layer.Children.Add(border);
            }
        }
        return layer;
    }

    // 將背景層插入 root 最底（跨晒所有行列），舊嗰層會換走。
    // 注意：root 入面原本嘅面板如果有不透明背景（例如側欄 SideBrush），
    // 會遮住背景圖嗰部分，要透出嚟要嗰啲面板自己改半透明。
    public static Grid AttachBackgroundLayer(
        Grid root, AppearanceSettings settings, ThemePalette theme)
    {
        RemoveBackgroundLayer(root);
        Grid layer = CreateBackgroundLayer(settings, theme);
        Grid.SetRow(layer, 0);
        Grid.SetColumn(layer, 0);
        Grid.SetRowSpan(layer, Math.Max(1, root.RowDefinitions.Count));
        Grid.SetColumnSpan(layer, Math.Max(1, root.ColumnDefinitions.Count));
        root.Children.Insert(0, layer);
        return layer;
    }

    public static void RemoveBackgroundLayer(Grid root)
    {
        StopAnimatedBackgroundDrift();
        for (int i = root.Children.Count - 1; i >= 0; i--)
        {
            if (root.Children[i] is FrameworkElement fe
                && fe.Name == BackgroundLayerName)
                root.Children.RemoveAt(i);
        }
    }

    private static Stretch ToStretch(BackgroundFit fit) => fit switch
    {
        BackgroundFit.Fit => Stretch.Uniform,
        BackgroundFit.Stretch => Stretch.Fill,
        BackgroundFit.Center => Stretch.None,
        _ => Stretch.UniformToFill,
    };

    public static BackgroundFit ParseFit(string? text)
        => (text ?? "").Trim().ToLowerInvariant() switch
        {
            "fit" => BackgroundFit.Fit,
            "stretch" => BackgroundFit.Stretch,
            "center" => BackgroundFit.Center,
            _ => BackgroundFit.Fill,
        };

    // ---------- 主色 ----------
    // 將主色寫入 DynamicResource：AccentBrush / AccentTextBrush /
    // OnAccentBrush / PlayingRowBrush。Themes.Apply 會覆寫晒，
    // 所以次序係先套主題、再套主色。
    public static void ApplyAccent(Color accent, ThemePalette theme)
    {
        var res = Application.Current.Resources;
        Color baseColor = ParseColor(theme.Base, Colors.Black);
        bool dark = IsDarkTheme(theme);

        // AccentText 要喺底色上面睇得清：太暗就溝白、太淺就溝黑，
        // 直到對比夠或者溝到盡。
        Color accentText = accent;
        for (int i = 0; i < 10; i++)
        {
            double l1 = Luminance(accentText), l2 = Luminance(baseColor);
            double ratio = (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
            if (ratio >= 3.0) break;
            accentText = Mix(accentText, dark ? Colors.White : Colors.Black, 0.18);
        }

        void Set(string key, Color c)
        {
            var brush = new SolidColorBrush(c);
            brush.Freeze();
            res[key] = brush;
        }
        Set("AccentBrush", accent);
        Set("AccentTextBrush", accentText);
        Set("OnAccentBrush", ContrastTextColor(accent));
        Set("PlayingRowBrush",
            Mix(ParseColor(theme.Hover, baseColor), accent, 0.18));
    }

    // 跟設定套主色：自訂色先即刻套；跟封面要等切歌有封面先套，
    // 呢度唔郁（回 null）；跟主題就乜都唔做（Themes.Apply 已套）。
    public static Color? ApplyAccentFromSettings(
        AppearanceSettings settings, ThemePalette theme)
    {
        if (settings.EffectiveAccentMode == AccentMode.Custom
            && TryParseColor(settings.AccentColorHex, out Color custom))
        {
            ApplyAccent(custom, theme);
            return custom;
        }
        return null;
    }

    // 切歌嗰陣叫：開咗跟封面主色先提取同套用，回傳用咗嘅色。
    public static Color? ApplyCoverAccent(BitmapSource? cover,
        AppearanceSettings settings, ThemePalette theme)
    {
        if (!settings.AccentFromCover || cover == null) return null;
        Color? accent = ExtractAccentColor(cover, IsDarkTheme(theme));
        if (accent == null) return null;
        ApplyAccent(accent.Value, theme);
        return accent;
    }

    public static Color? ApplyCoverAccent(byte[]? coverBytes,
        AppearanceSettings settings, ThemePalette theme)
    {
        if (!settings.AccentFromCover || coverBytes == null
            || coverBytes.Length == 0)
            return null;
        Color? accent = ExtractAccentColor(coverBytes, IsDarkTheme(theme));
        if (accent == null) return null;
        ApplyAccent(accent.Value, theme);
        return accent;
    }

    // ---------- 封面主色提取 ----------
    // 縮到 96px、量化色桶計數，鮮豔色加權，避開近黑/近白/灰
    // （除非成張圖都係灰階）。回傳原色，唔做亮度調整。
    public static Color? ExtractDominantColor(BitmapSource? source)
    {
        if (source == null) return null;
        try
        {
            BitmapSource small = source;
            if (source.PixelWidth > 96 || source.PixelHeight > 96)
            {
                double scale = 96.0 / Math.Max(source.PixelWidth, source.PixelHeight);
                small = new TransformedBitmap(source,
                    new ScaleTransform(scale, scale));
            }
            var converted = new FormatConvertedBitmap(
                small, PixelFormats.Bgra32, null, 0);
            int w = converted.PixelWidth, h = converted.PixelHeight;
            if (w <= 0 || h <= 0) return null;
            int stride = w * 4;
            byte[] pixels = new byte[stride * h];
            converted.CopyPixels(pixels, stride, 0);

            // key = 量化後 RGB（每通道 4 bit），值 = 計數同原色總和。
            var buckets = new Dictionary<int, (long Count, long R, long G, long B)>();
            long totalR = 0, totalG = 0, totalB = 0, total = 0;
            for (int i = 0; i + 3 < pixels.Length; i += 4)
            {
                byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2], a = pixels[i + 3];
                if (a < 128) continue;
                int key = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
                buckets.TryGetValue(key, out var cur);
                buckets[key] = (cur.Count + 1, cur.R + r, cur.G + g, cur.B + b);
                totalR += r; totalG += g; totalB += b; total++;
            }
            if (total == 0) return null;

            Color? best = null;
            double bestScore = -1;
            Color? bestAny = null;
            double bestAnyScore = -1;
            foreach (var (count, sumR, sumG, sumB) in buckets.Values)
            {
                var avg = Color.FromRgb(
                    (byte)(sumR / count), (byte)(sumG / count), (byte)(sumB / count));
                var (_, sat, light) = RgbToHsl(avg);
                // 鮮豔加權：灰色唔好搶贏真正嘅主色。
                double score = count * (0.2 + sat * sat);
                if (score > bestAnyScore)
                {
                    bestAnyScore = score;
                    bestAny = avg;
                }
                if (sat < 0.22 || light < 0.07 || light > 0.93) continue;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = avg;
                }
            }
            return best ?? bestAny ?? Color.FromRgb(
                (byte)(totalR / total), (byte)(totalG / total), (byte)(totalB / total));
        }
        catch
        {
            return null;
        }
    }

    public static Color? ExtractDominantColor(byte[]? imageBytes)
    {
        if (imageBytes == null || imageBytes.Length == 0) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = new MemoryStream(imageBytes);
            bmp.DecodePixelWidth = 96;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return ExtractDominantColor(bmp);
        }
        catch
        {
            return null;
        }
    }

    // 主色版：提取之後將飽和度/亮度拉返去做主色睇得清嘅範圍。
    public static Color? ExtractAccentColor(BitmapSource? cover, bool darkBackground)
    {
        Color? dominant = ExtractDominantColor(cover);
        return dominant == null
            ? null
            : NormalizeAccent(dominant.Value, darkBackground);
    }

    public static Color? ExtractAccentColor(byte[]? coverBytes, bool darkBackground)
    {
        Color? dominant = ExtractDominantColor(coverBytes);
        return dominant == null
            ? null
            : NormalizeAccent(dominant.Value, darkBackground);
    }

    public static Color NormalizeAccent(Color color, bool darkBackground)
    {
        var (h, s, l) = RgbToHsl(color);
        // 近灰階封面唔好硬谷飽和度變怪色，淨係調亮度。
        if (s >= 0.12) s = Math.Clamp(s, 0.35, 0.85);
        l = darkBackground
            ? Math.Clamp(l, 0.45, 0.68)
            : Math.Clamp(l, 0.32, 0.52);
        return HslToRgb(h, s, l);
    }

    private static (double H, double S, double L) RgbToHsl(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2;
        if (Math.Abs(max - min) < 0.0001) return (0, 0, l);
        double d = max - min;
        double s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        double h;
        if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
        else if (max == g) h = (b - r) / d + 2;
        else h = (r - g) / d + 4;
        return (h / 6, s, l);
    }

    private static Color HslToRgb(double h, double s, double l)
    {
        if (s < 0.0001)
        {
            byte v = (byte)Math.Round(l * 255);
            return Color.FromRgb(v, v, v);
        }
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 1.0 / 2) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }
        return Color.FromRgb(
            (byte)Math.Round(Hue(p, q, h + 1.0 / 3) * 255),
            (byte)Math.Round(Hue(p, q, h) * 255),
            (byte)Math.Round(Hue(p, q, h - 1.0 / 3) * 255));
    }

    // ---------- 窗口材質（DWM） ----------
    public static WindowMaterial ParseMaterial(string? text)
        => (text ?? "").Trim().ToLowerInvariant() switch
        {
            "mica" => WindowMaterial.Mica,
            "mica-alt" or "micaalt" or "tabbed" => WindowMaterial.MicaAlt,
            "acrylic" => WindowMaterial.Acrylic,
            _ => WindowMaterial.None,
        };

    private static int WindowsBuild => Environment.OSVersion.Version.Build;

    public static bool IsWindows11 => WindowsBuild >= 22000;

    public static bool IsMaterialSupported(WindowMaterial material) => material switch
    {
        WindowMaterial.None => true,
        // Mica 要 Win11（22000+）；Acrylic 後備路 Win10 1803+ 都有。
        WindowMaterial.Mica or WindowMaterial.MicaAlt => WindowsBuild >= 22000,
        WindowMaterial.Acrylic => WindowsBuild >= 17134,
        _ => false,
    };

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpDefault = 0;
    private const int DwmwcpRound = 2;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmwaMicaEffect = 1029; // Win11 22000 舊路
    private const int DwmsbtNone = 1;
    private const int DwmsbtMainWindow = 2;       // Mica
    private const int DwmsbtTransientWindow = 3;  // Acrylic
    private const int DwmsbtTabbedWindow = 4;     // Mica Alt

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(
        IntPtr hwnd, ref WindowCompositionAttributeData data);

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor; // AABBGGRR
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute; // WCA_ACCENT_POLICY = 19
        public IntPtr Data;
        public int SizeOfData;
    }

    // 最近一次 ApplyWindowMaterial 係咪真係啟用咗 backdrop
    // （唔支援/失敗/關閉都係 false）。面板半透明同背景層透明
    // 要跟呢個，唔好淨睇設定值——Win10 揀 Mica 唔支援嗰陣
    // 如果照樣全透明，透出嚟嘅唔係材質而係穿窿黑底。
    public static bool MaterialActive { get; private set; }

    // 套窗口材質。視窗未建立 hwnd 會延到 SourceInitialized 先套，
    // 嗰陣都回 true。唔支援嘅材質（例如 Win10 揀 Mica）回 false
    // 並寫 LastError，唔會改壞視窗。材質開咗會將 window.Background
    // 設透明（唔係 WPF 不透明底色會遮晒 backdrop）；關返嗰陣如果
    // 背景仲係透明就還原跟主題 BaseBrush。
    // 關鍵根源：WindowChrome GlassFrameThickness=0 嗰陣 DWM
    // backdrop 唔會入到 client area，backdrop type 設咗都透唔出；
    // 要 -1（成個視窗 extend frame）先真透。關材質還原 0。
    // 注意：有不透明背景層/面板遮住嘅部分一樣透唔到材質，
    // 嗰部分由呼叫方（Batch20Actions/UiOverhaul）處理。
    public static bool ApplyWindowMaterial(
        Window window, WindowMaterial material, bool darkMode)
    {
        bool wantBackdrop = material != WindowMaterial.None
            && IsMaterialSupported(material);
        var chrome = System.Windows.Shell.WindowChrome
            .GetWindowChrome(window);
        if (chrome != null)
            chrome.GlassFrameThickness = wantBackdrop
                ? new Thickness(-1) : new Thickness(0);

        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            void OnSourceInitialized(object? sender, EventArgs e)
            {
                window.SourceInitialized -= OnSourceInitialized;
                ApplyWindowMaterial(window, material, darkMode);
            }
            window.SourceInitialized += OnSourceInitialized;
            return true;
        }

        try
        {
            int dark = darkMode ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode,
                ref dark, sizeof(int));
            // 材質模式 GlassFrameThickness=-1，WindowChrome 圓角
            // 唔生效，backdrop 四角要靠 DWM 系統圓角剪，唔係
            // 內容圓角外面會留方形材質角。非材質還原預設，
            // 圓角由 WindowChrome 視窗區域管（實際半徑 12）。
            if (IsWindows11)
            {
                int corner = wantBackdrop
                    ? DwmwcpRound : DwmwcpDefault;
                DwmSetWindowAttribute(hwnd,
                    DwmwaWindowCornerPreference,
                    ref corner, sizeof(int));
            }

            bool ok;
            if (material == WindowMaterial.None)
            {
                ok = ClearBackdrop(hwnd);
                MaterialActive = false;
                if (window.Background == Brushes.Transparent)
                    window.SetResourceReference(
                        Window.BackgroundProperty, "BaseBrush");
            }
            else if (!IsMaterialSupported(material))
            {
                LastError = material == WindowMaterial.Acrylic
                    ? "Acrylic 需要 Windows 10 1803 或以上。"
                    : "Mica 需要 Windows 11。";
                ClearBackdrop(hwnd);
                MaterialActive = false;
                // fallback 還原主題底：之前開過材質留低嘅透明底
                // 唔清走就會穿窿，唔係透材質。
                if (window.Background == Brushes.Transparent)
                    window.SetResourceReference(
                        Window.BackgroundProperty, "BaseBrush");
                return false;
            }
            else if (WindowsBuild >= 22621)
            {
                // Win11 22H2+：正式 DWM backdrop type。
                int backdrop = material switch
                {
                    WindowMaterial.Mica => DwmsbtMainWindow,
                    WindowMaterial.MicaAlt => DwmsbtTabbedWindow,
                    _ => DwmsbtTransientWindow,
                };
                ok = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType,
                    ref backdrop, sizeof(int)) == 0;
            }
            else if (material is WindowMaterial.Mica or WindowMaterial.MicaAlt)
            {
                // Win11 22000：未有 backdrop type，用舊 Mica 屬性
                // （Mica Alt 喺呢版分唔到，當 Mica）。
                int mica = 1;
                ok = DwmSetWindowAttribute(hwnd, DwmwaMicaEffect,
                    ref mica, sizeof(int)) == 0;
            }
            else
            {
                // Win10 Acrylic：合成屬性後備，帶深/淺色調。
                ok = SetAccentPolicy(hwnd, accentState: 4, // ACRYLICBLURBEHIND
                    gradientColor: darkMode ? unchecked((int)0xB3181818)
                                            : unchecked((int)0xB3F5F5F5));
            }

            if (ok && material != WindowMaterial.None)
            {
                window.Background = Brushes.Transparent;
                MaterialActive = true;
                LastError = "";
            }
            else if (!ok)
            {
                MaterialActive = false;
                LastError = "窗口材質套用失敗（DWM 拒絕）。";
                if (window.Background == Brushes.Transparent)
                    window.SetResourceReference(
                        Window.BackgroundProperty, "BaseBrush");
            }
            return ok;
        }
        catch (Exception ex)
        {
            MaterialActive = false;
            LastError = $"窗口材質套用失敗：{ex.Message}";
            return false;
        }
    }

    private static bool ClearBackdrop(IntPtr hwnd)
    {
        bool ok = true;
        if (WindowsBuild >= 22621)
        {
            int none = DwmsbtNone;
            ok = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType,
                ref none, sizeof(int)) == 0;
        }
        else if (WindowsBuild >= 22000)
        {
            int mica = 0;
            DwmSetWindowAttribute(hwnd, DwmwaMicaEffect,
                ref mica, sizeof(int));
        }
        if (WindowsBuild < 22621)
        {
            // 清走 Win10 Acrylic 後備（ACCENT_DISABLED = 0）。
            SetAccentPolicy(hwnd, accentState: 0, gradientColor: 0);
        }
        return ok;
    }

    private static bool SetAccentPolicy(
        IntPtr hwnd, int accentState, int gradientColor)
    {
        var policy = new AccentPolicy
        {
            AccentState = accentState,
            AccentFlags = 0,
            GradientColor = gradientColor,
            AnimationId = 0,
        };
        int size = Marshal.SizeOf<AccentPolicy>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = 19, // WCA_ACCENT_POLICY
                Data = ptr,
                SizeOfData = size,
            };
            return SetWindowCompositionAttribute(hwnd, ref data) != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    // ---------- 自訂圖標 ----------
    // 載入圖標圖（.ico 揀最大嗰格，其他格式解碼寬上限 256）。
    // 俾 window.Icon 用；系統匣小圖示唔跟自訂圖標，保留自繪原樣。
    // 讀唔到回 null。
    public static ImageSource? LoadIconSource(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        path = path.Trim();
        if (!File.Exists(path))
        {
            LastError = $"圖標檔案不存在：{path}";
            return null;
        }
        try
        {
            ImageSource source;
            if (path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase))
            {
                var decoder = new IconBitmapDecoder(
                    new Uri(path, UriKind.Absolute),
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);
                source = decoder.Frames
                    .OrderByDescending(f => f.PixelWidth * f.PixelHeight)
                    .First();
            }
            else
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.DecodePixelWidth = 256;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                source = bmp;
            }
            if (source.CanFreeze) source.Freeze();
            LastError = "";
            return source;
        }
        catch (Exception ex)
        {
            LastError = $"圖標載入失敗：{ex.Message}";
            return null;
        }
    }

    // 套自訂圖標去視窗（標題列/工作列/Alt-Tab），同時即時更新
    // 桌面同開始選單捷徑圖示（ShortcutIcon 改 .lnk 本身，唔使
    // 重開檔案總管；系統匣小圖示唔改）。路徑留空 = 清除，視窗
    // 同捷徑一齊還原程式預設圖標。exe 本身圖標執行時改唔到，
    // 所以捷徑係指去 AppData 生成嘅 .ico。
    // 載入失敗回 false 並保留現有圖標，唔會清走。
    // iconDone 非空 = 用戶親手揀/還原，捷徑寫完回呼真結果俾
    // 設定頁顯示（背景線程回呼，呼叫端 marshal 返 UI）。
    public static bool ApplyCustomIcon(Window window, string? path,
        Action<ShortcutIcon.Result>? iconDone = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            // 還原靚 default icon（app.ico），唔好 null 出藍格。
            try
            {
                window.Icon = new BitmapImage(new Uri(
                    "pack://application:,,,/app.ico"));
            }
            catch { window.Icon = null; }
            ShortcutIcon.ApplyToShortcuts(null, iconDone);
            return true;
        }
        ImageSource? icon = LoadIconSource(path);
        if (icon == null)
        {
            // 診斷唔好留住上次預設結果，唔係用戶揀咗自訂都
            // 睇到 icon=<default> 以為冇接線。
            ShortcutIcon.NoteFailure(
                $"source={path} load=FAIL {LastError}");
            iconDone?.Invoke(new ShortcutIcon.Result(false, 0, 0,
                LastError.Length > 0 ? LastError
                    : "圖標載入失敗，桌面捷徑未更新"));
            return false;
        }
        window.Icon = icon;
        ShortcutIcon.ApplyToShortcuts(path, iconDone);
        return true;
    }
}
