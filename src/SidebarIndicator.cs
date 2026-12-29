using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MusicPlayerNative;

// 左欄選中指示：照「清單／專輯分組」切換掣嘅滑動膠囊手感
// （MotionTension.AnimateIndicatorTo：240ms、純 ease-out cubic、
// 冇過衝冇拉伸），選中底色係一塊喺 SidebarNavGrid 入面滑去
// 新行嘅指示塊，唔再逐行即時換 Background。行本身永遠透明底，
// hover 放大／淡化（App.xaml 掣模板）照舊喺指示塊上面行。
// 時長經 Motion.DurationMs 統一入口：animations 熄咗即時落位，
// animSpeed 照倍率縮放。
//
// 對位規則：
// - 選中邊行變咗（key 唔同）先滑動；同一行重砌清單
//   （BuildPlaylistNav 換新 Button）、捲動、轉 UI、收起再展開
//   只係即時對返目前行，唔好由舊位跳／滑錯位。
// - 清單行喺 PlaylistScrollViewer 入面：停定嗰陣指示塊裁剪到
//   捲動區可見範圍，捲走咗唔會畫上標題／全部歌曲嗰度；
//   滑動期間唔裁，成塊滑過標題區（喺文字底層）。
// - 冇對應行嘅導覽（專輯分組／歌手／單一專輯）收起指示塊。
public partial class MainWindow
{
    private string? _sidebarIndicatorKey;
    private Rect _sidebarIndicatorRect;
    private Rect _sidebarIndicatorDest;
    private bool _sidebarIndicatorShown;
    private bool _sidebarIndicatorAnimating;
    private bool _sidebarIndicatorHooked;
    private int _sidebarIndicatorGen;
    private Rect? _sidebarIndicatorClipRect; // null = 冇裁剪

    private void HookSidebarIndicator()
    {
        if (_sidebarIndicatorHooked) return;
        _sidebarIndicatorHooked = true;
        // 捲動嗰陣選中行跟住郁，指示塊即時跟返（唔滑動）；
        // 欄闊／縮放令版面變都即時對位。清單重砌靠既有
        // PlaylistPanel.LayoutUpdated -> RefreshSidebarSelection。
        PlaylistScrollViewer.ScrollChanged += (_, _) =>
            UpdateSidebarIndicator(allowAnimate: false);
        SidebarNavGrid.SizeChanged += (_, _) =>
            UpdateSidebarIndicator(allowAnimate: false);
        SidebarPanel.IsVisibleChanged += (_, _) =>
        {
            if (SidebarPanel.IsVisible)
                UpdateSidebarIndicator(allowAnimate: false);
        };
    }

    private Button? SidebarSelectedRow(out string? key)
    {
        key = null;
        if (_navKind == "all")
        {
            key = "all";
            return NavAllButton;
        }
        if (_navKind is "liked" or "playlist")
        {
            // 認 DataContext 入面嘅 Id（"liked" 或清單 Id），
            // 唔認名：同名清單指示塊之前永遠停喺第一個。
            string? wantId = _navKind == "liked" ? "liked" : _navPlaylistId;
            foreach (var child in PlaylistPanel.Children)
            {
                if (child is Button btn
                    && btn.DataContext is string rowId
                    && (wantId != null
                        ? rowId == wantId
                        : btn.Tag is string name && name == _navTitle))
                {
                    key = _navKind + "\n" + rowId;
                    return btn;
                }
            }
        }
        return null;
    }

    private bool TrySidebarRowRect(Button row, out Rect rect)
    {
        rect = Rect.Empty;
        if (row.ActualWidth <= 0 || row.ActualHeight <= 0
            || !row.IsVisible)
            return false;
        try
        {
            rect = row.TransformToAncestor(SidebarNavGrid)
                .TransformBounds(new Rect(
                    0, 0, row.ActualWidth, row.ActualHeight));
        }
        catch
        {
            return false; // 側欄收起／版面未定，之後 layout 再對位
        }
        return rect.Width > 0 && rect.Height > 0;
    }

    private static bool RectNear(Rect a, Rect b)
        => Math.Abs(a.X - b.X) < 0.5 && Math.Abs(a.Y - b.Y) < 0.5
           && Math.Abs(a.Width - b.Width) < 0.5
           && Math.Abs(a.Height - b.Height) < 0.5;

    private void UpdateSidebarIndicator(bool allowAnimate)
    {
        HookSidebarIndicator();
        var row = SidebarSelectedRow(out string? key);
        if (row == null || key == null)
        {
            _sidebarIndicatorGen++;
            _sidebarIndicatorAnimating = false;
            _sidebarIndicatorShown = false;
            _sidebarIndicatorKey = null;
            SidebarIndicator.Visibility = Visibility.Collapsed;
            return;
        }
        if (!TrySidebarRowRect(row, out var rect))
        {
            // 行未排好版（啱啱重砌／側欄收起緊）：記住目標，
            // 等 LayoutUpdated／展開嗰陣即時對位，唔好亂滑。
            if (key != _sidebarIndicatorKey)
            {
                _sidebarIndicatorKey = key;
                _sidebarIndicatorShown = false;
                _sidebarIndicatorAnimating = false;
                _sidebarIndicatorGen++;
            }
            return;
        }

        bool inPlaylist = row.Parent == PlaylistPanel;
        if (key == _sidebarIndicatorKey && _sidebarIndicatorShown)
        {
            // 同一行：滑動緊而且終點冇變就唔好打斷自己
            // （LayoutUpdated 會喺動畫期間重入）；終點變咗
            // （捲動／重砌後移位）即時對返，唔跳錯位。
            if (_sidebarIndicatorAnimating
                && RectNear(rect, _sidebarIndicatorDest))
                return;
            if (!_sidebarIndicatorAnimating
                && RectNear(rect, _sidebarIndicatorRect))
            {
                ApplySidebarIndicatorClip(rect, inPlaylist);
                return;
            }
            SnapSidebarIndicator(rect, inPlaylist);
            return;
        }

        bool canSlide = allowAnimate && _sidebarIndicatorShown
            && IsLoaded && SidebarPanel.IsVisible && Motion.Enabled;
        _sidebarIndicatorKey = key;
        if (canSlide)
            SlideSidebarIndicator(rect, inPlaylist);
        else
            SnapSidebarIndicator(rect, inPlaylist);
    }

