using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MusicPlayer.Application;

namespace MusicPlayer.Desktop;

public partial class TransportSliders : UserControl
{
    private readonly PlaybackScrubber scrubber = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private bool painting, dragging;
    private long paintedMedia;

    public TransportSliders()
    {
        InitializeComponent();
        timer.Tick += (_, _) => Refresh();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { Refresh(); timer.Start(); }
            else { timer.Stop(); dragging = false; scrubber.FinishDrag(); }
        };
        Unloaded += (_, _) => timer.Stop();
    }

    private void Refresh()
    {
        if (DataContext is not PlayerViewModel model) return;
        var timeline = model.ReadTimeline();
        scrubber.Update(timeline);
        paintedMedia = timeline.MediaId;
        painting = true;
        try
        {
            SeekSlider.Maximum = Math.Max(1, scrubber.DurationMs);
            SeekSlider.IsEnabled = scrubber.CanSeek;
            SeekSlider.Value = scrubber.PositionMs;
            PositionText.Text = PlaybackScrubber.FormatTime(scrubber.PositionMs);
            DurationText.Text = scrubber.DurationMs > 0 ? PlaybackScrubber.FormatTime(scrubber.DurationMs) : "—";
        }
        finally { painting = false; }
    }

    private void PositionChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (painting || !IsLoaded || !scrubber.CanSeek || DataContext is not PlayerViewModel model) return;
        var ms = (long)e.NewValue;
        if (dragging) scrubber.Preview(ms);
        else model.Seek(paintedMedia, ms);
        PositionText.Text = PlaybackScrubber.FormatTime(ms);
    }

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        dragging = true;
        scrubber.BeginDrag();
    }

    private void EndDrag(object sender, MouseButtonEventArgs e) => Commit();
    private void CaptureLost(object sender, MouseEventArgs e)
    {
        if (!SeekSlider.IsMouseCaptureWithin) Commit();
    }

    private void Commit()
    {
        if (!dragging) return;
        dragging = false;
        if (scrubber.FinishDrag() is { } selection && DataContext is PlayerViewModel model)
            model.Seek(selection.MediaId, selection.PositionMs);
    }
}
