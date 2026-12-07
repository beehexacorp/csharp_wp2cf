using System.Buffers.Binary;
using System.ComponentModel;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using static Wp2cf.P;
namespace Wp2cf;

static partial class Pipeline
{
    record Shot(string Path,string Viewport,int Width,string? Ua,string Url,string Out);
    static async Task<int> Compare(Ws w,Args a,string target)
    {
        var origin=Sx(ReadJson(w.Survey),"origin");
        if(origin=="")throw Fail("run survey first",2);
        var output=w.Root+"/migration/compare";
        if(Directory.Exists(output))Directory.Delete(output,true);
        Directory.CreateDirectory(output);
        var shots=Path.Combine(Path.GetTempPath(),"wp2cf-compare-"+Environment.ProcessId+"-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(shots);
        var index=Json.Vals(Read(w,"index")).ToArray();
        var query=StrMap(Json.At(Read(w,"crawl"),"queries"));
        string[] paths;
        if(!Falsy(a.Get("paths")))paths=a.Get("paths")!.Split(',');
        else
        {
            // same pages as compare.php: base path, the first page of each kind, then mt_srand(7)/mt_rand picks
            var n=a.Int("n",12);
            var set=new List<string>();
            void AddP(string p){if(!set.Contains(p))set.Add(p);}
            AddP(Sn(ReadJson(w.Data+"/site.json"),"basePath")??"/");
            var byKind=new OrderedDictionary<string,string>();
            foreach(var i in index){var k=Sx(i,"kind");if(!byKind.ContainsKey(k))byKind[k]=Sx(i,"permalink");}
            foreach(var p in byKind.Values)AddP(p);
            var rest=index.Select(i=>Sx(i,"permalink")).Where(p=>!set.Contains(p)).ToList();
            var rng=new MtRand(7);
            while(set.Count<n&&rest.Count>0){var k=rng.Range(0,rest.Count-1);var p=rest[k];rest.RemoveAt(k);AddP(p);}
            paths=[..set];
        }
        const string mobile="Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148 Safari/604.1";
        var jobs=new List<Shot>();
        foreach(var (viewport,width,ua) in new (string,int,string?)[]{("desktop",1366,null),("mobile",390,mobile)})
        foreach(var p in paths)
        {
            jobs.Add(new(p,viewport,width,ua,origin.TrimEnd('/')+OldEnc(query.GetValueOrDefault(p)??p),shots+"/"+jobs.Count+"-old.png"));
            jobs.Add(new(p,viewport,width,ua,target.TrimEnd('/')+EncPath(p),shots+"/"+jobs.Count+"-new.png"));
        }
        var jobsFile=shots+"/jobs.json";
        WriteJson(jobsFile,new JsonArray(jobs.Select(j=>(JsonNode)new JsonObject{["url"]=j.Url,["width"]=j.Width,["height"]=900,["ua"]=j.Ua,["out"]=j.Out}).ToArray()));
        var success=new HashSet<string>();bool playwright=false;
        if(Falsy(Env("WP2CF_NO_PLAYWRIGHT")))
        {
            try
            {
                var run=await Run("node",[SkillDir+"/scripts/shot.mjs",jobsFile]);
                if(run.Code==0&&JsonNode.Parse(run.Output.Trim()) is JsonArray result)
                {
                    playwright=true;
                    foreach(var row in result.Where(x=>HasValue(x,"ok")))success.Add(Sx(row,"out"));
                }
            }
            catch(Exception e) when(e is Win32Exception or System.Text.Json.JsonException or ExitException){Log("Playwright unavailable");}
        }
        var height=Math.Clamp(a.Int("height",3000),1,10000);
        if(!playwright)
        {
            var candidates=new[]{Env("WP2CF_CHROME"),"chromium","chromium-browser","google-chrome","google-chrome-stable","chrome"};
            var chrome=candidates.Where(x=>x!="").Select(x=>File.Exists(x)?x:(Env("PATH").Split(':').Select(p=>Path.Combine(p,x)).FirstOrDefault(File.Exists))).FirstOrDefault(x=>x!=null);
            if(chrome==null)
            {
                var cache=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".cache/ms-playwright");
                if(Directory.Exists(cache))chrome=Directory.EnumerateFiles(cache,"chrome",SearchOption.AllDirectories).FirstOrDefault();
            }
            if(chrome==null)
            {
                WriteJson(output+"/report.json",new JsonArray(new JsonObject{["skipped"]=true,["reason"]="no Playwright or Chrome/Chromium browser available",["fix"]="Install Playwright and Chromium, or set WP2CF_CHROME"}));
                return 2;
            }
            foreach(var j in jobs)
            {
                var chromeArgs=new List<string>{"--headless=new","--no-sandbox","--disable-gpu","--hide-scrollbars","--force-device-scale-factor=1",
                    $"--window-size={j.Width},{height}","--virtual-time-budget="+Or(Env("WP2CF_WAIT_MS"),"15000"),"--run-all-compositor-stages-before-draw","--screenshot="+j.Out};
                if(j.Ua!=null)chromeArgs.Add("--user-agent="+j.Ua);
                chromeArgs.Add(j.Url);
                try{await Run(chrome,chromeArgs,time:TimeSpan.FromSeconds(90));}catch(Exception e) when(e is ExitException or Win32Exception){Log("Chrome screenshot failed for "+j.Path);}
                if(File.Exists(j.Out)&&new FileInfo(j.Out).Length>0)success.Add(j.Out);
            }
        }
        var rows=new List<JsonObject>();
        foreach(var pair in jobs.Chunk(2))
        {
            var (old,newer)=(pair[0],pair[1]);var ok=success.Contains(old.Out);var okNew=success.Contains(newer.Out);
            var row=new JsonObject{["path"]=old.Path,["viewport"]=old.Viewport,["old"]=ok?"ok":"screenshot failed",["new"]=okNew?"ok":"screenshot failed"};
            if(ok&&okNew)try
            {
                var x=Png.Load(old.Out);var y=Png.Load(newer.Out);var width=old.Width;
                var h1=playwright?x.Height:x.ContentHeight();var h2=playwright?y.Height:y.ContentHeight();
                var h=Math.Min(playwright?5000:height,Math.Max(h1,h2));var image=new Png(width*3+20,h);
                Array.Fill(image.Pixels,(byte)136);
                int changed=0;
                for(int py=0;py<h;py++)for(int px=0;px<width;px++)
                {
                    var (r,g,b)=x.At(px,py);var (r2,g2,b2)=y.At(px,py);
                    image.Put(px,py,r,g,b);image.Put(px+width+10,py,r2,g2,b2);
                    if(Math.Abs(r-r2)+Math.Abs(g-g2)+Math.Abs(b-b2)>48){changed++;image.Put(px+width*2+20,py,255,0,0);}
                    else{int gray=200+(r+g+b)/15;image.Put(px+width*2+20,py,gray,gray,gray);}
                }
                var name=(old.Path.Trim('/')==""?"home":Slugify(old.Path))+"-"+old.Viewport+".png";
                image.Save(output+"/"+name);row["diffPct"]=Math.Round(100.0*changed/(width*h),2,MidpointRounding.AwayFromZero);
                row["heightOld"]=h1;row["heightNew"]=h2;row["image"]="migration/compare/"+name;
            }
            catch(Exception e) when(e is IOException or InvalidDataException or OverflowException){row["error"]=e.Message;}
            rows.Add(row);
            Log($"{old.Viewport} {old.Path}: {Sx(row,"diffPct","screenshot failed")}");
        }
        rows=rows.OrderByDescending(r=>r["diffPct"]?.GetValue<double>()??999).ToList();
        WriteJson(output+"/report.json",new JsonArray([..rows]));
        var d=rows.Where(r=>r["diffPct"]!=null).ToArray();
        Print(new JsonObject{["samples"]=rows.Count,["avgDiffPct"]=d.Length==0?null:JsonValue.Create(Math.Round(d.Average(r=>r["diffPct"]!.GetValue<double>()),2)),
            ["worst"]=new JsonArray([..rows.Take(6).Select(r=>r.DeepClone())])});
        return d.Length==rows.Count&&d.Length>0?0:1;
    }

