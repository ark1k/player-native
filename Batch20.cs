using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;

namespace MusicPlayerNative;

// beta1.20 後台批次整合：設定分類、排序、右鍵選單、手動佇列、
// 靜音、拖放檔案、音樂庫/清單管理入口、歌詞/外觀/Discord 細節設定。
public partial class MainWindow
{
    private readonly List<Track> _manualQueue = new();
    private double _preMuteVolume = 80;
    private bool _batch20Ready;

    private void InitBatch20()
    {
        SortBox.SelectedIndex = Math.Clamp((int)AppSettings.GetDouble("sortMode", 0), 0, 4);
        BuildCategorizedSettings();
        ShowSettingsCategory(_settingsCat);
        PlaylistPanel.LayoutUpdated += (_, _) => RestylePlaylistNav();
        RestylePlaylistNav();
        TrackList.ContextMenu = BuildTrackContextMenu();
        AlbumList.ContextMenu = BuildTrackContextMenu();
        InitEmbeddedCoverDownloadMenus();
        InitFileDrop(); // 外部檔案拖放統一處理（FileDrop.cs）
        _batch20Ready = true;
    }

    // ---------- 排序 ----------
    private void SortBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_batch20Ready || SortBox.SelectedIndex < 0) return;
        AppSettings.SetDouble("sortMode", SortBox.SelectedIndex);
        ApplySortMode();
        ApplyFilter();
    }

    private void ApplySortMode()
    {
        int mode = SortBox.SelectedIndex;
        if (mode <= 0) return;
        var sorted = mode switch
        {
            1 => _all.AsEnumerable().Reverse().ToList(), // 最近新增：載入次序尾=最新
            2 => _all.OrderBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase).ToList(),
            3 => _all.OrderBy(t => t.Artist, StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(t => t.Album, StringComparer.CurrentCultureIgnoreCase).ToList(),
            4 => _all.OrderBy(t => t.Album, StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase).ToList(),
            _ => _all.ToList(),
        };
        _all.Clear(); _all.AddRange(sorted);
        _byPath = null;
    }

    // ---------- 右鍵選單 ----------
    // 目標 = 右鍵嗰首（_contextTrack）；多選時成批操作。
    // 舊版用 SelectedItem，右鍵未選行會中錯歌；專輯分組右鍵
    // SelectedItem 係專輯唔係歌，成個選單唔郁。
    private List<Track> ContextTracks()
    {
        if (_contextAlbumTracks is { Count: > 0 })
            return new List<Track>(_contextAlbumTracks);
        var selected = TrackList.SelectedItems.Cast<Track>().ToList();
        if (_contextTrack != null && selected.Contains(_contextTrack))
            return selected;
        if (_contextTrack != null) return new List<Track> { _contextTrack };
        if (selected.Count > 0) return selected;
        // 冇右鍵目標又冇選取（空白位右鍵）就唔操作，唔好
        // 跌落播緊嗰首——用戶喺空白位開選單撳移除，唔應該
        // 移除到播緊嗰首。
        return new List<Track>();
    }

    private ContextMenu BuildTrackContextMenu()
    {
        var menu = new ContextMenu();
        // 專輯成批目標只限今次選單，閂咗清走免下次右鍵空白
        // 用返 stale 專輯加錯歌。
        menu.Closed += (_, _) => _contextAlbumTracks = null;
        MenuItem Item(string text, Action<List<Track>> act)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) =>
            {
                var tracks = ContextTracks();
                if (tracks.Count > 0) act(tracks);
            };
            return mi;
        }
        menu.Items.Add(Item("播放", ts => PlayFromVisible(ts[0])));
        menu.Items.Add(Item("新增至佇列（下一首）", ts =>
        {
            // 全部循環+隨機插入 playlist 目前位置之後，即時
            // 隨機/閂隨機入手動佇列；AddToQueueNext 分流。
            int added = AddToQueueNext(ts);
            StatusText.Text = added == 1
                ? $"已加入佇列：{ts[0].Title}"
                : $"已加入佇列 {added} 首";
        }));
        // 加入播放清單開選擇面板（搜尋/新建/剔號開關，照舊版），
        // 唔再係子選單逐個名——睇唔出邊個已加、冇得移除。
        menu.Items.Add(Item("加入播放清單…",
            ts => OpenAddToPlaylistPicker(ts)));
        menu.Items.Add(Item("釘選封面…", ts => PinCoverFor(ts[0])));
        menu.Items.Add(Item("清除釘選封面", ts => UnpinCoverFor(ts[0])));
        menu.Items.Add(Item("下載內嵌封面原圖…", ts =>
        {
            // 多選時都係下載右鍵嗰首嘅內嵌封面，唔好攞選取清單第一首。
            Track target = _contextTrack != null && ts.Contains(_contextTrack)
                ? _contextTrack : ts[0];
            _ = DownloadEmbeddedCoverAsync(target);
        }));
        menu.Items.Add(Item("開啟檔案位置", ts =>
        {
            try { Process.Start("explorer.exe", $"/select,\"{ts[0].RealPath}\""); } catch { }
        }));
        menu.Items.Add(new Separator());
        // 清單/讚好頁：移除只出清單，唔刪音樂庫（跟舊版寫法）；
        // 全部歌曲頁先係從音樂庫移除。
        var removeFromList = Item("從播放清單移除",
            ts => RemoveTracksFromCurrentPlaylist(ts));
        menu.Opened += (_, _) =>
        {
            removeFromList.Visibility =
                _navKind is "playlist" or "liked"
                    ? Visibility.Visible : Visibility.Collapsed;
            removeFromList.Header = _navKind == "liked"
                ? "從「讚好過的歌曲」移除" : "從播放清單移除";
        };
        menu.Items.Add(removeFromList);
        menu.Items.Add(Item("從音樂庫移除", ts =>
        {
            void DoRemove()
            {
                RemoveTracksFromLibrary(ts);
            }
            if (ts.Count > 1)
                ShowConfirmDialog("從音樂庫移除",
                    $"確定從音樂庫移除 {ts.Count} 首歌曲？歌曲檔案不會被刪除。",
                    "移除", DoRemove);
            else DoRemove();
        }));
        return menu;
    }

    private Track? ConsumeManualQueue()
    {
        if (_manualQueue.Count == 0) return null;
        var t = _manualQueue[0];
        _manualQueue.RemoveAt(0);
        return t;
    }

    // 拖放檔案/資料夾：已搬去 FileDrop.cs 統一喺視窗 Preview 階段
    // 處理（舊版 window DragOver/Drop 俾 TrackList 嘅 DragOver 拒絕，
    // 拖去主清單冇反應）。

    // ---------- 設定分類 UI ----------
    private CheckBox SettingCheck(string key, string label, bool def = false)
    {
        var cb = new CheckBox
        {
            Content = label, FontSize = 14, Margin = new Thickness(0, 12, 0, 0),
            IsChecked = AppSettings.Get(key) is string v ? v == "1" : def,
        };
        cb.SetResourceReference(CheckBox.ForegroundProperty, "TextBrush");
        cb.Click += (_, _) => AppSettings.Set(key, cb.IsChecked == true ? "1" : "0");
        return cb;
    }

    // 舊版 slider-reset：28px 圓掣 ↺ 喺 slider 前面，一撳返預設值，
    // 唔使拉嚟拉去都拉唔正。數值一律整數顯示（用戶要求唔好小數點）：
    // 倍率類（×）顯示百分比、秒數顯示毫秒、其餘四捨五入整數，
    // slider 本身吸附到對應步進，存檔值同顯示一致。
    private Button SliderResetButton(double size, Action act)
    {
        var b = new Button
        {
            Content = "↺", FontSize = size <= 22 ? 12 : 15,
            Width = size, Height = size, Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        b.SetResourceReference(Button.BackgroundProperty, "InputBrush");
        b.SetResourceReference(Button.ForegroundProperty, "SubBrush");
        b.SetResourceReference(Button.BorderBrushProperty, "BorderBrush");
        b.BorderThickness = new Thickness(1);
        b.Click += (_, _) => act();
        return b;
    }

    private StackPanel SettingSlider(string key, string label, double min, double max,
        double def, string unit = "", Action? onChanged = null,
        bool multiplierDisplay = false)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        var grid = new Grid();
        var name = new TextBlock { Text = label, FontSize = 14 };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        grid.Children.Add(name);
        var val = new TextBlock
        {
            FontSize = 13, HorizontalAlignment = HorizontalAlignment.Right,
        };
        val.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        grid.Children.Add(val);
        // 步進：倍率 1%、秒 0.1 秒、其餘 1
        double step = unit == "×" ? 0.01 : unit.Contains('秒') ? 0.1 : 1;
        var slider = new Slider
        {
            Minimum = min, Maximum = max,
            Value = Math.Clamp(AppSettings.GetDouble(key, def), min, max),
            Style = (Style)FindResource("FlatSlider"),
            IsMoveToPointEnabled = true,
            TickFrequency = step, IsSnapToTickEnabled = true,
        };
        // multiplierDisplay：倍率直接顯示 0.50×–2.00×（播放速度照
        // 舊版咁，唔顯示百分比）；其餘 × 滑桿照舊百分比整數。
        void Show() => val.Text = multiplierDisplay
            ? $"{slider.Value:0.00}×"
            : unit == "×"
            ? $"{Math.Round(slider.Value * 100):0}%"
            : unit.Contains('秒')
                ? $"{Math.Round(slider.Value * 1000):0} 毫秒"
                : $"{Math.Round(slider.Value):0}{unit}";
        Show();
        slider.ValueChanged += (_, _) =>
        { Show(); AppSettings.SetDouble(key, slider.Value); onChanged?.Invoke(); };
        var row = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var reset = SliderResetButton(28, () => slider.Value = def);
        row.Children.Add(reset);
        Grid.SetColumn(slider, 1);
        row.Children.Add(slider);
        panel.Children.Add(grid);
        panel.Children.Add(row);
        return panel;
    }

    private StackPanel SettingText(string key, string label, string def = "",
        Action? onChanged = null)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var caption = new TextBlock
        {
            Text = label, FontSize = 13.5, Margin = new Thickness(0, 0, 0, 6),
        };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        panel.Children.Add(caption);
        var box = new TextBox
        {
            Text = AppSettings.Get(key) ?? def, FontSize = 13.5,
            Padding = new Thickness(12, 8, 12, 8), MinHeight = 38,
            BorderThickness = new Thickness(1),
        };
        // 對比：輸入框底同字一齊跟主題資源（深色主題淺字深底、
        // 淺色/XP 深字白底），唔用快照色，轉主題即刻跟；
        // 游標同選取色一齊定，唔好打字都睇唔到。
        box.SetResourceReference(TextBox.BackgroundProperty, "InputBrush");
        box.SetResourceReference(TextBox.ForegroundProperty, "TextBrush");
        box.SetResourceReference(TextBox.BorderBrushProperty, "BorderBrush");
        box.SetResourceReference(TextBox.CaretBrushProperty, "TextBrush");
        box.SetResourceReference(TextBox.SelectionBrushProperty, "AccentBrush");
        box.FontWeight = FontWeights.Medium;
        box.TextChanged += (_, _) =>
        { AppSettings.Set(key, box.Text); onChanged?.Invoke(); };
        panel.Children.Add(box);
        return panel;
    }

    // 下拉選擇設定：固定選項唔好用自由文字框（打錯字就靜默無效，
    // 窗口材質之前就係咁）。存檔值係 options 嘅 Value，顯示 Text；
    // 舊存檔值對唔上任何選項（例如打錯字）就揀返第一項顯示，
    // 用戶一揀即寫返正確值。SelectionChanged 經 AppSettings.Changed
    // watcher 即時套用，唔使重開。
    private StackPanel SettingCombo(string key, string label,
        (string Value, string Text)[] options, string? note = null)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var caption = new TextBlock
        {
            Text = label, FontSize = 13.5, Margin = new Thickness(0, 0, 0, 6),
        };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        panel.Children.Add(caption);
        var box = new ComboBox { FontSize = 13.5, MinHeight = 38 };
        foreach (var (value, text) in options)
            box.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        string current = (AppSettings.Get(key) ?? "").Trim()
            .ToLowerInvariant();
        int selected = Array.FindIndex(options,
            o => o.Value == current);
        box.SelectedIndex = selected >= 0 ? selected : 0;
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is ComboBoxItem item
                && item.Tag is string value)
                AppSettings.Set(key, value);
        };
        panel.Children.Add(box);
        if (!string.IsNullOrEmpty(note))
        {
            var hint = new TextBlock
            {
                Text = note, FontSize = 12,
                Margin = new Thickness(0, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            };
            hint.SetResourceReference(
                TextBlock.ForegroundProperty, "MutedBrush");
            panel.Children.Add(hint);
        }
        return panel;
    }

    private Button SettingButton(string label, Action act)
    {
        var b = new Button
        {
            // 舊版 chip-btn：高 38、字 14；native 原本約 32/13，取中間 38/13.5
            Content = label, FontSize = 13.5, Height = 38,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(0, 12, 8, 0), HorizontalAlignment = HorizontalAlignment.Left,
            BorderThickness = new Thickness(1),
        };
        b.SetResourceReference(Button.BackgroundProperty, "InputBrush");
        b.SetResourceReference(Button.ForegroundProperty, "TextBrush");
        b.SetResourceReference(Button.BorderBrushProperty, "BorderBrush");
        b.Click += (_, _) => act();
        return b;
    }

    // 程式圖標選擇（預設 default／自訂）：生效嗰個主色底標示。
    private Button? _defaultAppIconButton;
    private Button? _customAppIconButton;

    private void RefreshAppIconChoice()
    {
        string path = AppearanceSettings.ResolveCustomIconPath();
        bool custom = path.Length > 0;
        void Style(Button? b, bool active)
        {
            if (b == null) return;
            b.SetResourceReference(Button.BackgroundProperty,
                active ? "AccentBrush" : "InputBrush");
            b.SetResourceReference(Button.ForegroundProperty,
                active ? "OnAccentBrush" : "TextBrush");
            b.SetResourceReference(Button.BorderBrushProperty,
                active ? "AccentBrush" : "BorderBrush");
            b.FontWeight = active
                ? FontWeights.SemiBold : FontWeights.Normal;
        }
        Style(_defaultAppIconButton, !custom);
        Style(_customAppIconButton, custom);
    }

    private void UseDefaultAppIcon()
    {
        // 三個 key 一齊清，舊版相容 key 唔會令自訂圖標翻生。
        AppSettings.Set("appIcon", "");
        AppSettings.Set("customIcon", "");
        AppSettings.Set("iconPath", "");
        AppSettings.Flush(); // 即刻落檔，唔等去抖/關閉先存
        // 狀態列等捷徑真係寫完先報結果，唔預先話「即時更新」。
        StatusText.Text = "程式圖標還原中，正在更新桌面捷徑…";
        ApplyAppearanceSettings(result => Dispatcher.BeginInvoke(
            () => StatusText.Text = result.Message));
        RefreshAppIconChoice();
    }

    // 設定分類：頂部橫排膠囊，撳邊個只顯示邊個卡（照預覽）。
    private string _settingsCat = "library";
    // 分類滑動指示世代守衛：快速連撳舊動畫唔好覆寫新位置。
    private int _settingsCatSlideGen;
    // 指示未成功放過（設定頁未開／未排版）就唔好由 0 滑入嚟，
    // 第一次有實際位置嗰陣直接到位。
    private bool _settingsCatIndicatorPlaced;

    private void SettingsCat_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string cat)
            ShowSettingsCategory(cat);
    }

    private void ShowSettingsCategory(string cat)
    {
        _settingsCat = cat;
        var panels = new (string Key, Border Panel)[]
        {
            ("library", SettingsCatLibrary),
            ("playlists", SettingsCatPlaylists),
            ("playback", SettingsCatPlayback),
            ("lyrics", SettingsCatLyrics),
            ("appearance", SettingsCatAppearance),
            ("audio", SettingsCatAudio),
            ("discord", SettingsCatDiscord),
            ("performance", SettingsCatPerformance),
            ("diagnostics", SettingsCatDiagnostics),
        };
        foreach (var (key, panel) in panels)
            panel.Visibility = key == cat
                ? Visibility.Visible : Visibility.Collapsed;
        foreach (var child in SettingsCatBar.Children)
        {
            if (child is not Button b) continue;
            bool active = (b.Tag as string) == cat;
            // 掣本身透明底：主色由後面滑動膠囊顯示（照出面
            // 清單／專輯分組切換），唔加成行背景 box。唔透明
            // 嘅話膠囊滑過中間啲掣會俾佢哋嘅底色遮住。
            b.Background = Brushes.Transparent;
            b.SetResourceReference(Button.ForegroundProperty,
                active ? "OnAccentBrush" : "TextBrush");
            if (active) b.BorderBrush = Brushes.Transparent;
            else b.SetResourceReference(Button.BorderBrushProperty,
                "BorderBrush");
            b.FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium;
        }
        SlideSettingsCatIndicator();
        SettingsScrollViewer.ScrollToTop();
        var activePanel = panels.FirstOrDefault(p => p.Key == cat).Panel;
        if (activePanel != null) AnimateSettingsCategory(activePanel);
        if (cat == "discord") RefreshDiscordPreview();
    }

    // 設定分類滑動指示：照出面清單／專輯分組切換嗰種 motion
    // （240ms cubic ease-out、RenderingTime 同幀同步），主色膠囊
    // 喺掣後面滑去新分類，闊度跟目標掣（九格均分、尾格冇右
    // 邊距所以闊少少）。跟界面動畫開關同速度，熄咗即時到位。
    private void SlideSettingsCatIndicator(bool snap = false)
    {
        Button? active = null;
        foreach (var child in SettingsCatBar.Children)
            if (child is Button b && (b.Tag as string) == _settingsCat)
                active = b;
        if (active == null
            || SettingsPanel.Visibility != Visibility.Visible
            || active.ActualWidth <= 0 || active.ActualHeight <= 0)
        {
            // 設定頁收起／未排版：記住未放好，開頁排版完成
            // （SizeChanged）嗰陣直接到位，唔由左邊滑入嚟。
            _settingsCatIndicatorPlaced = false;
            return;
        }
        Point pos;
        try
        {
            pos = active.TransformToAncestor(SettingsCatBarWrap)
                .Transform(new Point(0, 0));
        }
        catch
        {
            _settingsCatIndicatorPlaced = false;
            return;
        }
        double targetX = pos.X;
        double targetW = active.ActualWidth;
        SettingsCatIndicator.Height = active.ActualHeight;
        SettingsCatIndicatorTransform.Y = pos.Y;
        if (snap || !_settingsCatIndicatorPlaced
            || !IsLoaded || !Motion.Enabled)
        {
            _settingsCatSlideGen++;
            SettingsCatIndicatorTransform.X = targetX;
            SettingsCatIndicator.Width = targetW;
            _settingsCatIndicatorPlaced = true;
            return;
        }
        double fromX = SettingsCatIndicatorTransform.X;
        double fromW = SettingsCatIndicator.Width > 0
            ? SettingsCatIndicator.Width : targetW;
        if (Math.Abs(fromX - targetX) < 0.5
            && Math.Abs(fromW - targetW) < 0.5)
        {
            SettingsCatIndicatorTransform.X = targetX;
            SettingsCatIndicator.Width = targetW;
            return;
        }
        int gen = ++_settingsCatSlideGen;
        double ms = Motion.DurationMs(240);
        TimeSpan? lastFrame = null;
        double elapsed = 0;
        EventHandler? handler = null;
        handler = (_, args) =>
        {
            if (gen != _settingsCatSlideGen)
            {
                CompositionTarget.Rendering -= handler;
                return;
            }
            var now = ((RenderingEventArgs)args).RenderingTime;
            if (lastFrame.HasValue)
                elapsed += Math.Min(
                    (now - lastFrame.Value).TotalMilliseconds, 33);
            lastFrame = now;
            double t = ms <= 0 ? 1 : elapsed / ms;
            if (t >= 1)
            {
                CompositionTarget.Rendering -= handler;
                SettingsCatIndicatorTransform.X = targetX;
                SettingsCatIndicator.Width = targetW;
                return;
            }
            double e = 1 - Math.Pow(1 - t, 3);
            SettingsCatIndicatorTransform.X =
                fromX + (targetX - fromX) * e;
            SettingsCatIndicator.Width =
                fromW + (targetW - fromW) * e;
        };
        CompositionTarget.Rendering += handler;
    }

    // 分類行大細變（開設定頁排版、拉窗、收起左右欄、介面
    // 縮放）：膠囊直接跟返而家分類嘅新位置，唔留舊座標。
    private void SettingsCatBar_SizeChanged(object sender,
        SizeChangedEventArgs e) => SlideSettingsCatIndicator(snap: true);

    private void StyleSettingCombos(DependencyObject root)
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is ComboBox box)
            {
                box.Height = 38;
                box.FontSize = 14;
                box.Padding = new Thickness(12, 8, 12, 8);
                box.SetResourceReference(ComboBox.BackgroundProperty, "InputBrush");
                box.SetResourceReference(ComboBox.ForegroundProperty, "TextBrush");
                box.SetResourceReference(ComboBox.BorderBrushProperty, "BorderBrush");
            }
            if (child is DependencyObject dep) StyleSettingCombos(dep);
        }
    }

    private void BuildCategorizedSettings()
    {
        // 每類入自己卡嘅佔位；SettingsExtraPanel 只留相容標記
        // （UiVersions 靠佢 Children.Count 判斷要唔要轉 UI 重建）。
        SettingsExtraPanel.Children.Clear();
        SettingsExtraPanel.Children.Add(new TextBlock
        { Visibility = Visibility.Collapsed, Text = "settings-built" });
        var library = SettingsExtraLibrary;
        var playlists = SettingsExtraPlaylists;
        var playback = SettingsExtraPlayback;
        var lyrics = SettingsExtraLyrics;
        var appearance = SettingsExtraAppearance;
        var audio = SettingsExtraAudio;
        var discord = SettingsExtraDiscord;
        var performance = SettingsExtraPerformance;
        foreach (var panel in new[]
                 { library, playlists, playback, lyrics, appearance, audio, discord, performance })
            panel.Children.Clear();

        // 音樂庫
        var libRow = new WrapPanel();
        libRow.Children.Add(SettingButton("加入歌曲…", () => _ = PickAndAddFilesAsync()));
        libRow.Children.Add(SettingButton("加入資料夾…", () => _ = PickAndAddFolderAsync()));
        libRow.Children.Add(SettingButton("重新整理", () => _ = RefreshLibraryAsync()));
        libRow.Children.Add(SettingButton("清空音樂庫", ClearLibraryWithConfirm));
        library.Children.Add(libRow);
        library.Children.Add(SettingCheck("autoScanFolders", "自動掃描已加入資料夾"));
        library.Children.Add(SettingCheck("cueEnabled", "啟用 CUE 分曲", def: true));
        library.Children.Add(SettingCheck("cueAutoSplitOld", "舊整檔自動拆分", def: true));
        library.Children.Add(SettingCheck("cueSkipInstrumental", "略過 CUE 伴奏分曲"));
        library.Children.Add(SettingCheck("cueHideDuplicate", "隱藏 CUE 重複"));

        // 播放清單
        var plRow = new WrapPanel();
        plRow.Children.Add(SettingButton("新增播放清單", CreatePlaylistPrompt));
        plRow.Children.Add(SettingButton("匯出播放清單…", ExportPlaylistPrompt));
        plRow.Children.Add(SettingButton("匯入播放清單…", () => _ = ImportPlaylistAsync()));
        playlists.Children.Add(plRow);

        // 播放
        // 播放速度開關：熄咗即刻返 1.00×，拉桿倍率保留開返用返；
        // 未存過預設開，舊存檔倍率照舊生效。數值顯示倍率唔顯示百分比。
        playback.Children.Add(SettingCheck("playSpeedEnabled", "啟用播放速度", def: true));
        playback.Children.Add(SettingSlider("playSpeed", "播放速度", 0.5, 2.0, 1.0, "×",
            multiplierDisplay: true));
        playback.Children.Add(SettingCheck("keepPitch", "變速保持音高", def: true));
        playback.Children.Add(SettingSlider("pitchSemitones", "移調（半音）", -12, 12, 0));
        playback.Children.Add(SettingCheck("skipSilence", "略過結尾靜音"));
        playback.Children.Add(SettingCheck("keepScreenOn", "播放時保持螢幕開啟"));
        playback.Children.Add(SettingCheck("loopListAtEnd", "清單播完自動由頭播"));

        // 歌詞（線上搜尋開關喺 XAML 卡入面，喺呢啲之前）
        _lyricsFollowCheck = SettingCheck("lyricsFollow", "跟隨捲動", def: true);
        lyrics.Children.Add(_lyricsFollowCheck);
        var s2t = SettingCheck("lyricsS2T", "簡體歌詞顯示轉繁體", def: true);
        s2t.Click += (_, _) => { if (_current != null) _ = LoadLyricsAsync(_current); };
        lyrics.Children.Add(s2t);
        lyrics.Children.Add(SettingCheck("lyricsCache", "線上歌詞快取", def: true));
        lyrics.Children.Add(SettingCheck("lyricsPreloadNext", "預載下一首歌詞", def: true));
        lyrics.Children.Add(SettingSlider("lyricsFontSize", "歌詞字體大小", 12, 32, 15, "px"));
        AddLyricGlowSettings(lyrics);
        var lyrRow = new WrapPanel();
        lyrRow.Children.Add(SettingButton("編輯目前歌詞…", EditCurrentLyrics));
        lyrRow.Children.Add(SettingButton("匯出歌詞…", ExportCurrentLyrics));
        lyrRow.Children.Add(SettingButton("手動載入歌詞…", LoadLyricsManually));
        lyrRow.Children.Add(SettingButton("重新搜尋歌詞", ResearchCurrentLyrics));
        lyrRow.Children.Add(SettingButton("清除歌詞快取", ClearLyricsCache));
        lyrics.Children.Add(lyrRow);
        _lyricsOffsetLabel = new TextBlock
        {
            FontSize = 13, Margin = new Thickness(0, 16, 0, 0),
        };
        _lyricsOffsetLabel.SetResourceReference(
            TextBlock.ForegroundProperty, "TextBrush");
        lyrics.Children.Add(_lyricsOffsetLabel);
        var offRow = new WrapPanel();
        offRow.Children.Add(SettingButton("偏移 −500 毫秒", () => AdjustCurrentLyricsOffset(-0.5)));
        offRow.Children.Add(SettingButton("偏移 +500 毫秒", () => AdjustCurrentLyricsOffset(0.5)));
        offRow.Children.Add(SettingButton("重設偏移", ResetCurrentLyricsOffset));
        lyrics.Children.Add(offRow);
        RefreshLyricsOffsetLabel();
        var cacheSize = new TextBlock
        {
            FontSize = 12.5, Margin = new Thickness(0, 8, 0, 0),
            Text = "歌詞快取大小：計算中…",
        };
        cacheSize.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        lyrics.Children.Add(cacheSize);
        _lyricsCacheSizeText = cacheSize;
        RefreshLyricsCacheSizeAsync(); // 背景掃，唔卡啟動/轉 UI

        // 外觀（主題掣＋介面版本喺 XAML 卡入面，喺呢啲之前）
        var bgRow = new WrapPanel();
        bgRow.Children.Add(SettingButton("自訂背景圖片（ui_V1）…", PickBackgroundImage));
        bgRow.Children.Add(SettingButton("清除背景圖片", () =>
        {
            Appearance.ClearBackgroundImageCache();
            AppSettings.Set("bgImage", "");
            ApplyAppearanceSettings();
        }));
        appearance.Children.Add(bgRow);
        var bgHint = new TextBlock
        {
            Text = "直接讀取原檔，移動或刪除原檔後背景會失效。",
            FontSize = 12, Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        bgHint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        appearance.Children.Add(bgHint);
        // 程式圖標二揀一：預設（default）／自訂，邊個生效緊
        // 用主色底標示；揀預設即時還原視窗＋桌面/開始捷徑。
        var iconRow = new WrapPanel();
        var iconLabel = new TextBlock
        {
            Text = "程式圖標", FontSize = 13.5,
            Margin = new Thickness(0, 12, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        iconLabel.SetResourceReference(
            TextBlock.ForegroundProperty, "TextBrush");
        iconRow.Children.Add(iconLabel);
        _defaultAppIconButton = SettingButton("預設圖標", UseDefaultAppIcon);
        _customAppIconButton = SettingButton("自訂圖標…", PickAppIcon);
        iconRow.Children.Add(_defaultAppIconButton);
        iconRow.Children.Add(_customAppIconButton);
        appearance.Children.Add(iconRow);
        RefreshAppIconChoice();
        appearance.Children.Add(SettingText("bgColor", "背景純色（ui_V1，#RRGGBB，留空跟主題）"));
        appearance.Children.Add(SettingSlider("bgDarkness", "背景暗度（自訂背景圖片）", 0, 100, 40, "%"));
        appearance.Children.Add(SettingSlider("bgBlur", "背景模糊（自訂背景圖片）", 0, 60, 24, "px"));
        appearance.Children.Add(SettingText("accentColor", "主色（#RRGGBB，留空跟主題）"));
        appearance.Children.Add(CoverAccentSettingCheck());
        appearance.Children.Add(PaletteAccentSettingCheck());
        // 照舊版分開兩個選項：動畫背景開關＋背景速度，
        // 同「界面動畫」互不影響，淨係控制背景漂移。
        appearance.Children.Add(SettingCheck("animatedBg", "動畫背景（背景緩慢漂移）", def: true));
        appearance.Children.Add(SettingSlider("animatedBgSpeed", "背景速度（100% 為預設速度）", 0.25, 3.0, 1.0, "×"));
        appearance.Children.Add(SettingCheck("frostedGlass", "磨砂玻璃", def: true));
        appearance.Children.Add(SettingCheck("spectrum", "頻譜顯示"));
        appearance.Children.Add(SettingCheck("coverRotate", "封面旋轉"));
        appearance.Children.Add(SettingCheck("searchCentered", "搜尋欄置中"));
        appearance.Children.Add(FontSettingPanel());
        appearance.Children.Add(SettingCombo("windowMaterial",
            "窗口材質（ui_V1）",
            new[]
            {
                ("none", "無（跟主題背景）"),
                ("mica", "Mica（Windows 11）"),
                ("mica-alt", "Mica Alt（Windows 11）"),
                ("acrylic", "Acrylic（Windows 10 1803 或以上）"),
            },
            note: "自訂背景優先於材質，不支援時自動還原主題背景。"));

        // 音訊（輸出裝置/無縫/正常化/淡入淡出/EQ 滑桿喺 XAML 卡入面）
        audio.Children.Add(SettingSlider("reverbMix", "混響", 0, 100, 0, "%"));
        audio.Children.Add(SettingCheck("preventClipping", "防止削波", def: true));
        var eqRow = new WrapPanel();
        foreach (string preset in new[] { "平直", "低音", "高音", "人聲", "流行", "搖滾", "古典" })
        {
            string p = preset;
            eqRow.Children.Add(SettingButton($"EQ：{p}", () => ApplyEqPreset(p)));
        }
        audio.Children.Add(eqRow);

        // Discord 細節照舊版（預覽/狀態/三行/徽章/時間/ID/Key），
        // 連接狀態/連接掣/複製狀態唔要。
        BuildDiscordSettings(discord);

        // 效能
        performance.Children.Add(SettingCheck("animations",
            "界面動畫（頻譜與視覺效果不受影響）", def: true));
        performance.Children.Add(SettingSlider("animSpeed", "動畫速度", 0.5, 2.0, 1.0, "×"));
        performance.Children.Add(SettingCheck("smoothScroll", "平滑捲動", def: true));
        performance.Children.Add(SettingSlider("uiScale", "介面縮放（全介面，含迷你播放器）", 0.8, 1.4, 1.0, "×"));

        // 診斷卡內容全喺 XAML（PerfDiagText＋重置掣），冇動態項。

        foreach (var panel in new[]
                 { library, playlists, playback, lyrics, appearance, audio, discord, performance })
            StyleSettingCombos(panel);
        ShowSettingsCategory(_settingsCat);
    }

    // ---------- 左欄播放清單 ----------
    // 行本身由 BuildPlaylistNav 經 MakeSidebarRow 統一砌（讚好第一行）；
    // 呢度只喺版面更新時同步選中底色，唔再即場換樣。
    private void PlaylistAddButton_Click(object sender, RoutedEventArgs e)
        => CreatePlaylistPrompt();

    private void RestylePlaylistNav() => RefreshSidebarSelection();
}
