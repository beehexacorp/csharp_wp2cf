using System.Diagnostics;
using System.Text.Json.Nodes;
using static Wp2cf.P;
namespace Wp2cf;

static partial class Pipeline
{
    static bool Explicit(string key)=>Environment.GetEnvironmentVariable(key)!=null;
    static string SkillDir=>Or(Env("WP2CF_SKILL_DIR"),Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../..")))!;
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
    static int Summary(Ws w,string? preview=null)
    {
        var s=ReadJson(w.Survey);var e=Read(w,"export");var v=Read(w,"verify");var c=Json.Vals(ReadJson(w.Root+"/migration/compare/report.json")).ToArray();
        var d=c.Where(x=>Json.At(x,"diffPct")!=null).ToArray();
        JsonNode visual=d.Length>0?new JsonObject{["avgDiffPct"]=Math.Round(d.Average(x=>Json.At(x,"diffPct")!.GetValue<double>()),2),
            ["worst"]=Json.StrArr(d.Take(5).Select(x=>$"{Sx(x,"viewport")} {Sx(x,"path")} {Sx(x,"diffPct")}%"))}
            :JsonValue.Create(c.FirstOrDefault() is {} first?(HasValue(first,"skipped")?"skipped: "+Sx(first,"reason"):"no screenshots succeeded (see migration/compare/report.json)"):"skipped")!;
        Print(new JsonObject{["workspace"]=w.Root,["mode"]=HasValue(e,"sample")?"sample (3 pages)":"full",["preview"]=preview,["origin"]=Json.C(Json.At(s,"origin")),
            ["risks"]=Json.C(Json.At(s,"risks")),["export"]=e,["coverage"]=Json.C(Json.At(v,"coverage")),["missingOld"]=Json.Vals(Json.At(v,"missingOld")).Count(),
            ["brokenInternal"]=Json.C(Json.At(v,"brokenInternal")),["assetsLeftOnOrigin"]=Json.Vals(Json.At(v,"assetsLeftOnOrigin")).Count(),
            ["pagesWithForms"]=Json.C(Json.At(v,"pagesWithForms")),["visual"]=visual});
        return 0;
    }
    static async Task<string?> Deploy(Ws w,string mode)
    {
        if(mode!="preview")throw Fail("only preview deployment is supported in this early release",2);
        if(Env("WP2CF_NO_DEPLOY")=="1")throw Fail("deployment disabled by WP2CF_NO_DEPLOY",2);
        if(Env("CLOUDFLARE_API_TOKEN")=="")throw Fail("preview deploy requires an existing Cloudflare API token",2);
        Build(w,true);
        if(Verify(w,false)!=0)throw Fail("verification failed, preview not deployed");
        var config=Jsonc(Safe(w.Root,"wrangler.jsonc"))??throw Fail("run scaffold first");
        var name=Sx(Json.At(config,"env","preview"),"name");
        if(name==""||!Has(name,"^[a-z0-9][a-z0-9-]{0,62}$"))throw Fail("invalid preview Worker name");
        var path=Safe(w.Root,"wrangler.preview-"+Guid.NewGuid().ToString("N")+".json");
        WriteJson(path,new JsonObject{["name"]=name,["compatibility_date"]=Sx(config,"compatibility_date","2026-11-01"),["workers_dev"]=true,
            ["assets"]=new JsonObject{["directory"]="./dist",["not_found_handling"]="404-page",
                ["html_handling"]=Sx(Json.At(config,"assets"),"html_handling","auto-trailing-slash")},["routes"]=new JsonArray()});
        var r=await Run("npx",["--yes","wrangler@4","deploy","--config",path],w.Root);
        if(r.Code!=0)throw Fail($"Wrangler preview deployment failed (exit {r.Code})");
        return R(@"https://[a-z0-9.-]+\.workers\.dev").Match(r.Output).Value is {Length:>0} url?url:null;
    }
    static async Task<int> Migrate(Args a)
    {
        var input=a.Pos.FirstOrDefault()??throw Fail("migrate requires a WordPress URL",2);
        if(!Uri.TryCreate(UrlInput(input),UriKind.Absolute,out var uri)||uri.Host=="")throw Fail("invalid WordPress URL",2);
        var ws=a.Pos.Skip(1).FirstOrDefault()??Path.Combine(Or(Env("WP2CF_WORKSPACE"),Path.Combine(Directory.GetCurrentDirectory(),"wp2cf-sites"))!,uri.Host.StartsWith("www.")?uri.Host[4..]:uri.Host);
        var w=Workspace(Path.GetFullPath(ws));
        var code=await Survey(input,w);if(code!=0)return code;
        await Export(w,a,!a.Flag("full"));
        Scaffold(w,a);
        Build(w,true);
        var verification=Verify(w,false);
        if(Env("WP2CF_NO_COMPARE")!="1")
        {
            await using var server=new LocalServer(w.Root+"/dist");
            await Compare(w,new Args([]),server.Url);
        }
        string? preview=null;
        if(verification==0&&Env("WP2CF_NO_DEPLOY")!="1"&&Env("CLOUDFLARE_API_TOKEN")!="")preview=await Deploy(w,"preview");
        Summary(w,preview);
        return verification;
    }
    public static async Task<int> Main(string[] args)
    {
        try
        {
            var cmd=args.FirstOrDefault()??"help";
            var a=new Args(args.Skip(1).ToArray());
            if(cmd is "version" or "--version"){Console.WriteLine("0.1.0");return 0;}
            if(cmd is "help" or "--help" or "-h"){Help();return 0;}
            await Config();
            switch(cmd)
            {
                case "survey":return await Survey(a.Pos.FirstOrDefault()??throw Fail("survey requires a URL",2),Out(a,true));
                case "export":return await Export(Out(a,true),a,a.Flag("sample"));
                case "scaffold":return Scaffold(Out(a,true),a);
                case "build":return Build(Out(a),a.Flag("preview"));
                case "verify":return Verify(Out(a),a.Flag("strict-links"));
                case "compare":return await Compare(Out(a),a,a.Get("target")??throw Fail("compare requires --target",2));
                case "deploy":
                    if(a.Pos.Count!=2)throw Fail("usage: wp2cf deploy <workspace> preview",2);
                    Console.WriteLine(await Deploy(Workspace(Path.GetFullPath(a.Pos[0])),a.Pos[1]));return 0;
                case "summary":return Summary(Workspace(Path.GetFullPath(a.Pos.FirstOrDefault()??".")),a.Pos.Skip(1).FirstOrDefault());
                case "migrate":return await Migrate(a);
                default:Help();return 2;
            }
        }
        catch(ExitException e){Log(e.Message);return e.Code;}
        catch(Exception e){Log(e.Message);return 1;}
    }
    static void Help()=>Console.WriteLine("""
        wp2cf 0.1.0 (C#) — WordPress to Cloudflare Workers static assets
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
