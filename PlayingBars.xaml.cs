using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace MusicPlayerNative;

// 播緊圖示（四條柱）：IsPlaying 先郁，暫停／收起／回收即停返
// 原高，唔好喺背景空轉。跟音樂郁嘅內容，唔屬界面動畫
// （同頻譜／視覺效果一樣，見 Motion.cs），熄界面動畫唔影響。
public partial class PlayingBars : UserControl
{
    public static readonly DependencyProperty IsPlayingProperty =
        DependencyProperty.Register(nameof(IsPlaying), typeof(bool),
            typeof(PlayingBars),
            new PropertyMetadata(false,
                (d, _) => ((PlayingBars)d).UpdateAnimation()));

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    private Storyboard? _storyboard;
    private bool _running;

    public PlayingBars()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateAnimation();
        Unloaded += (_, _) => StopAnimation();
        IsVisibleChanged += (_, _) => UpdateAnimation();
    }

    private void UpdateAnimation()
    {
        if (!IsPlaying || !IsLoaded || !IsVisible)
        {
            StopAnimation();
            return;
        }
        _storyboard ??= BuildStoryboard();
        // 已行緊就唔好重 Begin 跳返起點（Loaded/IsVisibleChanged
        // 會重複觸發）。自己記 _running，唔好用 GetCurrentState：
        // 未 Begin 過嗰陣佢會擲例外。
        if (!_running)
        {
            _storyboard.Begin(this, true);
            _running = true;
        }
    }

    private void StopAnimation()
    {
        if (_running) _storyboard?.Stop(this);
        _running = false;
        // Stop 後返底值；再寫死一次，回收容器唔留殘影。
        Bar1Scale.ScaleY = 1;
        Bar2Scale.ScaleY = 1;
        Bar3Scale.ScaleY = 1;
        Bar4Scale.ScaleY = 1;
    }

    private Storyboard BuildStoryboard()
    {
        var sb = new Storyboard();
        // 每條柱唔同時長／幅度，錯開先似跟住音樂跳，
        // 唔好四條一齊升降變呼吸燈。
        AddBar(sb, Bar1Scale, from: 0.55, to: 1.5, seconds: 0.46);
        AddBar(sb, Bar2Scale, from: 1.0, to: 0.45, seconds: 0.58);
        AddBar(sb, Bar3Scale, from: 0.5, to: 1.35, seconds: 0.39);
        AddBar(sb, Bar4Scale, from: 1.6, to: 0.6, seconds: 0.51);
        return sb;
    }

    private static void AddBar(Storyboard sb, DependencyObject target,
        double from, double to, double seconds)
    {
        var anim = new DoubleAnimation(from, to,
            TimeSpan.FromSeconds(seconds))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase
            {
                EasingMode = EasingMode.EaseInOut,
            },
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim,
            new PropertyPath("ScaleY"));
        sb.Children.Add(anim);
    }
}
