using System.IO;
using System.Windows;
using System.Windows.Media;

namespace MusicPlayerNative;

public sealed record ThemePalette(
    string Id, string Name,
    string Base, string Side, string Border, string Text, string Sub,
    string Muted, string Faint, string Accent, string AccentText, string OnAccent,
    string Hover, string Selected, string Input, string Track);

public static class Themes
{
    public static readonly ThemePalette[] All =
    {
        new("charcoal", "炭灰陶土", "#18181B", "#141416", "#27272A", "#E4E4E7", "#D4D4D8",
            "#9C9CA4", "#71717A", "#C85A32", "#E8A183", "#FFF7F2", "#1F1F22", "#26262A", "#1D1D20", "#2E2E33"),
        new("warm-light", "暖白編輯", "#FAF9F6", "#F4F2ED", "#E5E0D8", "#292524", "#57534E",
            "#78716C", "#A8A29E", "#2D4A3E", "#2D4A3E", "#FAF9F6", "#F0EDE6", "#E9E5DC", "#FFFFFF", "#E7E2D9"),
        new("ink-navy", "墨藍啞光", "#10151C", "#0D1117", "#232E3D", "#E2E8F0", "#94A3B8",
            "#7D8CA0", "#5A687C", "#6482A5", "#A8C0DC", "#F0F5FA", "#161E29", "#1C2735", "#161D27", "#2A3648"),
        new("sepia", "深棕復古", "#1A1613", "#16120F", "#332A24", "#EDE6DE", "#C4B6A8",
            "#A8988A", "#7A6C60", "#B08434", "#DEBE78", "#1A1613", "#241D18", "#2E2620", "#221C17", "#3E332A"),
        new("sage", "鼠尾草淺綠", "#F2F4F1", "#ECF0EC", "#DCE2DC", "#262E28", "#4A584E",
            "#69786E", "#9BA89E", "#3E604A", "#345440", "#F2F4F1", "#E6ECE6", "#DDE6DD", "#FAFBF9", "#D6DED6"),
    };

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Music Player Native", "settings.txt");

    public static ThemePalette LoadSaved()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string id = File.ReadAllText(SettingsPath).Trim();
                var found = All.FirstOrDefault(t => t.Id == id);
                if (found != null) return found;
            }
        }
        catch { /* 讀唔到就用預設 */ }
        return All[0];
    }

    public static void Apply(ThemePalette theme, bool save = true)
    {
        var res = Application.Current.Resources;
        void Set(string key, string hex)
            => res[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        Set("BaseBrush", theme.Base);
        Set("SideBrush", theme.Side);
        Set("BorderBrush", theme.Border);
        Set("TextBrush", theme.Text);
        Set("SubBrush", theme.Sub);
        Set("MutedBrush", theme.Muted);
        Set("FaintBrush", theme.Faint);
        Set("AccentBrush", theme.Accent);
        Set("AccentTextBrush", theme.AccentText);
        Set("OnAccentBrush", theme.OnAccent);
        Set("HoverBrush", theme.Hover);
        Set("SelectedBrush", theme.Selected);
        Set("PlayingRowBrush", theme.Hover);
        Set("InputBrush", theme.Input);
        Set("TrackBrush", theme.Track);
        if (!save) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, theme.Id);
        }
        catch { /* 存唔到唔阻使用 */ }
    }
}
