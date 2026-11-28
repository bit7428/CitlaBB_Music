using Microsoft.Data.Sqlite;
using MusicPlayer.Application;
using MusicPlayer.Domain;

namespace MusicPlayer.Infrastructure;

public sealed partial class LocalStore : IPlaylistRepository, IAccountSessionStore, IAudioCacheStore
{
    private readonly string cacheRoot;
    private readonly string connectionString;
    // SQLite operations and the matching in-memory lease transitions share this lock.
    // HTTP downloads run outside it so a slow download never holds up playlist edits.
    private readonly object gate = new();

    public LocalStore(string root)
    {
        root = Path.GetFullPath(root);
        cacheRoot = Path.Combine(root, "Audio");
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "music.db"),
            ForeignKeys = true, Pooling = false
        }.ToString();
    }

    private Task<T> Work<T>(Func<SqliteConnection, T> action, CancellationToken ct) => Task.Run(() =>
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            using var db = new SqliteConnection(connectionString);
            db.Open();
            return action(db);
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
        await Task.Run(() => Directory.CreateDirectory(cacheRoot), ct).ConfigureAwait(false);
        await Work(db =>
        {
            using var tx = db.BeginTransaction();
            var assembly = typeof(LocalStore).Assembly;
            using var resource = assembly.GetManifestResourceStream("MusicPlayer.Infrastructure.StorageSchema.sql")
                ?? throw new InvalidOperationException("缺少数据库结构文件");
            using var reader = new StreamReader(resource);
            Execute(db, tx, reader.ReadToEnd());
            Execute(db, tx, "INSERT INTO Playlists(Id,Name,IsDefault) VALUES($p0,'默认歌单',1) ON CONFLICT(Id) DO NOTHING",
                Playlist.DefaultId.ToString());
            tx.Commit();
            RepairCache(db);
            return true;
        }, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<Playlist>> ListAsync(CancellationToken ct) => Work<IReadOnlyList<Playlist>>(db =>
    {
        using var command = Command(db, null, """
            SELECT p.Id,p.Name,t.Bvid,t.Cid,t.Title FROM Playlists p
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
                playlist.Add(new(new(reader.GetString(2), reader.GetInt64(3)), reader.GetString(4)));
        }
        return playlists;
    }, ct);

    public Task<Guid> CreateAsync(string name, CancellationToken ct) => Work(db =>
    {
        var playlist = new Playlist(Guid.NewGuid(), name);
        Execute(db, null, "INSERT INTO Playlists(Id,Name) VALUES($p0,$p1)", playlist.Id.ToString(), playlist.Name);
        return playlist.Id;
    }, ct);

    public Task<bool> AddAsync(Guid id, PlaylistItem item, CancellationToken ct) => Work(db =>
    {
        using var tx = db.BeginTransaction();
        Execute(db, tx, """
            INSERT INTO Tracks(Bvid,Cid,Title) VALUES($p0,$p1,$p2)
            ON CONFLICT(Bvid,Cid) DO UPDATE SET Title=excluded.Title
            """, item.Track.Bvid, item.Track.Cid, item.Title);
        var changed = Execute(db, tx, """
            INSERT INTO PlaylistItems(PlaylistId,TrackId,Position)
            SELECT $p0,Id,(SELECT COALESCE(MAX(Position),-1)+1 FROM PlaylistItems WHERE PlaylistId=$p0)
            FROM Tracks WHERE Bvid=$p1 AND Cid=$p2
            ON CONFLICT(PlaylistId,TrackId) DO NOTHING
            """, id.ToString(), item.Track.Bvid, item.Track.Cid);
        tx.Commit();
        return changed > 0;
    }, ct);

    public Task RemoveAsync(Guid id, TrackRef track, CancellationToken ct) => Work(db =>
    {
        using var tx = db.BeginTransaction();
        Execute(db, tx, """
            DELETE FROM PlaylistItems WHERE PlaylistId=$p0 AND
            TrackId=(SELECT Id FROM Tracks WHERE Bvid=$p1 AND Cid=$p2)
            """, id.ToString(), track.Bvid, track.Cid);
        CollectOrphans(db, tx);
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
        CollectOrphans(db, tx);
        return true;
    }, ct);

    private void CollectOrphans(SqliteConnection db, SqliteTransaction tx)
    {
        const string orphanIds = "SELECT Id FROM Tracks t WHERE NOT EXISTS(SELECT 1 FROM PlaylistItems m WHERE m.TrackId=t.Id)";
        using var select = Command(db, tx, $"SELECT Bvid,Cid FROM Tracks WHERE Id IN ({orphanIds})");
        var tracks = new HashSet<TrackRef>();
        using (var reader = select.ExecuteReader())
            while (reader.Read()) tracks.Add(new(reader.GetString(0), reader.GetInt64(1)));
        var files = FileIds(db, tx, $"SELECT FileId FROM AudioCache WHERE TrackId IN ({orphanIds})");
        Execute(db, tx, $"DELETE FROM Tracks WHERE Id IN ({orphanIds})");
        tx.Commit();
        CancelDownloads(k => tracks.Contains(k.Track));
        foreach (var file in files) Retire(file);
    }
}
