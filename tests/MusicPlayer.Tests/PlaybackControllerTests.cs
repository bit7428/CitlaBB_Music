using System.Collections.Concurrent;
using MusicPlayer.Application;
using MusicPlayer.Domain;
using Xunit;

namespace MusicPlayer.Tests;

public class PlaybackControllerTests
{
    private static readonly PlaylistItem A = new(new("BVfirst", 1), "甲");
    private static readonly PlaylistItem B = new(new("BVnext", 2), "乙");
    private static readonly AudioSource Audio = new(new("aac", 1, 128000), [new("https://example.com/audio")], true);
    private static AccountSession Account(long uid) => new(new(uid, $"用户{uid}", false), "");

    [Fact]
    public async Task Explicit_media_play_and_pause_commands_are_idempotent()
    {
        var player = new Player();
        using var controller = new PlaybackController(new Gateway((_, _) => Task.FromResult<IReadOnlyList<AudioSource>>([Audio])),
            new Cache(), player, new History());
        controller.SetAccount(Account(42));
        await controller.PreviewAsync(A);
        await controller.SetPausedAsync(false);
        await controller.SetPausedAsync(true);
        await controller.SetPausedAsync(true);
        await controller.SetPausedAsync(false);
        await controller.SetPausedAsync(false);
        Assert.Equal(new[] { true, false }, player.Pauses);
    }

    [Fact]
    public async Task Late_resolution_cannot_replace_new_preview_and_preview_ends_once()
    {
        var blocked = new TaskCompletionSource<IReadOnlyList<AudioSource>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = new Gateway((_, track) =>
        {
            if (track != A.Track) return Task.FromResult<IReadOnlyList<AudioSource>>([Audio]);
            resolving.TrySetResult();
            return blocked.Task;
        });
        var player = new Player();
        using var controller = new PlaybackController(gateway, new Cache(), player, new History());
        controller.SetAccount(Account(42));
        var first = controller.PreviewAsync(A);
        await resolving.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await controller.PreviewAsync(B);
        blocked.SetResult([Audio]);
        await first;
        Assert.Single(player.Opened);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += state => { if (state.Item is null) ended.TrySetResult(); };
        player.End(false);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(player.Opened);
    }

    [Fact]
    public async Task Whole_unplayable_round_attempts_each_member_once()
    {
        var gateway = new Gateway((_, _) => throw new GatewayException(FailureKind.Unavailable, "视频不可用"));
        var player = new Player();
        using var controller = new PlaybackController(gateway, new Cache(), player, new History());
        controller.SetAccount(Account(1));
        await controller.PlayAsync(new(Guid.NewGuid(), "歌曲", [A, B]), B.Track);
        Assert.Equal(2, gateway.Calls.Count);
        Assert.Equal(2, gateway.Calls.Select(call => call.track).Distinct().Count());
        Assert.Empty(player.Opened);
    }

    [Fact]
    public async Task Repeat_one_reopens_completed_playlist_track_and_records_each_start()
    {
        var player = new Player();
        var history = new History();
        var gateway = new Gateway((_, track) => Task.FromResult<IReadOnlyList<AudioSource>>(
            [Audio with { Urls = [new($"https://example.com/{track.Bvid}")] }]));
        using var controller = new PlaybackController(gateway, new Cache(), player, history);
        controller.SetAccount(Account(1));
        controller.ChangeMode(PlaybackMode.RepeatOne);
        await controller.PlayAsync(new(Guid.NewGuid(), "歌曲", [A, B]), A.Track);
        player.End(false);
        await WaitUntil(() => history.Records.Count == 2);
        Assert.Equal(new[] { A, A }, history.Records.ToArray());
        Assert.Equal(2, player.Opened.Select(media => media.id).Distinct().Count());
        await controller.NextAsync();
        Assert.Equal(B, history.Records.Last());
        await controller.PreviousAsync();
        Assert.Equal(A, history.Records.Last());
    }

