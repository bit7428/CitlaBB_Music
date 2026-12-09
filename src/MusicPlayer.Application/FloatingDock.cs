using System.Drawing;

namespace MusicPlayer.Application;

public enum ScreenEdge { Left, Right, Top, Bottom }

// Work exclusively in one monitor's physical pixel coordinates, including negative origins.
public sealed class FloatingDock
{
    private readonly double centerFraction;
    public ScreenEdge Edge { get; }
    public bool IsVertical => Edge is ScreenEdge.Left or ScreenEdge.Right;

    private FloatingDock(ScreenEdge edge, double centerFraction)
    {
        Edge = edge;
        this.centerFraction = Math.Clamp(centerFraction, 0, 1);
    }

    public static FloatingDock? FromDrop(Rectangle window, Rectangle workArea, int tolerance, ScreenEdge? previous = null)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0 || window.Width <= 0 || window.Height <= 0)
            return null;

        (ScreenEdge Edge, int Gap)[] edges =
        [
            (ScreenEdge.Left, Math.Max(0, window.Left - workArea.Left)),
            (ScreenEdge.Right, Math.Max(0, workArea.Right - window.Right)),
            (ScreenEdge.Top, Math.Max(0, window.Top - workArea.Top)),
            (ScreenEdge.Bottom, Math.Max(0, workArea.Bottom - window.Bottom))
        ];
        var closest = edges.OrderBy(edge => edge.Gap).ThenBy(edge => edge.Edge != previous).First();
        if (closest.Gap > tolerance) return null;
        double center = closest.Edge is ScreenEdge.Left or ScreenEdge.Right
            ? (window.Top - workArea.Top + window.Height / 2d) / workArea.Height
            : (window.Left - workArea.Left + window.Width / 2d) / workArea.Width;
        return new(closest.Edge, center);
    }

    public Rectangle Bounds(Rectangle workArea, Size fullSize, Size verticalHandle, bool collapsed)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0) return Rectangle.Empty;
        int width = Math.Clamp(fullSize.Width, 1, workArea.Width);
        int height = Math.Clamp(fullSize.Height, 1, workArea.Height);
        var visible = new Size(width, height);
        if (collapsed)
        {
            var tab = IsVertical ? verticalHandle : new Size(verticalHandle.Height, verticalHandle.Width);
            visible = new(Math.Clamp(tab.Width, 1, width), Math.Clamp(tab.Height, 1, height));
        }
        // Center the tab on the expanded panel, so revealing it keeps the pointer inside.
        if (IsVertical)
        {
            int x = Edge == ScreenEdge.Left ? workArea.Left : workArea.Right - visible.Width;
            int y = workArea.Top + Offset(workArea.Height, height) + (height - visible.Height) / 2;
            return new(new Point(x, y), visible);
        }
        int left = workArea.Left + Offset(workArea.Width, width) + (width - visible.Width) / 2;
        int top = Edge == ScreenEdge.Top ? workArea.Top : workArea.Bottom - visible.Height;
        return new(new Point(left, top), visible);
    }

    public static Rectangle FreeBounds(Rectangle workArea, Size size, Point anchor)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0) return Rectangle.Empty;
        int width = Math.Clamp(size.Width, 1, workArea.Width);
        int height = Math.Clamp(size.Height, 1, workArea.Height);
        return new(Math.Clamp(anchor.X - width / 2, workArea.Left, workArea.Right - width),
            Math.Clamp(anchor.Y - height / 2, workArea.Top, workArea.Bottom - height), width, height);
    }

    private int Offset(int span, int size) =>
        Math.Clamp((int)Math.Round(centerFraction * span - size / 2d), 0, span - size);
}
