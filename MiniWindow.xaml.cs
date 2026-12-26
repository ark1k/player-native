using System.Windows;
using System.Windows.Input;

namespace MusicPlayerNative;

public partial class MiniWindow : Window
{
    private readonly MainWindow _main;
    private bool _seekDragging;
    private double _seekFraction;
    private bool _syncing;

    public MiniWindow(MainWindow main)
    {
        _main = main;
        InitializeComponent();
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

    public void SyncFromMain()
    {
        _syncing = true;
        try
        {
            MiniTitle.Text = _main.NowTitleText.Text;
            MiniArtist.Text = _main.NowArtistText.Text;
            MiniCover.Source = _main.NowCoverImage.Source;
            MiniPlayButton.Content = _main.PlayButton.Content;
            MiniVolume.Value = _main.VolumeSlider.Value;
            MiniTimeCur.Text = _main.TimeCurText.Text;
            MiniTimeDur.Text = _main.TimeDurText.Text;
            if (!_seekDragging)
            {
                double frac = _main.CurrentSeekFraction();
                MiniSeekFill.Width = Math.Max(0, MiniSeekBar.ActualWidth * frac);
            }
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
        MiniPinButton.ToolTip = Topmost ? "置頂：開" : "置頂：關";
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
        MiniSeekFill.Width = MiniSeekBar.ActualWidth * _seekFraction;
        MiniSeekBar.CaptureMouse();
        e.Handled = true;
    }

    private void MiniSeek_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_seekDragging) return;
        _seekFraction = FractionFromMouse(e);
        MiniSeekFill.Width = MiniSeekBar.ActualWidth * _seekFraction;
    }

    private void MiniSeek_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seekDragging) return;
        _seekDragging = false;
        MiniSeekBar.ReleaseMouseCapture();
        _main.SeekToFraction(_seekFraction);
    }
}
