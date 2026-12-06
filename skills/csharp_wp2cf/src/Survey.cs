using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using static Wp2cf.P;
namespace Wp2cf;

static partial class Pipeline
{
    record Response(string Url,int Status,byte[] Bytes,Dictionary<string,string> Headers,bool Large=false)
    {
        public bool Ok => Status is >=200 and <300;
        public string Text => Utf8.GetString(Bytes);
        public JsonNode? Data {get {try{return Ok?JsonNode.Parse(Bytes):null;}catch(System.Text.Json.JsonException){return null;}}}
    }
    static readonly HttpClient Client = new(new HttpClientHandler { AutomaticDecompression=DecompressionMethods.All, MaxAutomaticRedirections=10, UseCookies=false }) { Timeout=Timeout.InfiniteTimeSpan };
    static async Task<Response> Fetch(string url,int tries=2,bool asset=false,bool json=false)
    {
        for(int i=1;;i++)
        {
            try
            {
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                using var req=new HttpRequestMessage(HttpMethod.Get,url);
                req.Headers.UserAgent.ParseAdd(UA);
                if(json) req.Headers.Accept.ParseAdd("application/json");
                using var r=await Client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
                var status=(int)r.StatusCode;
                if(i<tries && (status==429 || status>=500)){ await Task.Delay(i*350);continue; }
                var headers=r.Headers.Concat(r.Content.Headers).GroupBy(x=>x.Key,StringComparer.OrdinalIgnoreCase).ToDictionary(g=>g.Key,g=>string.Join(", ",g.SelectMany(x=>x.Value)),StringComparer.OrdinalIgnoreCase);
                var final=r.RequestMessage?.RequestUri?.AbsoluteUri ?? url;
                if(!r.IsSuccessStatusCode) return new(final,status,[],headers);
                const int max=25*1024*1024;
                if(r.Content.Headers.ContentLength>max) return new(final,status,[],headers,true);
                using var stream=await r.Content.ReadAsStreamAsync(deadline.Token);
                using var data=new MemoryStream();
                var buf=new byte[32768];
                int n;
                while((n=await stream.ReadAsync(buf,deadline.Token))>0)
                {
                    if(data.Length+n>max)return new(final,status,[],headers,true);
                    data.Write(buf,0,n);
                }
                if(asset && data.Length==0 && i<tries)continue;
                return new(final,status,data.ToArray(),headers);
            }
            catch(Exception e) when(e is HttpRequestException or IOException or OperationCanceledException or UriFormatException)
            {
                if(i>=tries)return new(url,0,[],new());
                await Task.Delay(i*300);
            }
        }
    }
    static async Task<T[]> Batch<T>(IEnumerable<string> paths,int concurrency,Func<string,Task<T>> fn)
    {
        using var gate=new SemaphoreSlim(concurrency);
        return await Task.WhenAll(paths.Select(async p=>{await gate.WaitAsync();try{return await fn(p);}finally{gate.Release();}}));
    }
    static IDocument Dom(string html) => new HtmlParser(new HtmlParserOptions { IsScripting=true }).ParseDocument(html);
    static string UrlInput(string input) => Has(input,"^https?://",RegexOptions.IgnoreCase)?input:"https://"+input;
    static string RestUrl(string rest,string origin,string route,string query="") => rest.Contains("rest_route=")
        ? origin+"/?rest_route="+route+(query==""?"":"&"+query) : rest.TrimEnd('/')+route+(query==""?"":"?"+query);
    static async Task<int> Survey(string input,Ws w)
    {
        var home=await Fetch(UrlInput(input));
        if(!home.Ok || home.Large)throw Fail($"homepage unavailable (HTTP {home.Status})");
        var origin=new Uri(home.Url).GetLeftPart(UriPartial.Authority);
        var hosts=SiteHosts(origin);
        var html=home.Text;
        var doc=Dom(html);
        string? A(string selector,string attr)=>doc.QuerySelector(selector)?.GetAttribute(attr);
        string? api=A("link[rel=\"https://api.w.org/\"]","href"), rest=null;
        JsonNode? root=null;
        foreach(var candidate in new[]{api == null ? null : new Uri(new Uri(home.Url),api).AbsoluteUri,origin+"/wp-json/",origin+"/?rest_route=/"}.Where(x=>x!=null).Distinct())
        {
            if(SitePath(candidate,origin,hosts)==null)continue;
            var d=(await Fetch(candidate!,json:true)).Data;
            if(Json.At(d,"namespaces")!=null){root=d;rest=candidate;break;}
        }
        var gen=A("meta[name=generator]","content")??"";
        var namespaces=Json.Strings(Json.At(root,"namespaces"));
        bool AssetSignal(string part)=>doc.QuerySelectorAll("[src], [href]").Any(n=>SitePath(n.GetAttribute("src")??n.GetAttribute("href"),home.Url,hosts)?.Contains(part)==true);
        (string Label,string Weight,bool Found)[] signals=[
            ("WordPress REST API (wp/v2) answers","strong",namespaces.Contains("wp/v2")),
            ("Generator says WordPress","strong",Has(gen,@"^WordPress\b",RegexOptions.IgnoreCase)),
            ("REST discovery link","strong",api!=null || home.Headers.GetValueOrDefault("link","").Contains("api.w.org")),
            ("/wp-content/ assets","medium",AssetSignal("/wp-content/")),
            ("/wp-includes/ assets","medium",AssetSignal("/wp-includes/")),
            ("RSD or X-Pingback","medium",html.Contains("xmlrpc.php")||home.Headers.ContainsKey("x-pingback")),
            ("WordPress emoji or block scripts","medium",Has(html,"wp-emoji-release|wp-block-library|wpemojiSettings"))];
        var wp=signals.Any(x=>x.Found&&x.Weight=="strong")||signals.Count(x=>x.Found&&x.Weight=="medium")>=2;
        var hints=new List<string>();
        if(gen!=""&&!signals[1].Found)hints.Add("generator: "+gen);
        foreach(var (label,re) in new (string,string)[]{("Shopify","cdn.shopify.com"),("Wix","wixstatic.com"),("Squarespace","static1.squarespace.com"),("Next.js","/_next/static/"),("Astro","/_astro/"),("Webflow","data-wf-site"),("Drupal","Drupal.settings")})
            if(html.Contains(re))hints.Add(label);
        var survey=new JsonObject {
            ["input"]=input,["homeUrl"]=home.Url,["origin"]=origin,["surveyedAt"]=Gmdate(),["isWordPress"]=wp,
            ["wordpressCheck"]=new JsonObject {
                ["isWordPress"]=wp,["rule"]="WordPress if at least 1 strong signal or 2 medium signals",
                ["signals"]=new JsonArray(signals.Select(s=>(JsonNode)new JsonObject{["signal"]=s.Label,["weight"]=s.Weight,["found"]=s.Found}).ToArray()),
                ["otherPlatformHints"]=Json.StrArr(hints),["finalUrl"]=home.Url,["status"]=home.Status,
                ["server"]=home.Headers.GetValueOrDefault("server"),["poweredBy"]=home.Headers.GetValueOrDefault("x-powered-by")
            }
        };
        if(!wp){WriteJson(w.Survey,survey);Print(survey);Log($"{origin} is not WordPress. See {w.Survey}");return 3;}
        var types=new JsonArray();
        var counts=new JsonObject();
        string? samplePost=null;
        if(rest!=null)
        {
            var d=(await Fetch(RestUrl(rest,origin,"/wp/v2/types"),json:true)).Data;
            string[] skip=["attachment","wp_block","wp_template","wp_template_part","wp_navigation","wp_font_family","wp_font_face","wp_global_styles","nav_menu_item"];
            foreach(var t in Json.Vals(d))if(!skip.Contains(Sx(t,"slug"))&&HasValue(t,"rest_base"))
                types.Add(new JsonObject{["slug"]=Sx(t,"slug"),["rest_base"]=Sx(t,"rest_base"),["name"]=Sx(t,"name"),["hierarchical"]=Json.C(Json.At(t,"hierarchical"))??JsonValue.Create(false),["viewable"]=Json.C(Json.At(t,"viewable"))??JsonValue.Create(true)});
            if(d==null)foreach(var (slug,baseName) in new[]{("post","posts"),("page","pages")})types.Add(new JsonObject{["slug"]=slug,["rest_base"]=baseName});
            var routes=types.Select(t=>Sx(t,"rest_base")).Concat(["categories","tags","users","media","comments"]).Distinct();
            foreach(var (route,r) in await Batch(routes,4,async route=>(route,await Fetch(RestUrl(rest,origin,"/wp/v2/"+route,"per_page=1"),1,json:true))))
                counts[route]=r.Ok ? JsonValue.Create(int.TryParse(r.Headers.GetValueOrDefault("x-wp-total"),out var n)?n:-1) : new JsonObject{["error"]=r.Status};
            samplePost=Json.Str(Json.At(Json.Vals((await Fetch(RestUrl(rest,origin,"/wp/v2/posts","per_page=1&_fields=link"),json:true)).Data).FirstOrDefault(),"link"));
        }
        var maps=new List<string>();var seen=new HashSet<string>();var paths=new SortedSet<string>(StringComparer.Ordinal);var queries=new SortedSet<string>(StringComparer.Ordinal);
        async Task Sitemap(string url,int depth)
        {
            if(depth>3||SitePath(url,origin,hosts)==null||!seen.Add(url))return;
            var r=await Fetch(url);
            if(!r.Ok||!Has(r.Text,"<(urlset|sitemapindex)"))return;
            maps.Add(url);
            foreach(Match m in R(@"<loc>\s*(?:<!\[CDATA\[)?\s*([^<\]]+?)\s*(?:\]\]>)?\s*</loc>").Matches(r.Text))
            {
                var loc=WebUtility.HtmlDecode(m.Groups[1].Value);
                if(r.Text.Contains("<sitemapindex"))await Sitemap(loc,depth+1);
                else if(QueryPathOf(loc,origin,hosts) is {} q)queries.Add(q.From);
                else if(SitePath(loc,origin,hosts) is {} p)paths.Add(p);
            }
        }
        var robots=await Fetch(origin+"/robots.txt");
        foreach(var u in R(@"^sitemap:\s*(\S+)",RegexOptions.IgnoreCase|RegexOptions.Multiline).Matches(robots.Text).Select(m=>m.Groups[1].Value)
            .Concat(new[]{"/wp-sitemap.xml","/sitemap_index.xml","/sitemap.xml"}.Select(p=>origin+p)))await Sitemap(u,0);
        var plugins=R("""/wp-content/plugins/([^/'"]+)/""").Matches(html).Select(m=>m.Groups[1].Value).Distinct().ToArray();
        var risks=new List<string>();
        if(rest==null)risks.Add("REST API disabled/blocked → fallback: crawl sitemap HTML (less metadata).");
        if(plugins.Contains("woocommerce")||types.Any(t=>Sx(t,"slug")=="product"))risks.Add("WooCommerce: cart/checkout/account cannot run on a static site.");
        if(doc.QuerySelector("form:not([role=search]):not(.search-form)")!=null)risks.Add("Homepage has a non-search <form> → needs a replacement.");
        if(doc.QuerySelector("form[role=search], form.search-form, input[name=s]")!=null)risks.Add("Site search (?s=) will not work statically.");
        foreach(var p in plugins.Where(p=>Has(p,"wpml|polylang|translatepress|elementor|revslider|LayerSlider|contact-form-7|wpforms|gravityforms|ninja-forms|fluentform")))risks.Add(p+": check dynamic features before launch.");
        var pageId=R(@"\bpage-id-(\d+)\b").Match(doc.Body?.ClassName??"");
        survey["hosts"]=Json.StrArr(hosts);survey["rest"]=rest;survey["namespaces"]=Json.StrArr(namespaces);
        survey["name"]=Json.Str(Json.At(root,"name"))??Or(A("meta[property=\"og:site_name\"]","content"),(doc.Title??"").Trim());
        survey["description"]=Sx(root,"description");survey["lang"]=Or(A("html","lang"),"en");survey["generator"]=gen;
        survey["seoPlugin"]=namespaces.FirstOrDefault(s=>Has(s,"yoast|rankmath|aioseo|seopress",RegexOptions.IgnoreCase));
        survey["types"]=types;survey["counts"]=counts;survey["samplePost"]=samplePost;survey["permalinkHint"]=ParseUrl(samplePost??"")?.Path;
        survey["frontPage"]=pageId.Success?new JsonObject{["type"]="page",["id"]=long.Parse(pageId.Groups[1].Value)}:new JsonObject{["type"]="posts"};
        survey["theme"]=Json.StrArr(R("""/wp-content/themes/([^/'"]+)/""").Matches(html).Select(m=>m.Groups[1].Value).Distinct());
        survey["plugins"]=Json.StrArr(plugins);survey["sitemap"]=new JsonObject{["source"]=maps.FirstOrDefault(),["sources"]=Json.StrArr(maps),["count"]=paths.Count};
        survey["sitemapPaths"]=Json.StrArr(paths);survey["sitemapQueries"]=Json.StrArr(queries);survey["risks"]=Json.StrArr(risks);
        WriteJson(w.Survey,survey);Print(survey);
        return 0;
    }
}
