using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shell;

namespace MusicPlayerNative;

// 加入播放清單選擇面板：照舊版 sheet——搜尋清單、即時建立
// 新清單、撳清單即加入/移除，綠色剔號=全部已在清單、半剔=
// 多選只有部分在清單（撳一下補齊）、空圈=未加入。之前原生版
// 得右鍵子選單逐個名，冇剔號睇唔出邊個已加、加咗冇得喺同一
// 處移除、冇搜尋，係「未做好」嗰部分。覆蓋彈窗同歌詞編輯器
// 一樣：全窗遮罩＋置中圓角卡，音樂照播。
public partial class MainWindow
{
    private Grid? _playlistPickerOverlay;
    private Action? _closePlaylistPicker;

    // 專輯標題/封面右鍵嘅成批目標（右鍵選單共用 ContextTracks）。
    internal List<Track>? _contextAlbumTracks;

    private void OpenAddToPlaylistPicker(List<Track> tracks)
    {
        if (_playlistPickerOverlay != null) return;
        // 去重保序：同一首唔好計兩次剔號。
        var targets = new List<Track>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tracks)
            if (seen.Add(t.Path)) targets.Add(t);
        if (targets.Count == 0) return;
        var previousFocus = Keyboard.FocusedElement;

        var title = new TextBlock
        {
            Text = "加入播放清單", FontSize = 17,
            FontWeight = FontWeights.SemiBold,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var subtitle = new TextBlock
        {
            Text = targets.Count == 1
                ? targets[0].Title
                : $"已選取 {targets.Count} 首歌曲",
            FontSize = 12.5, Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        subtitle.SetResourceReference(
            TextBlock.ForegroundProperty, "MutedBrush");
        var closeBtn = new Button
        {
            Content = "✕", Width = 32, Height = 32, FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent, Cursor = Cursors.Hand,
        };
        closeBtn.SetResourceReference(
            Button.ForegroundProperty, "MutedBrush");

        var search = new TextBox
        {
            FontSize = 13.5, Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 14, 0, 0), BorderThickness = new Thickness(1),
        };
        search.SetResourceReference(TextBox.BackgroundProperty, "InputBrush");
        search.SetResourceReference(TextBox.ForegroundProperty, "TextBrush");
        search.SetResourceReference(TextBox.BorderBrushProperty, "BorderBrush");
        search.SetResourceReference(TextBox.CaretBrushProperty, "TextBrush");

        // 新播放清單：撳掣展開輸入行，Enter/建立即建並加入目標。
        var newBtn = new Button
        {
            Content = "＋ 新播放清單", FontSize = 13.5, Height = 40,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(0, 10, 0, 0),
            BorderThickness = new Thickness(1), Cursor = Cursors.Hand,
        };
        newBtn.SetResourceReference(Button.BackgroundProperty, "InputBrush");
        newBtn.SetResourceReference(Button.ForegroundProperty, "TextBrush");
        newBtn.SetResourceReference(Button.BorderBrushProperty, "BorderBrush");
        var newName = new TextBox
        {
            FontSize = 13.5, Padding = new Thickness(12, 8, 12, 8),
            BorderThickness = new Thickness(1),
        };
        newName.SetResourceReference(TextBox.BackgroundProperty, "InputBrush");
        newName.SetResourceReference(TextBox.ForegroundProperty, "TextBrush");
        newName.SetResourceReference(TextBox.BorderBrushProperty, "BorderBrush");
        newName.SetResourceReference(TextBox.CaretBrushProperty, "TextBrush");
        var createBtn = new Button
        {
            Content = "建立", FontSize = 13.5, Height = 38,
            Padding = new Thickness(16, 0, 16, 0),
            Margin = new Thickness(8, 0, 0, 0),
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
        };
        createBtn.SetResourceReference(Button.BackgroundProperty, "AccentBrush");
        createBtn.SetResourceReference(Button.ForegroundProperty, "OnAccentBrush");
        var newRow = new Grid
        {
            Margin = new Thickness(0, 10, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        newRow.ColumnDefinitions.Add(new ColumnDefinition());
        newRow.ColumnDefinitions.Add(
            new ColumnDefinition { Width = GridLength.Auto });
        newRow.Children.Add(newName);
        Grid.SetColumn(createBtn, 1);
        newRow.Children.Add(createBtn);

        var listPanel = new StackPanel();
        var listScroll = new ScrollViewer
        {
            Content = listPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 10, 0, 0),
        };

        var panel = new DockPanel { Margin = new Thickness(20, 18, 20, 16) };
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(
            new ColumnDefinition { Width = GridLength.Auto });
        var headText = new StackPanel();
        headText.Children.Add(title);
        headText.Children.Add(subtitle);
        head.Children.Add(headText);
        Grid.SetColumn(closeBtn, 1);
        head.Children.Add(closeBtn);
        DockPanel.SetDock(head, Dock.Top);
        panel.Children.Add(head);
        DockPanel.SetDock(search, Dock.Top);
        panel.Children.Add(search);
        DockPanel.SetDock(newBtn, Dock.Top);
        panel.Children.Add(newBtn);
        DockPanel.SetDock(newRow, Dock.Top);
        panel.Children.Add(newRow);
        panel.Children.Add(listScroll);

        var cardShift = new TranslateTransform(0, 10);
        var card = new Border
        {
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = cardShift,
            Effect = new DropShadowEffect
            {
                BlurRadius = 40, ShadowDepth = 8, Opacity = 0.45,
            },
            Child = panel,
        };
        card.SetResourceReference(Border.BackgroundProperty, "BaseBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        WindowChrome.SetIsHitTestVisibleInChrome(card, true);

        var backdrop = new SolidColorBrush(
            Color.FromArgb(0x99, 0x04, 0x02, 0x0C));
        backdrop.Freeze();
        var overlay = new Grid { Background = backdrop, Opacity = 0 };
        overlay.Children.Add(card);
        Grid.SetRowSpan(overlay,
            Math.Max(1, RootGrid.RowDefinitions.Count));
        Grid.SetColumnSpan(overlay,
            Math.Max(1, RootGrid.ColumnDefinitions.Count));
        Panel.SetZIndex(overlay, 1001); // 歌詞彈窗之上都開到
        RootGrid.Children.Add(overlay);
        _playlistPickerOverlay = overlay;

        void SizeCard()
        {
            double w = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 900;
            double h = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : 640;
            card.Width = Math.Max(320, Math.Min(440, w * 0.94));
            card.Height = Math.Max(360, Math.Min(620, h * 0.88));
        }
        SizeCard();
        SizeChangedEventHandler onRootSizeChanged = (_, _) => SizeCard();
        RootGrid.SizeChanged += onRootSizeChanged;

        bool closing = false;
        void CloseOverlay()
        {
            if (closing) return;
            closing = true;
            RootGrid.SizeChanged -= onRootSizeChanged;
            void Remove()
            {
                RootGrid.Children.Remove(overlay);
                if (_playlistPickerOverlay == overlay)
                {
                    _playlistPickerOverlay = null;
                    _closePlaylistPicker = null;
                }
                previousFocus?.Focus();
            }
            if (!Motion.Enabled)
            {
                overlay.BeginAnimation(OpacityProperty, null);
                Remove();
                return;
            }
            // 淡出期間保留 hit-test：舊版即刻熄，點擊穿透去
            // 下面清單/掣，關彈窗嗰下順手撳中其他嘢。
            Motion.AnimateDouble(overlay, OpacityProperty, null, 0, 180,
                completed: Remove);
        }
        _closePlaylistPicker = CloseOverlay;
        closeBtn.Click += (_, _) => CloseOverlay();
        overlay.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == overlay) CloseOverlay();
        };

        // 剔號：全部在=綠實心剔、部分在=綠圈橫線、未在=空圈。
        FrameworkElement CheckMark(int inCount)
        {
            bool all = inCount == targets.Count;
            bool some = inCount > 0 && !all;
            var circle = new System.Windows.Shapes.Ellipse
            {
                Width = 24, Height = 24,
            };
            if (all)
            {
                circle.Fill = new SolidColorBrush(
                    Color.FromRgb(0x2F, 0xBF, 0x71));
            }
            else
            {
                circle.Stroke = some
                    ? new SolidColorBrush(Color.FromRgb(0x2F, 0xBF, 0x71))
                    : (Brush)FindResource("FaintBrush");
                circle.StrokeThickness = 1.8;
                circle.Fill = Brushes.Transparent;
            }
            var grid = new Grid
            {
                Width = 24, Height = 24,
                VerticalAlignment = VerticalAlignment.Center,
            };
            grid.Children.Add(circle);
            if (all || some)
            {
                var mark = new TextBlock
                {
                    Text = all ? "✓" : "–",
                    FontSize = all ? 14 : 16,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = all
                        ? Brushes.White
                        : new SolidColorBrush(
                            Color.FromRgb(0x2F, 0xBF, 0x71)),
                };
                grid.Children.Add(mark);
            }
            return grid;
        }

        Button PlaylistRow(FrameworkElement icon, string name,
            int count, int inCount, Action onClick)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(46) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(
                new ColumnDefinition { Width = GridLength.Auto });
            icon.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(icon);
            var meta = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
            };
            var nameText = new TextBlock
            {
                Text = name, FontSize = 14,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            nameText.SetResourceReference(
                TextBlock.ForegroundProperty, "TextBrush");
            var countText = new TextBlock
            {
                Text = $"{count:N0} 首歌曲", FontSize = 12,
                Margin = new Thickness(0, 2, 0, 0),
            };
            countText.SetResourceReference(
                TextBlock.ForegroundProperty, "MutedBrush");
            meta.Children.Add(nameText);
            meta.Children.Add(countText);
            Grid.SetColumn(meta, 1);
            row.Children.Add(meta);
            var check = CheckMark(inCount);
            Grid.SetColumn(check, 2);
            row.Children.Add(check);
            var btn = new Button
            {
                Content = row, Height = 56,
                Padding = new Thickness(10, 0, 12, 0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, Cursor = Cursors.Hand,
            };
            btn.Click += (_, _) => onClick();
            return btn;
        }

        void RefreshAfterChange(string? playlistId, bool liked)
        {
            BuildPlaylistNav();
            if (liked && _navKind == "liked")
            {
                _navOrder = new List<string>(_likedOrder);
                _queue = NavTracks();
                if (_shuffle) SyncShuffleQueue(syncBaseMembership: true);
                InvalidateGaplessPreload();
                RefreshQueuePanel();
                ApplyFilter();
            }
            else if (playlistId != null && _navKind == "playlist")
            {
                var pl = _playlists.FirstOrDefault(p => p.Id == playlistId);
                if (pl.Id != null && _navPlaylistId == pl.Id)
                {
                    _navOrder = new List<string>(pl.Paths);
                    _queue = NavTracks();
                    if (_shuffle) SyncShuffleQueue(syncBaseMembership: true);
                    InvalidateGaplessPreload();
                    RefreshQueuePanel();
                    ApplyFilter();
                }
            }
        }

        void TogglePlaylist(string id)
        {
            int i = _playlists.FindIndex(p => p.Id == id);
            if (i < 0) return;
            var paths = _playlists[i].Paths;
            var have = new HashSet<string>(paths,
                StringComparer.OrdinalIgnoreCase);
            int inCount = targets.Count(t => have.Contains(t.Path));
            string msg;
            if (inCount == targets.Count)
            {
                var rm = new HashSet<string>(
                    targets.Select(t => t.Path),
                    StringComparer.OrdinalIgnoreCase);
                paths.RemoveAll(p => rm.Contains(p));
                msg = targets.Count > 1
                    ? $"已從播放清單「{_playlists[i].Name}」移除 {targets.Count} 首歌曲"
                    : $"已從播放清單「{_playlists[i].Name}」移除";
            }
            else
            {
                int added = 0;
                foreach (var t in targets)
                    if (have.Add(t.Path)) { paths.Add(t.Path); added++; }
                msg = targets.Count > 1
                    ? $"已將 {added} 首歌曲加入播放清單「{_playlists[i].Name}」"
                    : $"已加入播放清單「{_playlists[i].Name}」";
            }
            bool ok = SaveNativePlaylists();
            RefreshAfterChange(id, liked: false);
            ReportSaveResult(ok, msg);
            RenderList();
        }

        void ToggleLikedBatch()
        {
            int inCount = targets.Count(t => t.IsLiked);
            bool remove = inCount == targets.Count;
            foreach (var t in targets)
            {
                t.IsLiked = !remove;
                if (remove)
                {
                    _likedAdded.Remove(t.Path);
                    _likedRemoved.Add(t.Path);
                    _likedOrder.RemoveAll(p => string.Equals(
                        p, t.Path, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    _likedRemoved.Remove(t.Path);
                    _likedAdded.Add(t.Path);
                    if (!_likedOrder.Contains(t.Path,
                            StringComparer.OrdinalIgnoreCase))
                        _likedOrder.Add(t.Path);
                }
            }
            SaveLikedFiles();
            UpdateNowHeart();
            RefreshAfterChange(null, liked: true);
            StatusText.Text = remove
                ? targets.Count > 1
                    ? $"已從「讚好過的歌曲」移除 {targets.Count} 首歌曲"
                    : "已從「讚好過的歌曲」移除"
                : targets.Count > 1
                    ? $"已將 {targets.Count - inCount} 首歌曲加入「讚好過的歌曲」"
                    : "已加入「讚好過的歌曲」";
            RenderList();
        }

        void RenderList()
        {
            double keepScroll = listScroll.VerticalOffset;
            listPanel.Children.Clear();
            string q = search.Text.Trim();
            bool Match(string name) => q.Length == 0
                || name.Contains(q, StringComparison.OrdinalIgnoreCase);
            int shown = 0;
            if (Match("讚好過的歌曲"))
            {
                shown++;
                listPanel.Children.Add(PlaylistRow(
                    LikedSidebarIcon(), "讚好過的歌曲",
                    _likedOrder.Count,
                    targets.Count(t => t.IsLiked),
                    ToggleLikedBatch));
            }
            string? legacyLikedId = LegacyLikedPlaylist()?.Id;
            foreach (var pl in _playlists.Where(p => p.Id != legacyLikedId))
            {
                if (!Match(pl.Name)) continue;
                shown++;
                var have = new HashSet<string>(pl.Paths,
                    StringComparer.OrdinalIgnoreCase);
                FrameworkElement? icon = null;
                string? plCover = PlaylistCoverPath(pl.Id);
                if (plCover != null)
                {
                    try
                    {
                        icon = new Border
                        {
                            Width = 34, Height = 34,
                            CornerRadius = new CornerRadius(9),
                            ClipToBounds = true,
                            Child = new Image
                            {
                                Source = LoadBitmap(plCover, 68),
                                Stretch = Stretch.UniformToFill,
                            },
                        };
                    }
                    catch { icon = null; }
                }
                if (icon == null)
                {
                    if (_byPath == null)
                    {
                        _byPath = new Dictionary<string, Track>(
                            StringComparer.OrdinalIgnoreCase);
                        foreach (var t in _all) _byPath.TryAdd(t.Path, t);
                    }
                    var plTracks = pl.Paths
                        .Select(path => _byPath.TryGetValue(path, out var t)
                            ? t : null)
                        .Where(t => t != null).Cast<Track>().ToList();
                    icon = plTracks.Count > 0
                        ? BuildCollage(plTracks, 34)
                        : EmptyPlaylistIcon();
                }
                string id = pl.Id;
                listPanel.Children.Add(PlaylistRow(
                    icon, pl.Name, pl.Paths.Count,
                    targets.Count(t => have.Contains(t.Path)),
                    () => TogglePlaylist(id)));
            }
            if (shown == 0)
            {
                var empty = new TextBlock
                {
                    Text = _playlists.Count(p => p.Id != legacyLikedId) == 0
                        ? "尚未建立任何播放清單。點擊上方「新播放清單」即可建立，並將歌曲加入。"
                        : "沒有符合搜尋的播放清單。",
                    FontSize = 13, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(4, 16, 4, 0),
                };
                empty.SetResourceReference(
                    TextBlock.ForegroundProperty, "MutedBrush");
                listPanel.Children.Add(empty);
            }
            // 重砌後還原捲動，唔好撳一下跳返頂。
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background,
                () => listScroll.ScrollToVerticalOffset(keepScroll));
        }

        search.TextChanged += (_, _) => RenderList();
        newBtn.Click += (_, _) =>
        {
            newRow.Visibility = Visibility.Visible;
            newBtn.Visibility = Visibility.Collapsed;
            newName.Focus();
        };
        void CreateAndAdd()
        {
            string name = newName.Text.Trim();
            if (name.Length == 0) { newName.Focus(); return; }
            string id = Guid.NewGuid().ToString("N");
            _playlists.Add((id, name,
                targets.Select(t => t.Path).ToList()));
            bool ok = SaveNativePlaylists();
            RefreshAfterChange(id, liked: false);
            ReportSaveResult(ok, targets.Count > 1
                ? $"已建立播放清單「{name}」並加入 {targets.Count} 首歌曲"
                : $"已建立播放清單「{name}」並加入歌曲");
            newName.Text = "";
            newRow.Visibility = Visibility.Collapsed;
            newBtn.Visibility = Visibility.Visible;
            search.Text = "";
            RenderList();
        }
        createBtn.Click += (_, _) => CreateAndAdd();
        newName.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { CreateAndAdd(); e.Handled = true; }
        };

        RenderList();
        if (Motion.Enabled)
        {
            Motion.AnimateDouble(overlay, OpacityProperty, 0, 1, 180);
            Motion.AnimateDouble(cardShift,
                TranslateTransform.YProperty, 10, 0, 220);
        }
        else
        {
            overlay.Opacity = 1;
            cardShift.Y = 0;
        }
        search.Focus();
    }

