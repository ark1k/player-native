using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MusicPlayerNative;

// 播緊圖示（四條柱）：IsPlaying 先郁，暫停／收起／回收即停返
// 原高，唔好喺背景空轉。跟音樂郁嘅內容，唔屬界面動畫
// （同頻譜／視覺效果一樣，見 Motion.cs），熄界面動畫唔影響。
//
// 逐幀由 CompositionTarget.Rendering 直接寫 ScaleY，唔用
// Storyboard：之前 Storyboard.Begin 喺清單虛擬化容器入面
// 實機唔郁（圖示靜止），逐幀寫值冇 clock／namescope 問題，
// 保證真郁。只有播緊嗰行（最多清單／專輯／佇列幾份）先訂閱，
// 停低即退訂，唔食資源。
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

    private bool _running;
    private TimeSpan _startTime;
    private bool _hasStartTime;
    private TimeSpan _lastWriteTime;
    private bool _hasWriteTime;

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
        if (_running) return;
        _running = true;
        _hasStartTime = false;
        _hasWriteTime = false;
        CompositionTarget.Rendering += OnRendering;
    }

    private void StopAnimation()
    {
        if (_running)
        {
            CompositionTarget.Rendering -= OnRendering;
            _running = false;
        }
        // 停低返原高，回收容器唔留殘影。
        Bar1Scale.ScaleY = 1;
        Bar2Scale.ScaleY = 1;
        Bar3Scale.ScaleY = 1;
        Bar4Scale.ScaleY = 1;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_running) return;
        // 雙保險：狀態變咗但事件未到（回收／收起）即停，
        // 唔好喺背景繼續寫值。
        if (!IsPlaying || !IsLoaded || !IsVisible)
        {
            StopAnimation();
            return;
        }
        var args = (RenderingEventArgs)e;
        // 節流到約 30fps：四條柱週期 0.78–1.16 秒，30fps
        // 每步相位行約 4% 週期，睇落一樣順；逐幀 60fps 寫
        // ScaleY 令清單嗰行每幀重合成，多份圖示（清單/專輯/
        // 佇列/全螢幕）疊埋係常駐 GPU 開支之一。
        if (_hasWriteTime
            && (args.RenderingTime - _lastWriteTime).TotalSeconds < 0.028)
            return;
        _lastWriteTime = args.RenderingTime;
        _hasWriteTime = true;
        if (!_hasStartTime)
        {
            _startTime = args.RenderingTime;
            _hasStartTime = true;
        }
        double t = (args.RenderingTime - _startTime).TotalSeconds;
        // 每條柱唔同時長／幅度／相位，錯開先似跟住音樂跳，
        // 唔好四條一齊升降變呼吸燈。幅度要夠大，細圖示都睇得出郁。
        Bar1Scale.ScaleY = Wave(t, period: 0.92, phase: 0.0, mid: 1.02, amp: 0.52);
        Bar2Scale.ScaleY = Wave(t, period: 1.16, phase: 1.3, mid: 0.72, amp: 0.30);
        Bar3Scale.ScaleY = Wave(t, period: 0.78, phase: 2.6, mid: 0.92, amp: 0.45);
        Bar4Scale.ScaleY = Wave(t, period: 1.02, phase: 4.0, mid: 1.10, amp: 0.58);
    }

    private static double Wave(double t, double period, double phase,
        double mid, double amp) =>
        mid + amp * Math.Sin(2 * Math.PI * t / period + phase);
}
