using MusicPlayer.Domain;

namespace MusicPlayer.Application;

public sealed record ImportFolder(long Id, string Name);
public sealed record ImportPage(IReadOnlyList<PlaylistItem> Items, int Unavailable, bool HasMore);
public sealed record BatchResult(Guid PlaylistId, int Added, int Duplicates, int Unavailable = 0);

public interface ITrackImportSource
{
    Task<IReadOnlyList<ImportFolder>> FoldersAsync(AccountSession account, CancellationToken ct);
    Task<ImportPage> PageAsync(AccountSession account, ImportFolder folder, int page, CancellationToken ct);
}

public interface IHistoryRepository
{
    Task RecordAsync(PlaylistItem item, DateTimeOffset startedAt, CancellationToken ct);
    Task<IReadOnlyList<HistoryEntry>> HistoryAsync(CancellationToken ct);
    async Task<ListPage<HistoryEntry>> ReadHistoryPageAsync(int requested, CancellationToken ct)
    {
        var items = await HistoryAsync(ct).ConfigureAwait(false);
        var page = ListPage<HistoryEntry>.Clamp(requested, items.Count);
        const int size = ListPage<HistoryEntry>.Size;
        return new(items.Skip((page - 1) * size).Take(size).ToArray(), page, items.Count);
    }
    Task DeleteHistoryAsync(IReadOnlyList<long> ids, CancellationToken ct);
}

public sealed class LibraryImport(IPlaylistRepository playlists)
{
    public async Task<BatchResult> ImportAsync(ITrackImportSource source, AccountSession session, ImportFolder folder,
        Guid? target, string? newName, CancellationToken ct)
    {
        var items = new List<PlaylistItem>();
        int unavailable = 0;
        for (int page = 1; ; page++)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await source.PageAsync(session, folder, page, ct).ConfigureAwait(false);
            items.AddRange(batch.Items);
            unavailable += batch.Unavailable;
            if (!batch.HasMore) break;
            if (batch.Items.Count + batch.Unavailable == 0)
                throw new GatewayException(FailureKind.Invalid, "收藏夹分页数据不完整，请重新导入。");
        }
        ct.ThrowIfCancellationRequested();
        var result = await playlists.AddRangeAsync(target, newName, items, ct).ConfigureAwait(false);
        return result with { Unavailable = unavailable };
    }
}
