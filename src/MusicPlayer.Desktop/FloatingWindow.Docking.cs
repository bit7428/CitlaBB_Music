using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MusicPlayer.Application;
using PixelPoint = System.Drawing.Point;
using PixelRect = System.Drawing.Rectangle;
using PixelSize = System.Drawing.Size;
using Screen = System.Windows.Forms.Screen;

namespace MusicPlayer.Desktop;

public partial class FloatingWindow
{
    private static readonly TimeSpan RevealDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan HideDelay = TimeSpan.FromMilliseconds(750);
    private const double KnobSize = 38;
    private const uint KeepSize = 0x0001, KeepPosition = 0x0002, KeepZOrder = 0x0004, NoActivate = 0x0010, FrameChanged = 0x0020;
    private readonly DispatcherTimer hoverTimer = new(DispatcherPriority.Input);
    private readonly DispatcherTimer dragTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
    private HwndSource? source;
    private FloatingDock? dock;
    private PixelPoint? freeAnchor;
    private Size expandedDips;
    private PixelPoint pointerDown, windowAtPress;
    private bool collapsed = true;
    private bool dragging;
    private bool layoutQueued;

    private void InitializeDocking()
    {
        expandedDips = new(Width, Height);
        Width = Height = KnobSize;
        hoverTimer.Tick += OnHoverTimeout;
        dragTimer.Tick += TrackDrag;
        IsVisibleChanged += (_, _) =>
        {
            hoverTimer.Stop();
            dragTimer.Stop();
            dragging = false;
            if (IsVisible)
            {
                ApplyPresentation(compact: true);
                ScheduleForPointer(IsMouseOver);
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowFrameHelper.Apply(this);
        var handle = new WindowInteropHelper(this).Handle;
        const int ExtendedStyle = -20;
        const long ToolWindow = 0x00000080, AppWindow = 0x00040000, NoActivateWindow = 0x08000000;
        long style = GetWindowLongPtr(handle, ExtendedStyle).ToInt64();
        SetWindowLongPtr(handle, ExtendedStyle, (nint)((style | ToolWindow | NoActivateWindow) & ~AppWindow));
        SetWindowPos(handle, 0, 0, 0, 0, 0, KeepSize | KeepPosition | KeepZOrder | NoActivate | FrameChanged);
        source = HwndSource.FromHwnd(handle);
        source?.AddHook(OnWindowMessage);
    }

    protected override void OnClosed(EventArgs e)
    {
        hoverTimer.Stop();
        hoverTimer.Tick -= OnHoverTimeout;
        dragTimer.Stop();
        dragTimer.Tick -= TrackDrag;
        source?.RemoveHook(OnWindowMessage);
        source = null;
        base.OnClosed(e);
    }

    internal void PlaceNear(Window main)
    {
        new WindowInteropHelper(this).EnsureHandle();
        var work = Screen.FromHandle(new WindowInteropHelper(main).Handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(main);
        double inset = 22 + KnobSize / 2;
        freeAnchor = new(work.Right - Pixels(inset, dpi.DpiScaleX), work.Bottom - Pixels(inset, dpi.DpiScaleY));
        ApplyPresentation(compact: true);
    }

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || source is null || !GetCursorPos(out pointerDown)
            || !GetWindowRect(source.Handle, out var frame)) return;
        e.Handled = true;
        windowAtPress = frame.ToRectangle().Location;
        dragging = false;
        hoverTimer.Stop();
        dragTimer.Start();
    }

    // A background tool window may lose mouse capture when the pointer leaves its surface.
    // Poll the pressed pointer only during a drag gesture, keeping the other app active.
    private void TrackDrag(object? sender, EventArgs e)
    {
        int primaryButton = System.Windows.Forms.SystemInformation.MouseButtonsSwapped ? 0x02 : 0x01;
        if (source is null || (GetAsyncKeyState(primaryButton) & 0x8000) == 0 || !GetCursorPos(out var pointer))
        {
            dragTimer.Stop();
            if (dragging) DockAfterDrop();
            else if (collapsed) ApplyPresentation(compact: false);
            dragging = false;
            ScheduleForPointer(IsMouseOver);
            return;
        }
        int dx = pointer.X - pointerDown.X, dy = pointer.Y - pointerDown.Y;
        if (!dragging)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            if (Math.Abs(dx) < Pixels(SystemParameters.MinimumHorizontalDragDistance, dpi.DpiScaleX)
                && Math.Abs(dy) < Pixels(SystemParameters.MinimumVerticalDragDistance, dpi.DpiScaleY)) return;
            dragging = true;
        }
        SetWindowPos(source.Handle, 0, windowAtPress.X + dx, windowAtPress.Y + dy, 0, 0, KeepSize | KeepZOrder | NoActivate);
    }

