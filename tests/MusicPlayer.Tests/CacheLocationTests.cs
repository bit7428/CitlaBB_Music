using MusicPlayer.Application;
using MusicPlayer.Domain;
using MusicPlayer.Infrastructure;
using Xunit;

namespace MusicPlayer.Tests;

public sealed class CacheLocationTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("Citla-location-").FullName;
    private readonly string destination = Directory.CreateDirectory(
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Citla-location-" + Guid.NewGuid().ToString("N")))).FullName;

    [Fact]
    public async Task Startup_moves_only_audio_and_keeps_account_history_and_grants_in_the_original_database()
    {
        var store = new LocalStore(root);
        await store.InitializeAsync(default);
        var item = await SaveSampleAsync(store);
        var original = Path.Combine(root, "Audio");
        var unrelated = Path.Combine(destination, "keep.txt");
        await File.WriteAllTextAsync(unrelated, "keep");
        var pending = await store.ScheduleCacheMoveAsync(destination, default);
        Assert.True(File.Exists(Assert.Single(Directory.GetFiles(original, "*.audio"))));
        Assert.False(Directory.Exists(pending));

        var reopened = new LocalStore(root);
        await reopened.InitializeAsync(default);
        Assert.Equal(pending, (await reopened.GetCacheLocationAsync(default)).Active);
        using (var lease = await reopened.OpenAsync(42, item.Track, null, default))
        {
            Assert.NotNull(lease);
            Assert.Equal(pending, Path.GetDirectoryName(lease.Path));
            Assert.Equal(new byte[] { 10, 20, 30 }, await File.ReadAllBytesAsync(lease.Path));
        }
        Assert.Empty(Directory.GetFiles(original, "*.audio"));
        Assert.True(File.Exists(unrelated));
        Assert.True(File.Exists(Path.Combine(root, "music.db")));
        Assert.Empty(Directory.GetFiles(pending, "*.db"));
        Assert.Equal(item, Assert.Single((await reopened.ListAsync(default)).Single().Items));
        Assert.Single(await reopened.HistoryAsync(default));

        await reopened.ScheduleCacheMoveAsync(null, default);
        var restored = new LocalStore(root);
        await restored.InitializeAsync(default);
        using var returned = await restored.OpenAsync(42, item.Track, null, default);
        Assert.NotNull(returned);
        Assert.Equal(original, Path.GetDirectoryName(returned.Path));
    }

    [Fact]
    public async Task Failure_preserves_the_original_path_files_and_access_grants()
    {
        var store = new LocalStore(root);
        await store.InitializeAsync(default);
        var item = await SaveSampleAsync(store);
        var pending = await store.ScheduleCacheMoveAsync(destination, default);
        Directory.CreateDirectory(pending);
        var leaf = Path.GetFileName(Assert.Single(Directory.GetFiles(Path.Combine(root, "Audio"), "*.audio")));
        await File.WriteAllTextAsync(Path.Combine(pending, leaf), "unrelated collision");

        var reopened = new LocalStore(root);
        await reopened.InitializeAsync(default);
        var location = await reopened.GetCacheLocationAsync(default);
        Assert.True(location.MoveFailed);
        Assert.Equal(Path.Combine(root, "Audio"), location.Active);
        Assert.Null(location.Pending);
        using var original = await reopened.OpenAsync(42, item.Track, null, default);
        Assert.NotNull(original);
        Assert.Equal("unrelated collision", await File.ReadAllTextAsync(Path.Combine(pending, leaf)));
    }

    [Fact]
    public async Task Sensitive_directories_and_network_paths_are_rejected_without_creating_cache_files()
    {
        var store = new LocalStore(root);
        await store.InitializeAsync(default);
        foreach (var path in new[] { Path.GetPathRoot(root)!, root, Path.GetTempPath(),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"\\example\share\music", Path.Combine(destination, ".git", "nested") })
            await Assert.ThrowsAsync<ArgumentException>(() => store.ScheduleCacheMoveAsync(path, default));
        Assert.Null((await store.GetCacheLocationAsync(default)).Pending);
    }

    private static async Task<PlaylistItem> SaveSampleAsync(LocalStore store)
    {
        var item = new PlaylistItem(new("BVsample"), "星空");
        await store.SaveAsync(new AccountSession(new(42, "测试", false), "[]"), default);
        await store.AddAsync(Playlist.DefaultId, item, default);
        await store.RecordAsync(item, DateTimeOffset.UnixEpoch, default);
        await store.SaveAsync(42, item.Track, new(new("aac", 30280, 192000), [new("https://example.invalid/audio")], true, 1),
            (stream, ct) => stream.WriteAsync(new byte[] { 10, 20, 30 }, ct).AsTask(), default);
        return item;
    }

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
        Directory.Delete(destination, recursive: true);
    }
}
