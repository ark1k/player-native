using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace MusicPlayerNative;

// 介面縮放（uiScale 0.8–1.4）：成個視窗內容 LayoutTransform。
// 舊版淨係 FontSize=14*scale，有寫死 FontSize 嘅位（大部份）
// 同所有控件大細都唔跟，縮放等於冇乜反應。而家 ScaleHost
// （包住 AdornerDecorator+RootGrid）LayoutTransform：版面量度
// 以視窗尺寸/scale 計，底欄/側欄/清單/設定/全螢幕/捲軸/虛擬化
// 全部同一座標系跟住縮，拖動落點（GetPosition 本地座標）同
// adorner 幽靈都唔錯位；唔用 RenderTransform（唔入版面會溢出）。
public partial class MainWindow
{
    private double _uiScaleApplied = 1;

    internal double UiScale => _uiScaleApplied;

    internal void ApplyUiScale()
    {
        double scale = Math.Clamp(
            AppSettings.GetDouble("uiScale", 1.0), 0.8, 1.4);
        _uiScaleApplied = scale;
        ScaleHost.LayoutTransform = Math.Abs(scale - 1) < 0.001
            ? Transform.Identity
            : new ScaleTransform(scale, scale);
        // 最小尺寸跟縮：版面最小闊高維持 900x560，縮大唔會迫到
        // 內容擠埋、縮細可以拉細啲窗。改 MinWidth 嗰陣如果視窗
        // 細過新下限，WPF 會即刻撐大，唔使重開。
        MinWidth = 900 * scale;
        MinHeight = 560 * scale;
        // 標題列拖動區跟縮：CaptionHeight 係未縮座標，唔跟嘅話
        // 縮細嗰陣拖動區會伸落內容度擋撳、縮大就得上面一截拖得。
        // ResizeBorderThickness 保持 6（物理握位，唔跟縮）。
        var chrome = System.Windows.Shell.WindowChrome
            .GetWindowChrome(this);
        if (chrome != null) chrome.CaptionHeight = 40 * scale;
        // 字體唔再另外乘 scale（LayoutTransform 已縮埋），
        // 唔係會雙重縮放。
        FontSize = 14;
        // 材質模式內容 Clip 半徑係本地座標除 scale，縮放即時
        // 重套四角，唔等去抖嗰次外觀套用。
        ApplyWindowCorners();
    }

    // 靜態封面（左下底欄／右欄／全螢幕三頁）圓角剪裁主動重剪：
    // 唔淨靠 Loaded 一次，開全螢幕、切分頁、切 UI 版本、啟動
    // 完成都叫一次，確保四角真圓（全螢幕 12／歌詞・佇列頁 10／
    // 左下 8，XP 左下 3 跟 NowCoverBorder 當時半徑）。
    internal void RefreshStaticCoverClips()
    {
        foreach (var img in new[]
                 {
                     NowCoverImage, PanelCoverImage, FsCoverImage,
                     FsLyricsCoverImage, FsQueueCoverImage,
                 })
            RoundedCoverClip.Refresh(img);
    }
}

