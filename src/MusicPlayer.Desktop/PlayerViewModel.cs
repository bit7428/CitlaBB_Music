using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using MusicPlayer.Application;
using MusicPlayer.Domain;

namespace MusicPlayer.Desktop;

public sealed class TrackRow(PlaylistItem item) : INotifyPropertyChanged
{
    public PlaylistItem Item { get; } = item;
    public string Title => Item.Title;
    public bool Cached { get; private set; }
    public bool CacheStatusKnown { get; private set; }
    public string CacheLabel { get; private set; } = "查询缓存中";
    public string CacheTone { get; private set; } = "wait";
    public bool IsCurrent { get; private set; }
    public int Number { get; private set; }
    public string Subtitle => IsCurrent ? "正在播放 · " + Item.Track.Bvid : Item.Track.Bvid;
    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetNumber(int number)
    {
        if (Number == number) return;
        Number = number;
        PropertyChanged?.Invoke(this, new(nameof(Number)));
    }

    public void SetCurrent(bool current)
    {
        if (IsCurrent == current) return;
        IsCurrent = current;
        PropertyChanged?.Invoke(this, new(nameof(IsCurrent)));
        PropertyChanged?.Invoke(this, new(nameof(Subtitle)));
    }

    public void Update(bool cached, CacheState? state)
    {
        var label = state switch
        {
            CacheState.Downloading => cached ? "已缓存 · 核对音质" : "缓存中",
            CacheState.DiskFull => "磁盘空间不足 · 已暂停",
            CacheState.Failed => cached ? "已缓存 · 更新失败" : "缓存失败 · 可重试",
            CacheState.NotAllowed => "来源仅允许在线播放",
            CacheState.Cleared => "已清除",
            _ => cached ? "已缓存" : "待缓存"
        };
        var tone = state switch
        {
            CacheState.Downloading => "live",
            CacheState.DiskFull or CacheState.Failed => "danger",
            CacheState.NotAllowed or CacheState.Cleared => "muted",
            _ => cached ? "ok" : "wait"
        };
        if (Cached != cached) { Cached = cached; PropertyChanged?.Invoke(this, new(nameof(Cached))); }
        if (CacheLabel != label) { CacheLabel = label; PropertyChanged?.Invoke(this, new(nameof(CacheLabel))); }
        if (CacheTone != tone) { CacheTone = tone; PropertyChanged?.Invoke(this, new(nameof(CacheTone))); }
        SetCacheStatusKnown(true);
    }

    internal void SetCacheStatusKnown(bool known)
    {
        if (CacheStatusKnown == known) return;
        CacheStatusKnown = known;
        PropertyChanged?.Invoke(this, new(nameof(CacheStatusKnown)));
    }
}

