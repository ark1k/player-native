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
    // 空位高度照舊版 slotH：淨頂卡一行 + 疊層露出（每層
    // 26px，最多 3 層），唔係成張專輯高度——預留成張嘅話
    // 拖 25 首嗰種高專輯，ghost 下面留成千 px 空白，下面
    // 專輯唔識褪返上嚟貼住疊底。其他專輯滑上補返摺疊
    // 留空嘅位，落點後淨讓開空位高度，插入線貼空位頂邊。
    private double _albumDragSlotH = 55;
    private bool _albumDragCacheExpanded;
    private bool _albumDragJustBegan;
    private Point _albumDragPos;
    private Point _albumDragGrab;
    private DragInsertAdorner? _albumDragAdorner;
    private DispatcherTimer? _albumDragTimer;
    private Point _albumGhostShown;
    private bool _albumGhostInit;
    private double _albumLineShown = double.NaN;
    private long _albumDragLastTickMs;
    // 容器回收安全：記低容器而家代表邊張專輯，回收去第二張
    // 即刻重套，唔好殘留舊讓位/隱形跟去新區塊（亂跳重疊根源之一）。
    private readonly Dictionary<ListBoxItem, (AlbumBlock Block, double Shift)>
        _albumShifted = new();
    private readonly Dictionary<AlbumBlock, double> _albumDragHeights = new();
    private bool _albumDragHooksAttached;
    // 拖動開始快取索引：IntendedAlbumShift 之前逐次 IndexOf
    // 全清單，逐幀 O(專輯^2)。rest 索引同原索引一齊快取。
    private Dictionary<AlbumBlock, int> _albumDragIndex = new();
    private Dictionary<AlbumBlock, int> _albumDragRestIndex = new();
    private bool _albumDragDirty;

    // 已實現容器（視覺樹入面嗰啲 ListBoxItem）：拖動逐幀
    // 淨處理呢啲，唔掃成個 _albumDragRest 逐個 ContainerFromItem。
    private List<(AlbumBlock Block, ListBoxItem Item, int RestIndex)>
        RealizedAlbumItems()
    {
        var result = new List<(AlbumBlock Block, ListBoxItem Item, int RestIndex)>();
        var stack = new Stack<DependencyObject>();
        stack.Push(AlbumList);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is ListBoxItem item
                && item.DataContext is AlbumBlock block
                && item.IsLoaded
                && _albumDragRestIndex.TryGetValue(block, out int ri))
            {
                result.Add((block, item, ri));
                continue; // 唔使再落去區塊入面嘅曲目行
            }
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
                stack.Push(VisualTreeHelper.GetChild(node, i));
        }
        result.Sort((a, b) => a.RestIndex.CompareTo(b.RestIndex));
        return result;
    }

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
        NoteBlankPress(e.OriginalSource as DependencyObject,
            AlbumList, albumView: true, _albumDragStart);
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
        // move/timer 合併：移動淨記位置，16ms timer 統一更新
        // 落點同讓位，唔好每個 mouse move 都重計一幀。
        _albumDragPos = pos;
        _albumDragDirty = true;
    }

    private void AlbumList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool wasDragging = _albumDragging;
        if (_albumDragging) FinishAlbumDrag(drop: true);
        _albumDragBlock = null;
        // 撳空白位取消選取：拖完專輯嗰下放手唔清（wasDragging）
        CompleteBlankPress(e.GetPosition(AlbumList), wasDragging);
    }

    private double AlbumBlockHeight(AlbumBlock b)
    {
        var c = AlbumList.ItemContainerGenerator.ContainerFromItem(b) as ListBoxItem;
        if (c != null && c.ActualHeight > 0)
        {
            _albumDragHeights[b] = c.ActualHeight;
            return c.ActualHeight;
        }
        if (_albumDragHeights.TryGetValue(b, out double cached)) return cached;
        // 未實現區塊估高（照模板實量校準）：上下 padding 24 +
        // 左欄封面 CoverSize（下面唔再寫專輯名）/ 右欄標題區
        // 約56+曲目49/首取大者。舊估法細專輯每張高估約20px，
        // 累計幾百張差幾千px，係落點偏移太大主因；估高只作
        // 後備，落點以實際容器位置為準。
        return 24 + Math.Max(b.CoverSize, 56 + b.Tracks.Count * 49);
    }

    private double IntendedAlbumShift(int restIndex)
    {
        int original = _albumDragIndex.TryGetValue(
            _albumDragRest[restIndex], out int oi) ? oi : restIndex;
        double shift = 0;
        if (original > _albumDragFrom) shift -= _albumDragH;
        if (restIndex >= _albumDragInsert) shift += _albumDragSlotH;
        return shift;
    }

    // 區塊未移位嘅版面頂邊（相對 AlbumList）：TranslatePoint 含
    // RenderTransform，減返目前 transform 先係真版面位置。
    private static double AlbumLayoutTop(ListBoxItem item, ListBox list)
        => item.TranslatePoint(new Point(0, 0), list).Y
            - (item.RenderTransform is TranslateTransform tt ? tt.Y : 0);

    private void BeginAlbumDrag(Point pos)
    {
        var block = _albumDragBlock!;
        _dblClickCandidate = null; // 拉專輯唔播歌
        // 飛輪滑行未停就開始拖：舊平滑目標會繼續推捲動，
        // 拉拉下成個清單突然自己上咗去。拖動開始即停喺而家位置。
        if (FindScrollViewer(AlbumList) is { } dragSv)
            CancelSmoothScroll(dragSv);
        _albumDragLastTickMs = Environment.TickCount64;
        _albumDragging = true;
        _albumDragFrom = _albumBlocks.IndexOf(block);
        _albumDragRest = _albumBlocks.Where(b => b != block).ToList();
        _albumDragIndex = new Dictionary<AlbumBlock, int>();
        for (int i = 0; i < _albumBlocks.Count; i++)
            _albumDragIndex[_albumBlocks[i]] = i;
        _albumDragRestIndex = new Dictionary<AlbumBlock, int>();
        for (int i = 0; i < _albumDragRest.Count; i++)
            _albumDragRestIndex[_albumDragRest[i]] = i;
        _albumDragDirty = true;
        _albumDragInsert = Math.Clamp(_albumDragFrom, 0, _albumDragRest.Count);
        _albumDragH = AlbumBlockHeight(block);
        _albumDragSlotH = 55
            + Math.Min(Math.Max(block.Tracks.Count - 1, 0), 3) * 26;
        _albumDragPos = pos;
        _albumDragHeights.Clear();
        _albumShifted.Clear();
        _albumGhostInit = false;
        _albumLineShown = double.NaN;
        var container = AlbumList.ItemContainerGenerator
            .ContainerFromItem(block) as ListBoxItem;
        double top = container != null
            ? container.TranslatePoint(new Point(0, 0), AlbumList).Y : pos.Y;
        _albumDragGrab = new Point(
            Math.Clamp(pos.X - 30, 0, Math.Max(0, AlbumList.ActualWidth - 60)),
            Math.Clamp(pos.Y - top, 0, 55));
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
        // 快取照舊版 virtExpandForAlbumDrag 擴大：下面專輯
        // 滑上補位要先有容器，半版快取唔夠填返摺疊留空
        // 嘅位，ghost 下面會留空白。放手還原半版。
        VirtualizingPanel.SetCacheLengthUnit(AlbumList,
            VirtualizationCacheLengthUnit.Item);
        VirtualizingPanel.SetCacheLength(AlbumList,
            new VirtualizationCacheLength(6, 6));
        _albumDragCacheExpanded = true;
        AlbumList.UpdateLayout();
        UpdateAlbumDragTarget(pos);
        _albumDragJustBegan = true;
        ApplyAlbumDragShifts(animate: true);
        _albumDragJustBegan = false;
    }

    // 指標 -> 空位序號：以已實現容器嘅實際位置判斷，唔用
    // VerticalOffset+估高累計（虛擬化 offset 同估高累計差幾千px，
    // 落點同指標完全對唔上）。空位範圍係死區，免來回震盪；
    // 指標超出已實現範圍就夾喺範圍邊，邊緣捲動實現新區塊後再更新。
    private bool UpdateAlbumDragTarget(Point pos)
    {
        int old = _albumDragInsert;
        double gapTop = AlbumGapTopY();
        if (!double.IsNaN(gapTop) && pos.Y >= gapTop
            && pos.Y <= gapTop + _albumDragSlotH)
            return false;
        int firstRealized = int.MaxValue, lastRealized = -1;
        int insert = -1;
        foreach (var (block, item, i) in RealizedAlbumItems())
        {
            firstRealized = Math.Min(firstRealized, i);
            lastRealized = i;
            if (insert >= 0) continue;
            double visualTop = AlbumLayoutTop(item, AlbumList)
                + IntendedAlbumShift(i);
            // 判定中心照舊版封頂 min(高,120)/2：25 首嗰種高專輯
            // 用半高要拉到區塊中段（幾百 px）先翻落點，用戶一路
            // 拉一路捲，翻嗰下成張專輯突然讓位跳上去。封頂後
            // 指標過咗標題區下少少就翻，落點跟手唔突然。
            if (pos.Y < visualTop
                + Math.Min(AlbumBlockHeight(block), 120) / 2)
                insert = i;
        }
        if (lastRealized < 0) return false;
        if (insert < 0) insert = lastRealized + 1;
        insert = Math.Clamp(insert, firstRealized, _albumDragRest.Count);
        // 未捲到頭/尾唔好跳去最頭/最尾：夾喺已實現範圍，
        // 邊緣捲動後 timer 會再更新。
        if (firstRealized > 0) insert = Math.Max(insert, firstRealized);
        if (lastRealized < _albumDragRest.Count - 1)
            insert = Math.Min(insert, lastRealized + 1);
        _albumDragInsert = insert;
        return insert != old;
    }

    // 空位頂邊（視覺座標）：目標區塊實際位置推算，唔加任意偏移。
    private double AlbumGapTopY()
    {
        var gen = AlbumList.ItemContainerGenerator;
        if (_albumDragInsert < _albumDragRest.Count
            && gen.ContainerFromItem(_albumDragRest[_albumDragInsert])
                is ListBoxItem item
            && item.DataContext == _albumDragRest[_albumDragInsert]
            && item.IsLoaded)
        {
            return AlbumLayoutTop(item, AlbumList)
                + IntendedAlbumShift(_albumDragInsert) - _albumDragSlotH;
        }
        if (_albumDragInsert >= _albumDragRest.Count
            && _albumDragRest.Count > 0)
        {
            var last = _albumDragRest[^1];
            if (gen.ContainerFromItem(last) is ListBoxItem li
                && li.DataContext == last && li.IsLoaded)
                return AlbumLayoutTop(li, AlbumList)
                    + IntendedAlbumShift(_albumDragRest.Count - 1)
                    + AlbumBlockHeight(last);
        }
        // 目標未實現：由最近已實現區塊加校準估高推算（後備）
        foreach (var (_, near, i) in RealizedAlbumItems()
                     .Where(x => x.RestIndex <= _albumDragInsert)
                     .OrderByDescending(x => x.RestIndex))
        {
            {
                double y = AlbumLayoutTop(near, AlbumList)
                    + IntendedAlbumShift(i);
                if (i < _albumDragInsert)
                {
                    y += AlbumBlockHeight(_albumDragRest[i]);
                    for (int j = i + 1; j < _albumDragInsert; j++)
                        y += AlbumBlockHeight(_albumDragRest[j]);
                    return y;
                }
                for (int j = _albumDragInsert; j < i; j++)
                    y -= AlbumBlockHeight(_albumDragRest[j]);
                return y - _albumDragSlotH;
            }
        }
        return double.NaN;
    }

    private void ApplyAlbumDragShifts(bool animate)
    {
        var gen = AlbumList.ItemContainerGenerator;
        foreach (var (block, item, i) in RealizedAlbumItems())
        {
            item.Opacity = 1; // 回收容器唔好殘留被拖區塊嘅隱形
            double shift = IntendedAlbumShift(i);
            bool continuing = _albumShifted.TryGetValue(item, out var cur)
                && cur.Block == block;
            if (continuing && Math.Abs(cur.Shift - shift) < 0.5) continue;
            _albumShifted[item] = (block, shift);
            if (item.RenderTransform is not TranslateTransform tt)
            {
                tt = new TranslateTransform();
                item.RenderTransform = tt;
            }
            // 新實現/回收容器即時落位，唔由錯位置滑過嚟造成重疊；
            // 只有原本已正確讓位嘅區塊先動畫去新空位。
            if (animate && (continuing || _albumDragJustBegan)
                && AnimationsEnabled
                && Math.Abs(tt.Y - shift) > 0.5)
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
        // 被拖區塊隱藏（每次重套，回收後新容器都要隱藏）
        if (_albumDragBlock != null
            && gen.ContainerFromItem(_albumDragBlock) is ListBoxItem hidden
            && hidden.DataContext == _albumDragBlock && hidden.IsLoaded)
        {
            hidden.Opacity = 0;
            _albumShifted.Remove(hidden);
        }
        // 清走已回收去其他內容嘅舊容器殘留
        foreach (var item in _albumShifted.Keys.ToList())
        {
            if (item.DataContext is not AlbumBlock b
                || _albumShifted[item].Block != b)
            {
                if (item.RenderTransform is TranslateTransform tt)
                    tt.BeginAnimation(TranslateTransform.YProperty, null);
                item.RenderTransform = null;
                item.Opacity = 1;
                _albumShifted.Remove(item);
            }
        }
    }

    private void AlbumDragTimer_Tick()
    {
        if (!_albumDragging || _albumDragAdorner == null)
        { _albumDragTimer?.Stop(); return; }
        var sv = FindScrollViewer(AlbumList);
        bool scrolled = false;
        // 邊緣捲速以時間計兼封頂（最高約 520px/秒）：舊法
        // 14px/幀，幀遲到/計時器補幀嗰陣一步跳幾十 px，
        // 拉到邊成個清單突然衝上去。dt 封頂 33ms 同平滑捲動一致。
        long nowMs = Environment.TickCount64;
        double dtSec = Math.Clamp(nowMs - _albumDragLastTickMs, 1, 33) / 1000.0;
        _albumDragLastTickMs = nowMs;
        if (sv != null && sv.ScrollableHeight > 0
            && _albumDragPos.X >= 0
            && _albumDragPos.X <= AlbumList.ActualWidth)
        {
            double speed = 0;
            if (_albumDragPos.Y < 56)
                speed = -Math.Clamp(
                    (56 - _albumDragPos.Y) / 56.0, 0.12, 1) * 520;
            else if (_albumDragPos.Y > AlbumList.ActualHeight - 56)
                speed = Math.Clamp(
                    (_albumDragPos.Y - (AlbumList.ActualHeight - 56)) / 56.0,
                    0.12, 1) * 520;
            if (speed != 0)
            {
                scrolled = true;
                CancelSmoothScroll(sv); // 邊緣捲唔同飛輪目標打架
                sv.ScrollToVerticalOffset(Math.Clamp(
                    Math.Round(sv.VerticalOffset + speed * dtSec),
                    0, sv.ScrollableHeight));
            }
        }
        // move/timer 合併：有移動或者邊緣捲動先重計落點/讓位；
        // 捲動後容器回收/新實現靠 scrolled 嗰幀再套，唔留殘留。
        if (_albumDragDirty || scrolled)
        {
            _albumDragDirty = false;
            ApplyAlbumDragShifts(
                animate: UpdateAlbumDragTarget(_albumDragPos));
        }
        double lineTarget = AlbumGapTopY();
        if (double.IsNaN(lineTarget)) lineTarget = _albumLineShown;
        // 捲動時插入線跟內容一齊郁，唔好平滑追趕造成偏移
        _albumLineShown = double.IsNaN(_albumLineShown) || scrolled
            ? lineTarget
            : _albumLineShown + (lineTarget - _albumLineShown) * 0.5;
        double gw = _albumDragAdorner.GhostWidth;
        var ghostTarget = new Point(
            Math.Clamp(_albumDragPos.X - _albumDragGrab.X,
                30, Math.Max(30, AlbumList.ActualWidth - gw - 30)),
            // 幽靈夾喺清單入面：拉到頂邊唔好成舊消失、移返
            // 落嚟又突然彈返出嚟（影片入面嗰下跳位）。
            Math.Clamp(_albumDragPos.Y - _albumDragGrab.Y,
                4, Math.Max(4, AlbumList.ActualHeight - 64)));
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
        if (_albumDragCacheExpanded)
        {
            _albumDragCacheExpanded = false;
            VirtualizingPanel.SetCacheLengthUnit(AlbumList,
                VirtualizationCacheLengthUnit.Page);
            VirtualizingPanel.SetCacheLength(AlbumList,
                new VirtualizationCacheLength(0.5, 0.5));
        }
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
            item.Opacity = 1;
        }
        _albumShifted.Clear();
        _albumDragHeights.Clear();
        // 被拖區塊容器可能已回收/換咗，逐個已實現容器還原
        var gen = AlbumList.ItemContainerGenerator;
        foreach (var b in _albumBlocks)
            if (gen.ContainerFromItem(b) is ListBoxItem item)
            {
                if (item.RenderTransform is TranslateTransform tt)
                    tt.BeginAnimation(TranslateTransform.YProperty, null);
                item.RenderTransform = null;
                item.Opacity = 1;
            }
        NoteDragEnded();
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
        bool listView = _navKind is "playlist" or "liked";
        if (!listView)
        {
            ReorderAllToMatchVisible();
            _sortBaseline = new List<Track>(_all);
            SaveCustomOrder();
        }
        if (_navKind == "playlist")
        {
            var pl = CurrentPlaylist();
            if (pl.Id != null)
            {
                var merged = MergeVisibleOrder(pl.Paths,
                    _visible.Select(t => t.Path).ToList());
                pl.Paths.Clear();
                pl.Paths.AddRange(merged);
                _navOrder = new List<string>(pl.Paths);
                SaveNativePlaylists();
            }
        }
        else if (_navKind == "liked")
        {
            // 保留非可見讚好（不在庫/未顯示嘅路徑）原相對位置：
            // 舊版淨存可見嗰批，拖一次專輯就消失晒其餘讚好。
            _likedOrder = MergeVisibleOrder(_likedOrder,
                _visible.Select(t => t.Path).ToList());
            _navOrder = new List<string>(_likedOrder);
            SaveLikedFiles();
        }
        _queue = new List<Track>(_visible);
        SaveNativeLibrary();
        RefreshMainView();
        StatusText.Text = $"已移動專輯：{block.Album}（{block.Tracks.Count} 首）";
    }
}
