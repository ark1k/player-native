using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MusicPlayerNative;

// 視覺效果 preset（自己寫，試手版）。
//
// 做法跟 MilkDrop/Butterchurn 同一原理，但 code 同參數全部
// 自己寫，冇用佢哋嘅 preset 檔或原始碼：
//   1. 回饋扭曲：每一幀唔清畫面，而係將上一幀成幅圖按
//      preset 參數扭曲（放大／縮細、旋轉、漩渦、波浪、
//      鏡像摺疊）再衰減少少，殘影就會拖成隧道／漩渦／
//      萬花筒嗰種流動圖案——呢個就係 Butterchurn 個樣嘅
//      核心，之前逐幀清走重畫圖形點都唔似。
//   2. 疊加新圖：每幀喺扭曲完嘅底圖上面加色畫波形
//      （環／波浪線／螺旋／對稱柱／利薩如）同旋轉多邊形，
//      形狀跟 32 頻帶同低音脈衝變，之後俾回饋拖成殘影。
//   3. 顏色 HSV 隨時間循環，低音 onset 觸發脈衝（放大
//      踢一腳＋形狀彈大），扮 beat 反應。
//
// 內部解像度固定 512×288 軟件渲染再放大顯示：每幀約
// 14.7 萬像素雙線性取樣，Parallel.For 分行，30fps 下
// CPU 佔用低；放大嗰陣嘅柔邊反而似舊視覺效果嘅糊感。
// 音訊來源維持 AudioTap 32 頻帶（冇原始 PCM），波形係
// 頻帶插值出嚟，唔係真波形——老實講明。
public partial class MainWindow
{
    // Zoom >1：上一幀向外擴（隧道感）；<1：向內縮。
    // Rotate/Swirl：每幀旋轉弧度／漩渦強度。Wave：波浪扭曲。
    // Decay：殘影衰減（愈近 1 拖得愈長）。Mirror：0 無、
    // 1 左右鏡像、2 四象限、3 對角摺疊（萬花筒）。
    // WaveStyle：0 環、1 雙波浪線、2 螺旋、3 對稱柱、4 利薩如。
    private readonly record struct VisPreset(
        string Name, double Zoom, double Rotate, double Swirl,
        double Wave, double Decay, int Mirror, int WaveStyle,
        double HueBase, double HueSpeed, int ShapeSides,
        double DriftX, double DriftY);

    private static readonly VisPreset[] VisPresets =
    {
        new("漩渦隧道", 1.018,  0.010, 0.55, 0.010, 0.933, 0, 0, 0.62, 0.020, 0, 0.00, 0.00),
        new("萬花筒",   1.010,  0.006, 0.20, 0.006, 0.938, 3, 2, 0.85, 0.030, 6, 0.00, 0.00),
        new("星雲波環", 0.994, -0.008, 0.35, 0.020, 0.923, 0, 0, 0.75, 0.015, 0, 0.05, 0.03),
        new("熔岩螺旋", 1.012,  0.016, 0.85, 0.012, 0.928, 0, 2, 0.03, 0.012, 5, 0.00, 0.00),
        new("極光絲帶", 1.004,  0.002, 0.10, 0.045, 0.940, 1, 1, 0.38, 0.018, 0, 0.00, 0.04),
        new("霓虹對稱", 1.014, -0.012, 0.25, 0.008, 0.930, 2, 3, 0.55, 0.040, 4, 0.00, 0.00),
        new("深海呼吸", 0.990,  0.004, 0.45, 0.030, 0.943, 0, 4, 0.58, 0.010, 0, 0.04, 0.05),
        new("火焰輪盤", 1.020,  0.020, 0.65, 0.014, 0.926, 0, 0, 0.08, 0.025, 8, 0.00, 0.00),
        new("冰晶摺疊", 1.008, -0.006, 0.15, 0.010, 0.936, 3, 1, 0.52, 0.020, 6, 0.00, 0.00),
        new("幻彩漣漪", 0.996,  0.008, 0.30, 0.055, 0.938, 1, 4, 0.92, 0.035, 0, 0.03, 0.00),
    };

    private const int VisW = 512;
    private const int VisH = 288;
    private byte[] _visFront = new byte[VisW * VisH * 4];
    private byte[] _visBack = new byte[VisW * VisH * 4];
    private WriteableBitmap? _visBitmap;
    private Image? _visImage;
    // 目前生效參數逐幀向目標 preset 滑過去，轉 preset 唔跳變
    private double[]? _visCur;
    private double _visHue;
    private double _visPulse;
    private double _visBassAvg;
    private DateTime _visLastBeat = DateTime.MinValue;

