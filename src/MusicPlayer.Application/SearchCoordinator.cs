namespace MusicPlayer.Application;

public sealed class SearchCoordinator : IDisposable
{
    private readonly object sync = new();
    private CancellationTokenSource? current;

    public async Task<SearchPage?> RunAsync(Func<CancellationToken, Task<SearchPage>> search, CancellationToken ct)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (sync)
        {
            current?.Cancel();
            current = request;
        }
        try
        {
            var page = await search(request.Token).ConfigureAwait(false);
            lock (sync) return current == request && !request.IsCancellationRequested ? page : null;
        }
        catch (Exception) when (request.IsCancellationRequested) { return null; }
        finally
        {
            lock (sync) if (current == request) current = null;
        }
    }

    public void Cancel()
    {
        lock (sync)
        {
            current?.Cancel();
            current = null;
        }
    }

    public void Dispose() => Cancel();
}
