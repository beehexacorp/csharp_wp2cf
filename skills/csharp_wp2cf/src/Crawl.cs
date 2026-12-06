using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Wp2cf.P;
namespace Wp2cf;

static partial class Pipeline
{
    const string AssetExt=@"\.(jpe?g|png|gif|webp|avif|svg|ico|bmp|tiff?|css|js|mjs|json|map|woff2?|ttf|otf|eot|mp4|webm|ogg|mp3|wav|m4a|pdf|docx?|xlsx?|pptx?|zip|rar|7z|csv|txt|xml|gz)$";
    const string Skip=@"^/(wp-admin|wp-login\.php|wp-json|xmlrpc\.php|wp-cron\.php|wp-signup\.php|wp-activate\.php|cgi-bin)|/(feed|trackback)/?$|/amp/?$";
    const string ItemFields="id,type,date,date_gmt,modified,modified_gmt,slug,status,link,title,excerpt,author,featured_media,categories,tags,parent,menu_order,template,comment_status";
    static JsonArray ArrayOf(IEnumerable<JsonNode?> a)=>new(a.Select(Json.C).ToArray());
    static JsonObject MapOf(IEnumerable<KeyValuePair<string,string>> a)=>new(a.Select(x=>KeyValuePair.Create<string,JsonNode?>(x.Key,JsonValue.Create(x.Value))));
    static Dictionary<string,string> StringMap(JsonNode? n)=>Json.Obj(n).ToDictionary(k=>k.Key,v=>Json.Str(v.Value)??"");
    static string URLFor(string origin,string old)
    {
        var parts=old.Split('?',2);
        return origin+EncodePath(parts[0])+(parts.Length==2?"?"+parts[1]:"");
    }
    sealed class Assets(string origin,List<string> hosts,string output,string basePath)
    {
        readonly HashSet<string> queue=[];
        readonly Dictionary<string,string> status=[];
        public bool IsAsset(string? p)=>p!=null&&Has(p,AssetExt,RegexOptions.IgnoreCase)&&!Has(p,"^/(wp-admin|wp-json)")&&(p.StartsWith(basePath)||Has(p,"^/(wp-content|wp-includes)/"));
        void Queue(string u,string page)
        {
            var p=SitePath(u.TrimEnd('.',';'),page,hosts);
            if(IsAsset(p)&&!status.ContainsKey(p!))queue.Add(p!);
        }
        public void Collect(string text,string page)
        {
            text=text.Replace(@"\/", "/");
            foreach(Match m in R("""(?:https?:)?//[^\s"'()<>,]+|(?<=["'(\s,=])/(?!/)[^\s"'()<>,]+""").Matches(text))Queue(m.Value,page);
            foreach(Match m in R("""\b(?:src|href|data-src|data-lazy-src|poster)=["']([^"'\s]+)["']|\bsrcset=["']([^"']+)["']""",RegexOptions.IgnoreCase).Matches(text))
                foreach(var u in m.Groups[2].Success?m.Groups[2].Value.Split(',').Select(x=>R(@"\s+").Split(x.Trim())[0]):[m.Groups[1].Value])
                    if(u!=""&&!"#?{".Contains(u[0]))Queue(u,page);
        }
        void Css(string css,string page)
        {
            foreach(Match m in R("""url\(\s*(['"]?)([^'")]+)\1\s*\)|@import\s+(['"])([^'"]+)\3""",RegexOptions.IgnoreCase).Matches(css))
            {
                var u=(m.Groups[2].Success?m.Groups[2].Value:m.Groups[4].Value).Trim();
                if(u!=""&&!u.StartsWith("data:")&&!u.StartsWith('#'))Queue(u,page);
            }
        }
        public async Task Flush(int concurrency)
        {
            while(queue.Count>0)
            {
                var pending=queue.ToArray();queue.Clear();
                var todo=new List<string>();
                foreach(var p in pending)
                {
                    if(status.ContainsKey(p))continue;
                    var file=Safe(output,p);
                    if(File.Exists(file)&&new FileInfo(file).Length>0&&!p.EndsWith(".css"))status[p]="ok";
                    else {status[p]="pending";todo.Add(p);}
                }
                foreach(var chunk in todo.Chunk(16))
                foreach(var (p,r) in await Batch(chunk,concurrency,async p=>(p,await Fetch(URLFor(origin,p),3,asset:true))))
                {
                    if(r.Large){status[p]="too-large";continue;}
                    if(!r.Ok||r.Bytes.Length==0){status[p]=r.Status==0||r.Ok?"error":"missing:"+r.Status;continue;}
                    var file=Safe(output,p);
                    if(p.EndsWith(".css")){Css(r.Text,URLFor(origin,p));WriteFile(file,Relativize(r.Text,hosts));}
                    else WriteBytes(file,r.Bytes);
                    status[p]="ok";
                }
            }
        }
        public JsonObject Summary()=>new(status.Values.GroupBy(s=>s.Split(':')[0]).Select(g=>KeyValuePair.Create<string,JsonNode?>(g.Key,JsonValue.Create(g.Count()))));
        public JsonArray Problems()=>new(status.Where(x=>x.Value!="ok").Select(x=>(JsonNode)new JsonObject{["path"]=x.Key,["status"]=x.Value}).ToArray());
    }

