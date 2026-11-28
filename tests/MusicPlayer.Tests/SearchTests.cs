using MusicPlayer.Application;
using Xunit;

namespace MusicPlayer.Tests;

public class SearchTests
{
    [Fact]
    public async Task Late_page_never_replaces_a_newer_query()
    {
        using var search = new SearchCoordinator();
        var late = new TaskCompletionSource<SearchPage>();
        var old = search.RunAsync(ct => late.Task, default);
        var page = new SearchPage([new("BV1", "新结果")], 1);
        Assert.Same(page, await search.RunAsync(ct => Task.FromResult(page), default));
        late.SetResult(new SearchPage([], 0));
        Assert.Null(await old);
    }

    [Fact]
    public async Task Switching_account_discards_a_late_response()
    {
        using var search = new SearchCoordinator();
        var late = new TaskCompletionSource<SearchPage>();
        var old = search.RunAsync(ct => late.Task, default);
        search.Cancel();
        late.SetResult(new SearchPage([], 0));
        Assert.Null(await old);
    }
}
