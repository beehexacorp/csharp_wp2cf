// Step 2 — export (export.php). REST metadata + crawl of every public URL; each page is split into head/foot
// fragments, theme shell and editable content; same-site assets go to public/.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using static Wp2cf.P;
using static Wp2cf.H;
namespace Wp2cf;

static partial class Pipeline
{
    const string DropScript = @"wp-emoji|emoji-release|comment-reply|contact-form-7|wpcf7|recaptcha|grecaptcha|hcaptcha|turnstile|admin-bar|stats\.wp\.com|akismet|wpforms|gravityforms|gform|ninja-forms|fluentform|wp-api-fetch|wp\.apiFetch\.nonce|wpApiSettings|speculationrules|jetpack-stats|_stq\b";
    const string NavState = @"\b(current-menu-item|current_page_item|current-menu-ancestor|current-menu-parent|current_page_parent|current_page_ancestor|current-cat|current-post-ancestor)\b";
    const string SeoSel = "head title, head meta[name=description], head meta[name=robots], head meta[name^=\"twitter:\"], head meta[property^=\"og:\"], head meta[property^=\"article:\"], head link[rel=canonical], head link[rel=alternate][hreflang], head link[rel=prev], head link[rel=next], script[type=\"application/ld+json\"]";
    const string HeadKeep = "link[rel=stylesheet], link[rel=preload], link[rel=preconnect], link[rel=dns-prefetch], link[rel=icon], link[rel=\"shortcut icon\"], link[rel=apple-touch-icon], link[rel=modulepreload], style, script, noscript, meta[name=viewport], meta[name=theme-color], meta[name=\"google-site-verification\"], meta[name=\"facebook-domain-verification\"]";
    const string StripSel = "#wpadminbar, link[rel=EditURI], link[rel=wlwmanifest], link[rel=pingback], link[rel=shortlink], link[rel=\"https://api.w.org/\"], link[rel=profile], meta[name=generator], link[type=\"application/json+oembed\"], link[type=\"text/xml+oembed\"], link[rel=alternate][type=\"application/rss+xml\"], link[rel=alternate][type=\"application/atom+xml\"]";
    const string TemplateClass = @"^(home|blog|archive|category|tag|author|date|search|single|page|attachment|error404|single-[a-z-]+|page-template[\w-]*|post-type-archive[\w-]*|[\w-]*sidebar[\w-]*|elementor-template[\w-]*|elementor-page|wp-custom-logo|wp-embed-responsive)$";
    const string Skip = @"^/(wp-admin|wp-login\.php|wp-json|xmlrpc\.php|wp-cron\.php|wp-signup\.php|wp-activate\.php|cgi-bin)|/(feed|trackback)/?$|/amp/?$";
    const string ItemFields = "id,type,date,date_gmt,modified,modified_gmt,slug,status,link,title,excerpt,author,featured_media,categories,tags,parent,menu_order,template,comment_status";

    sealed class Prep
    {
        public IDocument? Doc; public string Seo = "", Title = "", PageTitle = "", BodyClass = ""; public string? Lang;
        public List<string> Head = [], Foot = [], Forms = []; public string Body = ""; public string? ShellId;
    }
    record Step(string Sig, int N);

    static string TextOfHtml(string html) => Trim(CollapseU(Text(Dom("<body>" + html).Body)));
    static string Sig(IElement e)
    {
        var cls = R(@"\s+").Split(Trim(e.GetAttribute("class") ?? ""))[0];
        return e.LocalName + "#" + Rx(e.GetAttribute("id") ?? "", @"\d+", "0") + "." + Rx(cls, @"\d+", "0");
    }
    static Step StepOf(IElement e)
    {
        var s = Sig(e); int n = 0;
        foreach (var c in Kids(e.ParentElement!)) { if (c == e) break; if (Sig(c) == s) n++; }
        return new(s, n);
    }
    static List<(int, int)> AlignKids(List<IElement> ca, List<IElement> cb)
    {
        var A = ca.Select(Sig).ToArray(); var B = cb.Select(Sig).ToArray();
        int na = A.Length, nb = B.Length;
        var L = new int[na + 1, nb + 1];
        for (int i = na - 1; i >= 0; i--) for (int j = nb - 1; j >= 0; j--)
            L[i, j] = A[i] == B[j] ? L[i + 1, j + 1] + 1 : Math.Max(L[i + 1, j], L[i, j + 1]);
        var pairs = new List<(int, int)>();
        for (int i = 0, j = 0; i < na && j < nb;)
        {
            if (A[i] == B[j]) { pairs.Add((i, j)); i++; j++; }
            else if (L[i + 1, j] >= L[i, j + 1]) i++; else j++;
        }
        return pairs;
    }
    static string AttrsJson(IElement e)
    {
        var o = new JsonObject();
        foreach (var a in e.Attributes) o[AttrName(a)] = a.Value;
        return Json.Enc(o);
    }

