using System.Buffers;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MusicPlayer.Application;

namespace MusicPlayer.Infrastructure;

public sealed partial class BilibiliGateway
{
    // The web client mixes these public key positions before hashing the sorted query.
    private static readonly int[] WbiIndices =
        [46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35, 27, 43, 5, 49, 33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13];

    private async Task<JsonElement> SignedAsync(string path, Dictionary<string, string> parameters, CookieContainer jar, long uid, CancellationToken ct)
    {
        var nav = await ReadAsync(Api + "/x/web-interface/nav", jar, ct).ConfigureAwait(false);
        if (VerifiedAccount(nav).Uid != uid) throw Failure(FailureKind.Expired);
        var images = Child(nav, "wbi_img");
        var keys = KeyPart(String(images, "img_url")) + KeyPart(String(images, "sub_url"));
        parameters["wts"] = _clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var query = string.Join("&", parameters.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key + "=" + Uri.EscapeDataString(string.Concat(pair.Value.Where(c => !"!'()*".Contains(c))))));
        var mixin = string.Concat(WbiIndices.Select(i => keys[i]));
        var digest = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(query + mixin)));
        return await ReadAsync(Api + path + "?" + query + "&w_rid=" + digest, jar, ct).ConfigureAwait(false);
    }

    private static string KeyPart(string? text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) throw Failure(FailureKind.Invalid);
        var key = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
        if (key.Length != 32 || !key.All(Uri.IsHexDigit)) throw Failure(FailureKind.Invalid);
        return key;
    }

    private sealed record SessionCookie(string Name, string Value, string Domain, string Path, DateTime? Expires);

    // A fresh, account-scoped jar is shared only by the requests in one operation.
    private static CookieContainer Restore(AccountSession account)
    {
        var jar = new CookieContainer();
        try
        {
            foreach (var item in JsonSerializer.Deserialize<SessionCookie[]>(account.Cookies) ?? [])
            {
                if (item.Domain?.TrimStart('.') is not ("bilibili.com" or "api.bilibili.com")) continue;
                var cookie = new Cookie(item.Name, item.Value, item.Path, item.Domain) { Secure = true };
                if (item.Expires is DateTime expiration) cookie.Expires = expiration;
                jar.Add(cookie);
            }
            if (jar.GetCookies(new Uri(Api))["SESSDATA"] is null) throw Failure(FailureKind.Expired);
            return jar;
        }
        catch (Exception ex) when (ex is JsonException or CookieException or ArgumentException)
        {
            throw Failure(FailureKind.Expired);
        }
    }

    private async Task<JsonElement> ReadAsync(string url, CookieContainer? jar, CancellationToken ct, bool allowEmpty = false)
    {
        var uri = new Uri(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (jar?.GetCookieHeader(uri) is { Length: > 0 } header) request.Headers.Add("Cookie", header);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            EnsureSuccess(response);
            if (jar != null && response.Headers.TryGetValues("Set-Cookie", out var entries))
                foreach (var entry in entries) jar.SetCookies(uri, entry);
            await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, deadline.Token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false));
            var code = Number(json.RootElement, "code") ?? throw Failure(FailureKind.Invalid);
            if (code != 0) throw FromCode(code);
            var data = Child(json.RootElement, "data");
            if (allowEmpty && data.ValueKind == JsonValueKind.Null) return default;
            return data.ValueKind == JsonValueKind.Object ? data.Clone() : throw Failure(FailureKind.Invalid);
        }
        catch (Exception ex) when (ex is JsonException or CookieException)
        {
            throw Failure(FailureKind.Invalid);
        }
        catch (HttpRequestException ex)
        {
            throw TransportFailure(ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Failure(FailureKind.Network);
        }
    }

    public async Task DownloadAsync(Uri url, Stream destination, CancellationToken ct)
    {
        if (!url.IsAbsoluteUri || url.Scheme != "https" || !string.IsNullOrEmpty(url.UserInfo))
            throw Failure(FailureKind.Invalid);
        const long chunkSize = 4 * 1024 * 1024;
        long offset = 0;
        long? knownTotal = null;
        System.Net.Http.Headers.EntityTagHeaderValue? etag = null;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            do
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new(offset, Math.Min(knownTotal - 1 ?? long.MaxValue, offset + chunkSize - 1));
                if (etag is { IsWeak: false }) request.Headers.IfRange = new(etag);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Forbidden) throw Failure(FailureKind.Unavailable);
                EnsureSuccess(response);
                var headers = response.Content.Headers;
                if (headers.ContentType?.MediaType is string type && (type.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                    || type.Contains("json", StringComparison.OrdinalIgnoreCase))) throw Failure(FailureKind.Invalid);

                var expected = headers.ContentLength;
                bool partial = response.StatusCode == HttpStatusCode.PartialContent;
                if (partial)
                {
                    if (headers.ContentRange is not { From: long from, To: long end, Length: long total } ||
                        from != offset || end < from || end >= total || (knownTotal.HasValue && knownTotal != total) ||
                        (etag != null && response.Headers.ETag != null && !etag.Equals(response.Headers.ETag)))
                        throw Failure(FailureKind.Invalid);
                    knownTotal = total;
                    expected = end - from + 1;
                    if (headers.ContentLength is long length && length != expected) throw Failure(FailureKind.Invalid);
                    etag ??= response.Headers.ETag;
                }
                else if (offset > 0)
                {
                    // An If-Range mismatch returns the entire new representation.
                    destination.SetLength(0);
                    destination.Position = 0;
                }

                await using var input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                long received = 0;
                while (true)
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    int count = await input.ReadAsync(buffer.AsMemory(), deadline.Token).ConfigureAwait(false);
                    if (count == 0) break;
                    received += count;
                    if (expected.HasValue && received > expected) throw Failure(FailureKind.Invalid);
                    await destination.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                }
                if (received == 0 || (expected.HasValue && received != expected)) throw Failure(FailureKind.Invalid);
                if (!partial) return;
                offset += received;
            } while (offset < knownTotal);
        }
        catch (HttpRequestException ex) { throw TransportFailure(ex); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Failure(FailureKind.Network); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static GatewayException TransportFailure(HttpRequestException ex) => Failure(ex.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError => FailureKind.Network,
        _ => FailureKind.Invalid
    });

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw FromCode(-(int)response.StatusCode);
    }

    private static GatewayException FromCode(long code) => Failure(code switch
    {
        -101 or -401 => FailureKind.Expired,
        -352 or -412 or -429 or -509 or -799 => FailureKind.Limited,
        -403 or -10403 or 6002105 => FailureKind.Denied,
        -404 or -410 or 62002 or 62004 or 62012 => FailureKind.Unavailable,
        _ => FailureKind.Invalid
    });

    private static GatewayException Failure(FailureKind kind) => new(kind, kind switch
    {
        FailureKind.Network => "无法连接哔哩哔哩，请检查网络。",
        FailureKind.Expired => "账号登录已失效，请重新扫码。",
        FailureKind.Denied => "当前账号无权使用此内容。",
        FailureKind.Limited => "哔哩哔哩限制了本次请求，请稍后重试。",
        FailureKind.Unavailable => "稿件不可用，或没有可播放的独立音轨。",
        _ => "哔哩哔哩响应异常，请稍后重试。"
    });
}
