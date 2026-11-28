using Microsoft.Data.Sqlite;
using MusicPlayer.Application;
using MusicPlayer.Domain;

namespace MusicPlayer.Infrastructure;

public sealed partial class LocalStore
{
    private sealed record CacheKey(long Uid, TrackRef Track, AudioSpec Spec);
    private sealed class DownloadJob
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Completion { get; set; } = Task.CompletedTask;
        public int Waiters { get; set; }
    }

    private readonly SemaphoreSlim downloadSlot = new(1);
    private readonly Dictionary<CacheKey, DownloadJob> jobs = [];
    private readonly Dictionary<string, int> leases = [];
    private readonly HashSet<string> retired = [];
    private const string SelectTrack = "SELECT Id FROM Tracks WHERE Bvid=$p1 AND Cid=$p2";

    public Task<IReadOnlySet<TrackRef>> CachedTracksAsync(long uid, CancellationToken ct) =>
        Work<IReadOnlySet<TrackRef>>(db =>
        {
            using var cmd = Command(db, null, """
                SELECT t.Bvid,t.Cid,a.FileId FROM AudioCache a JOIN Tracks t ON t.Id=a.TrackId
                WHERE a.AccountUid=$p0 AND a.OfflineAllowed=1
                """, uid);
            using var reader = cmd.ExecuteReader();
            var result = new HashSet<TrackRef>();
            while (reader.Read())
            {
                string id = reader.GetString(2);
                if (Guid.TryParseExact(id, "N", out _) && File.Exists(AudioPath(id)))
                    result.Add(new(reader.GetString(0), reader.GetInt64(1)));
            }
            return result;
        }, ct);

    private string AudioPath(string fileId)
    {
        if (!Guid.TryParseExact(fileId, "N", out _)) throw new InvalidDataException("无效的音频文件标识。");
        return Path.Combine(cacheRoot, fileId + ".audio");
    }

    private static List<string> FileIds(SqliteConnection db, SqliteTransaction? tx, string sql, params object[] values)
    {
        using var cmd = Command(db, tx, sql, values);
        using var reader = cmd.ExecuteReader();
        var files = new List<string>();
        while (reader.Read()) files.Add(reader.GetString(0));
        return files;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { /* The next startup retries orphan cleanup. */ }
        catch (UnauthorizedAccessException) { /* The next startup retries orphan cleanup. */ }
    }

    private void Retire(string fileId)
    {
        if (!Guid.TryParseExact(fileId, "N", out _)) return;
        if (leases.ContainsKey(fileId)) retired.Add(fileId);
        else TryDelete(AudioPath(fileId));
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
        tx.Commit();
        foreach (var path in Directory.EnumerateFiles(cacheRoot))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            if (Path.GetExtension(path) == ".part" ||
                (Path.GetExtension(path) == ".audio" && !indexed.Contains(id) && !leases.ContainsKey(id)))
                TryDelete(path);
        }
    }

    public Task<CacheLease?> OpenAsync(long uid, TrackRef track, AudioSpec? spec, CancellationToken ct) =>
        Work<CacheLease?>(db =>
        {
            using var cmd = Command(db, null, $"""
                SELECT Codec,Quality,Bitrate,FileId FROM AudioCache
                WHERE AccountUid=$p0 AND TrackId=({SelectTrack}) AND OfflineAllowed=1
                """, uid, track.Bvid, track.Cid);
            var entries = new Dictionary<AudioSpec, string>();
            var missing = new List<string>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    var entry = new AudioSpec(reader.GetString(0), reader.GetInt32(1), reader.GetInt64(2));
                    if (spec is not null && spec != entry) continue;
                    var id = reader.GetString(3);
                    if (Guid.TryParseExact(id, "N", out _) && File.Exists(AudioPath(id))) entries.Add(entry, id);
                    else missing.Add(id);
                }
            }
            foreach (var id in missing) Execute(db, null, "DELETE FROM AudioCache WHERE FileId=$p0", id);
            var best = entries.Keys.Where(s => AudioSelector.CodecRank(s.Codec) > 0)
                .OrderByDescending(s => AudioSelector.CodecRank(s.Codec)).ThenByDescending(s => s.Bitrate)
                .ThenByDescending(s => s.Quality).FirstOrDefault();
            if (best is null) return null;
            var fileId = entries[best];
            leases[fileId] = leases.GetValueOrDefault(fileId) + 1;
            return new CacheLease(AudioPath(fileId), () => Release(fileId));
        }, ct);

    private void Release(string fileId)
    {
        lock (gate)
        {
            if (--leases[fileId] != 0) return;
            leases.Remove(fileId);
            if (retired.Remove(fileId)) TryDelete(AudioPath(fileId));
        }
    }

    public async Task SaveAsync(long uid, TrackRef track, AudioSource source,
        Func<Stream, CancellationToken, Task> download, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!source.OfflineAllowed) throw new InvalidOperationException("该音轨未取得离线缓存权限。");
        if (AudioSelector.CodecRank(source.Spec.Codec) == 0) throw new InvalidOperationException("不支持该音轨编码。");
        var key = new CacheKey(uid, track, source.Spec);
        DownloadJob job;
        lock (gate)
        {
            if (!jobs.TryGetValue(key, out job!))
            {
                jobs[key] = job = new DownloadJob();
                job.Completion = Task.Run(() => DownloadAsync(key, download, job.Cancellation.Token));
            }
            job.Waiters++;
        }
        try { await job.Completion.WaitAsync(ct).ConfigureAwait(false); }
        finally
        {
            var last = false;
            lock (gate)
            {
                if (--job.Waiters == 0)
                {
                    last = true;
                    if (jobs.GetValueOrDefault(key) == job) jobs.Remove(key);
                    if (!job.Completion.IsCompleted) _ = job.Cancellation.CancelAsync();
                }
            }
            if (last)
            {
                try { await job.Completion.ConfigureAwait(false); }
                catch { /* The original await propagates the download or cancellation error. */ }
                job.Cancellation.Dispose();
            }
        }
    }

    private void CancelDownloads(Func<CacheKey, bool> predicate)
    {
        foreach (var key in jobs.Keys.Where(predicate).ToList())
        {
            var job = jobs[key];
            jobs.Remove(key);
            _ = job.Cancellation.CancelAsync();
        }
    }

    private async Task DownloadAsync(CacheKey key, Func<Stream, CancellationToken, Task> download, CancellationToken ct)
    {
        await downloadSlot.WaitAsync(ct).ConfigureAwait(false);
        var id = Guid.NewGuid().ToString("N");
        var finalPath = AudioPath(id);
        var partPath = Path.ChangeExtension(finalPath, ".part");
        try
        {
            using (var hit = await OpenAsync(key.Uid, key.Track, key.Spec, ct).ConfigureAwait(false))
                if (hit is not null) return;
            var trackId = await Work(db => Scalar(db, null,
                "SELECT Id FROM Tracks WHERE Bvid=$p0 AND Cid=$p1", key.Track.Bvid, key.Track.Cid)
                ?? throw new InvalidOperationException("请先将曲目加入歌单。"), ct).ConfigureAwait(false);
            await using (var output = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await download(output, ct).ConfigureAwait(false);
                if (output.Length == 0) throw new IOException("下载的音轨为空。");
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            await Work(db =>
            {
                File.Move(partPath, finalPath);
                try
                {
                    Execute(db, null, """
                        INSERT INTO AudioCache(AccountUid,TrackId,Codec,Quality,Bitrate,FileId,OfflineAllowed)
                        VALUES($p0,$p1,$p2,$p3,$p4,$p5,1)
                        """, key.Uid, trackId, key.Spec.Codec, key.Spec.Quality, key.Spec.Bitrate, id);
                }
                catch { TryDelete(finalPath); throw; }
                return true;
            }, ct).ConfigureAwait(false);
        }
        finally { TryDelete(partPath); downloadSlot.Release(); }
    }

    public Task ClearAsync(long uid, TrackRef track, CancellationToken ct) => Work(db =>
    {
        CancelDownloads(k => k.Uid == uid && k.Track == track);
        using var tx = db.BeginTransaction();
        const string where = " WHERE AccountUid=$p0 AND TrackId=(" + SelectTrack + ")";
        var files = FileIds(db, tx, "SELECT FileId FROM AudioCache" + where, uid, track.Bvid, track.Cid);
        Execute(db, tx, "DELETE FROM AudioCache" + where, uid, track.Bvid, track.Cid);
        tx.Commit();
        foreach (var id in files) Retire(id);
        return true;
    }, ct);
}
