using MusicPlayer.Application;
using MusicPlayer.Infrastructure;
using Xunit;

namespace MusicPlayer.Tests;

public sealed class WindowClosingTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("Citla-close-").FullName;

    private async Task<LocalStore> ReopenAsync()
    {
        var store = new LocalStore(root);
        await store.InitializeAsync(default);
        return store;
    }

    [Theory]
    [InlineData(CloseBehavior.Hide)]
    [InlineData(CloseBehavior.Exit)]
    public async Task RememberedActionSurvivesRestartAndSettingsCanRestorePrompt(CloseBehavior action)
    {
        var preferences = await ReopenAsync();
        var choice = await WindowClosing.DecideAsync(preferences, () => new(action, true), default);
        Assert.Equal(action, choice);

        preferences = await ReopenAsync();
        var remembered = await WindowClosing.DecideAsync(preferences, () => throw new InvalidOperationException(), default);
        Assert.Equal(action, remembered);

        await preferences.SetCloseBehaviorAsync(CloseBehavior.Ask, default);
        var canceled = await WindowClosing.DecideAsync(preferences, () => null, default);
        Assert.Null(canceled);
        Assert.Equal(CloseBehavior.Ask, await preferences.GetCloseBehaviorAsync(default));
    }

    [Theory]
    [InlineData(CloseBehavior.Hide)]
    [InlineData(CloseBehavior.Exit)]
    public async Task OneTimeChoicePromptsAgain(CloseBehavior action)
    {
        var preferences = await ReopenAsync();
        Assert.Equal(action, await WindowClosing.DecideAsync(preferences, () => new(action, false), default));
        Assert.Null(await WindowClosing.DecideAsync(preferences, () => null, default));
    }

    public void Dispose() => Directory.Delete(root, true);
}
