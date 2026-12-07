// Step 4 — static build (build.php). content/pages/**/*.html + content/_data/*.json + public/ → dist/.
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Wp2cf.P;
namespace Wp2cf;

static partial class Pipeline
{
    static int Build(Ws ws, bool previewFlag)
    {
        var preview = previewFlag || Environment.GetEnvironmentVariable("PUBLIC_PREVIEW") == "1";
        var dist = ws.Root + "/dist";
        var site = ReadJson(ws.Data + "/site.json") ?? throw Fail("no content/_data/site.json — run export.php first");
        var shells = ReadJson(ws.Data + "/shells.json") ?? new JsonArray();
        var fragments = ReadJson(ws.Data + "/fragments.json") ?? new JsonArray();

        var items = new List<JsonObject>();
        foreach (var rel in ListFiles(ws.Content + "/pages").Keys)
        {
            if (!rel.EndsWith(".html")) continue;
            var (fm, body) = ParseFrontmatter(File.ReadAllText(ws.Content + "/pages" + rel));
            if (!HasValue(fm, "permalink")) continue;
            if (!fm.ContainsKey("body")) fm["body"] = body.TrimEnd('\n');
            items.Add(fm);
        }
        items = [.. items.OrderBy(x => Sx(x, "permalink"), ByteOrder.I)];

        // most used shell — for pages that have none (404, new pages); ties: the first one seen (arsort is stable)
        var counts = new List<(string Id, int N)>();
        foreach (var i in items) if (HasValue(i, "shell")) { var id = Sx(i, "shell"); var k = counts.FindIndex(c => c.Id == id); if (k < 0) counts.Add((id, 1)); else counts[k] = (id, counts[k].N + 1); }
        JsonNode? defaultShell = counts.Count > 0 ? Json.At(shells, counts.OrderByDescending(c => c.N).First().Id) : JObj(("before", ""), ("after", ""));

        string MarkCurrent(string html, string permalink) =>
            R(@"(<li[^>]*class="")([^""]*)(""[^>]*>\s*<a[^>]*href=""" + Regex.Escape(permalink) + @""")").Replace(html, m =>
                m.Groups[1].Value + m.Groups[2].Value + " current-menu-item current_page_item" + new Regex("<a").Replace(m.Groups[3].Value, "<a aria-current=\"page\"", 1));
        string Frag(JsonNode? ids) => string.Join("\n", Json.Vals(ids).Select(id => Json.Str(Json.At(fragments, Json.Str(id) ?? "")) ?? ""));

        string Render(JsonObject it, JsonNode? defShell)
        {
            JsonNode? shell = HasValue(it, "fullBody") ? JObj(("before", ""), ("after", ""))
                : (HasValue(it, "shell") && Json.At(shells, Sx(it, "shell")) != null ? Json.At(shells, Sx(it, "shell")) : defShell);
            var title = EscHtml(Sx(it, "title"));
            var permalink = Sx(it, "permalink");
            string Fill(string h) => MarkCurrent(h, permalink).Replace("<!--WP2CF-TITLE-->", title);
            var html = Fill(Sx(shell, "before")) + Sx(it, "body") + Fill(Sx(shell, "after"));
            var alias = "";
            if (HasValue(it, "queryAliases"))
            {
                var json = Json.Enc(it["queryAliases"], escapeUnicode: true);
                alias = "<script id=\"wp2cf-query-alias\">(function(m){var q=location.search.slice(1).split('&').filter(function(x){return /^(query-\\d+-page|paged|page|page_id|p|cat|tag|author|m|year|monthnum|day|cpage|e-page-[\\w-]+|product-page)=[\\w-]+$/.test(x)}).sort().join('&');if(q&&m[q])location.replace(m[q]+location.hash)})(" + json + ")</script>";
            }
            var seo = HasValue(it, "seo") ? Sx(it, "seo") : "<title>" + EscHtml(Sn(it, "title") ?? Sx(site, "name")) + "</title>";
            return "<!doctype html>\n<html lang=\"" + P.Attr(Sn(it, "lang") ?? Sn(site, "lang") ?? "en") + "\">\n<head>\n<meta charset=\"utf-8\" />\n"
                + (alias != "" ? alias + "\n" : "") + (preview ? "<meta name=\"robots\" content=\"noindex, nofollow\" />\n" : "")
                + seo + "\n" + Frag(it["head"]) + "\n</head>\n<body class=\"" + P.Attr(Sx(it, "bodyClass")) + "\">\n"
                + html + "\n" + Frag(it["foot"]) + "\n</body>\n</html>\n";
        }

        if (Directory.Exists(dist)) Directory.Delete(dist, true);
        Directory.CreateDirectory(dist);
        CopyTree(ws.Public, dist);
        foreach (var it in items)
        {
            var dir = Trim(Sx(it, "permalink"), "/");
            WriteFile(dist + "/" + (dir == "" ? "" : dir + "/") + "index.html", Render(it, defaultShell));
        }
        var basePath = Sx(site, "basePath");
        var home = items.FirstOrDefault(i => Sx(i, "permalink") == basePath) ?? items.FirstOrDefault() ?? [];
        var name = Sx(site, "name");
        WriteFile(dist + "/404.html", Render(new JsonObject
        {
            ["permalink"] = "/404/", ["title"] = "404 – " + name, ["head"] = Json.C(home["head"]) ?? new JsonArray(), ["foot"] = Json.C(home["foot"]) ?? new JsonArray(),
            ["lang"] = Json.C(home["lang"]), ["bodyClass"] = "error404",
            ["seo"] = "<title>" + EscHtml("404 – " + name) + "</title><meta name=\"robots\" content=\"noindex\">",
            ["body"] = "<section class=\"error-404 not-found\" style=\"padding:4rem 1rem;text-align:center\"><h1 class=\"page-title\">404</h1><p>Page not found.</p><p><a href=\"" + P.Attr(basePath) + "\">← " + EscHtml(name) + "</a></p></section>",
        }, JObj(("before", ""), ("after", ""))));

        string AbsUrl(string p) => Sx(site, "origin").TrimEnd('/') + EncPath(p);
        var urls = new List<string>();
        foreach (var i in items)
        {
            if (Has(Sx(i, "seo"), @"<meta[^>]+name=[""']robots[""'][^>]+noindex", RegexOptions.IgnoreCase) || HasValue(i, "queryOf") || Has(Sx(i, "permalink"), @"/page/\d+/?$")) continue;
            var lm = Sn(i, "modified") ?? Sn(i, "date");
            urls.Add("<url><loc>" + EscHtml(AbsUrl(Sx(i, "permalink"))) + "</loc>" + (!Falsy(lm) ? "<lastmod>" + SubstrBytes(lm!, 10) + "</lastmod>" : "") + "</url>");
        }
        WriteFile(dist + "/sitemap.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n" + string.Join("\n", urls) + "\n</urlset>\n");
        var posts = items.Where(i => Sx(i, "kind") == "post" && HasValue(i, "date")).OrderByDescending(i => Sx(i, "date"), ByteOrder.I).Take(20);
        var entries = posts.Select(p =>
        {
            var l = AbsUrl(Sx(p, "permalink"));
            var t = DateTimeOffset.TryParse(Sx(p, "date"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.UtcDateTime : DateTime.UnixEpoch;
            return "<item><title>" + EscHtml(Sx(p, "title")) + $"</title><link>{l}</link><guid>{l}</guid><pubDate>" + t.ToString("ddd, dd MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture) + " GMT</pubDate><description>" + EscHtml(Sx(p, "excerpt")) + "</description></item>";
        });
        WriteFile(dist + "/feed.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<rss version=\"2.0\"><channel><title>" + EscHtml(name) + "</title><link>" + EscHtml(Sx(site, "origin").TrimEnd('/') + basePath) + "</link><description>" + EscHtml(Sx(site, "description")) + "</description>\n" + string.Join("\n", entries) + "\n</channel></rss>\n");
        if (preview) File.AppendAllText(dist + "/_headers", "\n/*\n  X-Robots-Tag: noindex, nofollow\n");
        Log($"built {items.Count} pages → {dist}" + (preview ? " (preview, noindex)" : ""));
        Console.WriteLine(Json.Enc(new JsonObject { ["pages"] = items.Count, ["dist"] = dist, ["preview"] = preview }, escapeSlashes: true));
        return 0;
    }
}