    static string OldEnc(string old){var parts=old.Split('?',2);return EncPath(parts[0])+(parts.Length==2?"?"+parts[1]:"");}
    /// <summary>PHP 7.1+ mt_srand($seed) / mt_rand($min, $max): MT19937 with PHP's unbiased range reduction.</summary>
    sealed class MtRand
    {
        readonly uint[] s=new uint[624];int left,next;
        public MtRand(uint seed)
        {
            s[0]=seed;
            for(uint i=1;i<624;i++)s[i]=unchecked(1812433253u*(s[i-1]^(s[i-1]>>30))+i);
            Reload();
        }
        static uint Twist(uint m,uint u,uint v)=>m^(((u&0x80000000u)|(v&0x7fffffffu))>>1)^((uint)(-(int)(v&1u))&0x9908b0dfu);
        void Reload()
        {
            for(int i=0;i<624-397;i++)s[i]=Twist(s[i+397],s[i],s[i+1]);
            for(int i=624-397;i<623;i++)s[i]=Twist(s[i-227],s[i],s[i+1]);
            s[623]=Twist(s[396],s[623],s[0]);
            left=624;next=0;
        }
        public uint U32()
        {
            if(left==0)Reload();
            left--;
            uint y=s[next++];
            y^=y>>11;y^=(y<<7)&0x9d2c5680u;y^=(y<<15)&0xefc60000u;
            return y^(y>>18);
        }
        public int Range(int lo,int hi)
        {
            uint umax=(uint)(hi-lo);uint r=U32();
            if(umax==uint.MaxValue)return (int)(r+lo);
            umax++;
            if((umax&(umax-1))!=0){uint limit=uint.MaxValue-(uint.MaxValue%umax)-1;while(r>limit)r=U32();}
            return (int)(r%umax)+lo;
        }
    }

