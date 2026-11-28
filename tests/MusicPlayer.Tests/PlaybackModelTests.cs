using MusicPlayer.Domain;
using Xunit;

namespace MusicPlayer.Tests;

public class PlaybackModelTests
{
    static AudioSource Source(string codec, int quality, long bitrate) =>
        new(new AudioSpec(codec, quality, bitrate), [new Uri("https://example.com/m4s")], false);

    [Fact]
    public void Selects_actual_flac_then_highest_bitrate_decodable_aac()
    {
        var aac = Source("mp4a.40.2", 30280, 192000);
        var low = Source("aac", 30280, 128000);
        var flac = Source("fLaC", 30251, 900000);
        var surround = Source("ec-3", 30250, 1500000);
        Assert.Equal(flac, AudioSelector.Best([surround, low, aac, flac]));
        Assert.Equal(aac, AudioSelector.Best([low, surround, aac]));
        Assert.Null(AudioSelector.Best([surround, flac with { Urls = [] }]));
    }

    [Fact]
    public void Aggregate_trims_name_protects_default_and_deduplicates_by_track()
    {
        Assert.Throws<ArgumentException>(() => new Playlist(Guid.NewGuid(), "  "));
        var playlist = new Playlist(Guid.NewGuid(), "  收藏  ");
        Assert.Equal("收藏", playlist.Name);
        var item = new PlaylistItem(new("BVabc", 1), "曲目");
        Assert.True(playlist.Add(item));
        Assert.False(playlist.Add(item with { Title = "改名" }));
        Assert.True(playlist.Remove(item.Track));
        Assert.Empty(playlist.Items);
        Assert.Throws<InvalidOperationException>(() => new Playlist(Playlist.DefaultId, "默认歌单").EnsureDeletable());
    }
}
