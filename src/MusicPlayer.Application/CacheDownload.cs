using MusicPlayer.Domain;

namespace MusicPlayer.Application;

public sealed class CacheDownload(IBilibiliGateway gateway, IAudioCacheStore store)
{
    public async Task SaveAsync(AccountSession session, TrackRef track, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var sources = await gateway.ResolveAsync(session, track, ct).ConfigureAwait(false);
            var source = AudioSelector.Best(sources.Where(s => s.OfflineAllowed))
                ?? throw new GatewayException(FailureKind.Denied, "来源未提供可离线使用的音轨。");
            try
            {
                await store.SaveAsync(session.Account.Uid, track, source,
                    (stream, token) => CopyAsync(source, stream, gateway.DownloadAsync, token), ct).ConfigureAwait(false);
                return;
            }
            catch (GatewayException ex) when (attempt == 0 && ex.Kind is FailureKind.Network or FailureKind.Unavailable)
            {
                ct.ThrowIfCancellationRequested();
            }
        }
    }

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
