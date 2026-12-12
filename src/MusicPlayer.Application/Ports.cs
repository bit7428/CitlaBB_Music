using MusicPlayer.Domain;

namespace MusicPlayer.Application;

public sealed record AccountSession(BilibiliAccount Account, string Cookies)
{
    public override string ToString() => Account.Name;
}

public sealed record QrCode(string Key, string Url);
public enum QrState { Waiting, Scanned, Expired, Confirmed }
public sealed record QrResult(QrState State, AccountSession? Session = null);
public sealed record SearchHit(string Bvid, string Title);
public sealed record SearchPage(IReadOnlyList<SearchHit> Hits, int Pages);
public enum FailureKind { Expired, Denied, Unavailable, Limited, Network, Invalid }
public sealed class GatewayException(FailureKind kind, string message) : Exception(message)
{
    public FailureKind Kind { get; } = kind;
}

public interface IBilibiliGateway
{
    Task<QrCode> CreateQrAsync(CancellationToken ct);
    Task<QrResult> PollAsync(QrCode qr, CancellationToken ct);
    Task<SearchPage> SearchAsync(AccountSession account, string query, int page, CancellationToken ct);
    Task<PlaylistItem> DetailAsync(AccountSession account, SearchHit hit, CancellationToken ct);
    Task<IReadOnlyList<AudioSource>> ResolveAsync(AccountSession account, TrackRef track, CancellationToken ct);
    Task DownloadAsync(Uri url, Stream destination, CancellationToken ct);
}

public interface IPlaylistRepository
{
    Task<BatchResult> AddRangeAsync(Guid? id, string? newName, IReadOnlyList<PlaylistItem> items, CancellationToken ct);
    Task RemoveRangeAsync(Guid id, IReadOnlyList<TrackRef> tracks, CancellationToken ct);
    Task<IReadOnlyList<Playlist>> ListAsync(CancellationToken ct);
    Task<Guid> CreateAsync(string name, CancellationToken ct);
    Task<bool> AddAsync(Guid id, PlaylistItem item, CancellationToken ct);
    Task RemoveAsync(Guid id, TrackRef track, CancellationToken ct);
    Task DeleteAsync(Guid id, CancellationToken ct);
}

public interface IAccountSessionStore
{
    Task<IReadOnlyList<BilibiliAccount>> AccountsAsync(CancellationToken ct);
    Task<AccountSession?> CurrentAsync(CancellationToken ct);
    Task SaveAsync(AccountSession session, CancellationToken ct);
    Task<AccountSession> SelectAsync(long uid, CancellationToken ct);
}

public sealed class CacheLease(string path, Action release) : IDisposable
{
    private Action? _release = release;
    public string Path { get; } = path;
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

public interface IAudioCacheStore
{
    Task<IReadOnlySet<TrackRef>> CachedTracksAsync(long uid, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<TrackRef>>(new HashSet<TrackRef>());
    async Task<IReadOnlySet<TrackRef>> CachedTracksAsync(long uid, IReadOnlyCollection<TrackRef> requested, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (requested.Count == 0) return new HashSet<TrackRef>();
        var cached = await CachedTracksAsync(uid, ct).ConfigureAwait(false);
        return requested.Where(cached.Contains).ToHashSet();
    }
    Task<CacheLease?> OpenAsync(long uid, TrackRef track, AudioSpec? spec, CancellationToken ct);
    Task SaveAsync(long uid, TrackRef track, AudioSource source, Func<Stream, CancellationToken, Task> download, CancellationToken ct);
    Task ClearAsync(long uid, TrackRef track, CancellationToken ct);
    Task ReconcileAsync(long uid, TrackRef track, IReadOnlyList<AudioSource> sources, CancellationToken ct);
}

public readonly record struct PlaybackTimeline(long MediaId, long PositionMs, long DurationMs, bool CanSeek);

public interface IAudioPlayer
{
    event Action<long, bool>? Finished;
    Task OpenAsync(long requestId, string location, CancellationToken ct);
    PlaybackTimeline ReadTimeline();
    void Seek(long mediaId, long positionMs);
    void SetVolume(int volume);
    void Pause(bool paused);
    void Stop();
}
