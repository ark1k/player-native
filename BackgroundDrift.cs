using System.Windows;
using System.Windows.Media;

namespace MusicPlayerNative;

// 動畫背景漂移（照舊版 bgDrift）：成層背景 scale 1.05→1.13、
// translate (0,0)→(-14,10)，26 秒 ease-in-out 來回。
//
// 選項照舊版分開：設定「動畫背景」開關同「背景速度」滑桿係
// 獨立選項，唔受「界面動畫」開關影響——之前原生版將漂移綁埋
// 界面動畫（Motion.Enabled），熄界面動畫背景就跟住唔郁，用戶
// 開住動畫背景都睇唔到郁，唔知個開關係咩意思。
//
// 逐幀由 CompositionTarget.Rendering 直接寫 transform，唔用
// Storyboard：之前兩邊（自訂背景圖片／漸變光暈層）都靠
// Storyboard.Begin 驅動，實機靜止唔郁（同播緊條柱圖示之前
// 一樣病）；逐幀寫值冇 clock／namescope 問題，保證真郁。
// 相位累積而唔係用絕對時間：拉「背景速度」滑桿即時改變
// 相位推進率，唔跳返起點、唔使重砌背景層；重砌背景層
// （改暗度／模糊／換圖）新層接返目前相位，唔會跳。
// 視窗最小化／收埋系統匣嗰陣 Rendering 唔再觸發，相位自然
// 暫停；dt 上限 0.1 秒，遲到幀唔會令背景瞬移。
public static class BackgroundDrift
{
    private sealed class Target
    {
        public required WeakReference<FrameworkElement> Element;
        public required ScaleTransform Scale;
        public required TranslateTransform Move;
        public bool SeenLoaded;
    }

    private static readonly List<Target> Targets = new();
    private static bool _subscribed;
    private static double _phase; // 1 = 100% 速度下行完一程（26 秒）
    private static bool _wasEnabled;
    private static TimeSpan? _lastTime;
    // 欄寬動畫期間暫停相位（UiV19 BeginMainListLayoutThrottle）：
    // 全窗背景層逐幀 transform 重合成，同主清單逐幀重排疊埋
    // 就係收起左右欄 lag 嘅其中一截。暫停 320ms 肉眼唔覺，
    // 相位唔推進、唔跳位，放行後接返原姿勢繼續漂。
    private static int _holdCount;
    public static void Hold() => _holdCount++;
    public static void Release()
    {
        if (_holdCount > 0) _holdCount--;
    }

    // 「動畫背景」開關（預設開，跟設定頁 SettingCheck def 一致）。
    public static bool Enabled => AppSettings.Get("animatedBg") != "0";

    public static void Register(FrameworkElement element,
        ScaleTransform scale, TranslateTransform move)
    {
        Targets.RemoveAll(t =>
            !t.Element.TryGetTarget(out var e)
            || ReferenceEquals(e, element));
        Targets.Add(new Target
        {
            Element = new WeakReference<FrameworkElement>(element),
            Scale = scale,
            Move = move,
        });
        EnsureSubscribed();
        ApplyPose();
    }

    public static void Unregister(FrameworkElement? element)
    {
        if (element == null) return;
        Targets.RemoveAll(t =>
            !t.Element.TryGetTarget(out var e)
            || ReferenceEquals(e, element));
        if (Targets.Count == 0) Unsubscribe();
    }

    // 開關／速度改完即時對齊：速度逐幀讀設定，呢度只需確保
    // 訂閱緊同即刻寫返目前姿勢（熄咗即返未放大姿勢）。
    public static void Refresh()
    {
        if (Targets.Count > 0) EnsureSubscribed();
        ApplyPose();
    }

    private static void EnsureSubscribed()
    {
        if (_subscribed) return;
        _subscribed = true;
        _lastTime = null;
        CompositionTarget.Rendering += OnRendering;
    }

    private static void Unsubscribe()
    {
        if (!_subscribed) return;
        _subscribed = false;
        _lastTime = null;
        CompositionTarget.Rendering -= OnRendering;
    }

    private static void OnRendering(object? sender, EventArgs e)
    {
        var args = (RenderingEventArgs)e;
        double dt = _lastTime.HasValue
            ? (args.RenderingTime - _lastTime.Value).TotalSeconds
            : 0;
        _lastTime = args.RenderingTime;
        if (_holdCount > 0) return; // 相位停喺原地，唔寫 transform
        if (dt < 0) dt = 0;
        if (dt > 0.1) dt = 0.1;
        // 背景速度照舊版：100% = 26 秒一程，300% ≈ 8.7 秒，
        // 25% = 104 秒；同界面動畫速度分開，唔相乘。
        if (Enabled)
            _phase += dt * Motion.AnimatedBackgroundSpeed / 26.0;
        else if (_wasEnabled)
            _phase = 0; // 熄咗重開由起點行，照舊版移除動畫類別
        _wasEnabled = Enabled;
        ApplyPose();
        // 背景層重砌後舊層已拆走（曾載入、而家 IsLoaded=false），
        // 清走唔好繼續寫已拆走嘅元素。啟動嗰陣背景層喺視窗
        // 載入前已註冊，未曾載入嘅唔清，唔好誤殺。
        Targets.RemoveAll(t =>
        {
            if (!t.Element.TryGetTarget(out var el)) return true;
            if (el.IsLoaded) t.SeenLoaded = true;
            return t.SeenLoaded && !el.IsLoaded;
        });
        if (Targets.Count == 0) Unsubscribe();
    }

    private static void ApplyPose()
    {
        if (!Enabled)
        {
            // 熄咗照舊版冇動畫類別：唔放大、唔平移。
            foreach (var t in Targets)
            {
                t.Scale.ScaleX = 1;
                t.Scale.ScaleY = 1;
                t.Move.X = 0;
                t.Move.Y = 0;
            }
            return;
        }
        double cycle = _phase % 2.0;
        double p = cycle <= 1.0 ? cycle : 2.0 - cycle;
        // SineEase EaseInOut 等價曲線。
        double eased = 0.5 - 0.5 * Math.Cos(Math.PI * p);
        double scale = 1.05 + 0.08 * eased;
        double x = -14.0 * eased;
        double y = 10.0 * eased;
        foreach (var t in Targets)
        {
            t.Scale.ScaleX = scale;
            t.Scale.ScaleY = scale;
            t.Move.X = x;
            t.Move.Y = y;
        }
    }
}
