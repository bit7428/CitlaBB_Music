namespace MusicPlayer.Domain;

public sealed record AudioSpec(string Codec, int Quality, long Bitrate);
public sealed record AudioSource(AudioSpec Spec, IReadOnlyList<Uri> Urls, bool OfflineAllowed, long Cid = 0);

public static class AudioSelector
{
    public static AudioSource? Best(IEnumerable<AudioSource> sources) =>
        sources.Where(source => source.Urls.Count > 0 && CodecRank(source.Spec.Codec) > 0)
            .OrderByDescending(source => CodecRank(source.Spec.Codec))
            .ThenByDescending(source => source.Spec.Bitrate)
            .ThenByDescending(source => source.Spec.Quality)
            .FirstOrDefault();

    public static int CodecRank(string codec)
    {
        if (codec.Equals("flac", StringComparison.OrdinalIgnoreCase)) return 2;
        if (codec.Equals("aac", StringComparison.OrdinalIgnoreCase) ||
            codec.StartsWith("mp4a.40.", StringComparison.OrdinalIgnoreCase)) return 1;
        return 0;
    }
}
