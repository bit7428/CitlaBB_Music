namespace MusicPlayer.Domain;

public sealed record TrackRef(string Bvid, int Part = 1)
{
    public string Bvid { get; } = !string.IsNullOrWhiteSpace(Bvid)
        ? Bvid : throw new ArgumentException("曲目标识为空。", nameof(Bvid));
    public int Part { get; } = Part > 0 ? Part : throw new ArgumentOutOfRangeException(nameof(Part));
}

public sealed record PlaylistItem(TrackRef Track, string Title);
public sealed record BilibiliAccount(long Uid, string Name, bool IsVip);

public sealed record HistoryEntry(long Id, PlaylistItem Item, DateTimeOffset StartedAt)
{
    public const int RetentionLimit = 1000;
}

public sealed class Playlist
{
    public static readonly Guid DefaultId = new("6db7bba8-306a-4394-a27b-6feb2b387eda");
    private readonly List<PlaylistItem> items = [];
    private readonly HashSet<TrackRef> tracks = [];

    public Guid Id { get; }
    public string Name { get; }
    public IReadOnlyList<PlaylistItem> Items { get; }

    public Playlist(Guid id, string name, IEnumerable<PlaylistItem>? items = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Id = id;
        Name = name.Trim();
        Items = this.items.AsReadOnly();
        if (items is not null)
            foreach (var item in items) Add(item);
    }

    public bool Add(PlaylistItem item)
    {
        if (!tracks.Add(item.Track)) return false;
        items.Add(item);
        return true;
    }

    public bool Remove(TrackRef track) => tracks.Remove(track) && items.RemoveAll(item => item.Track == track) != 0;

    public void EnsureDeletable()
    {
        if (Id == DefaultId) throw new InvalidOperationException("默认歌单必须保留。");
    }
}
