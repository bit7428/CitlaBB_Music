using System.Globalization;
using MusicPlayer.Application;

namespace MusicPlayer.Infrastructure;

public sealed partial class LocalStore : IPlayerPreferences
{
    private const string CloseBehaviorKey = "close_behavior";
    private const string VolumeKey = "volume";

    public async Task<CloseBehavior> GetCloseBehaviorAsync(CancellationToken ct)
    {
        var value = await ReadSettingAsync(CloseBehaviorKey, ct).ConfigureAwait(false);
        return value switch
        {
            nameof(CloseBehavior.Hide) => CloseBehavior.Hide,
            nameof(CloseBehavior.Exit) => CloseBehavior.Exit,
            _ => CloseBehavior.Ask
        };
    }

    public Task SetCloseBehaviorAsync(CloseBehavior behavior, CancellationToken ct)
    {
        if (!Enum.IsDefined(behavior))
            throw new ArgumentOutOfRangeException(nameof(behavior));
        return WriteSettingAsync(CloseBehaviorKey, behavior.ToString(), ct);
    }

    public async Task<int> GetVolumeAsync(CancellationToken ct)
    {
        var value = await ReadSettingAsync(VolumeKey, ct).ConfigureAwait(false);
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int volume)
            && volume is >= 0 and <= 100 ? volume : 100;
    }

    public Task SetVolumeAsync(int volume, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(volume);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(volume, 100);
        return WriteSettingAsync(VolumeKey, volume.ToString(CultureInfo.InvariantCulture), ct);
    }

    private Task<string?> ReadSettingAsync(string key, CancellationToken ct) => Work(db =>
        Scalar(db, null, "SELECT Value FROM AppSettings WHERE Key=$p0", key) as string, ct);

    private Task WriteSettingAsync(string key, string value, CancellationToken ct) => Work(db =>
        Execute(db, null, """
            INSERT INTO AppSettings(Key,Value) VALUES($p0,$p1)
            ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value
            """, key, value), ct);
}
