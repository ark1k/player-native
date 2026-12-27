using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
//     其餘頁拖去主清單 → 入庫（保留落點插入位置）。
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
                    var pl = _playlists.FirstOrDefault(
                        p => p.Name == _navTitle);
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
        ShowFileDropHighlight(ResolveFileDropTarget(e));
    }

    private void FileDrop_PreviewDragLeave(object sender, DragEventArgs e)
    {
        if (!TryGetFileDropPaths(e, out _)) return;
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
        if (!TryGetFileDropPaths(e, out string[] paths))
            return; // 內部拖歌：交返 TrackList_Drop
        e.Handled = true;
        _fileDropClearTimer?.Stop();
        // 目標同落點喺 await 前定好（之後版面/導覽可能已變）。
        var target = ResolveFileDropTarget(e);
        int insertAt = target.Kind == "library" && target.FromMainList
            ? FileDropInsertIndex(e)
            : -1;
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
                        target.PlaylistId, candidates.ToArray());
                    break;
                case "liked":
                    await AddPathsToLikedAsync(candidates.ToArray());
                    break;
                default:
                    await AddPathsToLibraryAsync(candidates, insertAt);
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

    // 主清單入庫落點：拖去邊首就插喺佢前面（專輯分組拖去專輯
    // 區塊就插喺該專輯第一首前面）；空白位就加到尾。
    private int FileDropInsertIndex(DragEventArgs e)
    {
        DependencyObject? cur = e.OriginalSource as DependencyObject;
        while (cur != null && cur != this)
        {
            if (cur is FrameworkElement fe)
            {
                if (fe.DataContext is Track t)
                {
                    int i = _all.IndexOf(t);
                    if (i >= 0) return i;
                }
                else if (fe.DataContext is AlbumBlock block
                    && block.Tracks.Count > 0)
                {
                    int i = _all.IndexOf(block.Tracks[0]);
                    if (i >= 0) return i;
                }
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return _all.Count;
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
