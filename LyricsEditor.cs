using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shell;
using System.Windows.Threading;

namespace MusicPlayerNative;

// 歌詞編輯器：照舊版覆蓋式彈窗——主視窗入面全窗半透明遮罩
// ＋置中圓角卡，唔開獨立視窗；音樂繼續播，可以播住對時間軸。
// 原文模式（成段文字）＋舊版逐行時間軸模式。
// 逐行模式照舊 Tauri 版：每行時間戳輸入框＋歌詞＋⏱（設為目前
// 播放時間）＋✕（刪除此行），底部「加入新行」／「在目前時間
// 加入新行」，頂部即時顯示目前播放時間，播住歌對時間軸。
// 兩種模式可即時切換，切換時同步內容；選擇會記住。
// 原文版面左下角有「加時間軸」按鈕，撳落跳去逐行版面。
// 儲存一律經 LyricsExtra.SaveEditedLyricsAsync 寫入中央歌詞
// 資料夾，唔掂歌曲檔案。
public partial class MainWindow
{
    // 覆蓋彈窗開住嗰陣唔俾重開；Esc（UiV16 Window_PreviewKeyDown）
    // 同拖放檔案（FileDrop）都要知佢開住，先唔會 Esc 順手退出
    // 全螢幕、或者拖檔入庫喺彈窗底下發生。
    private Grid? _lyricsEditorOverlay;
    private Action? _closeLyricsEditorOverlay;

    private sealed class LyricEditRow
    {
        public required Grid Root { get; init; }
        public required TextBox TimeBox { get; init; }
        public required TextBox TextBox { get; init; }
    }

    private void OpenLyricsEditor()
    {
        if (_lyricsEditorOverlay != null) return; // 已開住，唔疊多層
        if (_current == null) { StatusText.Text = "未播放歌曲"; return; }
        var previousFocus = Keyboard.FocusedElement;
        var track = _current;
        string raw = CurrentLyricsRawText();

        var plainBox = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontSize = 14, Text = raw,
        };
        var rowsPanel = new StackPanel();
        var rowsScroll = new ScrollViewer
        {
            Content = rowsPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        var rows = new List<LyricEditRow>();
        bool plainDirty = false, rowsDirty = false;
        plainBox.TextChanged += (_, _) => plainDirty = true;

        var message = new TextBlock
        {
            FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(18, 6, 18, 0),
        };
        message.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");

        double StampNow() => Math.Max(0,
            CurrentRelSecs() + LyricsExtra.GetLyricsOffset(track));
        bool TrackChanged() => _current != track;

        LyricEditRow AddRow(double? time, string text)
        {
            var timeBox = new TextBox
            {
                Text = FormatLrcTime(time), FontSize = 13,
                Padding = new Thickness(8, 7, 8, 7),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 8),
            };
            var textBox = new TextBox
            {
                Text = text, FontSize = 13,
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 8, 8),
            };
            var nowBtn = new Button
            {
                Content = "⏱", FontSize = 14, Width = 38,
                Padding = new Thickness(0, 6, 0, 6),
                Margin = new Thickness(0, 0, 8, 8),
                VerticalAlignment = VerticalAlignment.Top,
            };
            var delBtn = new Button
            {
                Content = "✕", FontSize = 13, Width = 38,
                Padding = new Thickness(0, 6, 0, 6),
                Margin = new Thickness(0, 0, 0, 8),
                VerticalAlignment = VerticalAlignment.Top,
            };
            nowBtn.SetResourceReference(Button.BackgroundProperty, "HoverBrush");
            nowBtn.SetResourceReference(Button.ForegroundProperty, "TextBrush");
            delBtn.SetResourceReference(Button.BackgroundProperty, "HoverBrush");
            delBtn.SetResourceReference(Button.ForegroundProperty, "TextBrush");

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(timeBox, 0);
            Grid.SetColumn(textBox, 1);
            Grid.SetColumn(nowBtn, 2);
            Grid.SetColumn(delBtn, 3);
            grid.Children.Add(timeBox);
            grid.Children.Add(textBox);
            grid.Children.Add(nowBtn);
            grid.Children.Add(delBtn);

