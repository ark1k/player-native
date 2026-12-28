using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;

namespace MusicPlayerNative;

// 字體資料夾：%APPDATA%\Music Player Native\fonts
// 用戶將下載返嚟嘅字體（例如 Google Fonts）解壓縮之後，將
// .ttf／.otf／.ttc 檔案放入呢個資料夾（子資料夾亦可，解壓
// 出嚟成個資料夾搬入去都得），設定入面即刻揀得到，唔使
// 安裝入 Windows，唔使打字體名。
// 存檔值 uiFont：
//   ""                 跟預設
//   "folder:<相對路徑>|<字體家族名>"  資料夾入面嘅字體檔
//   其他               舊存檔打嘅系統字體名，照舊支援
public partial class MainWindow
{
    private static string FontsFolderPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native", "fonts");

    private static string EnsureFontsFolder()
    {
        string folder = FontsFolderPath;
        try { Directory.CreateDirectory(folder); } catch { }
        return folder;
    }

    private sealed record FolderFont(string Value, string Display,
        string FamilyName);

    private static readonly string[] FontExtensions =
        { ".ttf", ".otf", ".ttc" };

    private static bool IsFontFile(string path) =>
        FontExtensions.Contains(Path.GetExtension(path),
            StringComparer.OrdinalIgnoreCase);

