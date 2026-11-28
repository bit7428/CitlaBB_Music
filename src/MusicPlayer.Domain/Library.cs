namespace MusicPlayer.Domain;

public sealed record TrackRef(string Bvid, long Cid)
{
    public string Bvid { get; } = !string.IsNullOrWhiteSpace(Bvid)
        ? Bvid : throw new ArgumentException("曲目标识为空。", nameof(Bvid));
    public long Cid { get; } = Cid > 0 ? Cid : throw new ArgumentOutOfRangeException(nameof(Cid));
}

public sealed record PlaylistItem(TrackRef Track, string Title);
public sealed record BilibiliAccount(long Uid, string Name, bool IsVip);

public sealed class Playlist
{
    public static readonly Guid DefaultId = new("6db7bba8-306a-4394-a27b-6feb2b387eda");
    private readonly List<PlaylistItem> items = [];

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
            this.items.AddRange(items.DistinctBy(item => item.Track));
    }

    public bool Add(PlaylistItem item)
    {
        if (items.Exists(existing => existing.Track == item.Track)) return false;
        items.Add(item);
        return true;
    }

    public bool Remove(TrackRef track) => items.RemoveAll(item => item.Track == track) != 0;

    public void EnsureDeletable()
    {
        if (Id == DefaultId) throw new InvalidOperationException("默认歌单必须保留。");
    }
}
