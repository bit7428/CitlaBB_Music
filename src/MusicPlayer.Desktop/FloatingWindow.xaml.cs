using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MusicPlayer.Application;
using MusicPlayer.Domain;
using PlaybackModeValue = MusicPlayer.Domain.PlaybackMode;

namespace MusicPlayer.Desktop;

public sealed partial class FloatingWindow : Window
{
    private const double CompactWidth = 38, CompactHeight = 38, ExpandedWidth = 362, ExpandedHeight = 105;
    private readonly PlayerViewModel model;
    private readonly FloatingControlViewModel controls;
    private readonly DispatcherTimer hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer layeringTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer progressTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool compact = true;
    private bool dragging;

    public FloatingWindow(PlayerViewModel model, Action restoreMain, Action exitPlayer, Action<Func<Task>> run)
    {
        this.model = model;
        controls = new(model, restoreMain, Hide, exitPlayer, run);
        DataContext = controls;
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyNativeStyle();
        MouseEnter += (_, _) => ScheduleHover(expand: true);
        MouseLeave += (_, _) => ScheduleHover(expand: false);
        MouseLeftButtonDown += HandleMouseDown;
        hoverTimer.Tick += (_, _) =>
        {
            hoverTimer.Stop();
            if (IsMouseOver && compact) Present(false);
            else if (!IsMouseOver && !compact) Present(true);
        };
        layeringTimer.Tick += (_, _) => RecoverLayering();
        progressTimer.Tick += (_, _) => RefreshTimeline();
        model.PropertyChanged += PlaybackChanged;
        Closed += (_, _) =>
        {
            model.PropertyChanged -= PlaybackChanged;
            hoverTimer.Stop();
            layeringTimer.Stop();
            progressTimer.Stop();
        };
    }

    public void PlaceNear(nint mainWindow)
    {
        var work = System.Windows.Forms.Screen.FromHandle(mainWindow).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        Width = CompactWidth;
        Height = CompactHeight;
        Left = work.Right / dpi.DpiScaleX - Width - 22;
        Top = work.Bottom / dpi.DpiScaleY - Height - 22;
        Present(true);
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        EnsureTopmost();
        layeringTimer.Start();
        progressTimer.Start();
    }

    private void HandleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.OriginalSource is Button or ComboBox or Slider) return;
        if (compact)
        {
            Present(false);
            e.Handled = true;
            return;
        }
        dragging = true;
        try { DragMove(); } catch (InvalidOperationException) { }
        dragging = false;
        e.Handled = true;
    }

    private void ScheduleHover(bool expand)
    {
        hoverTimer.Stop();
        if (dragging || (expand && !compact) || (!expand && compact)) return;
        hoverTimer.Interval = expand ? TimeSpan.FromMilliseconds(150) : TimeSpan.FromMilliseconds(750);
        hoverTimer.Start();
    }

    private void Present(bool collapsed)
    {
        hoverTimer.Stop();
        var centerX = Left + Width / 2;
        var centerY = Top + Height / 2;
        compact = collapsed;
        Width = collapsed ? CompactWidth : ExpandedWidth;
        Height = collapsed ? CompactHeight : ExpandedHeight;
        Left = centerX - Width / 2;
        Top = centerY - Height / 2;
        CompactView.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
        ExpandedView.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        EnsureTopmost();
    }

    private void PlaybackChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(PlayerViewModel.Playback) or nameof(PlayerViewModel.Volume)) || compact) return;
        if (e.PropertyName == nameof(PlayerViewModel.Playback))
        {
            RefreshTimeline();
        }
    }

    private void RefreshTimeline()
    {
        if (compact) return;
        var timeline = model.ReadTimeline();
        Timeline.Text = $"{PlaybackScrubber.FormatTime(timeline.PositionMs)} / {(timeline.DurationMs > 0 ? PlaybackScrubber.FormatTime(timeline.DurationMs) : "—")}";
        Progress.Value = timeline.DurationMs > 0 ? Math.Clamp((double)timeline.PositionMs / timeline.DurationMs, 0, 1) : 0;
    }

    private void ApplyNativeStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongPtr(hwnd, ExtendedStyle).ToInt64();
        SetWindowLongPtr(hwnd, ExtendedStyle, new nint(style | ToolWindow | NoActivate | TopmostStyle));
        HwndSource.FromHwnd(hwnd)?.AddHook(WindowProc);
    }

    private nint WindowProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == MouseActivate)
        {
            handled = true;
            return NoActivateResult;
        }
        return 0;
    }

    private void EnsureTopmost()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0) SetWindowPos(hwnd, TopmostWindow, 0, 0, 0, 0, KeepPosition | KeepSize | NoActivateFlag);
    }

    private void RecoverLayering()
    {
        if (!IsVisible || dragging) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        GetWindowThreadProcessId(hwnd, out var ownProcess);
        var candidate = GetWindow(hwnd, PreviousWindow);
        for (var count = 0; candidate != 0 && count < 64; count++, candidate = GetWindow(candidate, PreviousWindow))
        {
            var style = GetWindowLongPtr(candidate, ExtendedStyle).ToInt64();
            if ((style & TopmostStyle) == 0) break;
            if (!IsWindowVisible(candidate) || GetWindow(candidate, OwnerWindow) != 0) continue;
            GetWindowThreadProcessId(candidate, out var candidateProcess);
            if (candidateProcess == 0 || candidateProcess == ownProcess || !GetWindowRect(candidate, out var rect)) continue;
            var bounds = new System.Drawing.Rectangle(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
            var overlay = new System.Drawing.Rectangle((int)Left, (int)Top, (int)ActualWidth, (int)ActualHeight);
            if (overlay.IntersectsWith(bounds)) { EnsureTopmost(); return; }
        }
    }

    private const int ExtendedStyle = -20, MouseActivate = 0x21;
    private const long ToolWindow = 0x80, NoActivate = 0x08000000, TopmostStyle = 0x8;
    private const nint TopmostWindow = -1, NoActivateResult = 3;
    private const uint PreviousWindow = 3, OwnerWindow = 4, KeepSize = 1, KeepPosition = 2, NoActivateFlag = 0x10;

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint relationship);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint process);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
}

