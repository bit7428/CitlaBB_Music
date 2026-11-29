namespace MusicPlayer.Application;

public sealed class PlaybackScrubber
{
    private long mediaId;
    private long? draggedMedia;
    public long PositionMs { get; private set; }
    public long DurationMs { get; private set; }
    public bool CanSeek { get; private set; }

    public void Update(PlaybackTimeline timeline)
    {
        mediaId = timeline.MediaId;
        DurationMs = Math.Max(0, timeline.DurationMs);
        CanSeek = timeline.CanSeek && DurationMs > 0;
        if (draggedMedia == mediaId && CanSeek) return;
        draggedMedia = null;
        PositionMs = Math.Max(0, timeline.PositionMs);
    }

    public void BeginDrag()
    {
        if (CanSeek) draggedMedia = mediaId;
    }

    public void Preview(long ms)
    {
        if (draggedMedia.HasValue) PositionMs = Math.Clamp(ms, 0, DurationMs);
    }

    public (long MediaId, long PositionMs)? FinishDrag()
    {
        var previous = draggedMedia;
        draggedMedia = null;
        return previous == mediaId && CanSeek ? (mediaId, PositionMs) : null;
    }

    public static string FormatTime(long milliseconds)
    {
        var seconds = Math.Max(0, milliseconds) / 1000;
        return seconds >= 3600
            ? $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}"
            : $"{seconds / 60}:{seconds % 60:00}";
    }
}
