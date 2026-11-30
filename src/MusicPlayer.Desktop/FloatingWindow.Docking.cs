using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MusicPlayer.Application;
using PixelRect = System.Drawing.Rectangle;
using PixelSize = System.Drawing.Size;
using Screen = System.Windows.Forms.Screen;

namespace MusicPlayer.Desktop;

public partial class FloatingWindow
{
    private static readonly TimeSpan RevealDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan HideDelay = TimeSpan.FromMilliseconds(750);
    private readonly DispatcherTimer hoverTimer = new(DispatcherPriority.Input);
    private HwndSource? source;
    private FloatingDock? dock;
    private Size expandedDips;
    private bool collapsed;
    private bool moving;
    private bool usingKeyboard;
    private bool layoutQueued;

    private void InitializeDocking()
    {
        expandedDips = new(Width, Height);
        hoverTimer.Tick += OnHoverTimeout;
        IsVisibleChanged += (_, _) =>
        {
            hoverTimer.Stop();
            usingKeyboard = false;
            if (IsVisible && dock is not null)
            {
                ApplyDock(collapsed: false);
                ScheduleForPointer(IsMouseOver);
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowFrameHelper.Apply(this);
        source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source?.AddHook(OnWindowMessage);
    }

    protected override void OnClosed(EventArgs e)
    {
        hoverTimer.Stop();
        hoverTimer.Tick -= OnHoverTimeout;
        source?.RemoveHook(OnWindowMessage);
        source = null;
        base.OnClosed(e);
    }

    internal void PlaceNear(Window main)
    {
        if (source is null) return;
        var work = Screen.FromHandle(new WindowInteropHelper(main).Handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(main);
        var size = PanelSize(dpi);
        int x = Math.Max(work.Left, work.Right - size.Width - Pixels(22, dpi.DpiScaleX));
        int y = Math.Max(work.Top, work.Bottom - size.Height - Pixels(22, dpi.DpiScaleY));
        Place(new(x, y, Math.Min(size.Width, work.Width), Math.Min(size.Height, work.Height)));
    }

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        e.Handled = true;
        usingKeyboard = false;
        hoverTimer.Stop();
        DragMove();
    }

    private void PressHandle(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        ApplyDock(collapsed: false);
        // The pointer is still inside the expanded panel, even when a drag starts on the tab.
        StartDrag(sender, e);
    }

    private void RevealHandle(object sender, RoutedEventArgs e)
    {
        usingKeyboard = true;
        ApplyDock(collapsed: false);
        ReturnButton.Focus();
    }

    private nint OnWindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int EnterSizeMove = 0x0231, ExitSizeMove = 0x0232;
        const int DisplayChange = 0x007E, SettingChange = 0x001A, SetWorkArea = 0x002F;
        switch (message)
        {
            case EnterSizeMove:
                moving = true;
                usingKeyboard = false;
                hoverTimer.Stop();
                if (collapsed) ApplyDock(collapsed: false);
                break;
            case ExitSizeMove:
                moving = false;
                Dispatcher.InvokeAsync(DockAfterDrop, DispatcherPriority.Loaded);
                break;
            case DisplayChange:
            case SettingChange when wParam == SetWorkArea:
                QueueLayout();
                break;
        }
        return 0;
    }

    private void DockAfterDrop()
    {
        if (!IsVisible || exiting || moving || source is null || !GetWindowRect(source.Handle, out var frame)) return;
        var work = Screen.FromHandle(source.Handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        dock = FloatingDock.FromDrop(frame.ToRectangle(), work, Pixels(12, dpi.DpiScaleX), dock?.Edge);
        if (dock is not null) ApplyDock(collapsed: false);
        ScheduleForPointer(IsMouseOver);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        QueueLayout();
    }

    private void QueueLayout()
    {
        if (dock is null || layoutQueued || exiting) return;
        layoutQueued = true;
        Dispatcher.InvokeAsync(() =>
        {
            layoutQueued = false;
            if (IsVisible && !moving && !exiting)
            {
                ApplyDock(collapsed);
                ScheduleForPointer(IsMouseOver);
            }
        }, DispatcherPriority.Loaded);
    }

    private void ApplyDock(bool collapsed)
    {
        hoverTimer.Stop();
        if (dock is null || source is null || exiting) return;
        var work = Screen.FromHandle(source.Handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        var tab = new PixelSize(Pixels(18, dpi.DpiScaleX), Pixels(56, dpi.DpiScaleY));
        if (!Place(dock.Bounds(work, PanelSize(dpi), tab, collapsed))) return;

        bool returnFocus = collapsed && IsActive && IsKeyboardFocusWithin;
        this.collapsed = collapsed;
        Grip.Width = dock.IsVertical ? 4 : 24;
        Grip.Height = dock.IsVertical ? 24 : 4;
        PlayerPanel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        EdgeHandle.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
        if (returnFocus) EdgeHandle.Focus();
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        ScheduleForPointer(inside: true);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        usingKeyboard = false;
        ScheduleForPointer(inside: false);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        ScheduleForPointer(IsMouseOver);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (MediaKeys.HandleBracket(e, model, run)) return;
        if (dock is null) return;
        usingKeyboard = true;
        hoverTimer.Stop();
        if (!collapsed && e.Key == Key.Escape)
        {
            ApplyDock(collapsed: true);
            e.Handled = true;
        }
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        usingKeyboard = false;
        ScheduleForPointer(IsMouseOver);
    }

    private void ScheduleForPointer(bool inside)
    {
        hoverTimer.Stop();
        if (dock is null || moving || exiting || usingKeyboard || !IsVisible || IsMouseCaptureWithin) return;
        if (collapsed && inside) hoverTimer.Interval = RevealDelay;
        else if (!collapsed && !inside) hoverTimer.Interval = HideDelay;
        else return;
        hoverTimer.Start();
    }

    private void OnHoverTimeout(object? sender, EventArgs e)
    {
        hoverTimer.Stop();
        if (IsVisible && !moving && !exiting && !usingKeyboard && !IsMouseCaptureWithin)
            ApplyDock(!collapsed);
    }

    private static int Pixels(double dips, double scale) => (int)Math.Round(dips * scale);
    private PixelSize PanelSize(DpiScale dpi) =>
        new(Pixels(expandedDips.Width, dpi.DpiScaleX), Pixels(expandedDips.Height, dpi.DpiScaleY));

    private bool Place(PixelRect bounds)
    {
        // Resize the actual HWND, leaving other applications clickable outside the visible handle.
        const uint KeepZOrder = 0x0004, NoActivate = 0x0010;
        return source is not null && bounds.Width > 0 && bounds.Height > 0 &&
            SetWindowPos(source.Handle, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height, KeepZOrder | NoActivate);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly PixelRect ToRectangle() => PixelRect.FromLTRB(Left, Top, Right, Bottom);
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out NativeRect bounds);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
