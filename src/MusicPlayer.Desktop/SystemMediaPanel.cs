using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Windows.Media;

namespace MusicPlayer.Desktop;

internal sealed class SystemMediaPanel : IDisposable
{
    private readonly SystemMediaTransportControls controls;
    private readonly PlayerViewModel model;
    private readonly Dispatcher dispatcher;
    private readonly Action<Func<Task>> run;
    private bool disposed;

    private SystemMediaPanel(SystemMediaTransportControls controls, PlayerViewModel model, Dispatcher dispatcher, Action<Func<Task>> run)
    {
        this.controls = controls;
        this.model = model;
        this.dispatcher = dispatcher;
        this.run = run;
        Update();
        controls.ButtonPressed += OnButton;
        model.PropertyChanged += OnPlaybackChanged;
    }

    public static SystemMediaPanel? TryAttach(nint window, PlayerViewModel model, Dispatcher dispatcher, Action<Func<Task>> run)
    {
        try { return new(SystemMediaTransportControlsInterop.GetForWindow(window), model, dispatcher, run); }
        catch (Exception error) when (error is COMException or TypeInitializationException) { return null; }
    }

    private void OnPlaybackChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PlayerViewModel.Playback)) return;
        try { Update(); }
        catch (COMException) { /* The shell can become unavailable independently of audio playback. */ }
    }

    private void Update()
    {
        var state = model.Playback;
        if (state.IsOpening || state.Item is not { } item)
        {
            Reset();
            return;
        }
        var display = controls.DisplayUpdater;
        display.Type = MediaPlaybackType.Music;
        display.MusicProperties.Title = item.Title;
        display.Update();
        controls.IsPlayEnabled = controls.IsPauseEnabled = true;
        controls.IsPreviousEnabled = controls.IsNextEnabled = !state.IsPreview;
        controls.PlaybackStatus = state.IsPaused ? MediaPlaybackStatus.Paused : MediaPlaybackStatus.Playing;
        controls.IsEnabled = true;
    }

    private void Reset()
    {
        controls.IsEnabled = false;
        controls.PlaybackStatus = MediaPlaybackStatus.Closed;
        controls.DisplayUpdater.ClearAll();
        controls.DisplayUpdater.Update();
    }

    private void OnButton(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        var button = args.Button;
        dispatcher.BeginInvoke(() =>
        {
            if (disposed || model.Playback.IsOpening || model.Playback.Item is null) return;
            switch (button)
            {
                case SystemMediaTransportControlsButton.Play: run(() => model.SetPausedAsync(false)); break;
                case SystemMediaTransportControlsButton.Pause: run(() => model.SetPausedAsync(true)); break;
                case SystemMediaTransportControlsButton.Previous when model.CanSkip: run(model.PreviousAsync); break;
                case SystemMediaTransportControlsButton.Next when model.CanSkip: run(model.NextAsync); break;
            }
        });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        model.PropertyChanged -= OnPlaybackChanged;
        try { controls.ButtonPressed -= OnButton; Reset(); }
        catch (COMException) { }
    }
}
