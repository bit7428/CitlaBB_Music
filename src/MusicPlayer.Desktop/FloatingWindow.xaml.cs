using System.ComponentModel;
using System.Windows;

namespace MusicPlayer.Desktop;

public partial class FloatingWindow : Window
{
    private readonly PlayerViewModel model;
    private readonly Action restoreMain;
    private readonly Action exitPlayer;
    private readonly Action<Func<Task>> run;
    private bool exiting;

    public FloatingWindow(PlayerViewModel model, Action restoreMain, Action exitPlayer, Action<Func<Task>> run)
    {
        InitializeComponent();
        DataContext = this.model = model;
        this.restoreMain = restoreMain;
        this.exitPlayer = exitPlayer;
        this.run = run;
        InitializeDocking();
    }

    internal void PrepareExit()
    {
        exiting = true;
        hoverTimer.Stop();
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
