using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MusicPlayerNative;

// 專輯分組拖動：撳住專輯封面/標題區拖成張專輯調次序，
// 歌拖動 motion 照舊版堆疊讓位——幽靈頂卡係專輯第一首行、
// 下層半透明標題卡逐層收窄錯開、數量徽章、原區塊隱藏、
// 其他專輯區塊 transform 滑動讓位填補空位、插入線、邊緣捲動。
// 放低即重排 _visible 專輯段落並同步 _all/baseline/清單/讚好存檔。
// 搜尋中/非自訂排序唔俾拖（次序含糊，拖完會俾排序蓋返）。
public partial class MainWindow
{
    private AlbumBlock? _albumDragBlock;
    private Point _albumDragStart;
    private bool _albumDragging;
    private List<AlbumBlock> _albumDragRest = new();
    private int _albumDragInsert;
    private int _albumDragFrom;
    private double _albumDragH;
    private Point _albumDragPos;
    private Point _albumDragGrab;
    private DragInsertAdorner? _albumDragAdorner;
    private DispatcherTimer? _albumDragTimer;
    private Point _albumGhostShown;
    private bool _albumGhostInit;
    private double _albumLineShown = double.NaN;
    private readonly Dictionary<ListBoxItem, double> _albumShifted = new();
    private ListBoxItem? _albumDragHidden;
    private bool _albumDragHooksAttached;

    private static AlbumBlock? FindAlbumBlock(DependencyObject? src)
    {
        while (src != null)
        {
            if (src is FrameworkElement fe && fe.DataContext is AlbumBlock b)
                return b;
            // 曲目行 DataContext 係 Track，唔當專輯拖動起點
            if (src is FrameworkElement fe2 && fe2.DataContext is Track)
                return null;
            src = VisualTreeHelper.GetParent(src);
        }
        return null;
    }