    // Browser screenshots are non-interlaced 8-bit RGB/RGBA PNGs. Keep the pixel comparison in .NET.
    sealed class Png(int width,int height)
    {
        public int Height=>height;
        public byte[] Pixels{get;}=new byte[checked(width*height*3)];
        public (int,int,int) At(int x,int y)=>x>=width||y>=height?(255,255,255):
            (Pixels[(y*width+x)*3],Pixels[(y*width+x)*3+1],Pixels[(y*width+x)*3+2]);
        public void Put(int x,int y,int r,int g,int b)
        {
            int i=(y*width+x)*3;Pixels[i]=(byte)r;Pixels[i+1]=(byte)g;Pixels[i+2]=(byte)b;
        }
        public int ContentHeight()
        {
            for(int y=height-1;y>=0;y--)for(int x=0;x<width;x+=3)
            {var (r,g,b)=At(x,y);if(r<250||g<250||b<250)return y+1;}
            return 1;
        }
        static int U(ReadOnlySpan<byte> a)=>BinaryPrimitives.ReadInt32BigEndian(a);
        static readonly byte[] Sig=[137,80,78,71,13,10,26,10];
        static int Paeth(int a,int b,int c)
        {
            var p=a+b-c;var a1=Math.Abs(p-a);var b1=Math.Abs(p-b);var c1=Math.Abs(p-c);
            return a1<=b1&&a1<=c1?a:b1<=c1?b:c;
        }
        public static Png Load(string path)
        {
            var raw=File.ReadAllBytes(path);
            if(raw.Length<33||!raw.AsSpan(0,8).SequenceEqual(Sig))throw new InvalidDataException("not a PNG");
            var w=U(raw.AsSpan(16));var h=U(raw.AsSpan(20));
            if(w is <1 or >4096||h is <1 or >10000||raw[24]!=8||raw[25] is not (2 or 6)||raw[28]!=0)throw new InvalidDataException("unsupported screenshot PNG format");
            var channels=raw[25]==2?3:4;var stride=w*channels;
            using var data=new MemoryStream();
            for(int i=8;i<=raw.Length-12;)
            {
                var n=U(raw.AsSpan(i));
                if(n<0||n>raw.Length-i-12)throw new InvalidDataException("truncated PNG chunk");
                if(raw.AsSpan(i+4,4).SequenceEqual("IDAT"u8))data.Write(raw,i+8,n);
                i+=n+12;
            }
            data.Position=0;using var decompress=new ZLibStream(data,CompressionMode.Decompress);
            var last=new byte[stride];var curr=new byte[stride];var result=new Png(w,h);
            for(int y=0;y<h;y++)
            {
                var filter=decompress.ReadByte();
                if(filter is <0 or >4)throw new InvalidDataException("invalid PNG filter");
                decompress.ReadExactly(curr);
                for(int i=0;i<stride;i++)
                {
                    int a=i>=channels?curr[i-channels]:0,b=last[i],c=i>=channels?last[i-channels]:0;
                    curr[i]=unchecked((byte)(curr[i]+(filter switch{1=>a,2=>b,3=>(a+b)/2,4=>Paeth(a,b,c),_=>0})));
                }
                for(int x=0;x<w;x++)result.Put(x,y,curr[x*channels],curr[x*channels+1],curr[x*channels+2]);
                (last,curr)=(curr,last);
            }
            return result;
        }
        public void Save(string path)
        {
            using var f=File.Create(path);f.Write(Sig);
            void Chunk(ReadOnlySpan<byte> kind,ReadOnlySpan<byte> data)
            {
                Span<byte> field=stackalloc byte[4];BinaryPrimitives.WriteInt32BigEndian(field,data.Length);
                f.Write(field);f.Write(kind);f.Write(data);
                uint crc=0xffffffff;
                foreach(var b in kind)crc=Crc[(crc^b)&255]^(crc>>8);
                foreach(var b in data)crc=Crc[(crc^b)&255]^(crc>>8);
                BinaryPrimitives.WriteUInt32BigEndian(field,~crc);f.Write(field);
            }
            var header=new byte[13];BinaryPrimitives.WriteInt32BigEndian(header,width);BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4),height);
            header[8]=8;header[9]=2;Chunk("IHDR"u8,header);
            using var encoded=new MemoryStream();
            using(var zip=new ZLibStream(encoded,CompressionLevel.Fastest,true))
                for(int y=0;y<height;y++){zip.WriteByte(0);zip.Write(Pixels,y*width*3,width*3);}
            Chunk("IDAT"u8,encoded.GetBuffer().AsSpan(0,(int)encoded.Length));Chunk("IEND"u8,[]);
        }
        static readonly uint[] Crc=Enumerable.Range(0,256).Select(i=>
        {
            uint c=(uint)i;
            for(int n=0;n<8;n++)c=(c&1)!=0?0xedb88320^(c>>1):c>>1;
            return c;
        }).ToArray();
    }

    sealed class LocalServer : IAsyncDisposable
    {
        readonly HttpListener listener=new();readonly Task loop;
        public string Url{get;}
        public LocalServer(string directory)
        {
            using var portFinder=new TcpListener(IPAddress.Loopback,0);
            portFinder.Start();var port=((IPEndPoint)portFinder.LocalEndpoint).Port;portFinder.Stop();
            Url=$"http://127.0.0.1:{port}";listener.Prefixes.Add(Url+"/");listener.Start();
            loop=Task.Run(async()=>
            {
                while(listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try{ctx=await listener.GetContextAsync();}catch(HttpListenerException){break;}catch(ObjectDisposedException){break;}
                    _=Task.Run(()=>Serve(ctx,directory));
                }
            });
        }
        static async Task Serve(HttpListenerContext ctx,string root)
        {
            try
            {
                var path=RawUrlDecode(ctx.Request.Url?.AbsolutePath??"/");
                if(path.Split('/').Contains(".."))path="/";
                var file=root+path;
                if(Directory.Exists(file))file=Path.Combine(file,"index.html");
                if(!File.Exists(file)){ctx.Response.StatusCode=404;file=root+"/404.html";}
                ctx.Response.Headers["X-Robots-Tag"]="noindex, nofollow";
                if(!File.Exists(file))return;
                ctx.Response.ContentType=Path.GetExtension(file).ToLowerInvariant() switch
                {".html"=>"text/html; charset=utf-8",".css"=>"text/css; charset=utf-8",".js" or ".mjs"=>"text/javascript",".svg"=>"image/svg+xml",
                ".png"=>"image/png",".jpg" or ".jpeg"=>"image/jpeg",".webp"=>"image/webp",".avif"=>"image/avif",".gif"=>"image/gif",".json"=>"application/json",
                ".woff2"=>"font/woff2",".woff"=>"font/woff",".ttf"=>"font/ttf",".ico"=>"image/x-icon",".xml"=>"application/xml",_=>"application/octet-stream"};
                await using var f=File.OpenRead(file);ctx.Response.ContentLength64=f.Length;
                if(ctx.Request.HttpMethod!="HEAD")await f.CopyToAsync(ctx.Response.OutputStream);
            }
            catch(Exception e) when(e is IOException or HttpListenerException or ExitException){}
            finally{ctx.Response.Close();}
        }
        public async ValueTask DisposeAsync(){listener.Close();await loop;}
    }
}
