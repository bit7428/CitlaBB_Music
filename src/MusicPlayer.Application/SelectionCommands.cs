using MusicPlayer.Domain;

namespace MusicPlayer.Application;

public enum SelectionScope { Page, List }

/// <summary>Stores identifiers instead of row objects, so virtualized pages do not allocate a second row graph.</summary>
public sealed class SelectionState
{
    private readonly HashSet<string> page = new(StringComparer.Ordinal);
    private readonly HashSet<string> list = new(StringComparer.Ordinal);

    public IReadOnlySet<string> PageSelection => page;
    public IReadOnlySet<string> ListSelection => list;
    public int ListTotal { get; private set; }
    public int CurrentPage { get; private set; } = 1;
    public string ContextKey { get; private set; } = "";
    public bool IsLoading { get; internal set; }
    public int Count(SelectionScope scope) => scope == SelectionScope.Page ? page.Count : list.Count;

    public void SetContext(string contextKey, int pageNumber, int total)
    {
        contextKey ??= "";
        if (!StringComparer.Ordinal.Equals(ContextKey, contextKey))
        {
            ContextKey = contextKey;
            page.Clear();
            list.Clear();
        }
        if (CurrentPage != Math.Max(1, pageNumber)) page.Clear();
        CurrentPage = Math.Max(1, pageNumber);
        ListTotal = Math.Max(0, total);
    }

    public void SetPage(IEnumerable<string> identifiers)
    {
        page.Clear();
        page.UnionWith(identifiers.Where(static id => !string.IsNullOrWhiteSpace(id)));
    }

    public void SetList(IEnumerable<string> identifiers)
    {
        list.Clear();
        list.UnionWith(identifiers.Where(static id => !string.IsNullOrWhiteSpace(id)));
        ListTotal = list.Count;
    }

    public void ReconcileList(IEnumerable<string> identifiers)
    {
        var current = identifiers.ToHashSet(StringComparer.Ordinal);
        list.IntersectWith(current);
        ListTotal = current.Count;
    }

    public void Clear(SelectionScope? scope = null)
    {
        if (scope is null or SelectionScope.Page) page.Clear();
        if (scope is null or SelectionScope.List) list.Clear();
    }
}

public sealed class SelectCurrentPageCommand(SelectionState state)
{
    public SelectionState State { get; } = state;

    public void Execute(IEnumerable<string> pageIdentifiers, int page, int total, string contextKey)
    {
        State.SetContext(contextKey, page, total);
        State.SetPage(pageIdentifiers);
    }
}

public sealed class SelectEntireListCommand(SelectionState state)
{
    private int request;
    public SelectionState State { get; } = state;

    public async Task<bool> ExecuteAsync(
        Func<CancellationToken, Task<IReadOnlyCollection<string>>> loadIdentifiers,
        string contextKey, int page, int total, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(loadIdentifiers);
        int current = Interlocked.Increment(ref request);
        State.IsLoading = true;
        try
        {
            var identifiers = await loadIdentifiers(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (current != Volatile.Read(ref request)) return false;
            State.SetContext(contextKey, page, total);
            State.SetList(identifiers);
            return true;
        }
        finally
        {
            if (current == Volatile.Read(ref request)) State.IsLoading = false;
        }
    }
}

public sealed class ClearSelectionCommand(SelectionState state)
{
    public void Execute(SelectionScope? scope = null) => state.Clear(scope);
}

public sealed class BatchAddTracksToPlaylistCommand(IPlaylistRepository repository)
{
    public async Task<BatchResult> ExecuteAsync(Guid playlistId, IEnumerable<PlaylistItem> items, CancellationToken ct)
    {
        var unique = items.DistinctBy(item => item.Track).ToArray();
        var result = await repository.AddRangeAsync(playlistId, null, unique, ct).ConfigureAwait(false);
        return result with { Duplicates = result.Duplicates + Math.Max(0, items.Count() - unique.Length) };
    }
}

public sealed class BatchRemoveTracksCommand(IPlaylistRepository playlists, IHistoryRepository? history)
{
    public Task ExecutePlaylistAsync(Guid playlistId, IEnumerable<TrackRef> tracks, CancellationToken ct) =>
        playlists.RemoveRangeAsync(playlistId, tracks.Distinct().ToArray(), ct);

    public Task ExecuteHistoryAsync(IEnumerable<long> historyIds, CancellationToken ct) =>
        history is null
            ? throw new InvalidOperationException("历史记录仓储未配置。")
            : history.DeleteHistoryAsync(historyIds.Distinct().ToArray(), ct);
}

public sealed class BatchPlayTracksCommand
{
    private readonly Func<Playlist, TrackRef, Task> start;
    public BatchPlayTracksCommand(PlaybackController playback) : this(playback.PlayAsync) { }
    public BatchPlayTracksCommand(Func<Playlist, TrackRef, Task> start) => this.start = start;

    public Task ExecuteAsync(Playlist source, IEnumerable<PlaylistItem> items, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var selected = items.DistinctBy(item => item.Track).ToArray();
        if (selected.Length == 0) return Task.CompletedTask;
        var subset = new Playlist(source.Id, source.Name, selected);
        return start(subset, selected[0].Track);
    }
}
