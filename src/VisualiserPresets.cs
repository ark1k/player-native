using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MusicPlayerNative;

// 視覺效果 preset（自己寫，XP / MilkDrop 時代感版）。
//
// 上一版問題：10 款全部都係「回饋扭曲＋HSV 全彩虹循環＋
// 粗發光線」，參數唔同但睇落同一家族，好重複、好現代。
// 經典 Winamp MilkDrop / AVS（2001 年前後）嗰種樣，靠嘅
// 唔係多色，而係以下幾樣，今版逐樣做返：
//   1. 每款 preset 固定雙色至三色色盤（深藍配青、綠色
//      示波器、紫紅、琥珀……），唔再全彩虹快速循環；
//      顏色沿波形喺色盤入面漸變，黑底襯幼亮線。
//   2. 幼線波形（1px 級＋白色芯），唔係粗光暈團；
//      經典款仲有示波器橫線、頻譜柱、星芒、方框隧道、
//      點陣呢啲一眼分得出嘅形狀，唔係款款都係環。
//   3. 長殘影（decay 高）但入光少，拖尾慢慢淡，唔爆白。
//   4. 色階量化（posterize）：殘影顏色一級級咁跌，
//      有當年 16-bit 色深嘅 banding 感；再加隔行掃描線
//      壓暗同邊緣暗角，扮 CRT / 低解像度放大嘅糊感。
//   5. 每款郁法唔同家族：隧道向外、向內吸、漩渦、
//      橫向拉伸、火焰上升、漣漪、魚眼、格仔扭曲、
//      萬花筒、漂移——唔再係同一條公式改數字。
//
// 原理照舊係回饋扭曲（上一幀扭曲衰減再疊新波形），
// code 同參數全部自己寫，冇用第三方 preset 檔或原始碼。
// 內部解像度 512×288 軟件渲染放大，Parallel.For 分行。
// 音訊來源 AudioTap 32 頻帶（冇原始 PCM），波形係頻帶
// 插值，唔係真波形——老實講明。
public partial class MainWindow
{
    // WarpMode 郁法家族：0 隧道向外、1 向內吸、2 漩渦、
    // 3 橫向拉伸、4 上升（火焰／柱影向上拖）、5 漣漪、
    // 6 魚眼脈衝、7 格仔扭曲、8 萬花筒、9 慢漂移。
    // WaveStyle 形狀：0 波形環、1 示波器橫線、2 螺旋點線、
    // 3 頻譜柱、4 星芒射線、5 同心方框、6 利薩如、
    // 7 雙波浪、8 點陣、9 垂簾直線、10 同心圓環。
    // Mirror：0 無、1 左右、2 四象限、3 對角摺疊。
    // Palette：固定色盤編號（見 VisPalettes），唔循環彩虹。
    private readonly record struct VisPreset(
        string Name, double Zoom, double Rotate, double Swirl,
        double Wave, double Decay, int Mirror, int WaveStyle,
        int WarpMode, int Palette, int ShapeSides,
        double DriftX, double DriftY, double Bright);

