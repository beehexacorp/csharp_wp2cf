// Shared helpers for the wp2cf pipeline (C# edition). Mirrors lib/util.php of php_wp2cf: same CLI argument rules,
// same JSON formatting (PHP json_encode style), same URL rules, same frontmatter format.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Wp2cf;

/// <summary>Thrown by Fail(): stops a command with a message and an exit code.</summary>
sealed class ExitException(string message, int code) : Exception(message) { public int Code { get; } = code; }

static class P
{
    public const string UA = "Mozilla/5.0 (compatible; wp2cf-migrator/1.0)";
    /// <summary>PHP's \s without the /u flag: ASCII whitespace only (.NET's \s also matches U+00A0).</summary>
    public const string S = @"[ \t\n\x0B\f\r]";
    public const string W = "[A-Za-z0-9_]";
    public const string WbL = "(?<![A-Za-z0-9_])";
    public const string WbR = "(?![A-Za-z0-9_])";
    static readonly char[] TrimSet = [' ', '\t', '\n', '\r', '\0', '\x0B'];
    public static readonly UTF8Encoding Utf8 = new(false);

    public static void Log(params string[] a) => Console.Error.WriteLine("[wp2cf] " + string.Join(' ', a));
    public static Exception Fail(string m, int code = 1) => new ExitException(m, code);

    /// <summary>PHP trim(): only " \t\n\r\0\x0B" (C# Trim() would also strip U+00A0).</summary>
    public static string Trim(string? s) => (s ?? "").Trim(TrimSet);
    public static string Trim(string? s, string chars) => (s ?? "").Trim(chars.ToCharArray());
    public static string RTrim(string? s, string chars) => (s ?? "").TrimEnd(chars.ToCharArray());
    /// <summary>PHP truthiness of a string: "" and "0" are false.</summary>
    public static bool Falsy(string? s) => string.IsNullOrEmpty(s) || s == "0";
    /// <summary>PHP `$a ?: $b` for strings.</summary>
    public static string? Or(string? a, string? b) => Falsy(a) ? b : a;

    static readonly Dictionary<(string, RegexOptions, bool), Regex> cache = [];
    /// <summary>A regex with PCRE semantics. Without the /u flag (unicode=false), PCRE's \s \w \d \b are ASCII-only, so
    /// they are rewritten to explicit ASCII classes (.NET's are Unicode). With /u, PHP enables UCP: Unicode classes like .NET.</summary>
    public static Regex R(string pattern, RegexOptions o = RegexOptions.None, bool unicode = false)
    {
        lock (cache)
        {
            if (!cache.TryGetValue((pattern, o, unicode), out var r))
                cache[(pattern, o, unicode)] = r = new Regex(unicode ? pattern : Pcre(pattern), o | RegexOptions.CultureInvariant);
            return r;
        }
    }
    public static string Pcre(string p)
    {
        const string ws = @" \t\n\x0B\f\r", wc = "A-Za-z0-9_";
        var sb = new StringBuilder(); bool inClass = false;
        for (int i = 0; i < p.Length; i++)
        {
            char c = p[i];
            if (c == '\\' && i + 1 < p.Length)
            {
                char n = p[i + 1];
                string? rep = (n, inClass) switch
                {
                    ('s', true) => ws, ('s', false) => "[" + ws + "]", ('S', false) => "[^" + ws + "]",
                    ('w', true) => wc, ('w', false) => "[" + wc + "]", ('W', false) => "[^" + wc + "]",
                    ('d', true) => "0-9", ('d', false) => "[0-9]", ('D', false) => "[^0-9]",
                    ('b', false) => "(?:(?<=[" + wc + "])(?![" + wc + "])|(?<![" + wc + "])(?=[" + wc + "]))",
                    _ => null,
                };
                if (rep != null) sb.Append(rep); else sb.Append(c).Append(n);
                i++; continue;
            }
            if (!inClass && c == '[')
            {
                inClass = true; sb.Append(c);
                if (i + 1 < p.Length && p[i + 1] == '^') { sb.Append('^'); i++; }
                if (i + 1 < p.Length && p[i + 1] == ']') { sb.Append(@"\]"); i++; }
                continue;
            }
            if (inClass && c == ']') inClass = false;
            sb.Append(c);
        }
        return sb.ToString();
    }
    public static bool Has(string input, string pattern, RegexOptions o = RegexOptions.None) => R(pattern, o).IsMatch(input);
    public static string Rx(string input, string pattern, string repl, RegexOptions o = RegexOptions.None) => R(pattern, o).Replace(input, repl);
    public static string Rx(string input, string pattern, MatchEvaluator f, RegexOptions o = RegexOptions.None) => R(pattern, o).Replace(input, f);
    /// <summary>preg_replace('/\s+/u', ' ', $s)</summary>
    public static string CollapseU(string s) => R(@"\s+", RegexOptions.None, true).Replace(s, " ");
    /// <summary>preg_replace('/\s+/', ' ', $s) (ASCII whitespace)</summary>
    public static string Collapse(string s) => R(@"\s+").Replace(s, " ");