    static async Task<int> Export(Ws ws, Args a)
    {
        if (Falsy(a.Get("out"))) throw Fail("usage: export.php --out <dir>", 2);
        var survey = ReadJson(ws.Survey);
        if (!Json.Truthy(survey)) throw Fail("run survey.php first");
        if (Json.At(survey, "isWordPress") is JsonValue iw && iw.GetValueKind() == System.Text.Json.JsonValueKind.False)
            throw Fail($"not a WordPress site (see {ws.Survey}) — wp2cf only migrates WordPress", 3);
        int MAX = a.Int("max-pages", 5000), CONC = a.Int("concurrency", 6);
        if (MAX < 1 || CONC < 1) throw Fail("--max-pages and --concurrency must be at least 1", 2);
        bool SAMPLE = a.Flag("sample");
        var origin = Sx(survey, "origin");
        var hosts = Json.Strings(Json.At(survey, "hosts"));
        var input = Sx(survey, "input");
        var inputUrl = input.StartsWith("http") ? input : "https://" + input;
        var typedPath = Or(ParseUrl(inputUrl)?.Path, "/")!;
        if (!typedPath.EndsWith('/') && ParseUrl(Sx(survey, "homeUrl"))?.Path == typedPath + "/") inputUrl = Sx(survey, "homeUrl");
        var basePath = Or(Rx(Or(ParseUrl(inputUrl)?.Path, "/")!, "[^/]*$", ""), "/")!;
        var assets = new Assets(origin, hosts, ws.Public, 8, basePath);

        // ---------- 1. REST metadata ----------
        var rest = Sn(survey, "rest");
        string? RestUrl(string route, string q = "")
        {
            if (Falsy(rest)) return null;
            if (rest!.Contains("rest_route=")) return $"{origin}/?rest_route={route}" + (q != "" ? "&" + q : "");
            return rest.TrimEnd('/') + route + (q != "" ? "?" + q : "");
        }
        async Task<List<JsonNode?>> RestAll(string route, string? fields = null)
        {
            var output = new List<JsonNode?>();
            for (int page = 1; page < 1000; page++)
            {
                JsonNode? d; Dictionary<string, string> h;
                try { (d, h) = await Http.Json(RestUrl(route, $"per_page=100&page={page}" + (fields != null ? "&_fields=" + fields : ""))!); }
                catch (HttpError e) { if (e.Code == 400 || page > 1) break; Log($"REST {route}: " + e.Message); break; }
                output.AddRange(Json.Vals(d).Select(Json.C));
                var pages = h.TryGetValue("x-wp-totalpages", out var tp) ? PhpInt(tp) : 1;
                if (page >= pages || !Json.Truthy(d)) break;
            }
            return output;
        }
        async Task<List<JsonNode?>> RestOne(string route, string q = "")
        {
            try { var (d, _) = await Http.Json(RestUrl(route, q)!); return [.. Json.Vals(d).Select(Json.C)]; } catch (HttpError) { return []; }
        }
        var meta = new OrderedDictionary<string, JsonObject>();
        var terms = new JsonObject { ["categories"] = new JsonArray(), ["tags"] = new JsonArray(), ["authors"] = new JsonArray() };
        var mediaById = new Dictionary<string, string>();
        void AddMeta(IEnumerable<JsonNode?> items, string restBase)
        {
            foreach (var it in items)
                if (HasValue(it, "link") && SitePath(Sx(it, "link"), origin, hosts) is { } p && !Falsy(p))
                {
                    var o = Json.Obj(Json.C(it)); if (!o.ContainsKey("rest_base")) o["rest_base"] = restBase; meta[p] = o;
                }
        }
        void AddMedia(IEnumerable<JsonNode?> list)
        {
            foreach (var m in list)
            {
                var src = Sx(m, "source_url");
                mediaById[Json.Str(Json.At(m, "id")) ?? ""] = SitePath(src, origin, hosts) ?? src;
                assets.Collect(Json.Enc(m), origin);
            }
        }
        if (!Falsy(rest) && !SAMPLE)
        {
            foreach (var t in Json.Vals(Json.At(survey, "types")))
            {
                var rb = Sx(t, "rest_base");
                var n = Json.At(survey, "counts", rb);
                if (!Json.IsInt(n) || Json.Long(n) <= 0) continue;
                var items = await RestAll("/wp/v2/" + rb, ItemFields);
                Log($"REST {rb}: {items.Count}");
                AddMeta(items, rb);
            }
            terms["categories"] = new JsonArray([.. await RestAll("/wp/v2/categories", "id,name,slug,description,parent,count,link")]);
            terms["tags"] = new JsonArray([.. await RestAll("/wp/v2/tags", "id,name,slug,description,count,link")]);
            terms["authors"] = new JsonArray([.. await RestAll("/wp/v2/users", "id,name,slug,description,link")]);
            AddMedia(await RestAll("/wp/v2/media", "id,source_url,alt_text,media_details"));
            Log($"{((JsonArray)terms["categories"]!).Count} categories, {((JsonArray)terms["tags"]!).Count} tags, {((JsonArray)terms["authors"]!).Count} authors, {mediaById.Count} media");
        }
        else if (!Falsy(rest))
        {
            AddMeta(await RestOne("/wp/v2/posts", "per_page=2&_fields=" + ItemFields), "posts");
            if (meta.Count == 0) AddMeta((await RestOne("/wp/v2/pages", "per_page=5&_fields=" + ItemFields)).Where(x => SitePath(Sx(x, "link"), origin, hosts) != basePath).Take(2), "pages");
            terms["categories"] = new JsonArray([.. (await RestOne("/wp/v2/categories", "per_page=100&orderby=count&order=desc&_fields=id,name,slug,description,parent,count,link")).Where(c => (Json.Long(Json.At(c, "count")) ?? 0) > 0)]);
            string Ids(string k)
            {
                var v = new List<string>();
                foreach (var m in meta.Values)
                {
                    var x = m[k];
                    IEnumerable<JsonNode?> xs = x is JsonArray arr ? arr : x is JsonObject ob ? ob.Select(e => e.Value) : x == null ? [] : [x];
                    foreach (var y in xs) if (Json.Truthy(y) && Json.Str(y) is { } s && !v.Contains(s)) v.Add(s);
                }
                return string.Join(',', v);
            }
            if (!Falsy(Ids("tags"))) terms["tags"] = new JsonArray([.. await RestOne("/wp/v2/tags", "include=" + Ids("tags") + "&_fields=id,name,slug,description,count,link")]);
            if (!Falsy(Ids("author"))) terms["authors"] = new JsonArray([.. await RestOne("/wp/v2/users", "include=" + Ids("author") + "&_fields=id,name,slug,description,link")]);
            if (!Falsy(Ids("featured_media"))) AddMedia(await RestOne("/wp/v2/media", "include=" + Ids("featured_media") + "&_fields=id,source_url,alt_text,media_details"));
        }

        // ---------- 2. Crawl ----------
        var crawlFile = ws.Root + "/migration/crawl.json";
        var crawl = a.Flag("no-crawl") ? ReadJson(crawlFile) as JsonObject : null;
        if (crawl == null || crawl.Count == 0)
        {
            var queue = new List<string>(); var seen = new HashSet<string>(); int truncated = 0; var queries = new OrderedDictionary<string, string>();
            void Enqueue(string? p)
            {
                if (Falsy(p) || seen.Contains(p!)) return;
                if (!p!.StartsWith(basePath) || Has(p, Skip) || assets.IsAsset(p)) return;
                if (seen.Count >= MAX) { truncated++; return; }
                seen.Add(p); queue.Add(p);
            }
            void EnqueueQuery(QueryPath? q)
            {
                if (q == null || seen.Contains(q.To) || !q.Base.StartsWith(basePath) || Has(q.Base, Skip)) return;
                queries[q.To] = q.From;
                Enqueue(q.To);
            }
            var pages = new OrderedDictionary<string, string>(); var aliases = new OrderedDictionary<string, string>();
            var redirects = new JsonArray(); var failures = new JsonArray();
            JsonObject? sampleSpec = null;
            var sitemapPaths = Json.Strings(Json.At(survey, "sitemapPaths"));
            if (SAMPLE)
            {
                bool IsListing(string p) => Has(p, @"/(category|tag|author)/|/page/\d+/?$");
                var content = meta.Keys.Where(p => p != basePath).ToList();
                var fromSitemap = sitemapPaths.Where(p => p != basePath && p.StartsWith(basePath)).ToList();
                var contentPicks = (content.Count > 0 ? content : fromSitemap.Where(p => !IsListing(p)).ToList()).Take(2).ToList();
                var catLinks = Json.Vals(terms["categories"]).Select(c => SitePath(Sx(c, "link"), origin, hosts)).Where(x => !Falsy(x)).Select(x => x!).ToList();
                var listingPicks = (catLinks.Count > 0 ? catLinks : fromSitemap.Where(IsListing).ToList()).Take(2).ToList();
                if (listingPicks.Count == 0 && content.Count > 0) listingPicks.Add(basePath + "page/2/");
                var targets = new[] { basePath, contentPicks.ElementAtOrDefault(0), listingPicks.ElementAtOrDefault(0) }.Where(x => !Falsy(x)).Select(x => x!).ToList();
                var references = new[] { contentPicks.ElementAtOrDefault(1), listingPicks.ElementAtOrDefault(1) }.Where(x => !Falsy(x)).Select(x => x!).ToList();
                sampleSpec = new JsonObject { ["targets"] = Json.StrArr(targets), ["references"] = Json.StrArr(references) };
                Log("sample: " + string.Join(" , ", targets) + " (refs: " + Or(string.Join(" , ", references), "none") + ")");
                foreach (var p in targets.Concat(references)) Enqueue(p);
            }
            else
            {
                Enqueue(basePath);
                foreach (var p in meta.Keys.ToList()) Enqueue(p);
                foreach (var p in sitemapPaths) Enqueue(p);
                foreach (var u in Json.Strings(Json.At(survey, "sitemapQueries"))) EnqueueQuery(QueryPathOf(u, origin, hosts));
                foreach (var t in Json.Vals(terms["categories"]).Concat(Json.Vals(terms["tags"])).Concat(Json.Vals(terms["authors"]))) Enqueue(SitePath(Sx(t, "link"), origin, hosts));
            }
            Directory.CreateDirectory(ws.Raw);
            int done = 0;
            while (queue.Count > 0)
            {
                var batch = queue; queue = [];
                foreach (var chunk in batch.Chunk(60))
                {
                    var urls = new List<(string, string)>();
                    foreach (var p in chunk)
                    {
                        var old = queries.GetValueOrDefault(p, p);
                        var parts = old.Split('?', 2);
                        urls.Add((p, origin + EncPath(parts[0]) + (parts.Length == 2 ? "?" + parts[1] : "")));
                    }
                    var res = await Http.Many(urls, CONC, 3);
                    foreach (var (p, url) in urls)
                    {
                        var r = res[p]; var old = queries.GetValueOrDefault(p, p);
                        if (r.Status == 0) { failures.Add(new JsonArray(old, "error")); continue; }
                        var finalPath = SitePath(r.Url, origin, hosts);
                        var finalQ = QueryPathOf(r.Url, origin, hosts);
                        var finalOld = finalQ != null ? finalQ.From : finalPath;
                        if (finalOld != old)
                        {
                            redirects.Add(new JsonArray(old, Or(finalOld, r.Url), 301));
                            if (finalQ != null) EnqueueQuery(finalQ); else Enqueue(finalPath);
                            continue;
                        }
                        if (!r.Ok) { failures.Add(new JsonArray(old, r.Status)); continue; }
                        if (!r.Header("content-type").Contains("text/html")) continue;
                        var file = Hash36(p) + ".html";
                        WriteBytes(ws.Raw + "/" + file, r.Body);
                        pages[p] = file;
                        if (!SAMPLE)
                        {
                            foreach (Match m in R(@"(?:href|src)=[""']([^""'#]+)[^""']*[""']").Matches(r.Text))
                            {
                                var raw = m.Groups[1].Value.Replace("&amp;", "&");
                                if (!raw.Contains('?')) Enqueue(SitePath(raw, url, hosts));
                                else if (QueryPathOf(raw, url, hosts) is { } q) EnqueueQuery(q);
                                else Enqueue(SitePath(raw, url, hosts));
                            }
                        }
                        if (++done % 50 == 0) Log($"crawled {done}, queued {queue.Count}, seen {seen.Count}");
                    }
                }
            }
            string MainText(string file)
            {
                var d = Dom(File.ReadAllText(ws.Raw + "/" + file));
                foreach (var n in Qsa(d, "script, style, noscript, form")) n.Remove();
                var refs = new List<string>();
                foreach (var n in Qsa(d, "img[src], img[data-src], source[srcset], a[href], iframe[src], video[src]"))
                    foreach (var k in new[] { "src", "data-src", "srcset", "href" }) if (n.HasAttribute(k)) refs.Add(Rx(n.GetAttribute(k)!, @"\?[^\s,]*", ""));
                refs = [.. refs.OrderBy(x => x, ByteOrder.I)];
                return Trim(CollapseU(Text(d.Body))) + "\n" + string.Join("\n", refs.Distinct());
            }
            foreach (var (to, from) in queries.ToList())
            {
                var b = from.Split('?')[0];
                if (!pages.ContainsKey(to)) continue;
                if (pages.ContainsKey(b) && MainText(pages[to]) == MainText(pages[b])) { aliases[from] = b; pages.Remove(to); queries.Remove(to); }
            }
            foreach (var to in queries.Keys.ToList()) if (!pages.ContainsKey(to)) queries.Remove(to);
            crawl = new JsonObject { ["pages"] = MapNode(pages), ["queries"] = new JsonArray(), ["aliases"] = MapNode(aliases), ["redirects"] = redirects, ["failures"] = failures };
            if (sampleSpec != null) crawl["sample"] = sampleSpec;
            crawl["queries"] = MapNode(queries);
            crawl["truncated"] = truncated;
            if (truncated > 0) Log($"WARNING: crawl stopped at --max-pages {MAX}: {truncated} more URLs were found and NOT exported — rerun with a higher --max-pages");
            WriteJson(crawlFile, crawl);
        }
        var crawlPages = StrMap(crawl["pages"]);
        var pagePaths = crawlPages.Keys.ToList();
        var crawlRedirects = Json.Vals(crawl["redirects"]).ToList();
        var crawlFailures = Json.Vals(crawl["failures"]).ToList();
        var queryOld = StrMap(crawl["queries"]);
        Log($"crawl: {pagePaths.Count} pages ({queryOld.Count} from query URLs), {crawlRedirects.Count} redirects, {crawlFailures.Count} failures");
        bool isSample = Json.Truthy(crawl["sample"]);

        // ---------- 3. Split every page ----------
        var shells = new JsonObject(); var fragments = new JsonObject();
        var queryTarget = new OrderedDictionary<string, string>();
        foreach (var (to, from) in queryOld) queryTarget[from] = to;
        foreach (var (from, b) in StrMap(crawl["aliases"])) queryTarget[from] = b;
        foreach (var rd in crawlRedirects)
        {
            var from = Json.Str(Json.At0(rd, 0)) ?? ""; var to = Json.Str(Json.At0(rd, 1)) ?? "";
            if (from.Contains('?') && to.StartsWith('/')) queryTarget[from] = to;
        }
        string? ResolveQuery(string from)
        {
            var t = queryTarget.GetValueOrDefault(from);
            if (!Falsy(t) && t!.Contains('?')) t = queryTarget.GetValueOrDefault(t);
            return !Falsy(t) && !t!.Contains('?') ? t : null;
        }
        // PHP parses with scripting OFF; every <noscript> is swapped for an inert <template> placeholder before parsing
        // and restored when writing (see export.php)
        var noscripts = new Dictionary<string, string>();
        string HideNoscript(string html) => R(@"(<script\b.*?</script>)|(<noscript\b[^>]*>.*?</noscript>)", RegexOptions.IgnoreCase | RegexOptions.Singleline).Replace(html, m =>
        {
            if (m.Groups[1].Success && m.Groups[1].Value != "") return m.Groups[1].Value;
            var id = Hash36(m.Groups[2].Value);
            noscripts[id] = m.Groups[2].Value;
            return "<template data-wp2cf-ns=\"" + id + "\"></template>";
        });
        string RestoreNoscript(string html)
        {
            if (html.Contains(" space=\"")) html = Rx(html, @"(<(?:svg|text|tspan|style|script|pre)\b[^>]*?)\sspace=""(preserve|default)""", "$1 xml:space=\"$2\"", RegexOptions.IgnoreCase);
            if (!html.Contains("data-wp2cf-ns=")) return html;
            return R(@"<template data-wp2cf-ns=""([a-z0-9]+)""></template>").Replace(html, m => noscripts.GetValueOrDefault(m.Groups[1].Value, ""));
        }
        string ReadRaw(string p) => HideNoscript(File.ReadAllText(ws.Raw + "/" + crawlPages[p]));
        string? Frag(string html)
        {
            var h = Trim(Relativize(RestoreNoscript(html), hosts));
            if (h == "") return null;
            var id = Hash36(h);
            if (!fragments.ContainsKey(id)) fragments[id] = h;
            assets.Collect(h);
            return id;
        }
        string EncOld(string p) => origin + EncPath(queryOld.GetValueOrDefault(p, p).Split('?')[0]);

        Prep Prepare(string p)
        {
            var doc = Dom(ReadRaw(p));
            foreach (var n in Qsa(doc, StripSel)) n.Remove();
            var forms = new List<string>();
            foreach (var f in Qsa(doc, "form"))
            {
                var kind = (Matches(f, ".search-form, [role=search]") || Qsa(f, "input[name=s]").Count > 0) ? "search" : (Matches(f, ".comment-form, #commentform") ? "comment" : "form");
                if (kind == "comment") { (Closest(f, "#respond, .comment-respond") ?? f).Remove(); continue; }
                if (kind != "search") foreach (var hd in Qsa(f, "input[type=hidden]")) hd.Remove();
                forms.Add(kind + ":" + SubstrBytes(Or(f.GetAttribute("id"), Or(f.GetAttribute("class"), Or(f.GetAttribute("action"), ""))) ?? "", 60));
                f.SetAttribute("data-wp2cf-form", kind);
            }
            var pageUrl = EncOld(p);
            foreach (var el in Qsa(doc, "a[href*=\"?\"]"))
            {
                var href = el.GetAttribute("href")!;
                var q = QueryPathOf(href.Replace("&amp;", "&"), pageUrl, hosts);
                var t = q != null ? ResolveQuery(q.From) : null;
                if (t != null) { var r = ResolveUrl(href, pageUrl); el.SetAttribute("href", t + (r?.Fragment != null ? "#" + r.Fragment : "")); }
            }
            foreach (var n in Qsa(doc, "[data-nonce], [data-wp-nonce]")) { n.RemoveAttribute("data-nonce"); n.RemoveAttribute("data-wp-nonce"); }
            var seo = string.Join("\n", Qsa(doc, SeoSel).Select(Outer));
            var title = Trim(Text(Qs(doc, "head title")));
            foreach (var n in Qsa(doc, SeoSel)) n.Remove();
            string? Keep(IElement el)
            {
                if (el.LocalName == "script")
                {
                    var src = el.GetAttribute("src");
                    if (Has(Or(src, (el.GetAttribute("id") ?? "") + " " + SubstrBytes(Text(el), 300))!, DropScript, RegexOptions.IgnoreCase)) return null;
                }
                return Frag(Outer(el));
            }
            var head = new List<string>();
            if (doc.Head != null) foreach (var c in Kids(doc.Head)) if (Matches(c, HeadKeep)) { var id = Keep(c); if (!Falsy(id)) head.Add(id!); }
            var foot = new List<string>();
            foreach (var el in Qsa(doc, "body script, body style, body link[rel=stylesheet]"))
            {
                if (Matches(el, "script[type=\"application/ld+json\"]")) continue;
                var id = Keep(el); if (!Falsy(id)) foot.Add(id!);
                el.Remove();
            }
            var m = meta.GetValueOrDefault(p);
            var pageTitle = Or(m != null ? TextOfHtml(Sn(m, "title", "rendered") ?? "") : "", Trim(Text(Qs(doc, "h1"))))!;
            return new Prep { Doc = doc, Seo = seo, Title = title, Head = head, Foot = foot, Forms = forms, PageTitle = pageTitle,
                BodyClass = Trim(Collapse(doc.Body?.GetAttribute("class") ?? "")), Lang = Or(doc.DocumentElement?.GetAttribute("lang"), null) };
        }

        string Normalize(string html, string? title)
        {
            var o = Relativize(html, hosts);
            o = Rx(o, NavState, "");
            o = Rx(o, @"\s+aria-current=""page""", "");
            o = Rx(o, @"class=""([^""]*)""", m => "class=\"" + Trim(Collapse(m.Groups[1].Value)) + "\"");
            o = Rx(o, @"\b(postid|page-id|post|term|category-id|tag-id|author-id)-\d+\b", "$1-0");
            if (!Falsy(title) && MbStrlen(title!) > 3)
            {
                var vs = new[] { title!, EscHtml(title!), EscHtml(title!).Replace("\"", "&quot;"), title!.Replace("'", "&#8217;").Replace("–", "&#8211;"), EscHtml(title!).Replace("'", "&#8217;").Replace("–", "&#8211;") }.Distinct();
                foreach (var v in vs) o = o.Replace(">" + v + "<", "><!--WP2CF-TITLE--><");
            }
            return o;
        }
        string OwnTextN(IElement e) => Trim(Collapse(OwnText(e)));
        void DiffPaths(Prep A, IElement x, Prep B, IElement y, List<Step> pth, List<List<Step>> output)
        {
            string Html(IElement e) => e.LocalName == "body" ? Inner(e) : Outer(e);
            if (Normalize(Html(x), A.PageTitle) == Normalize(Html(y), B.PageTitle)) return;
            bool top = pth.Count == 0;
            if (!top && (OwnTextN(x) != OwnTextN(y) || Normalize(AttrsJson(x), A.PageTitle) != Normalize(AttrsJson(y), B.PageTitle))) { output.Add(pth); return; }
            var ca = Kids(x); var cb = Kids(y);
            var pairs = AlignKids(ca, cb);
            if (pairs.Count == 0) { output.Add(pth); return; }
            if (!top && pairs.Count < Math.Max(ca.Count, cb.Count) / 2.0) { output.Add(pth); return; }
            foreach (var (i, j) in pairs) DiffPaths(A, ca[i], B, cb[j], [.. pth, StepOf(ca[i])], output);
        }
        List<Step> Lca(List<List<Step>> paths)
        {
            var acc = paths[0];
            foreach (var p in paths.Skip(1)) { int i = 0; while (i < acc.Count && i < p.Count && acc[i] == p[i]) i++; acc = acc.Take(i).ToList(); }
            return acc;
        }
        IElement MainFallback(IDocument d)
        {
            foreach (var sel in new[] { "main", "[role=main]", "#main", "#primary", ".site-main", "#content", ".content-area" })
            {
                var el = Qs(d, sel);
                if (el != null && Closest(el, "header, footer, nav") == null) return el;
            }
            return d.Body!;
        }
        IElement? NodeAt(IDocument d, List<Step> pth)
        {
            IElement? cur = d.Body;
            foreach (var (s, n) in pth)
            {
                var m = Kids(cur!).Where(x => Sig(x) == s).ToList();
                cur = n < m.Count ? m[n] : null;
                if (cur == null) return null;
            }
            return cur;
        }
        string TemplateKey(string cls) => string.Join(' ', cls.Split(' ').Where(x => Has(x, TemplateClass)).OrderBy(x => x, ByteOrder.I));
        var groups = new OrderedDictionary<string, List<string>>();
        foreach (var p in pagePaths)
        {
            var m = R(@"<body[^>]*class=[""']([^""']*)[""']").Match(ReadRaw(p));
            var k = TemplateKey(Trim(Collapse(m.Success ? m.Groups[1].Value : "")));
            if (!groups.TryGetValue(k, out var l)) groups[k] = l = [];
            l.Add(p);
        }
        var rootPath = new Dictionary<string, List<Step>?>();
        foreach (var (k, ps) in groups)
        {
            if (ps.Count < 2) { rootPath[k] = null; continue; }
            var picks = new[] { ps[0], ps[ps.Count / 2], ps[^1] }.Distinct().ToList();
            var S = picks.Select(Prepare).ToList();
            var diffs = new List<List<Step>>();
            for (int i = 1; i < S.Count; i++) DiffPaths(S[0], S[0].Doc!.Body!, S[i], S[i].Doc!.Body!, [], diffs);
            rootPath[k] = diffs.Count > 0 ? Lca(diffs) : null;
        }

        var refs = Json.Strings(Json.At(crawl, "sample", "references")).ToHashSet();
        var pagesOut = new OrderedDictionary<string, Prep>();
        foreach (var (k, ps) in groups)
            foreach (var p in ps)
            {
                if (refs.Contains(p)) continue;
                var P = Prepare(p);
                var doc = P.Doc!;
                var rp = rootPath[k];
                var node = rp is { Count: > 0 } ? NodeAt(doc, rp) : null;
                node ??= MainFallback(doc);
                string? shellId = null; string body;
                if (node == doc.Body) body = Inner(doc.Body!);
                else
                {
                    body = Outer(node);
                    node.Parent!.ReplaceChild(doc.CreateComment("WP2CF-CONTENT"), node);
                    var parts = Normalize(Inner(doc.Body!), P.PageTitle).Split("<!--WP2CF-CONTENT-->", 2);
                    var before = parts[0]; var after = parts.Length > 1 ? parts[1] : "";
                    shellId = Hash36(before + after);
                    if (!shells.ContainsKey(shellId)) { shells[shellId] = new JsonObject { ["before"] = before, ["after"] = after, ["sample"] = p }; assets.Collect(before + after, EncOld(p)); }
                }
                body = Relativize(body, hosts);
                assets.Collect(body, EncOld(p));
                P.Doc = null; P.Body = body; P.ShellId = shellId;
                pagesOut[p] = P;
            }

        // ---------- 4. Write content ----------
        var pagesDir = ws.Content + "/pages";
        if (Directory.Exists(pagesDir)) Directory.Delete(pagesDir, true);
        var migrated = new HashSet<string>();
        foreach (var p in pagesOut.Keys) migrated.Add(Or(p.TrimEnd('/'), "/")!);
        string ToOrigin(string html)
        {
            if (!isSample) return html;
            return R(@"(href=[""'])(/(?!/)[^""'#?]*)").Replace(html, m =>
            {
                var d = RawUrlDecode(m.Groups[2].Value);
                return assets.IsAsset(d) || migrated.Contains(Or(d.TrimEnd('/'), "/")!) ? m.Value : m.Groups[1].Value + origin + m.Groups[2].Value;
            });
        }
        foreach (var (_, sh) in shells) { sh!["before"] = ToOrigin(RestoreNoscript(Sx(sh, "before"))); sh["after"] = ToOrigin(RestoreNoscript(Sx(sh, "after"))); }
        foreach (var c in pagesOut.Values) { c.Body = ToOrigin(RestoreNoscript(c.Body)); c.Seo = RestoreNoscript(c.Seo); }
        foreach (var (_, sh) in shells) assets.Collect(Sx(sh, "before") + Sx(sh, "after"), EncOld(Sn(sh, "sample") ?? "/"));
        foreach (var (p, c) in pagesOut) assets.Collect(c.Body, EncOld(p));
        Dictionary<string, string?> Column(JsonNode? list)
        {
            var d = new Dictionary<string, string?>();
            foreach (var t in Json.Vals(list)) d[Json.Str(Json.At(t, "id")) ?? ""] = Json.Str(Json.At(t, "slug"));
            return d;
        }
        var catById = Column(terms["categories"]); var tagById = Column(terms["tags"]); var userById = Column(terms["authors"]);
        var usedFiles = new HashSet<string>();
        string FileFor(string p)
        {
            var name = Or(Trim(p, "/"), "index")!;
            var tr = name;
            for (int n = 2; usedFiles.Contains(AsciiLower(tr)); n++) tr = $"{name}~{n}";
            usedFiles.Add(AsciiLower(tr));
            return ws.Content + "/pages/" + tr + ".html";
        }
        string KindOf(string cls)
        {
            bool h(string w) => Has(cls, @"\b" + w + @"\b");
            return h("single-post") ? "post" : (h("page") && !h("archive") && !h("blog") ? "page"
                : (h("category") ? "category" : (h("tag") ? "tag" : (h("author") ? "author" : (h("date") ? "date" : (h("home") || h("blog") ? "home" : (h("archive") ? "archive" : (h("single") ? "single" : "other"))))))));
        }
        var aliasesByBase = new OrderedDictionary<string, JsonObject>();
        foreach (var from in queryTarget.Keys)
        {
            var parts = from.Split('?', 2); var b = parts[0]; var key = parts.Length > 1 ? parts[1] : "";
            var t = ResolveQuery(from);
            if (!Falsy(t) && t != b) { if (!aliasesByBase.TryGetValue(b, out var o)) aliasesByBase[b] = o = []; o[key] = t; }
        }
        var index = new List<JsonObject>();
        JsonNode? Tax(JsonObject? m, string k, Dictionary<string, string?> by)
        {
            if (!HasValue(m, k)) return null;
            var arr = new JsonArray();
            foreach (var i in Json.Vals(m![k])) if (by.GetValueOrDefault(Json.Str(i) ?? "") is { } s && !Falsy(s)) arr.Add(s);
            return arr;
        }
        foreach (var (p, c) in pagesOut)
        {
            var m = meta.GetValueOrDefault(p);
            JsonNode? NZ(string k) => HasValue(m, k) ? Json.C(m![k]) : null;
            var fm = new JsonObject
            {
                ["permalink"] = p,
                ["kind"] = m != null ? Json.C(m["type"]) : KindOf(c.BodyClass),
                ["title"] = Or(c.PageTitle, c.Title),
                ["id"] = m != null ? Json.C(m["id"]) : null,
                ["date"] = HasValue(m, "date_gmt") ? Sx(m, "date_gmt") + "Z" : null,
                ["modified"] = HasValue(m, "modified_gmt") ? Sx(m, "modified_gmt") + "Z" : null,
                ["author"] = HasValue(m, "author") ? userById.GetValueOrDefault(Sx(m, "author")) : null,
                ["categories"] = Tax(m, "categories", catById),
                ["tags"] = Tax(m, "tags", tagById),
                ["excerpt"] = HasValue(m, "excerpt") ? MbSubstr(TextOfHtml(Sn(m, "excerpt", "rendered") ?? ""), 400) : null,
                ["featuredImage"] = HasValue(m, "featured_media") ? mediaById.GetValueOrDefault(Sx(m, "featured_media")) : null,
                ["parent"] = NZ("parent"),
                ["menuOrder"] = NZ("menu_order"),
                ["forms"] = c.Forms.Count > 0 ? Json.StrArr(c.Forms) : null,
                ["queryOf"] = queryOld.GetValueOrDefault(p),
                ["queryAliases"] = aliasesByBase.TryGetValue(p, out var qa) ? qa.DeepClone() : null,
                ["lang"] = c.Lang,
                ["bodyClass"] = c.BodyClass,
                ["shell"] = c.ShellId,
                ["fullBody"] = c.ShellId == null ? true : null,
                ["head"] = Json.StrArr(c.Head), ["foot"] = Json.StrArr(c.Foot),
                ["seo"] = Or(c.Seo, null),
            };
            WriteFile(FileFor(p), Frontmatter(fm, c.Body));
            index.Add(new JsonObject { ["permalink"] = p, ["kind"] = Json.C(fm["kind"]), ["title"] = Json.C(fm["title"]), ["date"] = Json.C(fm["date"]), ["forms"] = c.Forms.Count, ["shell"] = c.ShellId });
        }
        WriteJson(ws.Data + "/shells.json", shells);
        WriteJson(ws.Data + "/fragments.json", fragments);
        WriteJson(ws.Data + "/taxonomies.json", terms);
        WriteJson(ws.Data + "/site.json", new JsonObject { ["name"] = Json.C(Json.At(survey, "name")), ["description"] = Json.C(Json.At(survey, "description")), ["origin"] = origin, ["lang"] = Json.C(Json.At(survey, "lang")), ["basePath"] = basePath, ["exportedAt"] = Gmdate() });
        index = [.. index.OrderBy(x => Sx(x, "permalink"), ByteOrder.I)];
        WriteJson(ws.Root + "/migration/index.json", new JsonArray([.. index]));
        WriteJson(ws.Root + "/migration/redirects.json", Json.C(crawl["redirects"]));
        WriteJson(ws.Root + "/migration/failures.json", Json.C(crawl["failures"]));

        // ---------- 5. Assets ----------
        Log($"downloading assets ({assets.Queue.Count} queued)…");
        await assets.Flush();
        WriteJson(ws.Root + "/migration/assets.json", new JsonObject { ["summary"] = assets.Summary(), ["problems"] = assets.Problems() });
        var kinds = new JsonObject();
        foreach (var i in index) { var k = Sx(i, "kind"); kinds[k] = (Json.Long(kinds[k]) ?? 0) + 1; }
        var result = new JsonObject
        {
            ["pages"] = pagesOut.Count, ["kinds"] = kinds, ["templates"] = groups.Count,
            ["shells"] = shells.Count, ["fragments"] = fragments.Count,
            ["redirects"] = crawlRedirects.Count, ["failures"] = crawlFailures.Count,
            ["queryPages"] = queryOld.Keys.Count(p => pagesOut.ContainsKey(p)),
            ["crawlTruncated"] = Json.C(crawl["truncated"]) ?? 0,
            ["restItemsNotCrawled"] = isSample ? 0 : meta.Keys.Count(p => !pagesOut.ContainsKey(p)),
            ["sample"] = Json.C(Json.At(crawl, "sample", "targets")),
            ["assets"] = assets.Summary(), ["pagesWithForms"] = index.Count(i => Json.Truthy(i["forms"])),
        };
        WriteJson(ws.Root + "/migration/export.json", result);
        Print(result);
        return 0;
    }
}
