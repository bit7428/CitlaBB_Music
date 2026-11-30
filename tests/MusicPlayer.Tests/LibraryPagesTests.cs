using MusicPlayer.Application;
using MusicPlayer.Domain;
using Xunit;

namespace MusicPlayer.Tests;

public sealed class LibraryPagesTests
{
    [Fact]
    public void Playlist_filter_matches_literal_title_or_bvid_across_pages_and_preserves_source_order()
    {
        var items = Enumerable.Range(1, 125)
            .Select(i => new PlaylistItem(new($"BV{i:D3}"), i % 2 == 0 ? $"星空 {i} %" : $"夜曲 {i}")).ToArray();
        var second = PlaylistPage.Read(items, "  星空  ", 2);
        Assert.Equal((2, 2, 62), (second.Number, second.Pages, second.Total));
        Assert.Equal(Enumerable.Range(51, 12).Select(i => $"BV{i * 2:D3}"), second.Items.Select(i => i.Track.Bvid));
        Assert.Equal(62, PlaylistPage.Read(items, "%", 1).Total);
        Assert.Equal("BV003", Assert.Single(PlaylistPage.Read(items, "bv003", 8).Items).Track.Bvid);
        Assert.Empty(PlaylistPage.Read(items, "不存在", 1).Items);
        Assert.Equal(125, items.Length);
    }
}
