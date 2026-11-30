using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using MusicPlayer.Application;

namespace MusicPlayer.Infrastructure;

public sealed class CacheLocationUnavailableException : IOException;

public enum CacheMoveState { Copying, Completed, Failed }

public readonly record struct CacheMoveProgress(int Copied, int Total, CacheMoveState State);

public sealed partial class LocalStore : ICacheLocationSettings
{
    public event Action<CacheMoveProgress>? CacheMoveProgressChanged;

    private const string ActiveCache = "cache_directory";
    private const string PendingCache = "cache_directory_pending";
    private const string FailedCacheMove = "cache_directory_move_failed";
    private const string CacheCleanup = "cache_directory_cleanup";
    private const string FolderPrefix = "Citla Music Audio-";
    private sealed record CacheMoveCleanup(string Folder, List<string> FileIds);

    public Task<CacheLocation> GetCacheLocationAsync(CancellationToken ct) => Work(db =>
        new CacheLocation(cacheRoot, CacheSetting(db, PendingCache), CacheSetting(db, FailedCacheMove) == "1"), ct);

    public Task<string> ScheduleCacheMoveAsync(string? folder, CancellationToken ct) => Work(db =>
    {
        var target = defaultCacheRoot;
        if (folder is not null)
        {
            var parent = ValidateChosenFolder(folder);
            target = SamePath(Path.GetDirectoryName(cacheRoot)!, parent) && !SamePath(cacheRoot, defaultCacheRoot)
                ? cacheRoot : Path.Combine(parent, FolderPrefix + Guid.NewGuid().ToString("N"));
        }
        using var tx = db.BeginTransaction();
        SetCacheSetting(db, tx, PendingCache, SamePath(target, cacheRoot) ? null : target);
        SetCacheSetting(db, tx, FailedCacheMove, null);
        tx.Commit();
        return target;
    }, ct);

    public Task CancelCacheMoveAsync(CancellationToken ct) => Work(db =>
        Execute(db, null, "DELETE FROM AppSettings WHERE Key=$p0", PendingCache), ct);

    private void InitializeCacheLocation(SqliteConnection db, CancellationToken ct)
    {
        cacheRoot = CacheSetting(db, ActiveCache) ?? defaultCacheRoot;
        try
        {
            ValidateCacheRoot(cacheRoot);
            if (SamePath(cacheRoot, defaultCacheRoot)) Directory.CreateDirectory(cacheRoot);
            else if (!Directory.Exists(cacheRoot)) throw new DirectoryNotFoundException();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Treat an unplugged volume as unavailable, so repair cannot discard its index.
            throw new CacheLocationUnavailableException();
        }

        FinishCacheCleanup(db);
        if (CacheSetting(db, PendingCache) is { } target && !SamePath(target, cacheRoot))
            ApplyCacheMove(db, target, ct);
    }