    // 12 款，每款郁法＋形狀＋色盤組合都唔同，唔重複家族。
    private static readonly VisPreset[] VisPresets =
    {
        // 深藍隧道：向外 zoom＋波形環，藍→青→白
        new("深藍隧道", 1.016,  0.004, 0.15, 0.004, 0.962, 0, 0, 0, 0, 0, 0.00, 0.00, 1.25),
        // 綠色示波器：AVS superscope 式橫線，純綠，幾乎唔扭
        new("綠色示波器", 1.002, 0.000, 0.00, 0.010, 0.955, 0, 1, 7, 1, 0, 0.00, 0.00, 1.25),
        // 紫紅漩渦：強 swirl＋螺旋，紫→洋紅→粉
        new("紫紅漩渦", 1.008,  0.014, 0.95, 0.006, 0.958, 0, 2, 2, 2, 0, 0.00, 0.00, 1.25),
        // 琥珀熔岩：向內吸＋利薩如，暗紅→橙→黃
        new("琥珀熔岩", 0.991, -0.006, 0.30, 0.018, 0.964, 0, 6, 1, 3, 0, 0.03, 0.02, 1.00),
        // 銀河星芒：慢漂移＋射線點，靛藍→銀白
        new("銀河星芒", 1.004,  0.003, 0.10, 0.006, 0.966, 0, 4, 9, 4, 0, 0.05, 0.03, 0.95),
        // 萬花筒：對角摺疊＋六角形，墨綠→金
        new("萬花筒",   1.009,  0.007, 0.20, 0.005, 0.960, 3, 0, 8, 5, 6, 0.00, 0.00, 0.95),
        // 頻譜柱：經典 analyzer，柱影向上拖，藍→綠→黃→紅
        new("頻譜柱",   1.000,  0.000, 0.00, 0.000, 0.950, 0, 3, 4, 6, 0, 0.00, 0.00, 1.10),
        // 方框隧道：同心方框向外，粉紅配青（Winamp 味）
        new("方框隧道", 1.018,  0.002, 0.00, 0.000, 0.958, 0, 5, 0, 7, 0, 0.00, 0.00, 1.00),
        // 深海漣漪：徑向波紋＋雙波浪，深藍→湖水綠
        new("深海漣漪", 1.005, -0.003, 0.12, 0.030, 0.963, 1, 7, 5, 8, 0, 0.00, 0.02, 1.25),
        // 火焰上升：成幅圖向上流＋示波器線，紅→橙→淡黃
        new("火焰上升", 1.003,  0.000, 0.05, 0.022, 0.956, 0, 1, 4, 3, 0, 0.00, 0.00, 1.25),
        // 極光垂簾：橫向拉伸＋垂線，綠→紫
        new("極光垂簾", 1.006,  0.001, 0.06, 0.016, 0.965, 1, 9, 3, 9, 0, 0.00, 0.00, 0.90),
        // 銀白線圈：近乎黑白＋同心圓，慢轉，魚眼呼吸
        new("銀白線圈", 1.007,  0.005, 0.08, 0.004, 0.961, 0, 10, 6, 10, 0, 0.00, 0.00, 0.90),
    };

    // 固定色盤：每款三個色 stop，沿波形位置 t 漸變。
    // 刻意壓暗第一 stop，黑底上面線先夠出、殘影唔灰。
    private static readonly (int R, int G, int B)[][] VisPalettes =
    {
        new[] { (0, 24, 110), (0, 130, 255), (150, 235, 255) },   // 0 深藍→青
        new[] { (0, 70, 18), (30, 230, 70), (205, 255, 205) },    // 1 示波器綠
        new[] { (60, 0, 110), (215, 0, 190), (255, 170, 235) },   // 2 紫→洋紅
        new[] { (110, 12, 0), (255, 105, 0), (255, 225, 130) },   // 3 琥珀熔岩
        new[] { (18, 20, 90), (110, 150, 255), (240, 245, 255) }, // 4 銀河
        new[] { (0, 80, 70), (0, 205, 165), (255, 205, 80) },     // 5 墨綠→金
        new[] { (0, 90, 255), (30, 230, 60), (255, 60, 30) },     // 6 analyzer
        new[] { (255, 45, 150), (150, 60, 255), (0, 225, 255) },  // 7 粉紅配青
        new[] { (0, 30, 95), (0, 140, 190), (90, 255, 205) },     // 8 深海
        new[] { (0, 90, 40), (70, 255, 150), (185, 110, 255) },   // 9 極光
        new[] { (70, 80, 95), (175, 190, 205), (255, 255, 255) }, // 10 銀白
    };

