namespace MusicPlayer.Domain;

public enum PlaybackMode { Forward, Reverse, Shuffle, RepeatOne }

/// <summary>A round retains its original slots so removing the current member preserves its cursor.</summary>
public sealed class PlaybackSession
{
    private readonly Random random;
    private List<TrackRef> members;
    private HashSet<TrackRef> available;
    private List<TrackRef> round;
    private int cursor;
    private readonly List<TrackRef> history = [];
    private int historyIndex = -1;

    public TrackRef? Current { get; private set; }
    public PlaybackMode Mode { get; private set; }

    public PlaybackSession(IEnumerable<TrackRef> tracks, TrackRef? start, PlaybackMode mode, Random? random = null)
    {
        this.random = random ?? Random.Shared;
        members = tracks.Distinct().ToList();
        available = [..members];
        round = [..members];
        Current = start is not null && available.Contains(start) ? start : members.FirstOrDefault();
        Mode = mode;
        ResetRound();
    }

    public void UpdateMembers(IEnumerable<TrackRef> tracks)
    {
        members = tracks.Distinct().ToList();
        available = [..members];
        for (int i = history.Count - 1; i >= 0; i--)
        {
            if (available.Contains(history[i]) || i == historyIndex) continue;
            history.RemoveAt(i);
            if (i < historyIndex) historyIndex--;
        }
    }

    public void ChangeMode(PlaybackMode mode)
    {
        if (mode == Mode) return;
        Mode = mode;
        // Keep the removed current item's slot when changing direction before its end.
        if (Current is null || available.Contains(Current)) round = [..members];
        else if (mode != PlaybackMode.Shuffle)
        {
            int index = Math.Clamp(cursor, 0, members.Count);
            round = [..members];
            round.Insert(index, Current);
        }
        ResetRound();
    }

    private void ResetRound()
    {
        history.Clear();
        historyIndex = -1;
        if (Mode == PlaybackMode.Shuffle)
        {
            round = members.Where(track => track != Current).ToList();
            random.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(round));
            if (Current is not null)
            {
                round.Insert(0, Current);
                history.Add(Current);
                historyIndex = 0;
            }
        }
        cursor = Current is null ? -1 : round.IndexOf(Current);
    }

    public TrackRef? Next() => Move(forward: true);
    public TrackRef? Previous() => Move(forward: false);
    public TrackRef? NextAfterTrackEnd() =>
        Mode == PlaybackMode.RepeatOne && Current is { } current && available.Contains(current) ? current : Next();

    private TrackRef? Move(bool forward)
    {
        if (members.Count == 0) return Current = null;
        if (Mode == PlaybackMode.Shuffle)
        {
            int step = forward ? 1 : -1;
            for (int i = historyIndex + step; i >= 0 && i < history.Count; i += step)
            {
                if (!available.Contains(history[i])) continue;
                historyIndex = i;
                return Current = history[i];
            }
            if (!forward && Current is not null && available.Contains(Current)) return Current;
            var next = StepInRound(1);
            history.Add(next);
            historyIndex = history.Count - 1;
            return Current = next;
        }
        int direction = Mode == PlaybackMode.Reverse ? -1 : 1;
        return Current = StepInRound(forward ? direction : -direction);
    }

    private TrackRef StepInRound(int direction)
    {
        for (cursor += direction; cursor >= 0 && cursor < round.Count; cursor += direction)
            if (available.Contains(round[cursor])) return round[cursor];

        round = [..members];
        if (Mode == PlaybackMode.Shuffle)
        {
            random.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(round));
            if (round.Count > 1 && round[0] == Current)
            {
                int other = random.Next(1, round.Count);
                (round[0], round[other]) = (round[other], round[0]);
            }
        }
        cursor = direction > 0 ? 0 : round.Count - 1;
        return round[cursor];
    }
}
