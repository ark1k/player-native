using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shell;

namespace MusicPlayerNative;

// 新增／改名播放清單：照舊版覆蓋式彈窗——主視窗入面全窗
// 半透明遮罩＋置中圓角卡，唔再開系統視窗（之前 PromptText
// 彈個白色 Window，同成個程式樣唔夾）。音樂照播；Enter 確定、
// Esc／撳遮罩／取消關閉，Esc 唔順手退出全螢幕。
public partial class MainWindow
{
    private Grid? _playlistNameOverlay;
    private Action? _closePlaylistNamePrompt;

    private void OpenPlaylistNamePrompt(
        string title, string initial, Action<string> onConfirm)
    {
        if (_playlistNameOverlay != null) return; // 已開住，唔疊多層
        var previousFocus = Keyboard.FocusedElement;

        var titleText = new TextBlock
        {
            Text = title, FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleText.SetResourceReference(
            TextBlock.ForegroundProperty, "TextBrush");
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
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(
            new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(titleText);
        Grid.SetColumn(closeBtn, 1);
        head.Children.Add(closeBtn);

        var label = new TextBlock
        {
            Text = "播放清單名稱", FontSize = 12.5,
            Margin = new Thickness(0, 16, 0, 7),
        };
        label.SetResourceReference(
            TextBlock.ForegroundProperty, "MutedBrush");

        var box = new TextBox
        {
            Text = initial, FontSize = 14,
            Padding = new Thickness(12, 9, 12, 9),
            BorderThickness = new Thickness(1),
        };
        box.SetResourceReference(TextBox.BackgroundProperty, "InputBrush");
        box.SetResourceReference(TextBox.ForegroundProperty, "TextBrush");
        box.SetResourceReference(TextBox.BorderBrushProperty, "BorderBrush");
        box.SetResourceReference(TextBox.CaretBrushProperty, "TextBrush");

        var cancelBtn = new Button
        {
            Content = "取消", FontSize = 13.5, Height = 38,
            Padding = new Thickness(20, 0, 20, 0),
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
        };
        cancelBtn.SetResourceReference(
            Button.BackgroundProperty, "HoverBrush");
        cancelBtn.SetResourceReference(
            Button.ForegroundProperty, "TextBrush");
        var okBtn = new Button
        {
            Content = "確定", FontSize = 13.5, Height = 38,
            Padding = new Thickness(20, 0, 20, 0),
            Margin = new Thickness(8, 0, 0, 0),
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
            IsEnabled = initial.Trim().Length > 0,
        };
        okBtn.SetResourceReference(Button.BackgroundProperty, "AccentBrush");
        okBtn.SetResourceReference(
            Button.ForegroundProperty, "OnAccentBrush");
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(okBtn);

        var panel = new StackPanel { Margin = new Thickness(20, 18, 20, 18) };
        panel.Children.Add(head);
        panel.Children.Add(label);
        panel.Children.Add(box);
        panel.Children.Add(buttons);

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
        Panel.SetZIndex(overlay, 1002); // 歌詞／加入清單彈窗之上
        RootGrid.Children.Add(overlay);
        _playlistNameOverlay = overlay;

        void SizeCard()
        {
            double w = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 900;
            card.Width = Math.Max(300, Math.Min(420, w * 0.94));
        }
        SizeCard();
        SizeChangedEventHandler onRootSizeChanged = (_, _) => SizeCard();
        RootGrid.SizeChanged += onRootSizeChanged;

        bool closing = false;
        void CloseOverlay(Action? after = null)
        {
            if (closing) return;
            closing = true;
            RootGrid.SizeChanged -= onRootSizeChanged;
            void Remove()
            {
                RootGrid.Children.Remove(overlay);
                if (_playlistNameOverlay == overlay)
                {
                    _playlistNameOverlay = null;
                    _closePlaylistNamePrompt = null;
                }
                previousFocus?.Focus();
                after?.Invoke();
            }
            if (!Motion.Enabled)
            {
                overlay.BeginAnimation(OpacityProperty, null);
                Remove();
                return;
            }
            overlay.IsHitTestVisible = false;
            Motion.AnimateDouble(overlay, OpacityProperty, null, 0, 180,
                completed: Remove);
        }
        _closePlaylistNamePrompt = () => CloseOverlay();

        void Confirm()
        {
            string name = box.Text.Trim();
            if (name.Length == 0) { box.Focus(); return; }
            CloseOverlay(() => onConfirm(name));
        }

        closeBtn.Click += (_, _) => CloseOverlay();
        cancelBtn.Click += (_, _) => CloseOverlay();
        okBtn.Click += (_, _) => Confirm();
        overlay.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == overlay) CloseOverlay();
        };
        box.TextChanged += (_, _) =>
            okBtn.IsEnabled = box.Text.Trim().Length > 0;
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Confirm(); e.Handled = true; }
        };
        // Tab 焦點困喺卡入面循環，唔好跳去遮罩底下嘅控件。
        overlay.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Tab) return;
            var stops = new Control[] { box, cancelBtn, okBtn, closeBtn }
                .Where(c => c.IsEnabled).ToList();
            int i = stops.FindIndex(c => c.IsKeyboardFocused);
            bool back = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            int next = i < 0 ? 0
                : (i + (back ? -1 : 1) + stops.Count) % stops.Count;
            stops[next].Focus();
            e.Handled = true;
        };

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
        box.Focus();
        box.SelectAll();
    }
}
