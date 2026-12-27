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
        if (!IsLoaded || !Motion.Enabled)
        {
            ViewToggleIndicatorTransform.X = x;
            ViewToggleIndicator.Width = width;
            return;
        }
        double fromX = ViewToggleIndicatorTransform.X;
        double fromW = ViewToggleIndicator.ActualWidth > 0
            ? ViewToggleIndicator.ActualWidth : width;
        var start = DateTime.UtcNow;
        double ms = Motion.DurationMs(240); // 柔和滑動，唔突出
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
            // 純 ease-out：冇過衝、冇拉伸，膠囊平滑移過去就夠
            double e = 1 - Math.Pow(1 - t, 3);
            ViewToggleIndicatorTransform.X = fromX + (x - fromX) * e;
            ViewToggleIndicator.Width = fromW + (width - fromW) * e;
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
    // hover 放大/底色、按壓縮放、底欄+全螢幕箭嘴轉向全部經呢度，
    // Motion.AnimateDouble 統一處理開關（熄咗即時去終值，
    // 箭嘴方向照樣即刻反映開/收狀態）同 animSpeed。
    private void AnimateHover(DependencyObject target, DependencyProperty prop,
        double to, double ms, bool spring = false)
    {
        Motion.AnimateDouble(target, prop, null, to, ms,
            spring
                ? new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut }
                : new CubicEase { EasingMode = EasingMode.EaseOut });
    }

    private void NowPlayingArea_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // 舊版 .bar-info:hover 底色淡入 + 封面輕放大；箭嘴唔跳，淨係撳嗰陣轉向做 feedback
        AnimateHover(NowPlayingHoverBrush, SolidColorBrush.OpacityProperty, 1, 150);
        AnimateHover(NowCoverScale, ScaleTransform.ScaleXProperty, 1.06, 220, spring: true);
        AnimateHover(NowCoverScale, ScaleTransform.ScaleYProperty, 1.06, 220, spring: true);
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

    // 撳底欄歌位開全螢幕、再撳熄返（舊版 toggleNow），箭嘴仔轉向。
    // 開邊頁跟右下全螢幕掣同一機制：記住上次離開全螢幕嗰頁
    // （封面/歌詞/接下來播放），唔寫死封面；_fsPane 只存記憶體，
    // 重開程式還原預設封面頁。
    internal void ToggleFullscreenFromBar()
    {
        AnimateHover(NowPlayingScale, ScaleTransform.ScaleXProperty, 1, 220, spring: true);
        AnimateHover(NowPlayingScale, ScaleTransform.ScaleYProperty, 1, 220, spring: true);
        if (_fullscreen) SetFullscreen(false);
        else OpenFullscreen(_fsPane);
        SyncChevron();
    }

    internal void SyncChevron()
    {
        // 舊版 .bar-chev.open rotate(180deg) .35s ease-out
        // 底欄左邊歌位同右邊全螢幕掣箭嘴一齊轉向，唔跳動，淨係方向做 feedback
        AnimateHover(NowChevronRotate, RotateTransform.AngleProperty,
            _fullscreen ? 180 : 0, 350);
        AnimateHover(FullscreenChevronRotate, RotateTransform.AngleProperty,
            _fullscreen ? 180 : 0, 350);
        NowPlayingArea.ToolTip = _fullscreen
            ? "正在播放：點按收起全螢幕" : "正在播放：點按開啟全螢幕";
        FullscreenButton.ToolTip = _fullscreen
            ? "收起全螢幕（Esc 退出）" : "全螢幕播放（Esc 退出）";
    }
}