    // 掃描字體資料夾（連子資料夾），列出入面嘅字體家族。
    // 逐個檔案用 GlyphTypeface 讀家族名：新放入嘅檔案即刻
    // 讀到，唔受 WPF 資料夾字體快取影響；同一家族多個檔案
    // （唔同粗幼）揀最接近正常粗幼嗰個做代表。
    private static List<FolderFont> ScanFolderFonts()
    {
        string root = EnsureFontsFolder();
        var files = new List<string>();
        var stack = new Stack<string>();
        // 唔跟 reparse point（junction/symlink）：舊版照跟，
        // junction 指返上層就無限循環掃到爆。visited 再兜底，
        // 檔案數封頂免異常資料夾拖死掃描。
        var visited = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase);
        stack.Push(root);
        while (stack.Count > 0 && files.Count < 4000)
        {
            string dir = stack.Pop();
            if (!visited.Add(Path.GetFullPath(dir))) continue;
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    try
                    {
                        if ((File.GetAttributes(sub)
                                & FileAttributes.ReparsePoint) != 0)
                            continue;
                    }
                    catch { continue; }
                    stack.Push(sub);
                }
                foreach (string file in Directory.EnumerateFiles(dir))
                    if (IsFontFile(file)) files.Add(file);
            }
            catch { /* 讀唔到嘅子資料夾跳過，唔好成個掃描死 */ }
        }

        // (資料夾, 家族名) -> 最佳代表檔案同評分
        var best = new Dictionary<string, (string File, int Score)>(
            StringComparer.OrdinalIgnoreCase);
        var familyOf = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            string? family = null;
            int score = 100;
            try
            {
                var glyph = new GlyphTypeface(new Uri(file));
                family = PickFamilyName(glyph.FamilyNames);
                // 正常粗幼、直立優先；粗體/斜體/幼體檔案做代表
                // 會令成個介面跟住變粗變斜。
                score = Math.Abs(glyph.Weight.ToOpenTypeWeight() - 400)
                    + (glyph.Style == FontStyles.Normal ? 0 : 1000);
            }
            catch { /* 壞檔或者 .ttc 讀唔到，下面用資料夾掃描補 */ }
            if (string.IsNullOrWhiteSpace(family)) continue;
            string dir = Path.GetDirectoryName(file) ?? root;
            string key = dir + "\n" + family;
            if (!best.TryGetValue(key, out var cur) || score < cur.Score)
            {
                best[key] = (file, score);
                familyOf[key] = family;
            }
        }

        var result = new List<FolderFont>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, (file, _)) in best)
        {
            string family = familyOf[key];
            string rel = Path.GetRelativePath(root, file);
            result.Add(new FolderFont(
                "folder:" + rel + "|" + family, family, family));
            seenDirs.Add(Path.GetDirectoryName(file) ?? root);
        }

        // GlyphTypeface 讀唔到嘅（例如 .ttc 集合檔）用 WPF
        // 資料夾掃描補返，值存資料夾相對路徑，套用嗰陣用
        // "./#家族名" 引用成個資料夾。
        foreach (string file in files)
        {
            string dir = Path.GetDirectoryName(file) ?? root;
            if (seenDirs.Contains(dir)) continue;
            seenDirs.Add(dir);
            try
            {
                foreach (FontFamily fam in Fonts.GetFontFamilies(
                             new Uri(dir + Path.DirectorySeparatorChar)))
                {
                    string? family = PickFamilyName(fam.FamilyNames);
                    if (string.IsNullOrWhiteSpace(family)) continue;
                    string relDir = Path.GetRelativePath(root, dir);
                    result.Add(new FolderFont(
                        "folder:" + relDir + "|" + family,
                        family, family));
                }
            }
            catch { }
        }

        // 同名家族喺唔同子資料夾出現，顯示名加返資料夾名分返。
        var dupes = result.GroupBy(f => f.FamilyName,
                StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        result = result.Select(f =>
        {
            if (!dupes.Contains(f.FamilyName)) return f;
            string rel = f.Value["folder:".Length..]
                .Split('|')[0];
            string where = Path.GetDirectoryName(rel);
            return f with
            {
                Display = string.IsNullOrEmpty(where)
                    ? f.FamilyName + "（字體資料夾）"
                    : f.FamilyName + "（" + where + "）",
            };
        }).ToList();

        result.Sort((a, b) => string.Compare(a.Display, b.Display,
            StringComparison.CurrentCultureIgnoreCase));
        return result;
    }

    // GlyphTypeface.FamilyNames 用 CultureInfo 做 key，
    // FontFamily.FamilyNames 用 XmlLanguage，兩個都要接。
    private static string? PickFamilyName(
        IDictionary<System.Globalization.CultureInfo, string> names)
    {
        foreach (string lang in new[] { "en-US", "zh-TW", "zh-HK", "zh-CN" })
        {
            System.Globalization.CultureInfo culture;
            try { culture = System.Globalization.CultureInfo.GetCultureInfo(lang); }
            catch { continue; }
            if (names.TryGetValue(culture, out string? name)
                && !string.IsNullOrWhiteSpace(name))
                return name.Trim();
        }
        foreach (string name in names.Values)
            if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
        return null;
    }

    private static string? PickFamilyName(
        IDictionary<XmlLanguage, string> names)
    {
        foreach (string lang in new[] { "en-us", "zh-tw", "zh-hk", "zh-cn" })
            if (names.TryGetValue(XmlLanguage.GetLanguage(lang),
                    out string? name)
                && !string.IsNullOrWhiteSpace(name))
                return name.Trim();
        foreach (string name in names.Values)
            if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
        return null;
    }

    // 將 uiFont 存檔值解做實際 FontFamily；資料夾字體用檔案
    // 引用（./相對路徑#家族名），中文缺字由後面嘅後備字體補。
    // 檔案俾人刪走咗就自動跌返後備字體，唔會出亂碼或者崩潰。
    private static FontFamily? ResolveUiFontFamily(string custom)
    {
        if (!custom.StartsWith("folder:", StringComparison.Ordinal))
            return null;
        string body = custom["folder:".Length..];
        int bar = body.LastIndexOf('|');
        if (bar <= 0 || bar == body.Length - 1) return null;
        string rel = body[..bar];
        string family = body[(bar + 1)..];
        string root = EnsureFontsFolder();
        string full = Path.GetFullPath(Path.Combine(root, rel));
        // 存檔值唔可以指去字體資料夾以外嘅位置。
        if (!full.StartsWith(
                Path.GetFullPath(root) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)
            && !string.Equals(full, Path.GetFullPath(root),
                StringComparison.OrdinalIgnoreCase))
            return null;
        const string fallback = ", Microsoft JhengHei UI, Segoe UI";
        if (IsFontFile(full))
        {
            // 檔案名可以有空格（例如 Noto Sans TC），URI 要編碼。
            string relUri = Uri.EscapeUriString(rel.Replace('\\', '/'));
            return new FontFamily(
                new Uri(root + Path.DirectorySeparatorChar),
                "./" + relUri + "#" + family + fallback);
        }
        return new FontFamily(
            new Uri(full + Path.DirectorySeparatorChar),
            "./#" + family + fallback);
    }

    // ---------- 設定：字體下拉＋開啟資料夾＋重新整理 ----------
    private ComboBox? _fontBox;
    private TextBlock? _fontStatusText;
    private bool _fontBoxRebuilding;
    // 字體掃描快取+世代：掃描逐檔 GlyphTypeface 讀家族名，
    // 舊版喺 UI 線程同步行，字體多就凍結設定頁。而家背景掃、
    // 結果快取，「重新整理」先強制重掃。
    private List<FolderFont>? _folderFontsCache;
    private int _fontScanGeneration;

    private StackPanel FontSettingPanel()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var caption = new TextBlock
        {
            Text = "字體（ui_V2 不變）", FontSize = 13.5,
            Margin = new Thickness(0, 0, 0, 6),
        };
        caption.SetResourceReference(TextBlock.ForegroundProperty,
            "TextBrush");
        panel.Children.Add(caption);

        _fontBox = new ComboBox { FontSize = 13.5, MinHeight = 38 };
        _fontBox.SelectionChanged += (_, _) =>
        {
            if (_fontBoxRebuilding) return;
            if (_fontBox.SelectedItem is ComboBoxItem item
                && item.Tag is string value)
            {
                AppSettings.Set("uiFont", value);
                ApplyFontFamily();
            }
        };
        // 開啟字體資料夾掣放喺字體下拉隔離，一撳即開資料夾
        // 放入解壓好嘅字體檔。
        var boxRow = new Grid();
        boxRow.ColumnDefinitions.Add(new ColumnDefinition());
        boxRow.ColumnDefinitions.Add(new ColumnDefinition
            { Width = GridLength.Auto });
        boxRow.Children.Add(_fontBox);
        var openFolderButton = SettingButton("開啟字體資料夾", () =>
        {
            string folder = EnsureFontsFolder();
            try
            {
                Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch { }
        });
        openFolderButton.Margin = new Thickness(8, 0, 0, 0);
        openFolderButton.VerticalAlignment = VerticalAlignment.Stretch;
        Grid.SetColumn(openFolderButton, 1);
        boxRow.Children.Add(openFolderButton);
        panel.Children.Add(boxRow);

        var row = new WrapPanel();
        row.Children.Add(SettingButton("重新整理字體清單", () =>
        {
            RebuildFontBox(force: true);
            ApplyFontFamily();
        }));
        panel.Children.Add(row);

        _fontStatusText = new TextBlock
        {
            FontSize = 12, Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        _fontStatusText.SetResourceReference(
            TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(_fontStatusText);

        var hint = new TextBlock
        {
            Text = "把解壓後的 .ttf／.otf／.ttc 放入字體資料夾，"
                + "再重新整理清單即可選擇。",
            FontSize = 12, Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty,
            "MutedBrush");
        panel.Children.Add(hint);

        RebuildFontBox();
        return panel;
    }

    private void RebuildFontBox(bool force = false)
    {
        if (_fontBox == null) return;
        if (!force && _folderFontsCache != null)
        {
            PopulateFontBox(_folderFontsCache);
            return;
        }
        if (_fontStatusText != null)
            _fontStatusText.Text = "正在掃描字體資料夾…";
        int generation = ++_fontScanGeneration;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            List<FolderFont> fonts;
            try { fonts = ScanFolderFonts(); }
            catch { fonts = new List<FolderFont>(); }
            Dispatcher.BeginInvoke(() =>
            {
                if (generation != _fontScanGeneration) return;
                _folderFontsCache = fonts;
                PopulateFontBox(fonts);
            });
        });
    }

    private void PopulateFontBox(List<FolderFont> fonts)
    {
        if (_fontBox == null) return;
        _fontBoxRebuilding = true;
        try
        {
            string current = (AppSettings.Get("uiFont") ?? "").Trim();
            _fontBox.Items.Clear();
            _fontBox.Items.Add(new ComboBoxItem
            {
                Content = "預設字體", Tag = "",
            });
            foreach (FolderFont font in fonts)
            {
                var item = new ComboBoxItem
                {
                    Content = font.Display, Tag = font.Value,
                };
                // 下拉入面用返嗰款字體顯示自己個名，揀之前睇到樣。
                try
                {
                    FontFamily? preview =
                        ResolveUiFontFamily(font.Value);
                    if (preview != null) item.FontFamily = preview;
                }
                catch { }
                _fontBox.Items.Add(item);
            }
            // 目前揀緊嘅唔喺清單入面（舊存檔系統字體名，或者
            // 檔案俾人刪走咗）：保留做一項，唔好靜靜雞改走
            // 用戶嘅選擇；顯示名講明係咩回事。
            bool found = current.Length == 0
                || fonts.Any(f => string.Equals(f.Value, current,
                    StringComparison.OrdinalIgnoreCase));
            if (!found)
            {
                string label = current.StartsWith("folder:",
                        StringComparison.Ordinal)
                    ? "目前字體（檔案已不在資料夾）"
                    : current + "（系統字體）";
                _fontBox.Items.Add(new ComboBoxItem
                {
                    Content = label, Tag = current,
                });
            }
            foreach (object obj in _fontBox.Items)
            {
                if (obj is ComboBoxItem item
                    && item.Tag is string value
                    && string.Equals(value, current,
                        StringComparison.OrdinalIgnoreCase))
                {
                    _fontBox.SelectedItem = item;
                    break;
                }
            }
            if (_fontBox.SelectedIndex < 0) _fontBox.SelectedIndex = 0;
            if (_fontStatusText != null)
                _fontStatusText.Text = fonts.Count > 0
                    ? $"字體資料夾內找到 {fonts.Count} 款字體。"
                    : "字體資料夾目前沒有字體檔案。";
        }
        finally { _fontBoxRebuilding = false; }
    }
}
