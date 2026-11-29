using MusicPlayer.Domain;

namespace MusicPlayer.Application;

public sealed record PlaybackStatus(PlaylistItem? Item, bool IsPaused, bool IsPreview, string Message);

public sealed class PlaybackController : IDisposable
{
    private sealed class Operation
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Media(long Id, CacheLease? Lease)
    {
        public TaskCompletionSource<bool> End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly IBilibiliGateway gateway;
    private readonly IAudioCacheStore cache;
    private readonly IAudioPlayer player;
    private readonly object state = new();
    private readonly SemaphoreSlim device = new(1);
    private AccountSession? account;
    private PlaybackMode mode;
    private Playlist? playlist;
    private PlaybackSession? queue;
    private Operation? operation;
    private Media? playing;
    private long sequence;
    private bool resolving;
    private int volume = 100;
    private bool disposed;
    private PlaybackStatus status = new(null, false, false, "");

    public event Action<PlaybackStatus>? Changed;

    public PlaybackController(IBilibiliGateway gateway, IAudioCacheStore cache, IAudioPlayer player)
    {
        this.gateway = gateway;
        this.cache = cache;
        this.player = player;
        player.Finished += OnFinished;
    }

    public void SetAccount(AccountSession? account)
    {
        lock (state)
        {
            if (this.account == account) return;
            this.account = account;
            if (resolving) operation?.Cancellation.Cancel();
        }
    }

    public Task PlayAsync(Playlist playlist, TrackRef start)
    {
        lock (state)
        {
            this.playlist = playlist;
            queue = new(playlist.Items.Select(item => item.Track), start, mode);
            return Start(Find(queue.Current));
        }
    }

    public Task PreviewAsync(PlaylistItem item)
    {
        lock (state)
        {
            playlist = null;
            queue = null;
            return Start(item);
        }
    }

    public Task NextAsync() => Move(forward: true);
    public Task PreviousAsync() => Move(forward: false);

    private Task Move(bool forward)
    {
        lock (state)
        {
            if (queue is null) return Task.CompletedTask;
            return Start(Find(forward ? queue.Next() : queue.Previous()));
        }
    }

    public void ChangeMode(PlaybackMode mode)
    {
        lock (state)
        {
            this.mode = mode;
            queue?.ChangeMode(mode);
        }
    }

    public void UpdatePlaylist(Guid id, Playlist? current)
    {
        lock (state)
        {
            if (playlist?.Id != id) return;
            playlist = current;
            queue?.UpdateMembers(current?.Items.Select(item => item.Track) ?? []);
        }
    }

    private PlaylistItem? Find(TrackRef? track) => playlist?.Items.FirstOrDefault(item => item.Track == track);

    // Called under state. Each user playback command owns its lifetime, including automatic advances.
    private Task Start(PlaylistItem? item)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        operation?.Cancellation.Cancel();
        var next = new Operation();
        operation = next;
        resolving = true;
        _ = Task.Run(() => DriveAsync(next, item));
        return next.Ready.Task;
    }