    private void AlbumList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _albumDragStart = e.GetPosition(AlbumList);
        _albumDragBlock = FindAncestorButton(e.OriginalSource as DependencyObject) != null
            ? null
            : FindAlbumBlock(e.OriginalSource as DependencyObject);
    }

    private void AlbumList_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _albumDragBlock == null)
            return;
        Point pos = e.GetPosition(AlbumList);
        if (!_albumDragging)
        {
            if (Math.Abs(pos.X - _albumDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(pos.Y - _albumDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            if (!string.IsNullOrWhiteSpace(SearchBox.Text)) return;
            if (SortBox.SelectedIndex > 0)
            {
                StatusText.Text = "自訂順序先可以拖動專輯排序";
                _albumDragBlock = null;
                return;
            }
            BeginAlbumDrag(pos);
        }
        _albumDragPos = pos;
        UpdateAlbumDragTarget(pos);
        ApplyAlbumDragShifts(animate: true);
    }

    private void AlbumList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_albumDragging) FinishAlbumDrag(drop: true);
        _albumDragBlock = null;
    }

    private double AlbumBlockHeight(AlbumBlock b)
    {
        var c = AlbumList.ItemContainerGenerator.ContainerFromItem(b) as ListBoxItem;
        if (c != null && c.ActualHeight > 0) return c.ActualHeight;
        // 未實現區塊估高：左封面欄約 190、右標題+曲目 38/首，取大者+邊距
        return Math.Max(196, 76 + b.Tracks.Count * 39) + 24;
    }

    private void BeginAlbumDrag(Point pos)
    {
        var block = _albumDragBlock!;
        _albumDragging = true;
        _albumDragFrom = _albumBlocks.IndexOf(block);
        _albumDragRest = _albumBlocks.Where(b => b != block).ToList();
        _albumDragInsert = Math.Clamp(_albumDragFrom, 0, _albumDragRest.Count);
        _albumDragH = AlbumBlockHeight(block);
        _albumDragPos = pos;
        _albumGhostInit = false;
        _albumLineShown = double.NaN;
        var container = AlbumList.ItemContainerGenerator
            .ContainerFromItem(block) as ListBoxItem;
        double top = container != null
            ? container.TranslatePoint(new Point(0, 0), AlbumList).Y : pos.Y;
        _albumDragGrab = new Point(
            Math.Clamp(pos.X - 30, 0, Math.Max(0, AlbumList.ActualWidth - 60)),
            Math.Clamp(pos.Y - top, 0, 55));
        if (container != null)
        {
            _albumDragHidden = container;
            container.Opacity = 0;
        }
        var layer = AdornerLayer.GetAdornerLayer(AlbumList);
        if (layer != null)
        {
            _albumDragAdorner = new DragInsertAdorner(AlbumList)
            {
                Moving = block.Tracks.ToList(),
                RowH = 55,
                GhostWidth = Math.Max(240, AlbumList.ActualWidth - 60),
                Surface = DragResource("SelectedBrush", Brushes.DarkGray),
                TextBrush2 = DragResource("TextBrush", Brushes.White),
                MutedBrush2 = DragResource("MutedBrush", Brushes.Gray),
                AccentBrush2 = DragResource("AccentBrush", Brushes.OrangeRed),
                BorderBrush2 = DragResource("BorderBrush", Brushes.Gray),
            };
            layer.Add(_albumDragAdorner);
        }
        AlbumList.CaptureMouse();
        if (!_albumDragHooksAttached)
        {
            _albumDragHooksAttached = true;
            // Esc 取消拖動；capture 俾人搶走（彈窗/切視窗）都要
            // 清理幽靈/隱藏行/讓位，唔好留低半套狀態。
            PreviewKeyDown += (_, e) =>
            {
                if (_albumDragging && e.Key == Key.Escape)
                {
                    e.Handled = true;
                    FinishAlbumDrag(drop: false);
                    _albumDragBlock = null;
                }
            };
            AlbumList.LostMouseCapture += (_, _) =>
            {
                if (_albumDragging)
                {
                    FinishAlbumDrag(drop: false);
                    _albumDragBlock = null;
                }
            };
        }
        _albumDragTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(16), DispatcherPriority.Render,
            (_, _) => AlbumDragTimer_Tick(), Dispatcher);
        _albumDragTimer.Start();
        UpdateAlbumDragTarget(pos);
        ApplyAlbumDragShifts(animate: true);
    }

    // 指標 -> 空位序號（抽走被拖專輯後）：逐個 rest 區塊中點判斷，
    // 高度用實際容器/估高累計，捲動後都對位。
    private void UpdateAlbumDragTarget(Point pos)
    {
        var sv = FindScrollViewer(AlbumList);
        double y = pos.Y + (sv?.VerticalOffset ?? 0);
        double acc = 0;
        int insert = _albumDragRest.Count;
        for (int i = 0; i < _albumDragRest.Count; i++)
        {
            double h = AlbumBlockHeight(_albumDragRest[i]);
            // 空位本身佔 _albumDragH：指標喺空位範圍保持，免震盪
            double slotTop = acc + (i >= _albumDragInsert ? _albumDragH : 0);
            if (y < slotTop + h / 2) { insert = i; break; }
            acc += h;
        }
        _albumDragInsert = Math.Clamp(insert, 0, _albumDragRest.Count);
    }

    private double AlbumDragLineY()
    {
        var sv = FindScrollViewer(AlbumList);
        double acc = 0;
        for (int i = 0; i < _albumDragInsert && i < _albumDragRest.Count; i++)
            acc += AlbumBlockHeight(_albumDragRest[i]);
        return acc - (sv?.VerticalOffset ?? 0) + 6;
    }

    private void ApplyAlbumDragShifts(bool animate)
    {
        var gen = AlbumList.ItemContainerGenerator;
        for (int i = 0; i < _albumDragRest.Count; i++)
        {
            if (gen.ContainerFromItem(_albumDragRest[i]) is not ListBoxItem item)
                continue;
            int original = _albumBlocks.IndexOf(_albumDragRest[i]);
            double shift = 0;
            if (original > _albumDragFrom) shift -= _albumDragH;
            if (i >= _albumDragInsert) shift += _albumDragH;
            if (_albumShifted.TryGetValue(item, out double cur)
                && Math.Abs(cur - shift) < 0.5) continue;
            _albumShifted[item] = shift;
            if (item.RenderTransform is not TranslateTransform tt)
            {
                tt = new TranslateTransform();
                item.RenderTransform = tt;
            }
            if (animate && AnimationsEnabled && Math.Abs(tt.Y - shift) > 0.5)
            {
                tt.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(shift,
                        TimeSpan.FromMilliseconds(240 / AnimSpeedFactor))
                    {
                        EasingFunction = new CubicEase
                        { EasingMode = EasingMode.EaseOut },
                    });
            }
            else
            {
                tt.BeginAnimation(TranslateTransform.YProperty, null);
                tt.Y = shift;
            }
        }
    }

    private void AlbumDragTimer_Tick()
    {
        if (!_albumDragging || _albumDragAdorner == null)
        { _albumDragTimer?.Stop(); return; }
        var sv = FindScrollViewer(AlbumList);
        if (sv != null && sv.ScrollableHeight > 0)
        {
            double dy = 0;
            if (_albumDragPos.Y < 56)
                dy = -Math.Clamp((56 - _albumDragPos.Y) / 4, 2, 14);
            else if (_albumDragPos.Y > AlbumList.ActualHeight - 56)
                dy = Math.Clamp(
                    (_albumDragPos.Y - (AlbumList.ActualHeight - 56)) / 4, 2, 14);
            if (dy != 0)
            {
                sv.ScrollToVerticalOffset(Math.Clamp(
                    sv.VerticalOffset + dy, 0, sv.ScrollableHeight));
                UpdateAlbumDragTarget(_albumDragPos);
                ApplyAlbumDragShifts(animate: false);
            }
        }
        double lineTarget = AlbumDragLineY();
        _albumLineShown = double.IsNaN(_albumLineShown)
            ? lineTarget
            : _albumLineShown + (lineTarget - _albumLineShown) * 0.35;
        double gw = _albumDragAdorner.GhostWidth;
        var ghostTarget = new Point(
            Math.Clamp(_albumDragPos.X - _albumDragGrab.X,
                30, Math.Max(30, AlbumList.ActualWidth - gw - 30)),
            _albumDragPos.Y - _albumDragGrab.Y);
        _albumGhostShown = !_albumGhostInit
            ? ghostTarget
            : new Point(
                _albumGhostShown.X + (ghostTarget.X - _albumGhostShown.X) * 0.45,
                _albumGhostShown.Y + (ghostTarget.Y - _albumGhostShown.Y) * 0.45);
        _albumGhostInit = true;
        _albumDragAdorner.Progress =
            Math.Min(1, _albumDragAdorner.Progress + 0.09);
        _albumDragAdorner.LineY = _albumLineShown;
        _albumDragAdorner.LineDim = _albumDragInsert == _albumDragFrom;
        _albumDragAdorner.GhostPos = _albumGhostShown;
        _albumDragAdorner.InvalidateVisual();
    }

    private void FinishAlbumDrag(bool drop)
    {
        var block = _albumDragBlock;
        int insert = _albumDragInsert;
        _albumDragging = false;
        _albumDragTimer?.Stop();
        AlbumList.ReleaseMouseCapture();
        if (_albumDragAdorner != null)
        {
            AdornerLayer.GetAdornerLayer(AlbumList)?.Remove(_albumDragAdorner);
            _albumDragAdorner = null;
        }
        foreach (var item in _albumShifted.Keys)
        {
            if (item.RenderTransform is TranslateTransform tt)
                tt.BeginAnimation(TranslateTransform.YProperty, null);
            item.RenderTransform = null;
        }
        _albumShifted.Clear();
        if (_albumDragHidden != null) _albumDragHidden.Opacity = 1;
        _albumDragHidden = null;
        if (!drop || block == null || insert == _albumDragFrom) return;

        // 專輯段落插入 rest 專輯邊界：以 rest 目標專輯第一首為錨
        var moving = new HashSet<Track>(block.Tracks);
        var rest = _visible.Where(t => !moving.Contains(t)).ToList();
        int insertAt = rest.Count;
        if (insert < _albumDragRest.Count)
        {
            var anchor = _albumDragRest[insert].Tracks
                .FirstOrDefault(t => rest.Contains(t));
            if (anchor != null) insertAt = rest.IndexOf(anchor);
        }
        rest.InsertRange(insertAt, block.Tracks);
        _visible = new System.Collections.ObjectModel
            .ObservableCollection<Track>(rest);
        TrackList.ItemsSource = _visible;
        for (int i = 0; i < _visible.Count; i++)
            _visible[i].IndexText = (i + 1).ToString();
        ReorderAllToMatchVisible();
        _sortBaseline = new List<Track>(_all);
        if (_navKind == "playlist")
        {
            var pl = _playlists.FirstOrDefault(p => p.Name == _navTitle);
            if (pl.Id != null)
            {
                var visiblePaths = _visible.Select(t => t.Path).ToList();
                var restPaths = pl.Paths
                    .Where(p => !visiblePaths.Contains(
                        p, StringComparer.OrdinalIgnoreCase)).ToList();
                pl.Paths.Clear();
                pl.Paths.AddRange(visiblePaths);
                pl.Paths.AddRange(restPaths);
                _navOrder = new List<string>(pl.Paths);
                SaveNativePlaylists();
            }
        }
        else if (_navKind == "liked")
        {
            // 保留非可見讚好（不在庫/未顯示嘅路徑）：舊版淨存
            // 可見嗰批，拖一次專輯就消失晒其餘讚好。
            var visiblePaths = _visible.Select(t => t.Path).ToList();
            var restPaths = _likedOrder
                .Where(p => !visiblePaths.Contains(
                    p, StringComparer.OrdinalIgnoreCase)).ToList();
            _likedOrder = visiblePaths.Concat(restPaths).ToList();
            SaveLikedFiles();
        }
        _queue = new List<Track>(_visible);
        SaveCustomOrder();
        SaveNativeLibrary();
        RefreshMainView();
        StatusText.Text = $"已移動專輯：{block.Album}（{block.Tracks.Count} 首）";
    }
}
