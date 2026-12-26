using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MusicPlayerNative;

// Motion 張力（motion graphic 手感）：
// 快起步、帶少少過衝再收穩，唔係線性/普通 ease-out 咁死。
// 指示器/掣/面板入場用彈簧曲線；欄寬用張力曲線但唔過衝，免版面彈。
public partial class MainWindow
{
    // 張力曲線：前段加速蓄勢，中段高速，尾段收穩（無過衝版）
    private static double EaseTension(double t)
    {
        t = Math.Clamp(t, 0, 1);
        // cubic-bezier(.22,1.2,.36,1) 近似：快起 + 尾段貼地
        double u = 1 - t;
        return 1 - u * u * u * (1 - 0.35 * t);
    }

    // 彈簧曲線：輕微過衝（約 +4%）再收穩，motion graphic 張力
    private static double EaseSpring(double t)
    {
        t = Math.Clamp(t, 0, 1);
        const double c = 1.2; // 過衝強度，細過典型 back ease，唔誇張
        double u = t - 1;
        return 1 + (c + 1) * u * u * u + c * u * u;
    }

    private void AnimateIndicatorTo(double x, double width)
    {
        if (!IsLoaded)
        {
            ViewToggleIndicatorTransform.X = x;
            ViewToggleIndicator.Width = width;
            return;
        }
        double fromX = ViewToggleIndicatorTransform.X;
        double fromW = ViewToggleIndicator.ActualWidth > 0
            ? ViewToggleIndicator.ActualWidth : width;
        var start = DateTime.UtcNow;
        const double ms = 340;
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            double t = (DateTime.UtcNow - start).TotalMilliseconds / ms;
            if (t >= 1)
            {
                CompositionTarget.Rendering -= handler;
                ViewToggleIndicatorTransform.X = x;
                ViewToggleIndicator.Width = width;
                return;
            }
            double e = EaseSpring(t);
            ViewToggleIndicatorTransform.X = fromX + (x - fromX) * e;
            // 寬度跟張力曲線拉伸，滑動時有拉長感
            double stretch = 1 + Math.Sin(t * Math.PI) * 0.12;
            ViewToggleIndicator.Width =
                (fromW + (width - fromW) * EaseTension(t)) * stretch;
        };
        CompositionTarget.Rendering += handler;
    }

    internal void SlideViewToggleIndicator()
    {
        // 清單掣 62 闊、專輯分組掣 82 闊
        if (_albumView) AnimateIndicatorTo(62, 82);
        else AnimateIndicatorTo(0, 62);
        ViewAlbumButton.Background = Brushes.Transparent;
        ViewListButton.Background = Brushes.Transparent;
        ViewAlbumButton.SetResourceReference(System.Windows.Controls.Button.ForegroundProperty,
            _albumView ? "TextBrush" : "MutedBrush");
        ViewListButton.SetResourceReference(System.Windows.Controls.Button.ForegroundProperty,
            !_albumView ? "TextBrush" : "MutedBrush");
    }

    // ---------- Hover motion graphic + 底欄歌位（舊版 bar-info） ----------
    private void AnimateHover(DependencyObject target, DependencyProperty prop,
        double to, double ms, bool spring = false)
    {
        var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = spring
                ? new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut }
                : new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        if (target is Animatable a) a.BeginAnimation(prop, anim);
    }

    private void NowPlayingArea_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // 舊版 .bar-info:hover 底色淡入 + 封面輕放大 + 箭嘴仔向上郁提示開合
        AnimateHover(NowPlayingHoverBrush, SolidColorBrush.OpacityProperty, 1, 150);
        AnimateHover(NowCoverScale, ScaleTransform.ScaleXProperty, 1.06, 220, spring: true);
        AnimateHover(NowCoverScale, ScaleTransform.ScaleYProperty, 1.06, 220, spring: true);
        NudgeChevron();
    }

    private void NowPlayingArea_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        AnimateHover(NowPlayingHoverBrush, SolidColorBrush.OpacityProperty, 0, 200);
        AnimateHover(NowCoverScale, ScaleTransform.ScaleXProperty, 1, 220);
        AnimateHover(NowCoverScale, ScaleTransform.ScaleYProperty, 1, 220);
        AnimateHover(NowPlayingScale, ScaleTransform.ScaleXProperty, 1, 180);
        AnimateHover(NowPlayingScale, ScaleTransform.ScaleYProperty, 1, 180);
    }

    private void NowPlayingArea_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject src
            && FindAncestorButton(src) == NowHeartButton) return;
        AnimateHover(NowPlayingScale, ScaleTransform.ScaleXProperty, 0.98, 90);
        AnimateHover(NowPlayingScale, ScaleTransform.ScaleYProperty, 0.98, 90);
    }

    // 箭嘴仔郁下：hover 時向開合方向輕跳兩下提示，開住全螢幕方向相反
    private TranslateTransform? _chevronShift;
    private void NudgeChevron()
    {
        _chevronShift ??= EnsureChevronShift();
        double dir = _fullscreen ? 1 : -1; // 未開向上提示展開，開住向下提示收起
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0,
            KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(3.5 * dir,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(160)),
            new CubicEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320)),
            new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut }));
        _chevronShift.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    private TranslateTransform EnsureChevronShift()
    {
        var group = new TransformGroup();
        var shift = new TranslateTransform();
        group.Children.Add(NowChevronRotate);
        group.Children.Add(shift);
        NowChevron.RenderTransform = group;
        return shift;
    }

    // 撳底欄歌位開全螢幕、再撳熄返（舊版 toggleNow），箭嘴仔轉向
    internal void ToggleFullscreenFromBar()
    {
        AnimateHover(NowPlayingScale, ScaleTransform.ScaleXProperty, 1, 220, spring: true);
        AnimateHover(NowPlayingScale, ScaleTransform.ScaleYProperty, 1, 220, spring: true);
        if (_fullscreen) SetFullscreen(false);
        else OpenFullscreen("cover");
        SyncChevron();
    }

    internal void SyncChevron()
    {
        // 舊版 .bar-chev.open rotate(180deg) .35s ease-out
        AnimateHover(NowChevronRotate, RotateTransform.AngleProperty,
            _fullscreen ? 180 : 0, 350);
        NowPlayingArea.ToolTip = _fullscreen
            ? "正在播放：撳收起全螢幕" : "正在播放：撳開全螢幕";
    }
}