// beta1.23 後台批次：長捲軸 thumb、封面圓角剪裁。
//
// 捲軸點解短：WPF Track 按 ViewportSize/(Maximum-Minimum+ViewportSize)
// 計 thumb 長度，千首歌可見得十幾首，比例約 1%，thumb 縮到一粒；
// Thumb MinHeight 喺 Track 排版入面唔保證生效（Track 直接俾高度）。
// 舊版自家捲軸最少 56px，用戶話都係短，今次保底拉長到約軌道
// 22%（夾 120–200px），少歌嗰陣本身比例大就跟返比例，唔縮短。
// 做法：唔改 ScrollBar 本身嘅 Maximum/Value（捲動映射不變），
// 只係俾 Track 一個放大咗嘅 ViewportSize，等佢計出長 thumb；
// 拖動時 Track 用返 Minimum/Maximum 映射 Value，行程短咗但
// 對位一致，唔會跳。
public sealed class LongThumbViewportConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType,
        object parameter, CultureInfo culture)
    {
        if (values.Length < 4
            || values[0] is not double maximum
            || values[1] is not double minimum
            || values[2] is not double viewport
            || values[3] is not double trackHeight)
            return DependencyProperty.UnsetValue;
        double range = maximum - minimum;
        if (range <= 0 || trackHeight < 40)
            return viewport;
        // 目標 thumb：軌道 22%，夾 120–200px（舊版 56 太短）。
        double thumbPx = Math.Clamp(trackHeight * 0.22, 120, 200);
        double fraction = Math.Clamp(thumbPx / trackHeight, 0.05, 0.6);
        // fraction = v/(range+v)  =>  v = fraction*range/(1-fraction)
        double needed = fraction * range / (1 - fraction);
        return Math.Max(viewport, needed);
    }

    public object[] ConvertBack(object value, Type[] targetTypes,
        object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

// 封面圓角：WPF Border CornerRadius 只圓自己個底，唔會剪子元素，
// 所以封面 Image 四角照樣方形突出（用戶截圖 pause 圖示嗰張就係）。
// 全域 class handler：Image 載入嗰陣，如果佢直接住喺圓角 Border
// 入面（或者四格拼貼 Grid 住喺圓角 Border 入面），就俾佢一個
// 同半徑嘅圓角矩形 Clip，大細變跟住更新。封面同 hover play
// overlay 用同一半徑，圓邊一致。全螢幕模糊背景唔剪。
public static class RoundedCoverClip
{
    private static bool _registered;
    // 弱引用登記：之前 static HashSet 強留住每個曾經實現過嘅
    // 行 Grid/Image，虛擬化回收咗都唔釋放，捲得越多 RAM 越高。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, object> _hooked = new();

    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        EventManager.RegisterClassHandler(typeof(Image),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnImageLoaded));
    }

    private static void OnImageLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image img) Refresh(img);
    }

    // 切 UI 版本改 CornerRadius 但封面大細唔變嗰陣（右欄封面
    // ui_V1 6／XP 3，248px 唔變），SizeChanged 唔會觸發，clip
    // 半徑會留舊值同 Border 唔一致；改半徑嗰邊要主動叫 Refresh。
    // 大細係 0（收起咗）就淨係掛 SizeChanged，顯示返嗰陣重讀。
    public static void Refresh(Image img)
    {
        if (img.Name == "FsBgImage") return; // 全螢幕模糊背景唔剪
        FrameworkElement? target = null;
        Border? clipBorder = null;
        if (img.Parent is Border direct && direct.Child == img
            && direct.CornerRadius.TopLeft > 0)
        {
            target = img;
            clipBorder = direct;
        }
        else if (img.Parent is Grid grid
                 && grid.Parent is Border outer && outer.Child == grid
                 && outer.CornerRadius.TopLeft > 0)
        {
            // 四格拼貼／封面+placeholder：剪成個 Grid，入面唔逐格圓。
            target = grid;
            clipBorder = outer;
        }
        if (target == null || clipBorder == null) return;
        ApplyClip(target, clipBorder.CornerRadius.TopLeft);
        if (!_hooked.TryGetValue(target, out _))
        {
            _hooked.Add(target, new object());
            // 半徑唔好喺 Loaded 嗰陣寫死：底欄封面切 ui_V1(8)／XP(3)
            // 會改 CornerRadius 又改大細，SizeChanged 嗰陣重讀而家
            // 個半徑先跟得上，唔係 clip 同 Border 圓角唔一致。
            Border border = clipBorder;
            target.SizeChanged += (_, _) =>
                ApplyClip(target, border.CornerRadius.TopLeft);
            // 靜態封面（全螢幕大封面／左下底欄封面）Loaded 嗰陣
            // 可能仲收起緊／未排版，大細 0 剪唔到，之後顯示返
            // 大細冇變就唔觸發 SizeChanged，四角一直方形（用戶
            // 截圖全螢幕同左下封面都係咁）。顯示返嗰陣重剪。
            target.IsVisibleChanged += (_, _) =>
            {
                if (target.IsVisible)
                    ApplyClip(target, border.CornerRadius.TopLeft);
            };
        }
    }

    private static void ApplyClip(FrameworkElement el, double radius)
    {
        double w = el.ActualWidth, h = el.ActualHeight;
        if (w <= 0 || h <= 0) return;
        double r = Math.Min(radius, Math.Min(w, h) / 2);
        el.Clip = new RectangleGeometry(new Rect(0, 0, w, h), r, r);
    }
}
