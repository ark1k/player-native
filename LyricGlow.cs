using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MusicPlayerNative;

// 歌詞亮起光暈：照舊 Tauri 版做法同參數。
// 新一行亮起嗰陣閃一下柔和外光暈，再 ease-out 淡走，唔係常駐硬光暈。
// 舊版係三層 text-shadow（半徑 6/18/36px，alpha 由強度/亮度計出，
// 強度過 80% 先有第三層）；WPF 一個 DropShadowEffect 得一層，
// 所以歌詞行模板疊三份文字副本，每份一層 blur，同步淡出，
// 主文字喺最上面，效果同三層 text-shadow 一樣柔。
// 預設同舊版完全一樣：白色、強度 35%、擴散 100%、亮度 100%、0.9 秒
// （alpha .385/.158/0、半徑 6/18/36px）。強度 0% 即完全關閉。
// 上一行嘅光暈唔會俾切行截斷，淡完自己清走（舊版同一原則）。
public partial class MainWindow
{
    private readonly record struct GlowSpec(
        Color Color, double A1, double A2, double A3,
        double R1, double R2, double R3, double Seconds);

    private GlowSpec CurrentGlowSpec()
    {
        string mode = AppSettings.Get("lyricsGlowMode") ?? "white";
        Color baseColor = Colors.White;
        if (mode == "custom")
        {
            if (Appearance.TryParseColor(
                    AppSettings.Get("lyricsGlowColor"), out Color c))
                baseColor = c;
        }
        else if (mode == "cover")
        {
            baseColor = CoverGlowColor() ?? Colors.White;
        }
        double strength = Math.Clamp(
            AppSettings.GetDouble("lyricsGlowStrength", 80), 0, 200) / 100;
        double spread = Math.Clamp(
            AppSettings.GetDouble("lyricsGlowSpread", 120), 0, 300) / 100;
        double bright = Math.Clamp(
            AppSettings.GetDouble("lyricsGlowBrightness", 80), 0, 200) / 100;
        double rawTime = AppSettings.GetDouble("lyricsGlowTime", 2.0);
        if (rawTime > 3) rawTime /= 1000; // beta1.20 舊設定係毫秒
        double seconds = Math.Clamp(rawTime, 0.2, 3.0);
        // 舊版 applyLyricGlow 嘅 alpha 公式，逐條照搬
        double a1 = Math.Min(1, strength * 1.1 * bright);
        double a2 = Math.Min(0.9,
            (strength * 0.45 + Math.Max(0, strength - 1) * 0.2) * bright);
        double a3 = Math.Min(0.7, Math.Max(0, strength - 0.8) * 0.35 * bright);
        return new GlowSpec(baseColor, a1, a2, a3,
            6 * spread, 18 * spread, 36 * spread, seconds);
    }

