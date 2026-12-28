using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MusicPlayerNative;

// 拉檔真接通：外部檔案/資料夾拖放統一喺視窗 Preview 階段攔截。
//
// 舊版根源：window 有 DragOver/Drop 入音樂庫，但 TrackList（最大
// 面積）自己嘅 DragOver 對非 List<Track> 數據 set Effects=None +
// Handled，拖去主清單俾拒絕；AlbumList 同側欄行又冇 AllowDrop，
// 變成「拉檔半做」。而家 PreviewDragOver/PreviewDrop 喺目標控件
// 收到事件之前先處理 FileDrop：
//   - 拖去側欄清單行 → 入庫 + 入嗰個清單；讚好行 → 入庫 + 讚好。
//   - 清單頁拖去主清單 → 入目前清單；讚好頁拖去主清單 → 入讚好；
//     其餘頁拖去主清單 → 入庫。主清單（讚好頁除外）照舊版揀
//     插入位置：清單逐首上下半判定、專輯分組貼專輯組邊界
//     （未知專輯/歌手逐首）、插入線+錨點讓開±4px、中線±7px
//     死區、邊緣56px自動捲（2–14px/幀按深入程度加速）；
//     放手新歌同已在庫嘅拖入歌一齊搬去落點並存檔。讚好照
//     舊版唔行落點插入，一律加到尾。
//   - 其他任何位置（包括搜尋框/設定輸入框上面）→ 入庫，路徑唔會
//     塞入文字框（Preview 已 Handled，文字框收唔到）。
// 內部拖歌排序用 List<Track>、冇 FileDrop，呢度完全唔攔，
// TrackList 原有 DragOver/Drop 照常行。檔案唔複製，只入庫引用
// 原路徑（AddPathsToLibraryAsync 本身行為）。
public partial class MainWindow
{
    private bool _fileDropReady;
    private Border? _fileDropOverlay;
    private Border? _fileDropChip;
    private TextBlock? _fileDropLabel;
    private string _fileDropHighlightKey = "";
    private DispatcherTimer? _fileDropClearTimer;
    // 非音樂檔提示顯示前嘅狀態文字，拖走/取消時還原（冇俾其他
    // 訊息蓋過先還原，唔好搶走播放狀態）。
    private string? _fileDropStatusBefore;
    private const string FileDropNonMusicHint =
        "已忽略：拖入的不是音樂檔案或資料夾";
    // DragOver 連續觸發，分類結果按路徑陣列快取，唔好每次 stat 晒。
    private string[]? _fileDropCachedPaths;
    private (List<string> Candidates, List<string> Folders, int Ignored)
        _fileDropCachedClass;

    private sealed class FileDropTarget
    {
        public string Kind = "library"; // library / playlist / liked
        public string? PlaylistId;
        public string Label = "加入音樂庫";
        public FrameworkElement? Highlight; // null = 成個視窗
        public bool FromMainList;
    }

    // 拖入落點（舊版 __dropInsert）：錨點歌路徑 + 之前/之後。
    private sealed class FileDropInsert
    {
        public string AnchorPath = "";
        public bool After;
        public double LineY;
        public double LineLeft = -1;
        public double LineRight = -1;
        public FrameworkElement? AnchorEl;
        public string AnchorKey = ""; // 讓開元素身份（回收核對）
        public double AnchorShift;
    }

    private FileDropInsert? _fileDropInsert;
    private DragInsertAdorner? _fileDropAdorner;
    private ListBox? _fileDropAdornerList;
    private double _fileDropLineShown = double.NaN;
    private DispatcherTimer? _fileDropTimer;
    private ListBox? _fileDropList;
    private Point _fileDropPos;
    private FrameworkElement? _fileDropShiftEl;
    private string _fileDropShiftKey = "";
    private double _fileDropShift;

    private void InitFileDrop()
    {
        if (_fileDropReady) return;
        _fileDropReady = true;
        AllowDrop = true;
        PreviewDragOver += FileDrop_PreviewDragOver;
        PreviewDragLeave += FileDrop_PreviewDragLeave;
        PreviewDrop += FileDrop_PreviewDrop;
    }