    private void DrawVisualiserFrame()
    {
        double w = VisualiserCanvas.ActualWidth;
        double h = VisualiserCanvas.ActualHeight;
        if (w < 50 || h < 50) return;

        if (_visImage == null || !VisualiserCanvas.Children.Contains(_visImage))
        {
            _visBitmap = new WriteableBitmap(VisW, VisH, 96, 96,
                PixelFormats.Bgra32, null);
            _visImage = new Image
            {
                Source = _visBitmap,
                Stretch = Stretch.Fill,
            };
            RenderOptions.SetBitmapScalingMode(_visImage,
                BitmapScalingMode.Linear);
            VisualiserCanvas.Children.Clear();
            VisualiserCanvas.Children.Add(_visImage);
            Array.Clear(_visFront);
            Array.Clear(_visBack);
        }
        _visImage.Width = w;
        _visImage.Height = h;

        float[] bands = AudioTap.Bands;
        double level = Math.Clamp(AudioTap.Level * 2.2, 0, 1);
        double bass = Math.Clamp(
            (bands[0] + bands[1] + bands[2] + bands[3]) * 0.9, 0, 1);

        // 低音 onset：快過平均一截兼過冷卻先算一拍
        _visBassAvg = _visBassAvg * 0.96 + bass * 0.04;
        if (bass > _visBassAvg * 1.35 + 0.04
            && (DateTime.Now - _visLastBeat).TotalMilliseconds > 180)
        {
            _visLastBeat = DateTime.Now;
            _visPulse = 1.0;
        }
        _visPulse *= 0.90;

        VisPreset target = VisPresets[
            Math.Clamp(_visualPreset, 0, VisPresets.Length - 1)];
        double[] want =
        {
            target.Zoom, target.Rotate, target.Swirl, target.Wave,
            target.Decay, target.HueSpeed, target.DriftX, target.DriftY,
        };
        if (_visCur == null) _visCur = (double[])want.Clone();
        for (int i = 0; i < want.Length; i++)
            _visCur[i] += (want[i] - _visCur[i]) * 0.045;

        double zoom = _visCur[0] + _visPulse * 0.012;
        double rotate = _visCur[1];
        double swirl = _visCur[2];
        double waveAmt = _visCur[3];
        double decay = _visCur[4];
        _visHue = (_visHue + _visCur[5] * 0.033) % 1.0;
        double driftX = _visCur[6] * Math.Sin(_visualPhase * 0.35);
        double driftY = _visCur[7] * Math.Cos(_visualPhase * 0.27);
        int mirror = target.Mirror;
        double phase = _visualPhase;

        byte[] src = _visFront;
        byte[] dst = _visBack;
        Parallel.For(0, VisH, y =>
        {
            double py0 = (y - VisH / 2.0) / (VisH / 2.0);
            for (int x = 0; x < VisW; x++)
            {
                double px = (x - VisW / 2.0) / (VisH / 2.0);
                double py = py0;
                // 鏡像摺疊（萬花筒）：取樣座標摺返入一格
                if (mirror == 1) px = Math.Abs(px);
                else if (mirror == 2) { px = Math.Abs(px); py = Math.Abs(py); }
                else if (mirror == 3)
                {
                    px = Math.Abs(px); py = Math.Abs(py);
                    if (py > px) (px, py) = (py, px);
                }
                double r2 = px * px + py * py;
                double ang = rotate + swirl * 0.06 * Math.Exp(-r2 * 1.6);
                double cos = Math.Cos(ang), sin = Math.Sin(ang);
                double rx = (px * cos - py * sin) / zoom;
                double ry = (px * sin + py * cos) / zoom;
                rx += Math.Sin(py * 5.0 + phase * 1.7) * waveAmt;
                ry += Math.Cos(px * 5.0 - phase * 1.3) * waveAmt;
                rx += driftX;
                ry += driftY;
                double sx = rx * (VisH / 2.0) + VisW / 2.0;
                double sy = ry * (VisH / 2.0) + VisH / 2.0;
                int di = (y * VisW + x) * 4;
                if (sx < 0 || sx >= VisW - 1 || sy < 0 || sy >= VisH - 1)
                {
                    dst[di] = dst[di + 1] = dst[di + 2] = 0;
                    dst[di + 3] = 255;
                    continue;
                }
                int x0 = (int)sx, y0 = (int)sy;
                double fx = sx - x0, fy = sy - y0;
                int i00 = (y0 * VisW + x0) * 4;
                int i10 = i00 + 4;
                int i01 = i00 + VisW * 4;
                int i11 = i01 + 4;
                for (int c = 0; c < 3; c++)
                {
                    double v = src[i00 + c] * (1 - fx) * (1 - fy)
                        + src[i10 + c] * fx * (1 - fy)
                        + src[i01 + c] * (1 - fx) * fy
                        + src[i11 + c] * fx * fy;
                    // 輕微串色令殘影顏色慢慢流動，唔好死色
                    double cross = src[i00 + (c + 1) % 3] * 0.002;
                    // 柔性壓縮：愈光壓得愈多，殘影疊加唔爆白
                    double lit = v * decay + cross;
                    dst[di + c] = (byte)(255.0
                        * (1.0 - Math.Exp(-lit / 240.0)));
                }
                dst[di + 3] = 255;
            }
        });
        (_visFront, _visBack) = (_visBack, _visFront);

        DrawVisWaveform(target, bands, level, bass);
        if (target.ShapeSides >= 3)
            DrawVisShape(target, bass);

        _visBitmap!.WritePixels(
            new Int32Rect(0, 0, VisW, VisH), _visFront, VisW * 4, 0);
    }