    private void SnapSidebarIndicator(Rect rect, bool inPlaylist)
    {
        _sidebarIndicatorGen++;
        _sidebarIndicatorAnimating = false;
        _sidebarIndicatorShown = true;
        _sidebarIndicatorRect = rect;
        _sidebarIndicatorDest = rect;
        PlaceSidebarIndicator(rect);
        ApplySidebarIndicatorClip(rect, inPlaylist);
        SidebarIndicator.Visibility = Visibility.Visible;
    }

    private void SlideSidebarIndicator(Rect to, bool inPlaylist)
    {
        int gen = ++_sidebarIndicatorGen;
        _sidebarIndicatorAnimating = true;
        _sidebarIndicatorShown = true;
        _sidebarIndicatorDest = to;
        Rect from = _sidebarIndicatorRect;
        // 滑動期間唔裁剪：成塊滑過「播放清單」標題區，
        // 到位先按捲動區裁剪（見 ApplySidebarIndicatorClip）。
        SidebarIndicator.Clip = null;
        _sidebarIndicatorClipRect = null;
        SidebarIndicator.Visibility = Visibility.Visible;
        double ms = Motion.DurationMs(240); // 同切換掣指示器一樣
        TimeSpan? start = null;
        EventHandler? handler = null;
        handler = (_, args) =>
        {
            if (gen != _sidebarIndicatorGen)
            {
                CompositionTarget.Rendering -= handler;
                return;
            }
            var now = ((RenderingEventArgs)args).RenderingTime;
            start ??= now;
            double t = ms <= 0
                ? 1
                : (now - start.Value).TotalMilliseconds / ms;
            if (t >= 1)
            {
                CompositionTarget.Rendering -= handler;
                _sidebarIndicatorAnimating = false;
                _sidebarIndicatorRect = to;
                PlaceSidebarIndicator(to);
                ApplySidebarIndicatorClip(to, inPlaylist);
                return;
            }
            // 純 ease-out cubic，同 AnimateIndicatorTo 同一手感
            double e = 1 - Math.Pow(1 - t, 3);
            var rect = new Rect(
                from.X + (to.X - from.X) * e,
                from.Y + (to.Y - from.Y) * e,
                from.Width + (to.Width - from.Width) * e,
                from.Height + (to.Height - from.Height) * e);
            _sidebarIndicatorRect = rect;
            PlaceSidebarIndicator(rect);
        };
        CompositionTarget.Rendering += handler;
    }

    private void PlaceSidebarIndicator(Rect rect)
    {
        SidebarIndicator.Width = rect.Width;
        SidebarIndicator.Height = rect.Height;
        SidebarIndicatorTransform.X = rect.X;
        SidebarIndicatorTransform.Y = rect.Y;
    }

    // 停定喺清單行嗰陣裁剪到捲動區可見範圍（唔計右邊捲軸槽）：
    // 行捲到半截／捲走咗，指示塊唔會畫出捲動區上面。
    // Clip 係元素本地座標（RenderTransform 之前），所以要減返
    // 指示塊目前位置。
    private void ApplySidebarIndicatorClip(Rect rect, bool inPlaylist)
    {
        if (!inPlaylist)
        {
            if (_sidebarIndicatorClipRect != null)
            {
                _sidebarIndicatorClipRect = null;
                SidebarIndicator.Clip = null;
            }
            return;
        }
        Rect view;
        try
        {
            view = PlaylistScrollViewer
                .TransformToAncestor(SidebarNavGrid)
                .TransformBounds(new Rect(0, 0,
                    Math.Max(0, PlaylistScrollViewer.ActualWidth - 14),
                    PlaylistScrollViewer.ActualHeight));
        }
        catch
        {
            if (_sidebarIndicatorClipRect != null)
            {
                _sidebarIndicatorClipRect = null;
                SidebarIndicator.Clip = null;
            }
            return;
        }
        var visible = Rect.Intersect(rect, view);
        var local = visible.IsEmpty
            || visible.Width <= 0 || visible.Height <= 0
            ? new Rect(0, 0, 0, 0)
            : new Rect(visible.X - rect.X, visible.Y - rect.Y,
                visible.Width, visible.Height);
        // LayoutUpdated 會重入，clip 冇變唔好重設，免無謂重畫
        if (_sidebarIndicatorClipRect is Rect last
            && RectNear(last, local))
            return;
        _sidebarIndicatorClipRect = local;
        SidebarIndicator.Clip = new RectangleGeometry(local);
    }
}
