using MusicPlayer.Application;
using MusicPlayer.Domain;
using MusicPlayer.Infrastructure;
using Xunit;

namespace MusicPlayer.Tests;

public sealed class StorageBehaviorTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("MusicPlayer-tests-").FullName;
    private readonly PlaylistItem item = new(new("BVtest", 7), "曲目");
    private readonly AudioSource audio = new(new("mp4a.40.2", 30280, 192000), [], true, 23);
    private static Task Download(Stream output, CancellationToken ct) =>
        output.WriteAsync(new byte[] { 1, 2, 3 }, ct).AsTask();

    private async Task<LocalStore> Store()
    {
        var store = new LocalStore(root);
        await store.InitializeAsync(default);
        if ((await store.AccountsAsync(default)).Count == 0)
            await store.SaveAsync(new AccountSession(new(11, "初始账号", false), "{}"), default);
        return store;
    }

    [Fact]
    public async Task MembershipIsOrderedUniqueAndScopedToPlaylist()
    {
        var store = await Store();
        var other = await store.CreateAsync("  自建  ", default);
        Assert.True(await store.AddAsync(Playlist.DefaultId, item, default));
        Assert.False(await store.AddAsync(Playlist.DefaultId, item, default));
        Assert.True(await store.AddAsync(other, item, default));
        await store.RemoveAsync(Playlist.DefaultId, item.Track, default);
        var reloaded = await (await Store()).ListAsync(default);
        Assert.Empty(reloaded.Single(p => p.Id == Playlist.DefaultId).Items);
        Assert.Equal(item, Assert.Single(reloaded.Single(p => p.Name == "自建").Items));
    }

    [Fact]
    public async Task SwitchRestoresOnlySelectedAccountsProtectedSession()
    {
        var store = await Store();
        var a = new AccountSession(new(11, "甲", false), "cookie-secret-for-account-a");
        var b = new AccountSession(new(22, "乙", true), "cookie-secret-for-account-b");
        await store.SaveAsync(a, default);
        await store.SaveAsync(b, default);
        Assert.Equal(b, await store.CurrentAsync(default));
        Assert.Equal(a, await store.SelectAsync(11, default));
        Assert.Equal(a, await (await Store()).CurrentAsync(default));
        Assert.DoesNotContain(a.Cookies, System.Text.Encoding.UTF8.GetString(
            File.ReadAllBytes(Directory.GetFiles(root, "*.db").Single())));
    }

    [Fact]
    public async Task ConcurrentDownloadsShareFileAndClearDefersUntilReaderReleases()
    {
        var store = await Store();
        await store.AddAsync(Playlist.DefaultId, item, default);
        int calls = 0;
        async Task Counted(Stream dst, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            await Download(dst, ct);
        }
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            store.SaveAsync(11, item.Track, audio, Counted, default)));
        Assert.Equal(1, calls);
        Assert.Contains(item.Track, await store.CachedTracksAsync(11, default));
        using var lease = await store.OpenAsync(11, item.Track, null, default);
        Assert.NotNull(lease);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(lease.Path));
        Assert.Null(await store.OpenAsync(22, item.Track, null, default));
        Assert.Null(await store.OpenAsync(11, item.Track, new("flac", 30251, 500000), default));
        await store.ClearAsync(11, item.Track, default);
        Assert.Null(await store.OpenAsync(11, item.Track, null, default));
        Assert.Empty(await store.CachedTracksAsync(11, default));
        Assert.True(File.Exists(lease.Path));
        lease.Dispose();
        Assert.False(File.Exists(lease.Path));
    }

    [Fact]
    public async Task CachePageMatchesOnlyRequestedPartsGrantedToTheAccountWithAFile()
    {
        var store = await Store();
        await store.SaveAsync(new AccountSession(new(22, "第二账号", false), "{}"), default);
        var anotherPart = new PlaylistItem(new(item.Track.Bvid, item.Track.Part + 1), "备用");
        var outsidePage = new PlaylistItem(new("BVoutside"), "其他页");
        var missing = new PlaylistItem(new("BVmissing"), "文件丢失");
        foreach (var track in new[] { item, anotherPart, outsidePage, missing })
            await store.AddAsync(Playlist.DefaultId, track, default);
        await store.SaveAsync(11, item.Track, audio, Download, default);
        await store.SaveAsync(22, anotherPart.Track, audio with { Cid = 24 }, Download, default);
        await store.SaveAsync(11, outsidePage.Track, audio, Download, default);
        await store.SaveAsync(11, missing.Track, audio, Download, default);
        string path;
        using (var lease = await store.OpenAsync(11, missing.Track, null, default))
            path = lease!.Path;
        File.Delete(path);

        IAudioCacheStore cache = store;
        var request = new[] { item.Track, anotherPart.Track, missing.Track, item.Track };
        Assert.Equal(item.Track, Assert.Single(await cache.CachedTracksAsync(11, request, default)));
        Assert.Equal(anotherPart.Track, Assert.Single(await cache.CachedTracksAsync(22, request, default)));
        Assert.Empty(await cache.CachedTracksAsync(11, [], default));

        var acrossBatches = Enumerable.Range(1, 256).Select(i => new TrackRef($"BVabsent{i}"))
            .Append(item.Track).ToArray();
        Assert.Equal(item.Track, Assert.Single(await cache.CachedTracksAsync(11, acrossBatches, default)));
    }

    [Fact]
    public async Task StartupRepairsMissingIndexedAudioAndInterruptedFiles()
    {
        var store = await Store();
        await store.AddAsync(Playlist.DefaultId, item, default);
        await store.SaveAsync(11, item.Track, audio, Download, default);
        string path;
        using (var lease = await store.OpenAsync(11, item.Track, null, default))
            path = lease!.Path;
        File.Delete(path);
        var directory = Path.GetDirectoryName(path)!;
        var part = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part");
        var orphan = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".audio");
        File.WriteAllBytes(part, [1]);
        File.WriteAllBytes(orphan, [1]);
        var reopened = await Store();
        Assert.Empty(await reopened.CachedTracksAsync(11, default));
        Assert.False(File.Exists(part));
        Assert.False(File.Exists(orphan));
        await reopened.SaveAsync(11, item.Track, audio, Download, default);
        using var restored = await reopened.OpenAsync(11, item.Track, audio.Spec, default);
        Assert.NotNull(restored);
    }

    [Fact]
    public async Task LastMembershipCollectsCacheAndInterruptedWriteCanRetry()
    {
        var store = await Store();
        var other = await store.CreateAsync("备选", default);
        await store.AddAsync(other, item, default);
        await store.AddAsync(Playlist.DefaultId, item, default);
        await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(11, item.Track, audio,
            async (dst, ct) => { await Download(dst, ct); throw new IOException(); }, default));
        Assert.Empty(Directory.EnumerateFiles(root, "*.part", SearchOption.AllDirectories));
        await store.SaveAsync(11, item.Track, audio, Download, default);
        await store.DeleteAsync(other, default);
        using (var lease = await store.OpenAsync(11, item.Track, null, default))
            Assert.NotNull(lease);
        await store.RemoveAsync(Playlist.DefaultId, item.Track, default);
        Assert.Null(await store.OpenAsync(11, item.Track, null, default));
    }

    [Fact]
    public async Task SourceMustPermitOfflineUse()
    {
        var store = await Store();
        await store.AddAsync(Playlist.DefaultId, item, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(11, item.Track,
            audio with { OfflineAllowed = false }, Download, default));
        Assert.Null(await store.OpenAsync(11, item.Track, null, default));
    }

    public void Dispose() => Directory.Delete(root, true);
}