    private double BandAt(float[] bands, double t)
    {
        double pos = Math.Clamp(t, 0, 0.999) * bands.Length;
        int i = (int)pos;
        double f = pos - i;
        double a = bands[i];
        double b = bands[Math.Min(bands.Length - 1, i + 1)];
        return Math.Clamp((a + (b - a) * f) * 2.4, 0, 1);
    }

    private void DrawVisWaveform(VisPreset preset, float[] bands,
        double level, double bass)
    {
        double cx = VisW / 2.0, cy = VisH / 2.0;
        double hue0 = (preset.HueBase + _visHue) % 1.0;
        switch (preset.WaveStyle)
        {
            case 1: // 雙波浪線（上下鏡像）
                for (int side = -1; side <= 1; side += 2)
                {
                    double prevX = 0, prevY = cy;
                    for (int i = 0; i <= 160; i++)
                    {
                        double t = i / 160.0;
                        double x = t * VisW;
                        double amp = 8 + BandAt(bands, t) * VisH * 0.34
                            + level * 14;
                        double y = cy + side * amp
                            * Math.Sin(t * Math.PI * 6 + _visualPhase * 2.4);
                        var (r, g, b) = Hsv(hue0 + t * 0.25, 0.85, 1);
                        if (i > 0) PlotLine(prevX, prevY, x, y, r, g, b, 1.6);
                        prevX = x; prevY = y;
                    }
                }
                break;
            case 2: // 螺旋
            {
                double prevX = cx, prevY = cy;
                for (int i = 0; i <= 220; i++)
                {
                    double t = i / 220.0;
                    double ang = t * Math.PI * 8 + _visualPhase * 1.4;
                    double dist = t * VisH * (0.40 + bass * 0.16)
                        * (0.75 + BandAt(bands, t) * 0.45);
                    double x = cx + Math.Cos(ang) * dist * 1.55;
                    double y = cy + Math.Sin(ang) * dist;
                    var (r, g, b) = Hsv(hue0 + t * 0.35, 0.9, 1);
                    if (i > 0) PlotLine(prevX, prevY, x, y, r, g, b, 1.7);
                    prevX = x; prevY = y;
                }
                break;
            }
            case 3: // 對稱柱（由中心向上下）
                for (int i = 0; i < 48; i++)
                {
                    double t = i / 47.0;
                    double x = 14 + t * (VisW - 28);
                    double amp = 4 + BandAt(bands, t) * VisH * 0.42;
                    var (r, g, b) = Hsv(hue0 + t * 0.3, 0.85, 1);
                    PlotLine(x, cy - amp, x, cy + amp, r, g, b, 2.2);
                }
                break;
            case 4: // 利薩如
            {
                double prevX = cx, prevY = cy;
                for (int i = 0; i <= 240; i++)
                {
                    double t = i / 240.0 * Math.PI * 2;
                    double amp = 0.55 + BandAt(bands, i / 240.0) * 0.4
                        + _visPulse * 0.12;
                    double x = cx + Math.Sin(t * 3 + _visualPhase * 1.1)
                        * VisW * 0.34 * amp;
                    double y = cy + Math.Sin(t * 4 - _visualPhase * 0.8)
                        * VisH * 0.38 * amp;
                    var (r, g, b) = Hsv(hue0 + i / 240.0 * 0.3, 0.85, 1);
                    if (i > 0) PlotLine(prevX, prevY, x, y, r, g, b, 1.6);
                    prevX = x; prevY = y;
                }
                break;
            }
            default: // 0 波形環
            {
                double prevX = 0, prevY = 0;
                for (int i = 0; i <= 160; i++)
                {
                    double t = (i % 160) / 160.0;
                    double ang = t * Math.PI * 2 + _visualPhase * 0.35;
                    double dist = VisH * (0.20 + bass * 0.10
                        + BandAt(bands, t) * 0.20 + _visPulse * 0.05);
                    double x = cx + Math.Cos(ang) * dist * 1.5;
                    double y = cy + Math.Sin(ang) * dist;
                    var (r, g, b) = Hsv(hue0 + t * 0.3, 0.9, 1);
                    if (i > 0) PlotLine(prevX, prevY, x, y, r, g, b, 1.9);
                    prevX = x; prevY = y;
                }
                break;
            }
        }
    }

