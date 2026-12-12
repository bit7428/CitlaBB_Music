using Microsoft.Data.Sqlite;
using MusicPlayer.Application;
using MusicPlayer.Domain;

namespace MusicPlayer.Infrastructure;

public sealed partial class LocalStore
{
    private sealed record FileKey(string Bvid, long Cid, int Quality);
    private sealed class Request(long uid, long trackId, CancellationToken token)
    {
        public long Uid { get; } = uid;
        public long TrackId { get; } = trackId;
        public bool Removed { get; set; }
        public bool Valid => !Removed && !token.IsCancellationRequested;
    }

    private sealed class DownloadJob
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public List<Request> Requests { get; } = [];
        public Task Completion { get; set; } = Task.CompletedTask;
        public bool Finished { get; set; }
    }

    private readonly SemaphoreSlim downloadSlot = new(1);
    private readonly Dictionary<FileKey, DownloadJob> jobs = [];
    private readonly Dictionary<string, int> leases = [];
    private readonly Dictionary<long, int> trackReaders = [];
    private readonly HashSet<string> retired = [];
    private const string Resident = "SELECT 1 FROM PlaylistItems WHERE TrackId=$p0";
    private const string Temporary = "SELECT 1 FROM TemporaryTracks WHERE TrackId=$p0";
    private const string UnreferencedFiles = "SELECT FileId FROM AudioCache f WHERE NOT EXISTS(SELECT 1 FROM AccountAudio g WHERE g.FileId=f.FileId)";

    private string AudioPath(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("无效的音频文件标识。");
        return Path.Combine(cacheRoot, id + ".audio");
    }

    private static List<string> FileIds(SqliteConnection db, SqliteTransaction? tx, string sql, params object[] values)
    {
        using var cmd = Command(db, tx, sql, values);
        using var reader = cmd.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* Startup repair retries stale files. */ }
        catch (UnauthorizedAccessException) { }
    }

    private void Retire(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return;
        if (leases.ContainsKey(id)) retired.Add(id);
        else TryDelete(AudioPath(id));
    }

    // Remove physical files only after the last account grant has committed its removal.
    private void CommitAndCollect(SqliteConnection db, SqliteTransaction tx)
    {
        var files = FileIds(db, tx, UnreferencedFiles);
        Execute(db, tx, "DELETE FROM AudioCache WHERE FileId IN (" + UnreferencedFiles + ")");
        tx.Commit();
        foreach (var id in files) Retire(id);
    }

    private void ReclaimUnreferenced(SqliteConnection db, SqliteTransaction tx)
    {
        const string missing = """
            SELECT Id FROM Tracks t WHERE NOT EXISTS(SELECT 1 FROM PlaylistItems m WHERE m.TrackId=t.Id)
            AND NOT EXISTS(SELECT 1 FROM TemporaryTracks x WHERE x.TrackId=t.Id)
            """;
        Execute(db, tx, "DELETE FROM AccountAudio WHERE TrackId IN (" + missing + ")");
        CommitAndCollect(db, tx);
        Invalidate(r => Scalar(db, null, Resident, r.TrackId) is null && Scalar(db, null, Temporary, r.TrackId) is null);
    }

    private void RepairCache(SqliteConnection db)
    {
        var indexed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var tx = db.BeginTransaction();
        foreach (var id in FileIds(db, tx, "SELECT FileId FROM AudioCache"))
        {
            if (Guid.TryParseExact(id, "N", out _) && File.Exists(AudioPath(id))) indexed.Add(id);
            else Execute(db, tx, "DELETE FROM AudioCache WHERE FileId=$p0", id);
        }
        Execute(db, tx, "DELETE FROM TemporaryTracks WHERE TrackId NOT IN (SELECT TrackId FROM AccountAudio)");
        CommitAndCollect(db, tx);
        foreach (var path in Directory.EnumerateFiles(cacheRoot))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            if (Path.GetExtension(path) == ".part" || Path.GetExtension(path) == ".audio" && !indexed.Contains(id))
                TryDelete(path);
        }
    }

    public Task<IReadOnlySet<TrackRef>> CachedTracksAsync(long uid, CancellationToken ct) =>
        Work<IReadOnlySet<TrackRef>>(db =>
        {
            using var cmd = Command(db, null, """
                SELECT t.Bvid,t.Part,g.FileId FROM AccountAudio g JOIN Tracks t ON t.Id=g.TrackId WHERE g.AccountUid=$p0
                """, uid);
            using var reader = cmd.ExecuteReader();
            var tracks = new HashSet<TrackRef>();
            while (reader.Read())
                if (File.Exists(AudioPath(reader.GetString(2)))) tracks.Add(new(reader.GetString(0), reader.GetInt32(1)));
            return tracks;
        }, ct);

    public Task<IReadOnlySet<TrackRef>> CachedTracksAsync(long uid, IReadOnlyCollection<TrackRef> requested, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (requested.Count == 0)
            return Task.FromResult<IReadOnlySet<TrackRef>>(new HashSet<TrackRef>());

        var tracks = requested.Distinct().ToArray();
        return Work<IReadOnlySet<TrackRef>>(db =>
        {
            var cached = new HashSet<TrackRef>();
            foreach (var batch in tracks.Chunk(128))
            {
                ct.ThrowIfCancellationRequested();
                var parameters = new object[1 + 2 * batch.Length];
                var values = new string[batch.Length];
                parameters[0] = uid;
                for (int i = 0; i < batch.Length; i++)
                {
                    int bvid = 1 + 2 * i;
                    parameters[bvid] = batch[i].Bvid;
                    parameters[bvid + 1] = batch[i].Part;
                    values[i] = $"($p{bvid},$p{bvid + 1})";
                }

                // Keep the small set of requested tracks on the outside of the indexed joins.
                using var command = Command(db, null, $"""
                    WITH requested(Bvid,Part) AS (VALUES {string.Join(",", values)})
                    SELECT t.Bvid,t.Part,g.FileId FROM requested r CROSS JOIN Tracks t CROSS JOIN AccountAudio g
                    WHERE t.Bvid=r.Bvid AND t.Part=r.Part AND g.AccountUid=$p0 AND g.TrackId=t.Id
                    """, parameters);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var track = new TrackRef(reader.GetString(0), reader.GetInt32(1));
                    if (!cached.Contains(track) && File.Exists(AudioPath(reader.GetString(2)))) cached.Add(track);
                }
            }
            return cached;
        }, ct);
    }

    public Task<CacheLease?> OpenAsync(long uid, TrackRef track, AudioSpec? spec, CancellationToken ct) =>
        Work<CacheLease?>(db =>
        {
            using var cmd = Command(db, null, """
                SELECT f.FileId,f.Codec,f.Quality,f.Bitrate,t.Id FROM AccountAudio g
                JOIN Tracks t ON t.Id=g.TrackId JOIN AudioCache f ON f.FileId=g.FileId
                WHERE g.AccountUid=$p0 AND t.Bvid=$p1 AND t.Part=$p2
                """, uid, track.Bvid, track.Part);
            var entries = new List<(string File, AudioSpec Spec, long TrackId)>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) entries.Add((reader.GetString(0), new(reader.GetString(1), reader.GetInt32(2), reader.GetInt64(3)), reader.GetInt64(4)));
            foreach (var e in entries.OrderByDescending(e => AudioSelector.CodecRank(e.Spec.Codec)).ThenByDescending(e => e.Spec.Bitrate))
            {
                if (spec is not null && (spec.Quality != e.Spec.Quality || spec.Codec != e.Spec.Codec)) continue;
                var path = AudioPath(e.File);
                if (!File.Exists(path)) { Execute(db, null, "DELETE FROM AudioCache WHERE FileId=$p0", e.File); continue; }
                leases[e.File] = leases.GetValueOrDefault(e.File) + 1;
                trackReaders[e.TrackId] = trackReaders.GetValueOrDefault(e.TrackId) + 1;
                return new(path, () => Release(e.File, e.TrackId));
            }
            return null;
        }, ct);

    private void Release(string id, long trackId)
    {
        lock (gate)
        {
            if (--leases[id] == 0)
            {
                leases.Remove(id);
                if (retired.Remove(id)) TryDelete(AudioPath(id));
            }
            if (--trackReaders[trackId] != 0) return;
            trackReaders.Remove(trackId);
            using var db = new SqliteConnection(connectionString);
            db.Open();
            Execute(db, null, "UPDATE TemporaryTracks SET LastUsed=$p0 WHERE TrackId=$p1", clock.GetUtcNow().ToUnixTimeMilliseconds(), trackId);
        }
    }

    private bool IsBusy(long trackId) => trackReaders.ContainsKey(trackId)
        || jobs.Values.Any(job => job.Requests.Any(r => r.TrackId == trackId && r.Valid));

    private void Reserve(SqliteConnection db, SqliteTransaction tx, long trackId)
    {
        if (Scalar(db, tx, Resident, trackId) is not null || Scalar(db, tx, Temporary, trackId) is not null) return;
        if ((long)Scalar(db, tx, "SELECT COUNT(*) FROM TemporaryTracks")! >= CachePolicy.TemporaryLimit)
        {
            long? victim = null;
            using (var cmd = Command(db, tx, "SELECT TrackId FROM TemporaryTracks ORDER BY LastUsed,TrackId"))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) if (!IsBusy(reader.GetInt64(0))) { victim = reader.GetInt64(0); break; }
            if (victim is null) throw new IOException("暂存名额均在使用，请稍后重试。");
            Execute(db, tx, "DELETE FROM TemporaryTracks WHERE TrackId=$p0", victim.Value);
            Execute(db, tx, "DELETE FROM AccountAudio WHERE TrackId=$p0", victim.Value);
        }
        Execute(db, tx, "INSERT INTO TemporaryTracks(TrackId,LastUsed) VALUES($p0,$p1)", trackId, clock.GetUtcNow().ToUnixTimeMilliseconds());
    }

    public Task PruneTemporaryAsync(bool onExit, CancellationToken ct) => Work(db =>
    {
        using var tx = db.BeginTransaction();
        if (!onExit)
        {
            var cutoff = (clock.GetUtcNow() - CachePolicy.TemporaryIdle).ToUnixTimeMilliseconds();
            using var cmd = Command(db, tx, "SELECT TrackId,LastUsed FROM TemporaryTracks");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                if (IsBusy(reader.GetInt64(0)) || reader.GetInt64(1) >= cutoff) return false;
        }
        Execute(db, tx, "DELETE FROM TemporaryTracks");
        ReclaimUnreferenced(db, tx);
        return true;
    }, ct);

    public async Task SaveAsync(long uid, TrackRef track, AudioSource source,
        Func<Stream, CancellationToken, Task> download, CancellationToken ct)
    {
        if (!source.OfflineAllowed) throw new InvalidOperationException("音源未允许离线缓存。");
        if (source.Cid <= 0 || AudioSelector.CodecRank(source.Spec.Codec) == 0) throw new InvalidDataException("无效的音轨规格。");
        var key = new FileKey(track.Bvid, source.Cid, source.Spec.Quality);
        var registration = await Work<(DownloadJob Job, Request Request)?>(db =>
        {
            using var tx = db.BeginTransaction();
            var trackId = EnsureTrack(db, tx, track, null);
            Reserve(db, tx, trackId);
            var file = Scalar(db, tx, "SELECT FileId FROM AudioCache WHERE Bvid=$p0 AND Cid=$p1 AND Quality=$p2",
                key.Bvid, key.Cid, key.Quality) as string;
            if (file is not null && File.Exists(AudioPath(file)))
            {
                Grant(db, tx, uid, trackId, file);
                CommitAndCollect(db, tx);
                return null;
            }
            if (file is not null) Execute(db, tx, "DELETE FROM AudioCache WHERE FileId=$p0", file);
            CommitAndCollect(db, tx);
            var request = new Request(uid, trackId, ct);
            if (!jobs.TryGetValue(key, out var job) || job.Cancellation.IsCancellationRequested)
            {
                jobs[key] = job = new();
                job.Requests.Add(request);
                job.Completion = Task.Run(() => WriteAudioAsync(key, source.Spec, job, download));
            }
            else job.Requests.Add(request);
            return (job, request);
        }, ct).ConfigureAwait(false);
        if (registration is not { } entry) return;
        try
        {
            await entry.Job.Completion.WaitAsync(ct).ConfigureAwait(false);
            if (entry.Request.Removed) throw new OperationCanceledException("缓存请求已取消。");
        }
        finally
        {
            bool waitForCleanup = false;
            lock (gate)
            {
                entry.Request.Removed = true;
                if (!entry.Job.Finished && !entry.Job.Requests.Any(r => r.Valid))
                {
                    _ = entry.Job.Cancellation.CancelAsync();
                    waitForCleanup = true;
                }
            }
            if (waitForCleanup)
                try { await entry.Job.Completion.ConfigureAwait(false); } catch { /* Original await reports failure. */ }
        }
    }

    private static void Grant(SqliteConnection db, SqliteTransaction tx, long uid, long trackId, string file) =>
        Execute(db, tx, "INSERT OR IGNORE INTO AccountAudio(AccountUid,TrackId,FileId) VALUES($p0,$p1,$p2)", uid, trackId, file);

    private async Task WriteAudioAsync(FileKey key, AudioSpec spec, DownloadJob job, Func<Stream, CancellationToken, Task> download)
    {
        var token = job.Cancellation.Token;
        var id = Guid.NewGuid().ToString("N");
        var path = AudioPath(id);
        var part = Path.ChangeExtension(path, ".part");
        bool entered = false;
        try
        {
            await downloadSlot.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await download(output, token).ConfigureAwait(false);
                if (output.Length == 0) throw new IOException("下载的音轨为空。");
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            await Work(db =>
            {
                var recipients = job.Requests.Where(r => r.Valid).ToList();
                if (recipients.Count == 0) throw new OperationCanceledException(token);
                using var tx = db.BeginTransaction();
                File.Move(part, path);
                try
                {
                    Execute(db, tx, "INSERT INTO AudioCache(FileId,Bvid,Cid,Quality,Codec,Bitrate) VALUES($p0,$p1,$p2,$p3,$p4,$p5)",
                        id, key.Bvid, key.Cid, key.Quality, spec.Codec, spec.Bitrate);
                    foreach (var r in recipients) Grant(db, tx, r.Uid, r.TrackId, id);
                    tx.Commit();
                    job.Finished = true;
                    if (jobs.GetValueOrDefault(key) == job) jobs.Remove(key);
                }
                catch { TryDelete(path); throw; }
                return true;
            }, token).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(part);
            lock (gate)
            {
                bool committed = job.Finished;
                job.Finished = true;
                if (jobs.GetValueOrDefault(key) == job) jobs.Remove(key);
                if (!committed) ReleaseReservations(job);
            }
            if (entered) downloadSlot.Release();
            job.Cancellation.Dispose();
        }
    }

    private void ReleaseReservations(DownloadJob job)
    {
        try
        {
            using var db = new SqliteConnection(connectionString);
            db.Open();
            using var tx = db.BeginTransaction();
            foreach (var trackId in job.Requests.Select(request => request.TrackId).Distinct().Where(id => !IsBusy(id)))
                Execute(db, tx, """
                    DELETE FROM TemporaryTracks WHERE TrackId=$p0
                    AND NOT EXISTS(SELECT 1 FROM AccountAudio WHERE TrackId=$p0)
                    """, trackId);
            tx.Commit();
        }
        catch (SqliteException) { /* Startup repair reclaims reservations if storage is unavailable. */ }
    }

    private void Invalidate(Func<Request, bool> predicate)
    {
        foreach (var job in jobs.Values)
        {
            foreach (var r in job.Requests.Where(predicate)) r.Removed = true;
            if (!job.Requests.Any(r => r.Valid)) _ = job.Cancellation.CancelAsync();
        }
    }

    public Task ClearAsync(long uid, TrackRef track, CancellationToken ct) => Work(db =>
    {
        using var tx = db.BeginTransaction();
        if (Scalar(db, tx, FindTrack, track.Bvid, track.Part) is not long trackId) return false;
        Execute(db, tx, "DELETE FROM AccountAudio WHERE AccountUid=$p0 AND TrackId=$p1", uid, trackId);
        CommitAndCollect(db, tx);
        Invalidate(r => r.Uid == uid && r.TrackId == trackId);
        return true;
    }, ct);

    public Task ReconcileAsync(long uid, TrackRef track, IReadOnlyList<AudioSource> sources, CancellationToken ct) => Work(db =>
    {
        using var tx = db.BeginTransaction();
        if (Scalar(db, tx, FindTrack, track.Bvid, track.Part) is not long trackId) return false;
        var allowed = sources.Where(s => s.OfflineAllowed && AudioSelector.CodecRank(s.Spec.Codec) > 0).Select(s => (s.Cid, s.Spec.Quality)).ToHashSet();
        var obsolete = new List<string>();
        using (var cmd = Command(db, tx, """
            SELECT f.FileId,f.Cid,f.Quality FROM AudioCache f JOIN AccountAudio g ON g.FileId=f.FileId
            WHERE g.AccountUid=$p0 AND g.TrackId=$p1
            """, uid, trackId))
        using (var reader = cmd.ExecuteReader())
            while (reader.Read())
                if (!allowed.Contains((reader.GetInt64(1), reader.GetInt32(2)))) obsolete.Add(reader.GetString(0));
        foreach (var id in obsolete) Execute(db, tx, "DELETE FROM AccountAudio WHERE AccountUid=$p0 AND TrackId=$p1 AND FileId=$p2", uid, trackId, id);
        foreach (var variant in allowed)
        {
            var reusable = Scalar(db, tx, "SELECT FileId FROM AudioCache WHERE Bvid=$p0 AND Cid=$p1 AND Quality=$p2",
                track.Bvid, variant.Cid, variant.Quality) as string;
            if (reusable is null || !File.Exists(AudioPath(reusable))) continue;
            Reserve(db, tx, trackId);
            Grant(db, tx, uid, trackId, reusable);
        }
        CommitAndCollect(db, tx);
        return true;
    }, ct);
}
