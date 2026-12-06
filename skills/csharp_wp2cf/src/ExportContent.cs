using AngleSharp.Dom;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Wp2cf.P;
namespace Wp2cf;

static partial class Pipeline
{
    const string DropScript=@"wp-emoji|emoji-release|comment-reply|contact-form-7|wpcf7|recaptcha|grecaptcha|hcaptcha|turnstile|admin-bar|stats\.wp\.com|akismet|wpforms|gravityforms|gform|ninja-forms|fluentform|wp-api-fetch|wp\.apiFetch\.nonce|wpApiSettings|speculationrules|jetpack-stats|_stq\b";
    const string SeoSel="""head title, head meta[name=description], head meta[name=robots], head meta[name^="twitter:"], head meta[property^="og:"], head meta[property^="article:"], head link[rel=canonical], head link[rel=alternate][hreflang], head link[rel=prev], head link[rel=next], script[type="application/ld+json"]""";
    const string HeadKeep="""link[rel=stylesheet], link[rel=preload], link[rel=preconnect], link[rel=dns-prefetch], link[rel=icon], link[rel="shortcut icon"], link[rel=apple-touch-icon], link[rel=modulepreload], style, script, noscript, meta[name=viewport], meta[name=theme-color], meta[name="google-site-verification"], meta[name="facebook-domain-verification"]""";
    const string StripSel="""#wpadminbar, link[rel=EditURI], link[rel=wlwmanifest], link[rel=pingback], link[rel=shortlink], link[rel="https://api.w.org/"], link[rel=profile], meta[name=generator], link[type="application/json+oembed"], link[type="text/xml+oembed"], link[rel=alternate][type="application/rss+xml"], link[rel=alternate][type="application/atom+xml"]""";
    const string TemplateClass=@"^(home|blog|archive|category|tag|author|date|search|single|page|attachment|error404|single-[a-z-]+|page-template[\w-]*|post-type-archive[\w-]*|[\w-]*sidebar[\w-]*|elementor-template[\w-]*|elementor-page|wp-custom-logo|wp-embed-responsive)$";
    record Prepared(IDocument? Doc,string Seo,string Title,string PageTitle,string[] Head,string[] Foot,string[] Forms,string BodyClass,string? Lang);
    static string TextOf(string html)=>Dom(html).Body?.TextContent.Trim()??"";
    static string KindOf(string c)
    {
        bool H(string w)=>Has(c,@"\b"+w+@"\b");
        if(H("single-post"))return "post";
        if(H("page")&&!H("archive")&&!H("blog"))return "page";
        return new[]{"category","tag","author","date","home","blog","archive","single"}.FirstOrDefault(H) switch {"blog"=>"home",{} k=>k,_=>"other"};
    }
    static string Sig(IElement el)=>el.LocalName+"#"+Rx(el.Id??"",@"\d+","0")+"."+Rx(R(@"\s+").Split((el.ClassName??"").Trim())[0],@"\d+","0");
    static IEnumerable<(int,int)> Aligned(IElement[] a,IElement[] b)
    {
        var sa=a.Select(Sig).ToArray();var sb=b.Select(Sig).ToArray();
        if((long)a.Length*b.Length>1_000_000)yield break;
        var l=new int[a.Length+1,b.Length+1];
        for(int i=a.Length-1;i>=0;i--)for(int j=b.Length-1;j>=0;j--)
            l[i,j]=sa[i]==sb[j]?1+l[i+1,j+1]:Math.Max(l[i+1,j],l[i,j+1]);
        for(int i=0,j=0;i<a.Length&&j<b.Length;)
            if(sa[i]==sb[j])yield return(i++,j++);
            else if(l[i+1,j]>=l[i,j+1])i++;
            else j++;
    }
    static async Task<int> ExportContent(Ws w,JsonNode survey,JsonNode crawl,string basePath,Assets assets,Dictionary<string,JsonNode?> meta,JsonObject terms,Dictionary<string,string> media,int concurrency)
    {
        var origin=Sx(survey,"origin");var hosts=Json.Strings(Json.At(survey,"hosts"));
        var pages=StringMap(Json.At(crawl,"pages"));var queryOld=StringMap(Json.At(crawl,"queries"));
        var queryTarget=queryOld.ToDictionary(x=>x.Value,x=>x.Key);
        foreach(var (from,to) in StringMap(Json.At(crawl,"aliases")))queryTarget[from]=to;
        foreach(var pair in Json.Vals(Json.At(crawl,"redirects")).OfType<JsonArray>())
            if(pair.Count>=2&&Json.Str(pair[0]) is {} from&&from.Contains('?')&&Json.Str(pair[1]) is {} to&&to.StartsWith('/'))queryTarget[from]=to;
        string? Resolve(string from)
        {
            var t=queryTarget.GetValueOrDefault(from);
            if(t?.Contains('?')==true)t=queryTarget.GetValueOrDefault(t);
            return t?.Contains('?')==true?null:t;
        }
        var aliases=new Dictionary<string,JsonObject>();
        foreach(var from in queryTarget.Keys)
        {
            var parts=from.Split('?',2);var t=Resolve(from);
            if(t==null||t==parts[0]||parts.Length!=2)continue;
            if(!aliases.ContainsKey(parts[0]))aliases[parts[0]]=new JsonObject();
            aliases[parts[0]][parts[1]]=t;
        }
        var fragments=new JsonObject();var shells=new JsonObject();
        string PageUrl(string p)=>URLFor(origin,queryOld.GetValueOrDefault(p,p).Split('?')[0]);
        string Raw(string p)=>File.ReadAllText(Safe(w.Raw,pages[p]));
        string? Frag(IElement el,string p)
        {
            var src=el.GetAttribute("src");
            if(el.LocalName=="script"&&Has(Or(src,el.Id+" "+SubstrBytes(el.TextContent,300))??"",DropScript,RegexOptions.IgnoreCase))return null;
            var html=Relativize(el.OuterHtml,hosts).Trim();
            if(html=="")return null;
            var id=Hash36(html);fragments[id]=html;assets.Collect(html,PageUrl(p));return id;
        }
        Prepared Prepare(string p)
        {
            var doc=Dom(Raw(p));
            foreach(var n in doc.QuerySelectorAll(StripSel))n.Remove();
            var forms=new List<string>();
            foreach(var f in doc.QuerySelectorAll("form"))
            {
                var kind=f.Matches(".search-form, [role=search]")||f.QuerySelector("input[name=s]")!=null?"search":f.Matches(".comment-form, #commentform")?"comment":"form";
                if(kind=="comment"){(f.Closest("#respond, .comment-respond")??f).Remove();continue;}
                if(kind!="search")foreach(var h in f.QuerySelectorAll("input[type=hidden]"))h.Remove();
                forms.Add(kind+":"+SubstrBytes(Or(f.Id,Or(f.ClassName,f.GetAttribute("action")))??"",60));
                f.SetAttribute("data-wp2cf-form",kind);
            }
            foreach(var n in doc.QuerySelectorAll("a[href*='?']"))
            {
                var href=n.GetAttribute("href")!;
                if(QueryPathOf(href,PageUrl(p),hosts) is {} q&&Resolve(q.From) is {} t)
                    n.SetAttribute("href",t+(ResolveUrl(href,PageUrl(p))?.Fragment is {} h?"#"+h:""));
            }
            foreach(var n in doc.QuerySelectorAll("[data-nonce], [data-wp-nonce]")){n.RemoveAttribute("data-nonce");n.RemoveAttribute("data-wp-nonce");}
            var seo=string.Join('\n',doc.QuerySelectorAll(SeoSel).Select(n=>n.OuterHtml));
            var title=(doc.Title??"").Trim();
            foreach(var n in doc.QuerySelectorAll(SeoSel))n.Remove();
            var head=doc.Head?.Children.Where(n=>n.Matches(HeadKeep)).Select(n=>Frag(n,p)).OfType<string>().ToArray()??[];
            var foot=new List<string>();
            foreach(var n in doc.QuerySelectorAll("body script, body style, body link[rel=stylesheet]"))
            {
                if(Frag(n,p) is {} id)foot.Add(id);
                n.Remove();
            }
            var pageTitle=Or(TextOf(Json.Str(Json.At(meta.GetValueOrDefault(p),"title","rendered"))??""),doc.QuerySelector("h1")?.TextContent.Trim())??"";
            return new(doc,seo,title,pageTitle,head,[..foot],[..forms],Rx(doc.Body?.ClassName??"",@"\s+"," ").Trim(),Or(doc.DocumentElement?.GetAttribute("lang"),null));
        }
        string Norm(string s,string title)
        {
            s=Rx(Relativize(s,hosts),@"\b(current-menu-item|current_page_item|current-menu-ancestor|current-menu-parent|current_page_parent|current_page_ancestor|current-cat|current-post-ancestor)\b","");
            s=Rx(s,@"\s+aria-current=""page""","");
            s=Rx(s,@"class=""([^""]*)""",m=>"class=\""+Rx(m.Groups[1].Value,@"\s+"," ").Trim()+"\"");
            s=Rx(s,@"\b(postid|page-id|post|term|category-id|tag-id|author-id)-\d+\b","$1-0");
            if(MbStrlen(title)>3)
                foreach(var t in new[]{title,EscHtml(title),Attr(title),title.Replace("'","&#8217;").Replace("–","&#8211;"),EscHtml(title).Replace("'","&#8217;").Replace("–","&#8211;")}.Distinct())
                    s=s.Replace(">"+t+"<","><!--WP2CF-TITLE--><");
            return s;
        }
        static string Own(IElement e)=>Rx(string.Concat(e.ChildNodes.Where(n=>n.NodeType==NodeType.Text).Select(n=>n.TextContent)),@"\s+"," ").Trim();
        static string Attrib(IElement e)=>Json.Enc(MapOf(e.Attributes.Select(x=>KeyValuePair.Create(x.Name,x.Value))));
        void Diff(IElement a,IElement b,string ta,string tb,(string,int)[] loc,List<(string,int)[]> diffs)
        {
            bool top=loc.Length==0;
            if(Norm(top?a.InnerHtml:a.OuterHtml,ta)==Norm(top?b.InnerHtml:b.OuterHtml,tb))return;
            if(loc.Length>=128||(!top&&(Own(a)!=Own(b)||Norm(Attrib(a),ta)!=Norm(Attrib(b),tb)))){diffs.Add(loc);return;}
            var ca=a.Children.ToArray();var cb=b.Children.ToArray();var pairs=Aligned(ca,cb).ToArray();
            if(pairs.Length==0||(!top&&pairs.Length<Math.Max(ca.Length,cb.Length)/2.0)){diffs.Add(loc);return;}
            foreach(var (i,j) in pairs)
            {
                var sig=Sig(ca[i]);
                Diff(ca[i],cb[j],ta,tb,[..loc,(sig,ca.Take(i).Count(e=>Sig(e)==sig))],diffs);
            }
        }
        var groups=pages.Keys.GroupBy(p=>string.Join(' ',R(@"\s+").Split(R("""<body[^>]*class=["']([^"']*)["']""",RegexOptions.IgnoreCase).Match(Raw(p)).Groups[1].Value.Trim()).Where(x=>Has(x,TemplateClass)).Order(StringComparer.Ordinal))).ToArray();
        var prepared=new List<(string P,Prepared Doc,string Body,string? Shell)>();
        var refs=Json.Strings(Json.At(crawl,"sample","references")).ToHashSet();
        foreach(var group in groups)
        {
            var ps=group.ToArray();(string Sig,int N)[]? loc=null;
            if(ps.Length>1)
            {
                var picks=new[]{ps[0],ps[ps.Length/2],ps[^1]}.Distinct().Select(Prepare).ToArray();var diffs=new List<(string,int)[]>();
                foreach(var pair in picks.Skip(1))if(picks[0].Doc?.Body is {} a&&pair.Doc?.Body is {} b)Diff(a,b,picks[0].PageTitle,pair.PageTitle,[],diffs);
                loc=diffs.FirstOrDefault();
                if(loc!=null)foreach(var d in diffs.Skip(1))loc=loc.Take(loc.Zip(d).TakeWhile(p=>p.First==p.Second).Count()).ToArray();
            }
            foreach(var p in ps.Where(p=>!refs.Contains(p)))
            {
                var d=Prepare(p);var doc=d.Doc!;var root=doc.Body??throw Fail("Missing body for "+p);
                IElement? n=loc is {Length:>0}?root:null;
                if(loc!=null)foreach(var (sig,count) in loc)n=n?.Children.Where(e=>Sig(e)==sig).Skip(count).FirstOrDefault();
                n??=new[]{"main","[role=main]","#main","#primary",".site-main","#content",".content-area"}.Select(s=>doc.QuerySelector(s)).FirstOrDefault(x=>x!=null&&x.Closest("header,footer,nav")==null)??root;
                string body;string? shell=null;
                if(n==root)body=root.InnerHtml;
                else
                {
                    body=n.OuterHtml;
                    n.Parent!.ReplaceChild(doc.CreateComment("WP2CF-CONTENT"),n);
                    var split=Norm(root.InnerHtml,d.PageTitle).Split("<!--WP2CF-CONTENT-->",2);
                    var before=split[0];var after=split.Length>1?split[1]:"";
                    shell=Hash36(before+after);
                    if(!shells.ContainsKey(shell))shells[shell]=new JsonObject{["before"]=before,["after"]=after,["sample"]=p};
                }
                prepared.Add((p,d with {Doc=null},Relativize(body,hosts),shell));
            }
        }
        var migrated=prepared.Select(p=>p.P.TrimEnd('/')).ToHashSet();
        string ToOrigin(string html)=>!HasValue(crawl,"sample")?html:Rx(html,"""(href=["'])(/(?!/)[^"'#?]*)""",m=>
        {
            var path=RawUrlDecode(m.Groups[2].Value);
            return assets.IsAsset(path)||migrated.Contains(path.TrimEnd('/'))?m.Value:m.Groups[1].Value+origin+m.Groups[2].Value;
        });
        foreach(var sh in shells.Select(x=>Json.Obj(x.Value)))
        {
            sh["before"]=ToOrigin(Sx(sh,"before"));sh["after"]=ToOrigin(Sx(sh,"after"));
            assets.Collect(Sx(sh,"before")+Sx(sh,"after"),PageUrl(Sx(sh,"sample","/")));
        }
        var termLookup=terms.ToDictionary(t=>t.Key,t=>Json.Vals(t.Value).Where(x=>HasValue(x,"id")).GroupBy(x=>Sx(x,"id")).ToDictionary(g=>g.Key,g=>Sx(g.First(),"slug")));
        JsonNode? Tax(JsonNode? m,string key)=>HasValue(m,key)?Json.StrArr(Json.Strings(Json.At(m,key)).Select(id=>termLookup[key].GetValueOrDefault(id)).OfType<string>()):null;
        var index=new List<JsonObject>();var used=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Keep a previous export recoverable without leaving stale pages in the current workspace.
        var pageDir=Safe(w.Content,"pages");var staged=Safe(w.Content,"pages-export-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staged);
        foreach(var (p,d,b,shell) in prepared)
        {
            var m=meta.GetValueOrDefault(p);var body=ToOrigin(b);assets.Collect(body,PageUrl(p));
            JsonNode? Value(string k)=>Json.C(Json.At(m,k));
            var fm=new JsonObject{
                ["permalink"]=p,["kind"]=Sx(m,"type",KindOf(d.BodyClass)),["title"]=Or(d.PageTitle,d.Title),["id"]=Value("id"),
                ["date"]=HasValue(m,"date_gmt")?Sx(m,"date_gmt")+"Z":null,["modified"]=HasValue(m,"modified_gmt")?Sx(m,"modified_gmt")+"Z":null,
                ["author"]=termLookup["authors"].GetValueOrDefault(Sx(m,"author")),["categories"]=Tax(m,"categories"),["tags"]=Tax(m,"tags"),
                ["excerpt"]=HasValue(m,"excerpt")?MbSubstr(TextOf(Json.Str(Json.At(m,"excerpt","rendered"))??""),400):null,
                ["featuredImage"]=media.GetValueOrDefault(Sx(m,"featured_media")),["parent"]=HasValue(m,"parent")?Value("parent"):null,["menuOrder"]=HasValue(m,"menu_order")?Value("menu_order"):null,
                ["forms"]=d.Forms.Length>0?Json.StrArr(d.Forms):null,["queryOf"]=queryOld.GetValueOrDefault(p),["queryAliases"]=Json.C(aliases.GetValueOrDefault(p)),
                ["lang"]=d.Lang,["bodyClass"]=d.BodyClass,["shell"]=shell,["fullBody"]=shell==null?JsonValue.Create(true):null,
                ["head"]=Json.StrArr(d.Head),["foot"]=Json.StrArr(d.Foot),["seo"]=Or(d.Seo,null)};
            var stem=Or(p.Trim('/'),"index")!;var file=stem;int i=2;
            while(!used.Add(file))file=stem+"~"+i++;
            WriteFile(Safe(staged,file+".html"),Frontmatter(fm,body));
            index.Add(new JsonObject {["permalink"]=p,["kind"]=Json.C(fm["kind"]),["title"]=Json.C(fm["title"]),["date"]=Json.C(fm["date"]),["forms"]=d.Forms.Length,["shell"]=shell});
        }
        if(Directory.Exists(pageDir))Directory.Move(pageDir,Safe(w.Content,"pages-previous-"+Guid.NewGuid().ToString("N")));
        Directory.Move(staged,pageDir);
        WriteJson(w.Data+"/shells.json",shells);WriteJson(w.Data+"/fragments.json",fragments);WriteJson(w.Data+"/taxonomies.json",terms);
        WriteJson(w.Data+"/site.json",new JsonObject{["name"]=Sx(survey,"name"),["description"]=Sx(survey,"description"),["origin"]=origin,["lang"]=Sx(survey,"lang","en"),["basePath"]=basePath,["exportedAt"]=Gmdate()});
        Save(w,"index",ArrayOf(index.OrderBy(i=>Sx(i,"permalink"),StringComparer.Ordinal)));
        var redirects=Json.At(crawl,"redirects");var failures=Json.At(crawl,"failures");
        Save(w,"redirects",redirects);Save(w,"failures",failures);
        await assets.Flush(Math.Min(8,concurrency));
        Save(w,"assets",new JsonObject{["summary"]=assets.Summary(),["problems"]=assets.Problems()});
        var stat=new JsonObject{["pages"]=prepared.Count,["kinds"]=new JsonObject(index.GroupBy(i=>Sx(i,"kind")).Select(g=>KeyValuePair.Create<string,JsonNode?>(g.Key,JsonValue.Create(g.Count())))),
            ["templates"]=groups.Length,["shells"]=shells.Count,["fragments"]=fragments.Count,["redirects"]=Json.Vals(redirects).Count(),["failures"]=Json.Vals(failures).Count(),
            ["queryPages"]=prepared.Count(p=>queryOld.ContainsKey(p.P)),["crawlTruncated"]=Json.C(Json.At(crawl,"truncated")),["restItemsNotCrawled"]=HasValue(crawl,"sample")?0:meta.Keys.Except(prepared.Select(p=>p.P)).Count(),
            ["sample"]=Json.C(Json.At(crawl,"sample","targets")),["assets"]=assets.Summary(),["pagesWithForms"]=prepared.Count(p=>p.Doc.Forms.Length>0)};
        Save(w,"export",stat);Print(stat);
        if(prepared.Count==0)throw Fail("no crawlable WordPress pages");
        return 0;
    }
}