    private static bool TryGetFileDropPaths(DragEventArgs e,
        out string[] paths)
    {
        paths = Array.Empty<string>();
        try
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return false;
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] p
                || p.Length == 0)
                return false;
            paths = p;
            return true;
        }
        catch { return false; } // 怪格式當冇 FileDrop，唔阻其他拖動
    }

    // 分類：資料夾、音樂檔、.cue 先係候選；其餘（非音樂檔、唔存在
    // 嘅路徑）計入忽略數，drop 後狀態列提示。資料夾入面有冇音樂
    // 交俾 AddPathsToLibraryAsync 掃，呢度唔預掃（唔好掃兩次）。
    private (List<string> Candidates, List<string> Folders, int Ignored)
        ClassifyFileDropPaths(string[] paths)
    {
        if (ReferenceEquals(paths, _fileDropCachedPaths))
            return _fileDropCachedClass;
        var candidates = new List<string>();
        var folders = new List<string>();
        int ignored = 0;
        foreach (string p in paths)
        {
            if (Directory.Exists(p))
            {
                candidates.Add(p);
                folders.Add(p);
            }
            else if (File.Exists(p)
                && (AudioExts.Contains(
                        Path.GetExtension(p).ToLowerInvariant())
                    || LibraryMgmt.IsCuePath(p)))
                candidates.Add(p);
            else
                ignored++;
        }
        _fileDropCachedPaths = paths;
        _fileDropCachedClass = (candidates, folders, ignored);
        return _fileDropCachedClass;
    }

    private FileDropTarget ResolveFileDropTarget(DragEventArgs e)
    {
        DependencyObject? cur = e.OriginalSource as DependencyObject;
        while (cur != null && cur != this)
        {
            // 側欄清單行：MakeSidebarRow 將 drop 目標 Id 放 DataContext
            // （"liked" 或清單 Id），Tag 仍然係名稱俾選中底色用。
            if (cur is Button btn && btn.Parent == PlaylistPanel)
            {
                string? dropId = btn.DataContext as string;
                if (dropId == "liked"
                    || (dropId == null
                        && PlaylistPanel.Children.IndexOf(btn) == 0))
                    return new FileDropTarget
                    {
                        Kind = "liked",
                        Label = "加入「讚好過的歌曲」",
                        Highlight = btn,
                    };
                var pl = dropId != null
                    ? _playlists.FirstOrDefault(p => p.Id == dropId)
                    : _playlists.FirstOrDefault(
                        p => p.Name == (btn.Tag as string));
                if (pl.Id != null)
                    return new FileDropTarget
                    {
                        Kind = "playlist",
                        PlaylistId = pl.Id,
                        Label = $"加入「{pl.Name}」",
                        Highlight = btn,
                    };
                return new FileDropTarget { Highlight = btn };
            }
            if (cur == NavAllButton)
                return new FileDropTarget
                {
                    Highlight = NavAllButton,
                };
            if (cur == TrackList || cur == AlbumList)
            {
                var list = (FrameworkElement)cur;
                if (_navKind == "liked")
                    return new FileDropTarget
                    {
                        Kind = "liked",
                        Label = "加入「讚好過的歌曲」",
                        Highlight = list,
                        FromMainList = true,
                    };
                if (_navKind == "playlist")
                {
                    var pl = CurrentPlaylist();
                    if (pl.Id != null)
                        return new FileDropTarget
                        {
                            Kind = "playlist",
                            PlaylistId = pl.Id,
                            Label = $"加入「{pl.Name}」",
                            Highlight = list,
                            FromMainList = true,
                        };
                }
                return new FileDropTarget
                {
                    Highlight = list,
                    FromMainList = true,
                };
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        // 視窗其他任何位置：入音樂庫。
        return new FileDropTarget();
    }

    private void FileDrop_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (_lyricsEditorOverlay != null || _playlistPickerOverlay != null
            || _playlistNameOverlay != null
                || _confirmOverlay != null)
        {
            // 歌詞編輯覆蓋彈窗開住：唔俾拖檔入庫喺彈窗底下發生。
            if (TryGetFileDropPaths(e, out _))
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
            }
            return;
        }
        if (!TryGetFileDropPaths(e, out string[] paths))
            return; // 內部拖歌等非 FileDrop：完全唔掂
        _fileDropClearTimer?.Stop();
        var (candidates, _, _) = ClassifyFileDropPaths(paths);
        e.Handled = true; // 唔俾目標控件（文字框/TrackList）再處理
        if (candidates.Count == 0)
        {
            // 全部非音樂：游標顯示唔俾放、唔高亮、狀態列提示；
            // Effects=None 令 Drop 唔觸發，所以提示喺呢度出。
            e.Effects = DragDropEffects.None;
            ClearFileDropHighlight(restoreStatus: false);
            if (_fileDropStatusBefore == null
                && StatusText.Text != FileDropNonMusicHint)
                _fileDropStatusBefore = StatusText.Text;
            StatusText.Text = FileDropNonMusicHint;
            return;
        }
        RestoreFileDropStatusHint();
        e.Effects = DragDropEffects.Copy;
        var target = ResolveFileDropTarget(e);
        ShowFileDropHighlight(target);
        UpdateFileDropInsert(e, target);
    }

    private void FileDrop_PreviewDragLeave(object sender, DragEventArgs e)
    {
        if (!TryGetFileDropPaths(e, out _)) return;
        _fileDropTimer?.Stop(); // 離開/取消唔好再邊緣捲，DragOver 會重啟
        // 入子元素都會觸發 DragLeave（tunnel 逐層），唔可以即刻收
        // 高亮，否則逐行閃爍。真係離開視窗即刻收；喺視窗入面就
        // 延遲收，期間有 DragOver（轉子元素/郁動）即取消——撳 Esc
        // 取消拖動嗰陣冇後續 DragOver，延遲到時自然還原。
        Point pos = e.GetPosition(this);
        if (pos.X < 0 || pos.Y < 0
            || pos.X > ActualWidth || pos.Y > ActualHeight)
        {
            ClearFileDropHighlight(restoreStatus: true);
            return;
        }
        if (_fileDropClearTimer == null)
        {
            _fileDropClearTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(90),
            };
            _fileDropClearTimer.Tick += (_, _) =>
            {
                _fileDropClearTimer?.Stop();
                ClearFileDropHighlight(restoreStatus: true);
            };
        }
        _fileDropClearTimer.Stop();
        _fileDropClearTimer.Start();
    }

    private async void FileDrop_PreviewDrop(object sender, DragEventArgs e)
    {
        if (_lyricsEditorOverlay != null || _playlistPickerOverlay != null
            || _playlistNameOverlay != null
                || _confirmOverlay != null)
        {
            if (TryGetFileDropPaths(e, out _))
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
            }
            return;
        }
        if (!TryGetFileDropPaths(e, out string[] paths))
            return; // 內部拖歌：交返 TrackList_Drop
        e.Handled = true;
        _fileDropClearTimer?.Stop();
        // 目標同落點喺 await 前定好（之後版面/導覽可能已變）；
        // 放手座標作準，覆蓋最後一次 DragOver（照舊版）。
        var target = ResolveFileDropTarget(e);
        UpdateFileDropInsert(e, target);
        var insert = _fileDropInsert;
        ClearFileDropHighlight(restoreStatus: true);
        var (candidates, folders, ignored) =
            ClassifyFileDropPaths(paths);
        if (candidates.Count == 0)
        {
            e.Effects = DragDropEffects.None;
            StatusText.Text = FileDropNonMusicHint;
            return;
        }
        e.Effects = DragDropEffects.Copy;
        // 拖入資料夾記低做已知掃描資料夾（跟「加入資料夾」一致），
        // 之後自動掃描/重新整理跟到；檔案本身唔複製。
        foreach (string folder in folders)
        {
            // 記唔到掃描資料夾唔好阻住入歌本身。
            try { RememberScanFolder(folder); } catch { }
        }
        try
        {
            switch (target.Kind)
            {
                case "playlist" when target.PlaylistId != null:
                    await AddPathsToPlaylistAsync(
                        target.PlaylistId, candidates.ToArray(),
                        insert?.AnchorPath, insert?.After ?? false);
                    break;
                case "liked":
                    await AddPathsToLikedAsync(candidates.ToArray());
                    break;
                default:
                    var beforePaths = LibraryPathSnapshot();
                    await AddPathsToLibraryAsync(candidates);
                    if (insert != null)
                        ApplyFileDropInsertToLibrary(
                            candidates, beforePaths, insert);
                    break;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"加入失敗：{ex.Message}";
            return;
        }
        if (ignored > 0)
            StatusText.Text += $"（已忽略 {ignored} 個非音樂檔案）";
        else if (folders.Count > 0
            && StatusText.Text.StartsWith("沒有新歌曲加入",
                StringComparison.Ordinal))
            // 資料夾入面冇音樂同已在庫都係零新增，講清楚兩種可能，
            // 唔好誤導以為拖放冇反應。
            StatusText.Text =
                "沒有新歌曲加入（已在音樂庫中，或資料夾內沒有音樂檔案）";
    }

    // ---------- 拖入落點（照舊版 computeDropInsert） ----------
    // 主清單先有落點；讚好頁照舊版唔行（加到尾）。清單逐首：
    // 指標喺行上半插之前、下半插之後；專輯分組貼組邊界（組
    // 上半成組之前、下半之後，插入線橫跨成組），未知專輯/歌手
    // 唔係真組，逐首對位。指標喺行/組之間空隙搵最近嗰行/組
    // 貼邊，唔當放最尾；清單空白尾段就錨最後一行之後。
    private void UpdateFileDropInsert(DragEventArgs e,
        FileDropTarget target)
    {
        if (!target.FromMainList || target.Kind == "liked"
            || target.Highlight is not ListBox list)
        {
            ClearFileDropInsert();
            return;
        }
        _fileDropList = list;
        _fileDropPos = e.GetPosition(list);
        ComputeFileDropInsert(snapLine: false);
        _fileDropTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(16), DispatcherPriority.Render,
            (_, _) => FileDropTimer_Tick(), Dispatcher);
        _fileDropTimer.Start();
    }

    // 邊緣自動捲（舊版 updateDropInsert）：入 56px 邊緣按深入
    // 程度 2–14px/幀加速，唔好一入邊緣就高速捲令落點不停換。
    // DragOver 停低唔觸發都要捲，所以用 timer 逐幀行；捲動後
    // 容器回收/新實現，落點同插入線即時跟內容，唔平滑追趕。
    private void FileDropTimer_Tick()
    {
        if (_fileDropList == null || _fileDropInsert == null)
        {
            _fileDropTimer?.Stop();
            return;
        }
        bool scrolled = false;
        var sv = FindScrollViewer(_fileDropList);
        if (sv != null && sv.ScrollableHeight > 0)
        {
            double dy = 0;
            if (_fileDropPos.Y < 56)
                dy = -Math.Clamp((56 - _fileDropPos.Y) / 4, 2, 14);
            else if (_fileDropPos.Y > _fileDropList.ActualHeight - 56)
                dy = Math.Clamp(
                    (_fileDropPos.Y - (_fileDropList.ActualHeight - 56)) / 4,
                    2, 14);
            if (dy != 0)
            {
                double next = Math.Clamp(sv.VerticalOffset + dy,
                    0, sv.ScrollableHeight);
                if (Math.Abs(next - sv.VerticalOffset) > 0.01)
                {
                    sv.ScrollToVerticalOffset(next);
                    scrolled = true;
                }
            }
        }
        ComputeFileDropInsert(snapLine: scrolled);
        if (_fileDropInsert == null || _fileDropAdorner == null) return;
        _fileDropLineShown = double.IsNaN(_fileDropLineShown) || scrolled
            ? _fileDropInsert.LineY
            : _fileDropLineShown
                + (_fileDropInsert.LineY - _fileDropLineShown)
                    * Motion.FrameLerp(0.5);
        _fileDropAdorner.LineY = _fileDropLineShown;
        _fileDropAdorner.LineLeft = _fileDropInsert.LineLeft;
        _fileDropAdorner.LineRight = _fileDropInsert.LineRight;
        _fileDropAdorner.Progress = 1;
        _fileDropAdorner.InvalidateVisual();
    }

    private void ComputeFileDropInsert(bool snapLine)
    {
        var list = _fileDropList;
        if (list == null) { ClearFileDropInsert(); return; }
        var insert = list == AlbumList
            ? ComputeAlbumFileDropInsert(list, _fileDropPos)
            : ComputeTrackFileDropInsert(list, _fileDropPos);
        if (insert == null) { ClearFileDropInsert(); return; }
        _fileDropInsert = insert;
        ApplyFileDropAnchorShift(insert);
        EnsureFileDropAdorner(list);
        if (snapLine || double.IsNaN(_fileDropLineShown))
            _fileDropLineShown = insert.LineY;
        if (_fileDropAdorner != null)
        {
            _fileDropAdorner.LineY = _fileDropLineShown;
            _fileDropAdorner.LineLeft = insert.LineLeft;
            _fileDropAdorner.LineRight = insert.LineRight;
            _fileDropAdorner.Progress = 1;
            _fileDropAdorner.InvalidateVisual();
        }
    }

    // 已實現容器（虛擬化淨實現視窗附近）：逐個量實際位置，
    // 唔用 offset+估高累計（專輯拖動偏移根源）。
    private static List<(ListBoxItem Item, double Top, double Height)>
        RealizedItems(ListBox list)
    {
        var result = new List<(ListBoxItem Item, double Top, double Height)>();
        void Walk(DependencyObject node)
        {
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is ListBoxItem item && item.IsLoaded
                    && item.ActualHeight > 0)
                {
                    try
                    {
                        double top = item.TranslatePoint(
                            new Point(0, 0), list).Y;
                        result.Add((item, top, item.ActualHeight));
                    }
                    catch { /* 容器啱啱回收，跳過 */ }
                }
                Walk(child);
            }
        }
        Walk(list);
        result.Sort((a, b) => a.Top.CompareTo(b.Top));
        return result;
    }

    // 錨點讓開咗 ±4px：計落點扣返，免指標停中線附近來回跳。
    private double UnshiftedTop(FrameworkElement el, double top,
        string key)
        => el == _fileDropShiftEl && key == _fileDropShiftKey
            ? top - _fileDropShift
            : top;

    private bool FileDropAfter(double y, double top, double height,
        string anchorKey)
    {
        bool after = y > top + height / 2;
        // 中線 ±7px 死區：同一錨點保持上一邊，免震盪（舊版；
        // 專輯組以組為單位，唔好因錨點歌換咗就跳邊）。
        if (_fileDropInsert != null
            && _fileDropInsert.AnchorKey == anchorKey
            && Math.Abs(y - (top + height / 2)) <= 7)
            after = _fileDropInsert.After;
        return after;
    }

    private FileDropInsert? ComputeTrackFileDropInsert(
        ListBox list, Point pos)
    {
        var items = RealizedItems(list);
        (ListBoxItem Item, double Top, double Height)? hit = null;
        foreach (var it in items)
        {
            if (it.Item.DataContext is not Track) continue;
            hit = it;
            if (it.Top + it.Height >= pos.Y) break;
        }
        if (hit == null) return null;
        var (item, rawTop, height) = hit.Value;
        var track = (Track)item.DataContext;
        double top = UnshiftedTop(item, rawTop, track.Path);
        bool after = FileDropAfter(pos.Y, top, height, track.Path);
        return new FileDropInsert
        {
            AnchorPath = track.Path,
            After = after,
            LineY = after ? top + height : top,
            AnchorEl = item,
            AnchorKey = track.Path,
            AnchorShift = after ? -4 : 4,
        };
    }

    private FileDropInsert? ComputeAlbumFileDropInsert(
        ListBox list, Point pos)
    {
        var items = RealizedItems(list);
        (ListBoxItem Item, double Top, double Height)? hit = null;
        foreach (var it in items)
        {
            if (it.Item.DataContext is not AlbumBlock) continue;
            hit = it;
            // 組與組之間空隙容差 9px 貼最近嗰組（舊版）
            if (it.Top + it.Height >= pos.Y - 9) break;
        }
        if (hit == null) return null;
        var (item, rawTop, height) = hit.Value;
        var block = (AlbumBlock)item.DataContext;
        if (block.Tracks.Count == 0) return null;
        bool realGroup = _artistView
            ? block.Album != "未知歌手"
            : !string.IsNullOrWhiteSpace(block.Album)
                && block.Album != "未知專輯";
        if (realGroup)
        {
            double top = UnshiftedTop(item, rawTop, block.Key);
            bool after = FileDropAfter(pos.Y, top, height, block.Key);
            var anchor = after ? block.Tracks[^1] : block.Tracks[0];
            return new FileDropInsert
            {
                AnchorPath = anchor.Path,
                After = after,
                LineY = after ? top + height : top,
                AnchorEl = item,
                AnchorKey = block.Key,
                AnchorShift = after ? -4 : 4,
            };
        }
        // 未知專輯/歌手：逐首對位，插入線跟曲目行闊度（舊版）
        var rows = new List<(Border Row, Track Track, Rect Bounds)>();
        void Walk(DependencyObject node)
        {
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is Border row
                    && row.DataContext is Track t
                    && row.ActualWidth > 200
                    && row.ActualHeight is >= 35 and <= 45)
                {
                    try
                    {
                        var tl = row.TranslatePoint(new Point(0, 0), list);
                        rows.Add((row, t, new Rect(tl.X, tl.Y,
                            row.ActualWidth, row.ActualHeight)));
                    }
                    catch { }
                }
                Walk(child);
            }
        }
        Walk(item);
        if (rows.Count == 0) return null;
        rows.Sort((a, b) => a.Bounds.Top.CompareTo(b.Bounds.Top));
        var hitRow = rows[^1];
        foreach (var r in rows)
        {
            hitRow = r;
            if (r.Bounds.Bottom >= pos.Y) break;
        }
        double rowTop = UnshiftedTop(hitRow.Row, hitRow.Bounds.Top,
            hitRow.Track.Path);
        bool rowAfter = FileDropAfter(pos.Y, rowTop,
            hitRow.Bounds.Height, hitRow.Track.Path);
        return new FileDropInsert
        {
            AnchorPath = hitRow.Track.Path,
            After = rowAfter,
            LineY = rowAfter ? rowTop + hitRow.Bounds.Height : rowTop,
            LineLeft = hitRow.Bounds.Left,
            LineRight = hitRow.Bounds.Right,
            AnchorEl = hitRow.Row,
            AnchorKey = hitRow.Track.Path,
            AnchorShift = rowAfter ? -4 : 4,
        };
    }

    // 錨點行/組輕輕讓開（舊版 drop-anchor ±4px，0.18 秒滑動）
    private void ApplyFileDropAnchorShift(FileDropInsert insert)
    {
        if (insert.AnchorEl == _fileDropShiftEl
            && insert.AnchorKey == _fileDropShiftKey
            && Math.Abs(insert.AnchorShift - _fileDropShift) < 0.01)
            return;
        ClearFileDropAnchorShift(animate: true);
        if (insert.AnchorEl == null) return;
        _fileDropShiftEl = insert.AnchorEl;
        _fileDropShiftKey = insert.AnchorKey;
        _fileDropShift = insert.AnchorShift;
        if (_fileDropShiftEl.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform();
            _fileDropShiftEl.RenderTransform = tt;
        }
        Motion.AnimateDouble(tt, TranslateTransform.YProperty,
            null, _fileDropShift, 180,
            new CubicEase { EasingMode = EasingMode.EaseOut });
    }

    private void ClearFileDropAnchorShift(bool animate)
    {
        if (_fileDropShiftEl?.RenderTransform is TranslateTransform tt)
        {
            if (animate && Math.Abs(tt.Y) > 0.01)
                Motion.AnimateDouble(tt, TranslateTransform.YProperty,
                    null, 0, 180,
                    new CubicEase { EasingMode = EasingMode.EaseOut });
            else
            {
                tt.BeginAnimation(TranslateTransform.YProperty, null);
                tt.Y = 0;
            }
        }
        _fileDropShiftEl = null;
        _fileDropShiftKey = "";
        _fileDropShift = 0;
    }

    private void EnsureFileDropAdorner(ListBox list)
    {
        if (_fileDropAdorner != null && _fileDropAdornerList == list)
            return;
        RemoveFileDropAdorner();
        var layer = AdornerLayer.GetAdornerLayer(list);
        if (layer == null) return;
        _fileDropAdorner = new DragInsertAdorner(list)
        {
            Moving = new List<Track>(), // 淨插入線，唔畫幽靈卡
            AccentBrush2 = DragResource("AccentBrush", Brushes.OrangeRed),
        };
        _fileDropAdornerList = list;
        layer.Add(_fileDropAdorner);
    }

    private void RemoveFileDropAdorner()
    {
        if (_fileDropAdorner != null && _fileDropAdornerList != null)
            AdornerLayer.GetAdornerLayer(_fileDropAdornerList)
                ?.Remove(_fileDropAdorner);
        _fileDropAdorner = null;
        _fileDropAdornerList = null;
        _fileDropLineShown = double.NaN;
    }

    private void ClearFileDropInsert()
    {
        _fileDropInsert = null;
        _fileDropList = null;
        _fileDropTimer?.Stop();
        ClearFileDropAnchorShift(animate: false);
        RemoveFileDropAdorner();
    }

    // 舊版 applyDropInsert 核心：拖入嘅歌（新入庫+已在清單嘅）
    // 成批搬去錨點之前/之後；錨點本身係拖入歌就改錨去之後
    // 第一首唔係拖入嘅歌之前，冇就排尾。
    private static void MovePathsToAnchor(List<string> order,
        List<string> movingPaths, string anchorPath, bool after)
    {
        var moving = new HashSet<string>(movingPaths,
            StringComparer.OrdinalIgnoreCase);
        if (moving.Count == 0) return;
        int anchorAt = order.FindIndex(p => string.Equals(p,
            anchorPath, StringComparison.OrdinalIgnoreCase));
        string? target = null;
        bool targetAfter = false;
        if (anchorAt >= 0)
        {
            if (after && !moving.Contains(order[anchorAt]))
            {
                target = order[anchorAt];
                targetAfter = true;
            }
            else
            {
                for (int i = anchorAt; i < order.Count; i++)
                    if (!moving.Contains(order[i]))
                    { target = order[i]; break; }
            }
        }
        var movingInOrder = order.Where(moving.Contains).ToList();
        order.RemoveAll(moving.Contains);
        int at = target == null ? -1 : order.FindIndex(p =>
            string.Equals(p, target, StringComparison.OrdinalIgnoreCase));
        if (at < 0) order.AddRange(movingInOrder);
        else order.InsertRange(at + (targetAfter ? 1 : 0), movingInOrder);
    }

    // 入庫落點：搬 baseline（自訂次序本體）再套排序方式顯示；
    // 排序開住嗰陣顯示跟排序，返自訂順序就見到落點次序（舊版
    // 排序係檢視排序，落點改嘅係底層次序）。
    private void ApplyFileDropInsertToLibrary(
        List<string> candidates, HashSet<string> beforePaths,
        FileDropInsert insert)
    {
        var dropped = TracksMatchingPaths(
            candidates.ToArray(), beforePaths);
        if (dropped.Count == 0) return;
        _sortBaseline ??= new List<Track>(_all);
        var order = _sortBaseline.Select(t => t.Path).ToList();
        MovePathsToAnchor(order,
            dropped.Select(t => t.Path).ToList(),
            insert.AnchorPath, insert.After);
        var byPath = new Dictionary<string, Track>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var t in _sortBaseline) byPath.TryAdd(t.Path, t);
        var reordered = order.Where(byPath.ContainsKey)
            .Select(p => byPath[p]).ToList();
        // baseline 有而 order 冇嘅（唔應該發生）排尾，唔好唔見歌
        reordered.AddRange(_sortBaseline.Where(t => !reordered.Contains(t)));
        _sortBaseline = reordered;
        ApplySavedSortMode();
        SaveNativeLibrary();
        SaveCustomOrder();
        // 拖放加入/重排唔重新洗牌打亂已洗好 playlist：新歌
        // 排入尾，已經排好嘅隨機次序保留（全部循環先跟），
        // 即時隨機就多咗候選可以抽。目前歌喺可見
        // 清單先用可見清單做播放脈絡；搜尋緊嗰陣可見清單係
        // 子集，唔好用佢縮細隨機佇列成員。
        bool currentVisible =
            _current != null && _visible.Contains(_current);
        if (currentVisible)
            _queue = new List<Track>(_visible);
        if (_shuffle)
            SyncShuffleQueue(syncBaseMembership:
                currentVisible && SearchBox.Text.Length == 0);
        InvalidateGaplessPreload();
        RefreshQueuePanel();
        int newCount = dropped.Count(
            t => !beforePaths.Contains(t.Path));
        ApplyFilter(); // 會覆寫狀態列，下面再寫返
        StatusText.Text = newCount > 0
            ? $"已加入 {newCount} 首歌曲"
            : $"已將 {dropped.Count} 首歌曲移到指定位置";
    }

    // ---------- 拖動高亮（overlay，唔改版面尺寸） ----------
    // 一個 IsHitTestVisible=false 嘅 overlay Border 蓋喺 RootGrid
    // 最上層，用 Margin 對齊目標範圍；內容版面完全唔郁。目標冇變
    // 就唔重畫，DragOver 連續觸發都唔閃。
    private Border EnsureFileDropOverlay()
    {
        if (_fileDropOverlay != null) return _fileDropOverlay;
        _fileDropLabel = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        };
        _fileDropLabel.SetResourceReference(
            TextBlock.ForegroundProperty, "OnAccentBrush");
        _fileDropChip = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 5, 10, 5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = _fileDropLabel,
        };
        _fileDropChip.SetResourceReference(
            Border.BackgroundProperty, "AccentBrush");
        _fileDropOverlay = new Border
        {
            BorderThickness = new Thickness(2.5),
            CornerRadius = new CornerRadius(10),
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = _fileDropChip,
        };
        _fileDropOverlay.SetResourceReference(
            Border.BorderBrushProperty, "AccentBrush");
        Grid.SetRowSpan(_fileDropOverlay,
            Math.Max(1, RootGrid.RowDefinitions.Count));
        Grid.SetColumnSpan(_fileDropOverlay,
            Math.Max(1, RootGrid.ColumnDefinitions.Count));
        Panel.SetZIndex(_fileDropOverlay, 999);
        RootGrid.Children.Add(_fileDropOverlay);
        return _fileDropOverlay;
    }

    private void ShowFileDropHighlight(FileDropTarget target)
    {
        var overlay = EnsureFileDropOverlay();
        Rect rect;
        if (target.Highlight is FrameworkElement el
            && el.ActualWidth > 0 && el.ActualHeight > 0
            && el.IsVisible)
        {
            try
            {
                rect = el.TransformToAncestor(RootGrid).TransformBounds(
                    new Rect(0, 0, el.ActualWidth, el.ActualHeight));
            }
            catch
            {
                rect = new Rect(3, 3,
                    Math.Max(0, RootGrid.ActualWidth - 6),
                    Math.Max(0, RootGrid.ActualHeight - 6));
            }
        }
        else
        {
            rect = new Rect(3, 3,
                Math.Max(0, RootGrid.ActualWidth - 6),
                Math.Max(0, RootGrid.ActualHeight - 6));
        }
        string key = $"{target.Kind}|{target.PlaylistId}|{target.Label}"
            + $"|{rect.X:0}|{rect.Y:0}|{rect.Width:0}|{rect.Height:0}";
        if (key == _fileDropHighlightKey
            && overlay.Visibility == Visibility.Visible)
            return; // 同一目標：唔重畫，免閃爍
        _fileDropHighlightKey = key;
        overlay.Margin = new Thickness(
            Math.Max(0, rect.X),
            Math.Max(0, rect.Y),
            Math.Max(0, RootGrid.ActualWidth - rect.Right),
            Math.Max(0, RootGrid.ActualHeight - rect.Bottom));
        // 半透明主色底：拖動開始嗰陣按現行主題色砌，轉主題唔使跟
        // （拖動期間轉唔到主題）；邊框/標籤用資源引用即時跟色。
        if (TryFindResource("AccentBrush") is SolidColorBrush accent)
        {
            var fill = new SolidColorBrush(Color.FromArgb(
                0x1F, accent.Color.R, accent.Color.G, accent.Color.B));
            fill.Freeze();
            overlay.Background = fill;
        }
        else
        {
            overlay.Background = Brushes.Transparent;
        }
        if (_fileDropLabel != null
            && _fileDropLabel.Text != target.Label)
            _fileDropLabel.Text = target.Label;
        if (_fileDropChip != null)
            // 具體目標（清單行/主清單）標籤浮喺目標上方，唔遮內容；
            // 成窗目標就放左上角入面。
            _fileDropChip.Margin = target.Highlight == null
                ? new Thickness(12, 12, 0, 0)
                : new Thickness(0, -38, 0, 0);
        overlay.Visibility = Visibility.Visible;
    }

    private void ClearFileDropHighlight(bool restoreStatus)
    {
        ClearFileDropInsert();
        _fileDropHighlightKey = "";
        if (_fileDropOverlay != null)
            _fileDropOverlay.Visibility = Visibility.Collapsed;
        if (restoreStatus) RestoreFileDropStatusHint();
    }

    private void RestoreFileDropStatusHint()
    {
        if (_fileDropStatusBefore == null) return;
        if (StatusText.Text == FileDropNonMusicHint)
            StatusText.Text = _fileDropStatusBefore;
        _fileDropStatusBefore = null;
    }
}
