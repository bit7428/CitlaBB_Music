using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using MusicPlayer.Application;
using MusicPlayer.Domain;

namespace MusicPlayer.Desktop;

public sealed record TrackRow(PlaylistItem Item, bool Cached)
{
    public string Title => Item.Title;
    public string CacheLabel => Cached ? "已缓存" : "在线";
}

public sealed class PlayerViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly IPlaylistRepository library;
    private readonly IAccountSessionStore accounts;
    private readonly IAudioCacheStore cache;
    private readonly IBilibiliGateway gateway;
    private readonly PlaybackController playback;
    private readonly CacheDownload downloads;
    private readonly SearchCoordinator searches = new();
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource accountScope = new();
    private CancellationTokenSource? selection;
    private readonly Dispatcher ui;
    private readonly IPlayerPreferences preferences;
    private readonly DispatcherTimer volumeTimer;
    private Task volumeWrite = Task.CompletedTask;
    private int volume = 100;
    private int libraryVersion, searchVersion, accountVersion;

    public PlayerViewModel(IPlaylistRepository library, IAccountSessionStore accounts,
        IAudioCacheStore cache, IBilibiliGateway gateway, PlaybackController playback, Dispatcher ui,
        IPlayerPreferences preferences)
    {
        this.library = library;
        this.accounts = accounts;
        this.cache = cache;
        this.gateway = gateway;
        this.playback = playback;
        this.ui = ui;
        this.preferences = preferences;
        volumeTimer = new DispatcherTimer(DispatcherPriority.Background, ui)
            { Interval = TimeSpan.FromMilliseconds(350) };
        volumeTimer.Tick += (_, _) => SaveVolume();
        downloads = new(gateway, cache);
        playback.Changed += OnPlayback;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new(name));

    public IReadOnlyList<Playlist> Playlists { get; private set; } = [];
    public IReadOnlyList<BilibiliAccount> Accounts { get; private set; } = [];
    public AccountSession? Session { get; private set; }
    public BilibiliAccount? ActiveAccount => Session?.Account;
    public Playlist? Current { get; private set; }
    public bool CanDelete => Current is not null && Current.Id != Playlist.DefaultId;
    public IReadOnlyList<TrackRow> Rows { get; private set; } = [];
    public IReadOnlyList<SearchHit> Hits { get; private set; } = [];
    public int Page { get; private set; }
    public int Pages { get; private set; }
    public string PageLabel => Pages > 0 ? $"{Page} / {Pages}" : "—";
    public string LastQuery { get; private set; } = "";
    public bool CanPreviousPage => Page > 1;
    public bool CanNextPage => Page < Pages;
    public string Status { get; private set; } = "";
    public string CurrentTitle { get; private set; } = "尚未播放";
    public string PauseLabel { get; private set; } = "暂停";
    public bool HasTrack { get; private set; }
    public bool CanSkip { get; private set; }
    private IReadOnlySet<TrackRef> cached = new HashSet<TrackRef>();
    public CancellationToken Closing => lifetime.Token;

    public int Volume
    {
        get => volume;
        set
        {
            var next = Math.Clamp(value, 0, 100);
            if (next == volume) return;
            volume = next;
            playback.SetVolume(next);
            Notify();
            volumeTimer.Stop();
            volumeTimer.Start();
        }
    }

    public PlaybackTimeline ReadTimeline() => playback.ReadTimeline();
    public void Seek(long mediaId, long ms) => playback.Seek(mediaId, ms);

    private void SaveVolume()
    {
        if (!volumeTimer.IsEnabled) return;
        volumeTimer.Stop();
        volumeWrite = PersistVolumeAsync(volumeWrite, volume);
    }

    private async Task PersistVolumeAsync(Task previous, int level)
    {
        await previous.ConfigureAwait(false);
        try { await preferences.SetVolumeAsync(level, CancellationToken.None).ConfigureAwait(false); }
        catch { _ = ui.BeginInvoke(() => Report("音量已调整，本次设置未能保存。")); }
    }

    public void Report(string text) { Status = text; Notify(nameof(Status)); }

    public async Task InitializeAsync()
    {
        volume = await preferences.GetVolumeAsync(Closing);
        playback.SetVolume(volume);
        Notify(nameof(Volume));
        Accounts = await accounts.AccountsAsync(Closing);
        Notify(nameof(Accounts));
        try { ApplySession(await accounts.CurrentAsync(Closing)); }
        catch (GatewayException error) when (error.Kind == FailureKind.Expired)
        {
            ApplySession(null);
            Report(error.Message);
        }
        await RefreshAsync();
    }

    private void CancelAccountWork()
    {
        selection?.Cancel();
        accountScope.Cancel();
        accountScope.Dispose();
        accountScope = CancellationTokenSource.CreateLinkedTokenSource(Closing);
        searches.Cancel();
        searchVersion++;
    }

    private void ApplySession(AccountSession? next)
    {
        CancelAccountWork();
        Session = next;
        playback.SetAccount(next);
        Notify(nameof(ActiveAccount));
        cached = new HashSet<TrackRef>();
        SelectPlaylist(Current);
        LastQuery = "";
        SetResults([], 0, 0);
    }

    public async Task SwitchAsync(long uid)
    {
        if (ActiveAccount?.Uid == uid) return;
        var version = ++accountVersion;
        ApplySession(null);
        var next = await accounts.SelectAsync(uid, Closing);
        if (version != accountVersion) return;
        ApplySession(next);
        await RefreshAsync();
        Report($"当前账号 · {next.Account.Name}");
    }

    public async Task AcceptLoginAsync(AccountSession next)
    {
        ++accountVersion;
        await accounts.SaveAsync(next, Closing);
        Accounts = await accounts.AccountsAsync(Closing);
        Notify(nameof(Accounts));
        ApplySession(next);
        await RefreshAsync();
        Report($"已登录 · {next.Account.Name}");
    }

    public async Task RefreshAsync(Guid? select = null)
    {
        int version = ++libraryVersion;
        var session = Session;
        var lists = await library.ListAsync(Closing);
        var hits = session is null ? new HashSet<TrackRef>()
            : await cache.CachedTracksAsync(session.Account.Uid, Closing);
        if (version != libraryVersion || Session != session) return;
        var id = select ?? Current?.Id ?? Playlist.DefaultId;
        foreach (var old in Playlists)
            playback.UpdatePlaylist(old.Id, lists.FirstOrDefault(p => p.Id == old.Id));
        Playlists = lists;
        cached = hits;
        Notify(nameof(Playlists));
        SelectPlaylist(lists.FirstOrDefault(p => p.Id == id) ?? lists.FirstOrDefault());
    }

    public void SelectPlaylist(Playlist? playlist)
    {
        Current = playlist;
        Rows = playlist?.Items.Select(t => new TrackRow(t, cached.Contains(t.Track))).ToList() ?? [];
        Notify(nameof(Current));
        Notify(nameof(Rows));
        Notify(nameof(CanDelete));
    }

    private AccountSession RequireAccount() => Session ??
        throw new InvalidOperationException("请先扫码登录或选择已保存的账号。");

    public async Task SearchAsync(string text, int page)
    {
        var account = RequireAccount();
        text = text.Trim();
        if (text.Length == 0) throw new ArgumentException("请输入搜索关键词。");
        int version = ++searchVersion;
        LastQuery = text;
        SetResults([], 0, 0);
        Report("正在搜索…");
        var result = await searches.RunAsync(
            ct => gateway.SearchAsync(account, text, page, ct), accountScope.Token);
        if (version != searchVersion || result is null) return;
        SetResults(result.Hits, page, result.Pages);
        Report(result.Hits.Count == 0 ? "没有找到相关视频。" : $"本页 {result.Hits.Count} 条结果");
    }

    private void SetResults(IReadOnlyList<SearchHit> hits, int page, int pages)
    {
        Hits = hits;
        Page = page;
        Pages = pages;
        Notify(nameof(Hits)); Notify(nameof(PageLabel));
        Notify(nameof(CanPreviousPage)); Notify(nameof(CanNextPage));
    }

    public async Task PreviewAsync(SearchHit hit)
    {
        var session = RequireAccount();
        selection?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(accountScope.Token);
        selection = request;
        try
        {
            var track = await gateway.DetailAsync(session, hit, request.Token);
            request.Token.ThrowIfCancellationRequested();
            await playback.PreviewAsync(track);
        }
        finally { if (selection == request) selection = null; }
    }

    public async Task AddAsync(SearchHit hit, Guid id)
    {
        var token = accountScope.Token;
        var track = await gateway.DetailAsync(RequireAccount(), hit, token);
        token.ThrowIfCancellationRequested();
        bool added = await library.AddAsync(id, track, token);
        await RefreshAsync();
        Report(added ? "已加入歌单。" : "已加入。");
    }

    public async Task CreateAsync(string name) =>
        await RefreshAsync(await library.CreateAsync(name, Closing));

    public bool IsLastReference(TrackRef track) =>
        Playlists.Count(list => list.Items.Any(i => i.Track == track)) == 1;

    public async Task RemoveAsync(Playlist list, TrackRef track)
    {
        await library.RemoveAsync(list.Id, track, Closing);
        await RefreshAsync();
    }

    public async Task DeleteAsync(Playlist list)
    {
        list.EnsureDeletable();
        await library.DeleteAsync(list.Id, Closing);
        await RefreshAsync(Playlist.DefaultId);
    }

    public async Task CacheAsync(TrackRow row)
    {
        var account = RequireAccount();
        Report("正在缓存 · " + row.Title);
        await downloads.SaveAsync(account, row.Item.Track, accountScope.Token);
        await RefreshAsync();
        Report("缓存已完成。");
    }

    public async Task ClearAsync(TrackRow row)
    {
        await cache.ClearAsync(RequireAccount().Account.Uid, row.Item.Track, accountScope.Token);
        await RefreshAsync();
        Report("已清除缓存。");
    }

    public Task PlayAsync(TrackRow row)
    {
        RequireAccount();
        selection?.Cancel();
        return Current is null ? Task.CompletedTask : playback.PlayAsync(Current, row.Item.Track);
    }

    public Task NextAsync() { selection?.Cancel(); return playback.NextAsync(); }
    public Task PreviousAsync() { selection?.Cancel(); return playback.PreviousAsync(); }
    public void Pause() => playback.PauseOrResume();
    public void Mode(PlaybackMode mode) => playback.ChangeMode(mode);

    private void OnPlayback(PlaybackStatus state) => ui.BeginInvoke(() =>
    {
        if (lifetime.IsCancellationRequested) return;
        CurrentTitle = state.Item?.Title ?? "尚未播放";
        PauseLabel = state.IsPaused ? "继续" : "暂停";
        HasTrack = state.Item is not null;
        CanSkip = HasTrack && !state.IsPreview;
        Notify(nameof(CurrentTitle)); Notify(nameof(PauseLabel)); Notify(nameof(HasTrack)); Notify(nameof(CanSkip));
        Report(state.Message);
    });

    public void Dispose()
    {
        SaveVolume();
        volumeWrite.GetAwaiter().GetResult();
        lifetime.Cancel();
        accountScope.Cancel();
        searches.Dispose();
        playback.Changed -= OnPlayback;
        accountScope.Dispose();
        lifetime.Dispose();
    }
}
