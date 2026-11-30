using System.Net;
using System.Text;
using MusicPlayer.Application;
using MusicPlayer.Domain;
using MusicPlayer.Infrastructure;
using Xunit;

namespace MusicPlayer.Tests;

public class BilibiliGatewayTests
{
    private const string Nav = """{"code":0,"data":{"isLogin":true,"mid":12,"uname":"Alice","vipStatus":1,"wbi_img":{"img_url":"https://i.example/7cd084941338484aae1ad9425b84077c.png","sub_url":"https://i.example/4932caff0ff746eab6f01bf08b70ac45.png"}}}""";
    private static readonly AccountSession Alice = new(new(12, "Alice", true), """[{"Name":"SESSDATA","Value":"private","Domain":".bilibili.com","Path":"/"}]""");
    private static readonly TrackRef Track = new("BV17x411w7KC", 1);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(reply(request));
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static BilibiliGateway With(Func<HttpRequestMessage, HttpResponseMessage> reply) => new(new Stub(reply), TimeProvider.System);

    [Theory]
    [InlineData(86101, QrState.Waiting)]
    [InlineData(86090, QrState.Scanned)]
    [InlineData(86038, QrState.Expired)]
    public async Task PollDistinguishesPendingAndExpired(int code, QrState state)
    {
        using var gateway = With(r => Json($$$"""{"code":0,"data":{"code":{{{code}}}}}"""));
        Assert.Equal(state, (await gateway.PollAsync(new("key", "unused"), Ct)).State);
    }

