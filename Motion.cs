using System.Windows;
using System.Windows.Controls.Primitives;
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

    // 動態背景專屬速度（外觀設定滑桿，0.25–3.0，預設 1.0）。
    // 同 animSpeed 相乘做實際漂移速度：預設 1.0 即保持加滑桿之前
    // 嘅速度，唔會更新完背景突然變快/變慢；用戶拉滑桿即時改
    // Storyboard SpeedRatio，唔重砌背景層、唔跳返起點。
    public static double AnimatedBackgroundSpeed =>
        Math.Clamp(AppSettings.GetDouble("animatedBgSpeed", 1.0), 0.25, 3.0);

    public static double AnimatedBackgroundEffectiveSpeed =>
        Speed * AnimatedBackgroundSpeed;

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

    // 逐幀 lerp 因子跟速度調整（拖動幽靈/插入線跟隨嗰類）：
    // 速度加倍即每幀行多啲，唔係淨係改總時長數字。
    public static double FrameLerp(double baseFactor)
        => Enabled
            ? 1 - Math.Pow(1 - Math.Clamp(baseFactor, 0, 1), Speed)
            : 1;
}
