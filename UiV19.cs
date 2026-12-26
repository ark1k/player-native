using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace MusicPlayerNative;

// beta1.19：motion 順滑化 + 側欄四格封面拼貼。
// Motion 根源（用戶：好唔 smooth 好樣衰）：
// 1. 進度條跟 100ms timer 更新 = 10fps 跳格；改 33ms（重工作節流）。
// 2. 動畫用 CubicEase EaseOut 同舊版 cubic-bezier(.32,.72,.24,1)
//    手感唔同，又由硬編碼 From 值開始，中斷/重觸發即跳。
//    改用舊版曲線 KeySpline，From 用目前值。
// 3. 側欄/右面板寬度一次過改，主區即刻跳位；改寬度補間
//    （CompositionTarget.Rendering 逐幀，280ms 舊版曲線）。
// 4. 歌詞置中先 ScrollIntoView 即跳再動畫，兩張清單共用一個
//    timer 互相取消；改逐清單動畫、唔預跳。
// 5. 滾輪原生一格跳三行；改累積目標平滑捲動（舊版手感）。
// 6. 掣按壓線性縮到 0.92 太深太硬；改 0.96 + 舊版曲線，
//    懸停透明度即 snap 改 120ms 淡化（App.xaml）。
public partial class MainWindow
{
    // 舊版 --ease-out: cubic-bezier(.32,.72,.24,1)
    private static readonly KeySpline OldEaseSpline =
        new(0.32, 0.72, 0.24, 1.0);

    private static double EaseOld(double t)
    {
        t = Math.Clamp(t, 0, 1);
        // cubic-bezier(.32,.72,.24,1) 數值近似（easeOutQuart 形）
        return EaseTension(t);
    }

    private static void AnimateSpline(DependencyObject target,
        DependencyProperty prop, double from, double to, double ms)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new SplineDoubleKeyFrame(from,
            KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new SplineDoubleKeyFrame(to,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)),
            OldEaseSpline));
        if (target is UIElement el) el.BeginAnimation(prop, anim);
        else if (target is Animatable a) a.BeginAnimation(prop, anim);
    }

    // ---------- 欄寬補間（側欄/右面板） ----------
    private readonly Dictionary<ColumnDefinition, int> _colAnimGen = new();

    private void AnimateColumnWidth(ColumnDefinition col, double to,
        double ms = 300, Action? onDone = null)
    {
        // 界面動畫開關/動畫速度（設定頁，舊版冇消費端）
        if (!AnimationsEnabled) ms = 0;
        else ms /= AnimSpeedFactor;
        double from = col.ActualWidth;
        if (!IsLoaded || ms <= 0 || Math.Abs(from - to) < 1)
        {
            col.Width = new GridLength(to);
            onDone?.Invoke();
            return;
        }
        int gen = _colAnimGen.TryGetValue(col, out int g) ? g + 1 : 1;
        _colAnimGen[col] = gen;
        var start = DateTime.UtcNow;
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            if (!_colAnimGen.TryGetValue(col, out int cur) || cur != gen)
            {
                CompositionTarget.Rendering -= handler;
                return;
            }
            double t = (DateTime.UtcNow - start).TotalMilliseconds / ms;
            if (t >= 1)
            {
                CompositionTarget.Rendering -= handler;
                col.Width = new GridLength(to);
                onDone?.Invoke();
                return;
            }
            col.Width = new GridLength(from + (to - from) * EaseOld(t));
        };
        CompositionTarget.Rendering += handler;
    }

    // ---------- 平滑滾輪捲動 ----------
    private sealed class SmoothScrollState
    {
        public double Target;
        public bool Active;
    }

    private readonly Dictionary<ScrollViewer, SmoothScrollState> _smoothScroll = new();

    private void InitSmoothScroll()
    {
        foreach (var list in new ListBox[]
                 { AlbumList, TrackList, AlbumNavList, FsQueueList, QueueList })
        {
            list.PreviewMouseWheel += SmoothWheel_Handler;
        }
    }

    private void SmoothWheel_Handler(object sender, MouseWheelEventArgs e)
    {
        // 平滑捲動開關熄咗就唔攔截，行原生滾輪。
        if (!SmoothScrollEnabled) return;
        if (sender is not DependencyObject root) return;
        var sv = FindScrollViewer(root);
        if (sv == null || sv.ScrollableHeight <= 0) return;
        e.Handled = true;
        if (!_smoothScroll.TryGetValue(sv, out var st))
        {
            st = new SmoothScrollState { Target = sv.VerticalOffset };
            _smoothScroll[sv] = st;
        }
        if (!st.Active) st.Target = sv.VerticalOffset;
        // 一格滾輪約 120px（舊版手感），累積目標連續滾唔跳
        st.Target = Math.Clamp(st.Target - e.Delta * 1.0,
            0, sv.ScrollableHeight);
        if (st.Active) return;
        st.Active = true;
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            double cur = sv.VerticalOffset;
            double diff = st.Target - cur;
            if (Math.Abs(diff) < 0.5)
            {
                sv.ScrollToVerticalOffset(st.Target);
                st.Active = false;
                CompositionTarget.Rendering -= handler;
                return;
            }
            // 指數趨近：每幀行剩餘距離 22%，連續輸入都順
            sv.ScrollToVerticalOffset(cur + diff * 0.22);
        };
        CompositionTarget.Rendering += handler;
    }

    // ---------- 四格封面拼貼（舊版 playlist collage） ----------
    // 1 張全格、2 張左右、3-4 張 2x2；按歌手+專輯去重，
    // 唔夠唔同封面就用已有嘅填滿四格（側欄細圖）。
    private static List<Track> CollageTracks(IEnumerable<Track> tracks)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var picked = new List<Track>();
        foreach (var t in tracks)
        {
            string key = string.IsNullOrWhiteSpace(t.Album)
                ? "path\n" + t.RealPath
                : t.Artist + "\n" + t.Album;
            if (!seen.Add(key)) continue;
            picked.Add(t);
            if (picked.Count >= 4) break;
        }
        return picked;
    }

    private Border BuildCollage(IEnumerable<Track> tracks, double size)
    {
        var picked = CollageTracks(tracks);
        var border = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(9),
            Background = (Brush)FindResource("SelectedBrush"),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (picked.Count == 0) return border;
        var grid = new Grid();
        int cols = picked.Count == 1 ? 1 : 2;
        int rows = picked.Count <= 2 ? 1 : 2;
        for (int i = 0; i < cols; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < rows; i++)
            grid.RowDefinitions.Add(new RowDefinition());
        for (int i = 0; i < picked.Count; i++)
        {
            var track = picked[i];
            var img = new Image
            {
                Stretch = Stretch.UniformToFill,
                DataContext = track,
            };
            img.SetBinding(Image.SourceProperty,
                new System.Windows.Data.Binding(nameof(Track.CoverThumb)));
            RenderOptions.SetBitmapScalingMode(img,
                BitmapScalingMode.HighQuality);
            img.Loaded += (_, _) => _ = EnsureCoverAsync(track);
            int col = cols == 1 ? 0 : i % 2;
            int row = rows == 1 ? 0 : i / 2;
            // 3 張：第一張跨兩行（舊版 c3）
            if (picked.Count == 3)
            {
                if (i == 0) { col = 0; row = 0; Grid.SetRowSpan(img, 2); }
                else { col = 1; row = i - 1; }
            }
            Grid.SetColumn(img, col);
            Grid.SetRow(img, row);
            grid.Children.Add(img);
            _ = EnsureCoverAsync(track);
        }
        border.Child = grid;
        return border;
    }
}