    [Fact]
    public async Task LoginVerifiesIdentityUsingPollCookiesBeforeReturningSession()
    {
        using var gateway = With(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("poll"))
            {
                var response = Json("""{"code":0,"data":{"code":0}}""");
                response.Headers.TryAddWithoutValidation("Set-Cookie", "SESSDATA=example; Path=/; Domain=.bilibili.com; Secure; HttpOnly");
                return response;
            }
            Assert.Equal("/x/web-interface/nav", r.RequestUri.AbsolutePath);
            Assert.Contains("SESSDATA=example", r.Headers.GetValues("Cookie").Single());
            return Json(Nav);
        });
        var login = await gateway.PollAsync(new("key", "unused"), Ct);
        Assert.Equal(QrState.Confirmed, login.State);
        Assert.Equal(new BilibiliAccount(12, "Alice", true), login.Session!.Account);
    }

    [Fact]
    public async Task SearchSignsRequestAndConvertsResultsToPlainText()
    {
        using var gateway = With(r =>
        {
            Assert.Contains("SESSDATA=private", r.Headers.GetValues("Cookie").Single());
            if (r.RequestUri!.AbsolutePath.EndsWith("nav")) return Json(Nav);
            Assert.Contains("w_rid=", r.RequestUri.Query);
            Assert.Contains("page=2", r.RequestUri.Query);
            return Json("""{"code":0,"data":{"numPages":4,"result":[{"title":"无效"},{"bvid":"BV17x411w7KC","title":"<em class='keyword'>A</em> &amp; B"}]}}""");
        });
        var page = await gateway.SearchAsync(Alice, "歌曲", 2, Ct);
        Assert.Equal(4, page.Pages);
        Assert.Equal(new SearchHit(Track.Bvid, "A & B"), Assert.Single(page.Hits));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task ResolvesFirstPageAndOnlyReturnsSupportedIndependentAudio(int download, bool allowed)
    {
        using var gateway = With(r => Json(r.RequestUri!.AbsolutePath switch
        {
            "/x/web-interface/nav" => Nav,
            "/x/web-interface/view" => $$$"""{"code":0,"data":{"bvid":"BV17x411w7KC","title":"Title","rights":{"download":{{{download}}}},"pages":[{"cid":101},{"cid":202}]}}""",
            "/x/player/wbi/playurl" => """{"code":0,"data":{"dash":{"video":[{"id":80}],"audio":[{"id":30280,"bandwidth":192000,"codecs":"mp4a.40.2","base_url":"https://example.org/a","backup_url":["https://example.org/b"]}],"flac":{"audio":{"id":30251,"bandwidth":1234567,"codecs":"fLaC","baseUrl":"https://example.org/f"}}}}}""",
            _ => throw new InvalidOperationException()
        }));
        Assert.Equal(Track, (await gateway.DetailAsync(Alice, new(Track.Bvid, "old"), Ct)).Track);
        var sources = await gateway.ResolveAsync(Alice, Track, Ct);
        Assert.Equal(2, sources.Count);
        Assert.All(sources, s => Assert.Equal(101, s.Cid));
        Assert.All(sources, s => Assert.Equal(allowed, s.OfflineAllowed));
        Assert.Equal(2, sources.Single(s => s.Spec.Quality == 30280).Urls.Count);
        Assert.Equal(30251, AudioSelector.Best(sources)!.Spec.Quality);
    }

    [Fact]
    public async Task Favorites_filter_unavailable_media_and_preserve_order_without_requesting_details()
    {
        using var gateway = With(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("nav")) return Json(Nav);
            Assert.Equal("/x/v3/fav/resource/list", r.RequestUri.AbsolutePath);
            Assert.Contains("pn=2", r.RequestUri.Query);
            return Json("""{"code":0,"data":{"has_more":true,"medias":[{"type":2,"bvid":"BVone","title":"One"},{"type":2,"attr":9,"bvid":"BVbad","title":"已失效视频"},{"type":12,"title":"专栏"},{"type":2,"bvid":"BVtwo","title":"Two"}]}}""");
        });
        var page = await gateway.PageAsync(Alice, new(3, "收藏"), 2, Ct);
        Assert.True(page.HasMore);
        Assert.Equal(2, page.Unavailable);
        Assert.Equal(new[] { "BVone", "BVtwo" }, page.Items.Select(i => i.Track.Bvid));
    }

    [Fact]
    public async Task Empty_owned_favorites_allow_listing_collected_folders()
    {
        using var gateway = With(request => Json(request.RequestUri!.AbsolutePath switch
        {
            "/x/web-interface/nav" => Nav,
            "/x/v3/fav/folder/created/list-all" => """{"code":0,"data":null}""",
            "/x/v3/fav/folder/collected/list" => """{"code":0,"data":{"has_more":false,"list":[{"id":40,"type":11,"title":"已订阅"}]}}""",
            _ => throw new InvalidOperationException()
        }));
        var folder = Assert.Single(await gateway.FoldersAsync(Alice, Ct));
        Assert.Equal(40, folder.Id);
    }

    [Theory]
    [InlineData(-101, FailureKind.Expired)]
    [InlineData(-412, FailureKind.Limited)]
    [InlineData(-404, FailureKind.Unavailable)]
    [InlineData(-403, FailureKind.Denied)]
    public async Task ErrorsAreTypedAndRedacted(int code, FailureKind expected)
    {
        using var gateway = With(r => Json($$$"""{"code":{{{code}}},"message":"SESSDATA=secret"}"""));
        var ex = await Assert.ThrowsAsync<GatewayException>(() => gateway.DetailAsync(Alice, new(Track.Bvid, "a"), Ct));
        Assert.Equal(expected, ex.Kind);
        Assert.DoesNotContain("secret", ex.Message);
    }

    [Fact]
    public async Task Range_download_requests_only_the_remaining_bytes()
    {
        var starts = new List<long>();
        using var gateway = With(request =>
        {
            var offset = request.Headers.Range!.Ranges.Single().From!.Value;
            starts.Add(offset);
            var body = new ByteArrayContent(offset == 0 ? new byte[] { 1, 2 } : new byte[] { 3, 4 });
            body.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(offset, offset + 1, 4);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = body };
        });
        using var output = new MemoryStream();
        await gateway.DownloadAsync(new("https://cdn.example/audio"), output, Ct);
        Assert.Equal(new long[] { 0, 2 }, starts);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, output.ToArray());
    }

    [Fact]
    public async Task DownloadSendsRefererWithoutCookieAndRejectsTruncation()
    {
        using var gateway = With(r =>
        {
            Assert.False(r.Headers.Contains("Cookie"));
            Assert.Equal("www.bilibili.com", r.Headers.Referrer!.Host);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) };
            response.Content.Headers.ContentLength = 5;
            return response;
        });
        using var target = new MemoryStream();
        await Assert.ThrowsAsync<GatewayException>(() => gateway.DownloadAsync(new("https://cdn.example/song"), target, Ct));
    }
}
