using MusicPlayer.Domain;

namespace MusicPlayer.Application;

public enum CacheState { Pending, Downloading, Complete, Failed, NotAllowed, DiskFull, Cleared }

/// <summary>A single consumer owns network preparation. Selecting a track promotes its existing request.</summary>
public sealed class AudioCacheQueue(IBilibiliGateway gateway, IAudioCacheStore cache) : IDisposable
{
    private sealed class Job(AccountSession owner, TrackRef track)
    {
        public AccountSession Owner { get; } = owner;
        public TrackRef Track { get; } = track;
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource<AudioSource> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LinkedListNode<Job>? Node;
        public int Listeners;
    }

    private readonly object sync = new();
    private readonly Dictionary<TrackRef, Job> jobs = [];
    private readonly LinkedList<Job> pending = new();
    private readonly Dictionary<TrackRef, CacheState> states = [];
    private HashSet<TrackRef> members = [];
    private AccountSession? account;
    private Task worker = Task.CompletedTask;
    private bool running, stopped, diskFull;

    public event Action? Changed;
    public bool WritesPaused { get { lock (sync) return diskFull; } }
    public CacheState? StateOf(TrackRef track)
    {
        lock (sync) return states.TryGetValue(track, out var state) ? state : null;
    }

    public void SetAccount(AccountSession? value)
    {
        lock (sync)
        {
            if (value == account) return;
            account = value;
            members.Clear();
            foreach (var job in jobs.Values.ToArray()) Cancel(job);
            states.Clear();
            diskFull = false;
        }
        Changed?.Invoke();
    }

    public void SyncMembers(IEnumerable<TrackRef> tracks)
    {
        lock (sync)
        {
            if (stopped || account is null) return;
            var ordered = tracks.Distinct().ToArray();
            members = ordered.ToHashSet();
            foreach (var track in states.Keys.Where(t => !members.Contains(t)).ToList()) states.Remove(track);
            foreach (var job in jobs.Values.Where(j => !members.Contains(j.Track) && j.Listeners == 0).ToList()) Cancel(job);
            foreach (var track in ordered)
                if (!states.ContainsKey(track) && !jobs.ContainsKey(track))
                    Add(account, track);
            StartWorker();
        }
    }

    public void Retry(TrackRef track)
    {
        lock (sync)
        {
            if (stopped || account is null || !members.Contains(track)) return;
            diskFull = false;
            if (!jobs.ContainsKey(track)) Add(account, track);
            StartWorker();
        }
        Changed?.Invoke();
    }

    public void Suppress(TrackRef track)
    {
        lock (sync)
        {
            if (jobs.TryGetValue(track, out var job)) Cancel(job);
            states[track] = CacheState.Cleared;
        }
        Changed?.Invoke();
    }

    public void RetryFailed()
    {
        lock (sync)
        {
            if (stopped || account is null) return;
            diskFull = false;
            foreach (var track in members)
                if (states.GetValueOrDefault(track) is CacheState.Failed or CacheState.DiskFull && !jobs.ContainsKey(track))
                    Add(account, track);
            StartWorker();
        }
    }

    public async Task<AudioSource> PrepareAsync(AccountSession owner, TrackRef track, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Job job;
        lock (sync)
        {
            if (stopped || account != owner) throw new OperationCanceledException(ct);
            if (!jobs.TryGetValue(track, out job!)) job = Add(owner, track);
            job.Listeners++;
            if (job.Node is { } node)
            {
                pending.Remove(node);
                job.Node = pending.AddFirst(job);
            }
            StartWorker();
        }
        try { return await job.Result.Task.WaitAsync(ct).ConfigureAwait(false); }
        finally
        {
            lock (sync)
            {
                job.Listeners--;
                if (job.Listeners == 0 && !job.Result.Task.IsCompleted && !members.Contains(track) && jobs.GetValueOrDefault(track) == job)
                    Cancel(job);
            }
        }
    }

    private Job Add(AccountSession owner, TrackRef track)
    {
        var job = new Job(owner, track);
        jobs.Add(track, job);
        job.Node = pending.AddLast(job);
        if (members.Contains(track)) states[track] = diskFull ? CacheState.DiskFull : CacheState.Pending;
        return job;
    }

    private void Cancel(Job job)
    {
        jobs.Remove(job.Track);
        _ = job.Cancellation.CancelAsync();
        job.Result.TrySetCanceled();
        if (job.Node is not null)
        {
            pending.Remove(job.Node);
            job.Node = null;
            job.Cancellation.Dispose();
        }
    }

