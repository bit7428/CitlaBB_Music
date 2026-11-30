using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using MusicPlayer.Application;

namespace MusicPlayer.Desktop;

public partial class FloatingWindow : Window
{
    private readonly PlayerViewModel model;
    private readonly Action restoreMain;
    private readonly Action exitPlayer;
    private readonly Action<Func<Task>> run;
    private readonly DispatcherTimer progressTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(350) };
    private bool exiting;

    public FloatingWindow(PlayerViewModel model, Action restoreMain, Action exitPlayer, Action<Func<Task>> run)
    {
        InitializeComponent();
        DataContext = this.model = model;
        this.restoreMain = restoreMain;
        this.exitPlayer = exitPlayer;
        this.run = run;
        InitializeDocking();
        progressTimer.Tick += (_, _) => RefreshProgress();
        Loaded += (_, _) => { RefreshProgress(); progressTimer.Start(); };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { RefreshProgress(); progressTimer.Start(); }
            else progressTimer.Stop();
        };
        Closed += (_, _) => progressTimer.Stop();
    }

    private void RefreshProgress()
    {
        if (!IsVisible) return;
        var timeline = model.ReadTimeline();
        var duration = Math.Max(0, timeline.DurationMs);
        FloatingProgress.Value = duration > 0 ? Math.Clamp((double)timeline.PositionMs / duration, 0, 1) : 0;
        FloatingPositionText.Text = PlaybackScrubber.FormatTime(timeline.PositionMs);
        FloatingDurationText.Text = duration > 0 ? PlaybackScrubber.FormatTime(duration) : "—";
    }

    internal void PrepareExit()
    {
        exiting = true;
        hoverTimer.Stop();
        progressTimer.Stop();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (exiting || Dispatcher.HasShutdownStarted) return;
        e.Cancel = true;
        // Closing the compact controller returns to the library, keeping a visible entry point.
        Dispatcher.BeginInvoke(restoreMain);
    }

    private void Restore(object sender, RoutedEventArgs e) => restoreMain();
    private void Exit(object sender, RoutedEventArgs e) => exitPlayer();
    private void Previous(object sender, RoutedEventArgs e) => run(model.PreviousAsync);
    private void Pause(object sender, RoutedEventArgs e) => model.Pause();
    private void Next(object sender, RoutedEventArgs e) => run(model.NextAsync);
}
