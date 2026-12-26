using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace MusicPlayerNative;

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
    private static readonly HashSet<FrameworkElement> _hooked = new();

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
        if (sender is not Image img || img.Name == "FsBgImage") return;
        FrameworkElement? target = null;
        double radius = 0;
        if (img.Parent is Border direct && direct.Child == img
            && direct.CornerRadius.TopLeft > 0)
        {
            target = img;
            radius = direct.CornerRadius.TopLeft;
        }
        else if (img.Parent is Grid grid
                 && grid.Parent is Border outer && outer.Child == grid
                 && outer.CornerRadius.TopLeft > 0)
        {
            // 四格拼貼：剪成個 Grid，入面每格唔逐格圓。
            target = grid;
            radius = outer.CornerRadius.TopLeft;
        }
        if (target == null) return;
        ApplyClip(target, radius);
        if (_hooked.Add(target))
        {
            double r = radius;
            target.SizeChanged += (_, _) => ApplyClip(target, r);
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
