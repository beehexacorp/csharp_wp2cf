using System.Text;
using System.Text.Json.Nodes;
using static Wp2cf.P;
namespace Wp2cf;

/// <summary>strcmp(): byte order of the UTF-8 strings.</summary>
sealed class ByteOrder : IComparer<string>
{
    public static readonly ByteOrder I = new();
    public int Compare(string? x, string? y)
    {
        x ??= ""; y ??= "";
        int n = Math.Min(x.Length, y.Length);
        for (int i = 0; i < n; i++)
        {
            char a = x[i], b = y[i];
            if (a == b) continue;
            // UTF-16 order equals UTF-8 byte order except surrogates (U+10000+) versus U+E000..U+FFFF
            bool sa = char.IsSurrogate(a), sb = char.IsSurrogate(b);
            if (sa != sb && (a >= 0xD800 && b >= 0xD800)) return sa ? 1 : -1;
            return a < b ? -1 : 1;
        }
        return x.Length.CompareTo(y.Length);
    }
}

static partial class Pipeline
{
    static string Sx(JsonNode? n, string k, string fallback = "") => Json.Str(Json.At(n, k)) ?? fallback;
    static string? Sn(JsonNode? n, params string[] k) => Json.Str(Json.At(n, k));
    static bool HasValue(JsonNode? n, string k) => Json.Truthy(Json.At(n, k));
    static JsonNode? Read(Ws w, string name) => ReadJson($"{w.Root}/migration/{name}.json");
    static void Save(Ws w, string name, JsonNode? n) => WriteJson($"{w.Root}/migration/{name}.json", n);
    static string Env(string key) => Environment.GetEnvironmentVariable(key) ?? "";
    /// <summary>echo json_encode($v, JSON_PRETTY_PRINT | JSON_UNESCAPED_SLASHES)</summary>
    static void Print(JsonNode? n) => Console.WriteLine(Json.Enc(n, true, escapeUnicode: true));
    static Ws Out(Args a) => Workspace(RealPath(a.Get("out") ?? "."));
    static JsonObject JObj(params (string K, JsonNode? V)[] kv) { var o = new JsonObject(); foreach (var (k, v) in kv) o[k] = v; return o; }
    static JsonValue JV(string s) => JsonValue.Create(s);
    /// <summary>Values (strings) of a JSON map as an ordered dictionary.</summary>
    static OrderedDictionary<string, string> StrMap(JsonNode? n)
    {
        var d = new OrderedDictionary<string, string>();
        if (n is JsonObject o) foreach (var (k, v) in o) d[k] = Json.Str(v) ?? "";
        return d;
    }
    static JsonObject MapNode(IEnumerable<KeyValuePair<string, string>> m) { var o = new JsonObject(); foreach (var (k, v) in m) o[k] = v; return o; }
}
