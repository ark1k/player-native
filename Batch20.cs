using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
    private TextBlock CatHeader(string text) => new()
    {
        Text = text, FontSize = 17, FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 30, 0, 4),
        Foreground = (Brush)FindResource("TextBrush"),
    };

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
        double def, string unit = "")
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
        };
        void Show() => val.Text = $"{slider.Value:0.##}{unit}";
        Show();
        slider.ValueChanged += (_, _) =>
        { Show(); AppSettings.SetDouble(key, slider.Value); };
        panel.Children.Add(grid);
        panel.Children.Add(slider);
        return panel;
    }

    private StackPanel SettingText(string key, string label, string def = "")
    {
        var panel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        panel.Children.Add(new TextBlock
        {
            Text = label, FontSize = 13, Margin = new Thickness(0, 0, 0, 6),
            Foreground = (Brush)FindResource("MutedBrush"),
        });
        var box = new TextBox
        {
            Text = AppSettings.Get(key) ?? def, FontSize = 13,
            Padding = new Thickness(10, 7, 10, 7),
        };
        box.TextChanged += (_, _) => AppSettings.Set(key, box.Text);
        panel.Children.Add(box);
        return panel;
    }

    private Button SettingButton(string label, Action act)
    {
        var b = new Button
        {
            Content = label, FontSize = 13, Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 12, 8, 0), HorizontalAlignment = HorizontalAlignment.Left,
        };
        b.Click += (_, _) => act();
        return b;
    }

    private void BuildCategorizedSettings()
    {
        var root = SettingsExtraPanel;
        root.Children.Clear();

        // 音樂庫
        root.Children.Add(CatHeader("音樂庫"));
        var libRow = new WrapPanel();
        libRow.Children.Add(SettingButton("加入歌曲…", () => _ = PickAndAddFilesAsync()));
        libRow.Children.Add(SettingButton("加入資料夾…", () => _ = PickAndAddFolderAsync()));
        libRow.Children.Add(SettingButton("重新整理", () => _ = RefreshLibraryAsync()));
        libRow.Children.Add(SettingButton("清空音樂庫", ClearLibraryWithConfirm));
        root.Children.Add(libRow);
        root.Children.Add(SettingCheck("autoScanFolders", "自動掃描已加入資料夾"));
        root.Children.Add(SettingCheck("cueEnabled", "啟用 CUE 分曲", def: true));
        root.Children.Add(SettingCheck("cueAutoSplitOld", "舊整檔自動拆分", def: true));
        root.Children.Add(SettingCheck("cueSkipInstrumental", "略過 CUE 伴奏分曲"));
        root.Children.Add(SettingCheck("cueHideDuplicate", "隱藏 CUE 重複"));

        // 播放清單
        root.Children.Add(CatHeader("播放清單"));
        var plRow = new WrapPanel();
        plRow.Children.Add(SettingButton("新增播放清單", CreatePlaylistPrompt));
        plRow.Children.Add(SettingButton("匯出播放清單…", ExportPlaylistPrompt));
        plRow.Children.Add(SettingButton("匯入播放清單…", () => _ = ImportPlaylistAsync()));
        root.Children.Add(plRow);

        // 播放
        root.Children.Add(CatHeader("播放"));
        root.Children.Add(SettingSlider("playSpeed", "播放速度", 0.5, 2.0, 1.0, "×"));
        root.Children.Add(SettingCheck("keepPitch", "變速保持音高", def: true));
        root.Children.Add(SettingSlider("pitchSemitones", "移調（半音）", -6, 6, 0));
        root.Children.Add(SettingSlider("reverbMix", "混響", 0, 100, 0, "%"));
        root.Children.Add(SettingCheck("skipSilence", "略過結尾靜音"));
        root.Children.Add(SettingCheck("keepScreenOn", "播放時保持螢幕開啟"));
        root.Children.Add(SettingCheck("loopListAtEnd", "清單播完自動由頭播"));
        root.Children.Add(SettingCheck("preventClipping", "防止削波", def: true));
        var eqRow = new WrapPanel();
        foreach (string preset in new[] { "平直", "低音", "高音", "人聲", "流行", "搖滾", "古典" })
        {
            string p = preset;
            eqRow.Children.Add(SettingButton($"EQ：{p}", () => ApplyEqPreset(p)));
        }
        root.Children.Add(eqRow);

        // 歌詞
        root.Children.Add(CatHeader("歌詞"));
        root.Children.Add(SettingCheck("lyricsFollow", "跟隨捲動", def: true));
        root.Children.Add(SettingCheck("lyricsS2T", "簡體歌詞顯示轉繁體", def: true));
        root.Children.Add(SettingCheck("lyricsCache", "線上歌詞快取", def: true));
        root.Children.Add(SettingCheck("lyricsPreloadNext", "預載下一首歌詞", def: true));
        root.Children.Add(SettingSlider("lyricsFontSize", "歌詞字體大小", 12, 32, 15, "px"));
        root.Children.Add(SettingCheck("lyricsGlow", "亮起光暈", def: true));
        root.Children.Add(SettingSlider("lyricsGlowStrength", "光暈強度", 0, 100, 50, "%"));
        root.Children.Add(SettingSlider("lyricsGlowSpread", "光暈擴散", 0, 100, 50, "%"));
        root.Children.Add(SettingSlider("lyricsGlowBrightness", "光暈亮度", 0, 100, 70, "%"));
        root.Children.Add(SettingSlider("lyricsGlowTime", "光暈時間", 0, 2000, 400, "ms"));
        root.Children.Add(SettingText("lyricsGlowColor", "光暈顏色（#RRGGBB）", "#C85A32"));
        var lyrRow = new WrapPanel();
        lyrRow.Children.Add(SettingButton("編輯目前歌詞…", EditCurrentLyrics));
        lyrRow.Children.Add(SettingButton("匯出歌詞…", ExportCurrentLyrics));
        lyrRow.Children.Add(SettingButton("手動載入歌詞…", LoadLyricsManually));
        lyrRow.Children.Add(SettingButton("重新搜尋歌詞", () =>
        { if (_current != null) _ = LoadLyricsAsync(_current); }));
        lyrRow.Children.Add(SettingButton("清除歌詞快取", ClearLyricsCache));
        root.Children.Add(lyrRow);
        root.Children.Add(new TextBlock
        {
            FontSize = 12, Margin = new Thickness(0, 8, 0, 0),
            Foreground = (Brush)FindResource("MutedBrush"),
            Text = $"歌詞快取大小：{LyricsCacheSizeText()}",
        });

        // 外觀
        root.Children.Add(CatHeader("外觀"));
        var bgRow = new WrapPanel();
        bgRow.Children.Add(SettingButton("自訂背景圖片…", PickBackgroundImage));
        bgRow.Children.Add(SettingButton("清除背景圖片", () =>
        { AppSettings.Set("bgImage", ""); ApplyAppearanceSettings(); }));
        bgRow.Children.Add(SettingButton("自訂程式圖標…", PickAppIcon));
        root.Children.Add(bgRow);
        root.Children.Add(SettingText("bgColor", "背景純色（#RRGGBB，留空跟主題）"));
        root.Children.Add(SettingSlider("bgDarkness", "背景暗度", 0, 100, 40, "%"));
        root.Children.Add(SettingSlider("bgBlur", "背景模糊", 0, 60, 24, "px"));
        root.Children.Add(SettingText("accentColor", "主色（#RRGGBB，留空跟主題）"));
        root.Children.Add(CoverAccentSettingCheck());
        root.Children.Add(SettingCheck("animations", "界面動畫", def: true));
        root.Children.Add(SettingSlider("animSpeed", "動畫速度", 0.5, 2.0, 1.0, "×"));
        root.Children.Add(SettingCheck("frostedGlass", "磨砂玻璃"));
        root.Children.Add(SettingCheck("spectrum", "頻譜顯示"));
        root.Children.Add(SettingCheck("coverRotate", "封面旋轉"));
        root.Children.Add(SettingCheck("smoothScroll", "平滑捲動", def: true));
        root.Children.Add(SettingCheck("searchCentered", "搜尋欄置中"));
        root.Children.Add(SettingSlider("uiScale", "介面縮放", 0.8, 1.4, 1.0, "×"));
        root.Children.Add(SettingText("uiFont", "字體（留空跟預設）"));
        root.Children.Add(SettingText("windowMaterial", "窗口材質（none／mica／acrylic）", "none"));

        // Discord 細節
        root.Children.Add(CatHeader("Discord 細節"));
        root.Children.Add(SettingText("discordStatusText", "狀態文本"));
        root.Children.Add(SettingText("discordLine1", "第一行內容（{title}／{artist}／{album}）", "{title}"));
        root.Children.Add(SettingText("discordLine2", "第二行內容", "{artist}"));
        root.Children.Add(SettingText("discordLine3", "第三行內容", "{album}"));
        root.Children.Add(SettingText("discordAppName", "應用程式名稱"));
        root.Children.Add(SettingCheck("discordHideDetails", "隱藏詳細信息"));
        root.Children.Add(SettingCheck("discordShowTime", "顯示時間", def: true));
        root.Children.Add(SettingText("discordClientId", "自訂 Client ID（留空用內置）"));
        root.Children.Add(SettingText("discordAssetKey", "圖片 Asset Key"));
        root.Children.Add(SettingText("discordBadge", "徽章文字"));
    }

}