public sealed class PlayerViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly IPlaylistRepository library;
    private readonly IAccountSessionStore accounts;
    private readonly IAudioCacheStore cache;
    private readonly IBilibiliGateway gateway;
    private readonly PlaybackController playback;
    private readonly IHistoryRepository history;
    private readonly ITrackImportSource favorites;
    private readonly LibraryImport importer;
    private readonly DispatcherTimer cacheTimer;
    private bool libraryVisible;
    private bool readingCache;
    private int cacheDirty;
    private int historyVersion;
    private int requestedHistoryPage = 1;
    public ListPage<HistoryEntry> HistoryPage { get; private set; } = new([], 1, 0);
    public ListPage<PlaylistItem> LibraryPage { get; private set; } = new([], 1, 0);
    public string LibraryQuery
    {
        get => libraryQuery;
        set
        {
            if (libraryQuery == value) return;
            libraryQuery = value;
            Notify();
            ShowLibraryPage(1);
        }
    }
    private string libraryQuery = "";
    private readonly SearchCoordinator searches = new();
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource accountScope = new();
    private readonly Dispatcher ui;
    private readonly IPlayerPreferences preferences;
    private readonly DispatcherTimer volumeTimer;
    private Task volumeWrite = Task.CompletedTask;
    private int volume = 100;
    private int libraryVersion, searchVersion, accountVersion;
    private readonly SelectionState librarySelection = new();
    private readonly SelectionState historySelection = new();
    private readonly SelectionState searchSelection = new();
    private readonly SelectCurrentPageCommand selectCurrentPage;
    private readonly SelectEntireListCommand selectEntireLibrary;
    private readonly SelectEntireListCommand selectEntireHistory;
    private readonly ClearSelectionCommand clearLibrarySelection;
    private readonly ClearSelectionCommand clearHistorySelection;
    private readonly BatchAddTracksToPlaylistCommand batchAddCommand;
    private readonly BatchRemoveTracksCommand batchRemoveCommand;
    private readonly BatchPlayTracksCommand batchPlayCommand;
    private PlaybackMode playbackMode = PlaybackMode.Forward;

    public PlayerViewModel(IPlaylistRepository library, IAccountSessionStore accounts,
        IAudioCacheStore cache, IBilibiliGateway gateway, PlaybackController playback, Dispatcher ui,
        IPlayerPreferences preferences, IHistoryRepository history, ITrackImportSource favorites)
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
        this.history = history;
        this.favorites = favorites;
        importer = new(library);
        selectCurrentPage = new(librarySelection);
        selectEntireLibrary = new(librarySelection);
        selectEntireHistory = new(historySelection);
        clearLibrarySelection = new(librarySelection);
        clearHistorySelection = new(historySelection);
        batchAddCommand = new(library);
        batchRemoveCommand = new(library, history);
        batchPlayCommand = new(playback);
        cacheTimer = new DispatcherTimer(DispatcherPriority.Background, ui) { Interval = TimeSpan.FromMilliseconds(250) };
        cacheTimer.Tick += ReadCacheState;
        playback.Downloads.Changed += CacheChanged;
        playback.HistoryChanged += OnHistoryChanged;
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
    public string PauseLabel { get; private set; } = "继续";
    public bool HasTrack { get; private set; }
    public bool CanSkip { get; private set; }
    public PlaybackMode PlaybackMode => playbackMode;
    public SelectionState LibrarySelection => librarySelection;
    public SelectionState HistorySelection => historySelection;
    public SelectionState SearchSelection => searchSelection;
    public PlaybackStatus Playback { get; private set; } = new(null, false, false, "");
    public bool CachePaused => playback.Downloads.WritesPaused;
    public void ResumeDownloads()
    {
        playback.Downloads.RetryFailed();
        Notify(nameof(CachePaused));
    }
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
        await RefreshHistoryAsync();
    }

    private void OnHistoryChanged() => ui.BeginInvoke(async () =>
    {
        if (!libraryVisible || lifetime.IsCancellationRequested) return;
        try { await RefreshHistoryAsync(); }
        catch (OperationCanceledException) { }
        catch { Report("读取播放历史失败。"); }
    });

    private async Task RefreshHistoryAsync()
    {
        var version = ++historyVersion;
        var page = await history.ReadHistoryPageAsync(requestedHistoryPage, Closing);
        if (version != historyVersion) return;
        requestedHistoryPage = page.Number;
        new SelectCurrentPageCommand(historySelection).State.SetContext("history", page.Number, page.Total);
        if (historySelection.ListSelection.Count > 0)
        {
            var all = await history.HistoryAsync(Closing);
            historySelection.ReconcileList(all.Select(entry => HistoryKey(entry.Id)));
        }
        if (page.Number == HistoryPage.Number && page.Total == HistoryPage.Total && page.Items.SequenceEqual(HistoryPage.Items)) return;
        HistoryPage = page;
        Notify(nameof(HistoryPage));
    }

    public Task MoveHistoryPageAsync(int delta)
    {
        requestedHistoryPage = ListPage<HistoryEntry>.Clamp(requestedHistoryPage + delta, HistoryPage.Total);
        return RefreshHistoryAsync();
    }

    internal void SetLibraryVisible(bool visible)
    {
        libraryVisible = visible;
        if (!visible)
        {
            cacheTimer.Stop();
            historyVersion++;
            if (Session is not null)
                foreach (var row in Rows) row.SetCacheStatusKnown(false);
            return;
        }

        StartCacheRefresh();
        OnHistoryChanged();
    }

    private void StartCacheRefresh()
    {
        if (libraryVisible && !lifetime.IsCancellationRequested) cacheTimer.Start();
    }

    private void CacheChanged()
    {
        if (Interlocked.Exchange(ref cacheDirty, 1) == 0)
            ui.BeginInvoke(StartCacheRefresh);
    }

    private async void ReadCacheState(object? sender, EventArgs e)
    {
        if (readingCache) return;
        cacheTimer.Stop();
        Interlocked.Exchange(ref cacheDirty, 0);
        var session = Session;
        var rows = Rows;
        Notify(nameof(CachePaused));
        if (!libraryVisible || session is null || rows.Count == 0 || lifetime.IsCancellationRequested) return;
        var ct = accountScope.Token;
        readingCache = true;
        try
        {
            var tracks = await cache.CachedTracksAsync(session.Account.Uid, rows.Select(row => row.Item.Track).ToArray(), ct);
            if (!libraryVisible || Rows != rows || ct.IsCancellationRequested) return;
            foreach (var row in rows) row.Update(tracks.Contains(row.Item.Track), playback.Downloads.StateOf(row.Item.Track));
        }
        catch (OperationCanceledException) { }
        catch { if (libraryVisible && Rows == rows && !ct.IsCancellationRequested) Report("读取缓存状态失败。"); }
        finally { readingCache = false; }
    }

    private void CancelAccountWork()
    {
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
        if (version != libraryVersion || Session != session) return;
        var id = select ?? Current?.Id ?? Playlist.DefaultId;
        foreach (var old in Playlists)
            playback.UpdatePlaylist(old.Id, lists.FirstOrDefault(p => p.Id == old.Id));
        Playlists = lists;
        playback.Downloads.SyncMembers(lists.SelectMany(p => p.Items).Select(i => i.Track));
        Notify(nameof(Playlists));
        SelectPlaylist(lists.FirstOrDefault(p => p.Id == id) ?? lists.FirstOrDefault());
    }

    public void SelectPlaylist(Playlist? playlist)
    {
        bool changed = Current?.Id != playlist?.Id;
        Current = playlist;
        if (changed && libraryQuery.Length > 0)
        {
            libraryQuery = "";
            Notify(nameof(LibraryQuery));
        }
        ShowLibraryPage(changed ? 1 : LibraryPage.Number);
        librarySelection.ReconcileList((Current?.Items ?? []).Select(TrackKey));
        Notify(nameof(Current));
        Notify(nameof(CanDelete));
    }

    public void ShowLibraryPage(int page)
    {
        LibraryPage = PlaylistPage.Read(Current?.Items ?? [], libraryQuery, page);
        librarySelection.SetContext(LibraryContextKey, LibraryPage.Number, LibraryPage.Total);
        Rows = LibraryPage.Items.Select(t => new TrackRow(t)).ToArray();
        for (int index = 0; index < Rows.Count; index++)
            Rows[index].SetNumber((LibraryPage.Number - 1) * ListPage<PlaylistItem>.Size + index + 1);
        var currentTrack = Playback.Item?.Track;
        foreach (var row in Rows)
        {
            if (Session is null) row.Update(false, null);
            row.SetCurrent(currentTrack is not null && row.Item.Track == currentTrack);
        }
        Notify(nameof(LibraryPage));
        Notify(nameof(Rows));
        StartCacheRefresh();
    }

    private void ApplyCurrent()
    {
        var currentTrack = Playback.Item?.Track;
        foreach (var row in Rows)
            row.SetCurrent(currentTrack is not null && row.Item.Track == currentTrack);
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
        searchSelection.SetContext($"search:{LastQuery}", page, pages * 20);
        Notify(nameof(Hits)); Notify(nameof(PageLabel));
        Notify(nameof(CanPreviousPage)); Notify(nameof(CanNextPage));
    }

    public Task PreviewAsync(SearchHit hit) => ReplayAsync(new(new(hit.Bvid), hit.Title));

    public Task ReplayAsync(PlaylistItem item)
    {
        RequireAccount();
        return playback.PreviewAsync(item);
    }

    public async Task AddAsync(SearchHit hit, Guid id)
    {
        RequireAccount();
        await BatchAddAsync(id, [new(new(hit.Bvid), hit.Title)]);
    }

    public async Task BatchAddAsync(Guid target, IReadOnlyList<PlaylistItem> items)
    {
        var result = await library.AddRangeAsync(target, null, items, Closing);
        await RefreshAsync();
        Report($"新增 {result.Added} 首，已加入 {result.Duplicates} 首。");
    }

    public async Task BatchRemoveAsync(Guid playlist, IReadOnlyList<TrackRef> items)
    {
        await library.RemoveRangeAsync(playlist, items, Closing);
        await RefreshAsync();
    }

    public async Task RemoveHistoryAsync(IReadOnlyList<long> ids)
    {
        await history.DeleteHistoryAsync(ids, Closing);
        await RefreshHistoryAsync();
    }

    public async Task<IReadOnlyList<ImportFolder>> FoldersAsync()
    {
        var token = accountScope.Token;
        var folders = await favorites.FoldersAsync(RequireAccount(), token);
        token.ThrowIfCancellationRequested();
        return folders;
    }

    public async Task ImportAsync(ImportFolder folder, Guid? target, string? newName)
    {
        var token = accountScope.Token;
        Report("正在读取收藏夹…");
        var result = await importer.ImportAsync(favorites, RequireAccount(), folder, target, newName, token);
        token.ThrowIfCancellationRequested();
        await RefreshAsync(result.PlaylistId);
        Report($"导入完成 · 新增 {result.Added} 首，重复 {result.Duplicates} 首，不可用 {result.Unavailable} 条。");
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
        var ct = accountScope.Token;
        var track = row.Item.Track;
        Report("正在缓存 · " + row.Title);
        playback.Downloads.Retry(track);
        var source = await playback.Downloads.PrepareAsync(account, track, ct);
        if (!source.OfflineAllowed) throw new GatewayException(FailureKind.Denied, "来源仅允许在线播放。");
        var tracks = await cache.CachedTracksAsync(account.Account.Uid, [track], ct);
        ct.ThrowIfCancellationRequested();
        StartCacheRefresh();
        Report(tracks.Contains(track) ? "缓存已完成。" : "磁盘空间不足，缓存已暂停。");
    }

    public async Task ClearAsync(TrackRow row)
    {
        var account = RequireAccount();
        var ct = accountScope.Token;
        playback.Downloads.Suppress(row.Item.Track);
        await cache.ClearAsync(account.Account.Uid, row.Item.Track, ct);
        ct.ThrowIfCancellationRequested();
        StartCacheRefresh();
        Report("已清除缓存。");
    }

    public Task PlayAsync(TrackRow row)
    {
        RequireAccount();
        return Current is null ? Task.CompletedTask : playback.PlayAsync(Current, row.Item.Track);
    }

    public Task NextAsync() => playback.NextAsync();
    public Task PreviousAsync() => playback.PreviousAsync();
    public Task SetPausedAsync(bool paused) => playback.SetPausedAsync(paused);
    public void Pause() => playback.PauseOrResume();
    public void Mode(PlaybackMode mode)
    {
        playbackMode = mode;
        playback.ChangeMode(mode);
        Notify(nameof(PlaybackMode));
    }

    public void SelectCurrentLibraryPage() => selectCurrentPage.Execute(
        LibraryPage.Items.Select(TrackKey), LibraryPage.Number, LibraryPage.Total, LibraryContextKey);

    public void CaptureLibraryPageSelection(IEnumerable<PlaylistItem> items)
    {
        librarySelection.SetContext(LibraryContextKey, LibraryPage.Number, LibraryPage.Total);
        librarySelection.SetPage(items.Select(TrackKey));
    }

    public void CaptureHistoryPageSelection(IEnumerable<HistoryEntry> items)
    {
        historySelection.SetContext("history", HistoryPage.Number, HistoryPage.Total);
        historySelection.SetPage(items.Select(entry => HistoryKey(entry.Id)));
    }

    public void CaptureSearchPageSelection(IEnumerable<SearchHit> items)
    {
        searchSelection.SetContext($"search:{LastQuery}", Page, Hits.Count);
        searchSelection.SetPage(items.Select(hit => $"track:{hit.Bvid}:1"));
    }

    public void SelectCurrentHistoryPage() => new SelectCurrentPageCommand(historySelection).Execute(
        HistoryPage.Items.Select(entry => HistoryKey(entry.Id)), HistoryPage.Number, HistoryPage.Total, "history");

    public Task<bool> SelectEntireLibraryAsync() => selectEntireLibrary.ExecuteAsync(
        _ => Task.FromResult<IReadOnlyCollection<string>>((Current?.Items ?? []).Select(TrackKey).ToArray()),
        LibraryContextKey, LibraryPage.Number, LibraryPage.Total, Closing);

    public Task<bool> SelectEntireHistoryAsync() => selectEntireHistory.ExecuteAsync(
        async ct => (await history.HistoryAsync(ct)).Select(entry => HistoryKey(entry.Id)).ToArray(),
        "history", HistoryPage.Number, HistoryPage.Total, Closing);

    public void ClearLibrarySelection() => clearLibrarySelection.Execute();
    public void ClearHistorySelection() => clearHistorySelection.Execute();
    public void ClearSearchSelection() => searchSelection.Clear();

    public async Task BatchAddSelectedAsync(Guid target, SelectionScope scope = SelectionScope.List)
    {
        var keys = scope == SelectionScope.List ? librarySelection.ListSelection : librarySelection.PageSelection;
        var items = (Current?.Items ?? []).Where(item => keys.Contains(TrackKey(item))).ToArray();
        var result = await batchAddCommand.ExecuteAsync(target, items, Closing);
        await RefreshAsync();
        Report($"新增 {result.Added} 首，已加入 {result.Duplicates} 首。");
    }

    public async Task BatchAddSearchSelectedAsync(Guid target)
    {
        var keys = searchSelection.PageSelection;
        var items = Hits.Where(hit => keys.Contains($"track:{hit.Bvid}:1"))
            .Select(hit => new PlaylistItem(new(hit.Bvid), hit.Title)).ToArray();
        var result = await batchAddCommand.ExecuteAsync(target, items, Closing);
        await RefreshAsync();
        Report($"新增 {result.Added} 首，已加入 {result.Duplicates} 首。");
    }

    public async Task BatchAddHistorySelectedAsync(Guid target, SelectionScope scope = SelectionScope.Page)
    {
        IReadOnlyList<HistoryEntry> source = scope == SelectionScope.List
            ? await history.HistoryAsync(Closing)
            : HistoryPage.Items;
        var keys = scope == SelectionScope.List ? historySelection.ListSelection : historySelection.PageSelection;
        var items = source.Where(entry => keys.Contains(HistoryKey(entry.Id))).Select(entry => entry.Item).ToArray();
        var result = await batchAddCommand.ExecuteAsync(target, items, Closing);
        await RefreshAsync();
        Report($"新增 {result.Added} 首，已加入 {result.Duplicates} 首。");
    }

    public async Task BatchRemoveSelectedAsync(SelectionScope scope = SelectionScope.List)
    {
        if (Current is not { } current) return;
        var keys = scope == SelectionScope.List ? librarySelection.ListSelection : librarySelection.PageSelection;
        var tracks = current.Items.Where(item => keys.Contains(TrackKey(item))).Select(item => item.Track).ToArray();
        await batchRemoveCommand.ExecutePlaylistAsync(current.Id, tracks, Closing);
        await RefreshAsync(current.Id);
        ClearLibrarySelection();
    }

    public async Task BatchDeleteHistoryAsync(SelectionScope scope = SelectionScope.List)
    {
        var keys = scope == SelectionScope.List ? historySelection.ListSelection : historySelection.PageSelection;
        var ids = keys.Select(key => key.StartsWith("history:", StringComparison.Ordinal)
                && long.TryParse(key["history:".Length..], out var id) ? id : -1)
            .Where(id => id >= 0).Distinct().ToArray();
        await batchRemoveCommand.ExecuteHistoryAsync(ids, Closing);
        await RefreshHistoryAsync();
        ClearHistorySelection();
    }

    public Task BatchPlaySelectedAsync(SelectionScope scope = SelectionScope.List)
    {
        if (Current is not { } current) return Task.CompletedTask;
        var keys = scope == SelectionScope.List ? librarySelection.ListSelection : librarySelection.PageSelection;
        return batchPlayCommand.ExecuteAsync(current, current.Items.Where(item => keys.Contains(TrackKey(item))), Closing);
    }

    public async Task BatchPlayHistorySelectedAsync(SelectionScope scope = SelectionScope.Page)
    {
        IReadOnlyList<HistoryEntry> source = scope == SelectionScope.List
            ? await history.HistoryAsync(Closing)
            : HistoryPage.Items;
        var keys = scope == SelectionScope.List ? historySelection.ListSelection : historySelection.PageSelection;
        var items = source.Where(entry => keys.Contains(HistoryKey(entry.Id))).Select(entry => entry.Item).ToArray();
        if (items.Length == 0) return;
        await batchPlayCommand.ExecuteAsync(new Playlist(Guid.NewGuid(), "播放历史", items), items, Closing);
    }

    private string LibraryContextKey => $"playlist:{Current?.Id}:query:{libraryQuery}";
    private static string TrackKey(PlaylistItem item) => $"track:{item.Track.Bvid}:{item.Track.Part}";
    private static string HistoryKey(long id) => $"history:{id}";

    private void OnPlayback(PlaybackStatus state) => ui.BeginInvoke(() =>
    {
        if (lifetime.IsCancellationRequested) return;
        Playback = state;
        CurrentTitle = state.Item?.Title ?? "尚未播放";
        PauseLabel = state.IsPaused ? "继续" : "暂停";
        HasTrack = state.Item is not null;
        CanSkip = HasTrack && !state.IsPreview;
        Notify(nameof(CurrentTitle)); Notify(nameof(PauseLabel)); Notify(nameof(HasTrack)); Notify(nameof(CanSkip));
        Notify(nameof(Playback));
        ApplyCurrent();
        Report(state.Message);
    });

    public void Dispose()
    {
        SaveVolume();
        volumeWrite.GetAwaiter().GetResult();
        lifetime.Cancel();
        accountScope.Cancel();
        cacheTimer.Stop();
        playback.Downloads.Changed -= CacheChanged;
        playback.HistoryChanged -= OnHistoryChanged;
        searches.Dispose();
        playback.Changed -= OnPlayback;
        accountScope.Dispose();
        lifetime.Dispose();
    }
}
