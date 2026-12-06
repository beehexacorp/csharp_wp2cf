using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Wp2cf.P;

namespace Wp2cf;

static partial class Pipeline
{
    static string Sx(JsonNode? n, string k, string fallback = "") => Json.Str(Json.At(n,k)) ?? fallback;
    static bool HasValue(JsonNode? n, string k) => Json.Truthy(Json.At(n,k));
    static JsonNode? Read(Ws w, string name) => ReadJson($"{w.Root}/migration/{name}.json");
    static void Save(Ws w,string name, JsonNode? n) => WriteJson($"{w.Root}/migration/{name}.json", n);
    static string EncodePath(string path) => string.Join('/', path.Split('/').Select(RawUrlEncode));
    static string Safe(string root, string path)
    {
        if (path.Contains('\\') || path.Any(char.IsControl) || path.Split('/').Any(x => x is "." or ".."))
            throw Fail($"unsafe workspace path: {path}");
        string dest = Path.GetFullPath(Path.Combine(root, path.TrimStart('/')));
        string cur = Path.GetPathRoot(dest)!;
        foreach (var part in dest[cur.Length..].Split('/'))
        {
            cur = Path.Combine(cur, part);
            if (new FileInfo(cur).LinkTarget != null)
                throw Fail($"symlink in output path: {cur}");
        }
        return dest;
    }
    static string Env(string key) => Environment.GetEnvironmentVariable(key) ?? "";
    static void Print(JsonNode? n) => Console.WriteLine(Json.Enc(n, true));
    static Ws Out(Args a, bool required = false) => Workspace(Path.GetFullPath(a.Get("out") ?? (required ? throw Fail("--out is required",2) : ".")));
    static JsonNode SurveyOf(Ws w)
    {
        var result = ReadJson(w.Survey) ?? throw Fail("run survey first");
        if (Json.At(result,"isWordPress") is JsonValue v && v.TryGetValue<bool>(out var wp) && !wp)
            throw Fail($"not a WordPress site (see {w.Survey})", 3);
        return result;
    }

