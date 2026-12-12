using System.Drawing;
using System.Runtime.InteropServices;
using MusicPlayer.Application;
using Forms = System.Windows.Forms;

namespace MusicPlayer.Desktop;

internal sealed partial class FloatingWindow
{
    private const int AlwaysOnTop = 0x00000008, ToolWindow = 0x00000080, AppWindow = 0x00040000, NoActivateStyle = 0x08000000;
    private const uint KeepSize = 0x0001, KeepPosition = 0x0002, KeepZOrder = 0x0004, NoActivate = 0x0010;
    private const int ExtendedStyle = -20;
    private static readonly nint TopmostWindow = new(-1);
    private readonly Forms.Timer hoverTimer = new();
    private readonly Forms.Timer dragTimer = new() { Interval = 16 };
    private readonly Forms.Timer layeringTimer = new() { Interval = 1000 };
    private FloatingDock? dock;
    private Point? freeAnchor;
    private Point press, windowAtPress;
    private bool dragging, reflowQueued;

    private void InitializePositioning()
    {
        hoverTimer.Tick += (_, _) =>
        {
            hoverTimer.Stop();
            if (Visible && !dragTimer.Enabled && !VolumeIsDragging() && Bounds.Contains(Forms.Cursor.Position) == compact)
                ApplyPresentation(!compact);
        };
        dragTimer.Tick += TrackDrag;
        layeringTimer.Tick += (_, _) => RecoverLayering();
    }

    public void PlaceNear(nint mainWindow)
    {
        var work = Forms.Screen.FromHandle(mainWindow).WorkingArea;
        int inset = (int)Math.Round((22 + KnobSize / 2d) * GetDpiForWindow(mainWindow) / 96d);
        freeAnchor = new(work.Right - inset, work.Bottom - inset);
        ApplyPresentation(compact: true);
    }

    protected override void WndProc(ref Forms.Message message)
    {
        const int MouseActivate = 0x0021, DisplayChange = 0x007E, SettingChange = 0x001A, SetWorkArea = 0x002F, DpiChanged = 0x02E0;
        if (message.Msg == MouseActivate)
        {
            message.Result = 3; // MA_NOACTIVATE still delivers the pointer event.
            return;
        }
        base.WndProc(ref message);
        if (message.Msg is DisplayChange or DpiChanged || message.Msg == SettingChange && message.WParam == SetWorkArea)
            QueueReflow();
    }

    private void QueueReflow()
    {
        if (!IsHandleCreated || !Visible || reflowQueued || Disposing) return;
        reflowQueued = true;
        BeginInvoke(() =>
        {
            reflowQueued = false;
            if (IsDisposed || !Visible || dragTimer.Enabled) return;
            ApplyPresentation(compact);
            ScheduleHover();
        });
    }

