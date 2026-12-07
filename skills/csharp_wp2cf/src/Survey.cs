// Step 1 — survey a public WordPress site (survey.php). Writes migration/survey.json. Exit 3 = not WordPress.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Wp2cf.P;
using static Wp2cf.H;
namespace Wp2cf;

static partial class Pipeline
{
    static async Task<int> Survey(string input, Ws ws)
    {
        var home = await Http.Get(input.StartsWith("http") ? input : "https://" + input, 2);
        if (home.Status == 0) throw Fail("homepage unreachable: " + home.Error);
        if (!home.Ok) throw Fail($"homepage HTTP {home.Status}");
        var u = ParseUrl(home.Url)!;
        var origin = u.Scheme + "://" + u.Host + (u.Port != null ? ":" + u.Port : "");
        var hosts = SiteHosts(origin);
        var html = home.Text;
        var doc = Dom(html);

        var apiLink = Attr(Qs(doc, "link[rel=\"https://api.w.org/\"]"), "href");
        string? rest = null; JsonNode? restRoot = null;
        foreach (var c in new[] { apiLink, origin + "/wp-json/", origin + "/?rest_route=/" }.Where(x => !Falsy(x)))
        {
            try { var (d, _) = await Http.Json(c!); if (d is JsonObject o && o["namespaces"] != null) { rest = c; restRoot = d; break; } } catch (HttpError) { }
        }

        // ---------- Is this WordPress? ----------
        var h = home.Headers;
        var gen = Attr(Qs(doc, "meta[name=generator]"), "content") ?? "";
        bool SameSite(string re)
        {
            foreach (Match m in R("(?:src|href)=[\"']([^\"']*" + re + "[^\"']*)[\"']", RegexOptions.IgnoreCase).Matches(html))
                if (SitePath(m.Groups[1].Value, origin, hosts) != null) return true;
            return false;
        }
        var nss = Json.Strings(Json.At(restRoot, "namespaces"));
        (string, string, bool)[] signals = [
            ("WordPress REST API (wp/v2) answers", "strong", rest != null && nss.Contains("wp/v2")),
            ("<meta name=\"generator\"> says WordPress", "strong", Has(gen, @"^WordPress\b", RegexOptions.IgnoreCase)),
            ("REST discovery link (rel=\"https://api.w.org/\") in HTML or Link header", "strong", apiLink != null || h.GetValueOrDefault("link", "").Contains("api.w.org")),
            ("/wp-content/ assets served from this site", "medium", SameSite("/wp-content/")),
            ("/wp-includes/ assets served from this site", "medium", SameSite("/wp-includes/")),
            ("RSD / xmlrpc.php link or X-Pingback header", "medium", Has(html, @"xmlrpc\.php", RegexOptions.IgnoreCase) || h.ContainsKey("x-pingback")),
            ("WordPress emoji / block library scripts", "medium", Has(html, "wp-emoji-release|wp-block-library|wpemojiSettings")),
        ];
        var isWp = signals.Any(s => s.Item2 == "strong" && s.Item3) || signals.Count(s => s.Item2 == "medium" && s.Item3) >= 2;
        var hints = new List<string>();
        foreach (var (name, re) in new (string, string)[] {
            ("Shopify", @"cdn\.shopify\.com|Shopify\.theme"), ("Wix", @"static\.wixstatic\.com|wix-code"), ("Squarespace", @"static1\.squarespace\.com|Squarespace"),
            ("Webflow", @"data-wf-site|webflow\.js|assets\.website-files\.com"), ("Drupal", @"/sites/default/files/|Drupal\.settings|drupal\.js"),
            ("Joomla", @"/media/jui/|/media/system/js/|content=""Joomla"), ("Ghost", @"ghost-(?:url|portal)|content=""Ghost"), ("Next.js", @"__NEXT_DATA__|/_next/static/"),
            ("Nuxt", @"__NUXT__|/_nuxt/"), ("Gatsby", "___gatsby"), ("Astro", "/_astro/"), ("Hugo", @"content=""Hugo"), ("Jekyll", @"content=""Jekyll"),
            ("Magento", @"/static/version\d+/frontend/|mage/cookies|""Magento_\w+/js/"), ("PrestaShop", @"var prestashop\b|/modules/ps_\w+/"), ("HubSpot CMS", @"/_hcms/|hubspotusercontent|hs-sites\.com"), ("Framer", @"framerusercontent\.com") })
            if (Has(html, re)) hints.Add(name);
        if (gen != "" && !Has(gen, @"^WordPress\b", RegexOptions.IgnoreCase)) hints.Insert(0, "generator: " + gen);
        var wpCheck = JObj(("isWordPress", isWp), ("rule", "WordPress if at least 1 strong signal or 2 medium signals"),
            ("signals", new JsonArray([.. signals.Select(s => (JsonNode)JObj(("signal", s.Item1), ("weight", s.Item2), ("found", s.Item3)))])),
            ("otherPlatformHints", Json.StrArr(hints.Distinct())),
            ("server", h.TryGetValue("server", out var sv) ? sv : null), ("poweredBy", h.TryGetValue("x-powered-by", out var pb) ? pb : null),
            ("finalUrl", home.Url), ("status", home.Status));
        if (isWp) Log("WordPress detected: " + string.Join("; ", signals.Where(s => s.Item3).Select(s => s.Item1)));
        else
        {
            WriteJson(ws.Survey, JObj(("input", input), ("homeUrl", home.Url), ("origin", origin), ("surveyedAt", Gmdate()), ("isWordPress", false), ("wordpressCheck", wpCheck)));
            var lines = new List<string> { "", $"wp2cf: {origin} is NOT a WordPress site — nothing was migrated.", "",
                $"  URL checked : {home.Url} (HTTP {home.Status})", "  Rule        : WordPress if at least 1 strong signal or 2 medium signals", "  Signals     :" };
            lines.AddRange(signals.Select(s => $"  [{(s.Item3 ? "x" : " ")}] {s.Item2,-6} {s.Item1}"));
            lines.Add("  Looks like  : " + (hints.Count > 0 ? string.Join(", ", hints.Distinct()) : "no known platform marker"));
            lines.Add("  Server      : " + (sv ?? "-") + (!Falsy(pb) ? " / " + pb : ""));
            lines.AddRange([$"  Report      : {ws.Survey}", "", "wp2cf only migrates WordPress sites. If this is WordPress behind a proxy or with these markers removed,",
                "check that the homepage HTML or /wp-json/ is reachable without login.", ""]);
            Console.Error.WriteLine(string.Join("\n", lines));
            Print(JObj(("isWordPress", false), ("wordpressCheck", wpCheck.DeepClone())));
            return 3;
        }

        string RestUrl(string route, string q = "") => rest!.Contains("rest_route=") ? $"{origin}/?rest_route={route}" + (q != "" ? "&" + q : "") : rest.TrimEnd('/') + route + (q != "" ? "?" + q : "");
        async Task<JsonNode> Total(string route)
        {
            var r = await Http.Get(RestUrl(route, "per_page=1"), 4, "application/json");
            if (!r.Ok) return JObj(("error", r.Status));
            return r.Headers.TryGetValue("x-wp-total", out var t) ? JsonValue.Create(PhpInt(t)) : JsonValue.Create(-1);
        }
        var counts = new JsonObject(); var types = new JsonArray();
        string[] skipTypes = ["attachment", "wp_block", "wp_template", "wp_template_part", "wp_navigation", "wp_font_family", "wp_font_face", "wp_global_styles", "nav_menu_item"];
        if (rest != null)
        {
            try
            {
                var (d, _) = await Http.Json(RestUrl("/wp/v2/types"));
                foreach (var t in Json.Vals(d))
                    if (!skipTypes.Contains(Sn(t, "slug")))
                        types.Add(JObj(("slug", Json.C(Json.At(t, "slug"))), ("rest_base", Json.C(Json.At(t, "rest_base"))), ("name", Json.C(Json.At(t, "name"))),
                            ("hierarchical", Json.C(Json.At(t, "hierarchical")) ?? false), ("viewable", Json.C(Json.At(t, "viewable")) ?? true)));
            }
            catch (HttpError) { types = [JObj(("slug", "post"), ("rest_base", "posts")), JObj(("slug", "page"), ("rest_base", "pages"))]; }
            foreach (var t in types) counts[Sx(t, "rest_base")] = await Total("/wp/v2/" + Sx(t, "rest_base"));
            foreach (var r in new[] { "categories", "tags", "users", "media", "comments" }) counts[r] = await Total("/wp/v2/" + r);
        }

        // Sitemaps (recursive)
        var sitemapUrls = new HashSet<string>(); var sitemapQueries = new HashSet<string>(); var sitemapFiles = new List<string>(); var seenSm = new HashSet<string>(); string? sitemapSource = null;
        var robots = await Http.Get(origin + "/robots.txt", 2);
        var smRoots = R(@"^sitemap:\s*(\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline).Matches(robots.Text).Select(m => m.Groups[1].Value)
            .Concat([origin + "/wp-sitemap.xml", origin + "/sitemap_index.xml", origin + "/sitemap.xml"]).ToList();
        async Task Walk(string url, int depth)
        {
            if (seenSm.Contains(url) || depth > 3) return;
            seenSm.Add(url);
            var r = await Http.Get(url, 2);
            var body = r.Text;
            if (!r.Ok || !Has(body, "<(urlset|sitemapindex)")) return;
            sitemapSource ??= url; if (!sitemapFiles.Contains(url)) sitemapFiles.Add(url);
            var locs = R(@"<loc>\s*(?:<!\[CDATA\[)?\s*([^<\]]+?)\s*(?:\]\]>)?\s*</loc>").Matches(body).Select(m => m.Groups[1].Value.Replace("&amp;", "&")).ToList();
            if (body.Contains("<sitemapindex")) foreach (var l in locs) await Walk(l, depth + 1);
            else foreach (var l in locs)
            {
                if (QueryPathOf(l, origin, hosts) is { } q) sitemapQueries.Add(q.From);
                else if (SitePath(l, origin, hosts) is { } p && !Falsy(p)) sitemapUrls.Add(p);
            }
        }
        foreach (var s in smRoots) await Walk(s, 0);

        List<string> Uniq(string re) => R(re).Matches(html).Select(m => m.Groups[1].Value).Distinct().ToList();
        var theme = Uniq(@"/wp-content/themes/([^/'""]+)/");
        var plugins = Uniq(@"/wp-content/plugins/([^/'""]+)/");
        var bodyClass = Attr(Qs(doc, "body"), "class") ?? "";
        var fp = R(@"\bpage-id-(\d+)\b").Match(bodyClass);
        long frontPageId = fp.Success ? PhpInt(fp.Groups[1].Value) : 0;
        string? samplePost = null;
        if (rest != null) { try { var (d, _) = await Http.Json(RestUrl("/wp/v2/posts", "per_page=1&_fields=link")); samplePost = Sn(d, "0", "link") ?? Json.Str(Json.At((d as JsonArray)?.FirstOrDefault(), "link")); } catch (HttpError) { } }

        var risks = new List<string>();
        if (rest == null) risks.Add("REST API disabled/blocked → fallback: crawl sitemap HTML (less metadata).");
        bool HasP(string p) => plugins.Any(x => x.Contains(p));
        if (HasP("woocommerce") || types.Any(t => Sn(t, "slug") == "product")) risks.Add("WooCommerce: cart/checkout/account cannot run on a static site. Catalog pages can be migrated; selling needs another platform.");
        foreach (var (p, n) in new[] { ("contact-form-7", "Contact Form 7"), ("wpforms", "WPForms"), ("gravityforms", "Gravity Forms"), ("ninja-forms", "Ninja Forms"), ("fluentform", "Fluent Forms"), ("elementor-pro", "Elementor Pro forms") })
            if (HasP(p)) risks.Add($"{n}: forms need a replacement endpoint (Worker / form service).");
        foreach (var f in Qsa(doc, "form"))
            if (!Has((Attr(f, "role") ?? "") + (Attr(f, "class") ?? "") + (Attr(f, "action") ?? ""), "search", RegexOptions.IgnoreCase)) { risks.Add("Homepage has a non-search <form> → needs a replacement."); break; }
        if (Qsa(doc, "form[role=search], form.search-form, input[name=s]").Count > 0) risks.Add("Site search (?s=) will not work statically → replaced by client-side search or removed.");
        if (HasP("wpml") || HasP("polylang") || HasP("translatepress")) risks.Add("Multilingual plugin detected → verify language URL prefixes and hreflang.");
        if (HasP("elementor")) risks.Add("Elementor: per-page CSS + frontend JS are carried over; check sliders/popups/animations visually.");
        if (HasP("revslider") || HasP("LayerSlider")) risks.Add("Slider plugin: JS-driven, check visually.");
        if (Json.IsInt(counts["comments"]) && Json.Long(counts["comments"]) > 0) risks.Add($"{Json.Long(counts["comments"])} public comments: kept as static HTML; new comments disabled.");
        if (Json.IsInt(counts["media"]) && Json.Long(counts["media"]) > 15000) risks.Add("Very large media library: Workers static assets max ~20k files per version — may need R2 for uploads.");

        var title = Qs(doc, "title");
        JsonNode? siteName = restRoot is JsonObject ro && ro.ContainsKey("name") && ro["name"] != null ? Json.C(ro["name"])
            : JV(Or(Attr(Qs(doc, "meta[property=\"og:site_name\"]"), "content"), Trim(Text(title)))!);
        string? seoPlugin = nss.FirstOrDefault(n => Has(n, "yoast|rankmath|aioseo|seopress", RegexOptions.IgnoreCase));
        var survey = JObj(("input", input), ("homeUrl", home.Url), ("origin", origin), ("hosts", Json.StrArr(hosts)), ("surveyedAt", Gmdate()),
            ("name", siteName), ("description", restRoot is JsonObject r2 && r2["description"] != null ? Json.C(r2["description"]) : ""),
            ("lang", Or(Attr(Qs(doc, "html"), "lang"), "en")), ("generator", Attr(Qs(doc, "meta[name=generator]"), "content")),
            ("isWordPress", true), ("wordpressCheck", wpCheck), ("rest", rest), ("namespaces", Json.C(Json.At(restRoot, "namespaces")) ?? new JsonArray()),
            ("seoPlugin", seoPlugin), ("types", types), ("counts", counts),
            ("frontPage", frontPageId != 0 ? JObj(("type", "page"), ("id", frontPageId)) : JObj(("type", "posts"))),
            ("samplePost", samplePost), ("permalinkHint", samplePost != null ? ParseUrl(samplePost)?.Path : null),
            ("theme", Json.StrArr(theme)), ("plugins", Json.StrArr(plugins)),
            ("sitemap", JObj(("source", sitemapSource), ("sources", Json.StrArr(sitemapFiles)), ("count", sitemapUrls.Count))),
            ("sitemapPaths", Json.StrArr(sitemapUrls.Order(ByteOrder.I))), ("sitemapQueries", Json.StrArr(sitemapQueries.Order(ByteOrder.I))),
            ("risks", Json.StrArr(risks)));
        WriteJson(ws.Survey, survey);
        Log($"surveyed {origin}: REST " + (rest != null ? "yes" : "NO") + ", " + Json.Enc(counts) + $", sitemap {sitemapUrls.Count} URLs, theme " + string.Join(',', theme));
        var shown = (JsonObject)survey.DeepClone(); shown["sitemapPaths"] = $"({sitemapUrls.Count} paths)";
        Print(shown);
        return 0;
    }

    /// <summary>(int)$s in PHP: leading integer digits, 0 if none.</summary>
    static long PhpInt(string? s)
    {
        var m = R(@"^[ \t\n\r\v\f]*([+-]?[0-9]+)").Match(s ?? "");
        return m.Success && long.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }
}
