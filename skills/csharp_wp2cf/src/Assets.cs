// Downloads same-site static assets into public/ at the SAME path (lib/assets.php). CSS is parsed for url()/@import
// and fetched recursively; absolute site URLs inside CSS are relativized.
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Wp2cf.P;
namespace Wp2cf;

sealed class Assets(string origin, List<string> hosts, string publicDir, int concurrency, string basePath)
{
    public const string AssetExt = @"\.(jpe?g|png|gif|webp|avif|svg|ico|bmp|tiff?|css|js|mjs|json|map|woff2?|ttf|otf|eot|mp4|webm|ogg|mp3|wav|m4a|pdf|docx?|xlsx?|pptx?|zip|rar|7z|csv|txt|xml|gz)$";
    const int MaxFile = 25 * 1024 * 1024;
    public readonly OrderedDictionary<string, string> Seen = [];
    public readonly OrderedDictionary<string, bool> Queue = [];

    public bool IsAsset(string? p) => !string.IsNullOrEmpty(p) && Has(p, AssetExt, RegexOptions.IgnoreCase)
        && !p.StartsWith("/wp-admin") && !p.StartsWith("/wp-json")
        && (p.StartsWith(basePath) || Has(p, "^/(wp-content|wp-includes)/"));

    void Add(string? p) { if (IsAsset(p) && !Seen.ContainsKey(p!)) Queue[p!] = true; }

    public void Collect(string? str, string? @base = null)
    {
        if (Falsy(str)) return;
        @base ??= origin;
        var s = str!.Replace("\\/", "/");
        foreach (Match m in R(@"(?:https?:)?//[^\s""'()<>,]+|(?<=[""'(\s,=])/(?!/)[^\s""'()<>,]+").Matches(s))
        {
            var u = RTrim(m.Value.Replace("&amp;", "&"), ".;");
            Add(SitePath(u, @base, hosts));
        }
        foreach (Match m in R(@"\b(?:src|href|data-src|data-lazy-src|poster)=[""']([^""'\s]+)[""']|\bsrcset=[""']([^""']+)[""']", RegexOptions.IgnoreCase).Matches(s))
        {
            var g2 = m.Groups[2].Success ? m.Groups[2].Value : "";
            var cands = !Falsy(g2) ? g2.Split(',').Select(x => R(@"\s+").Split(Trim(x))[0]).ToList() : [m.Groups[1].Success ? m.Groups[1].Value : ""];
            foreach (var c in cands)
            {
                var u = c.Replace("&amp;", "&");
                if (u == "" || u[0] is '/' or '#' or '?' or '{' || Has(u, "^[a-z][a-z0-9+.-]*:", RegexOptions.IgnoreCase)) continue;
                Add(SitePath(u, @base, hosts));
            }
        }
    }

    public async Task Flush()
    {
        while (Queue.Count > 0)
        {
            var batch = Queue.Keys.ToList();
            Queue.Clear();
            var todo = new List<(string, string)>();
            foreach (var p in batch)
            {
                if (Seen.ContainsKey(p)) continue;
                var dest = publicDir + p;
                if (File.Exists(dest) && new FileInfo(dest).Length > 0 && !p.EndsWith(".css")) { Seen[p] = "ok"; continue; }
                Seen[p] = "pending";
                todo.Add((p, origin.TrimEnd('/') + EncPath(p)));
            }
            foreach (var chunk in todo.Chunk(40))
            {
                var res = await Http.Many(chunk, concurrency, 3);
                foreach (var (p, url) in chunk) Store(p, url, res[p]);
            }
        }
    }

    /// <summary>Bytes as text for the regexes: UTF-8 when valid, else Latin-1 (keeps every byte when written back).</summary>
    static readonly UTF8Encoding StrictUtf8 = new(false, true);
    static (string, Encoding) AsText(byte[] b)
    {
        try { return (StrictUtf8.GetString(b), Utf8); } catch (DecoderFallbackException) { return (Encoding.Latin1.GetString(b), Encoding.Latin1); }
    }

    void Store(string p, string url, Resp r)
    {
        if (!r.Ok) { Seen[p] = r.Status != 0 ? $"missing:{r.Status}" : "error"; if (r.Status == 0) Log("asset error", p, r.Error); return; }
        if (r.Body.Length > MaxFile) { Seen[p] = "too-large"; Log("too large (>25MB), left on origin:", p); return; }
        var dest = publicDir + p;
        var body = r.Body;
        if (p.EndsWith(".css")) { var (css, enc) = AsText(body); CollectCss(css, url); body = enc.GetBytes(Relativize(css, hosts)); }
        try { Directory.CreateDirectory(Path.GetDirectoryName(dest)!); File.WriteAllBytes(dest, body); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Seen[p] = "error"; Log("asset not written", p, "(a file and a folder share this path, or the disk is full)"); return; }
        Seen[p] = "ok";
    }

    public void CollectCss(string css, string @base)
    {
        foreach (Match x in R(@"url\(\s*(['""]?)([^'"")]+)\1\s*\)|@import\s+(['""])([^'""]+)\3").Matches(css))
        {
            var a = x.Groups[2].Success ? x.Groups[2].Value : "";
            var u = Trim(!Falsy(a) ? a : (x.Groups[4].Success ? x.Groups[4].Value : ""));
            if (u == "" || u.StartsWith("data:")) continue;
            Add(SitePath(u, @base, hosts));
        }
    }

    public JsonNode Summary()
    {
        var s = new JsonObject();
        foreach (var v in Seen.Values) { var k = v.Split(':')[0]; s[k] = (Json.Long(s[k]) ?? 0) + 1; }
        return s;
    }
    public JsonArray Problems() => [.. Seen.Where(x => x.Value != "ok").Select(x => (JsonNode)new JsonObject { ["path"] = x.Key, ["status"] = x.Value })];
}
