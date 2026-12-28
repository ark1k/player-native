using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace MusicPlayerNative;

// 界面動畫統一入口：animations 開關 + animSpeed 倍率（0.5–2.0）。
// 所有界面動畫（code 逐幀/DoubleAnimation 同 XAML Storyboard）
// 都經呢度計時長，唔好再喺各處自己讀 AppSettings 又漏咗邊處。
// 頻譜同 ui_V2 視覺效果係內容（跟音樂郁），唔屬界面動畫，
// 唔經呢度，熄界面動畫唔影響佢哋。
public static class Motion
{
    public static bool Enabled => AppSettings.Get("animations") != "0";

    public static double Speed =>
        Math.Clamp(AppSettings.GetDouble("animSpeed", 1.0), 0.5, 2.0);

    // 背景速度專屬值（外觀設定滑桿，0.25–3.0，預設 1.0）。
    // 照舊版：背景速度同界面動畫速度分開，唔相乘——舊版
    // animationDuration = 26 * 100 / bgSpeedPct，animSpeed
    // 唔影響背景。實際漂移速度就係呢個值本身。
    public static double AnimatedBackgroundSpeed =>
        Math.Clamp(AppSettings.GetDouble("animatedBgSpeed", 1.0), 0.25, 3.0);

    // 實際時長：熄咗 = 0（即時完成），開住 = 原時長 / 倍率。
    public static double DurationMs(double baseMs)
        => Enabled ? baseMs / Speed : 0;

    public static TimeSpan Duration(double baseMs)
        => TimeSpan.FromMilliseconds(DurationMs(baseMs));

    // 模板 Trigger 嘅 XAML Storyboard 唔可以綁 DynamicResource
    // SpeedRatio：模板封存要凍結 Storyboard，綁咗凍結唔到，
    // 成個程式開唔到（beta1.25/1.26 crash）。嗰啲 hover/按壓/
    // 捲軸動畫固定原速，開關/倍率只影響 code 動畫同下拉淡入。

    // 設定改完即時更新下拉彈出淡入，唔使重開。
    public static void ApplyToResources()
    {
        if (Application.Current == null) return;
        Application.Current.Resources["MotionPopupAnimation"] =
            Enabled ? PopupAnimation.Fade : PopupAnimation.None;
    }

    // 統一 DoubleAnimation：熄咗即刻寫終值（先清走進行中動畫，
    // 免舊動畫之後又覆寫返）；開住用計好嘅時長。
    // from 為 null 即由目前值開始（唔跳）。
    public static void AnimateDouble(DependencyObject target,
        DependencyProperty property, double? from, double to,
        double baseMs, IEasingFunction? easing = null,
        Action? completed = null)
    {
        if (!Enabled || baseMs <= 0)
        {
            BeginAnimation(target, property, null);
            target.SetValue(property, to);
            completed?.Invoke();
            return;
        }
        var anim = from.HasValue
            ? new DoubleAnimation(from.Value, to, Duration(baseMs))
            : new DoubleAnimation(to, Duration(baseMs));
        if (easing != null) anim.EasingFunction = easing;
        if (completed != null)
            anim.Completed += (_, _) => completed();
        BeginAnimation(target, property, anim);
    }

    private static void BeginAnimation(DependencyObject target,
        DependencyProperty property, AnimationTimeline? anim)
    {
        if (target is UIElement el) el.BeginAnimation(property, anim);
        else if (target is Animatable a) a.BeginAnimation(property, anim);
    }

    // ---------- 圖示互動 motion ----------
    // 全部 transform/opacity，唔觸發排版；熄界面動畫即時去終值。
    // 掣本身 hover/按壓縮放喺 App.xaml 模板，呢度係掣入面圖示
    // 嘅狀態 feedback，兩層唔打架。

    private static ScaleTransform? EnsureScale(FrameworkElement el)
    {
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        if (el.RenderTransform is ScaleTransform st) return st;
        if (el.RenderTransform != null
            && el.RenderTransform != Transform.Identity) return null;
        st = new ScaleTransform(1, 1);
        el.RenderTransform = st;
        return st;
    }