    private void ApplyCacheMove(SqliteConnection db, string target, CancellationToken ct)
    {
        var copied = new List<string>();
        var ids = FileIds(db, null, "SELECT FileId FROM AudioCache")
            .Where(id => Guid.TryParseExact(id, "N", out _) && File.Exists(AudioPath(id))).ToList();
        CacheMoveProgressChanged?.Invoke(new(0, ids.Count, CacheMoveState.Copying));
        try
        {
            ValidateCacheRoot(target);
            Directory.CreateDirectory(target);
            foreach (var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                var source = AudioPath(id);
                var destination = Path.Combine(target, id + ".audio");
                RejectReparsePoint(source);
                RejectReparsePoint(destination);
                if (File.Exists(destination))
                {
                    if (!SameAudio(source, destination)) throw new IOException("缓存文件与目标文件冲突。");
                    continue;
                }
                CopyAudio(source, destination, ct);
                copied.Add(destination);
                CacheMoveProgressChanged?.Invoke(new(copied.Count, ids.Count, CacheMoveState.Copying));
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or OperationCanceledException)
        {
            foreach (var path in copied) TryDelete(path);
            if (error is OperationCanceledException) throw;
            using var failed = db.BeginTransaction();
            SetCacheSetting(db, failed, FailedCacheMove, "1");
            SetCacheSetting(db, failed, PendingCache, null);
            failed.Commit();
            CacheMoveProgressChanged?.Invoke(new(0, ids.Count, CacheMoveState.Failed));
            return;
        }

        var cleanups = ReadCacheCleanups(db);
        cleanups.Add(new(cacheRoot, ids));
        using (var tx = db.BeginTransaction())
        {
            SetCacheSetting(db, tx, ActiveCache, SamePath(target, defaultCacheRoot) ? null : target);
            SetCacheSetting(db, tx, PendingCache, null);
            SetCacheSetting(db, tx, FailedCacheMove, null);
            SetCacheSetting(db, tx, CacheCleanup, JsonSerializer.Serialize(cleanups));
            tx.Commit();
        }
        cacheRoot = target;
        FinishCacheCleanup(db);
        CacheMoveProgressChanged?.Invoke(new(ids.Count, ids.Count, CacheMoveState.Completed));
    }

    private static List<CacheMoveCleanup> ReadCacheCleanups(SqliteConnection db) =>
        CacheSetting(db, CacheCleanup) is { } value ? JsonSerializer.Deserialize<List<CacheMoveCleanup>>(value)! : [];

    private void FinishCacheCleanup(SqliteConnection db)
    {
        var cleanups = ReadCacheCleanups(db);
        if (cleanups.RemoveAll(cleanup => SamePath(cleanup.Folder, cacheRoot) || RemoveOldAudio(cleanup)) == 0) return;
        SetCacheSetting(db, null, CacheCleanup, cleanups.Count == 0 ? null : JsonSerializer.Serialize(cleanups));
    }

    private bool RemoveOldAudio(CacheMoveCleanup cleanup)
    {
        try
        {
            ValidateCacheRoot(cleanup.Folder);
            foreach (var id in cleanup.FileIds)
            {
                if (!Guid.TryParseExact(id, "N", out _)) continue;
                var file = Path.Combine(cleanup.Folder, id + ".audio");
                RejectReparsePoint(file);
                if (File.Exists(file)) File.Delete(file);
            }
            if (!SamePath(cleanup.Folder, defaultCacheRoot) && Directory.Exists(cleanup.Folder)
                && !Directory.EnumerateFileSystemEntries(cleanup.Folder).Any()) Directory.Delete(cleanup.Folder);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static void CopyAudio(string source, string destination, CancellationToken ct)
    {
        var staging = Path.Combine(Path.GetDirectoryName(destination)!, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using (var input = File.OpenRead(source))
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                input.CopyToAsync(output, ct).GetAwaiter().GetResult();
                output.Flush(flushToDisk: true);
            }
            File.Move(staging, destination);
        }
        finally { TryDelete(staging); }
    }

    private static bool SameAudio(string source, string destination)
    {
        using var left = File.OpenRead(source);
        using var right = File.OpenRead(destination);
        return left.Length == right.Length && SHA256.HashData(left).AsSpan().SequenceEqual(SHA256.HashData(right));
    }

    private void ValidateCacheRoot(string folder)
    {
        RejectReparsePoint(folder);
        if (SamePath(folder, defaultCacheRoot)) return;
        var name = Path.GetFileName(folder);
        if (!name.StartsWith(FolderPrefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[FolderPrefix.Length..], "N", out _))
            throw new ArgumentException("缓存路径无效。");
        ValidateChosenFolder(Path.GetDirectoryName(folder)!);
    }

    private string ValidateChosenFolder(string folder)
    {
        const string message = "请选择普通本机文件夹。系统、账号数据、网络位置和链接目录不可用。";
        if (folder.Length < 3 || !char.IsAsciiLetter(folder[0]) || folder[1] != ':' || folder[2] != '\\'
            || folder.AsSpan(2).Contains(':')) throw new ArgumentException(message);
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        RejectReparsePoint(path);
        if (!Directory.Exists(path)) throw new ArgumentException(message);
        var longPath = new StringBuilder(32768);
        var length = GetLongPathName(path, longPath, (uint)longPath.Capacity);
        if (length == 0 || length >= longPath.Capacity) throw new ArgumentException(message);
        path = Path.TrimEndingDirectorySeparator(longPath.ToString());
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (SamePath(path, drive.RootDirectory.FullName) || drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new ArgumentException(message);

        string Profile(Environment.SpecialFolder value) => Environment.GetFolderPath(value);
        string profile = Profile(Environment.SpecialFolder.UserProfile);
        string? profiles = Path.GetDirectoryName(profile);
        if ((profiles is not null && ContainsPath(profiles, path) && !ContainsPath(profile, path)) || SamePath(path, profile))
            throw new ArgumentException(message);
        var protectedFolders = new[] { dataRoot, AppContext.BaseDirectory, Profile(Environment.SpecialFolder.Windows),
            Profile(Environment.SpecialFolder.ProgramFiles), Profile(Environment.SpecialFolder.ProgramFilesX86),
            Profile(Environment.SpecialFolder.CommonApplicationData), Profile(Environment.SpecialFolder.LocalApplicationData),
            Profile(Environment.SpecialFolder.ApplicationData) };
        string[] privateFolders = [".git", ".ssh", ".aws", ".gnupg", ".codex"];
        if (protectedFolders.Any(value => value.Length > 0 && (ContainsPath(value, path) || ContainsPath(path, value)))
            || path.Split('\\').Any(segment => segment.Equals("AppData", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase)
                || privateFolders.Contains(segment, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException(message);
        return path;
    }

    private static void RejectReparsePoint(string path)
    {
        for (string? part = path; part is not null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                    throw new ArgumentException("缓存位置不支持链接、目录联接或挂载点。");
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }

    private static bool SamePath(string left, string right) => string.Equals(Path.TrimEndingDirectorySeparator(left),
        Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);

    private static bool ContainsPath(string parent, string child) => SamePath(parent, child) ||
        child.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string? CacheSetting(SqliteConnection db, string key) =>
        Scalar(db, null, "SELECT Value FROM AppSettings WHERE Key=$p0", key) as string;

    private static void SetCacheSetting(SqliteConnection db, SqliteTransaction? tx, string key, string? value)
    {
        if (value is null) Execute(db, tx, "DELETE FROM AppSettings WHERE Key=$p0", key);
        else Execute(db, tx, """
            INSERT INTO AppSettings(Key,Value) VALUES($p0,$p1) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value
            """, key, value);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetLongPathNameW", ExactSpelling = true)]
    private static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint size);
}
