using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shell;

namespace MusicPlayerNative;

// 確認／提示彈窗：照舊版覆蓋式（全窗遮罩＋置中圓角卡跟主題色），
// 唔再用系統 MessageBox 白色視窗。主視窗未起好之前嘅崩潰提示
// （App.xaml.cs）冇得覆蓋，嗰啲先保留系統框。
public partial class MainWindow
{
    private Grid? _confirmOverlay;
    private Action? _closeConfirmDialog;
    // 第二個確認/提示唔好靜默吞：舊版 overlay 喺度就 return，
    // 例如移除確認未答又彈存檔失敗提示，用戶永遠見唔到。入隊，
    // 目前嗰個閂咗先逐個顯示。
    private readonly Queue<(string Title, string Message,
        string? ConfirmText, Action? OnConfirm)> _confirmQueue = new();

    private void ShowConfirmDialog(string title, string message,
        string confirmText, Action onConfirm)
        => OpenConfirmDialog(title, message, confirmText, onConfirm);

    private void ShowInfoDialog(string title, string message)
        => OpenConfirmDialog(title, message, null, null);

    private void OpenConfirmDialog(string title, string message,
        string? confirmText, Action? onConfirm)
    {
        if (_confirmOverlay != null)
        {
            _confirmQueue.Enqueue((title, message, confirmText, onConfirm));
            return;
        }
        var previousFocus = Keyboard.FocusedElement;
        var titleText = new TextBlock
        {
            Text = title, FontSize = 17, FontWeight = FontWeights.SemiBold,
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var body = new TextBlock
        {
            Text = message, FontSize = 13.5, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 0), LineHeight = 20,
        };
        body.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var cancelBtn = new Button
        {
            Content = confirmText == null ? "確定" : "取消",
            FontSize = 13.5, Height = 38, Padding = new Thickness(20, 0, 20, 0),
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
        };
        cancelBtn.SetResourceReference(Button.BackgroundProperty,
            confirmText == null ? "AccentBrush" : "HoverBrush");
        cancelBtn.SetResourceReference(Button.ForegroundProperty,
            confirmText == null ? "OnAccentBrush" : "TextBrush");
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0),
        };
        buttons.Children.Add(cancelBtn);
        Button? okBtn = null;
        if (confirmText != null)
        {
            okBtn = new Button
            {
                Content = confirmText, FontSize = 13.5, Height = 38,
                Padding = new Thickness(20, 0, 20, 0),
                Margin = new Thickness(8, 0, 0, 0),
                BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
            };
            okBtn.SetResourceReference(Button.BackgroundProperty, "AccentBrush");
            okBtn.SetResourceReference(Button.ForegroundProperty, "OnAccentBrush");
            buttons.Children.Add(okBtn);
        }
        var panel = new StackPanel { Margin = new Thickness(20, 18, 20, 18) };
        panel.Children.Add(titleText);
        panel.Children.Add(body);
        panel.Children.Add(buttons);
        var cardShift = new TranslateTransform(0, 10);
        var card = new Border
        {
            CornerRadius = new CornerRadius(18), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = cardShift,
            Effect = new DropShadowEffect { BlurRadius = 40, ShadowDepth = 8, Opacity = 0.45 },
            Child = panel,
        };
        card.SetResourceReference(Border.BackgroundProperty, "BaseBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        WindowChrome.SetIsHitTestVisibleInChrome(card, true);
        var backdrop = new SolidColorBrush(Color.FromArgb(0x99, 0x04, 0x02, 0x0C));
        backdrop.Freeze();
        var overlay = new Grid { Background = backdrop, Opacity = 0 };
        overlay.Children.Add(card);
        Grid.SetRowSpan(overlay, Math.Max(1, RootGrid.RowDefinitions.Count));
        Grid.SetColumnSpan(overlay, Math.Max(1, RootGrid.ColumnDefinitions.Count));
        Panel.SetZIndex(overlay, 1003);
        RootGrid.Children.Add(overlay);
        _confirmOverlay = overlay;
        void SizeCard()
        {
            double w = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : 900;
            card.Width = Math.Max(300, Math.Min(440, w * 0.94));
        }
        SizeCard();
        SizeChangedEventHandler onSize = (_, _) => SizeCard();
        RootGrid.SizeChanged += onSize;
        bool closing = false;
        void CloseOverlay(Action? after = null)
        {
            if (closing) return;
            closing = true;
            RootGrid.SizeChanged -= onSize;
            void Remove()
            {
                RootGrid.Children.Remove(overlay);
                if (_confirmOverlay == overlay)
                {
                    _confirmOverlay = null;
                    _closeConfirmDialog = null;
                }
                previousFocus?.Focus();
                after?.Invoke();
                // 排隊中嘅下一個確認接住顯示（after 可能已經開咗
                // 新彈窗，嗰陣 _confirmOverlay 非空就等佢閂先）。
                if (_confirmOverlay == null && _confirmQueue.Count > 0)
                {
                    var next = _confirmQueue.Dequeue();
                    OpenConfirmDialog(next.Title, next.Message,
                        next.ConfirmText, next.OnConfirm);
                }
            }
            if (!Motion.Enabled)
            {
                overlay.BeginAnimation(OpacityProperty, null);
                Remove();
                return;
            }
            // 淡出期間保留 hit-test：舊版即刻熄，點擊穿透去
            // 下面清單/掣，關彈窗嗰下順手撳中其他嘢。
            Motion.AnimateDouble(overlay, OpacityProperty, null, 0, 180, completed: Remove);
        }
        _closeConfirmDialog = () => CloseOverlay();
        cancelBtn.Click += (_, _) => CloseOverlay();
        if (okBtn != null)
            okBtn.Click += (_, _) => CloseOverlay(onConfirm);
        overlay.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == overlay) CloseOverlay();
        };
        overlay.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && okBtn != null)
            {
                CloseOverlay(onConfirm);
                e.Handled = true;
            }
        };
        if (Motion.Enabled)
        {
            Motion.AnimateDouble(overlay, OpacityProperty, 0, 1, 180);
            Motion.AnimateDouble(cardShift, TranslateTransform.YProperty, 10, 0, 220);
        }
        else { overlay.Opacity = 1; cardShift.Y = 0; }
        (okBtn ?? cancelBtn).Focus();
    }

    // 迷你播放器拖檔入庫入口（MiniWindow 轉交）。
    internal void AddDroppedPathsFromMini(string[] paths)
        => _ = AddPathsToLibraryAsync(paths);
}