    static async Task<int> Export(Ws w,Args a,bool sample)
    {
        var survey=SurveyOf(w);
        var origin=Sx(survey,"origin");var hosts=Json.Strings(Json.At(survey,"hosts"));
        var typedPath=ParseUrl(UrlInput(Sx(survey,"input")))?.Path??"/";
        if(!typedPath.EndsWith('/')&&ParseUrl(Sx(survey,"homeUrl"))?.Path==typedPath+"/")typedPath+="/";
        var basePath=RawUrlDecode(typedPath[..(typedPath.LastIndexOf('/')+1)]);
        if(basePath=="")basePath="/";
        var max=a.Int("max-pages",5000);var concurrency=a.Int("concurrency",6);
        if(max<1||concurrency<1)throw Fail("--max-pages and --concurrency must be at least 1",2);
        var assets=new Assets(origin,hosts,w.Public,basePath);
        var rest=Sx(survey,"rest");
        var meta=new Dictionary<string,JsonNode?>();
        var media=new Dictionary<string,string>();
        var terms=new JsonObject {["categories"]=new JsonArray(),["tags"]=new JsonArray(),["authors"]=new JsonArray()};
        void AddMeta(IEnumerable<JsonNode?> items,string restBase)
        {
            foreach(var it in items)if(SitePath(Sx(it,"link"),origin,hosts) is {} p)
            {
                var record=Json.Obj(Json.C(it));record["rest_base"]=restBase;meta[p]=record;
            }
        }
        void AddMedia(IEnumerable<JsonNode?> items)
        {
            foreach(var it in items)
            {
                var url=Sx(it,"source_url"); media[Sx(it,"id")]=SitePath(url,origin,hosts)??url;
                assets.Collect(Json.Enc(it),origin+"/");
            }
        }
        async Task<JsonArray> Get(string route,string q)=>ArrayOf(Json.Vals((await Fetch(RestUrl(rest,origin,"/wp/v2/"+route,q),json:true)).Data));
        async Task<JsonArray> All(string route,string fields)
        {
            var result=new JsonArray();
            for(int page=1;page<1000;page++)
            {
                var r=await Fetch(RestUrl(rest,origin,"/wp/v2/"+route,$"per_page=100&page={page}&_fields={fields}"),json:true);
                if(r.Data is not JsonArray d||d.Count==0)break;
                foreach(var it in d)result.Add(Json.C(it));
                if(!int.TryParse(r.Headers.GetValueOrDefault("x-wp-totalpages"),out var total)||page>=total)break;
            }
            return result;
        }
        if(rest!="")
        {
            if(!sample)
            {
                foreach(var t in Json.Vals(Json.At(survey,"types")))
                {
                    var route=Sx(t,"rest_base");
                    if(Json.Long(Json.At(survey,"counts",route))<=0)continue;
                    AddMeta(await All(route,ItemFields),route);
                }
                terms["categories"]=await All("categories","id,name,slug,description,parent,count,link");
                terms["tags"]=await All("tags","id,name,slug,description,count,link");
                terms["authors"]=await All("users","id,name,slug,description,link");
                AddMedia(await All("media","id,source_url,alt_text,media_details"));
            }
            else
            {
                AddMeta(await Get("posts","per_page=2&_fields="+ItemFields),"posts");
                if(meta.Count==0)AddMeta((await Get("pages","per_page=5&_fields="+ItemFields)).Where(x=>SitePath(Sx(x,"link"),origin,hosts)!=basePath).Take(2),"pages");
                terms["categories"]=ArrayOf((await Get("categories","per_page=100&orderby=count&order=desc&_fields=id,name,slug,description,parent,count,link")).Where(x=>Json.Long(Json.At(x,"count"))>0));
                string Ids(string k)=>string.Join(',',meta.Values.SelectMany(x=>Json.At(x,k) switch{JsonArray ar=>Json.Strings(ar),JsonValue val=>[Json.Str(val)??""],_=>new List<string>()}).Where(v=>!Falsy(v)).Distinct());
                if(Ids("tags") is {Length:>0} tags)terms["tags"]=await Get("tags","include="+tags+"&_fields=id,name,slug,description,count,link");
                if(Ids("author") is {Length:>0} authors)terms["authors"]=await Get("users","include="+authors+"&_fields=id,name,slug,description,link");
                if(Ids("featured_media") is {Length:>0} ids)AddMedia(await Get("media","include="+ids+"&_fields=id,source_url,alt_text,media_details"));
            }
        }
        var crawl=a.Flag("no-crawl")?Read(w,"crawl"):null;
        if(a.Flag("no-crawl")&&crawl==null)throw Fail("no migration/crawl.json to reuse");
        if(crawl==null)
        {
            var pages=new Dictionary<string,string>();var queries=new Dictionary<string,string>();var aliases=new Dictionary<string,string>();
            var redirects=new JsonArray();var failures=new JsonArray();var seen=new HashSet<string>();var queue=new Queue<string>();int truncated=0;
            bool Enqueue(string? p)
            {
                if(p==null||seen.Contains(p)||!p.StartsWith(basePath)||Has(p,Skip)||assets.IsAsset(p))return false;
                if(seen.Count>=max){truncated++;return false;}
                seen.Add(p);queue.Enqueue(p);return true;
            }
            void EnqueueQuery(QueryPath? q){if(q!=null&&!Has(q.Base,Skip)&&Enqueue(q.To))queries[q.To]=q.From;}
            JsonObject? sampleSpec=null;
            var sitemap=Json.Strings(Json.At(survey,"sitemapPaths"));
            if(sample)
            {
                bool Listing(string p)=>Has(p,@"/(category|tag|author)/|/page/\d+/?$");
                var fromMap=sitemap.Where(p=>p!=basePath&&p.StartsWith(basePath)).ToArray();
                var content=meta.Keys.Where(p=>p!=basePath).Take(2).ToArray();
                if(content.Length==0)content=fromMap.Where(p=>!Listing(p)).Take(2).ToArray();
                var listings=Json.Vals(terms["categories"]).Select(c=>SitePath(Sx(c,"link"),origin,hosts)).OfType<string>().Take(2).ToArray();
                if(listings.Length==0)listings=fromMap.Where(Listing).Take(2).ToArray();
                if(listings.Length==0&&meta.Count>0)listings=[basePath+"page/2/"];
                var targets=new[]{basePath}.Concat(content.Take(1)).Concat(listings.Take(1)).Distinct().ToArray();
                var refs=content.Skip(1).Concat(listings.Skip(1)).Except(targets).ToArray();
                sampleSpec=new JsonObject{["targets"]=Json.StrArr(targets),["references"]=Json.StrArr(refs)};
                foreach(var p in targets.Concat(refs))Enqueue(p);
                Log("sample: "+string.Join(", ",targets));
            }
            else
            {
                foreach(var p in new[]{basePath}.Concat(meta.Keys).Concat(sitemap))Enqueue(p);
                foreach(var u in Json.Strings(Json.At(survey,"sitemapQueries")))EnqueueQuery(QueryPathOf(u,origin,hosts));
                foreach(var t in terms.SelectMany(x=>Json.Vals(x.Value)))Enqueue(SitePath(Sx(t,"link"),origin,hosts));
            }
            var sampleFetches=seen.Count;
            while(queue.Count>0)
            {
                var batch=new List<string>();while(queue.Count>0&&batch.Count<40)batch.Add(queue.Dequeue());
                foreach(var (p,old,url,r) in await Batch(batch,concurrency,async p=>
                {
                    var old=queries.GetValueOrDefault(p,p);var url=URLFor(origin,old);
                    return (p,old,url,await Fetch(url,3));
                }))
                {
                    if(r.Status==0){failures.Add(new JsonArray(old,"error"));continue;}
                    var final=SitePath(r.Url,origin,hosts);
                    var finalQ=QueryPathOf(r.Url,origin,hosts);
                    var finalOld=finalQ?.From??final;
                    if(finalOld!=old)
                    {
                        redirects.Add(new JsonArray(old,finalOld??r.Url,301));
                        if(!sample||seen.Count<sampleFetches+12){if(finalQ!=null)EnqueueQuery(finalQ);else Enqueue(final);}
                        continue;
                    }
                    if(!r.Ok||r.Large){failures.Add(new JsonArray(old,r.Status));continue;}
                    if(!r.Headers.GetValueOrDefault("content-type","").Contains("text/html",StringComparison.OrdinalIgnoreCase))continue;
                    var file=Hash36(p)+".html"; WriteFile(Safe(w.Raw,file),r.Text);pages[p]=file;
                    if(!sample)
                        foreach(Match m in R("""(?:href|src)=["']([^"'#]+)[^"']*["']""").Matches(r.Text))
                        {
                            var u=m.Groups[1].Value.Replace("&amp;","&");
                            if(QueryPathOf(u,url,hosts) is {} q)EnqueueQuery(q);
                            else Enqueue(SitePath(u,url,hosts));
                        }
                }
            }
            string Fingerprint(string file)
            {
                var doc=Dom(File.ReadAllText(Safe(w.Raw,file)));
                foreach(var n in doc.QuerySelectorAll("script, style, noscript, form"))n.Remove();
                var refs=doc.QuerySelectorAll("img[src],img[data-src],source[srcset],a[href],iframe[src],video[src]")
                    .SelectMany(n=>new[]{"src","data-src","srcset","href"}.Select(n.GetAttribute)).OfType<string>()
                    .Select(u=>Rx(u,@"\?[^\s,]*","")).Distinct().Order(StringComparer.Ordinal);
                return Rx(doc.Body?.TextContent??"",@"\s+"," ").Trim()+"\n"+string.Join('\n',refs);
            }
            foreach(var (to,from) in queries.ToArray())
                if(!pages.TryGetValue(to,out var f))queries.Remove(to);
                else if(pages.TryGetValue(from.Split('?')[0],out var b)&&Fingerprint(b)==Fingerprint(f))
                {aliases[from]=from.Split('?')[0];queries.Remove(to);pages.Remove(to);}
            crawl=new JsonObject{["pages"]=MapOf(pages),["queries"]=MapOf(queries),["aliases"]=MapOf(aliases),["redirects"]=redirects,["failures"]=failures,["truncated"]=truncated};
            if(sampleSpec!=null)crawl["sample"]=sampleSpec;
            Save(w,"crawl",crawl);
        }
        return await ExportContent(w,survey,crawl,basePath,assets,meta,terms,media,concurrency);
    }
}
