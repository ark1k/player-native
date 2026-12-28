using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MusicPlayerNative;

// 界面動畫統一入口：animations 開關 + animSpeed 倍率（0.5–2.0）。
// 所有界面動畫（code 逐幀/DoubleAnimation 同 XAML Storyboard）
// 都經呢度計時長，唔好再喺各處自己讀 AppSettings 又漏咗邊處。
// 頻譜同 ui_V2 視覺效果係內容（跟音樂郁），唔屬界面動畫，
// 唔經呢度，熄界面動畫唔影響佢哋。
public static class Motion
{
    public static bool Enabled => AppSettings.Get("animations") != "0";

    public static double Speed =>
        Math.Clamp(AppSettings.GetDouble("animSpeed", 1.0), 0.5, 2.0);

    // 背景速度專屬值（外觀設定滑桿，0.25–3.0，預設 1.0）。
    // 照舊版：背景速度同界面動畫速度分開，唔相乘——舊版
    // animationDuration = 26 * 100 / bgSpeedPct，animSpeed
    // 唔影響背景。實際漂移速度就係呢個值本身。
    public static double AnimatedBackgroundSpeed =>
        Math.Clamp(AppSettings.GetDouble("animatedBgSpeed", 1.0), 0.25, 3.0);

    // 實際時長：熄咗 = 0（即時完成），開住 = 原時長 / 倍率。
    public static double DurationMs(double baseMs)
        => Enabled ? baseMs / Speed : 0;

    public static TimeSpan Duration(double baseMs)
        => TimeSpan.FromMilliseconds(DurationMs(baseMs));

    // 模板 Trigger 嘅 XAML Storyboard 唔可以綁 DynamicResource
    // SpeedRatio：模板封存要凍結 Storyboard，綁咗凍結唔到，
    // 成個程式開唔到（beta1.25/1.26 crash）。嗰啲 hover/按壓/
    // 捲軸動畫固定原速，開關/倍率只影響 code 動畫同下拉淡入。

    // 設定改完即時更新下拉彈出淡入，唔使重開。
    public static void ApplyToResources()
    {
        if (Application.Current == null) return;
        Application.Current.Resources["MotionPopupAnimation"] =
            Enabled ? PopupAnimation.Fade : PopupAnimation.None;
    }

    // 統一 DoubleAnimation：熄咗即刻寫終值（先清走進行中動畫，
    // 免舊動畫之後又覆寫返）；開住用計好嘅時長。
    // from 為 null 即由目前值開始（唔跳）。
    public static void AnimateDouble(DependencyObject target,
        DependencyProperty property, double? from, double to,
        double baseMs, IEasingFunction? easing = null,
        Action? completed = null)
    {
        if (!Enabled || baseMs <= 0)
        {
            BeginAnimation(target, property, null);
            target.SetValue(property, to);
            completed?.Invoke();
            return;
        }
        var anim = from.HasValue
            ? new DoubleAnimation(from.Value, to, Duration(baseMs))
            : new DoubleAnimation(to, Duration(baseMs));
        if (easing != null) anim.EasingFunction = easing;
        if (completed != null)
            anim.Completed += (_, _) => completed();
        BeginAnimation(target, property, anim);
    }

    private static void BeginAnimation(DependencyObject target,
        DependencyProperty property, AnimationTimeline? anim)
    {
        if (target is UIElement el) el.BeginAnimation(property, anim);
        else if (target is Animatable a) a.BeginAnimation(property, anim);
    }

    // ---------- 圖示互動 motion ----------
    // 全部 transform/opacity，唔觸發排版；熄界面動畫即時去終值。
    // 掣本身 hover/按壓縮放喺 App.xaml 模板，呢度係掣入面圖示
    // 嘅狀態 feedback，兩層唔打架。

    private static ScaleTransform? EnsureScale(FrameworkElement el)
    {
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        if (el.RenderTransform is ScaleTransform st) return st;
        if (el.RenderTransform != null
            && el.RenderTransform != Transform.Identity) return null;
        st = new ScaleTransform(1, 1);
        el.RenderTransform = st;
        return st;
    }

