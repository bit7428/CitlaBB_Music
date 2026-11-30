namespace MusicPlayer.Application;

public sealed record CacheLocation(string Active, string? Pending, bool MoveFailed);

public interface ICacheLocationSettings
{
    Task<CacheLocation> GetCacheLocationAsync(CancellationToken ct);
    Task<string> ScheduleCacheMoveAsync(string? folder, CancellationToken ct);
    Task CancelCacheMoveAsync(CancellationToken ct);
}
