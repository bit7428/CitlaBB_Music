using MusicPlayer.Domain;

namespace MusicPlayer.Application;

public sealed record ListPage<T>(IReadOnlyList<T> Items, int Number, int Total)
{
    public const int Size = 50;
    public int Pages => PageCount(Total);
    public string Label => $"{Number} / {Pages} 页 · {Total} 条";
    public bool CanPrevious => Number > 1;
    public bool CanNext => Number < Pages;

    private static int PageCount(int total) => Math.Max(1, (int)Math.Ceiling((double)total / Size));
    public static int Clamp(int requested, int total) => Math.Clamp(requested, 1, PageCount(total));
}

public static class PlaylistPage
{
    public static ListPage<PlaylistItem> Read(IReadOnlyList<PlaylistItem> items, string query, int requested)
    {
        query = query.Trim();
        if (query.Length == 0) return Slice(items, items.Count, requested);

        var matching = items.Where(i => i.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || i.Track.Bvid.Contains(query, StringComparison.OrdinalIgnoreCase));
        return Slice(matching, matching.Count(), requested);
    }

    private static ListPage<PlaylistItem> Slice(IEnumerable<PlaylistItem> items, int total, int requested)
    {
        var page = ListPage<PlaylistItem>.Clamp(requested, total);
        return new(items.Skip((page - 1) * ListPage<PlaylistItem>.Size).Take(ListPage<PlaylistItem>.Size).ToArray(), page, total);
    }
}