    private void ApplyPresentation(bool compact)
    {
        hoverTimer.Stop();
        var hwnd = Handle;
        var anchor = freeAnchor ??= CenterOf(Bounds);
        var work = dock is null ? Forms.Screen.FromPoint(anchor).WorkingArea : Forms.Screen.FromHandle(hwnd).WorkingArea;
        var panelSize = new Size(Px(362), Px(105));
        var handle = new Size(Px(18), Px(56));
        var size = compact ? new Size(Px(KnobSize), Px(KnobSize)) : panelSize;
        var bounds = dock?.Bounds(work, panelSize, handle, compact) ?? FloatingDock.FreeBounds(work, size, anchor);
        if (bounds.IsEmpty || !SetWindowPos(hwnd, TopmostWindow, bounds.X, bounds.Y, bounds.Width, bounds.Height, NoActivate)) return;
        PresentControls(compact);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); ScheduleHover(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); ScheduleHover(); }
    protected override void OnMouseDown(Forms.MouseEventArgs e) { base.OnMouseDown(e); StartDrag(e); }

    private void ObservePointer(Forms.Control control)
    {
        // WinForms sends leave/enter between child controls as well as at the outer edge.
        control.MouseEnter += (_, _) => ScheduleHover();
        control.MouseLeave += (_, _) => ScheduleHover();
        control.MouseCaptureChanged += (_, _) => ScheduleHover();
    }

    private bool VolumeIsDragging() => panel?.VolumeHasCapture == true;

    private void ScheduleHover()
    {
        hoverTimer.Stop();
        if (dragTimer.Enabled || !Visible || VolumeIsDragging() || Bounds.Contains(Forms.Cursor.Position) != compact) return;
        hoverTimer.Interval = compact ? 150 : 750;
        hoverTimer.Start();
    }

    private void StartDrag(Forms.MouseEventArgs e)
    {
        if (e.Button != Forms.MouseButtons.Left || !Visible) return;
        press = Forms.Cursor.Position;
        windowAtPress = Bounds.Location;
        hoverTimer.Stop();
        dragging = false;
        dragTimer.Start();
    }

    private void TrackDrag(object? sender, EventArgs e)
    {
        var current = Forms.Cursor.Position;
        int button = Forms.SystemInformation.MouseButtonsSwapped ? 0x02 : 0x01;
        if ((GetAsyncKeyState(button) & 0x8000) == 0)
        {
            dragTimer.Stop();
            if (dragging) DockAfterDrop();
            else if (compact) ApplyPresentation(compact: false);
            dragging = false;
            ScheduleHover();
            return;
        }
        int dx = current.X - press.X, dy = current.Y - press.Y;
        var dragSize = Forms.SystemInformation.DragSize;
        if (!dragging && Math.Abs(dx) < dragSize.Width && Math.Abs(dy) < dragSize.Height) return;
        dragging = true;
        SetWindowPos(Handle, 0, windowAtPress.X + dx, windowAtPress.Y + dy, 0, 0, KeepSize | KeepZOrder | NoActivate);
    }

    private void DockAfterDrop()
    {
        var dropped = Bounds;
        dock = FloatingDock.FromDrop(dropped, Forms.Screen.FromHandle(Handle).WorkingArea, Px(12), dock?.Edge);
        freeAnchor = CenterOf(dropped);
        ApplyPresentation(compact);
    }

    private void RecoverLayering()
    {
        const uint PreviousWindow = 3, OwnerWindow = 4;
        const int TransparentStyle = 0x20, Cloaked = 14;
        var overlay = Handle;
        if ((GetWindowLongPtr(overlay, ExtendedStyle).ToInt64() & AlwaysOnTop) == 0)
        {
            SetWindowPos(overlay, TopmostWindow, 0, 0, 0, 0, KeepSize | KeepPosition | NoActivate);
            return;
        }

        // Inspect only windows already above us, and avoid competing with system surfaces or owned popups.
        var bounds = Bounds;
        var candidate = GetWindow(overlay, PreviousWindow);
        for (int count = 0; candidate != 0 && count < 64; count++, candidate = GetWindow(candidate, PreviousWindow))
        {
            long style = GetWindowLongPtr(candidate, ExtendedStyle).ToInt64();
            if ((style & AlwaysOnTop) == 0) break;
            if ((style & TransparentStyle) != 0 || !IsWindowVisible(candidate) || IsIconic(candidate) || GetWindow(candidate, OwnerWindow) != 0)
                continue;
            if (!GetWindowRect(candidate, out var cover) || !bounds.IntersectsWith(cover.ToRectangle())) continue;
            GetWindowThreadProcessId(GetShellWindow(), out var shellProcess);
            GetWindowThreadProcessId(candidate, out var candidateProcess);
            if (candidateProcess == 0 || candidateProcess == shellProcess) continue;
            if (DwmGetWindowAttribute(candidate, Cloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            SetWindowPos(overlay, TopmostWindow, 0, 0, 0, 0, KeepSize | KeepPosition | NoActivate);
            return;
        }
    }

    private int Px(int size) => (int)Math.Round(size * (double)Math.Max(96u, GetDpiForWindow(Handle)) / 96);
    private static Point CenterOf(Rectangle bounds) => new(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint relationship);
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out NativeRect bounds);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
}