    private void StartWorker()
    {
        if (!running && pending.Count > 0)
        {
            running = true;
            worker = Task.Run(ProcessAsync);
        }
    }

    private async Task ProcessAsync()
    {
        while (true)
        {
            Job job;
            bool skipWrite;
            lock (sync)
            {
                var head = pending.First;
                if (head is null || stopped || diskFull && head.Value.Listeners == 0)
                {
                    running = false;
                    return;
                }
                job = head.Value;
                pending.RemoveFirst();
                job.Node = null;
                skipWrite = diskFull;
                if (members.Contains(job.Track)) states[job.Track] = CacheState.Downloading;
            }
            Changed?.Invoke();
            CacheState outcome = CacheState.Failed;
            try
            {
                var prepared = await ResolveAndCacheAsync(job, skipWrite).ConfigureAwait(false);
                outcome = prepared.State;
                job.Result.TrySetResult(prepared.Source);
            }
            catch (OperationCanceledException) { job.Result.TrySetCanceled(); }
            catch (Exception error)
            {
                outcome = IsDiskFull(error) ? CacheState.DiskFull : CacheState.Failed;
                if (outcome == CacheState.DiskFull) PauseWrites(job);
                job.Result.TrySetException(error);
                // Background jobs can complete without any playback caller.
                _ = job.Result.Task.Exception;
            }
            finally
            {
                lock (sync)
                {
                    if (jobs.GetValueOrDefault(job.Track) == job)
                    {
                        jobs.Remove(job.Track);
                        if (members.Contains(job.Track)) states[job.Track] = outcome;
                    }
                }
                job.Cancellation.Dispose();
                Changed?.Invoke();
            }
        }
    }

    private void PauseWrites(Job job)
    {
        lock (sync)
        {
            if (jobs.GetValueOrDefault(job.Track) != job) return;
            diskFull = true;
            foreach (var queued in pending)
                if (members.Contains(queued.Track)) states[queued.Track] = CacheState.DiskFull;
        }
    }

    private async Task<(AudioSource Source, CacheState State)> ResolveAndCacheAsync(Job job, bool skipWrite)
    {
        var ct = job.Cancellation.Token;
        var uid = job.Owner.Account.Uid;
        for (int attempt = 0; ; attempt++)
        {
            IReadOnlyList<AudioSource> sources;
            try { sources = await gateway.ResolveAsync(job.Owner, job.Track, ct).WaitAsync(ct).ConfigureAwait(false); }
            catch (GatewayException e) when (e.Kind == FailureKind.Denied)
            {
                await cache.ClearAsync(uid, job.Track, ct).ConfigureAwait(false);
                throw;
            }
            ct.ThrowIfCancellationRequested();
            var source = AudioSelector.Best(sources) ?? throw new GatewayException(FailureKind.Unavailable, "没有可播的独立音轨。");
            var offline = AudioSelector.Best(sources.Where(candidate => candidate.OfflineAllowed));
            try
            {
                if (offline is null)
                {
                    await cache.ClearAsync(uid, job.Track, ct).ConfigureAwait(false);
                    return (source, CacheState.NotAllowed);
                }
                if (skipWrite) return (source, CacheState.DiskFull);
                await cache.ReconcileAsync(uid, job.Track, sources, ct).ConfigureAwait(false);
                await cache.SaveAsync(uid, job.Track, offline,
                    (stream, token) => CacheDownload.CopyAsync(offline, stream, gateway.DownloadAsync, token), ct).ConfigureAwait(false);
                return (source, CacheState.Complete);
            }
            catch (Exception error) when (IsDiskFull(error))
            {
                PauseWrites(job);
                return (source, CacheState.DiskFull);
            }
            catch (GatewayException e) when (attempt == 0 && e.Kind is FailureKind.Network or FailureKind.Unavailable)
            { ct.ThrowIfCancellationRequested(); }
        }
    }

    internal static bool IsDiskFull(Exception error) =>
        error is CacheDiskFullException || error is IOException && (error.HResult & 0xffff) is 39 or 112;

    public void Dispose()
    {
        Task finish;
        lock (sync)
        {
            stopped = true;
            members.Clear();
            foreach (var job in jobs.Values.ToArray()) Cancel(job);
            finish = worker;
        }
        finish.GetAwaiter().GetResult();
    }
}

public sealed class CacheDiskFullException(Exception inner) : IOException("缓存磁盘空间不足。", inner);