    // 狀態切換彈一下：心形讚好、隨機/循環開關嗰類。
    // peak 唔好大過 1.3，唔係好似玩具；回程帶少少過衝收穩。
    public static void Pop(FrameworkElement el, double peak = 1.18,
        double baseMs = 280)
    {
        var st = EnsureScale(el);
        if (st == null) return;
        if (!Enabled)
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = 1; st.ScaleY = 1;
            return;
        }
        double ms = DurationMs(baseMs);
        DoubleAnimationUsingKeyFrames Make()
        {
            var a = new DoubleAnimationUsingKeyFrames();
            a.KeyFrames.Add(new LinearDoubleKeyFrame(1,
                KeyTime.FromTimeSpan(TimeSpan.Zero)));
            a.KeyFrames.Add(new EasingDoubleKeyFrame(peak,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms * 0.38)),
                new CubicEase { EasingMode = EasingMode.EaseOut }));
            a.KeyFrames.Add(new EasingDoubleKeyFrame(1,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)),
                new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut }));
            return a;
        }
        st.BeginAnimation(ScaleTransform.ScaleXProperty, Make());
        st.BeginAnimation(ScaleTransform.ScaleYProperty, Make());
    }

    // ---------- 播放掣 shape morph ----------
    // 照 motion graphic 嗰種形狀變形：唔係播放/暫停兩張圖
    // 交叉淡化，係同一條 path 嘅頂點逐格行去另一形狀。
    // 三角形沿垂直線拆成左右兩個四邊形（同色填滿，接縫
    // 睇唔到），左半變左暫停柱、右半個尖收埋再展開成右柱，
    // 中間條空隙喺變形途中自然開出嚟；反方向就兩柱合返
    // 做三角形。座標係 20×20 畫布，Path 闊唔同就用
    // Geometry.Transform 等比縮放，唔靠 Stretch（bounds
    // 逐格變，Stretch 會令成個圖示跟住脹縮跳位）。
    private static readonly Point[][] PlayShape =
    {
        new[]
        {
            new Point(6, 3.8), new Point(10.8, 6.5),
            new Point(10.8, 13.5), new Point(6, 16.2),
        },
        new[]
        {
            new Point(10.8, 6.5), new Point(17, 10),
            new Point(10.8, 13.5), new Point(10.8, 10),
        },
    };

    private static readonly Point[][] PauseShape =
    {
        new[]
        {
            new Point(4.6, 4), new Point(8.1, 4),
            new Point(8.1, 16), new Point(4.6, 16),
        },
        new[]
        {
            new Point(11.9, 4), new Point(15.4, 4),
            new Point(15.4, 16), new Point(11.9, 16),
        },
    };

    private sealed class PlayMorphState
    {
        public double Progress; // 0 = 播放三角，1 = 暫停兩柱
        public bool Initialized;
        public int Gen;
        public EventHandler? Handler;
        public PathFigure[] Figures = Array.Empty<PathFigure>();
        public PolyLineSegment[] Segments = Array.Empty<PolyLineSegment>();
    }

    private static readonly ConditionalWeakTable<Path, PlayMorphState>
        _playMorph = new();

    private static PlayMorphState EnsurePlayMorph(Path icon)
    {
        if (_playMorph.TryGetValue(icon, out var state)) return state;
        state = new PlayMorphState();
        var geometry = new PathGeometry { FillRule = FillRule.Nonzero };
        state.Figures = new PathFigure[2];
        state.Segments = new PolyLineSegment[2];
        for (int i = 0; i < 2; i++)
        {
            var segment = new PolyLineSegment(
                new PointCollection(PlayShape[i].Skip(1)), isStroked: false);
            var figure = new PathFigure
            {
                StartPoint = PlayShape[i][0],
                IsClosed = true,
                IsFilled = true,
            };
            figure.Segments.Add(segment);
            geometry.Figures.Add(figure);
            state.Figures[i] = figure;
            state.Segments[i] = segment;
        }
        double size = icon.Width > 0 ? icon.Width : 20;
        if (Math.Abs(size - 20) > 0.01)
            geometry.Transform = new ScaleTransform(size / 20, size / 20);
        icon.Data = geometry;
        _playMorph.Add(icon, state);
        return state;
    }

    private static void SetPlayMorph(Path icon, PlayMorphState state,
        double progress, double scale = 1)
    {
        state.Progress = progress;
        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                var a = PlayShape[i][j];
                var b = PauseShape[i][j];
                var p = new Point(
                    a.X + (b.X - a.X) * progress,
                    a.Y + (b.Y - a.Y) * progress);
                if (j == 0) state.Figures[i].StartPoint = p;
                else state.Segments[i].Points[j - 1] = p;
            }
        }
        var st = EnsureScale(icon);
        if (st != null)
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = scale;
            st.ScaleY = scale;
        }
    }

    // playing = 變暫停柱，唔 playing = 變返播放三角。
    // immediate（第一次同步/熄界面動畫）直接定形狀唔郁。
    // 快速來回撳由目前形狀接住行，唔跳返起點；世代守衛
    // 令舊逐幀回呼唔會覆寫新一次。
    public static void MorphPlayPause(Path icon, bool playing,
        bool immediate = false)
    {
        var state = EnsurePlayMorph(icon);
        double target = playing ? 1 : 0;
        int gen = ++state.Gen;
        if (state.Handler != null)
        {
            CompositionTarget.Rendering -= state.Handler;
            state.Handler = null;
        }
        if (immediate || !state.Initialized || !Enabled)
        {
            state.Initialized = true;
            SetPlayMorph(icon, state, target);
            return;
        }
        state.Initialized = true;
        double from = state.Progress;
        double distance = Math.Abs(target - from);
        if (distance < 0.001)
        {
            SetPlayMorph(icon, state, target);
            return;
        }
        // 全程約 340ms（跟界面動畫速度），行得少就短啲，
        // 唔好快速來回嗰陣每下都拖足全程。
        double durationMs = Math.Max(90,
            DurationMs(340) * distance);
        TimeSpan? start = null;
        EventHandler? handler = null;
        handler = (_, e) =>
        {
            if (state.Gen != gen) return;
            var now = ((RenderingEventArgs)e).RenderingTime;
            start ??= now;
            double t = Math.Clamp(
                (now - start.Value).TotalMilliseconds / durationMs, 0, 1);
            // smootherstep 入出都慢，中段加少少推進同放大，
            // 有 shape morph 嗰種「彈住變」嘅感覺但唔過火。
            double ease = t * t * t * (t * (t * 6 - 15) + 10);
            double bump = Math.Sin(t * Math.PI);
            double progress = from + (target - from)
                * Math.Clamp(ease + 0.05 * bump, 0, 1);
            if (t >= 1)
            {
                CompositionTarget.Rendering -= handler;
                if (state.Handler == handler) state.Handler = null;
                SetPlayMorph(icon, state, target);
                return;
            }
            SetPlayMorph(icon, state, progress, 1 + 0.05 * bump);
        };
        state.Handler = handler;
        CompositionTarget.Rendering += handler;
    }

    // ---------- 靜音圖示 shape morph ----------
    // 同播放掣一樣唔交叉淡化：右邊兩條聲波弧線逐格拉直
    // 交叉成交叉（靜音），反方向交叉彎返做聲波。弧線同
    // 交叉各取樣 9 點逐點插值，內弧變左上→右下嗰劃、
    // 外弧變右上→左下嗰劃，兩劃中點喺變形途中匯去交叉
    // 中心。座標係圖示本身 24×24 畫布（Viewbox 縮放，
    // 唔使好似播放掣咁自己縮）。喇叭身唔郁，成個圖示
    // 跟播放掣一樣中段輕放大少少。
    private const int MuteMorphPoints = 9;

    private static Point[] SampleArc(double cx, double cy, double r,
        double fromDeg, double toDeg)
    {
        var pts = new Point[MuteMorphPoints];
        for (int i = 0; i < MuteMorphPoints; i++)
        {
            double rad = (fromDeg + (toDeg - fromDeg)
                * i / (MuteMorphPoints - 1)) * Math.PI / 180;
            pts[i] = new Point(cx + r * Math.Cos(rad),
                cy + r * Math.Sin(rad));
        }
        return pts;
    }

    private static Point[] SampleLine(Point a, Point b)
    {
        var pts = new Point[MuteMorphPoints];
        for (int i = 0; i < MuteMorphPoints; i++)
            pts[i] = new Point(
                a.X + (b.X - a.X) * i / (MuteMorphPoints - 1),
                a.Y + (b.Y - a.Y) * i / (MuteMorphPoints - 1));
        return pts;
    }

    // 聲波：內弧 (15.5,8.5)→(15.5,15.5) r5、外弧
    // (18.5,5.5)→(18.5,18.5) r9.4，同舊靜態圖示一致。
    private static readonly Point[][] MuteWaveShape =
    {
        SampleArc(11.93, 12, 5, -44.4, 44.4),
        SampleArc(11.71, 12, 9.4, -43.8, 43.8),
    };

    // 交叉：(16,9)→(22,15) 同 (22,9)→(16,15)，同舊一致。
    private static readonly Point[][] MuteCrossShape =
    {
        SampleLine(new Point(16, 9), new Point(22, 15)),
        SampleLine(new Point(22, 9), new Point(16, 15)),
    };

    private sealed class MuteMorphState
    {
        public double Progress; // 0 = 聲波，1 = 交叉
        public bool Initialized;
        public int Gen;
        public EventHandler? Handler;
        public PathFigure[] Figures = Array.Empty<PathFigure>();
        public PolyLineSegment[] Segments = Array.Empty<PolyLineSegment>();
    }

    private static readonly ConditionalWeakTable<Path, MuteMorphState>
        _muteMorph = new();

    private static MuteMorphState EnsureMuteMorph(Path icon)
    {
        if (_muteMorph.TryGetValue(icon, out var state)) return state;
        state = new MuteMorphState();
        var geometry = new PathGeometry();
        state.Figures = new PathFigure[2];
        state.Segments = new PolyLineSegment[2];
        for (int i = 0; i < 2; i++)
        {
            var segment = new PolyLineSegment(
                new PointCollection(MuteWaveShape[i].Skip(1)),
                isStroked: true);
            var figure = new PathFigure
            {
                StartPoint = MuteWaveShape[i][0],
                IsClosed = false,
                IsFilled = false,
            };
            figure.Segments.Add(segment);
            geometry.Figures.Add(figure);
            state.Figures[i] = figure;
            state.Segments[i] = segment;
        }
        icon.Data = geometry;
        _muteMorph.Add(icon, state);
        return state;
    }

    private static void SetMuteMorph(Path icon, FrameworkElement whole,
        MuteMorphState state, double progress, double scale = 1)
    {
        state.Progress = progress;
        for (int i = 0; i < 2; i++)
        {
            for (int j = 0; j < MuteMorphPoints; j++)
            {
                var a = MuteWaveShape[i][j];
                var b = MuteCrossShape[i][j];
                var p = new Point(
                    a.X + (b.X - a.X) * progress,
                    a.Y + (b.Y - a.Y) * progress);
                if (j == 0) state.Figures[i].StartPoint = p;
                else state.Segments[i].Points[j - 1] = p;
            }
        }
        var st = EnsureScale(whole);
        if (st != null)
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = scale;
            st.ScaleY = scale;
        }
    }

    // muted = 變交叉，唔 muted = 變返聲波。immediate（第一次
    // 同步/熄界面動畫）直接定形狀；快速來回由目前形狀接住
    // 行，世代守衛令舊逐幀回呼唔覆寫新一次。
    public static void MorphMute(Path icon, FrameworkElement whole,
        bool muted, bool immediate = false)
    {
        var state = EnsureMuteMorph(icon);
        double target = muted ? 1 : 0;
        int gen = ++state.Gen;
        if (state.Handler != null)
        {
            CompositionTarget.Rendering -= state.Handler;
            state.Handler = null;
        }
        if (immediate || !state.Initialized || !Enabled)
        {
            state.Initialized = true;
            SetMuteMorph(icon, whole, state, target);
            return;
        }
        state.Initialized = true;
        double from = state.Progress;
        double distance = Math.Abs(target - from);
        if (distance < 0.001)
        {
            SetMuteMorph(icon, whole, state, target);
            return;
        }
        double durationMs = Math.Max(90,
            DurationMs(320) * distance);
        TimeSpan? start = null;
        EventHandler? handler = null;
        handler = (_, e) =>
        {
            if (state.Gen != gen) return;
            var now = ((RenderingEventArgs)e).RenderingTime;
            start ??= now;
            double t = Math.Clamp(
                (now - start.Value).TotalMilliseconds / durationMs, 0, 1);
            double ease = t * t * t * (t * (t * 6 - 15) + 10);
            double bump = Math.Sin(t * Math.PI);
            double progress = from + (target - from)
                * Math.Clamp(ease + 0.05 * bump, 0, 1);
            if (t >= 1)
            {
                CompositionTarget.Rendering -= handler;
                if (state.Handler == handler) state.Handler = null;
                SetMuteMorph(icon, whole, state, target);
                return;
            }
            SetMuteMorph(icon, whole, state, progress,
                1 + 0.05 * bump);
        };
        state.Handler = handler;
        CompositionTarget.Rendering += handler;
    }

    // 純淡入（迷你窗切歌文字/封面嗰類細元素）。
    public static void FadeIn(FrameworkElement el, double baseMs = 240,
        double fromOpacity = 0.25)
    {
        if (!Enabled)
        {
            el.BeginAnimation(UIElement.OpacityProperty, null);
            el.Opacity = 1;
            return;
        }
        AnimateDouble(el, UIElement.OpacityProperty, fromOpacity, 1,
            baseMs, new CubicEase { EasingMode = EasingMode.EaseOut });
    }

    // 逐幀 lerp 因子跟速度調整（拖動幽靈/插入線跟隨嗰類）：
    // 速度加倍即每幀行多啲，唔係淨係改總時長數字。
    public static double FrameLerp(double baseFactor)
        => Enabled
            ? 1 - Math.Pow(1 - Math.Clamp(baseFactor, 0, 1), Speed)
            : 1;
}
