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
        AllowDrop = true;
        DragOver += Batch20_DragOver;
        Drop += Batch20_Drop;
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
    private ContextMenu BuildTrackContextMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string text, Action<Track> act)
        {
            var mi = new MenuItem { Header = text };
            mi.Click += (_, _) =>
            {
                if (TrackList.SelectedItem is Track t) act(t);
                else if (_current != null) act(_current);
            };
            return mi;
        }
        menu.Items.Add(Item("播放", t => PlayFromVisible(t)));
        menu.Items.Add(Item("新增至佇列（下一首）", t =>
        {
            _manualQueue.Add(t);
            StatusText.Text = $"已加入佇列：{t.Title}（共 {_manualQueue.Count} 首）";
            RefreshQueuePanel();
        }));
        var addTo = new MenuItem { Header = "加入播放清單" };
        addTo.SubmenuOpened += (_, _) =>
        {
            addTo.Items.Clear();
            foreach (var pl in _playlists)
            {
                var mi = new MenuItem { Header = pl.Name };
                string id = pl.Id;
                mi.Click += (_, _) =>
                {
                    if (TrackList.SelectedItem is Track t)
                        AddTrackToPlaylist(id, t);
                };
                addTo.Items.Add(mi);
            }
            if (addTo.Items.Count == 0)
                addTo.Items.Add(new MenuItem { Header = "（未有播放清單）", IsEnabled = false });
        };
        menu.Items.Add(addTo);
        menu.Items.Add(Item("釘選封面…", PinCoverFor));
        menu.Items.Add(Item("開啟檔案位置", t =>
        {
            try { Process.Start("explorer.exe", $"/select,\"{t.RealPath}\""); } catch { }
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("從音樂庫移除", RemoveTrackFromLibrary));
        return menu;
    }

    private Track? ConsumeManualQueue()
    {
        if (_manualQueue.Count == 0) return null;
        var t = _manualQueue[0];
        _manualQueue.RemoveAt(0);
        return t;
    }

    // ---------- 拖放檔案/資料夾落點插入 ----------
    private void Batch20_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        { e.Effects = DragDropEffects.Copy; e.Handled = true; }
    }

    private async void Batch20_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        var pos = e.GetPosition(TrackList);
        Track? target = FindTrackFromSource(TrackList.InputHitTest(pos) as DependencyObject);
        int insertAt = target != null ? _all.IndexOf(target) : _all.Count;
        await AddPathsToLibraryAsync(paths, insertAt);
    }

    // ---------- 設定分類 UI ----------
    private CheckBox SettingCheck(string key, string label, bool def = false)
    {
        var cb = new CheckBox
        {
            Content = label, FontSize = 14, Margin = new Thickness(0, 12, 0, 0),
            Foreground = (Brush)FindResource("TextBrush"),
            IsChecked = AppSettings.Get(key) is string v ? v == "1" : def,
        };
        cb.Click += (_, _) => AppSettings.Set(key, cb.IsChecked == true ? "1" : "0");
        return cb;
    }

    private StackPanel SettingSlider(string key, string label, double min, double max,
        double def, string unit = "", Action? onChanged = null)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
        var grid = new Grid();
        grid.Children.Add(new TextBlock
        {
            Text = label, FontSize = 14,
            Foreground = (Brush)FindResource("TextBrush"),
        });
        var val = new TextBlock
        {
            FontSize = 13, HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = (Brush)FindResource("MutedBrush"),
        };
        grid.Children.Add(val);
        var slider = new Slider
        {
            Minimum = min, Maximum = max,
            Value = Math.Clamp(AppSettings.GetDouble(key, def), min, max),
            Margin = new Thickness(0, 6, 0, 0),
            Style = (Style)FindResource("FlatSlider"),
            IsMoveToPointEnabled = true,
        };
        void Show() => val.Text = $"{slider.Value:0.##}{unit}";
        Show();
        slider.ValueChanged += (_, _) =>
        { Show(); AppSettings.SetDouble(key, slider.Value); onChanged?.Invoke(); };
        panel.Children.Add(grid);
        panel.Children.Add(slider);
        return panel;
    }

    private StackPanel SettingText(string key, string label, string def = "",
        Action? onChanged = null)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        panel.Children.Add(new TextBlock
        {
            Text = label, FontSize = 13, Margin = new Thickness(0, 0, 0, 6),
            Foreground = (Brush)FindResource("MutedBrush"),
        });
        var box = new TextBox
        {
            Text = AppSettings.Get(key) ?? def, FontSize = 13.5,
            Padding = new Thickness(12, 8, 12, 8), MinHeight = 38,
            BorderThickness = new Thickness(1),
        };
        box.SetResourceReference(TextBox.BackgroundProperty, "InputBrush");
        box.SetResourceReference(TextBox.ForegroundProperty, "TextBrush");
        box.SetResourceReference(TextBox.BorderBrushProperty, "BorderBrush");
        box.TextChanged += (_, _) =>
        { AppSettings.Set(key, box.Text); onChanged?.Invoke(); };
        panel.Children.Add(box);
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
        };
        b.Click += (_, _) => act();
        return b;
    }

    // 設定分類：頂部橫排膠囊，撳邊個只顯示邊個卡（照預覽）。
    private string _settingsCat = "library";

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
            b.SetResourceReference(Button.BackgroundProperty,
                active ? "AccentBrush" : "InputBrush");
            b.SetResourceReference(Button.ForegroundProperty,
                active ? "OnAccentBrush" : "SubBrush");
            b.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
        SettingsScrollViewer.ScrollToTop();
    }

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
        playback.Children.Add(SettingSlider("playSpeed", "播放速度", 0.5, 2.0, 1.0, "×"));
        playback.Children.Add(SettingCheck("keepPitch", "變速保持音高", def: true));
        playback.Children.Add(SettingSlider("pitchSemitones", "移調（半音）", -6, 6, 0));
        playback.Children.Add(SettingCheck("skipSilence", "略過結尾靜音"));
        playback.Children.Add(SettingCheck("keepScreenOn", "播放時保持螢幕開啟"));
        playback.Children.Add(SettingCheck("loopListAtEnd", "清單播完自動由頭播"));

        // 歌詞（線上搜尋開關喺 XAML 卡入面，喺呢啲之前）
        lyrics.Children.Add(SettingCheck("lyricsFollow", "跟隨捲動", def: true));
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
        lyrRow.Children.Add(SettingButton("重新搜尋歌詞", () =>
        { if (_current != null) _ = LoadLyricsAsync(_current); }));
        lyrRow.Children.Add(SettingButton("清除歌詞快取", ClearLyricsCache));
        lyrics.Children.Add(lyrRow);
        _lyricsOffsetLabel = new TextBlock
        {
            FontSize = 13, Margin = new Thickness(0, 16, 0, 0),
            Foreground = (Brush)FindResource("TextBrush"),
        };
        lyrics.Children.Add(_lyricsOffsetLabel);
        var offRow = new WrapPanel();
        offRow.Children.Add(SettingButton("偏移 −0.5 秒", () => AdjustCurrentLyricsOffset(-0.5)));
        offRow.Children.Add(SettingButton("偏移 +0.5 秒", () => AdjustCurrentLyricsOffset(0.5)));
        offRow.Children.Add(SettingButton("重設偏移", ResetCurrentLyricsOffset));
        lyrics.Children.Add(offRow);
        RefreshLyricsOffsetLabel();
        lyrics.Children.Add(new TextBlock
        {
            FontSize = 12, Margin = new Thickness(0, 8, 0, 0),
            Foreground = (Brush)FindResource("MutedBrush"),
            Text = $"歌詞快取大小：{LyricsCacheSizeText()}",
        });

        // 外觀（主題掣＋介面版本喺 XAML 卡入面，喺呢啲之前）
        var bgRow = new WrapPanel();
        bgRow.Children.Add(SettingButton("自訂背景圖片…", PickBackgroundImage));
        bgRow.Children.Add(SettingButton("清除背景圖片", () =>
        { AppSettings.Set("bgImage", ""); ApplyAppearanceSettings(); }));
        bgRow.Children.Add(SettingButton("自訂程式圖標…", PickAppIcon));
        appearance.Children.Add(bgRow);
        appearance.Children.Add(SettingText("bgColor", "背景純色（#RRGGBB，留空跟主題）"));
        appearance.Children.Add(SettingSlider("bgDarkness", "背景暗度", 0, 100, 40, "%"));
        appearance.Children.Add(SettingSlider("bgBlur", "背景模糊", 0, 60, 24, "px"));
        appearance.Children.Add(SettingText("accentColor", "主色（#RRGGBB，留空跟主題）"));
        appearance.Children.Add(CoverAccentSettingCheck());
        appearance.Children.Add(SettingCheck("frostedGlass", "磨砂玻璃"));
        appearance.Children.Add(SettingCheck("spectrum", "頻譜顯示"));
        appearance.Children.Add(SettingCheck("coverRotate", "封面旋轉"));
        appearance.Children.Add(SettingCheck("searchCentered", "搜尋欄置中"));
        appearance.Children.Add(SettingText("uiFont", "字體（留空跟預設）"));
        appearance.Children.Add(SettingText("windowMaterial", "窗口材質（none／mica／acrylic）", "none"));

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

        // Discord 細節（Rich Presence 三開關喺 XAML 卡入面）
        discord.Children.Add(SettingText("discordStatusText", "狀態文本"));
        discord.Children.Add(SettingText("discordLine1", "第一行內容（{title}／{artist}／{album}）", "{title}"));
        discord.Children.Add(SettingText("discordLine2", "第二行內容", "{artist}"));
        discord.Children.Add(SettingText("discordLine3", "第三行內容", "{album}"));
        discord.Children.Add(SettingText("discordAppName", "應用程式名稱"));
        discord.Children.Add(SettingCheck("discordHideDetails", "隱藏詳細信息"));
        discord.Children.Add(SettingCheck("discordShowTime", "顯示時間", def: true));
        discord.Children.Add(SettingText("discordClientId", "自訂 Client ID（留空用內置）"));
        discord.Children.Add(SettingText("discordAssetKey", "圖片 Asset Key"));
        discord.Children.Add(SettingText("discordBadge", "徽章文字"));

        // 效能
        performance.Children.Add(SettingCheck("animations", "界面動畫", def: true));
        performance.Children.Add(SettingSlider("animSpeed", "動畫速度", 0.5, 2.0, 1.0, "×"));
        performance.Children.Add(SettingCheck("smoothScroll", "平滑捲動", def: true));
        performance.Children.Add(SettingSlider("uiScale", "介面縮放", 0.8, 1.4, 1.0, "×"));

        // 診斷卡內容全喺 XAML（PerfDiagText＋重置掣），冇動態項。

        foreach (var panel in new[]
                 { library, playlists, playback, lyrics, appearance, audio, discord, performance })
            StyleSettingCombos(panel);
        ShowSettingsCategory(_settingsCat);
    }

    // ---------- 左欄播放清單（照舊版：圖示＋名稱＋數量） ----------
    // BuildPlaylistNav（其他檔）砌 collage 行；呢度喺 LayoutUpdated
    // 即場換成藍色清單圓角方塊圖示行，保住原本 Click/Tag 唔郁。
    // 兩個 UI 共用同一側欄，所以兩邊都係呢個樣。
    private bool _restylingPlaylist;

    private void PlaylistAddButton_Click(object sender, RoutedEventArgs e)
        => CreatePlaylistPrompt();

    private void RestylePlaylistNav()
    {
        if (_restylingPlaylist) return;
        _restylingPlaylist = true;
        try
        {
            string count = _playlists.Count(p => !p.Name.Contains("讚好"))
                .ToString("N0");
            if (PlaylistCountText.Text != count)
                PlaylistCountText.Text = count;
            foreach (var child in PlaylistPanel.Children)
            {
                if (child is not Button btn) continue;
                string name;
                int songs;
                if (btn.Tag is ValueTuple<string, string, List<string>> pl)
                { name = pl.Item2; songs = pl.Item3.Count; }
                else continue;
                if ((btn.Content as Grid)?.Tag as string == "plIconRow")
                {
                    // 已換樣：只更新選中底色
                    if (_navTitle == name)
                        btn.SetResourceReference(Button.BackgroundProperty, "SelectedBrush");
                    else btn.Background = Brushes.Transparent;
                    continue;
                }
                var grid = new Grid { Tag = "plIconRow" };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var iconBg = new LinearGradientBrush
                { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
                iconBg.GradientStops.Add(new GradientStop(
                    (Color)ColorConverter.ConvertFromString("#245EDB"), 0));
                iconBg.GradientStops.Add(new GradientStop(
                    (Color)ColorConverter.ConvertFromString("#5B8CFF"), 0.55));
                iconBg.GradientStops.Add(new GradientStop(
                    (Color)ColorConverter.ConvertFromString("#7EC8FF"), 1));
                iconBg.Freeze();
                var icon = new Border
                {
                    Width = 34, Height = 34, CornerRadius = new CornerRadius(9),
                    Background = iconBg,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new System.Windows.Shapes.Path
                    {
                        Data = Geometry.Parse(
                            "M8 6h13M8 12h13M8 18h13M3.5 6h.01M3.5 12h.01M3.5 18h.01"),
                        Stroke = Brushes.White, StrokeThickness = 2.4,
                        StrokeStartLineCap = PenLineCap.Round,
                        Width = 17, Height = 17, Stretch = Stretch.Uniform,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                };
                grid.Children.Add(icon);
                var nameText = new TextBlock
                {
                    Text = name, FontSize = 14, FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                Grid.SetColumn(nameText, 1);
                grid.Children.Add(nameText);
                var countText = new TextBlock
                {
                    Text = $"{songs:N0} 首", FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 2, 0),
                };
                countText.SetResourceReference(TextBlock.ForegroundProperty, "FaintBrush");
                Grid.SetColumn(countText, 2);
                grid.Children.Add(countText);
                btn.Content = grid;
                btn.Height = 44; // 舊版 side-item min-height 44
                btn.Padding = new Thickness(6, 0, 6, 0);
                btn.Margin = new Thickness(0, 0, 0, 2);
                btn.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                if (_navTitle == name)
                    btn.SetResourceReference(Button.BackgroundProperty, "SelectedBrush");
                else btn.Background = Brushes.Transparent;
                btn.Click += (_, _) =>
                    Dispatcher.BeginInvoke(new Action(RestylePlaylistNav));
            }
        }
        finally { _restylingPlaylist = false; }
    }
}
