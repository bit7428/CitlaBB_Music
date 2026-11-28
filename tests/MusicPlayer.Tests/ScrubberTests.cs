using MusicPlayer.Application;
using Xunit;

namespace MusicPlayer.Tests;

public class ScrubberTests
{
    [Fact]
    public void Dragging_keeps_the_user_position_until_the_seek_is_committed()
    {
        var scrubber = new PlaybackScrubber();
        scrubber.Update(new(7, 3000, 12000, true));
        scrubber.BeginDrag();
        scrubber.Preview(8000);
        scrubber.Update(new(7, 4000, 12000, true));
        Assert.Equal(8000, scrubber.PositionMs);
        Assert.Equal((7L, 8000L), scrubber.FinishDrag());
    }

    [Fact]
    public void Changing_tracks_while_dragging_discards_the_old_seek()
    {
        var scrubber = new PlaybackScrubber();
        scrubber.Update(new(1, 100, 20000, true));
        scrubber.BeginDrag();
        scrubber.Preview(5000);
        scrubber.Update(new(2, 300, 1000, true));
        Assert.Null(scrubber.FinishDrag());
        Assert.Equal(300, scrubber.PositionMs);
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(67001, "1:07")]
    [InlineData(3661000, "1:01:01")]
    public void Clock_formats_short_and_hour_long_tracks(long ms, string expected) =>
        Assert.Equal(expected, PlaybackScrubber.FormatTime(ms));
}