    // 跟隨封面主色：用返封面主色快取；未計好就背景計，今次先用白色，
    // 下一行亮起就用封面色（舊版 dynRgb 未有嗰陣都係白色）。
    private Color? CoverGlowColor()
    {
        if (_current == null) return null;
        BitmapSource? cover = FsCoverImage.Source as BitmapSource
            ?? PanelCoverImage.Source as BitmapSource
            ?? _current.CoverThumb;
        if (cover == null) return null;
        bool dark = _uiVersion == 2 || Appearance.IsDarkTheme(_theme);
        string key = AccentCacheKey(_current, cover, dark);
        if (TryGetAccent(key, out Color? cached))
            return cached;
        if (!BeginAccentCompute(key)) return null; // 已有人計緊
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            Color? accent = Appearance.ExtractAccentColor(cover, dark);
            Dispatcher.BeginInvoke(() => StoreAccent(key, accent));
        });
        return null;
    }

    // 新行亮起閃光暈。跳轉（seek/切歌/開面板）唔閃，照舊版 jumped 判斷。
    private void PlayLyricGlow(int idx)
    {
        GlowSpec spec = CurrentGlowSpec();
        if (spec.A1 <= 0.003 && spec.A2 <= 0.003) return;
        foreach (ListBox list in new[] { LyricsList, FsLyricsList })
        {
            if (!list.IsVisible) continue;
            if (list.ItemContainerGenerator.ContainerFromIndex(idx)
                    is FrameworkElement el)
            {
                AnimateGlowIn(el, spec, settle: false);
            }
            else
            {
                // 行未實體化（捲動未到）：等一幀再試，仲係唱緊嗰行先閃
                ListBox captured = list;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (idx != _activeLyricIndex || !captured.IsVisible) return;
                    if (captured.ItemContainerGenerator.ContainerFromIndex(idx)
                            is FrameworkElement el2)
                        AnimateGlowIn(el2, spec, settle: false);
                });
            }
        }
    }

    private static void AnimateGlowIn(DependencyObject root, GlowSpec spec,
        bool settle)
    {
        TextBlock? a = FindNamed<TextBlock>(root, "GlowA");
        TextBlock? b = FindNamed<TextBlock>(root, "GlowB");
        TextBlock? c = FindNamed<TextBlock>(root, "GlowC");
        if (a != null) AnimateGlowLayer(a, spec.A1, spec.R1, spec, settle);
        if (b != null) AnimateGlowLayer(b, spec.A2, spec.R2, spec, settle);
        if (c != null) AnimateGlowLayer(c, spec.A3, spec.R3, spec, settle);
    }

    private static void AnimateGlowLayer(TextBlock tb, double alpha,
        double radius, GlowSpec spec, bool settle)
    {
        tb.BeginAnimation(UIElement.OpacityProperty, null);
        if (alpha <= 0.003 || radius <= 0.1)
        {
            tb.Opacity = 0;
            tb.Effect = null;
            return;
        }
        var effect = new DropShadowEffect
        {
            Color = spec.Color,
            BlurRadius = radius,
            ShadowDepth = 0,
            Opacity = 1,
            RenderingBias = RenderingBias.Performance,
        };
        tb.Foreground = new SolidColorBrush(spec.Color);
        tb.Effect = effect;
        // 預覽行淡完還原靜態光暈（舊版預覽唔會變到冇光）；
        // 歌詞行淡完歸零，唔常駐。
        tb.Opacity = settle ? alpha : 0;
        // 淡出時長經 Motion：熄咗界面動畫唔閃光暈（預覽保留靜態），
        // animSpeed 跟倍率。舊版固定 spec.Seconds 唔理設定。
        double fadeMs = Motion.DurationMs(spec.Seconds * 1000);
        if (fadeMs <= 0)
        {
            tb.Opacity = settle ? alpha : 0;
            if (!settle) tb.Effect = null;
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(alpha, 0,
            new Duration(TimeSpan.FromMilliseconds(fadeMs)))
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop,
        };
        // 光暈淡出限 30fps：alpha 變化慢，30fps 每幀步距約
        // 0.035 睇唔出；唔限嘅話跟螢幕 refresh rate（144Hz
        // 即 144fps）逐幀重合成嗰行字加兩層 blur，唱緊歌
        // 每行都嚟一次。淨限呢條淡出動畫，唔影響其他 motion。
        System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(
            fade, 30);
        // 只動畫 Opacity、BlurRadius 固定：舊版連半徑一齊動畫，
        // 連續約 2 秒逐幀重新 blur 光柵化，每唱一行 burst 一次。
        // 視覺幾乎一樣（光暈淡出），唔再逐幀重 blur。
        fade.Completed += (_, _) =>
        {
            if (settle)
            {
                tb.Opacity = alpha;
                effect.BlurRadius = radius;
            }
            else
            {
                tb.Opacity = 0;
                tb.Effect = null;
            }
        };
        tb.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private static T? FindNamed<T>(DependencyObject root, string name)
        where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T fe && fe.Name == name) return fe;
            T? found = FindNamed<T>(child, name);
            if (found != null) return found;
        }
        return null;
    }

    // ---------- 設定（跟舊版：顏色模式/強度/擴散/亮度/時間/預覽） ----------
    private StackPanel? _glowColorPanel;
    private Grid? _glowPreview;

    private void AddLyricGlowSettings(StackPanel root)
    {
        root.Children.Add(SettingSelect("lyricsGlowMode", "歌詞亮起光暈顏色",
            new[] { ("white", "白色"), ("cover", "跟隨封面主色"),
                    ("custom", "自訂顏色") },
            "white", () => { UpdateGlowColorEnabled(); ReplayGlowPreview(); }));
        _glowColorPanel = SettingText("lyricsGlowColor",
            "自訂光暈顏色（#RRGGBB）", "#FFFFFF", ReplayGlowPreview);
        root.Children.Add(_glowColorPanel);
        root.Children.Add(SettingSlider("lyricsGlowStrength", "光暈強度",
            0, 200, 80, "%", ReplayGlowPreview));
        root.Children.Add(SettingSlider("lyricsGlowSpread", "光暈擴散範圍",
            0, 300, 120, "%", ReplayGlowPreview));
        root.Children.Add(SettingSlider("lyricsGlowBrightness", "光暈亮度",
            0, 200, 80, "%", ReplayGlowPreview));
        root.Children.Add(SettingSlider("lyricsGlowTime", "光暈持續時間",
            0.2, 3.0, 2.0, " 秒", ReplayGlowPreview));
        root.Children.Add(BuildGlowPreview());
        UpdateGlowColorEnabled();
        ReplayGlowPreview();
    }

    private void UpdateGlowColorEnabled()
    {
        if (_glowColorPanel == null) return;
        bool custom = (AppSettings.Get("lyricsGlowMode") ?? "white") == "custom";
        _glowColorPanel.IsEnabled = custom;
        _glowColorPanel.Opacity = custom ? 1 : 0.45;
    }

    private StackPanel BuildGlowPreview()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        var glowCaption = new TextBlock
        {
            Text = "光暈預覽（調整上面四項即時預覽）",
            FontSize = 13, Margin = new Thickness(0, 0, 0, 6),
        };
        glowCaption.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(glowCaption);
        _glowPreview = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(2, 6, 2, 6),
        };
        foreach (string name in new[] { "GlowA", "GlowB", "GlowC" })
        {
            _glowPreview.Children.Add(new TextBlock
            {
                Name = name, Text = "歌詞亮起預覽",
                FontSize = 20, FontWeight = FontWeights.ExtraBold,
                Foreground = Brushes.White, Opacity = 0,
                IsHitTestVisible = false,
            });
        }
        var main = new TextBlock
        {
            Text = "歌詞亮起預覽", FontSize = 20,
            FontWeight = FontWeights.ExtraBold,
        };
        main.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        _glowPreview.Children.Add(main);
        panel.Children.Add(_glowPreview);
        return panel;
    }

    private void ReplayGlowPreview()
    {
        if (_glowPreview == null) return;
        AnimateGlowIn(_glowPreview, CurrentGlowSpec(), settle: true);
    }

    private StackPanel SettingSelect(string key, string label,
        (string Value, string Label)[] options, string def,
        Action? onChanged = null)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var selectCaption = new TextBlock
        {
            Text = label, FontSize = 13.5, Margin = new Thickness(0, 0, 0, 6),
        };
        selectCaption.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        panel.Children.Add(selectCaption);
        var box = new ComboBox { FontSize = 13, Padding = new Thickness(10, 7, 10, 7) };
        string current = AppSettings.Get(key) ?? def;
        foreach ((string value, string text) in options)
        {
            box.Items.Add(new ComboBoxItem { Content = text, Tag = value });
            if (value == current) box.SelectedIndex = box.Items.Count - 1;
        }
        if (box.SelectedIndex < 0) box.SelectedIndex = 0;
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is ComboBoxItem item && item.Tag is string v)
            {
                AppSettings.Set(key, v);
                onChanged?.Invoke();
            }
        };
        panel.Children.Add(box);
        return panel;
    }
}