            var row = new LyricEditRow { Root = grid, TimeBox = timeBox, TextBox = textBox };
            timeBox.TextChanged += (_, _) => rowsDirty = true;
            textBox.TextChanged += (_, _) => rowsDirty = true;
            timeBox.LostFocus += (_, _) =>
            {
                if (TryParseLrcTime(timeBox.Text, out double? t))
                    timeBox.Text = FormatLrcTime(t);
            };
            nowBtn.Click += (_, _) =>
            {
                if (TrackChanged())
                {
                    message.Text = "已切換歌曲，無法以目前播放時間設定此行";
                    return;
                }
                message.Text = "";
                timeBox.Text = FormatLrcTime(StampNow());
                rowsDirty = true;
            };
            delBtn.Click += (_, _) =>
            {
                int idx = rows.IndexOf(row);
                rows.Remove(row);
                rowsPanel.Children.Remove(grid);
                rowsDirty = true;
                if (rows.Count == 0) AddRow(null, "");
                else rows[Math.Min(Math.Max(idx, 0), rows.Count - 1)].TextBox.Focus();
            };
            rows.Add(row);
            rowsPanel.Children.Add(grid);
            return row;
        }

        void BuildRows(string text)
        {
            rows.Clear();
            rowsPanel.Children.Clear();
            foreach (var (time, line) in ParseLyricEditRows(text))
                AddRow(time, line);
            if (rows.Count == 0) AddRow(null, "");
            rowsDirty = false;
        }

        List<(double? Time, string Text)> ReadRows()
        {
            var list = new List<(double?, string)>();
            foreach (var r in rows)
            {
                TryParseLrcTime(r.TimeBox.Text, out double? t);
                list.Add((t, r.TextBox.Text));
            }
            return list;
        }

        BuildRows(raw);

        // ---------- 頂部：歌名／模式切換／目前播放時間 ----------
        var subtitle = new TextBlock
        {
            Text = track.Title
                + (string.IsNullOrWhiteSpace(track.Artist) ? "" : " / " + track.Artist)
                + "（儲存後寫入中央歌詞資料夾）",
            FontSize = 12, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var nowLabel = new TextBlock
        {
            FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
        };
        nowLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var plainModeBtn = new Button
        {
            Content = "原文", Padding = new Thickness(16, 6, 16, 6),
            Margin = new Thickness(0, 0, 8, 0),
        };
        var timelineModeBtn = new Button
        {
            Content = "逐行時間軸", Padding = new Thickness(16, 6, 16, 6),
        };
        var hint = new TextBlock
        {
            Text = "按一行的 ⏱ 可將時間戳設為目前播放時間；可邊播放邊對時間軸。"
                + "儲存後寫入中央歌詞資料夾的 .lrc 檔，歌詞即刻更新，不用重開。",
            FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");

        var modeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 10, 0, 0),
        };
        modeRow.Children.Add(plainModeBtn);
        modeRow.Children.Add(timelineModeBtn);

        var headGrid = new Grid();
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(subtitle, 0);
        Grid.SetColumn(nowLabel, 1);
        headGrid.Children.Add(subtitle);
        headGrid.Children.Add(nowLabel);

        var title = new TextBlock
        {
            Text = "編輯歌詞", FontSize = 17, FontWeight = FontWeights.Bold,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        headGrid.Margin = new Thickness(0, 2, 0, 0);
        var head = new StackPanel { Margin = new Thickness(18, 16, 18, 10) };
        head.Children.Add(title);
        head.Children.Add(headGrid);
        head.Children.Add(modeRow);
        head.Children.Add(hint);

        // ---------- 底部：加入新行／儲存取消 ----------
        var addBtn = new Button
        {
            Content = "＋ 加入新行", Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 8, 0),
        };
        var addNowBtn = new Button
        {
            Content = "＋ 在目前時間加入新行", Padding = new Thickness(14, 7, 14, 7),
        };
        addBtn.SetResourceReference(Button.BackgroundProperty, "HoverBrush");
        addBtn.SetResourceReference(Button.ForegroundProperty, "TextBrush");
        addNowBtn.SetResourceReference(Button.BackgroundProperty, "HoverBrush");
        addNowBtn.SetResourceReference(Button.ForegroundProperty, "TextBrush");
        var addRowPanel = new StackPanel { Orientation = Orientation.Horizontal };
        addRowPanel.Children.Add(addBtn);
        addRowPanel.Children.Add(addNowBtn);

        // 原文版面左下角「加時間軸」：撳落同步原文內容，
        // 跳去逐行時間軸版面逐行揀時間。逐行版面嗰陣
        // 左下角改顯示上面嘅加入新行按鈕。
        var timelineJumpBtn = new Button
        {
            Content = "加時間軸", Padding = new Thickness(14, 7, 14, 7),
        };
        timelineJumpBtn.SetResourceReference(Button.BackgroundProperty, "HoverBrush");
        timelineJumpBtn.SetResourceReference(Button.ForegroundProperty, "TextBrush");
        var leftFootPanel = new StackPanel { Orientation = Orientation.Horizontal };
        leftFootPanel.Children.Add(timelineJumpBtn);
        leftFootPanel.Children.Add(addRowPanel);

        var save = new Button
        {
            Content = "儲存", Padding = new Thickness(18, 7, 18, 7),
            Margin = new Thickness(0, 0, 8, 0),
        };
        var cancel = new Button
        {
            Content = "取消", Padding = new Thickness(18, 7, 18, 7),
        };
        save.SetResourceReference(Button.BackgroundProperty, "AccentBrush");
        save.SetResourceReference(Button.ForegroundProperty, "OnAccentBrush");
        cancel.SetResourceReference(Button.BackgroundProperty, "HoverBrush");
        cancel.SetResourceReference(Button.ForegroundProperty, "TextBrush");
        var savePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        savePanel.Children.Add(save);
        savePanel.Children.Add(cancel);

        var footGrid = new Grid { Margin = new Thickness(18, 10, 18, 16) };
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(leftFootPanel, 0);
        Grid.SetColumn(savePanel, 1);
        footGrid.Children.Add(leftFootPanel);
        footGrid.Children.Add(savePanel);

        var body = new Grid { Margin = new Thickness(18, 0, 18, 0) };
        body.Children.Add(plainBox);
        body.Children.Add(rowsScroll);

        var panel = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(footGrid, Dock.Bottom);
        DockPanel.SetDock(message, Dock.Bottom);
        panel.Children.Add(head);
        panel.Children.Add(footGrid);
        panel.Children.Add(message);
        panel.Children.Add(body);

        // ---------- 覆蓋彈窗（照舊版，唔開獨立視窗） ----------
        // 全窗遮罩 rgba(4,2,12,.6)＋置中卡：闊 min(760, 96%)、
        // 高 min(700, 88%)、圓角 18、1px 邊框、大陰影。WPF 冇
        // backdrop-filter，唔掛全窗即時模糊（食 RAM 又逐幀重算），
        // 淨半透明遮罩壓暗底下畫面。遮罩蓋晒標題列同底欄，
        // 底下撳唔到；撳遮罩空白／Esc／取消先閂，音樂照播。
        var cardShift = new TranslateTransform(0, 12);
        var card = new Border
        {
            CornerRadius = new CornerRadius(18),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = cardShift,
            Effect = new DropShadowEffect
            {
                BlurRadius = 48, ShadowDepth = 14, Opacity = 0.5,
                Color = Colors.Black,
            },
            Child = panel,
        };
        card.SetResourceReference(Border.BackgroundProperty, "BaseBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        // 卡頂可能入到標題列拖動區（細視窗），卡入面點擊唔好
        // 變拖窗；遮罩空白照舊可以拖窗。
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
        Panel.SetZIndex(overlay, 1000); // 喺全螢幕層同拖放高亮之上
        RootGrid.Children.Add(overlay);
        _lyricsEditorOverlay = overlay;

        void SizeCard()
        {
            double w = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 900;
            double h = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : 640;
            card.Width = Math.Max(320, Math.Min(760, w * 0.96));
            card.Height = Math.Max(360, Math.Min(700, h * 0.88));
        }
        SizeCard();
        SizeChangedEventHandler onRootSizeChanged = (_, _) => SizeCard();
        RootGrid.SizeChanged += onRootSizeChanged;

        DispatcherTimer? timer = null;
        bool saving = false, closing = false;
        void CloseOverlay()
        {
            if (closing || saving) return; // 儲存中唔俾閂，免唔知存咗未
            closing = true;
            timer?.Stop();
            RootGrid.SizeChanged -= onRootSizeChanged;
            void Remove()
            {
                RootGrid.Children.Remove(overlay);
                if (_lyricsEditorOverlay == overlay)
                {
                    _lyricsEditorOverlay = null;
                    _closeLyricsEditorOverlay = null;
                }
                previousFocus?.Focus();
            }
            if (!Motion.Enabled)
            {
                overlay.BeginAnimation(OpacityProperty, null);
                Remove();
                return;
            }
            overlay.IsHitTestVisible = false;
            AnimateSpline(cardShift, TranslateTransform.YProperty,
                cardShift.Y, 8, 180);
            Motion.AnimateDouble(overlay, OpacityProperty, null, 0, 180,
                completed: Remove);
        }
        _closeLyricsEditorOverlay = CloseOverlay;
        overlay.MouseLeftButtonDown += (_, e) =>
        {
            // 照舊版：撳遮罩空白（唔係卡入面）即取消關閉。
            if (e.OriginalSource == overlay) CloseOverlay();
        };
        // Tab 焦點困喺卡入面循環，唔好走到遮罩底下嘅底欄／清單。
        card.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Tab) return;
            var focusables = new List<UIElement>();
            void Collect(DependencyObject node)
            {
                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                {
                    var child = VisualTreeHelper.GetChild(node, i);
                    if (child is UIElement el && el.Focusable
                        && el.IsVisible && el.IsEnabled
                        && child is TextBox or Button)
                        focusables.Add(el);
                    Collect(child);
                }
            }
            Collect(card);
            if (focusables.Count == 0) return;
            bool back = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            int idx = focusables.IndexOf(
                Keyboard.FocusedElement as UIElement ?? card);
            int next = idx < 0
                ? (back ? focusables.Count - 1 : 0)
                : (idx + (back ? -1 : 1) + focusables.Count)
                    % focusables.Count;
            focusables[next].Focus();
            e.Handled = true;
        };

        bool timeline = AppSettings.Get("lyricsEditorMode") == "timeline";
        void ApplyMode(bool toTimeline, bool sync)
        {
            if (sync && toTimeline != timeline)
            {
                // 切換前同步內容：改過原文就重砌逐行，改過逐行
                // 就寫返原文；冇改過就保留另一邊原樣，唔會無故
                // 加標籤頭／丟行。
                if (toTimeline && plainDirty) BuildRows(plainBox.Text);
                if (!toTimeline && rowsDirty)
                {
                    plainBox.Text = SerializeLyricEditRows(track, ReadRows());
                    plainDirty = false;
                }
            }
            timeline = toTimeline;
            plainBox.Visibility = timeline ? Visibility.Collapsed : Visibility.Visible;
            rowsScroll.Visibility = timeline ? Visibility.Visible : Visibility.Collapsed;
            addRowPanel.Visibility = timeline ? Visibility.Visible : Visibility.Collapsed;
            timelineJumpBtn.Visibility = timeline ? Visibility.Collapsed : Visibility.Visible;
            hint.Visibility = timeline ? Visibility.Visible : Visibility.Collapsed;
            plainModeBtn.SetResourceReference(Button.BackgroundProperty,
                timeline ? "HoverBrush" : "AccentBrush");
            plainModeBtn.SetResourceReference(Button.ForegroundProperty,
                timeline ? "TextBrush" : "OnAccentBrush");
            timelineModeBtn.SetResourceReference(Button.BackgroundProperty,
                timeline ? "AccentBrush" : "HoverBrush");
            timelineModeBtn.SetResourceReference(Button.ForegroundProperty,
                timeline ? "OnAccentBrush" : "TextBrush");
            AppSettings.Set("lyricsEditorMode", timeline ? "timeline" : "plain");
        }
        plainModeBtn.Click += (_, _) => ApplyMode(false, sync: true);
        timelineModeBtn.Click += (_, _) => ApplyMode(true, sync: true);
        timelineJumpBtn.Click += (_, _) => ApplyMode(true, sync: true);
        ApplyMode(timeline, sync: false);

        void FocusNewRow(LyricEditRow row)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                rowsScroll.ScrollToEnd();
                row.TextBox.Focus();
            }), DispatcherPriority.Background);
        }
        addBtn.Click += (_, _) =>
        {
            message.Text = "";
            FocusNewRow(AddRow(null, ""));
            rowsDirty = true;
        };
        addNowBtn.Click += (_, _) =>
        {
            if (TrackChanged())
            {
                message.Text = "已切換歌曲，無法以目前播放時間新增此行";
                return;
            }
            message.Text = "";
            FocusNewRow(AddRow(StampNow(), ""));
            rowsDirty = true;
        };

        void UpdateNow()
        {
            double t = TrackChanged() ? CurrentRelSecs() : StampNow();
            nowLabel.Text = "目前播放時間 "
                + ((int)(t / 60)).ToString(CultureInfo.InvariantCulture) + ":"
                + (t % 60).ToString("00.0", CultureInfo.InvariantCulture);
        }
        UpdateNow();
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => UpdateNow();
        timer.Start();

        // 入場：遮罩淡入＋卡輕升（熄界面動畫即時到位）。
        Motion.AnimateDouble(overlay, OpacityProperty, 0, 1, 220);
        AnimateSpline(cardShift, TranslateTransform.YProperty, 12, 0, 260);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (timeline && rows.Count > 0) rows[0].TextBox.Focus();
            else { plainBox.Focus(); plainBox.CaretIndex = 0; }
        }), DispatcherPriority.Background);

        save.Click += async (_, _) =>
        {
            if (saving || closing) return;
            if (timeline)
            {
                foreach (var r in rows)
                {
                    if (!TryParseLrcTime(r.TimeBox.Text, out _))
                    {
                        message.Text = "時間格式不正確，請用 mm:ss.xx（例如 01:23.45），或留空表示未設定時間";
                        r.TimeBox.Focus();
                        r.TimeBox.SelectAll();
                        return;
                    }
                }
            }
            string text = timeline
                ? SerializeLyricEditRows(track, ReadRows())
                : plainBox.Text;
            // 照舊版：儲存成功先閂彈窗；失敗留喺彈窗顯示原因，
            // 改好再存，唔會唔見編輯內容。
            saving = true;
            save.IsEnabled = false;
            cancel.IsEnabled = false;
            message.Text = "";
            try
            {
                await LyricsExtra.SaveEditedLyricsAsync(track, text);
                StatusText.Text = "歌詞已儲存";
                if (_current == track) _ = LoadLyricsAsync(track);
                saving = false;
                CloseOverlay();
            }
            catch (Exception ex)
            {
                saving = false;
                save.IsEnabled = true;
                cancel.IsEnabled = true;
                message.Text = $"歌詞儲存失敗：{ex.Message}";
                StatusText.Text = $"歌詞儲存失敗：{ex.Message}";
            }
        };
        cancel.Click += (_, _) => CloseOverlay();
    }

    // ---------- 逐行模式解析／寫出（照舊版 parseLyricRows /
    // serializeLyricsToLrc，另補 inline 無換行同多時間戳同行） ----------
    private static readonly Regex LyricMetaTag = new(
        @"^\[(ti|ar|al|by|offset|length|re|ve|x-song-path|x-online-cache):[^\]]*\]$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LyricTimeTag = new(
        @"\[(\d{1,3}):(\d{1,2}(?:[.:]\d{1,3})?)\]",
        RegexOptions.Compiled);

    private static List<(double? Time, string Text)> ParseLyricEditRows(string? text)
    {
        var rows = new List<(double?, string)>();
        if (string.IsNullOrWhiteSpace(text)) return rows;
        // [offset:±毫秒] 套入每行時間，寫出時唔再帶 offset 標籤，
        // 有效時間不變（跟 ParseLyrics：時間減 offset）。
        var offM = Regex.Match(text, @"\[offset:\s*([+-]?\d+)\s*\]",
            RegexOptions.IgnoreCase);
        double offsetSecs = offM.Success
            ? int.Parse(offM.Groups[1].Value, CultureInfo.InvariantCulture) / 1000.0
            : 0;
        foreach (string rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || LyricMetaTag.IsMatch(line)) continue;
            var matches = LyricTimeTag.Matches(line);
            if (matches.Count == 0)
            {
                string txt = Regex.Replace(line,
                    @"^\[(ti|ar|al|by|offset|length|re|ve|x-song-path|x-online-cache):[^\]]*\]\s*",
                    "", RegexOptions.IgnoreCase).Trim();
                if (txt.Length > 0) rows.Add((null, txt));
                continue;
            }
            // 逐段拆：[00:01]第一句[00:05]第二句；同一句多個時間戳
            // [00:01][00:05]同一句就展開成兩行，唔丟重複段時間。
            var pending = new List<double>();
            for (int i = 0; i < matches.Count; i++)
            {
                var m = matches[i];
                double t = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60
                    + double.Parse(m.Groups[2].Value.Replace(':', '.'),
                        CultureInfo.InvariantCulture)
                    - offsetSecs;
                int start = m.Index + m.Length;
                int end = i + 1 < matches.Count ? matches[i + 1].Index : line.Length;
                string content = line[start..end].Trim();
                if (content.Length == 0 || LyricMetaTag.IsMatch(content))
                {
                    pending.Add(Math.Max(0, t));
                    continue;
                }
                foreach (double p in pending) rows.Add((p, content));
                pending.Clear();
                rows.Add((Math.Max(0, t), content));
            }
        }
        return rows;
    }

    private static string SerializeLyricEditRows(
        Track track, List<(double? Time, string Text)> rows)
    {
        var outLines = new List<string>();
        string CleanHead(string? v) => (v ?? "")
            .Replace("[", "").Replace("]", "").Replace("\n", " ").Trim();
        if (CleanHead(track.Title).Length > 0)
            outLines.Add("[ti:" + CleanHead(track.Title) + "]");
        if (CleanHead(track.Artist).Length > 0)
            outLines.Add("[ar:" + CleanHead(track.Artist) + "]");
        if (CleanHead(track.Album).Length > 0)
            outLines.Add("[al:" + CleanHead(track.Album) + "]");

        var cleaned = new List<(double? Time, string Text)>();
        foreach (var (time, rawText) in rows)
        {
            string txt = (rawText ?? "").Trim();
            if (txt.Length == 0 || LyricMetaTag.IsMatch(txt)) continue;
            double? t = time;
            var m = LyricTimeTag.Match(txt);
            if (m.Success && t == null)
                t = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60
                    + double.Parse(m.Groups[2].Value.Replace(':', '.'),
                        CultureInfo.InvariantCulture);
            txt = LyricTimeTag.Replace(txt, "");
            txt = Regex.Replace(txt,
                @"^\[(ti|ar|al|by|offset|length|re|ve|x-song-path|x-online-cache):[^\]]*\]\s*",
                "", RegexOptions.IgnoreCase).Trim();
            if (txt.Length > 0) cleaned.Add((t, txt));
        }
        // 全部行都有時間先按時間排序；有未設時間嘅行保留原次序
        // 交錯寫，唔搬去檔尾（照舊版，免重開編輯器唔見行）。
        if (cleaned.Count > 0 && cleaned.All(r => r.Time != null))
            cleaned = cleaned.OrderBy(r => r.Time!.Value).ToList();
        foreach (var (t, txt) in cleaned)
            outLines.Add(t == null ? txt : "[" + FormatLrcTime(t) + "]" + txt);
        return string.Join("\n", outLines) + "\n";
    }

    private static string FormatLrcTime(double? t)
    {
        if (t == null || double.IsNaN(t.Value)) return "";
        double v = Math.Max(0, t.Value);
        int m = (int)(v / 60);
        double s = v - m * 60;
        int si = (int)s;
        int cs = (int)Math.Round((s - si) * 100);
        if (cs >= 100) { si++; cs = 0; }
        if (si >= 60) { m++; si -= 60; }
        return m.ToString("00", CultureInfo.InvariantCulture) + ":"
            + si.ToString("00", CultureInfo.InvariantCulture) + "."
            + cs.ToString("00", CultureInfo.InvariantCulture);
    }

    // 空白 = 未設定時間（回 true、time=null）；格式錯回 false。
    // 接受 mm:ss.xx，亦接受淨秒數（例如 83.45）。
    private static bool TryParseLrcTime(string? str, out double? time)
    {
        time = null;
        string s = (str ?? "").Trim();
        if (s.Length == 0) return true;
        var m = Regex.Match(s, @"^(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?$");
        if (m.Success)
        {
            int sec = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            if (sec >= 60) return false;
            double t = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60 + sec;
            if (m.Groups[3].Success)
                t += int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture)
                    / Math.Pow(10, m.Groups[3].Value.Length);
            time = t;
            return true;
        }
        if (double.TryParse(s.Replace(':', '.'),
                NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                out double secs) && secs >= 0)
        {
            time = secs;
            return true;
        }
        return false;
    }
}