    // 狀態切換彈一下：心形讚好、隨機/循環開關嗰類。
    // peak 唔好大過 1.3，唔係好似玩具；回程帶少少過衝收穩。
    public static void Pop(FrameworkElement el, double peak = 1.18,
        double baseMs = 280)
    {
        var st = EnsureScale(el);
        if (st == null) return;
        if (!Enabled)
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = 1; st.ScaleY = 1;
            return;
        }
        double ms = DurationMs(baseMs);
        DoubleAnimationUsingKeyFrames Make()
        {
            var a = new DoubleAnimationUsingKeyFrames();
            a.KeyFrames.Add(new LinearDoubleKeyFrame(1,
                KeyTime.FromTimeSpan(TimeSpan.Zero)));
            a.KeyFrames.Add(new EasingDoubleKeyFrame(peak,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms * 0.38)),
                new CubicEase { EasingMode = EasingMode.EaseOut }));
            a.KeyFrames.Add(new EasingDoubleKeyFrame(1,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)),
                new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut }));
            return a;
        }
        st.BeginAnimation(ScaleTransform.ScaleXProperty, Make());
        st.BeginAnimation(ScaleTransform.ScaleYProperty, Make());
    }

    private static readonly Dictionary<FrameworkElement, int> _iconSwapGen = new();

    // 兩圖示互換（播放/暫停、靜音）：入嗰個淡入＋由細放大，
    // 出嗰個淡走先收起，唔再硬跳。快速來回撳有世代守衛，
    // 舊淡出完成唔會收起啱啱入返嚟嗰個。
    public static void CrossfadeIcons(FrameworkElement show,
        FrameworkElement hide)
    {
        if (show == hide) return;
        int gen = (_iconSwapGen.TryGetValue(hide, out int g) ? g : 0) + 1;
        _iconSwapGen[hide] = gen;
        _iconSwapGen[show] = (_iconSwapGen.TryGetValue(show, out int gs) ? gs : 0) + 1;
        if (!Enabled)
        {
            show.BeginAnimation(UIElement.OpacityProperty, null);
            hide.BeginAnimation(UIElement.OpacityProperty, null);
            show.Opacity = 1; hide.Opacity = 1;
            show.Visibility = Visibility.Visible;
            hide.Visibility = Visibility.Collapsed;
            return;
        }
        show.Visibility = Visibility.Visible;
        AnimateDouble(show, UIElement.OpacityProperty, 0, 1, 180,
            new CubicEase { EasingMode = EasingMode.EaseOut });
        var st = EnsureScale(show);
        if (st != null)
        {
            var ease = new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut };
            AnimateDouble(st, ScaleTransform.ScaleXProperty, 0.72, 1, 240, ease);
            AnimateDouble(st, ScaleTransform.ScaleYProperty, 0.72, 1, 240, ease);
        }
        AnimateDouble(hide, UIElement.OpacityProperty, null, 0, 130,
            new CubicEase { EasingMode = EasingMode.EaseOut },
            completed: () =>
            {
                if (_iconSwapGen.TryGetValue(hide, out int cur) && cur == gen)
                {
                    hide.Visibility = Visibility.Collapsed;
                    hide.Opacity = 1;
                }
            });
    }

    // 純淡入（迷你窗切歌文字/封面嗰類細元素）。
    public static void FadeIn(FrameworkElement el, double baseMs = 240,
        double fromOpacity = 0.25)
    {
        if (!Enabled)
        {
            el.BeginAnimation(UIElement.OpacityProperty, null);
            el.Opacity = 1;
            return;
        }
        AnimateDouble(el, UIElement.OpacityProperty, fromOpacity, 1,
            baseMs, new CubicEase { EasingMode = EasingMode.EaseOut });
    }

    // 逐幀 lerp 因子跟速度調整（拖動幽靈/插入線跟隨嗰類）：
    // 速度加倍即每幀行多啲，唔係淨係改總時長數字。
    public static double FrameLerp(double baseFactor)
        => Enabled
            ? 1 - Math.Pow(1 - Math.Clamp(baseFactor, 0, 1), Speed)
            : 1;
}
