// HTTP like lib/util.php of php_wp2cf (curl): redirects followed (max 8), IPv4 only, every encoding accepted, 120 s
// timeout; a transfer error or a 2xx with an empty body (unless Content-Length: 0) is status 0. Results keep input order.
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Wp2cf;

sealed record Resp(bool Ok, int Status, string Url, byte[] Body, Dictionary<string, string> Headers, string Error)
{
    public string Text => P.Utf8.GetString(Body);
    public string Header(string k) => Headers.GetValueOrDefault(k, "");
}

sealed class HttpError(string m, int code) : Exception(m) { public int Code { get; } = code; }

static class Http
{
    static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = true, MaxAutomaticRedirections = 8, UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(20),
        ConnectCallback = async (ctx, ct) =>
        {
            var addrs = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, AddressFamily.InterNetwork, ct);
            if (addrs.Length == 0) throw new HttpRequestException("no IPv4 address for " + ctx.DnsEndPoint.Host);
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await s.ConnectAsync(new IPEndPoint(addrs[0], ctx.DnsEndPoint.Port), ct); return new NetworkStream(s, true); }
            catch { s.Dispose(); throw; }
        },
    }) { Timeout = Timeout.InfiniteTimeSpan };

    static async Task<Resp> One(string url, string? accept)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(url, UriKind.Absolute));
            req.Headers.TryAddWithoutValidation("User-Agent", P.UA);
            if (accept != null) req.Headers.TryAddWithoutValidation("Accept", accept);
            using var r = await Client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cts.Token);
            var body = await r.Content.ReadAsByteArrayAsync(cts.Token);
            var headers = new Dictionary<string, string>();
            foreach (var h in r.Headers.NonValidated.Concat(r.Content.Headers.NonValidated)) headers[P.AsciiLower(h.Key)] = P.Trim(h.Value.LastOrDefault() ?? "");
            var status = (int)r.StatusCode;
            var final = r.RequestMessage?.RequestUri is { } u && u != req.RequestUri ? u.OriginalString : url;
            if (P.ParseUrl(final) is { Path: null, Query: null, Fragment: null }) final += "/"; // curl's effective URL has a path
            var err = "";
            if (status is >= 200 and < 300 && status != 204 && body.Length == 0 && headers.GetValueOrDefault("content-length", "") != "0") { status = 0; err = "empty body"; }
            return new(status is >= 200 and < 300, status, final, body, headers, err);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or UriFormatException or ArgumentException or InvalidOperationException or SocketException)
        {
            return new(false, 0, url, [], [], e.Message);
        }
    }

    /// <summary>http_multi(): fetch many URLs concurrently, one try each; results in input order.</summary>
    public static async Task<List<(TKey Key, Resp R)>> Multi<TKey>(IList<(TKey Key, string Url)> urls, int limit, string? accept = null)
    {
        using var gate = new SemaphoreSlim(Math.Max(1, limit));
        var tasks = urls.Select(async x => { await gate.WaitAsync(); try { return (x.Key, await One(x.Url, accept)); } finally { gate.Release(); } }).ToList();
        return [.. await Task.WhenAll(tasks)];
    }

    /// <summary>http_get(): 429/5xx/network errors are retried (tries, with growing pauses).</summary>
    public static async Task<Resp> Get(string url, int tries = 4, string? accept = null)
    {
        var last = new Resp(false, 0, url, [], [], "");
        for (int i = 0; i < tries; i++)
        {
            var r = await One(url, accept);
            if (r.Status == 429 || r.Status >= 500 || r.Status == 0)
            {
                last = r;
                await Task.Delay((int)(1500 * Math.Pow(i + 1, 2) / (r.Status == 0 ? 2 : 1)));
                continue;
            }
            return r;
        }
        return last;
    }

    /// <summary>http_many(): failed (429/5xx/network) URLs are retried up to tries times.</summary>
    public static async Task<Dictionary<TKey, Resp>> Many<TKey>(IList<(TKey Key, string Url)> urls, int limit, int tries = 3) where TKey : notnull
    {
        var res = new Dictionary<TKey, Resp>();
        foreach (var (k, r) in await Multi(urls, limit)) res[k] = r;
        for (int t = 1; t < tries; t++)
        {
            var retry = urls.Where(x => res[x.Key] is var r && (r.Status == 0 || r.Status == 429 || r.Status >= 500)).ToList();
            if (retry.Count == 0) break;
            await Task.Delay(t * 2000);
            foreach (var (k, r) in await Multi(retry, Math.Max(1, limit / 2))) res[k] = r;
        }
        return res;
    }

    /// <summary>http_json(): GET JSON, skipping garbage before the first [ or {. Throws HttpError (code = HTTP status).</summary>
    public static async Task<(JsonNode? Data, Dictionary<string, string> Headers)> Json(string url)
    {
        var r = await Get(url, 4, "application/json");
        if (!r.Ok) throw new HttpError($"HTTP {r.Status} {url}", r.Status);
        var t = r.Text;
        var i = t.IndexOfAny(['[', '{']);
        if (i > 0) t = t[i..];
        try { return (JsonNode.Parse(t), r.Headers); }
        catch (System.Text.Json.JsonException) { throw new HttpError("bad JSON " + url, 0); }
    }
}