    private const int VisW = 512;
    private const int VisH = 288;
    // 緩衝 lazy 分配：兩塊 512×288×4 共約 1.1MB，之前
    // MainWindow 一建構就分配，ui_V1 永遠用唔到都食住。
    // 首次畫先分配，效果頁收起即釋放（ReleaseVisualiserBuffers）。
    private byte[]? _visFront;
    private byte[]? _visBack;
    private WriteableBitmap? _visBitmap;
    private Image? _visImage;
    // 目前生效參數逐幀向目標 preset 滑過去，轉 preset 唔跳變
    private double[]? _visCur;
    private double _visPulse;
    private double _visBassAvg;
    private DateTime _visLastBeat = DateTime.MinValue;

    // 效果頁收起/切返 ui_V1：釋放緩衝同 bitmap（約 1.7MB），
    // 唔好成個 session 留住。開返嗰陣 Draw 會重新分配，
    // 畫面由黑開始同首次開一樣。
    private void ReleaseVisualiserBuffers()
    {
        _visFront = null;
        _visBack = null;
        _visBitmap = null;
        _visImage = null;
        VisualiserCanvas.Children.Clear();
    }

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
            // 放大柔邊似舊機低解像度全螢幕嘅糊感，唔用銳利縮放
            RenderOptions.SetBitmapScalingMode(_visImage,
                BitmapScalingMode.Linear);
            VisualiserCanvas.Children.Clear();
            VisualiserCanvas.Children.Add(_visImage);
            _visFront = new byte[VisW * VisH * 4];
            _visBack = new byte[VisW * VisH * 4];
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
            target.Decay, target.DriftX, target.DriftY, target.Bright,
        };
        if (_visCur == null) _visCur = (double[])want.Clone();
        for (int i = 0; i < want.Length; i++)
            _visCur[i] += (want[i] - _visCur[i]) * 0.045;

        double zoom = _visCur[0] + _visPulse * 0.010;
        double rotate = _visCur[1];
        double swirl = _visCur[2];
        double waveAmt = _visCur[3];
        double decay = _visCur[4];
        double driftX = _visCur[5] * Math.Sin(_visualPhase * 0.35);
        double driftY = _visCur[6] * Math.Cos(_visualPhase * 0.27);
        double bright = _visCur[7];
        int mirror = target.Mirror;
        int warp = target.WarpMode;
        double phase = _visualPhase;
        double pulse = _visPulse;

        byte[] src = _visFront!;
        byte[] dst = _visBack!;
        Parallel.For(0, VisH, y =>
        {
            double py0 = (y - VisH / 2.0) / (VisH / 2.0);
            // 掃描線：隔行壓暗，殘影入面都會留低條紋
            double scan = (y & 1) == 0 ? 1.0 : 0.86;
            for (int x = 0; x < VisW; x++)
            {
                double px = (x - VisW / 2.0) / (VisH / 2.0);
                double py = py0;
                if (mirror == 1) px = Math.Abs(px);
                else if (mirror == 2) { px = Math.Abs(px); py = Math.Abs(py); }
                else if (mirror == 3)
                {
                    px = Math.Abs(px); py = Math.Abs(py);
                    if (py > px) (px, py) = (py, px);
                }
                double r2 = px * px + py * py;
                double r = Math.Sqrt(r2);

                // 每款郁法家族各自嘅取樣座標變換
                double rx, ry;
                switch (warp)
                {
                    case 3: // 橫向拉伸：x 壓縮取樣，圖向左右扯
                        rx = px / (zoom + 0.012);
                        ry = py / zoom
                            + Math.Sin(px * 3.0 + phase) * waveAmt * 0.4;
                        break;
                    case 4: // 上升：取樣點下移，成幅圖向上流
                        rx = px / zoom
                            + Math.Sin(py * 6.0 - phase * 2.2) * waveAmt;
                        ry = py + 0.007 + pulse * 0.003;
                        break;
                    case 5: // 漣漪：徑向正弦波紋向外走
                    {
                        double f = 1.0 / zoom
                            + Math.Sin(r * 13.0 - phase * 3.2) * waveAmt * 0.55;
                        double ang5 = rotate;
                        double c5 = Math.Cos(ang5), s5 = Math.Sin(ang5);
                        rx = (px * c5 - py * s5) * f;
                        ry = (px * s5 + py * c5) * f;
                        break;
                    }
                    case 6: // 魚眼：中心脹縮呼吸，邊緣唔郁
                    {
                        double f = 1.0 / zoom
                            - (0.055 + pulse * 0.05) * Math.Exp(-r2 * 1.8);
                        double c6 = Math.Cos(rotate), s6 = Math.Sin(rotate);
                        rx = (px * c6 - py * s6) * f;
                        ry = (px * s6 + py * c6) * f;
                        break;
                    }
                    case 7: // 格仔扭曲：x/y 互相正弦推，示波器殘影格
                        rx = px / zoom
                            + Math.Sin(py * 7.0 + phase * 1.4) * waveAmt;
                        ry = py / zoom
                            + Math.Cos(px * 7.0 - phase * 1.1) * waveAmt;
                        break;
                    default: // 0 隧道 / 1 向內吸 / 2 漩渦 / 8 萬花筒 / 9 漂移
                    {
                        double ang = rotate
                            + swirl * 0.075 * Math.Exp(-r2 * 1.5);
                        double cos = Math.Cos(ang), sin = Math.Sin(ang);
                        rx = (px * cos - py * sin) / zoom;
                        ry = (px * sin + py * cos) / zoom;
                        rx += Math.Sin(py * 5.0 + phase * 1.7) * waveAmt;
                        ry += Math.Cos(px * 5.0 - phase * 1.3) * waveAmt;
                        break;
                    }
                }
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
                // 邊緣暗角：愈出邊愈暗，隧道感同 CRT 邊都靠佢
                double vig = Math.Clamp(1.06 - r2 * 0.16, 0.55, 1.0);
                double fade = decay * scan * vig;
                for (int c = 0; c < 3; c++)
                {
                    double v = src[i00 + c] * (1 - fx) * (1 - fy)
                        + src[i10 + c] * fx * (1 - fy)
                        + src[i01 + c] * (1 - fx) * fy
                        + src[i11 + c] * fx * fy;
                    double lit = v * fade;
                    // 色階量化：一級級跌，16-bit 色深 banding；
                    // 太暗直接歸零，黑底先夠黑、唔灰矇矇。
                    lit = lit < 5 ? 0 : Math.Floor(lit / 8.0) * 8.0;
                    dst[di + c] = (byte)Math.Min(255, lit);
                }
                dst[di + 3] = 255;
            }
        });
        (_visFront, _visBack) = (_visBack, _visFront);

        DrawVisWaveform(target, bands, level, bass, bright);
        if (target.ShapeSides >= 3)
            DrawVisShape(target, bass, bright);

        _visBitmap!.WritePixels(
            new Int32Rect(0, 0, VisW, VisH), _visFront!, VisW * 4, 0);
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

    // 色盤漸變：t 0→1 行過三個 stop，唔循環、唔跳色。
    private static (byte R, byte G, byte B) PaletteColor(
        int palette, double t)
    {
        var stops = VisPalettes[
            Math.Clamp(palette, 0, VisPalettes.Length - 1)];
        t = Math.Clamp(t, 0, 1);
        int seg = t < 0.5 ? 0 : 1;
        double f = (t - seg * 0.5) * 2.0;
        var a = stops[seg];
        var b = stops[seg + 1];
        return ((byte)(a.R + (b.R - a.R) * f),
                (byte)(a.G + (b.G - a.G) * f),
                (byte)(a.B + (b.B - a.B) * f));
    }

    private void DrawVisWaveform(VisPreset preset, float[] bands,
        double level, double bass, double bright)
    {
        double cx = VisW / 2.0, cy = VisH / 2.0;
        int pal = preset.Palette;
        switch (preset.WaveStyle)
        {
            case 1: // 示波器橫線：一條幼線橫過，頻帶做起伏
            {
                double prevX = 0, prevY = cy;
                for (int i = 0; i <= 200; i++)
                {
                    double t = i / 200.0;
                    double x = t * VisW;
                    double amp = (BandAt(bands, t) - 0.35)
                        * VisH * 0.52
                        + Math.Sin(t * Math.PI * 10
                            - _visualPhase * 3.0) * (4 + level * 16);
                    double y = cy - amp;
                    var (r, g, b) = PaletteColor(pal,
                        0.35 + Math.Abs(amp) / VisH * 0.9);
                    if (i > 0)
                        PlotLine(prevX, prevY, x, y, r, g, b, 1, bright);
                    prevX = x; prevY = y;
                }
                break;
            }
            case 2: // 螺旋：點線相間，唔係實線團
            {
                double prevX = cx, prevY = cy;
                for (int i = 0; i <= 240; i++)
                {
                    double t = i / 240.0;
                    double ang = t * Math.PI * 9 + _visualPhase * 1.2;
                    double dist = t * VisH * (0.42 + bass * 0.14)
                        * (0.72 + BandAt(bands, t) * 0.5);
                    double x = cx + Math.Cos(ang) * dist * 1.55;
                    double y = cy + Math.Sin(ang) * dist;
                    var (r, g, b) = PaletteColor(pal, t);
                    if (i > 0 && (i & 1) == 0)
                        PlotLine(prevX, prevY, x, y, r, g, b, 1, bright);
                    prevX = x; prevY = y;
                }
                break;
            }
            case 3: // 頻譜柱：經典 analyzer，柱色跟高度行色盤
                for (int i = 0; i < 32; i++)
                {
                    double t = i / 31.0;
                    double x = 18 + t * (VisW - 36);
                    double amp = 6 + BandAt(bands, t) * VisH * 0.78;
                    int segs = Math.Max(1, (int)(amp / 9));
                    for (int s = 0; s < segs; s++)
                    {
                        double y = VisH - 14 - s * 9;
                        var (r, g, b) = PaletteColor(pal,
                            s / (double)Math.Max(6, segs));
                        PlotLine(x - 5, y, x + 5, y, r, g, b, 2, bright);
                    }
                }
                break;
            case 4: // 星芒：射線加沿線光點，長度跟頻帶
                for (int i = 0; i < 72; i++)
                {
                    double t = i / 72.0;
                    double ang = t * Math.PI * 2 + _visualPhase * 0.22;
                    double len = VisH * (0.16 + BandAt(bands, t) * 0.34
                        + _visPulse * 0.05);
                    double x1 = cx + Math.Cos(ang) * len * 1.55;
                    double y1 = cy + Math.Sin(ang) * len;
                    var (r, g, b) = PaletteColor(pal,
                        0.3 + BandAt(bands, t) * 0.7);
                    PlotLine(cx + Math.Cos(ang) * VisH * 0.045 * 1.55,
                        cy + Math.Sin(ang) * VisH * 0.045,
                        x1, y1, r, g, b, 1, bright * 0.32);
                    PlotDot(x1, y1, r, g, b, 2, bright);
                }
                break;
            case 5: // 同心方框：逐個框放大旋轉，粉紅青交替
                for (int k = 0; k < 6; k++)
                {
                    double f = (k + (_visualPhase * 0.14 % 1.0)) / 6.0;
                    double half = 14 + f * VisH * 0.52
                        * (0.9 + bass * 0.25);
                    double rot = _visualPhase * 0.10 + k * 0.06;
                    var (r, g, b) = PaletteColor(pal, f);
                    double px0 = 0, py0 = 0;
                    for (int s = 0; s <= 4; s++)
                    {
                        double ang = rot + (s % 4) * Math.PI / 2
                            + Math.PI / 4;
                        double x = cx + Math.Cos(ang) * half * 1.45;
                        double y = cy + Math.Sin(ang) * half;
                        if (s > 0)
                            PlotLine(px0, py0, x, y, r, g, b, 1, bright);
                        px0 = x; py0 = y;
                    }
                }
                break;
            case 6: // 利薩如：幼線，色沿線行色盤
            {
                double prevX = cx, prevY = cy;
                for (int i = 0; i <= 260; i++)
                {
                    double t = i / 260.0 * Math.PI * 2;
                    double amp = 0.55 + BandAt(bands, i / 260.0) * 0.4
                        + _visPulse * 0.10;
                    double x = cx + Math.Sin(t * 3 + _visualPhase * 1.0)
                        * VisW * 0.34 * amp;
                    double y = cy + Math.Sin(t * 4 - _visualPhase * 0.75)
                        * VisH * 0.38 * amp;
                    var (r, g, b) = PaletteColor(pal, i / 260.0);
                    if (i > 0)
                        PlotLine(prevX, prevY, x, y, r, g, b, 1, bright);
                    prevX = x; prevY = y;
                }
                break;
            }
            case 7: // 雙波浪：上下鏡像幼線
                for (int side = -1; side <= 1; side += 2)
                {
                    double prevX = 0, prevY = cy;
                    for (int i = 0; i <= 170; i++)
                    {
                        double t = i / 170.0;
                        double x = t * VisW;
                        double amp = 10 + BandAt(bands, t) * VisH * 0.30;
                        double y = cy + side * amp
                            * Math.Sin(t * Math.PI * 5
                                + _visualPhase * 2.0);
                        var (r, g, b) = PaletteColor(pal, t);
                        if (i > 0)
                            PlotLine(prevX, prevY, x, y, r, g, b, 1, bright);
                        prevX = x; prevY = y;
                    }
                }
                break;
            case 9: // 垂簾：直線垂落，長短跟頻帶同正弦
                for (int i = 0; i < 56; i++)
                {
                    double t = i / 55.0;
                    double x = 10 + t * (VisW - 20);
                    double sway = Math.Sin(t * Math.PI * 6
                        + _visualPhase * 1.6) * 14;
                    double len = VisH * (0.25 + BandAt(bands, t) * 0.55);
                    var (r, g, b) = PaletteColor(pal, t);
                    PlotLine(x, 0, x + sway, len, r, g, b, 1,
                        bright * 0.8);
                    PlotDot(x + sway, len, r, g, b, 2, bright);
                }
                break;
            case 10: // 同心圓環：半徑跟低音呼吸
                for (int k = 0; k < 7; k++)
                {
                    double f = k / 6.0;
                    double rad = VisH * (0.08 + f * 0.40)
                        * (0.92 + bass * 0.18 + _visPulse * 0.06);
                    var (r, g, b) = PaletteColor(pal, 1.0 - f * 0.8);
                    double px0 = 0, py0 = 0;
                    for (int i = 0; i <= 120; i++)
                    {
                        double ang = i / 120.0 * Math.PI * 2
                            + _visualPhase * (0.12 + k * 0.03);
                        double wob = 1.0 + BandAt(bands, i / 120.0)
                            * 0.10 * Math.Sin(ang * 6);
                        double x = cx + Math.Cos(ang) * rad * 1.5 * wob;
                        double y = cy + Math.Sin(ang) * rad * wob;
                        if (i > 0)
                            PlotLine(px0, py0, x, y, r, g, b, 1, bright);
                        px0 = x; py0 = y;
                    }
                }
                break;
            default: // 0 波形環
            {
                double prevX = 0, prevY = 0;
                for (int i = 0; i <= 180; i++)
                {
                    double t = (i % 180) / 180.0;
                    double ang = t * Math.PI * 2 + _visualPhase * 0.30;
                    double dist = VisH * (0.20 + bass * 0.09
                        + BandAt(bands, t) * 0.19 + _visPulse * 0.04);
                    double x = cx + Math.Cos(ang) * dist * 1.5;
                    double y = cy + Math.Sin(ang) * dist;
                    var (r, g, b) = PaletteColor(pal, t);
                    if (i > 0)
                        PlotLine(prevX, prevY, x, y, r, g, b, 1, bright);
                    prevX = x; prevY = y;
                }
                break;
            }
        }
    }

    private void DrawVisShape(VisPreset preset, double bass, double bright)
    {
        double cx = VisW / 2.0, cy = VisH / 2.0;
        int sides = preset.ShapeSides;
        double radius = VisH * (0.14 + bass * 0.11 + _visPulse * 0.09);
        double rot = _visualPhase * 0.45;
        var (r, g, b) = PaletteColor(preset.Palette, 0.92);
        double prevX = 0, prevY = 0;
        for (int i = 0; i <= sides; i++)
        {
            double ang = rot + i % sides / (double)sides * Math.PI * 2;
            double x = cx + Math.Cos(ang) * radius * 1.5;
            double y = cy + Math.Sin(ang) * radius;
            if (i > 0) PlotLine(prevX, prevY, x, y, r, g, b, 1, bright);
            prevX = x; prevY = y;
        }
    }

    // 加色幼線：中心白色芯＋色邊，經典 scope 嗰種亮芯。
    // gain 壓低入光，長殘影都唔爆白。
    private void PlotLine(double x0, double y0, double x1, double y1,
        byte r, byte g, byte b, int radius, double bright)
    {
        double dist = Math.Sqrt((x1 - x0) * (x1 - x0)
            + (y1 - y0) * (y1 - y0));
        int steps = Math.Max(1, (int)(dist * 1.8));
        double gain = 0.55 * bright;
        for (int s = 0; s <= steps; s++)
        {
            double t = s / (double)steps;
            int cx = (int)Math.Round(x0 + (x1 - x0) * t);
            int cy = (int)Math.Round(y0 + (y1 - y0) * t);
            for (int dy = -radius; dy <= radius; dy++)
            {
                int y = cy + dy;
                if (y < 0 || y >= VisH) continue;
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int x = cx + dx;
                    if (x < 0 || x >= VisW) continue;
                    double fall = dx == 0 && dy == 0 ? 1.0
                        : 0.38 / (Math.Abs(dx) + Math.Abs(dy));
                    int i = (y * VisW + x) * 4;
                    double core = dx == 0 && dy == 0 ? 70 * bright : 0;
                    _visFront![i] = (byte)Math.Min(255,
                        _visFront![i] + b * fall * gain + core);
                    _visFront![i + 1] = (byte)Math.Min(255,
                        _visFront![i + 1] + g * fall * gain + core);
                    _visFront![i + 2] = (byte)Math.Min(255,
                        _visFront![i + 2] + r * fall * gain + core);
                }
            }
        }
    }

    private void PlotDot(double x, double y,
        byte r, byte g, byte b, int radius, double bright)
    {
        int cx = (int)Math.Round(x);
        int cy = (int)Math.Round(y);
        for (int dy = -radius; dy <= radius; dy++)
        {
            int yy = cy + dy;
            if (yy < 0 || yy >= VisH) continue;
            for (int dx = -radius; dx <= radius; dx++)
            {
                int xx = cx + dx;
                if (xx < 0 || xx >= VisW) continue;
                double fall = 1.0
                    - Math.Sqrt(dx * dx + dy * dy) / (radius + 0.7);
                if (fall <= 0) continue;
                int i = (yy * VisW + xx) * 4;
                double gain = 0.42 * bright * fall;
                _visFront![i] = (byte)Math.Min(255, _visFront![i] + b * gain);
                _visFront![i + 1] = (byte)Math.Min(255,
                    _visFront![i + 1] + g * gain);
                _visFront![i + 2] = (byte)Math.Min(255,
                    _visFront![i + 2] + r * gain);
            }
        }
    }
}
