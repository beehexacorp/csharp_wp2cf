using System.Diagnostics;
using System.Text.Json.Nodes;
using static Wp2cf.P;
namespace Wp2cf;

static partial class Pipeline
{
    static bool Explicit(string key)=>Environment.GetEnvironmentVariable(key)!=null;
    static string SkillDir=>Or(Env("WP2CF_SKILL_DIR"),File.Exists(Path.Combine(AppContext.BaseDirectory,"scripts","shot.mjs"))?AppContext.BaseDirectory:Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../..")))!;
    static async Task<(int Code,string Output,string Error)> Run(string file,IEnumerable<string> args,string? cwd=null,TimeSpan? time=null)
    {
        var psi=new ProcessStartInfo(file){RedirectStandardOutput=true,RedirectStandardError=true,UseShellExecute=false};
        if(cwd!=null)psi.WorkingDirectory=cwd;
        foreach(var arg in args)psi.ArgumentList.Add(arg);
        using var p=Process.Start(psi)??throw Fail($"cannot start {file}");
        var stdout=p.StandardOutput.ReadToEndAsync();var stderr=p.StandardError.ReadToEndAsync();
        using var deadline=new CancellationTokenSource(time??TimeSpan.FromMinutes(30));
        try{await p.WaitForExitAsync(deadline.Token);}
        catch(OperationCanceledException){try{p.Kill(true);}catch(InvalidOperationException){}throw Fail($"{file} timed out");}
        return(p.ExitCode,await stdout,await stderr);
    }
    static async Task Config()
    {
        var file=Or(Env("WP2CF_CONFIG"),Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".config/wp2cf/env"))!;
        if(!File.Exists(file))return;
        var r=await Run("bash",["-c","set -a; . \"$1\" >/dev/null 2>&1; env -0","wp2cf",file]);
        if(r.Code!=0)throw Fail("could not load wp2cf config");
        foreach(var v in r.Output.Split('\0'))
        {
            var kv=v.Split('=',2);
            if(kv.Length==2&&(kv[0].StartsWith("WP2CF_")||kv[0].StartsWith("CLOUDFLARE_")||kv[0]=="PUBLIC_PREVIEW")&&!Explicit(kv[0]))
                Environment.SetEnvironmentVariable(kv[0],kv[1]);
        }
    }
    static async Task<string?> Deploy(Ws w,string mode)
    {
        if(mode!="preview")throw Fail("only preview deployment is supported in this early release",2);
        if(Env("WP2CF_NO_DEPLOY")=="1")throw Fail("deployment disabled by WP2CF_NO_DEPLOY",2);
        if(Env("CLOUDFLARE_API_TOKEN")=="")throw Fail("preview deploy requires an existing Cloudflare API token",2);
        Build(w,true);
        if(Verify(w,false)!=0)throw Fail("verification failed, preview not deployed");
        var config=Jsonc(w.Root+"/wrangler.jsonc")??throw Fail("run scaffold first");
        var name=Sx(Json.At(config,"env","preview"),"name");
        if(name==""||!Has(name,"^[a-z0-9][a-z0-9-]{0,62}$"))throw Fail("invalid preview Worker name");
        var path=w.Root+"/wrangler.preview-"+Guid.NewGuid().ToString("N")+".json";
        WriteJson(path,new JsonObject{["name"]=name,["compatibility_date"]=Sx(config,"compatibility_date","2026-11-01"),["workers_dev"]=true,
            ["assets"]=new JsonObject{["directory"]="./dist",["not_found_handling"]="404-page",
                ["html_handling"]=Sx(Json.At(config,"assets"),"html_handling","auto-trailing-slash")},["routes"]=new JsonArray()});
        var r=await Run("npx",["--yes","wrangler@4","deploy","--config",path],w.Root);
        if(r.Code!=0)throw Fail($"Wrangler preview deployment failed (exit {r.Code})");
        return R(@"https://[a-z0-9.-]+\.workers\.dev").Match(r.Output).Value is {Length:>0} url?url:null;
    }
    /// <summary>run.sh: survey → export → scaffold → build → verify → local server + compare → optional preview deploy → summary.</summary>
    static async Task<int> Migrate(Args a)
    {
        var url=a.Pos.FirstOrDefault()??throw Fail("usage: wp2cf migrate <wordpress-url> [workspace] [--full]",2);
        var host=Rx(ParseUrl(url.StartsWith("http")?url:"https://"+url)?.Host??"",@"^www\.","");
        var wsDir=a.Pos.Skip(1).FirstOrDefault()??Path.Combine(Or(Env("WP2CF_WORKSPACE"),Path.Combine(Directory.GetCurrentDirectory(),"wp2cf-sites"))!,host);
        Directory.CreateDirectory(wsDir);
        var w=Workspace(RealPath(wsDir));
        int rc;
        var so=Console.Out;
        try{Console.SetOut(TextWriter.Null);rc=await Survey(url,w);}
        catch(ExitException e){Console.SetOut(so);Log(e.Message);Console.WriteLine($"[wp2cf] survey failed (exit {e.Code})");return e.Code;}
        finally{Console.SetOut(so);}
        if(rc==3)return 3;
        var exportArgs=new List<string>{"--out",w.Root};
        if(!a.Flag("full"))exportArgs.Add("--sample");
        foreach(var k in new[]{"max-pages","concurrency"})if(a.Get(k) is {} v){exportArgs.Add("--"+k);exportArgs.Add(v);}
        await Export(w,new Args([..exportArgs]));
        Scaffold(w,new Args(["--out",w.Root]),save:true);
        Console.SetOut(TextWriter.Null);
        int vr;
        try{Build(w,false);vr=Verify(w,false);}finally{Console.SetOut(so);}
        if(vr!=0)Console.WriteLine("[wp2cf] verify reported problems (migration/verify.json)");
        if(Env("WP2CF_NO_COMPARE")!="1")
        {
            await using var server=new LocalServer(w.Root+"/dist");
            Console.SetOut(TextWriter.Null);
            try{if(await Compare(w,new Args(["--n","12"]),server.Url)!=0){Console.SetOut(so);Console.WriteLine("[wp2cf] compare failed or skipped (see output above)");}}
            catch(ExitException e){Console.SetOut(so);Log(e.Message);Console.WriteLine("[wp2cf] compare failed or skipped (see output above)");}
            finally{Console.SetOut(so);}
        }
        string? preview=null;
        if(Env("WP2CF_NO_DEPLOY")!="1")
        {
            if(Env("CLOUDFLARE_API_TOKEN")!="")
            {
                try{preview=await Deploy(w,"preview");}catch(ExitException e){Console.WriteLine("[wp2cf] preview deploy failed: "+e.Message);}
            }
            else Console.WriteLine("[wp2cf] no Cloudflare credentials — skipped deploy (CLOUDFLARE_API_TOKEN)");
        }
        return Summary(w.Root,preview);
    }
    public static async Task<int> Main(string[] args)
    {
        try
        {
            var cmd=args.FirstOrDefault()??"help";
            var a=new Args(args.Skip(1).ToArray());
            if(cmd is "version" or "--version"){Console.WriteLine(Ver);return 0;}
            if(cmd is "help" or "--help" or "-h"){Help();return 0;}
            await Config();
            switch(cmd)
            {
                case "survey":if(a.Pos.Count==0||Falsy(a.Get("out")))throw Fail("usage: survey.php <url> --out <dir>",2);return await Survey(a.Pos[0],Workspace(a.Get("out")!));
                case "export":return await Export(Out(a),a);
                case "scaffold":return Scaffold(Out(a),a);
                case "build":return Build(Out(a),a.Flag("preview"));
                case "verify":return Verify(Out(a),a.Flag("strict-links"));
                case "compare":return await Compare(Out(a),a,a.Get("target")??throw Fail("usage: compare.php --out <dir> --target <url>",2));
                case "deploy":
                    if(a.Pos.Count!=2)throw Fail("usage: wp2cf deploy <workspace> preview",2);
                    Console.WriteLine(await Deploy(Workspace(Path.GetFullPath(a.Pos[0])),a.Pos[1]));return 0;
                case "summary":return Summary(a.Pos.FirstOrDefault()??".",a.Pos.Skip(1).FirstOrDefault());
                case "_html": // debugging aid: how a file parses and serializes
                {
                    var d=H.Dom(File.ReadAllText(a.Pos[0]));
                    Console.WriteLine(H.Inner(d.Body!)+"\n---\n"+H.Inner(d.Head!));
                    Console.WriteLine(Json.Enc(JsonValue.Create(H.Text(d.Body)),escapeUnicode:true));
                    Console.WriteLine(H.Qsa(d,"span").Count);
                    return 0;
                }
                case "_mtrand": { var r=new MtRand(7); var o=new List<int>(); for(int i=0;i<1500;i++)o.Add(r.Range(0,i%40==0?1000000:i%97)); Console.WriteLine(string.Join(",",o)); return 0; }
                case "migrate":return await Migrate(a);
                default:Help();return 2;
            }
        }
        catch(ExitException e){Log(e.Message);return e.Code;}
        catch(Exception e){Log(e.Message);return 1;}
    }
    // Version comes from the assembly (csproj <Version>, or /p:Version from the v* tag in CI), without the +commit suffix.
    static string Ver=>(typeof(Pipeline).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute),false).FirstOrDefault() as System.Reflection.AssemblyInformationalVersionAttribute)?.InformationalVersion.Split('+')[0]??"0.0.0";
    static void Help()=>Console.WriteLine($"""
        wp2cf {Ver} (C#) — WordPress to Cloudflare Workers static assets
        migrate <url> [workspace] [--full]
        survey <url> --out <ws>
        export --out <ws> [--sample] [--no-crawl] [--max-pages N] [--concurrency N]
        scaffold --out <ws> [--name NAME]
        build --out <ws> [--preview]
        verify --out <ws> [--strict-links]
        compare --out <ws> --target <url> [--paths /a/,/b/] [--n 12] [--height 3000]
        deploy <ws> preview
        summary <ws>
        """);
}
