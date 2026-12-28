using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace MusicPlayerNative;

// Discord 設定照舊版：預覽（個人資料卡＋會員名單）、狀態文本、
// 應用程式名稱、三行選項、隱藏詳細、專輯封面、上載、徽章、
// 時間、Client ID（密碼框）、Asset Key。連接狀態/連接掣/複製
// 狀態用戶講明唔要，呢度唔加。
public partial class MainWindow
{
    private Border? _discordPreviewPanel;
    private TextBlock? _dcAppHead, _dcLine1, _dcLine2, _dcLine3;
    private TextBlock? _dcMemberStatus, _dcPausedNote, _dcBadgeText;
    private Image? _dcCoverImg;
    private Border? _dcCoverFallback;
    private Grid? _dcProgWrap;
    private Border? _dcProgFill;
    private TextBlock? _dcTimeCur, _dcTimeDur;

    private static string DiscordFieldKind(string? value, string def)
    {
        string v = (value ?? "").Trim();
        return v switch
        {
            "title" or "{title}" => "title",
            "artist" or "{artist}" => "artist",
            "album" or "{album}" => "album",
            "none" or "" => v == "none" ? "none" : def,
            // 舊原生版自訂模板：保留送出，選項顯示用預設，
            // 用戶一揀選項先覆寫，唔會開設定就冇咗自訂內容。
            _ => def,
        };
    }

