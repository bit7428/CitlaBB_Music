using Microsoft.Data.Sqlite;
using MusicPlayer.Application;
using MusicPlayer.Domain;

namespace MusicPlayer.Infrastructure;

public sealed partial class LocalStore : IPlaylistRepository, IAccountSessionStore, IAudioCacheStore, IHistoryRepository
{
    private readonly string dataRoot;
    private readonly string defaultCacheRoot;
    private string cacheRoot;
    private readonly string connectionString;
    // SQLite operations and the matching in-memory lease transitions share this lock.
    // HTTP downloads run outside it so a slow download never holds up playlist edits.
    private readonly object gate = new();

    private readonly TimeProvider clock;

    public LocalStore(string root, TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        root = Path.GetFullPath(root);
        dataRoot = root;
        cacheRoot = defaultCacheRoot = Path.Combine(root, "Audio");
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "music.db"),
            ForeignKeys = true,
            Pooling = false
        }.ToString();
    }

    private Task<T> Work<T>(Func<SqliteConnection, T> action, CancellationToken ct) => Task.Run(() =>
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            using var db = new SqliteConnection(connectionString);
            db.Open();
            try { return action(db); }
            catch (SqliteException error) when (error.SqliteErrorCode == 13)
            { throw new CacheDiskFullException(error); }
        }
    }, ct);

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx,
        string sql, params object[] values)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        command.Transaction = tx;
        for (int index = 0; index < values.Length; index++)
            command.Parameters.AddWithValue("$p" + index, values[index]);
        return command;
    }

    private static int Execute(SqliteConnection db, SqliteTransaction? tx, string sql, params object[] values)
    {
        using var command = Command(db, tx, sql, values);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection db, SqliteTransaction? tx, string sql, params object[] values)
    {
        using var command = Command(db, tx, sql, values);
        return command.ExecuteScalar();
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        await Task.Run(() => Directory.CreateDirectory(dataRoot), ct).ConfigureAwait(false);
        await Work(db =>
        {
            using var tx = db.BeginTransaction();
            var version = Convert.ToInt32(Scalar(db, tx, "PRAGMA user_version"));
            if (version > 2) throw new InvalidDataException("此数据库来自更新版本。");
            if (version < 2)
            {
                RunSchema(db, tx, "StorageSchema.sql");
                foreach (var id in FileIds(db, tx, "SELECT FileId FROM AudioCache"))
                    if (!Guid.TryParseExact(id, "N", out _) || !File.Exists(AudioPath(id)))
                        Execute(db, tx, "DELETE FROM AudioCache WHERE FileId=$p0", id);
                RunSchema(db, tx, "LibraryMigration.sql");
            }
            Execute(db, tx, "INSERT INTO Playlists(Id,Name,IsDefault) VALUES($p0,'默认歌单',1) ON CONFLICT(Id) DO NOTHING",
                Playlist.DefaultId.ToString());
            tx.Commit();
            InitializeCacheLocation(db, ct);
            RepairCache(db);
            return true;
        }, ct).ConfigureAwait(false);
    }

    private static void RunSchema(SqliteConnection db, SqliteTransaction tx, string name)
    {
        using var resource = typeof(LocalStore).Assembly.GetManifestResourceStream("MusicPlayer.Infrastructure." + name)
            ?? throw new InvalidOperationException("缺少数据库结构文件。");
        using var reader = new StreamReader(resource);
        Execute(db, tx, reader.ReadToEnd());
    }

    public Task<IReadOnlyList<Playlist>> ListAsync(CancellationToken ct) => Work<IReadOnlyList<Playlist>>(db =>
    {
        using var command = Command(db, null, """
            SELECT p.Id,p.Name,t.Bvid,t.Part,t.Title FROM Playlists p
            LEFT JOIN PlaylistItems m ON m.PlaylistId=p.Id LEFT JOIN Tracks t ON t.Id=m.TrackId
            ORDER BY p.IsDefault DESC,p.rowid,m.Position
            """);
        using var reader = command.ExecuteReader();
        var playlists = new List<Playlist>();
        Playlist? playlist = null;
        while (reader.Read())
        {
            var id = Guid.Parse(reader.GetString(0));
            if (playlist?.Id != id)
            {
                playlist = new Playlist(id, reader.GetString(1));
                playlists.Add(playlist);
            }
            if (!reader.IsDBNull(2))
                playlist.Add(new(new(reader.GetString(2), reader.GetInt32(3)), reader.GetString(4)));
        }
        return playlists;
    }, ct);

    public async Task<Guid> CreateAsync(string name, CancellationToken ct) =>
        (await AddRangeAsync(null, name, [], ct).ConfigureAwait(false)).PlaylistId;

    public async Task<bool> AddAsync(Guid id, PlaylistItem item, CancellationToken ct) =>
        (await AddRangeAsync(id, null, [item], ct).ConfigureAwait(false)).Added > 0;

    private const string FindTrack = "SELECT Id FROM Tracks WHERE Bvid=$p0 AND Part=$p1";

    private static long EnsureTrack(SqliteConnection db, SqliteTransaction tx, TrackRef track, string? title)
    {
        Execute(db, tx, """
            INSERT INTO Tracks(Bvid,Part,Title) VALUES($p0,$p1,COALESCE($p2,$p0))
            ON CONFLICT(Bvid,Part) DO UPDATE SET Title=COALESCE($p2,Title)
            """, track.Bvid, track.Part, (object?)title ?? DBNull.Value);
        return (long)Scalar(db, tx, FindTrack, track.Bvid, track.Part)!;
    }

    public Task<BatchResult> AddRangeAsync(Guid? id, string? newName, IReadOnlyList<PlaylistItem> items,
        CancellationToken ct) => Work(db =>
    {
        using var tx = db.BeginTransaction();
        var target = id ?? Guid.NewGuid();
        if (id is null)
        {
            var playlist = new Playlist(target, newName ?? "");
            Execute(db, tx, "INSERT INTO Playlists(Id,Name) VALUES($p0,$p1)", target.ToString(), playlist.Name);
        }
        else if (Scalar(db, tx, "SELECT 1 FROM Playlists WHERE Id=$p0", target.ToString()) is null)
            throw new InvalidOperationException("目标歌单已删除。");

        var next = (long)Scalar(db, tx, "SELECT COALESCE(MAX(Position),-1)+1 FROM PlaylistItems WHERE PlaylistId=$p0", target.ToString())!;
        var added = 0;
        foreach (var item in items.DistinctBy(i => i.Track))
        {
            ct.ThrowIfCancellationRequested();
            var trackId = EnsureTrack(db, tx, item.Track, item.Title);
            added += Execute(db, tx, """
                INSERT INTO PlaylistItems(PlaylistId,TrackId,Position) VALUES($p0,$p1,$p2)
                ON CONFLICT(PlaylistId,TrackId) DO NOTHING
                """, target.ToString(), trackId, next + added);
            Execute(db, tx, "DELETE FROM TemporaryTracks WHERE TrackId=$p0", trackId);
        }
        ct.ThrowIfCancellationRequested();
        tx.Commit();
        return new BatchResult(target, added, items.Count - added);
    }, ct);

    public Task RemoveAsync(Guid id, TrackRef track, CancellationToken ct) => RemoveRangeAsync(id, [track], ct);

    public Task RemoveRangeAsync(Guid id, IReadOnlyList<TrackRef> tracks, CancellationToken ct) => Work(db =>
    {
        using var tx = db.BeginTransaction();
        foreach (var track in tracks.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            Execute(db, tx, """
                DELETE FROM PlaylistItems WHERE PlaylistId=$p0 AND TrackId=(SELECT Id FROM Tracks WHERE Bvid=$p1 AND Part=$p2)
                """, id.ToString(), track.Bvid, track.Part);
        }
        ReclaimUnreferenced(db, tx);
        return true;
    }, ct);

    public Task DeleteAsync(Guid id, CancellationToken ct) => Work(db =>
    {
        using var tx = db.BeginTransaction();
        if (Scalar(db, tx, "SELECT Name FROM Playlists WHERE Id=$p0", id.ToString()) is string name)
        {
            new Playlist(id, name).EnsureDeletable();
            Execute(db, tx, "DELETE FROM Playlists WHERE Id=$p0", id.ToString());
        }
        ReclaimUnreferenced(db, tx);
        return true;
    }, ct);

    public Task RecordAsync(PlaylistItem item, DateTimeOffset startedAt, CancellationToken ct) => Work(db =>
    {
        using var tx = db.BeginTransaction();
        var trackId = EnsureTrack(db, tx, item.Track, item.Title);
        Execute(db, tx, "INSERT INTO PlayHistory(TrackId,Title,StartedAt) VALUES($p0,$p1,$p2)",
            trackId, item.Title, startedAt.ToUnixTimeMilliseconds());
        Execute(db, tx, "DELETE FROM PlayHistory WHERE Id <= (SELECT Id FROM PlayHistory ORDER BY Id DESC LIMIT 1 OFFSET $p0)",
            HistoryEntry.RetentionLimit);
        tx.Commit();
        return true;
    }, ct);

    public Task<IReadOnlyList<HistoryEntry>> HistoryAsync(CancellationToken ct) => Work<IReadOnlyList<HistoryEntry>>(db =>
        ReadHistory(db, HistoryEntry.RetentionLimit, 0), ct);

    public Task<ListPage<HistoryEntry>> ReadHistoryPageAsync(int requested, CancellationToken ct) =>
        Work(db =>
        {
            var total = Convert.ToInt32(Scalar(db, null, "SELECT COUNT(*) FROM PlayHistory"));
            var page = ListPage<HistoryEntry>.Clamp(requested, total);
            const int size = ListPage<HistoryEntry>.Size;
            return new ListPage<HistoryEntry>(ReadHistory(db, size, (page - 1) * size), page, total);
        }, ct);

    private static IReadOnlyList<HistoryEntry> ReadHistory(SqliteConnection db, int size, int offset)
    {
        using var cmd = Command(db, null, """
            SELECT h.Id,t.Bvid,t.Part,h.Title,h.StartedAt FROM PlayHistory h JOIN Tracks t ON t.Id=h.TrackId
            ORDER BY h.Id DESC LIMIT $p0 OFFSET $p1
            """, size, offset);
        using var reader = cmd.ExecuteReader();
        var rows = new List<HistoryEntry>();
        while (reader.Read())
            rows.Add(new(reader.GetInt64(0), new(new(reader.GetString(1), reader.GetInt32(2)), reader.GetString(3)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4))));
        return rows;
    }

    public Task DeleteHistoryAsync(IReadOnlyList<long> ids, CancellationToken ct) => Work(db =>
    {
        using var tx = db.BeginTransaction();
        foreach (var id in ids.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            Execute(db, tx, "DELETE FROM PlayHistory WHERE Id=$p0", id);
        }
        tx.Commit();
        return true;
    }, ct);
}
