using LibVLCSharp.Shared;
using MusicPlayer.Application;

namespace MusicPlayer.Infrastructure;

public sealed class VlcAudioPlayer : IAudioPlayer, IDisposable
{
    private readonly object sync = new();
    private LibVLC? library;
    private MediaPlayer? player;
    private Media? media;
    private long mediaId;
    private int volume = 100;
    private EventHandler<EventArgs>? ended;
    private EventHandler<EventArgs>? failed;
    private EventHandler<EventArgs>? started;
    private EventHandler<MediaPlayerTimeChangedEventArgs>? timeChanged;
    private EventHandler<MediaPlayerLengthChangedEventArgs>? lengthChanged;
    private sealed class Clock { public long Position; public long Duration; }
    private Clock timeline = new();
    private bool disposed;
    public event Action<long, bool>? Finished;

    public async Task OpenAsync(long requestId, string location, CancellationToken ct)
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.Run(() =>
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
                var current = timeline = new();
                started = (_, _) => ready.TrySetResult(true);
                ended = (_, _) => { ready.TrySetResult(false); QueueResult(requestId, false); };
                failed = (_, _) => { ready.TrySetResult(false); QueueResult(requestId, true); };
                timeChanged = (_, e) => Interlocked.Exchange(ref current.Position, e.Time);
                lengthChanged = (_, e) => Interlocked.Exchange(ref current.Duration, e.Length);
                player.Playing += started;
                player.TimeChanged += timeChanged;
                player.LengthChanged += lengthChanged;
                player.EndReached += ended;
                player.EncounteredError += failed;
                ct.ThrowIfCancellationRequested();
                mediaId = requestId;
                player.Volume = volume;
                if (!player.Play(media)) throw new IOException("播放器无法打开音轨。");
            }
        }, ct).ConfigureAwait(false);
        try
        {
            if (!await ready.Task.WaitAsync(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false))
                throw new IOException("音轨未能开始播放。");
        }
        catch (TimeoutException error) { throw new IOException("等待音轨开播超时。", error); }
    }

    private void QueueResult(long id, bool error) =>
        ThreadPool.QueueUserWorkItem(_ => Finished?.Invoke(id, error));

    public PlaybackTimeline ReadTimeline()
    {
        lock (sync)
        {
            if (player is null || media is null) return default;
            var length = Interlocked.Read(ref timeline.Duration);
            return new(mediaId, Interlocked.Read(ref timeline.Position), length > 0 ? length : player.Length, player.IsSeekable);
        }
    }

    public void Seek(long id, long positionMs)
    {
        lock (sync)
        {
            if (media is not null && mediaId == id && player?.IsSeekable == true && player.Length > 0)
            {
                var time = Math.Clamp(positionMs, 0, player.Length);
                player.Time = time;
                Interlocked.Exchange(ref timeline.Position, time);
            }
        }
    }

    public void SetVolume(int value)
    {
        lock (sync)
        {
            volume = Math.Clamp(value, 0, 100);
            if (player is not null) player.Volume = volume;
        }
    }

    public void Pause(bool paused) { lock (sync) player?.SetPause(paused); }
    public void Stop() { lock (sync) ReleaseMedia(); }

    private void ReleaseMedia()
    {
        if (player is null) return;
        player.EndReached -= ended;
        player.EncounteredError -= failed;
        player.Playing -= started;
        player.TimeChanged -= timeChanged;
        player.LengthChanged -= lengthChanged;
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
