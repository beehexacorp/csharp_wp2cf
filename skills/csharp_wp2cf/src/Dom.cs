// HTML DOM helpers on AngleSharp, made to behave like PHP 8.4+ Dom\HTMLDocument (Lexbor): parsing with scripting OFF
// (so <noscript> content is markup), querySelector does not look inside <template> content, and the serializer
// follows the HTML5 fragment serialization algorithm the way PHP writes it: attribute values escape only & " and
// U+00A0; text escapes & < > and U+00A0; raw text in script/style/xmp/iframe/noembed/noframes/plaintext; a template
// serializes its content; comments verbatim.
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;

namespace Wp2cf;

static class H
{
    static readonly HtmlParser Parser = new(new HtmlParserOptions { IsScripting = false });
    public static IDocument Dom(string html) { lock (Parser) return Parser.ParseDocument(html); }

    static readonly HashSet<string> Void = ["area", "base", "basefont", "bgsound", "br", "col", "embed", "frame", "hr", "img", "input", "keygen", "link", "meta", "param", "source", "track", "wbr"];
    static readonly HashSet<string> Raw = ["style", "script", "xmp", "iframe", "noembed", "noframes", "plaintext"];

    public static List<IElement> Qsa(INode root, string sel)
    {
        try
        {
            return root switch
            {
                IDocument d => [.. d.QuerySelectorAll(sel)],
                IElement e => [.. e.QuerySelectorAll(sel)],
                IDocumentFragment f => [.. f.QuerySelectorAll(sel)],
                _ => [],
            };
        }
        catch (Exception) { return []; }
    }
    public static IElement? Qs(INode root, string sel) { var l = Qsa(root, sel); return l.Count > 0 ? l[0] : null; }
    public static bool Matches(IElement e, string sel) { try { return e.Matches(sel); } catch (Exception) { return false; } }
    public static IElement? Closest(IElement e, string sel)
    {
        for (IElement? c = e; c != null; c = c.ParentElement) if (Matches(c, sel)) return c;
        return null;
    }
    /// <summary>Element children (a template's content is not among its children).</summary>
    public static List<IElement> Kids(IElement e) => [.. e.ChildNodes.OfType<IElement>()];
    public static string? Attr(IElement? e, string name) => e?.GetAttribute(name);
    public static string Text(INode? n)
    {
        if (n == null) return "";
        if (n is IText t) return t.Data;
        if (n is IComment) return "";
        var sb = new StringBuilder();
        void Walk(INode x) { foreach (var c in x.ChildNodes) { if (c is IText tt) sb.Append(tt.Data); else if (c is IElement) Walk(c); } }
        Walk(n);
        return sb.ToString();
    }
    public static string OwnText(IElement e) { var sb = new StringBuilder(); foreach (var c in e.ChildNodes) if (c is IText t) sb.Append(t.Data); return sb.ToString(); }

    /// <summary>Serialized attribute name: xlink:, xml: and xmlns: prefixes from the namespace, as the HTML serializer does.</summary>
    public static string AttrName(IAttr a) => a.NamespaceUri switch
    {
        "http://www.w3.org/1999/xlink" => "xlink:" + a.LocalName,
        "http://www.w3.org/XML/1998/namespace" => "xml:" + a.LocalName,
        "http://www.w3.org/2000/xmlns/" => a.LocalName == "xmlns" ? "xmlns" : "xmlns:" + a.LocalName,
        _ => a.Name,
    };
    static IEnumerable<INode> Children(INode n) => n is IHtmlTemplateElement t ? t.Content.ChildNodes : n.ChildNodes;
    static void EscAttr(StringBuilder sb, string s) { foreach (var c in s) sb.Append(c switch { '&' => "&amp;", '"' => "&quot;", ' ' => "&nbsp;", _ => c.ToString() }); }
    static void EscText(StringBuilder sb, string s) { foreach (var c in s) sb.Append(c switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", ' ' => "&nbsp;", _ => c.ToString() }); }
    static void Ser(StringBuilder sb, INode n, string? parent)
    {
        switch (n)
        {
            case IText t:
                if (parent != null && Raw.Contains(parent)) sb.Append(t.Data); else EscText(sb, t.Data);
                break;
            case IComment c: sb.Append("<!--").Append(c.Data).Append("-->"); break;
            case IElement e:
                var name = e.LocalName;
                sb.Append('<').Append(name);
                foreach (var a in e.Attributes) { sb.Append(' ').Append(AttrName(a)).Append("=\""); EscAttr(sb, a.Value); sb.Append('"'); }
                sb.Append('>');
                if (Void.Contains(name) && e.NamespaceUri == "http://www.w3.org/1999/xhtml") break;
                foreach (var c in Children(e)) Ser(sb, c, name);
                sb.Append("</").Append(name).Append('>');
                break;
            case IDocumentType: break;
        }
    }
    public static string Outer(IElement e) { var sb = new StringBuilder(); Ser(sb, e, null); return sb.ToString(); }
    public static string Inner(IElement e) { var sb = new StringBuilder(); foreach (var c in Children(e)) Ser(sb, c, e.LocalName); return sb.ToString(); }
    /// <summary>outer() in PHP: element HTML, else the node's text.</summary>
    public static string OuterNode(INode n) => n is IElement e ? Outer(e) : n.TextContent ?? "";
}
