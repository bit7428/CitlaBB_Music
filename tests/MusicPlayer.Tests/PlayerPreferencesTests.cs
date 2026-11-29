using Microsoft.Data.Sqlite;
using MusicPlayer.Application;
using MusicPlayer.Infrastructure;
using Xunit;

namespace MusicPlayer.Tests;

public sealed class PlayerPreferencesTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("MusicPlayer-preferences-").FullName;

    private async Task<IPlayerPreferences> OpenAsync()
    {
        var store = new LocalStore(root);
        await store.InitializeAsync(default);
        return Assert.IsAssignableFrom<IPlayerPreferences>(store);
    }

    [Fact]
    public async Task MissingPreferencesAskBeforeClosingAndUseFullVolume()
    {
        var settings = await OpenAsync();
        Assert.Equal(CloseBehavior.Ask, await settings.GetCloseBehaviorAsync(default));
        Assert.Equal(100, await settings.GetVolumeAsync(default));
    }

    [Theory]
    [InlineData(CloseBehavior.Ask, 0)]
    [InlineData(CloseBehavior.Hide, 37)]
    [InlineData(CloseBehavior.Exit, 100)]
    public async Task ChangesSurviveRestart(CloseBehavior behavior, int volume)
    {
        var settings = await OpenAsync();
        await settings.SetCloseBehaviorAsync(CloseBehavior.Exit, default);
        await settings.SetVolumeAsync(95, default);
        await settings.SetCloseBehaviorAsync(behavior, default);
        await settings.SetVolumeAsync(volume, default);

        var reopened = await OpenAsync();
        Assert.Equal(behavior, await reopened.GetCloseBehaviorAsync(default));
        Assert.Equal(volume, await reopened.GetVolumeAsync(default));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task OutOfRangeValuesLeavePreviousSettingsIntact(int volume)
    {
        var settings = await OpenAsync();
        await settings.SetVolumeAsync(23, default);
        await settings.SetCloseBehaviorAsync(CloseBehavior.Hide, default);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => settings.SetVolumeAsync(volume, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => settings.SetCloseBehaviorAsync((CloseBehavior)777, default));
        Assert.Equal(23, await settings.GetVolumeAsync(default));
        Assert.Equal(CloseBehavior.Hide, await settings.GetCloseBehaviorAsync(default));
    }

    [Theory]
    [InlineData("unknown", "unknown")]
    [InlineData("999", "101")]
    public async Task UnreadableValuesUseDefaults(string behavior, string volume)
    {
        var settings = await OpenAsync();
        await settings.SetVolumeAsync(25, default);
        await settings.SetCloseBehaviorAsync(CloseBehavior.Exit, default);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
               { DataSource = Path.Combine(root, "music.db"), Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE AppSettings SET Value=CASE WHEN Key='volume' THEN $volume ELSE $behavior END";
            cmd.Parameters.AddWithValue("$volume", volume);
            cmd.Parameters.AddWithValue("$behavior", behavior);
            cmd.ExecuteNonQuery();
        }
        var reopened = await OpenAsync();
        Assert.Equal(100, await reopened.GetVolumeAsync(default));
        Assert.Equal(CloseBehavior.Ask, await reopened.GetCloseBehaviorAsync(default));
    }

    public void Dispose() => Directory.Delete(root, true);
}