    static readonly Regex EntRe = new(@"&(?:#([0-9]+)|#[xX]([0-9a-fA-F]+)|([A-Za-z][A-Za-z0-9]*));", RegexOptions.CultureInvariant);
    /// <summary>PHP html_entity_decode() defaults (ENT_QUOTES | ENT_SUBSTITUTE | ENT_HTML401): `&amp;name;` (HTML 4 names, not &amp;apos;)
    /// and numeric references, always with the semicolon.</summary>
    public static string HtmlEntityDecode(string s)
    {
        if (!s.Contains('&')) return s;
        return EntRe.Replace(s, m =>
        {
            if (m.Groups[3].Success)
            {
                var name = m.Groups[3].Value;
                if (name == "apos") return m.Value;
                var d = System.Net.WebUtility.HtmlDecode(m.Value);
                return d == m.Value ? m.Value : d;
            }
            long cp;
            try { cp = m.Groups[1].Success ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : Convert.ToInt64(m.Groups[2].Value, 16); }
            catch (OverflowException) { return m.Value; }
            catch (FormatException) { return m.Value; }
            bool ok = cp is 0x09 or 0x0A or 0x0D or >= 0x20 and <= 0x7E or >= 0xA0 and <= 0xD7FF or >= 0xE000 and <= 0x10FFFF;
            if (cp == 0x27) return "'";
            return ok ? char.ConvertFromUtf32((int)cp) : m.Value;
        });
    }

    /// <summary>base_convert(substr(sha1($s), 0, 12), 16, 36)</summary>
    public static string Hash36(string s)
    {
        var hex = Convert.ToHexStringLower(SHA1.HashData(Utf8.GetBytes(s)))[..12];
        long n = Convert.ToInt64(hex, 16);
        if (n == 0) return "0";
        var sb = new StringBuilder();
        while (n > 0) { sb.Insert(0, "0123456789abcdefghijklmnopqrstuvwxyz"[(int)(n % 36)]); n /= 36; }
        return sb.ToString();
    }

