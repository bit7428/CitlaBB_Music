using MusicPlayer.Application;
using MusicPlayer.Domain;
using Xunit;

namespace MusicPlayer.Tests;

public sealed class SelectionCommandTests
{
    private static readonly TrackRef A = new("BVselectA");
    private static readonly TrackRef B = new("BVselectB");
    private static readonly TrackRef C = new("BVselectC");

    [Fact]
    public void Page_selection_only_contains_the_loaded_page_and_page_change_clears_it()
    {
        var state = new SelectionState();
        var command = new SelectCurrentPageCommand(state);

        command.Execute(["a", "b"], page: 1, total: 120, contextKey: "playlist-1");
        Assert.Equal(["a", "b"], state.PageSelection.OrderBy(x => x));
        Assert.Empty(state.ListSelection);
        Assert.Equal(1, state.CurrentPage);

        command.Execute(["c", "d"], page: 2, total: 120, contextKey: "playlist-1");
        Assert.Equal(["c", "d"], state.PageSelection.OrderBy(x => x));
        Assert.Equal(2, state.CurrentPage);
        Assert.Equal(120, state.ListTotal);
    }

    [Fact]
    public void Changing_the_list_reconciles_only_the_list_scope_and_keeps_page_scope_independent()
    {
        var state = new SelectionState();
        state.SetContext("playlist", 1, 3);
        state.SetPage(["a"]);
        state.SetList(["a", "b"]);

        state.SetContext("playlist", 2, 2);
        Assert.Empty(state.PageSelection);
        Assert.Equal(["a", "b"], state.ListSelection.OrderBy(x => x));
        state.ReconcileList(["b", "c"]);
        Assert.Equal(["b"], state.ListSelection);
        Assert.Equal(2, state.ListTotal);
    }

    [Fact]
    public async Task Entire_list_selection_loads_all_ids_without_loading_rows()
    {
        var state = new SelectionState();
        var command = new SelectEntireListCommand(state);
        var loaded = 0;

        await command.ExecuteAsync(async _ =>
        {
            loaded++;
            await Task.Yield();
            return (IReadOnlyCollection<string>)["a", "b", "c"];
        }, "history", page: 3, total: 3, default);

        Assert.Equal(1, loaded);
        Assert.Equal(["a", "b", "c"], state.ListSelection.OrderBy(x => x));
        Assert.Equal(3, state.ListTotal);
        Assert.Equal(3, state.CurrentPage);
        Assert.False(state.IsLoading);
    }

    [Fact]
    public async Task Empty_list_and_stale_fast_switch_do_not_leave_selection_behind()
    {
        var state = new SelectionState();
        var command = new SelectEntireListCommand(state);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = command.ExecuteAsync(async ct =>
        {
            firstStarted.SetResult();
            await releaseFirst.Task.WaitAsync(ct);
            return (IReadOnlyCollection<string>)["old"];
        }, "old", 1, 1, default);
        await firstStarted.Task;
        var second = command.ExecuteAsync(_ => Task.FromResult<IReadOnlyCollection<string>>([]), "new", 1, 0, default);
        releaseFirst.SetResult();

        Assert.False(await first);
        Assert.True(await second);
        Assert.Empty(state.ListSelection);
        Assert.Empty(state.PageSelection);
        Assert.Equal(0, state.ListTotal);
        Assert.False(state.IsLoading);
    }

    [Fact]
    public async Task Batch_add_deduplicates_by_playlist_and_track()
    {
        var repository = new RecordingPlaylistRepository();
        var command = new BatchAddTracksToPlaylistCommand(repository);
        var playlist = Guid.NewGuid();

        var result = await command.ExecuteAsync(playlist,
            [new(A, "A"), new(A, "A duplicate"), new(B, "B")], default);

        Assert.Equal(2, repository.LastItems.Count);
        Assert.Equal(2, result.Added);
        Assert.Equal(1, result.Duplicates);
    }

    [Fact]
    public async Task Batch_remove_is_scoped_to_playlist_and_batch_play_uses_one_session()
    {
        var repository = new RecordingPlaylistRepository();
        var remove = new BatchRemoveTracksCommand(repository, null);
        var playlist = Guid.NewGuid();
        await remove.ExecutePlaylistAsync(playlist, [A, A, B], default);
        Assert.Equal(playlist, repository.LastPlaylist);
        Assert.Equal(2, repository.LastTracks.Count);

        var starts = 0;
        var play = new BatchPlayTracksCommand((_, _) => { starts++; return Task.CompletedTask; });
        await play.ExecuteAsync(new Playlist(playlist, "P", [new(A, "A"), new(B, "B")]), [new(A, "A"), new(B, "B")], default);
        Assert.Equal(1, starts);
    }

    private sealed class RecordingPlaylistRepository : IPlaylistRepository
    {
        public IReadOnlyList<PlaylistItem> LastItems { get; private set; } = [];
        public Guid LastPlaylist { get; private set; }
        public IReadOnlyList<TrackRef> LastTracks { get; private set; } = [];
        public Task<BatchResult> AddRangeAsync(Guid? id, string? newName, IReadOnlyList<PlaylistItem> items, CancellationToken ct)
        { LastPlaylist = id ?? Guid.Empty; LastItems = items; return Task.FromResult(new BatchResult(LastPlaylist, items.Count, 0)); }
        public Task RemoveRangeAsync(Guid id, IReadOnlyList<TrackRef> tracks, CancellationToken ct)
        { LastPlaylist = id; LastTracks = tracks; return Task.CompletedTask; }
        public Task<IReadOnlyList<Playlist>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Playlist>>([]);
        public Task<Guid> CreateAsync(string name, CancellationToken ct) => Task.FromResult(Guid.NewGuid());
        public Task<bool> AddAsync(Guid id, PlaylistItem item, CancellationToken ct) => Task.FromResult(true);
        public Task RemoveAsync(Guid id, TrackRef track, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteAsync(Guid id, CancellationToken ct) => Task.CompletedTask;
    }

}
