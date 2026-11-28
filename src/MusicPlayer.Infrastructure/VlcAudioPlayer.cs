using LibVLCSharp.Shared;
using MusicPlayer.Application;

namespace MusicPlayer.Infrastructure;

public sealed class VlcAudioPlayer : IAudioPlayer, IDisposable
{
    private readonly object sync = new();
    private LibVLC? library;
    private MediaPlayer? player;
    private Media? media;
    private EventHandler<EventArgs>? ended;
    private EventHandler<EventArgs>? failed;
    private bool disposed;
    public event Action<long, bool>? Finished;

    public Task OpenAsync(long requestId, string location, CancellationToken ct) => Task.Run(() =>
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ct.ThrowIfCancellationRequested();
            if (library is null)
            {
                Core.Initialize();
                library = new LibVLC("--no-video", "--no-osd", "--no-video-title-show");
            }
            player ??= new MediaPlayer(library);
            ReleaseMedia();
            bool remote = Uri.TryCreate(location, UriKind.Absolute, out var uri)
                && uri.Scheme is "https" or "http";
            media = remote ? new Media(library, uri!) : new Media(library, location, FromType.FromPath);
            media.AddOption(":no-video");
            if (remote)
            {
                media.AddOption(":http-referrer=" + BilibiliGateway.Referer);
                media.AddOption(":http-user-agent=" + BilibiliGateway.UserAgent);
                media.AddOption(":network-caching=1200");
            }
            ended = (_, _) => QueueResult(requestId, false);
            failed = (_, _) => QueueResult(requestId, true);
            player.EndReached += ended;
            player.EncounteredError += failed;
            ct.ThrowIfCancellationRequested();
            if (!player.Play(media)) throw new IOException("播放器无法打开音轨。");
        }
    }, ct);

    private void QueueResult(long id, bool error) =>
        ThreadPool.QueueUserWorkItem(_ => Finished?.Invoke(id, error));

    public void Pause(bool paused) { lock (sync) player?.SetPause(paused); }
    public void Stop() { lock (sync) ReleaseMedia(); }

    private void ReleaseMedia()
    {
        if (player is null) return;
        player.EndReached -= ended;
        player.EncounteredError -= failed;
        if (media is null) return;
        player.Stop();
        player.Media = null;
        media.Dispose();
        media = null;
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            ReleaseMedia();
            player?.Dispose();
            library?.Dispose();
            player = null;
            library = null;
        }
    }
}