    public static string RawUrlEncode(string s)
    {
        var sb = new StringBuilder();
        foreach (var b in Utf8.GetBytes(s))
        {
            if (b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' || b == '-' || b == '_' || b == '.' || b == '~') sb.Append((char)b);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }
    /// <summary>rawurlencode() of every path segment: /a b/c → /a%20b/c</summary>
    public static string EncPath(string p) => string.Join('/', p.Split('/').Select(RawUrlEncode));
    public static string RawUrlDecode(string s) => PercentDecode(s, false);
    public static string UrlDecode(string s) => PercentDecode(s, true);
    static string PercentDecode(string s, bool plus)
    {
        if (!s.Contains('%') && !(plus && s.Contains('+'))) return s;
        var bytes = new List<byte>(s.Length);
        var src = Utf8.GetBytes(s);
        for (int i = 0; i < src.Length; i++)
        {
            if (src[i] == '%' && i + 2 < src.Length && Uri.IsHexDigit((char)src[i + 1]) && Uri.IsHexDigit((char)src[i + 2]))
            { bytes.Add(Convert.ToByte(Encoding.ASCII.GetString(src, i + 1, 2), 16)); i += 2; }
            else if (plus && src[i] == '+') bytes.Add((byte)' ');
            else bytes.Add(src[i]);
        }
        return Utf8.GetString(bytes.ToArray());
    }
    public static string EscHtml(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    public static string Attr(string s) => s.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");
    /// <summary>mb_strlen / mb_substr count code points, not UTF-16 units.</summary>
    public static int MbStrlen(string s) => s.EnumerateRunes().Count();
    public static string MbSubstr(string s, int n)
    {
        var sb = new StringBuilder(); int i = 0;
        foreach (var r in s.EnumerateRunes()) { if (i++ >= n) break; sb.Append(r.ToString()); }
        return sb.ToString();
    }
    /// <summary>substr() counts bytes: cut the UTF-8 bytes; a split character becomes U+FFFD like json_encode's substitution.</summary>
    public static string SubstrBytes(string s, int n)
    {
        var b = Utf8.GetBytes(s);
        return b.Length <= n ? s : Utf8.GetString(b, 0, n);
    }
    public static string Gmdate() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'+00:00'", CultureInfo.InvariantCulture);

    /// <summary>PHP strtolower(): ASCII only.</summary>
    public static string AsciiLower(string s) => string.Create(s.Length, s, (span, src) => { for (int i = 0; i < src.Length; i++) span[i] = src[i] is >= 'A' and <= 'Z' ? (char)(src[i] + 32) : src[i]; });
    public static string Slugify(string s)
    {
        s = s.ToLowerInvariant().Replace("đ", "d");
        s = Rx(s.Normalize(NormalizationForm.FormD), @"\p{Mn}", "");
        s = Trim(Rx(s, "[^a-z0-9]+", "-"), "-");
        if (s.Length > 80) s = s[..80];
        return s == "" ? "item" : s;
    }

    // ---------- files ----------
    public static JsonNode? ReadJson(string p)
    {
        if (!File.Exists(p)) return null;
        try { return JsonNode.Parse(File.ReadAllText(p), documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true }); } catch { return null; }
    }
    public static void WriteFile(string p, string v) { Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, v, Utf8); }
    public static void WriteBytes(string p, byte[] v) { Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllBytes(p, v); }
    public static void WriteJson(string p, JsonNode? v) => WriteFile(p, Json.Enc(v, pretty: true) + "\n");
    /// <summary>All files below dir: relative path ('/a/b') => size, sorted.</summary>
    public static SortedDictionary<string, long> ListFiles(string dir)
    {
        var o = new SortedDictionary<string, long>(StringComparer.Ordinal);
        if (!Directory.Exists(dir)) return o;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            o["/" + Path.GetRelativePath(dir, f).Replace('\\', '/')] = new FileInfo(f).Length;
        return o;
    }
    public static void CopyTree(string src, string dst)
    {
        foreach (var rel in ListFiles(src).Keys) { Directory.CreateDirectory(Path.GetDirectoryName(dst + rel)!); File.Copy(src + rel, dst + rel, true); }
    }

    /// <summary>Frontmatter: `key: &lt;json&gt;` lines (JSON ⊂ YAML) — trivially parseable, still human-editable.</summary>
    public static string Frontmatter(JsonObject obj, string body)
    {
        var lines = new List<string>();
        foreach (var (k, v) in obj) if (v != null) lines.Add(k + ": " + Json.Enc(v));
        return "---\n" + string.Join("\n", lines) + "\n---\n" + body + "\n";
    }
    public static (JsonObject, string) ParseFrontmatter(string raw)
    {
        var m = R(@"\A---\r?\n(.*?)\r?\n---\r?\n?", RegexOptions.Singleline).Match(raw);
        if (!m.Success) return (new JsonObject(), raw);
        var fm = new JsonObject();
        foreach (var line in R(@"\r?\n").Split(m.Groups[1].Value))
        {
            var mm = R(@"^([A-Za-z0-9_]+):" + S + "*(.*)$").Match(line);
            if (!mm.Success) continue;
            JsonNode? v = null;
            try { v = JsonNode.Parse(mm.Groups[2].Value); } catch { }
            fm[mm.Groups[1].Value] = v;
        }
        return (fm, raw[m.Length..]);
    }

    // ---------- URLs ----------
    public static List<string> SiteHosts(string origin)
    {
        var h = Rx(ParseUrl(origin)?.Host ?? "", @"^www\.", "");
        return [h, "www." + h];
    }

    /// <summary>Close to PHP parse_url(): scheme, host, port, path, query, fragment (null = absent).</summary>
    public sealed record Url(string? Scheme, string? Host, string? Port, string? Path, string? Query, string? Fragment);
    public static Url? ParseUrl(string u)
    {
        var m = R(@"^(?:([A-Za-z][A-Za-z0-9+.-]*):)?(?://([^/?#]*))?([^?#]*)(?:\?([^#]*))?(?:#(.*))?$", RegexOptions.Singleline).Match(u);
        if (!m.Success) return null;
        string? host = null, port = null;
        if (m.Groups[2].Success)
        {
            var auth = m.Groups[2].Value;
            var at = auth.LastIndexOf('@'); if (at >= 0) auth = auth[(at + 1)..];
            var pm = R(@"^(.*?)(?::([0-9]*))?$").Match(auth);
            host = pm.Groups[1].Value; port = pm.Groups[2].Success && pm.Groups[2].Value != "" ? pm.Groups[2].Value : null;
            if (host == "") host = null;
        }
        return new Url(m.Groups[1].Success ? m.Groups[1].Value : null, host, port,
            m.Groups[3].Value == "" ? null : m.Groups[3].Value,
            m.Groups[4].Success ? m.Groups[4].Value : null, m.Groups[5].Success ? m.Groups[5].Value : null);
    }
    public static string OriginOf(Url b) => (b.Scheme ?? "https") + "://" + b.Host + (b.Port != null ? ":" + b.Port : "");

    /// <summary>Resolve u against base like new URL(u, base). Returns parsed parts (host lowercased, dot segments removed) or null.</summary>
    public static Url? ResolveUrl(string u, string @base)
    {
        u = Trim(HtmlEntityDecode(u));
        if (u == "" || Has(u, "^(mailto|tel|javascript|data|sms):", RegexOptions.IgnoreCase)) return null;
        if (u.StartsWith("//")) u = (ParseUrl(@base)?.Scheme ?? "https") + ":" + u;
        var b = ParseUrl(@base);
        if (b?.Host == null) return null;
        if (!Has(u, "^[a-z][a-z0-9+.-]*://", RegexOptions.IgnoreCase))
        {
            var origin = OriginOf(b);
            if (u.StartsWith('/')) u = origin + u;
            else if (u.StartsWith('?')) u = origin + (b.Path ?? "/") + u;
            else if (u.StartsWith('#')) u = origin + (b.Path ?? "/") + (b.Query != null ? "?" + b.Query : "") + u;
            else u = origin + Rx(b.Path ?? "/", "[^/]*$", "") + u;
        }
        var p = ParseUrl(u);
        if (p?.Host == null || !(string.Equals(p.Scheme, "http", StringComparison.OrdinalIgnoreCase) || string.Equals(p.Scheme, "https", StringComparison.OrdinalIgnoreCase))) return null;
        var segs = new List<string>();
        foreach (var s in (p.Path ?? "/").Split('/')) { if (s == "..") { if (segs.Count > 0) segs.RemoveAt(segs.Count - 1); } else if (s != ".") segs.Add(s); }
        var path = string.Join('/', segs);
        if (path == "" || path[0] != '/') path = "/" + path.TrimStart('/');
        return p with { Path = path, Host = AsciiLower(p.Host) };
    }
    /// <summary>Path of a URL if it belongs to the site, else null. Keeps trailing slash, drops query/hash.</summary>
    public static string? SitePath(string? u, string @base, IList<string> hosts)
    {
        if (u == null) return null;
        var p = ResolveUrl(u, @base);
        if (p == null || !hosts.Contains(p.Host!)) return null;
        return DecodedPath(p.Path!);
    }

    /// <summary>Percent-decode a URL path and remove dot segments again (decoded_path() in PHP). Null for NUL bytes.</summary>
    public static string? DecodedPath(string path)
    {
        var d = RawUrlDecode(path);
        if (d.Contains('\0')) return null;
        var segs = new List<string>();
        foreach (var s in d.Split('/')) { if (s == "..") { if (segs.Count > 1) segs.RemoveAt(segs.Count - 1); } else if (s != ".") segs.Add(s); }
        d = string.Join('/', segs);
        return (d == "" || d[0] != '/') ? "/" + d.TrimStart('/') : d;
    }

    public const string ContentQuery = @"^(query-[0-9]+-page|paged|page|page_id|p|cat|tag|author|m|year|monthnum|day|cpage|e-page-[A-Za-z0-9_-]+|product-page)$";
    public sealed record QueryPath(string From, string To, string Base, string Key);
    /// <summary>/blogs/?query-9-page=2 → from=/blogs/?query-9-page=2, to=/blogs/query-9-page/2/, base=/blogs/, key=query-9-page=2</summary>
    public static QueryPath? QueryPathOf(string u, string @base, IList<string> hosts)
    {
        var p = ResolveUrl(u, @base);
        if (p == null || !hosts.Contains(p.Host!) || Falsy(p.Query)) return null;
        var kept = ParseStrPairs(p.Query!).Where(kv => Has(kv.Item1, ContentQuery) && Has(kv.Item2, "^[A-Za-z0-9_-]+$")).ToList();
        if (kept.Count == 0) return null;
        kept = kept.OrderBy(kv => kv.Item1, StringComparer.Ordinal).ToList();
        var basePath = DecodedPath(p.Path!);
        if(basePath==null)return null;
        var key = string.Join('&', kept.Select(kv => kv.Item1 + "=" + kv.Item2));
        var dir = basePath.EndsWith('/') ? basePath : basePath + "/";
        var to = dir + string.Concat(kept.Select(kv => Has(kv.Item1, "^(paged|page)$") ? $"page/{kv.Item2}/" : $"{kv.Item1}/{kv.Item2}/"));
        return new QueryPath(basePath + "?" + key, to, basePath, key);
    }
    public static List<(string, string)> ParseStrPairs(string q)
    {
        var o = new List<(string, string)>();
        foreach (var part in q.Split('&')) { if (part == "") continue; var kv = part.Split('=', 2); o.Add((UrlDecode(kv[0]), UrlDecode(kv.Length > 1 ? kv[1] : ""))); }
        return o;
    }
    /// <summary>Rewrite absolute same-site URLs to root-relative: https://site.com/a -> /a ; https:\/\/site.com\/a -> \/a</summary>
    public static string Relativize(string s, IList<string> hosts)
    {
        foreach (var h in hosts)
        {
            var esc = Regex.Escape(h);
            s = Rx(s, @"https?:\\/\\/" + esc + @"(?:\\/|(?=[""'" + S[1..^1] + @"?#)<,]|$))", @"\/");
            s = Rx(s, @"(?<![A-Za-z0-9_.-])(?:https?:)?//" + esc + @"(?:/|(?=[""'" + S[1..^1] + @"?#)<,]|$))", "/");
        }
        return s;
    }

    public sealed record Ws(string Root, string Survey, string Raw, string Report, string Content, string Data, string Public);
    public static Ws Workspace(string dir) => new(dir, $"{dir}/migration/survey.json", $"{dir}/migration/raw", $"{dir}/migration/report.md", $"{dir}/content", $"{dir}/content/_data", $"{dir}/public");
    /// <summary>realpath($p) ?: $p</summary>
    public static string RealPath(string p)
    {
        var f = Path.GetFullPath(p);
        if (!Directory.Exists(f) && !File.Exists(f)) return p;
        f = f.TrimEnd('/');
        return f == "" ? "/" : f;
    }
}

/// <summary>CLI args: --key value | --key=value | --flag ; positionals in Pos (same rules as cli_args() in PHP).</summary>
sealed class Args
{
    public List<string> Pos { get; } = [];
    readonly Dictionary<string, string?> o = [];
    public Args(string[] argv)
    {
        for (int i = 0; i < argv.Length; i++)
        {
            var a = argv[i];
            if (a.StartsWith("--"))
            {
                var kv = a[2..].Split('=', 2);
                if (kv.Length == 2) o[kv[0]] = kv[1];
                else if (i + 1 < argv.Length && !argv[i + 1].StartsWith("--")) o[kv[0]] = argv[++i];
                else o[kv[0]] = null; // flag (true)
            }
            else Pos.Add(a);
        }
    }
    public bool Has(string k) => o.ContainsKey(k);
    /// <summary>!empty($a[k])</summary>
    public bool Flag(string k) => o.TryGetValue(k, out var v) && (v == null || !P.Falsy(v));
    public string? Get(string k) => o.TryGetValue(k, out var v) ? v ?? "1" : null;
    public int Int(string k, int def) => o.TryGetValue(k, out var v) ? (int.TryParse(v, out var n) ? n : (v == null ? 1 : 0)) : def;
}

/// <summary>JSON written the way PHP's json_encode writes it, plus PHP-like access to decoded JSON.</summary>
static class Json
{
    /// <summary>pretty = JSON_PRETTY_PRINT (4 spaces), escapeSlashes / escapeUnicode = PHP defaults when the flags are absent.
    /// An empty object is written as [] (PHP has no empty-object/empty-array distinction for arrays).</summary>
    public static string Enc(JsonNode? n, bool pretty = false, bool escapeSlashes = false, bool escapeUnicode = false)
    {
        var sb = new StringBuilder();
        Write(sb, n, pretty, 0, escapeSlashes, escapeUnicode);
        return sb.ToString();
    }
    static void Write(StringBuilder sb, JsonNode? n, bool pretty, int depth, bool sl, bool uni)
    {
        switch (n)
        {
            case null: sb.Append("null"); break;
            case JsonObject o:
                if (o.Count == 0) { sb.Append("[]"); break; }
                sb.Append('{');
                int i = 0;
                foreach (var (k, v) in o)
                {
                    if (i++ > 0) sb.Append(',');
                    if (pretty) sb.Append('\n').Append(' ', 4 * (depth + 1));
                    Str(sb, k, sl, uni); sb.Append(pretty ? ": " : ":");
                    Write(sb, v, pretty, depth + 1, sl, uni);
                }
                if (pretty) sb.Append('\n').Append(' ', 4 * depth);
                sb.Append('}');
                break;
            case JsonArray a:
                if (a.Count == 0) { sb.Append("[]"); break; }
                sb.Append('[');
                for (int j = 0; j < a.Count; j++)
                {
                    if (j > 0) sb.Append(',');
                    if (pretty) sb.Append('\n').Append(' ', 4 * (depth + 1));
                    Write(sb, a[j], pretty, depth + 1, sl, uni);
                }
                if (pretty) sb.Append('\n').Append(' ', 4 * depth);
                sb.Append(']');
                break;
            case JsonValue v:
                if (v.TryGetValue<JsonElement>(out var e))
                {
                    switch (e.ValueKind)
                    {
                        case JsonValueKind.String: Str(sb, e.GetString()!, sl, uni); break;
                        case JsonValueKind.Number: sb.Append(e.TryGetInt64(out var l) ? l.ToString(CultureInfo.InvariantCulture) : Dbl(e.GetDouble())); break;
                        case JsonValueKind.True: sb.Append("true"); break;
                        case JsonValueKind.False: sb.Append("false"); break;
                        default: sb.Append("null"); break;
                    }
                }
                else if (v.TryGetValue<string>(out var s)) Str(sb, s, sl, uni);
                else if (v.TryGetValue<bool>(out var bo)) sb.Append(bo ? "true" : "false");
                else if (v.TryGetValue<double>(out var d)) sb.Append(Dbl(d));
                else if (v.TryGetValue<float>(out var f)) sb.Append(Dbl(f));
                else sb.Append(v.ToJsonString());
                break;
        }
    }
    /// <summary>PHP json_encode (serialize_precision -1): 100.0 is written as 100, 1e20 as 1.0e+20.</summary>
    static string Dbl(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d)) return "0";
        if (d == Math.Floor(d) && Math.Abs(d) < 1e15) return d.ToString("0", CultureInfo.InvariantCulture);
        var r = d.ToString("R", CultureInfo.InvariantCulture);
        if (r.Contains('E')) { var parts = r.Split('E'); var m = parts[0].Contains('.') ? parts[0] : parts[0] + ".0"; var e = int.Parse(parts[1], CultureInfo.InvariantCulture); r = m + "e" + (e < 0 ? "-" : "+") + Math.Abs(e); }
        return r;
    }
    static void Str(StringBuilder sb, string s, bool sl, bool uni)
    {
        sb.Append('"');
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '/': sb.Append(sl ? "\\/" : "/"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else if (char.IsSurrogate(c))
                    {
                        if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                        {
                            if (uni) sb.Append("\\u").Append(((int)c).ToString("x4")).Append("\\u").Append(((int)s[i + 1]).ToString("x4"));
                            else sb.Append(c).Append(s[i + 1]);
                            i++;
                        }
                        else sb.Append(uni ? "\\ufffd" : "�"); // JSON_INVALID_UTF8_SUBSTITUTE
                    }
                    else if (c >= 0x80 && (uni || c == '\u2028' || c == '\u2029')) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    // ----- PHP-like access to decoded JSON -----
    public static JsonObject Obj(JsonNode? n) => n as JsonObject ?? [];
    public static JsonArray Arr(JsonNode? n) => n as JsonArray ?? (n is JsonObject o ? [.. o.Select(kv => kv.Value?.DeepClone())] : []);
    /// <summary>Values of a JSON array or object (PHP arrays are both).</summary>
    public static IEnumerable<JsonNode?> Vals(JsonNode? n) => n is JsonArray a ? a : n is JsonObject o ? o.Select(kv => kv.Value) : [];
    public static string? Str(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s)) return s;
        if (v.TryGetValue<JsonElement>(out var e)) return e.ValueKind switch
        {
            JsonValueKind.String => e.GetString(), JsonValueKind.Number => e.GetRawText(),
            JsonValueKind.True => "1", JsonValueKind.False => "", _ => null,
        };
        if (v.TryGetValue<bool>(out var b)) return b ? "1" : "";
        return v.ToJsonString();
    }
    public static long? Long(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<JsonElement>(out var e) && e.ValueKind == JsonValueKind.Number) return e.TryGetInt64(out var l) ? l : (long)e.GetDouble();
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l2)) return l2;
        if (v.TryGetValue<double>(out var d)) return (long)d;
        var s = Str(n);
        return long.TryParse(s, out var x) ? x : null;
    }
    public static bool IsInt(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && Long(n) is not null && !(Str(n) ?? "").Contains('.');
    /// <summary>PHP !empty($x)</summary>
    public static bool Truthy(JsonNode? n) => n switch
    {
        null => false,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.Null => false,
            JsonValueKind.Number => (Str(v) ?? "0") is var s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d != 0,
            JsonValueKind.String => !P.Falsy(Str(v)),
            _ => false,
        },
        _ => false,
    };
    public static JsonNode? At(JsonNode? n, params string[] path)
    {
        foreach (var k in path) { if (n is JsonObject o && o.TryGetPropertyValue(k, out var x)) n = x; else return null; }
        return n;
    }
    public static JsonNode? At0(JsonNode? n, int i) => n is JsonArray a && i < a.Count ? a[i] : n is JsonObject o && o.TryGetPropertyValue(i.ToString(), out var x) ? x : null;
    public static JsonArray StrArr(IEnumerable<string?> xs) { var a = new JsonArray(); foreach (var x in xs) a.Add(x == null ? null : JsonValue.Create(x)); return a; }
    public static List<string> Strings(JsonNode? n) => Vals(n).Select(Str).Where(s => s != null).Select(s => s!).ToList();
    public static JsonNode? C(JsonNode? n) => n?.DeepClone();
}