    [Fact]
    public async Task Repeat_one_skips_an_unavailable_track_and_preserves_one_shot_preview()
    {
        var player = new Player();
        var history = new History();
        var gateway = new Gateway((_, track) => track == A.Track
            ? throw new GatewayException(FailureKind.Unavailable, "视频不可用")
            : Task.FromResult<IReadOnlyList<AudioSource>>([Audio]));
        using var controller = new PlaybackController(gateway, new Cache(), player, history);
        controller.SetAccount(Account(1));
        controller.ChangeMode(PlaybackMode.RepeatOne);
        await controller.PlayAsync(new(Guid.NewGuid(), "歌曲", [A, B]), A.Track);
        Assert.Equal(B, Assert.Single(history.Records));
        await controller.PreviewAsync(B);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += state => { if (state.Item is null) stopped.TrySetResult(); };
        player.End(false);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, player.Opened.Count);
    }

    [Fact]
    public async Task Account_switch_preserves_active_media_and_uses_new_cache_namespace_on_next()
    {
        var gateway = new Gateway((_, _) => Task.FromResult<IReadOnlyList<AudioSource>>([Audio]));
        var cache = new Cache();
        var player = new Player();
        using var controller = new PlaybackController(gateway, cache, player, new History());
        controller.SetAccount(Account(1));
        await controller.PlayAsync(new(Guid.NewGuid(), "歌曲", [A, B]), A.Track);
        var stopCount = player.Stops;
        controller.SetAccount(Account(2));
        Assert.Equal(stopCount, player.Stops);
        await controller.NextAsync();
        Assert.Equal(2L, gateway.Calls.Last().uid);
        Assert.Equal(B.Track, gateway.Calls.Last().track);
        Assert.Equal((2L, (AudioSpec?)Audio.Spec), cache.Calls.Last());
    }

    [Fact]
    public async Task Authorized_local_track_opens_without_network_and_a_denied_miss_cannot_fall_back()
    {
        FailureKind failure = FailureKind.Network;
        var cache = new Cache { HasOffline = true };
        var player = new Player();
        using var controller = new PlaybackController(new Gateway((_, _) =>
            throw new GatewayException(failure, "不可用")), cache, player, new History());
        controller.SetAccount(Account(5));
        await controller.PreviewAsync(A);
        Assert.Equal("offline.m4s", player.Opened.Last().path);
        cache.HasOffline = false;
        failure = FailureKind.Denied;
        await controller.PreviewAsync(B);
        Assert.Equal(2, cache.Calls.Count);
        Assert.Equal(1, cache.Releases);
        Assert.Single(player.Opened);
    }

    [Fact]
    public async Task Address_failures_try_backups_and_refresh_exactly_once()
    {
        var source = Audio with { Urls = [new("https://example.com/primary"), new("https://example.com/backup")] };
        var gateway = new Gateway((_, _) => Task.FromResult<IReadOnlyList<AudioSource>>([source]));
        var player = new Player { OpeningFails = true };
        using var controller = new PlaybackController(gateway, new Cache(), player, new History());
        controller.SetAccount(Account(1));
        await controller.PreviewAsync(A);
        Assert.Equal(2, gateway.Calls.Count);
        Assert.Equal(4, player.Opened.Count);
        Assert.Equal("https://example.com/backup", player.Opened.Last().path);
    }

    [Fact]
    public async Task If_active_stream_fails_after_account_change_new_credentials_apply_to_retry()
    {
        var gateway = new Gateway((uid, _) => Task.FromResult<IReadOnlyList<AudioSource>>(
            [Audio with { Urls = [new($"https://example.com/{uid}"), new($"https://example.com/{uid}-backup")] }]));
        var player = new Player();
        using var controller = new PlaybackController(gateway, new Cache(), player, new History());
        controller.SetAccount(Account(1));
        await controller.PreviewAsync(A);
        controller.SetAccount(Account(2));
        var playing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += state => { if (state.Message == "正在播放") playing.TrySetResult(); };
        player.End(true);
        await playing.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("https://example.com/2", player.Opened.Last().path);
    }

    [Fact]
    public async Task Deleted_playing_playlist_finishes_its_current_track_and_stops()
    {
        var gateway = new Gateway((_, _) => Task.FromResult<IReadOnlyList<AudioSource>>([Audio]));
        var player = new Player();
        using var controller = new PlaybackController(gateway, new Cache(), player, new History());
        var playlist = new Playlist(Guid.NewGuid(), "稍后删除", [A, B]);
        controller.SetAccount(Account(1));
        await controller.PlayAsync(playlist, A.Track);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += state => { if (state.Item is null) ended.TrySetResult(); };
        controller.UpdatePlaylist(playlist.Id, null);
        Assert.Equal(0, player.Stops);
        player.End(false);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single(player.Opened);
    }

    [Fact]
    public async Task Revoked_download_permission_retires_offline_copy_and_streams_online()
    {
        var streamOnly = Audio with { OfflineAllowed = false };
        var cache = new Cache();
        var player = new Player();
        using var controller = new PlaybackController(
            new Gateway((_, _) => Task.FromResult<IReadOnlyList<AudioSource>>([streamOnly])), cache, player, new History());
        controller.SetAccount(Account(1));
        await controller.PreviewAsync(A);
        Assert.Equal(A.Track, Assert.Single(cache.Cleared));
        Assert.Single(cache.Calls);
        Assert.Equal(Audio.Urls[0].AbsoluteUri, Assert.Single(player.Opened).path);
    }

    [Fact]
    public async Task Timeline_and_seek_only_apply_to_the_active_medium()
    {
        var player = new Player();
        using var controller = new PlaybackController(
            new Gateway((_, _) => Task.FromResult<IReadOnlyList<AudioSource>>([Audio])), new Cache(), player, new History());
        controller.SetAccount(Account(1));
        Assert.Equal(default(PlaybackTimeline), controller.ReadTimeline());
        await controller.PreviewAsync(A);
        long first = player.Opened.Last().id;
        player.Timeline = new(first, 500, 1200, true);
        Assert.Equal(player.Timeline, controller.ReadTimeline());
        controller.Seek(first, -1);
        controller.Seek(first, 1300);
        Assert.Equal(new[] { (first, 0L), (first, 1200L) }, player.Seeks.ToArray());
        await controller.PreviewAsync(B);
        Assert.Equal(default(PlaybackTimeline), controller.ReadTimeline());
        controller.Seek(first, 200);
        Assert.Equal(2, player.Seeks.Count);
        long second = player.Opened.Last().id;
        player.Timeline = new(second, 600, 1100, false);
        controller.Seek(second, 25);
        Assert.False(controller.ReadTimeline().CanSeek);
        player.Timeline = new(second, -1, -1, true);
        Assert.Equal(new PlaybackTimeline(second, 0, 0, false), controller.ReadTimeline());
        controller.Seek(second, 1);
        Assert.Equal(2, player.Seeks.Count);
    }

    [Fact]
    public async Task Application_volume_is_bounded_and_reapplied_to_each_medium()
    {
        var player = new Player();
        using var controller = new PlaybackController(
            new Gateway((_, _) => Task.FromResult<IReadOnlyList<AudioSource>>([Audio])), new Cache(), player, new History());
        controller.SetAccount(Account(1));
        await controller.PreviewAsync(A);
        Assert.Equal(100, player.Volume);
        controller.SetVolume(-1);
        Assert.Equal(0, player.Volume);
        controller.SetVolume(101);
        Assert.Equal(100, player.Volume);
        controller.SetVolume(22);
        await controller.PreviewAsync(B);
        Assert.Equal(22, player.Volume);
    }

    [Fact]
    public async Task One_history_event_per_confirmed_start_despite_pause_seek_and_backup_retry()
    {
        var history = new History();
        var player = new Player();
        var source = Audio with { OfflineAllowed = false, Urls = [new("https://example.com/a"), new("https://example.com/b")] };
        var gateway = new Gateway((_, _) => Task.FromResult<IReadOnlyList<AudioSource>>([source]));
        using var controller = new PlaybackController(gateway, new Cache(), player, history);
        controller.SetAccount(Account(1));
        await controller.PreviewAsync(A);
        controller.PauseOrResume();
        controller.Seek(player.Opened.Last().id, 200);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Changed += status => { if (player.Opened.Count == 2 && status.Message == "正在播放") retry.TrySetResult(); };
        player.End(true);
        await retry.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await controller.PreviewAsync(A);
        Assert.Equal(new[] { A, A }, history.Records);
        player.OpeningFails = true;
        await controller.PreviewAsync(B);
        Assert.Equal(2, history.Records.Count);
    }

    [Fact]
    public async Task Full_disk_pauses_background_writes_and_foreground_can_stream_until_retry()
    {
        var cache = new Cache { Full = true };
        var gateway = new Gateway((_, _) => Task.FromResult<IReadOnlyList<AudioSource>>([Audio]));
        using var downloads = new AudioCacheQueue(gateway, cache);
        var owner = Account(1);
        downloads.SetAccount(owner);
        downloads.SyncMembers([A.Track, B.Track]);
        await WaitUntil(() => downloads.StateOf(A.Track) == CacheState.DiskFull);
        Assert.Equal(Audio, await downloads.PrepareAsync(owner, B.Track, default));
        Assert.Single(cache.Writes);
        await WaitUntil(() => downloads.StateOf(B.Track) == CacheState.DiskFull);
        cache.Full = false;
        downloads.RetryFailed();
        await WaitUntil(() => downloads.StateOf(B.Track) == CacheState.Complete);
        Assert.Equal(3, cache.Writes.Count);

        using var preview = new AudioCacheQueue(gateway, new Cache { Full = true });
        preview.SetAccount(owner);
        Assert.Equal(Audio, await preview.PrepareAsync(owner, A.Track, default));
    }

    [Fact]
    public async Task Foreground_promotes_the_pending_song_and_shares_its_download()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyList<AudioSource>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = new TrackRef("BVthird");
        var gateway = new Gateway((_, track) =>
        {
            if (track != A.Track) return Task.FromResult<IReadOnlyList<AudioSource>>([Audio]);
            start.SetResult();
            return release.Task;
        });
        var cache = new Cache();
        using var downloads = new AudioCacheQueue(gateway, cache);
        var owner = Account(1);
        downloads.SetAccount(owner);
        downloads.SyncMembers([A.Track, B.Track, other]);
        await start.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var first = downloads.PrepareAsync(owner, other, default);
        var second = downloads.PrepareAsync(owner, other, default);
        release.SetResult([Audio]);
        await Task.WhenAll(first, second);
        await WaitUntil(() => downloads.StateOf(B.Track) == CacheState.Complete);
        Assert.Equal(new[] { A.Track, other, B.Track }, gateway.Calls.Select(c => c.track));
        Assert.Equal(3, cache.Writes.Count);
    }

    [Fact]
    public async Task Background_saves_the_best_offline_variant_when_higher_quality_is_stream_only()
    {
        var high = new AudioSource(new("flac", 30251, 950000), Audio.Urls, false);
        var gateway = new Gateway((_, _) => Task.FromResult<IReadOnlyList<AudioSource>>([high, Audio]));
        var cache = new Cache();
        using var downloads = new AudioCacheQueue(gateway, cache);
        downloads.SetAccount(Account(1));
        downloads.SyncMembers([A.Track]);
        await WaitUntil(() => downloads.StateOf(A.Track) is CacheState.Complete or CacheState.NotAllowed);
        Assert.Equal(Audio, Assert.Single(cache.Writes));
        Assert.Equal(CacheState.Complete, downloads.StateOf(A.Track));
    }

    [Fact]
    public async Task Offline_playlist_skips_an_uncached_member_and_plays_the_next_local_one()
    {
        var cache = new Cache { LocalTrack = B.Track };
        var player = new Player();
        var gateway = new Gateway((_, _) => throw new GatewayException(FailureKind.Network, "断网"));
        using var controller = new PlaybackController(gateway, cache, player, new History());
        controller.SetAccount(Account(1));
        await controller.PlayAsync(new(Guid.NewGuid(), "离线歌单", [A, B]), A.Track);
        Assert.Equal("offline.m4s", Assert.Single(player.Opened).path);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private sealed class History : IHistoryRepository
    {
        public ConcurrentQueue<PlaylistItem> Records { get; } = new();
        public Task RecordAsync(PlaylistItem item, DateTimeOffset startedAt, CancellationToken ct) { Records.Enqueue(item); return Task.CompletedTask; }
        public Task<IReadOnlyList<HistoryEntry>> HistoryAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteHistoryAsync(IReadOnlyList<long> ids, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Player : IAudioPlayer
    {
        public ConcurrentQueue<(long id, string path)> Opened { get; } = new();
        public int Stops;
        public bool OpeningFails;
        public PlaybackTimeline Timeline;
        public ConcurrentQueue<(long, long)> Seeks { get; } = new();
        public int Volume = -1;
        public PlaybackTimeline ReadTimeline() => Timeline;
        public void Seek(long mediaId, long positionMs) => Seeks.Enqueue((mediaId, positionMs));
        public void SetVolume(int volume) => Volume = volume;
        public event Action<long, bool>? Finished;
        public Task OpenAsync(long requestId, string location, CancellationToken ct)
        {
            Opened.Enqueue((requestId, location));
            Volume = -1;
            if (OpeningFails) throw new IOException("测试地址过期");
            return Task.CompletedTask;
        }
        public ConcurrentQueue<bool> Pauses { get; } = new();
        public void Pause(bool paused) => Pauses.Enqueue(paused);
        public void Stop() => Interlocked.Increment(ref Stops);
        public void End(bool error) => Finished?.Invoke(Opened.Last().id, error);
    }

    private sealed class Cache : IAudioCacheStore
    {
        public ConcurrentQueue<TrackRef> Cleared { get; } = new();
        public ConcurrentQueue<(long, AudioSpec?)> Calls { get; } = new();
        public bool HasOffline;
        public TrackRef? LocalTrack;
        public bool Full;
        public ConcurrentQueue<AudioSource> Writes { get; } = new();
        public int Releases;
        public Task<CacheLease?> OpenAsync(long uid, TrackRef track, AudioSpec? spec, CancellationToken ct)
        {
            Calls.Enqueue((uid, spec));
            return Task.FromResult((HasOffline || LocalTrack == track) && spec is null
                ? new CacheLease("offline.m4s", () => Interlocked.Increment(ref Releases)) : null);
        }
        public Task SaveAsync(long uid, TrackRef track, AudioSource source, Func<Stream, CancellationToken, Task> download, CancellationToken ct)
        {
            Writes.Enqueue(source);
            if (Full) throw new CacheDiskFullException(new IOException());
            return Task.CompletedTask;
        }
        public Task ReconcileAsync(long uid, TrackRef track, IReadOnlyList<AudioSource> sources, CancellationToken ct) => Task.CompletedTask;
        public Task ClearAsync(long uid, TrackRef track, CancellationToken ct)
        {
            Cleared.Enqueue(track);
            HasOffline = false;
            return Task.CompletedTask;
        }
    }

    private sealed class Gateway(Func<long, TrackRef, Task<IReadOnlyList<AudioSource>>> resolve) : IBilibiliGateway
    {
        public ConcurrentQueue<(long uid, TrackRef track)> Calls { get; } = new();
        public Task<IReadOnlyList<AudioSource>> ResolveAsync(AccountSession account, TrackRef track, CancellationToken ct)
        {
            Calls.Enqueue((account.Account.Uid, track));
            return resolve(account.Account.Uid, track);
        }
        public Task<QrCode> CreateQrAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<QrResult> PollAsync(QrCode qr, CancellationToken ct) => throw new NotSupportedException();
        public Task<SearchPage> SearchAsync(AccountSession account, string query, int page, CancellationToken ct) => throw new NotSupportedException();
        public Task<PlaylistItem> DetailAsync(AccountSession account, SearchHit hit, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(Uri url, Stream destination, CancellationToken ct) => throw new NotSupportedException();
    }
}
