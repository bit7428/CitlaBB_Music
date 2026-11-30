using Microsoft.Data.Sqlite;
using MusicPlayer.Application;
using MusicPlayer.Domain;
using MusicPlayer.Infrastructure;
using Xunit;

namespace MusicPlayer.Tests;

public sealed class LibraryExpansionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("Citla-library-").FullName;
    private readonly Clock clock = new();
    private LocalStore Store => new(root, clock);
    private static PlaylistItem Item(int n) => new(new($"BV{n}", 1), "同名曲目");
    private static AudioSource Source(long cid) => new(new("aac", 30280, 192000), [new("https://cdn.example/song")], true, cid);
    private static Task Bytes(Stream dst, CancellationToken ct) => dst.WriteAsync(new byte[] { 1, 2, 3 }, ct).AsTask();

    [Fact]
    public async Task Import_commits_in_source_order_reports_counts_and_skips_duplicate_parts()
    {
        var db = Store;
        await db.InitializeAsync(default);
        var source = new Pages();
        var app = new LibraryImport(db);
        var session = new AccountSession(new(12, "示例", false), "[]");
        var folder = new ImportFolder(5, "收藏");
        var result = await app.ImportAsync(source, session, folder, null, "新歌单", default);
        Assert.Equal((81, 1, 2), (result.Added, result.Duplicates, result.Unavailable));
        Assert.Equal(Enumerable.Range(0, 81).Select(i => Item(i).Track), (await db.ListAsync(default)).Single(p => p.Id == result.PlaylistId).Items.Select(i => i.Track));
        var again = await app.ImportAsync(source, session, folder, result.PlaylistId, null, default);
        Assert.Equal((0, 82, 2), (again.Added, again.Duplicates, again.Unavailable));
        source.Fail = true;
        await Assert.ThrowsAsync<IOException>(() => app.ImportAsync(source, session, folder, null, "失败的歌单", default));
        Assert.DoesNotContain(await db.ListAsync(default), p => p.Name == "失败的歌单");
    }

    [Fact]
    public async Task History_caps_events_at_one_thousand_and_batch_deletion_preserves_memberships()
    {
        var db = Store;
        await db.InitializeAsync(default);
        var item = Item(1);
        await db.AddAsync(Playlist.DefaultId, item, default);
        for (int i = 0; i <= 1000; i++) await db.RecordAsync(item with { Title = $"开播{i}" }, clock.GetUtcNow(), default);
        var history = await db.HistoryAsync(default);
        Assert.Equal(1000, history.Count);
        Assert.Equal("开播1", history[^1].Item.Title);
        var batch = await db.AddRangeAsync(null, "从历史加入", history.Select(e => e.Item).ToList(), default);
        Assert.Equal((1, 999), (batch.Added, batch.Duplicates));
        await db.DeleteHistoryAsync(history.Take(100).Select(e => e.Id).ToList(), default);
        Assert.Equal(900, (await db.HistoryAsync(default)).Count);
        await db.RemoveRangeAsync(batch.PlaylistId, [item.Track], default);
        Assert.Single((await db.ListAsync(default)).Single(p => p.Id == Playlist.DefaultId).Items);
    }

    [Fact]
    public async Task History_pages_keep_event_order_and_clamp_after_deleting_the_last_page()
    {
        var db = Store;
        await db.InitializeAsync(default);
        for (int i = 1; i <= 51; i++) await db.RecordAsync(Item(i), clock.GetUtcNow(), default);
        var first = await db.ReadHistoryPageAsync(1, default);
        Assert.Equal((1, 2, 51), (first.Number, first.Pages, first.Total));
        Assert.Equal(Enumerable.Range(2, 50).Reverse().Select(i => Item(i).Track), first.Items.Select(i => i.Item.Track));
        var last = await db.ReadHistoryPageAsync(2, default);
        var oldest = Assert.Single(last.Items);
        Assert.Equal(Item(1).Track, oldest.Item.Track);
        await db.DeleteHistoryAsync([oldest.Id], default);
        var clamped = await db.ReadHistoryPageAsync(2, default);
        Assert.Equal((1, 1, 50), (clamped.Number, clamped.Pages, clamped.Total));
    }

    [Fact]
    public async Task Cross_account_cache_reuses_one_file_only_after_each_account_obtains_a_grant()
    {
        var db = await WithAccounts();
        var track = Item(1).Track;
        int downloads = 0;
        async Task Download(Stream dst, CancellationToken ct) { Interlocked.Increment(ref downloads); await Bytes(dst, ct); }
        await db.SaveAsync(11, track, Source(45), Download, default);
        Assert.Null(await db.OpenAsync(22, track, null, default));
        await db.SaveAsync(22, track, Source(45), Download, default);
        Assert.Equal(1, downloads);
        using var a = await db.OpenAsync(11, track, null, default);
        using var b = await db.OpenAsync(22, track, null, default);
        Assert.NotNull(a); Assert.NotNull(b); Assert.Equal(a.Path, b.Path);
        await db.AddAsync(Playlist.DefaultId, Item(1), default);
        await db.PruneTemporaryAsync(true, default);
        Assert.True(File.Exists(a.Path));
        await db.ClearAsync(11, track, default);
        Assert.Null(await db.OpenAsync(11, track, null, default));
        using var retained = await db.OpenAsync(22, track, null, default);
        Assert.NotNull(retained);
    }

    [Fact]
    public async Task Temp_capacity_excludes_resident_music_and_protects_the_active_reader()
    {
        var db = await WithAccounts();
        await db.AddAsync(Playlist.DefaultId, Item(999), default);
        await db.SaveAsync(11, Item(999).Track, Source(9999), Bytes, default);
        await db.SaveAsync(11, Item(0).Track, Source(1000), Bytes, default);
        using var pinned = await db.OpenAsync(11, Item(0).Track, null, default);
        for (int n = 1; n <= 100; n++)
        {
            clock.Now = clock.Now.AddSeconds(1);
            await db.SaveAsync(11, Item(n).Track, Source(n + 1000), Bytes, default);
        }
        Assert.Null(await db.OpenAsync(11, Item(1).Track, null, default));
        Assert.Equal(101, (await db.CachedTracksAsync(11, default)).Count);
        clock.Now = clock.Now.AddMinutes(11);
        await db.PruneTemporaryAsync(false, default);
        Assert.Equal(101, (await db.CachedTracksAsync(11, default)).Count);
        pinned!.Dispose();
        await db.PruneTemporaryAsync(false, default);
        Assert.Equal(101, (await db.CachedTracksAsync(11, default)).Count);
        clock.Now = clock.Now.AddMinutes(11);
        await db.PruneTemporaryAsync(false, default);
        Assert.Equal(Item(999).Track, Assert.Single(await db.CachedTracksAsync(11, default)));
    }

    [Fact]
    public async Task Temporary_download_promotes_in_flight_and_exit_removes_only_temporary_files()
    {
        var db = await WithAccounts();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var save = db.SaveAsync(11, Item(1).Track, Source(123), async (stream, ct) =>
        {
            entered.SetResult(); await release.Task.WaitAsync(ct); await Bytes(stream, ct);
        }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await db.AddAsync(Playlist.DefaultId, Item(1), default);
        release.SetResult(); await save;
        await db.SaveAsync(11, Item(2).Track, Source(124), Bytes, default);
        await db.PruneTemporaryAsync(true, default);
        Assert.Equal(Item(1).Track, Assert.Single(await db.CachedTracksAsync(11, default)));
        using var lease = await db.OpenAsync(11, Item(1).Track, null, default);
        await db.RemoveAsync(Playlist.DefaultId, Item(1).Track, default);
        Assert.True(File.Exists(lease!.Path));
        lease.Dispose(); Assert.False(File.Exists(lease.Path));
    }

    [Fact]
    public async Task Upgrade_preserves_order_permissions_and_preferences_when_old_cids_merge_into_part_one()
    {
        string first = Guid.NewGuid().ToString("N");
        string duplicate = Guid.NewGuid().ToString("N");
        var audio = Directory.CreateDirectory(Path.Combine(root, "Audio"));
        foreach (string id in new[] { first, duplicate })
            await File.WriteAllBytesAsync(Path.Combine(audio.FullName, id + ".audio"), [1, 2, 3]);
        await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "music.db"),
            ForeignKeys = true,
            Pooling = false
        }.ToString()))
        {
            await db.OpenAsync();
            using var schema = typeof(LocalStore).Assembly.GetManifestResourceStream("MusicPlayer.Infrastructure.StorageSchema.sql")!;
            using var reader = new StreamReader(schema);
            using var cmd = db.CreateCommand();
            cmd.CommandText = await reader.ReadToEndAsync();
            cmd.ExecuteNonQuery();
            cmd.CommandText = """
                INSERT INTO Playlists VALUES($id,'默认歌单',1);
                INSERT INTO Tracks VALUES(1,'BVone',10,'甲'),(2,'BVtwo',11,'乙'),(3,'BVone',12,'甲新版');
                INSERT INTO PlaylistItems VALUES($id,2,0),($id,1,1),($id,3,2);
                INSERT INTO Accounts VALUES(11,'示例一',0,X'01'),(22,'示例二',0,X'02');
                INSERT INTO AppSettings VALUES('volume','31');
                INSERT INTO AudioCache VALUES(11,1,'aac',30280,192000,$first,1),(22,1,'aac',30280,192000,$other,1);
                """;
            cmd.Parameters.AddWithValue("$id", Playlist.DefaultId.ToString());
            cmd.Parameters.AddWithValue("$first", first);
            cmd.Parameters.AddWithValue("$other", duplicate);
            cmd.ExecuteNonQuery();
        }
        var store = Store;
        await store.InitializeAsync(default);
        await store.InitializeAsync(default);
        var playlist = Assert.Single(await store.ListAsync(default));
        var track = new TrackRef("BVone");
        Assert.Equal(new[] { new TrackRef("BVtwo"), track }, playlist.Items.Select(i => i.Track));
        Assert.Equal(31, await store.GetVolumeAsync(default));
        using var a = await store.OpenAsync(11, track, null, default);
        using var b = await store.OpenAsync(22, track, null, default);
        Assert.NotNull(a); Assert.NotNull(b);
        Assert.Equal(a.Path, b.Path);
        Assert.Single(audio.GetFiles("*.audio"));
        await store.ReconcileAsync(11, track, [Source(12)], default);
        Assert.Null(await store.OpenAsync(11, track, null, default));
        Assert.True(File.Exists(b.Path));
    }

    [Fact]
    public async Task Each_account_can_play_only_its_granted_variants_after_quality_update()
    {
        var store = await WithAccounts();
        var track = Item(1).Track;
        var low = Source(9);
        var high = low with { Spec = new("flac", 30251, 900000) };
        await store.AddAsync(Playlist.DefaultId, Item(1), default);
        await store.SaveAsync(11, track, low, Bytes, default);
        Assert.Null(await store.OpenAsync(22, track, null, default));
        await store.ReconcileAsync(22, track, [low, high], default);
        using (var shared = await store.OpenAsync(22, track, null, default))
            Assert.NotNull(shared);
        await store.SaveAsync(22, track, high, Bytes, default);
        using var ordinary = await store.OpenAsync(11, track, null, default);
        using var vip = await store.OpenAsync(22, track, null, default);
        Assert.NotNull(ordinary); Assert.NotNull(vip);
        Assert.NotEqual(ordinary.Path, vip.Path);
        Assert.Null(await store.OpenAsync(11, track, high.Spec, default));
        await store.ReconcileAsync(22, track, [low], default);
        using var downgraded = await store.OpenAsync(22, track, null, default);
        Assert.Equal(ordinary.Path, downgraded!.Path);
        vip.Dispose();
        Assert.False(File.Exists(vip.Path));
    }

    [Fact]
    public async Task Abandoned_download_releases_the_reserved_temporary_slot()
    {
        var store = await WithAccounts();
        await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(11, Item(6).Track, Source(66),
            (_, _) => throw new IOException("连接中断"), default));
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "music.db"),
            Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM TemporaryTracks";
        Assert.Equal(0L, cmd.ExecuteScalar());
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "Audio")));
    }

    private async Task<LocalStore> WithAccounts()
    {
        var db = Store; await db.InitializeAsync(default);
        foreach (int id in new[] { 11, 22 }) await db.SaveAsync(new AccountSession(new(id, "示例", false), "[]"), default);
        return db;
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Pages : ITrackImportSource
    {
        public bool Fail;
        public Task<IReadOnlyList<ImportFolder>> FoldersAsync(AccountSession session, CancellationToken ct) => throw new NotSupportedException();
        public Task<ImportPage> PageAsync(AccountSession session, ImportFolder folder, int page, CancellationToken ct)
        {
            if (Fail && page == 2) throw new IOException();
            ImportPage result = page < 3 ? new(Enumerable.Range((page - 1) * 40, 40).Select(Item).ToList(), 0, true) : new([Item(80), Item(0)], 2, false);
            return Task.FromResult(result);
        }
    }
    public void Dispose() => Directory.Delete(root, true);
}
