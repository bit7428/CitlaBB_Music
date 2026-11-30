namespace MusicPlayer.Domain;

public static class CachePolicy
{
    public const int TemporaryLimit = 100;
    public static readonly TimeSpan TemporaryIdle = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(30);
}