    private async Task DriveAsync(Operation op, PlaylistItem? item)
    {
        var ct = op.Cancellation.Token;
        var attempted = new HashSet<TrackRef>();
        string message = "";
        try
        {
            await device.WaitAsync(ct);
            try { ct.ThrowIfCancellationRequested(); StopMedia(); }
            finally { device.Release(); }
            while (item is not null)
            {
                AccountSession owner;
                lock (state)
                {
                    ct.ThrowIfCancellationRequested();
                    resolving = true;
                    owner = account ?? throw new GatewayException(FailureKind.Expired, "请先扫码登录。");
                    Publish(new(item, false, queue is null, "正在解析音轨"));
                }
                attempted.Add(item.Track);
                try
                {
                    if (!await PlayTrackAsync(op, owner, item)) continue;
                    attempted.Clear();
                    message = "";
                }
                catch (GatewayException e) when (e.Kind is FailureKind.Unavailable or FailureKind.Denied or FailureKind.Invalid)
                {
                    message = e.Message;
                }
                lock (state)
                {
                    ct.ThrowIfCancellationRequested();
                    if (queue is null || playlist is null) break;
                    if (playlist.Items.All(entry => attempted.Contains(entry.Track)))
                    {
                        if (attempted.Count > 0) message = "本轮歌曲均无法播放。";
                        break;
                    }
                    TrackRef? next;
                    do { next = queue.Next(); } while (next is not null && attempted.Contains(next));
                    item = Find(next);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (GatewayException e) { message = e.Message; }
        catch (Exception) { message = "播放失败，请重试。"; }
        finally
        {
            lock (state)
            {
                if (ReferenceEquals(operation, op))
                {
                    resolving = false;
                    operation = null;
                    if (!disposed) Publish(new(null, false, false, message));
                }
                op.Ready.TrySetResult();
            }
            op.Cancellation.Dispose();
        }
    }

    private bool IsCurrent(AccountSession owner)
    {
        lock (state) return owner == account;
    }

    // False asks the caller to resolve again with the account selected during playback.
    private async Task<bool> PlayTrackAsync(Operation op, AccountSession owner, PlaylistItem item)
    {
        var ct = op.Cancellation.Token;
        for (int resolution = 0; resolution < 2; resolution++)
        {
            ct.ThrowIfCancellationRequested();
            AudioSource source;
            try
            {
                var sources = await gateway.ResolveAsync(owner, item.Track, ct);
                ct.ThrowIfCancellationRequested();
                if (sources.Count > 0 && sources.All(candidate => !candidate.OfflineAllowed))
                    await cache.ClearAsync(owner.Account.Uid, item.Track, ct);
                source = AudioSelector.Best(sources) ??
                    throw new GatewayException(FailureKind.Unavailable, "没有可播的立体声音轨。");
            }
            catch (GatewayException e) when (e.Kind == FailureKind.Denied)
            {
                await cache.ClearAsync(owner.Account.Uid, item.Track, ct);
                throw;
            }
            catch (GatewayException e) when (e.Kind == FailureKind.Network)
            {
                using var offline = await cache.OpenAsync(owner.Account.Uid, item.Track, null, ct);
                if (offline is null) throw;
                if (await PlayLocationAsync(op, item, offline.Path, offline)) return true;
                if (!IsCurrent(owner)) return false;
                throw new GatewayException(FailureKind.Unavailable, "离线文件无法播放。");
            }

            if (resolution == 0 && source.OfflineAllowed)
            {
                using var local = await cache.OpenAsync(owner.Account.Uid, item.Track, source.Spec, ct);
                if (local is not null && await PlayLocationAsync(op, item, local.Path, local)) return true;
                if (!IsCurrent(owner)) return false;
            }
            foreach (var url in source.Urls.Distinct())
            {
                if (await PlayLocationAsync(op, item, url.AbsoluteUri, null)) return true;
                if (!IsCurrent(owner)) return false;
            }
        }
        throw new GatewayException(FailureKind.Unavailable, "音轨地址无法播放。");
    }

    private async Task<bool> PlayLocationAsync(Operation op, PlaylistItem item, string location, CacheLease? lease)
    {
        var ct = op.Cancellation.Token;
        var media = new Media(Interlocked.Increment(ref sequence), lease);
        try
        {
            await device.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                lock (state) playing = media;
                await player.OpenAsync(media.Id, location, ct);
                lock (state)
                {
                    ct.ThrowIfCancellationRequested();
                    resolving = false;
                    player.SetVolume(volume);
                    Publish(new(item, false, queue is null, "正在播放"));
                    op.Ready.TrySetResult();
                }
            }
            finally { device.Release(); }
            return !await media.End.Task.WaitAsync(ct);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
        finally
        {
            await device.WaitAsync();
            try
            {
                if (ReferenceEquals(playing, media)) StopMedia();
                lock (state)
                {
                    if (ReferenceEquals(operation, op))
                    {
                        resolving = true;
                        if (account is null) op.Cancellation.Cancel();
                    }
                }
            }
            finally { device.Release(); }
        }
    }

    // VLC may call back from its event thread. Completing this promise only schedules work.
    private void OnFinished(long id, bool error)
    {
        lock (state)
        {
            if (playing?.Id == id) playing.End.TrySetResult(error);
        }
    }

    // Called with exclusive device access.
    private void StopMedia()
    {
        Media? old;
        lock (state)
        {
            old = playing;
            playing = null;
        }
        if (old is null) return;
        try { player.Stop(); }
        finally { old.Lease?.Dispose(); }
    }

    public PlaybackTimeline ReadTimeline()
    {
        // Never stall the UI timer on a native open/stop during a change of track.
        if (!device.Wait(0)) return default;
        try
        {
            lock (state) return CurrentTimeline();
        }
        finally { device.Release(); }
    }

    private PlaybackTimeline CurrentTimeline()
    {
        if (disposed || resolving || playing is null || playing.End.Task.IsCompleted) return default;
        var snapshot = player.ReadTimeline();
        if (snapshot.MediaId != playing.Id) return default;
        long duration = Math.Max(0, snapshot.DurationMs);
        long position = Math.Max(0, snapshot.PositionMs);
        return new(snapshot.MediaId, duration > 0 ? Math.Min(position, duration) : position,
            duration, duration > 0 && snapshot.CanSeek);
    }

    public void Seek(long mediaId, long positionMs)
    {
        if (!device.Wait(0)) return;
        try
        {
            lock (state)
            {
                var current = CurrentTimeline();
                if (current.CanSeek && current.MediaId == mediaId)
                    player.Seek(mediaId, Math.Clamp(positionMs, 0, current.DurationMs));
            }
        }
        finally { device.Release(); }
    }

    public void SetVolume(int value)
    {
        lock (state)
        {
            if (disposed) return;
            volume = Math.Clamp(value, 0, 100);
            player.SetVolume(volume);
        }
    }

    public void PauseOrResume()
    {
        Media? expected;
        lock (state) expected = playing;
        if (expected is null) return;
        _ = Task.Run(async () =>
        {
            await device.WaitAsync();
            try
            {
                lock (state)
                {
                    if (disposed || playing != expected) return;
                    bool paused = !status.IsPaused;
                    player.Pause(paused);
                    Publish(status with { IsPaused = paused, Message = paused ? "已暂停" : "正在播放" });
                }
            }
            finally { device.Release(); }
        });
    }

    private void Publish(PlaybackStatus value)
    {
        status = value;
        Changed?.Invoke(value);
    }

    public void Dispose()
    {
        lock (state)
        {
            if (disposed) return;
            disposed = true;
            operation?.Cancellation.Cancel();
            player.Finished -= OnFinished;
        }
        device.Wait();
        try { StopMedia(); }
        finally { device.Release(); }
    }
}
