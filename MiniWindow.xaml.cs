using System.Windows;
using System.Windows.Input;

namespace MusicPlayerNative;

public partial class MiniWindow : Window
{
    private readonly MainWindow _main;
    private bool _seekDragging;
    private double _seekFraction;
    private bool _syncing;
    private double _uiScaleApplied = 1;
    private bool? _miniPlayIconState;

    public MiniWindow(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        ApplyUiScale();
        AllowDrop = true;
        PreviewDragOver += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            }
        };
        PreviewDrop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths
                && paths.Length > 0)
            {
                e.Handled = true;
                _main.AddDroppedPathsFromMini(paths);
            }
        };
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) DragMove();
        };
        Closing += (_, e) =>
        {
            // 迷你視窗 X 只還原主視窗，唔結束程式（跟舊版）
            e.Cancel = true;
            _main.RestoreFromMini();
        };
    }

    // 迷你播放器跟主窗 uiScale 一齊縮（決定跟，唔好主窗放大
    // 迷你窗仲係細字）：內容 LayoutTransform，視窗大細/上下限
    // 同比例；用戶拉闊過嘅闊度按比例保留，唔重置返 420。
    private void ApplyUiScale()
    {
        double scale = Math.Clamp(
            AppSettings.GetDouble("uiScale", 1.0), 0.8, 1.4);
        if (Math.Abs(scale - _uiScaleApplied) < 0.001
            && Content is System.Windows.Controls.Grid)
            return;
        double ratio = scale / _uiScaleApplied;
        _uiScaleApplied = scale;
        if (Content is System.Windows.Controls.Grid root)
            root.LayoutTransform = Math.Abs(scale - 1) < 0.001
                ? System.Windows.Media.Transform.Identity
                : new System.Windows.Media.ScaleTransform(scale, scale);
        MinWidth = 340 * scale;
        MinHeight = 104 * scale;
        MaxHeight = 104 * scale;
        Width = Math.Max(MinWidth, Width * ratio);
        Height = 104 * scale;
    }

    public void SyncFromMain()
    {
        ApplyUiScale();
        // 字體跟主窗（包括字體資料夾揀嘅字體）。
        if (!ReferenceEquals(FontFamily, _main.FontFamily))
            FontFamily = _main.FontFamily;
        _syncing = true;
        try
        {
            // 只喺值真係變先寫，免每 100ms 觸發排版
            if (MiniTitle.Text != _main.NowTitleText.Text)
            {
                MiniTitle.Text = _main.NowTitleText.Text;
                Motion.FadeIn(MiniTitle);
            }
            if (MiniArtist.Text != _main.NowArtistText.Text)
            {
                MiniArtist.Text = _main.NowArtistText.Text;
                Motion.FadeIn(MiniArtist);
            }
            if (MiniCover.Source != _main.NowCoverImage.Source)
            {
                MiniCover.Source = _main.NowCoverImage.Source;
                Motion.FadeIn(MiniCover);
            }
            // 圓角跟右欄 CoverCornerRadius；切 UI 版本半徑變但
            // 大細唔變，同步嗰陣重剪 clip 先跟得上。
            RoundedCoverClip.Refresh(MiniCover);
            // 播放/暫停圖示同主窗一樣交叉淡化，狀態冇變唔重播
            if (_miniPlayIconState == null)
            {
                MiniPlayIcon.Visibility = _main.IsPlayingState
                    ? Visibility.Collapsed : Visibility.Visible;
                MiniPauseIcon.Visibility = _main.IsPlayingState
                    ? Visibility.Visible : Visibility.Collapsed;
            }
            else if (_miniPlayIconState != _main.IsPlayingState)
            {
                Motion.CrossfadeIcons(
                    _main.IsPlayingState ? MiniPauseIcon : MiniPlayIcon,
                    _main.IsPlayingState ? MiniPlayIcon : MiniPauseIcon);
            }
            _miniPlayIconState = _main.IsPlayingState;
            if (Math.Abs(MiniVolume.Value - _main.VolumeSlider.Value) > 0.01) MiniVolume.Value = _main.VolumeSlider.Value;
            if (MiniTimeCur.Text != _main.TimeCurText.Text) MiniTimeCur.Text = _main.TimeCurText.Text;
            if (MiniTimeDur.Text != _main.TimeDurText.Text) MiniTimeDur.Text = _main.TimeDurText.Text;
            if (!_seekDragging)
                MiniSeekFillScale.ScaleX = _main.CurrentSeekFraction();
        }
        finally { _syncing = false; }
    }

    private void MiniPlay_Click(object sender, RoutedEventArgs e) => _main.TogglePlayPause();
    private void MiniPrev_Click(object sender, RoutedEventArgs e) => _main.PlayRelativePublic(-1);
    private void MiniNext_Click(object sender, RoutedEventArgs e) => _main.PlayRelativePublic(1);
    private void MiniExpand_Click(object sender, RoutedEventArgs e) => _main.RestoreFromMini();

    private void MiniPin_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        MiniPinButton.Opacity = Topmost ? 1.0 : 0.45;
    }

    private void MiniVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing) return;
        _main.VolumeSlider.Value = e.NewValue;
    }

    private double FractionFromMouse(MouseEventArgs e)
    {
        double w = MiniSeekBar.ActualWidth;
        return w <= 0 ? 0 : Math.Clamp(e.GetPosition(MiniSeekBar).X / w, 0, 1);
    }

    private void MiniSeek_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _seekDragging = true;
        _seekFraction = FractionFromMouse(e);
        MiniSeekFillScale.ScaleX = _seekFraction;
        MiniSeekBar.CaptureMouse();
        e.Handled = true;
    }

    private void MiniSeek_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_seekDragging) return;
        _seekFraction = FractionFromMouse(e);
        MiniSeekFillScale.ScaleX = _seekFraction;
    }

    private void MiniSeek_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seekDragging) return;
        _seekDragging = false;
        MiniSeekBar.ReleaseMouseCapture();
        _main.SeekToFraction(_seekFraction);
    }
}
