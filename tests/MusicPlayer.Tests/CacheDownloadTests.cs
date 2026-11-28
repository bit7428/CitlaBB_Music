using MusicPlayer.Application;
using MusicPlayer.Domain;
using Xunit;

namespace MusicPlayer.Tests;

public class CacheDownloadTests
{
    [Fact]
    public async Task Backup_replaces_partial_bytes_of_primary()
    {
        Uri[] locations = [new("https://primary.example/audio"), new("https://backup.example/audio")];
        var source = new AudioSource(new("aac", 30280, 180000), locations, true);
        using var destination = new MemoryStream();
        await CacheDownload.CopyAsync(source, destination, async (url, stream, ct) =>
        {
            await stream.WriteAsync(new byte[] { (byte)(url == locations[0] ? 1 : 2) }, ct);
            if (url == locations[0]) throw new GatewayException(FailureKind.Network, "读取中断");
        }, default);
        Assert.Equal(new byte[] { 2 }, destination.ToArray());
    }
}