internal sealed class FloatingControlViewModel : INotifyPropertyChanged
{
    private readonly PlayerViewModel model;
    private readonly Action restore, hide, exit;
    private readonly Action<Func<Task>> run;
    public FloatingControlViewModel(PlayerViewModel model, Action restore, Action hide, Action exit, Action<Func<Task>> run)
    {
        this.model = model; this.restore = restore; this.hide = hide; this.exit = exit; this.run = run;
        model.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(PlayerViewModel.CurrentTitle) or nameof(PlayerViewModel.PauseLabel) or nameof(PlayerViewModel.PlaybackMode) or nameof(PlayerViewModel.Volume)) NotifyAll(); };
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    public string CurrentTitle => model.CurrentTitle == "尚未播放" ? "未播放歌曲" : model.CurrentTitle;
    public string PauseLabel => model.PauseLabel;
    public int Volume { get => model.Volume; set => model.Volume = value; }
    public IReadOnlyList<string> PlaybackModes { get; } = ["正序循环", "反序循环", "随机循环", "单曲循环"];
    public string PlaybackMode
    {
        get => model.PlaybackMode switch { PlaybackModeValue.Reverse => "反序循环", PlaybackModeValue.Shuffle => "随机循环", PlaybackModeValue.RepeatOne => "单曲循环", _ => "正序循环" };
        set => model.Mode(value switch { "反序循环" => PlaybackModeValue.Reverse, "随机循环" => PlaybackModeValue.Shuffle, "单曲循环" => PlaybackModeValue.RepeatOne, _ => PlaybackModeValue.Forward });
    }
    public ICommand PreviousCommand => new RelayCommand(() => run(model.PreviousAsync));
    public ICommand PauseCommand => new RelayCommand(model.Pause);
    public ICommand NextCommand => new RelayCommand(() => run(model.NextAsync));
    public ICommand RestoreCommand => new RelayCommand(restore);
    public ICommand HideCommand => new RelayCommand(hide);
    public ICommand ExitCommand => new RelayCommand(exit);
    private void NotifyAll() { foreach (var name in new[] { nameof(CurrentTitle), nameof(PauseLabel), nameof(PlaybackMode), nameof(Volume) }) PropertyChanged?.Invoke(this, new(name)); }
}

internal sealed class RelayCommand(Action execute) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => execute();
}