    private FrameworkElement DiscordSelect(string key, string label,
        (string Value, string Text)[] options, string def)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var caption = new TextBlock { Text = label, FontSize = 13.5, Margin = new Thickness(0, 0, 0, 6) };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        panel.Children.Add(caption);
        var box = new ComboBox { Height = 38, FontSize = 14, Padding = new Thickness(12, 8, 12, 8) };
        foreach (var (value, text) in options)
            box.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        string current = key.StartsWith("discordLine")
            ? DiscordFieldKind(AppSettings.Get(key), def)
            : (AppSettings.Get(key) ?? def).Trim();
        int idx = Array.FindIndex(options, o => o.Value == current);
        if (idx < 0 && current.Length > 0)
        {
            // 徽章自訂 Asset Key 等舊值：加返做選項，唔好開設定就洗走。
            box.Items.Add(new ComboBoxItem { Content = current, Tag = current });
            idx = box.Items.Count - 1;
        }
        box.SelectedIndex = Math.Max(0, idx);
        bool ready = false;
        box.SelectionChanged += (_, _) =>
        {
            if (!ready) return;
            if (box.SelectedItem is ComboBoxItem item && item.Tag is string v)
                AppSettings.Set(key, v);
            RefreshDiscordPreview();
        };
        ready = true;
        panel.Children.Add(box);
        return panel;
    }

    private FrameworkElement DiscordSelectRow(string key, string label,
        (string Value, string Text)[] options, string def)
        => DiscordSelect(key, label, options, def);

    private FrameworkElement DiscordTextRow(string key, string label,
        string def = "", bool password = false, int maxLength = 0)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var caption = new TextBlock { Text = label, FontSize = 13.5, Margin = new Thickness(0, 0, 0, 6) };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        panel.Children.Add(caption);
        string initial = AppSettings.Get(key) ?? def;
        if (password)
        {
            var box = new PasswordBox
            {
                Password = initial, FontSize = 13.5, MinHeight = 38,
                Padding = new Thickness(12, 8, 12, 8), BorderThickness = new Thickness(1),
                MaxLength = maxLength > 0 ? maxLength : 0,
            };
            box.SetResourceReference(PasswordBox.BackgroundProperty, "InputBrush");
            box.SetResourceReference(PasswordBox.ForegroundProperty, "TextBrush");
            box.SetResourceReference(PasswordBox.BorderBrushProperty, "BorderBrush");
            box.SetResourceReference(PasswordBox.CaretBrushProperty, "TextBrush");
            box.PasswordChanged += (_, _) =>
            {
                AppSettings.Set(key, box.Password.Trim());
                RefreshDiscordPreview();
            };
            panel.Children.Add(box);
        }
        else
        {
            var box = new TextBox
            {
                Text = initial, FontSize = 13.5, MinHeight = 38,
                Padding = new Thickness(12, 8, 12, 8), BorderThickness = new Thickness(1),
                MaxLength = maxLength > 0 ? maxLength : 0,
                FontWeight = FontWeights.Medium,
            };
            box.SetResourceReference(TextBox.BackgroundProperty, "InputBrush");
            box.SetResourceReference(TextBox.ForegroundProperty, "TextBrush");
            box.SetResourceReference(TextBox.BorderBrushProperty, "BorderBrush");
            box.SetResourceReference(TextBox.CaretBrushProperty, "TextBrush");
            box.SetResourceReference(TextBox.SelectionBrushProperty, "AccentBrush");
            box.TextChanged += (_, _) =>
            {
                AppSettings.Set(key, box.Text);
                RefreshDiscordPreview();
            };
            panel.Children.Add(box);
        }
        return panel;
    }

    private TextBlock DiscordSubhead(string text)
    {
        var t = new TextBlock
        {
            Text = text, FontSize = 13, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 20, 0, 2),
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return t;
    }

    private void BuildDiscordSettings(StackPanel discord)
    {
        // 預覽插去 Discord 卡頂部（標題下面），照舊版次序。
        BuildDiscordPreviewPanel();
        discord.Children.Add(DiscordSubhead("Discord 狀態"));
        discord.Children.Add(DiscordSelectRow("discordStatusText", "狀態文本",
            new[]
            {
                ("line1", "第 1 行 · 歌曲名稱"),
                ("line2", "第 2 行 · 藝術家"),
                ("line3", "第 3 行 · 專輯"),
                ("app", "應用程式名稱"),
            }, "line1"));
        discord.Children.Add(DiscordTextRow("discordAppName",
            "應用程式名稱（留空保留原始名稱）", "Music Player", maxLength: 40));
        discord.Children.Add(DiscordSubhead("Discord 卡"));
        var lineOptions = new[]
        {
            ("title", "歌曲名稱"), ("artist", "藝術家"),
            ("album", "專輯"), ("none", "無"),
        };
        discord.Children.Add(DiscordSelectRow("discordLine1", "第 1 行", lineOptions, "title"));
        discord.Children.Add(DiscordSelectRow("discordLine2", "第 2 行", lineOptions, "artist"));
        discord.Children.Add(DiscordSelectRow("discordLine3", "第 3 行", lineOptions, "album"));
        var hide = SettingCheck("discordHideDetails", "隱藏詳細信息");
        hide.Click += (_, _) => RefreshDiscordPreview();
        discord.Children.Add(hide);
        var showCover = SettingCheck("discordShowCover", "專輯封面", def: true);
        showCover.Click += (_, _) => RefreshDiscordPreview();
        discord.Children.Add(showCover);
        discord.Children.Add(DiscordSelectRow("discordBadge", "徽章",
            new[]
            {
                ("none", "無"), ("app", "應用程式圖標"),
                ("playing", "播放中圖標"),
            }, "none"));
        var showTime = SettingCheck("discordShowTime", "顯示時間", def: true);
        showTime.Click += (_, _) => RefreshDiscordPreview();
        discord.Children.Add(showTime);
        discord.Children.Add(DiscordSubhead("連接 Discord"));
        discord.Children.Add(DiscordTextRow("discordClientId",
            "Discord 應用程式 Client ID（可選，留空使用內置）",
            password: true, maxLength: 24));
        // 提示放標籤，唔好用 def 當 placeholder：舊版提示文字
        // 變成輸入框真值，用戶一打字就連提示一齊存入設定。
        discord.Children.Add(DiscordTextRow("discordAssetKey",
            "圖片 Asset Key（可選，留空用預設圖，填 none 不顯示）",
            maxLength: 32));
        RefreshDiscordPreview();
    }

    private void BuildDiscordPreviewPanel()
    {
        if (SettingsCatDiscord.Child is not StackPanel root) return;
        if (_discordPreviewPanel != null)
            root.Children.Remove(_discordPreviewPanel);

        TextBlock MakeText(double size, bool bold = false, bool muted = false)
        {
            var t = new TextBlock
            {
                FontSize = size,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            t.SetResourceReference(TextBlock.ForegroundProperty,
                muted ? "MutedBrush" : "TextBrush");
            return t;
        }
        Border Card(UIElement child)
        {
            var b = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14),
                Margin = new Thickness(0, 6, 0, 0),
                Child = child,
            };
            b.SetResourceReference(Border.BackgroundProperty, "InputBrush");
            b.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
            return b;
        }

        _dcAppHead = MakeText(13, bold: true, muted: true);
        _dcLine1 = MakeText(15, bold: true);
        _dcLine2 = MakeText(13.5);
        _dcLine3 = MakeText(13.5, muted: true);
        _dcCoverImg = new Image
        {
            Width = 72, Height = 72, Stretch = Stretch.UniformToFill,
            Visibility = Visibility.Collapsed,
        };
        _dcCoverFallback = new Border
        {
            Width = 72, Height = 72,
            Child = new TextBlock
            {
                Text = "♪", FontSize = 30,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.White,
            },
        };
        _dcCoverFallback.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        // 預覽封面圓角跟右欄（CoverCornerRadius ui_V1 6／XP 3）。
        _dcCoverFallback.SetResourceReference(
            Border.CornerRadiusProperty, "CoverCornerRadius");
        _dcBadgeText = MakeText(11, bold: true);
        _dcBadgeText.HorizontalAlignment = HorizontalAlignment.Right;
        _dcBadgeText.VerticalAlignment = VerticalAlignment.Bottom;
        // 封面圖本身要俾圓角 Border 包住先剪到四角（之前淨係
        // fallback 圓、圖方形蓋上面）；badge 留喺外面唔俾剪。
        var coverInner = new Grid();
        coverInner.Children.Add(_dcCoverFallback);
        coverInner.Children.Add(_dcCoverImg);
        var coverBorder = new Border
        {
            Width = 72, Height = 72, ClipToBounds = true,
            Child = coverInner,
        };
        coverBorder.SetResourceReference(
            Border.CornerRadiusProperty, "CoverCornerRadius");
        var coverGrid = new Grid { Width = 72, Height = 72 };
        coverGrid.Children.Add(coverBorder);
        coverGrid.Children.Add(_dcBadgeText);

        var lines = new StackPanel { Margin = new Thickness(14, 0, 0, 0) };
        lines.Children.Add(_dcLine1);
        lines.Children.Add(_dcLine2);
        lines.Children.Add(_dcLine3);
        var main = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(coverGrid, Dock.Left);
        main.Children.Add(coverGrid);
        main.Children.Add(lines);

        _dcProgFill = new Border { Height = 5, CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        _dcProgFill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        var progTrack = new Border { Height = 5, CornerRadius = new CornerRadius(3) };
        progTrack.SetResourceReference(Border.BackgroundProperty, "SelectedBrush");
        var progGrid = new Grid();
        progGrid.Children.Add(progTrack);
        progGrid.Children.Add(_dcProgFill);
        _dcTimeCur = MakeText(12, muted: true);
        _dcTimeDur = MakeText(12, muted: true);
        _dcTimeDur.HorizontalAlignment = HorizontalAlignment.Right;
        var times = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        times.Children.Add(_dcTimeCur);
        times.Children.Add(_dcTimeDur);
        _dcProgWrap = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        _dcProgWrap.RowDefinitions.Add(new RowDefinition());
        _dcProgWrap.RowDefinitions.Add(new RowDefinition());
        _dcProgWrap.Children.Add(progGrid);
        Grid.SetRow(times, 1);
        _dcProgWrap.Children.Add(times);
        _dcProgWrap.SizeChanged += (_, _) => RefreshDiscordPreviewProgress();

        var profile = new StackPanel();
        profile.Children.Add(_dcAppHead);
        profile.Children.Add(main);
        profile.Children.Add(_dcProgWrap);

        _dcMemberStatus = MakeText(13.5, muted: true);
        _dcPausedNote = MakeText(12, muted: true);
        _dcPausedNote.Text = "已暫停，卡片會按「暫停時顯示」設定處理。";
        _dcPausedNote.TextWrapping = TextWrapping.Wrap;
        _dcPausedNote.Margin = new Thickness(0, 8, 0, 0);
        var avatar = new Ellipse { Width = 40, Height = 40 };
        avatar.SetResourceReference(Shape.FillProperty, "AccentBrush");
        var memberLines = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        memberLines.Children.Add(MakeText(14, bold: true));
        ((TextBlock)memberLines.Children[0]).Text = "你 ♪";
        memberLines.Children.Add(_dcMemberStatus);
        var member = new DockPanel();
        DockPanel.SetDock(avatar, Dock.Left);
        member.Children.Add(avatar);
        member.Children.Add(memberLines);
        var memberPanel = new StackPanel();
        memberPanel.Children.Add(member);
        memberPanel.Children.Add(_dcPausedNote);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new StackPanel();
        left.Children.Add(MakeText(12.5, muted: true));
        ((TextBlock)left.Children[0]).Text = "個人資料卡";
        left.Children.Add(Card(profile));
        var right = new StackPanel();
        right.Children.Add(MakeText(12.5, muted: true));
        ((TextBlock)right.Children[0]).Text = "會員名單";
        right.Children.Add(Card(memberPanel));
        Grid.SetColumn(right, 2);
        grid.Children.Add(left);
        grid.Children.Add(right);

        var wrap = new StackPanel { Margin = new Thickness(0, 10, 0, 4) };
        wrap.Children.Add(DiscordSubhead("預覽"));
        wrap.Children.Add(grid);
        _discordPreviewPanel = new Border { Child = wrap };
        // 標題+副題之後、Rich Presence 開關之前。
        root.Children.Insert(Math.Min(2, root.Children.Count), _discordPreviewPanel);
    }

    internal void RefreshDiscordPreview()
    {
        if (_dcAppHead == null) return;
        var details = DiscordDetailsSettings.Load();
        string app = details.AppName.Trim().Length > 0
            ? details.AppName.Trim() : "Music Player";
        _dcAppHead.Text = $"聽 {app}";
        bool playing = _output?.PlaybackState == NAudio.Wave.PlaybackState.Playing;
        bool paused = _current == null || !playing;
        if (!details.Enabled || _current == null)
        {
            _dcLine1!.Text = details.Enabled ? "尚未選擇歌曲" : "Rich Presence 已關閉";
            _dcLine2!.Text = "";
            _dcLine3!.Text = "";
            _dcMemberStatus!.Text = details.Enabled ? "尚未播放歌曲" : "";
            _dcPausedNote!.Visibility = Visibility.Collapsed;
            _dcCoverImg!.Visibility = Visibility.Collapsed;
            _dcCoverFallback!.Visibility = Visibility.Visible;
            _dcBadgeText!.Text = "";
            _dcProgWrap!.Visibility = Visibility.Collapsed;
            return;
        }
        var (line1, line2, line3) = details.BuildLines(_current, paused);
        _dcLine1!.Text = line1 ?? "正在播放音樂";
        _dcLine2!.Text = line2 ?? "";
        _dcLine3!.Text = line3 ?? "";
        string statusVal = details.StatusText.Trim() switch
        {
            "line2" => line2 ?? "",
            "line3" => line3 ?? "",
            "app" => app,
            _ => line1 ?? "",
        };
        _dcMemberStatus!.Text = statusVal.Length > 0 ? $"{app} · {statusVal}" : app;
        _dcPausedNote!.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
        bool showCover = details.ShowCover && !details.HideDetails
            && _current.CoverThumb != null;
        _dcCoverImg!.Source = showCover ? _current.CoverThumb : null;
        _dcCoverImg.Visibility = showCover ? Visibility.Visible : Visibility.Collapsed;
        _dcCoverFallback!.Visibility = details.HideDetails
            ? Visibility.Collapsed
            : showCover ? Visibility.Collapsed : Visibility.Visible;
        _dcBadgeText!.Text = details.Badge.Trim().ToLowerInvariant() switch
        {
            "app" => "⬢",
            "playing" => "▶",
            "" or "none" => "",
            _ => "⬢",
        };
        _dcProgWrap!.Visibility = details.ShowTime && !details.HideDetails
            ? Visibility.Visible : Visibility.Collapsed;
        RefreshDiscordPreviewProgress();
    }

    private void RefreshDiscordPreviewProgress()
    {
        if (_dcProgWrap == null || _dcProgFill == null) return;
        double dur = CurrentRelDuration();
        double pos = CurrentRelSecs();
        double w = _dcProgWrap.ActualWidth;
        _dcProgFill.Width = dur > 0 && w > 0
            ? Math.Clamp(pos / dur, 0, 1) * w : 0;
        _dcTimeCur!.Text = Track.FormatTime(pos);
        _dcTimeDur!.Text = Track.FormatTime(dur);
    }
}