    // 佇列行「＋」：加入播放清單（照舊版全屏接下來播放）。
    private void QueueAddToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.DataContext is QueueItem item)
            OpenAddToPlaylistPicker(new List<Track> { item.Track });
        e.Handled = true;
    }

    // 專輯封面右鍵：成張專輯加入播放清單。目標攞法同隔籬
    // 「下載內嵌封面原圖」一致：先靠 PlacementTarget（封面
    // 掣本身，Tag/DataContext 都係而家嗰張專輯），唔好淨靠
    // MenuItem.DataContext——ContextMenu 唔喺視覺樹，
    // DataContext 未必繼承到，專輯區塊回收重用之後仲可能
    // 係上一張專輯，撳落靜默冇反應或者加錯成張專輯。
    private void AlbumCoverAddToPlaylist_Click(
        object sender, RoutedEventArgs e)
    {
        AlbumBlock? block = null;
        if (sender is MenuItem mi)
        {
            if (mi.Parent is ContextMenu menu
                && menu.PlacementTarget is FrameworkElement target)
                block = (target as Button)?.Tag as AlbumBlock
                    ?? target.DataContext as AlbumBlock;
            block ??= mi.DataContext as AlbumBlock;
        }
        if (block != null)
            OpenAddToPlaylistPicker(new List<Track>(block.Tracks));
    }

    // 分組撳專輯標題：select 曬入面歌（照舊版），之後右鍵
    // 加入播放清單/佇列成批操作。Ctrl 撳=加/減成張專輯；
    // Shift 撳另一張專輯=由錨點段連到呢張專輯之間全部選
    // （之前撳專輯 select 完，Shift 撳其他專輯會清走晒）。
    private void AlbumHeader_MouseLeftButtonDown(
        object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe
            || fe.DataContext is not AlbumBlock block)
            return;
        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;
        if (shift && block.Tracks.Count > 0
            && TrySelectShiftRange(block.Tracks[0],
                block.Tracks[^1], ctrl))
        {
            StatusText.Text =
                $"已選取 {TrackList.SelectedItems.Count} 首歌曲";
            _pendingBlankClear = false;
            AlbumList.Focus();
            e.Handled = true;
            return;
        }
        bool allSelected = block.Tracks.Count > 0 && block.Tracks.All(
            t => TrackList.SelectedItems.Contains(t));
        if (ctrl && allSelected)
        {
            foreach (var t in block.Tracks)
                TrackList.SelectedItems.Remove(t);
            // 取消選取唔郁錨點：唔好 Shift 一撳又選返呢張。
        }
        else
        {
            BatchSelectTracks(block.Tracks, clearFirst: !ctrl);
            // 成張專輯做錨點段，之後 Shift 撳其他歌/專輯
            // 連埋成張專輯一齊範圍選。
            SetSelectionAnchor(block.Tracks.FirstOrDefault(),
                block.Tracks.LastOrDefault());
        }
        SyncMultiSelectedVisual();
        _pendingBlankClear = false;
        AlbumList.Focus(); // 鍵盤跟返清單，唔好打字入咗搜尋框
        StatusText.Text = ctrl && allSelected
            ? $"已取消選取專輯「{block.Album}」"
            : $"已選取專輯「{block.Album}」共 {block.Tracks.Count} 首歌曲";
        e.Handled = true;
    }
}
