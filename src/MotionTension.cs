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

    private int _viewToggleIndicatorGen;

    private void AnimateIndicatorTo(double x, double width)
    {
        int gen = ++_viewToggleIndicatorGen;
        if (!IsLoaded || !Motion.Enabled)
        {
            ViewToggleIndicatorTransform.X = x;
            ViewToggleIndicator.Width = width;
            return;
        }
        double fromX = ViewToggleIndicatorTransform.X;
        double fromW = ViewToggleIndicator.ActualWidth > 0
            ? ViewToggleIndicator.ActualWidth : width;
        double ms = Motion.DurationMs(240); // 柔和滑動，唔突出
        // RenderingTime 同幀同步，唔用 DateTime.UtcNow
        // （約 15.6ms 粒度，膠囊滑動會跳格）。
        TimeSpan? lastFrame = null;
        double elapsed = 0;
        EventHandler? handler = null;
        handler = (_, args) =>
        {
            if (gen != _viewToggleIndicatorGen)
            {
                // 已有新指示器動畫：舊 handler 即刻退場，
                // 唔好兩個一齊寫位置打架。
                CompositionTarget.Rendering -= handler;
                return;
            }
            var now = ((System.Windows.Media.RenderingEventArgs)args)
                .RenderingTime;
            if (lastFrame.HasValue)
                elapsed += Math.Min(
                    (now - lastFrame.Value).TotalMilliseconds, 33);
            lastFrame = now;
            double t = elapsed / ms;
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

    // ---------- 設定頁開關 motion ----------
    // 開：淡入輕升（SettingsButton_Click）。關：之前硬收，
    // 而家淡出輕降先收起，同開對稱。淡出期間邏輯上已經係
    // 關閉（SettingsIsOpen=false）：導覽記錄/XP 分頁標示唔好
    // 俾仲未收起嘅 Visibility 誤導；期間再撳即取消淡出重開。
    private bool _settingsClosing;
    private int _settingsCloseGen;

    internal bool SettingsIsOpen =>
        SettingsPanel.Visibility == Visibility.Visible && !_settingsClosing;

    private void CancelSettingsClose()
    {
        _settingsCloseGen++;
        _settingsClosing = false;
        SettingsPanel.IsHitTestVisible = true;
    }

    // 直接收起（XP 切分頁嗰類唔行開關掣嘅路）：取消進行中
    // 淡出，免佢完成嗰陣收起之後重開咗嘅設定頁。
    private void ForceCloseSettingsPanel()
    {
        CancelSettingsClose();
        SettingsPanel.BeginAnimation(OpacityProperty, null);
        SettingsPanel.Opacity = 1;
        if (SettingsPanel.RenderTransform is TranslateTransform shift)
        {
            shift.BeginAnimation(TranslateTransform.XProperty, null);
            shift.BeginAnimation(TranslateTransform.YProperty, null);
            shift.X = 0;
            shift.Y = 0;
        }
        SettingsPanel.Visibility = Visibility.Collapsed;
    }

    private void CloseSettingsPanelAnimated()
    {
        // v2 設定係分頁，轉分頁唔行 motion（淡出閃），即時收起。
        if (!Motion.Enabled || _uiVersion == 2)
        {
            ForceCloseSettingsPanel();
            return;
        }
        _settingsClosing = true;
        int gen = ++_settingsCloseGen;
        // 淡出期間唔接點擊，免撳穿去下面清單/設定掣誤觸
        SettingsPanel.IsHitTestVisible = false;
        if (SettingsPanel.RenderTransform is not TranslateTransform shift)
        {
            shift = new TranslateTransform();
            SettingsPanel.RenderTransform = shift;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Motion.AnimateDouble(shift, TranslateTransform.YProperty,
            null, 8, 170, ease);
        Motion.AnimateDouble(SettingsPanel, OpacityProperty,
            null, 0, 170, ease,
            completed: () =>
            {
                if (gen != _settingsCloseGen || !_settingsClosing) return;
                _settingsClosing = false;
                SettingsPanel.Visibility = Visibility.Collapsed;
                SettingsPanel.Opacity = 1;
                SettingsPanel.IsHitTestVisible = true;
                shift.Y = 0;
            });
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