    static int Build(Ws w, bool preview)
    {
        preview |= Env("PUBLIC_PREVIEW") == "1";
        var site = ReadJson(w.Data+"/site.json") ?? throw Fail("no content/_data/site.json — run export first");
        var shells = ReadJson(w.Data+"/shells.json");
        var fragments = ReadJson(w.Data+"/fragments.json");
        var items = ListFiles(w.Content+"/pages").Keys.Where(p=>p.EndsWith(".html")).Select(p =>
        {
            var (fm,body) = ParseFrontmatter(File.ReadAllText(w.Content+"/pages"+p));
            if (!fm.ContainsKey("body")) fm["body"] = body.TrimEnd('\n');
            return fm;
        }).Where(x => HasValue(x,"permalink")).OrderBy(x=>Sx(x,"permalink"),StringComparer.Ordinal).ToList();
        var defaultShell = items.Where(i=>HasValue(i,"shell")).GroupBy(i=>Sx(i,"shell")).OrderByDescending(g=>g.Count()).Select(g=>Json.At(shells,g.Key)).FirstOrDefault();
        string Frag(JsonNode? ids) => string.Join('\n', Json.Strings(ids).Select(id=>Sx(fragments,id)));
        string Render(JsonObject i, JsonNode? fallback)
        {
            var permalink = Sx(i,"permalink");
            var shell = HasValue(i,"fullBody") ? null : Json.At(shells,Sx(i,"shell")) ?? fallback;
            var title = EscHtml(Sx(i,"title"));
            string Fill(string h) => Rx(h, @"(<li[^>]*class="")([^""]*)(""[^>]*>\s*<a[^>]*href=""" + Regex.Escape(permalink) + @""")",m=>
                m.Groups[1].Value+m.Groups[2].Value+" current-menu-item current_page_item"+R("<a").Replace(m.Groups[3].Value,"<a aria-current=\"page\"",1))
                .Replace("<!--WP2CF-TITLE-->",title);
            string alias = !HasValue(i,"queryAliases") ? "" :
                """<script id="wp2cf-query-alias">(function(m){var q=location.search.slice(1).split('&').filter(function(x){return /^(query-\d+-page|paged|page|page_id|p|cat|tag|author|m|year|monthnum|day|cpage|e-page-[\w-]+|product-page)=[\w-]+$/.test(x)}).sort().join('&');if(q&&m[q])location.replace(m[q]+location.hash)})("""
                + Json.Enc(i["queryAliases"],escapeUnicode:true).Replace("<","\\u003c") + ")</script>\n";
            var seo = Or(Sx(i,"seo"),"<title>"+EscHtml(Sx(i,"title",Sx(site,"name")))+"</title>");
            return $"<!doctype html>\n<html lang=\"{Attr(Sx(i,"lang",Sx(site,"lang","en")))}\">\n<head>\n<meta charset=\"utf-8\" />\n"
                + alias + (preview ? "<meta name=\"robots\" content=\"noindex, nofollow\" />\n" : "")
                + $"{seo}\n{Frag(i["head"])}\n</head>\n<body class=\"{Attr(Sx(i,"bodyClass"))}\">\n"
                + $"{Fill(Sx(shell,"before"))}{Sx(i,"body")}{Fill(Sx(shell,"after"))}\n{Frag(i["foot"])}\n</body>\n</html>\n";
        }
        var dist = Safe(w.Root,"dist");
        // Stage the output, then retain any previous build as a sibling backup.
        var stage = Safe(w.Root,"dist-build-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        foreach (var rel in ListFiles(w.Public).Keys)
        {
            var dest = Safe(stage,rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(w.Public+rel,dest);
        }
        foreach (var i in items) WriteFile(Safe(stage,Sx(i,"permalink").TrimEnd('/')+"/index.html"),Render(i,defaultShell));
        var basePath = Sx(site,"basePath","/");
        var home = items.FirstOrDefault(i=>Sx(i,"permalink")==basePath) ?? items.FirstOrDefault() ?? [];
        var name = Sx(site,"name");
        WriteFile(Safe(stage,"404.html"),Render(new JsonObject
        {
            ["permalink"]="/404/", ["title"]="404 – "+name, ["head"]=Json.C(home["head"]), ["foot"]=Json.C(home["foot"]),
            ["lang"]=Json.C(home["lang"]), ["bodyClass"]="error404", ["fullBody"]=true,
            ["seo"]=$"<title>{EscHtml("404 – "+name)}</title><meta name=\"robots\" content=\"noindex\">",
            ["body"]=$"<section class=\"error-404 not-found\" style=\"padding:4rem 1rem;text-align:center\"><h1 class=\"page-title\">404</h1><p>Page not found.</p><p><a href=\"{Attr(basePath)}\">← {EscHtml(name)}</a></p></section>"
        },null));
        var origin = Sx(site,"origin").TrimEnd('/');
        const string xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n";
        var urls = items.Where(i=>!Has(Sx(i,"seo"),"""<meta[^>]+name=["']robots["'][^>]+noindex""",RegexOptions.IgnoreCase) && !HasValue(i,"queryOf") && !Has(Sx(i,"permalink"),@"/page/\d+/?$")).Select(i=>
        {
            var date = Sx(i,"modified",Sx(i,"date"));
            return $"<url><loc>{EscHtml(origin+EncodePath(Sx(i,"permalink")))}</loc>"+(date.Length==0?"":$"<lastmod>{date[..Math.Min(10,date.Length)]}</lastmod>")+"</url>";
        });
        WriteFile(Safe(stage,"sitemap.xml"),xml+"<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n"+string.Join('\n',urls)+"\n</urlset>\n");
        var entries = items.Where(i=>Sx(i,"kind")=="post" && HasValue(i,"date")).OrderByDescending(i=>Sx(i,"date"),StringComparer.Ordinal).Take(20).Select(i=>
        {
            var url = origin+EncodePath(Sx(i,"permalink"));
            var date = DateTimeOffset.TryParse(Sx(i,"date"),CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var d) ? d : DateTimeOffset.UnixEpoch;
            return $"<item><title>{EscHtml(Sx(i,"title"))}</title><link>{url}</link><guid>{url}</guid><pubDate>{date.UtcDateTime:R}</pubDate><description>{EscHtml(Sx(i,"excerpt"))}</description></item>";
        });
        WriteFile(Safe(stage,"feed.xml"),xml+$"<rss version=\"2.0\"><channel><title>{EscHtml(name)}</title><link>{EscHtml(origin+basePath)}</link><description>{EscHtml(Sx(site,"description"))}</description>\n"+string.Join('\n',entries)+"\n</channel></rss>\n");
        if (preview) File.AppendAllText(Safe(stage,"_headers"),"\n/*\n  X-Robots-Tag: noindex, nofollow\n");
        if (Directory.Exists(dist)) Directory.Move(dist,Safe(w.Root,"dist-previous-"+Guid.NewGuid().ToString("N")));
        Directory.Move(stage,dist);
        Print(new JsonObject { ["pages"]=items.Count, ["dist"]=dist, ["preview"]=preview });
        return 0;
    }
}
