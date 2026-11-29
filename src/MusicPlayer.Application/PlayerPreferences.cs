namespace MusicPlayer.Application;

public enum CloseBehavior { Ask, Hide, Exit }

public interface IPlayerPreferences
{
    Task<CloseBehavior> GetCloseBehaviorAsync(CancellationToken ct);
    Task SetCloseBehaviorAsync(CloseBehavior behavior, CancellationToken ct);
    Task<int> GetVolumeAsync(CancellationToken ct);
    Task SetVolumeAsync(int volume, CancellationToken ct);
}
