using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MusicPlayer.Application;
using MusicPlayer.Domain;

namespace MusicPlayer.Infrastructure;

public sealed partial class BilibiliGateway : IBilibiliGateway, IDisposable
{
    private const string Api = "https://api.bilibili.com";
    private const string Passport = "https://passport.bilibili.com/x/passport-login/web/qrcode";
    public const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    public const string Referer = "https://www.bilibili.com/";
    private readonly HttpClient _client;
    private readonly TimeProvider _clock;

    public BilibiliGateway() : this(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }, TimeProvider.System)
    { }

    public BilibiliGateway(HttpMessageHandler handler, TimeProvider clock)
    {
        _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        _client.DefaultRequestHeaders.Referrer = new Uri(Referer);
        _clock = clock;
    }

    public async Task<QrCode> CreateQrAsync(CancellationToken ct)
    {
        var data = await ReadAsync(Passport + "/generate", null, ct).ConfigureAwait(false);
        var url = String(data, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !(uri.IdnHost == "bilibili.com" || uri.IdnHost.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase)) ||
            String(data, "qrcode_key") is not { Length: > 0 } key) throw Failure(FailureKind.Invalid);
        return new QrCode(key, url!);
    }

    public async Task<QrResult> PollAsync(QrCode qr, CancellationToken ct)
    {
        var cookies = new CookieContainer();
        var data = await ReadAsync(Passport + "/poll?qrcode_key=" + Uri.EscapeDataString(qr.Key), cookies, ct).ConfigureAwait(false);
        switch (Number(data, "code"))
        {
            case 86101: return new(QrState.Waiting);
            case 86090: return new(QrState.Scanned);
            case 86038: return new(QrState.Expired);
            case 0: break;
            default: throw Failure(FailureKind.Invalid);
        }
        var nav = await ReadAsync(Api + "/x/web-interface/nav", cookies, ct).ConfigureAwait(false);
        var account = VerifiedAccount(nav);
        var entries = cookies.GetCookies(new Uri(Api)).Cast<Cookie>().Select(cookie =>
            new SessionCookie(cookie.Name, cookie.Value, cookie.Domain, cookie.Path,
                cookie.Expires == DateTime.MinValue ? null : cookie.Expires.ToUniversalTime()));
        if (cookies.GetCookies(new Uri(Api))["SESSDATA"] == null) throw Failure(FailureKind.Expired);
        return new(QrState.Confirmed, new(account, JsonSerializer.Serialize(entries)));
    }

    public async Task<SearchPage> SearchAsync(AccountSession account, string query, int page, CancellationToken ct)
    {
        var jar = Restore(account);
        var parameters = new Dictionary<string, string> { ["search_type"] = "video", ["keyword"] = query.Trim(), ["page"] = page.ToString(CultureInfo.InvariantCulture) };
        var data = await SignedAsync("/x/web-interface/wbi/search/type", parameters, jar, account.Account.Uid, ct).ConfigureAwait(false);
        var hits = new List<SearchHit>();
        foreach (var entry in ArrayItems(data, "result"))
        {
            if (String(entry, "bvid") is not { Length: > 0 } bvid || string.IsNullOrWhiteSpace(bvid)) continue;
            var title = WebUtility.HtmlDecode(HighlightPattern().Replace(String(entry, "title") ?? bvid, ""));
            hits.Add(new(bvid, title));
        }
        return new(hits, (int)Math.Clamp(Number(data, "numPages") ?? 0, 0, int.MaxValue));
    }

    [GeneratedRegex(@"</?em\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HighlightPattern();

    public async Task<PlaylistItem> DetailAsync(AccountSession account, SearchHit hit, CancellationToken ct)
    {
        var view = await ViewAsync(Restore(account), hit.Bvid, ct).ConfigureAwait(false);
        var first = ArrayItems(view, "pages").FirstOrDefault();
        if (Number(first, "cid") is not > 0) throw Failure(FailureKind.Unavailable);
        return new(new(hit.Bvid), String(view, "title") ?? hit.Title);
    }

    private async Task<JsonElement> ViewAsync(CookieContainer jar, string bvid, CancellationToken ct)
    {
        var data = await ReadAsync(Api + "/x/web-interface/view?bvid=" + Uri.EscapeDataString(bvid), jar, ct).ConfigureAwait(false);
        if (Enabled(data, "is_upower_exclusive") || Enabled(Child(data, "rights"), "pay") ||
            Enabled(Child(data, "rights"), "ugc_pay") || !string.IsNullOrWhiteSpace(String(data, "redirect_url")))
            throw Failure(FailureKind.Denied);
        return data;
    }

    public async Task<IReadOnlyList<AudioSource>> ResolveAsync(AccountSession account, TrackRef track, CancellationToken ct)
    {
        var jar = Restore(account);
        var view = await ViewAsync(jar, track.Bvid, ct).ConfigureAwait(false);
        var part = ArrayItems(view, "pages").ElementAtOrDefault(track.Part - 1);
        if (Number(part, "cid") is not long cid || cid <= 0) throw Failure(FailureKind.Unavailable);
        bool offline = Enabled(Child(view, "rights"), "download");
        var parameters = new Dictionary<string, string>
        {
            ["bvid"] = track.Bvid,
            ["cid"] = cid.ToString(CultureInfo.InvariantCulture),
            ["fnver"] = "0",
            ["fnval"] = "4048",
            ["fourk"] = "1",
            ["qlt"] = "30251"
        };
        var data = await SignedAsync("/x/player/wbi/playurl", parameters, jar, account.Account.Uid, ct).ConfigureAwait(false);
        if (Enabled(data, "is_preview") || Enabled(data, "is_drm") || Enabled(data, "need_vip") || Enabled(data, "need_pay"))
            throw Failure(FailureKind.Denied);
        var dash = Child(data, "dash");
        var candidates = ArrayItems(dash, "audio").Append(Child(Child(dash, "flac"), "audio"));
        var sources = new List<AudioSource>();
        foreach (var candidate in candidates)
        {
            var codec = String(candidate, "codecs")?.ToLowerInvariant();
            if (codec is null || AudioSelector.CodecRank(codec) == 0 || Enabled(candidate, "drm")) continue;
            var urls = new List<Uri>();
            AddAudioUrl(urls, String(candidate, "baseUrl") ?? String(candidate, "base_url"));
            foreach (var backup in ArrayItems(candidate, "backupUrl").Concat(ArrayItems(candidate, "backup_url")))
                if (backup.ValueKind == JsonValueKind.String) AddAudioUrl(urls, backup.GetString());
            if (urls.Count > 0 && Number(candidate, "id") is > 0 and <= int.MaxValue && Number(candidate, "bandwidth") is > 0)
                sources.Add(new(new(codec, (int)Number(candidate, "id")!.Value, Number(candidate, "bandwidth")!.Value), urls, offline, cid));
        }
        if (sources.Count == 0) throw Failure(FailureKind.Unavailable);
        return sources;
    }

    private static void AddAudioUrl(List<Uri> urls, string? text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || (url.Scheme != "https" && url.Scheme != "http") ||
            !string.IsNullOrEmpty(url.UserInfo)) return;
        if (url.Scheme == "http") url = new UriBuilder(url) { Scheme = "https", Port = -1 }.Uri;
        if (!urls.Contains(url)) urls.Add(url);
    }

    private static BilibiliAccount VerifiedAccount(JsonElement nav)
    {
        if (!Enabled(nav, "isLogin") || Number(nav, "mid") is not > 0) throw Failure(FailureKind.Expired);
        return new(Number(nav, "mid")!.Value, String(nav, "uname") ?? "哔哩哔哩用户",
            Enabled(nav, "vipStatus") || Enabled(Child(nav, "vip"), "status"));
    }

    private static JsonElement Child(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value) ? value : default;
    private static IEnumerable<JsonElement> ArrayItems(JsonElement e, string key) =>
        Child(e, key) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];
    private static string? String(JsonElement e, string key) =>
        Child(e, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static long? Number(JsonElement e, string key) =>
        Child(e, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;
    private static bool Enabled(JsonElement e, string key) => Child(e, key).ValueKind == JsonValueKind.True || Number(e, key) == 1;

    public void Dispose() => _client.Dispose();
}
