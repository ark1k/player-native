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
// 由 CompositionTarget.Rendering 直接寫 transform，唔用
// Storyboard：之前兩邊（自訂背景圖片／漸變光暈層）都靠
// Storyboard.Begin 驅動，實機靜止唔郁（同播緊條柱圖示之前
// 一樣病）；直接寫值冇 clock／namescope 問題，保證真郁。
// 相位累積而唔係用絕對時間：拉「背景速度」滑桿即時改變
// 相位推進率，唔跳返起點、唔使重砌背景層；重砌背景層
// （改暗度／模糊／換圖）新層接返目前相位，唔會跳。
// 視窗最小化／收埋系統匣嗰陣 Rendering 唔再觸發，相位自然
// 暫停；dt 上限 0.1 秒，遲到幀唔會令背景瞬移。
//
// GPU：背景層係全窗大小（仲要 inset -30 同 scale 到 1.13），
// 上面壓住半透明磨砂面板，逐幀寫 transform 即係每幀成個
// 窗口重新合成——用戶截圖 GPU 10.6% 常駐主要就係呢度。
// 但漂移本身極慢：100% 速度 translate 最快約 0.85px/秒、
// scale 令窗邊最快約 3.9px/秒（1600px 窗計），60fps 每幀
// 郁 0.014／0.065px，遠低過一個像素。所以寫入節流到約
// 20fps（速度 150% 以上約 30fps）：每步 translate ≤0.13px、
// 窗邊 ≤0.39px，柔和漸變／模糊背景肉眼分唔出，合成次數
// 減到三份一。相位照用真實 dt 累積，總速度唔變。
// 熄咗動畫背景就完全退訂，唔再每幀醒嚟寫同一姿勢；
// 收起嘅層（ui_V2／自訂背景時嘅漸變層）唔寫 transform，
// 相位照行，返嚟顯示嗰陣 Register 即刻對齊姿勢唔跳。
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
    private static TimeSpan? _lastTime;
    private static double _pendingDt; // 節流期間累積、未套用嘅秒數
    private static double _appliedScale = double.NaN;
    private static double _appliedX = double.NaN;
    private static double _appliedY = double.NaN;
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
        if (Enabled)
        {
            EnsureSubscribed();
            ApplyPose(force: true);
        }
        else
        {
            // 熄咗唔訂閱：姿勢返未放大，相位歸零（重開由起點
            // 行，照舊版移除動畫類別），唔好每幀醒嚟寫同一值。
            _phase = 0;
            _pendingDt = 0;
            ApplyPose(force: true);
            Unsubscribe();
        }
    }

    public static void Unregister(FrameworkElement? element)
    {
        if (element == null) return;
        Targets.RemoveAll(t =>
            !t.Element.TryGetTarget(out var e)
            || ReferenceEquals(e, element));
        if (Targets.Count == 0) Unsubscribe();
    }

    // 開關／速度改完即時對齊：開住確保訂閱緊同即刻寫返目前
    // 姿勢；熄咗寫返未放大姿勢兼退訂，唔留常駐逐幀回調。
    public static void Refresh()
    {
        if (Enabled)
        {
            if (Targets.Count > 0) EnsureSubscribed();
            ApplyPose(force: true);
        }
        else
        {
            _phase = 0;
            _pendingDt = 0;
            ApplyPose(force: true);
            Unsubscribe();
        }
    }

    private static void EnsureSubscribed()
    {
        if (_subscribed) return;
        _subscribed = true;
        _lastTime = null;
        _pendingDt = 0;
        CompositionTarget.Rendering += OnRendering;
    }

    private static void Unsubscribe()
    {
        if (!_subscribed) return;
        _subscribed = false;
        _lastTime = null;
        _pendingDt = 0;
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
        _pendingDt += dt;
        // 節流：未夠一格唔寫 transform（唔觸發全窗重合成），
        // 相位用累積 dt 一次過推進，漂移總速度同曲線不變。
        // 60Hz 螢幕下 0.045 秒門檻即每 3 幀寫一次（約 20fps），
        // 速度 150% 以上門檻 0.028 即每 2 幀（約 30fps）。
        double speed = Motion.AnimatedBackgroundSpeed;
        double interval = speed > 1.5 ? 0.028 : 0.045;
        if (_pendingDt < interval) return;
        double step = _pendingDt;
        _pendingDt = 0;
        if (!Enabled)
        {
            // 設定喺冇經 Register/Refresh 嘅路徑改咗：對齊一次
            // 就退訂，唔好繼續逐幀回調。
            _phase = 0;
            ApplyPose(force: true);
            Unsubscribe();
            return;
        }
        // 背景速度照舊版：100% = 26 秒一程，300% ≈ 8.7 秒，
        // 25% = 104 秒；同界面動畫速度分開，唔相乘。
        _phase += step * speed / 26.0;
        ApplyPose(force: false);
        // 背景層重砌後舊層已拆走（曾載入、而家 IsLoaded=false），
        // 清走唔好繼續寫已拆走嘅元素。啟動嗰陣背景層喺視窗
        // 載入前已註冊，未曾載入嘅唔清，唔好誤殺。清理跟節流
        // 後嘅寫入幀做，唔使每幀 RemoveAll。
        Targets.RemoveAll(t =>
        {
            if (!t.Element.TryGetTarget(out var el)) return true;
            if (el.IsLoaded) t.SeenLoaded = true;
            return t.SeenLoaded && !el.IsLoaded;
        });
        if (Targets.Count == 0) Unsubscribe();
    }

    private static void ApplyPose(bool force)
    {
        double scale, x, y;
        if (!Enabled)
        {
            // 熄咗照舊版冇動畫類別：唔放大、唔平移。
            scale = 1;
            x = 0;
            y = 0;
        }
        else
        {
            double cycle = _phase % 2.0;
            double p = cycle <= 1.0 ? cycle : 2.0 - cycle;
            // SineEase EaseInOut 等價曲線。
            double eased = 0.5 - 0.5 * Math.Cos(Math.PI * p);
            scale = 1.05 + 0.08 * eased;
            x = -14.0 * eased;
            y = 10.0 * eased;
        }
        // 姿勢冇實際變化（來回兩端附近、熄咗重複對齊）唔寫，
        // 免無謂觸發重合成。force（註冊/開關對齊）照寫，
        // 新層未有姿勢唔可以俾呢度擋住。
        if (!force
            && Math.Abs(scale - _appliedScale) < 0.00001
            && Math.Abs(x - _appliedX) < 0.01
            && Math.Abs(y - _appliedY) < 0.01)
            return;
        _appliedScale = scale;
        _appliedX = x;
        _appliedY = y;
        foreach (var t in Targets)
        {
            // 收起嘅層唔寫：寫 Collapsed 元素嘅 transform 唔會
            // 顯示，但照樣令佢嘅渲染資料失效。force 嗰陣照寫，
            // 保證層一顯示就係啱姿勢、唔閃一幀舊位。
            if (!force
                && t.Element.TryGetTarget(out var el)
                && !el.IsVisible)
                continue;
            t.Scale.ScaleX = scale;
            t.Scale.ScaleY = scale;
            t.Move.X = x;
            t.Move.Y = y;
        }
    }
}
