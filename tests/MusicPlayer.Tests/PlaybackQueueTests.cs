using MusicPlayer.Domain;
using Xunit;

namespace MusicPlayer.Tests;

public class PlaybackQueueTests
{
    private static readonly TrackRef A = new("BV1testA", 1);
    private static readonly TrackRef B = new("BV1testB", 2);
    private static readonly TrackRef C = new("BV1testC", 3);
    private static readonly TrackRef D = new("BV1testD", 4);

    [Fact]
    public void Ordered_modes_wrap_and_preserve_current_on_mode_change()
    {
        var queue = new PlaybackSession([A, B, C], C, PlaybackMode.Forward);
        Assert.Equal(A, queue.Next());
        Assert.Equal(C, queue.Previous());
        queue.ChangeMode(PlaybackMode.Reverse);
        Assert.Equal(C, queue.Current);
        Assert.Equal(B, queue.Next());
        Assert.Equal(C, queue.Previous());
        Assert.Equal(A, queue.Previous());
    }

    [Fact]
    public void Removal_continues_at_original_cursor_and_additions_wait_for_wrap()
    {
        var queue = new PlaybackSession([A, B, C], B, PlaybackMode.Forward);
        queue.UpdateMembers([A, C, D]);
        Assert.Equal(B, queue.Current);
        Assert.Equal(C, queue.Next());
        Assert.Equal(A, queue.Next());
        Assert.Equal(C, queue.Next());
        Assert.Equal(D, queue.Next());
        queue.UpdateMembers([]);
        Assert.Null(queue.Next());
    }

    [Fact]
    public void Repeat_one_replays_natural_end_but_manual_navigation_and_removal_advance()
    {
        var queue = new PlaybackSession([A, B, C], B, PlaybackMode.RepeatOne);
        Assert.Equal(B, queue.NextAfterTrackEnd());
        Assert.Equal(C, queue.Next());
        Assert.Equal(C, queue.NextAfterTrackEnd());
        Assert.Equal(B, queue.Previous());
        queue.UpdateMembers([A, C]);
        Assert.Equal(C, queue.NextAfterTrackEnd());
        queue.UpdateMembers([]);
        Assert.Null(queue.NextAfterTrackEnd());
    }

    [Fact]
    public void Shuffle_visits_every_track_once_and_replays_forward_history()
    {
        var queue = new PlaybackSession([A, B, C], B, PlaybackMode.Shuffle, new Random(7));
        var second = queue.Next();
        var third = queue.Next();
        Assert.Equal(3, new[] { B, second, third }.Distinct().Count());
        Assert.Equal(second, queue.Previous());
        Assert.Equal(third, queue.Next());
        var firstNextRound = queue.Next();
        Assert.NotEqual(third, firstNextRound);
        Assert.Equal(3, new[] { firstNextRound, queue.Next(), queue.Next() }.Distinct().Count());
    }

    [Fact]
    public void Shuffle_history_drops_removed_tracks_and_single_track_loops()
    {
        var queue = new PlaybackSession([A, B, C], A, PlaybackMode.Shuffle, new Random(1));
        queue.Next();
        queue.Next();
        queue.UpdateMembers([A]);
        Assert.Equal(A, queue.Previous());
        Assert.Equal(A, queue.Next());
        Assert.Equal(A, queue.Next());
    }
}