    private void DrawVisShape(VisPreset preset, double bass)
    {
        double cx = VisW / 2.0, cy = VisH / 2.0;
        int sides = preset.ShapeSides;
        double radius = VisH * (0.13 + bass * 0.12 + _visPulse * 0.10);
        double rot = _visualPhase * 0.55;
        var (r, g, b) = Hsv((preset.HueBase + _visHue + 0.5) % 1.0,
            0.75, 1);
        double prevX = 0, prevY = 0;
        for (int i = 0; i <= sides; i++)
        {
            double ang = rot + i % sides / (double)sides * Math.PI * 2;
            double x = cx + Math.Cos(ang) * radius * 1.5;
            double y = cy + Math.Sin(ang) * radius;
            if (i > 0) PlotLine(prevX, prevY, x, y, r, g, b, 2.4);
            prevX = x; prevY = y;
        }
    }

    // 加色畫線：沿線逐點畫細圓，顏色疊加唔覆蓋，
    // 同底圖殘影混埋先有發光感。
    private void PlotLine(double x0, double y0, double x1, double y1,
        byte r, byte g, byte b, double radius)
    {
        double dist = Math.Sqrt((x1 - x0) * (x1 - x0)
            + (y1 - y0) * (y1 - y0));
        int steps = Math.Max(1, (int)(dist * 1.6));
        int rad = Math.Max(1, (int)Math.Round(radius));
        for (int s = 0; s <= steps; s++)
        {
            double t = s / (double)steps;
            int cx = (int)Math.Round(x0 + (x1 - x0) * t);
            int cy = (int)Math.Round(y0 + (y1 - y0) * t);
            for (int dy = -rad; dy <= rad; dy++)
            {
                int y = cy + dy;
                if (y < 0 || y >= VisH) continue;
                for (int dx = -rad; dx <= rad; dx++)
                {
                    int x = cx + dx;
                    if (x < 0 || x >= VisW) continue;
                    double fall = 1.0 - Math.Sqrt(dx * dx + dy * dy)
                        / (rad + 0.6);
                    if (fall <= 0) continue;
                    int i = (y * VisW + x) * 4;
                    _visFront[i] = (byte)Math.Min(255,
                        _visFront[i] + b * fall * 0.16);
                    _visFront[i + 1] = (byte)Math.Min(255,
                        _visFront[i + 1] + g * fall * 0.16);
                    _visFront[i + 2] = (byte)Math.Min(255,
                        _visFront[i + 2] + r * fall * 0.16);
                }
            }
        }
    }

    private static (byte R, byte G, byte B) Hsv(double h, double s,
        double v)
    {
        h = ((h % 1.0) + 1.0) % 1.0;
        double c = v * s;
        double x = c * (1 - Math.Abs(h * 6 % 2 - 1));
        double m = v - c;
        (double r, double g, double b) = (h * 6) switch
        {
            < 1 => (c, x, 0.0),
            < 2 => (x, c, 0.0),
            < 3 => (0.0, c, x),
            < 4 => (0.0, x, c),
            < 5 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return ((byte)((r + m) * 255), (byte)((g + m) * 255),
            (byte)((b + m) * 255));
    }
}
