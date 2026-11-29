using MusicPlayer.Domain;

namespace MusicPlayer.Application;

public static class CacheDownload
{
    public static async Task CopyAsync(AudioSource source, Stream destination,
        Func<Uri, Stream, CancellationToken, Task> download, CancellationToken ct)
    {
        for (int i = 0; i < source.Urls.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await download(source.Urls[i], destination, ct).ConfigureAwait(false);
                return;
            }
            catch (GatewayException ex) when (i + 1 < source.Urls.Count && ex.Kind is FailureKind.Network or FailureKind.Unavailable)
            {
                destination.SetLength(0);
                destination.Position = 0;
            }
        }
        throw new GatewayException(FailureKind.Unavailable, "音轨地址不可用。");
    }
}