    private void DockAfterDrop()
    {
        if (!IsVisible || exiting || source is null || !GetWindowRect(source.Handle, out var native)) return;
        var frame = native.ToRectangle();
        var area = Screen.FromHandle(source.Handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        dock = FloatingDock.FromDrop(frame, area, Pixels(12, dpi.DpiScaleX), dock?.Edge);
        freeAnchor = CenterOf(frame);
        ApplyPresentation(collapsed);
    }

    private void RevealHandle(object sender, RoutedEventArgs e) => ApplyPresentation(compact: false);

    private nint OnWindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int MouseActivate = 0x0021, DisplayChange = 0x007E, SettingChange = 0x001A, SetWorkArea = 0x002F;
        if (message == MouseActivate)
        {
            handled = true;
            return 3; // MA_NOACTIVATE: deliver the click while leaving the foreground window active.
        }
        if (message == DisplayChange || message == SettingChange && wParam == SetWorkArea) QueueLayout();
        return 0;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        QueueLayout();
    }

    private void QueueLayout()
    {
        if (layoutQueued || exiting) return;
        layoutQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            layoutQueued = false;
            if (!IsVisible || dragTimer.IsEnabled || exiting) return;
            ApplyPresentation(collapsed);
            ScheduleForPointer(IsMouseOver);
        }, DispatcherPriority.Loaded);
    }

    private void ApplyPresentation(bool compact)
    {
        hoverTimer.Stop();
        if (source is null || exiting || !GetWindowRect(source.Handle, out var native)) return;
        var anchor = freeAnchor ??= CenterOf(native.ToRectangle());
        var work = dock is null ? Screen.FromPoint(anchor).WorkingArea : Screen.FromHandle(source.Handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        var panel = new PixelSize(Pixels(expandedDips.Width, dpi.DpiScaleX), Pixels(expandedDips.Height, dpi.DpiScaleY));
        var knob = new PixelSize(Pixels(KnobSize, dpi.DpiScaleX), Pixels(KnobSize, dpi.DpiScaleY));
        var tab = new PixelSize(Pixels(18, dpi.DpiScaleX), Pixels(56, dpi.DpiScaleY));
        var bounds = dock?.Bounds(work, panel, tab, compact) ?? FloatingDock.FreeBounds(work, compact ? knob : panel, anchor);
        // Resize the actual HWND so the space left by the panel can be clicked through.
        if (bounds.IsEmpty || !SetWindowPos(source.Handle, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height, KeepZOrder | NoActivate)) return;

        collapsed = compact;
        PlayerPanel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        EdgeHandle.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        KnobMark.Visibility = dock is null ? Visibility.Visible : Visibility.Collapsed;
        Grip.Visibility = dock is null ? Visibility.Collapsed : Visibility.Visible;
        Grip.Width = dock?.IsVertical == true ? 4 : 24;
        Grip.Height = dock?.IsVertical == true ? 24 : 4;
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        ScheduleForPointer(inside: true);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        ScheduleForPointer(inside: false);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        ScheduleForPointer(IsMouseOver);
    }

    private void ScheduleForPointer(bool inside)
    {
        hoverTimer.Stop();
        if (dragTimer.IsEnabled || exiting || !IsVisible || IsMouseCaptureWithin || inside != collapsed) return;
        hoverTimer.Interval = collapsed ? RevealDelay : HideDelay;
        hoverTimer.Start();
    }

    private void OnHoverTimeout(object? sender, EventArgs e)
    {
        hoverTimer.Stop();
        if (IsVisible && !dragTimer.IsEnabled && !exiting && !IsMouseCaptureWithin)
            ApplyPresentation(compact: !collapsed);
    }

    private static PixelPoint CenterOf(PixelRect rectangle) => new(rectangle.X + rectangle.Width / 2, rectangle.Y + rectangle.Height / 2);
    private static int Pixels(double dips, double scale) => (int)Math.Round(dips * scale);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly PixelRect ToRectangle() => PixelRect.FromLTRB(Left, Top, Right, Bottom);
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out NativeRect bounds);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PixelPoint point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
