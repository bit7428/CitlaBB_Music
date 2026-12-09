using System.Drawing;
using MusicPlayer.Application;
using Xunit;

namespace MusicPlayer.Tests;

public class FloatingDockTests
{
    private static readonly Rectangle Work = new(100, 50, 1000, 700);
    private static readonly Size Panel = new(320, 120);
    private static readonly Size Handle = new(18, 56);

    [Theory]
    [InlineData(ScreenEdge.Left, 108, 330, 100, 330, 100, 362)]
    [InlineData(ScreenEdge.Right, 775, 330, 780, 330, 1082, 362)]
    [InlineData(ScreenEdge.Top, 445, 60, 445, 50, 577, 50)]
    [InlineData(ScreenEdge.Bottom, 445, 623, 445, 630, 577, 732)]
    public void Drop_snaps_the_panel_and_collapses_to_a_handle_inside_its_footprint(
        ScreenEdge side, int x, int y, int fullX, int fullY, int tabX, int tabY)
    {
        var dock = FloatingDock.FromDrop(new Rectangle(new Point(x, y), Panel), Work, 12);
        Assert.NotNull(dock);
        Assert.Equal(side, dock.Edge);
        var full = dock.Bounds(Work, Panel, Handle, collapsed: false);
        var tab = dock.Bounds(Work, Panel, Handle, collapsed: true);
        Assert.Equal(new Rectangle(new Point(fullX, fullY), Panel), full);
        var size = side is ScreenEdge.Left or ScreenEdge.Right ? Handle : new Size(Handle.Height, Handle.Width);
        Assert.Equal(new Rectangle(new Point(tabX, tabY), size), tab);
        Assert.True(full.Contains(tab));
        Assert.True(Work.Contains(full));
    }

    [Fact]
    public void Dragging_away_clears_the_dock_and_near_a_corner_the_closer_edge_wins()
    {
        Assert.Null(FloatingDock.FromDrop(new(113, 180, 320, 120), Work, 12));
        Assert.Equal(ScreenEdge.Left, FloatingDock.FromDrop(new(112, 180, 320, 120), Work, 12)?.Edge);
        Assert.Equal(ScreenEdge.Top, FloatingDock.FromDrop(new(110, 52, 320, 120), Work, 12)?.Edge);
        Assert.Equal(ScreenEdge.Top, FloatingDock.FromDrop(new(100, 50, 320, 120), Work, 12, ScreenEdge.Top)?.Edge);
        Assert.Equal(ScreenEdge.Right, FloatingDock.FromDrop(new(799, 260, 320, 120), Work, 12)?.Edge);
    }

    [Fact]
    public void Reflow_preserves_relative_position_on_another_monitor_at_a_different_scale()
    {
        var dock = FloatingDock.FromDrop(new(2, 480, 320, 120), new(0, 0, 1920, 1080), 12)!;
        var second = new Rectangle(-1280, 60, 1280, 800);
        var scaledPanel = new Size(480, 180);
        var scaledTab = new Size(27, 84);
        Assert.Equal(new(-1280, 370, 480, 180), dock.Bounds(second, scaledPanel, scaledTab, false));
        Assert.Equal(new(-1280, 418, 27, 84), dock.Bounds(second, scaledPanel, scaledTab, true));
    }

    [Fact]
    public void Free_handle_stays_within_the_expanded_panel_and_respects_negative_monitor_origins()
    {
        var area = new Rectangle(-1280, -480, 1280, 900);
        var anchor = new Point(-31, 389);
        var knob = FloatingDock.FreeBounds(area, new(38, 38), anchor);
        var expanded = FloatingDock.FreeBounds(area, new(380, 152), anchor);
        Assert.Equal(new Rectangle(-50, 370, 38, 38), knob);
        Assert.True(area.Contains(expanded));
        Assert.True(expanded.Contains(knob));
        Assert.Equal(new Rectangle(-1280, -480, 380, 152), FloatingDock.FreeBounds(area, new(380, 152), new(-2000, -800)));
    }

    [Fact]
    public void Overhanging_corner_and_smaller_work_area_keep_the_tab_reachable()
    {
        var dock = FloatingDock.FromDrop(new(85, 0, 320, 120), Work, 12)!;
        var small = new Rectangle(-40, -30, 90, 64);
        var full = dock.Bounds(small, Panel, Handle, false);
        var tab = dock.Bounds(small, Panel, Handle, true);
        Assert.Equal(small, full);
        Assert.True(full.Contains(tab));
        Assert.True(tab.Width > 0 && tab.Height > 0);
        Assert.Null(FloatingDock.FromDrop(new(0, 0, 320, 120), Rectangle.Empty, 12));
    }
}
