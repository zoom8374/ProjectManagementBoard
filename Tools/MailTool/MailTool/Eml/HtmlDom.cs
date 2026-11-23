using System.Net;
using System.Text.RegularExpressions;

namespace MailTool.Eml
{
    /// <summary>One HTML element (Tag set) or text run (Text set) of a mail body.</summary>
    public sealed class HtmlNode
    {
        public string Tag { get; init; } = "";
        public string? Text { get; init; }
        public Dictionary<string, string> Attrs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<HtmlNode> Children { get; } = new();
        public HtmlNode? Parent { get; set; }

        public string Attr(string name) => Attrs.TryGetValue(name, out var v) ? v : "";

        /// <summary>One CSS property of the style attribute ("color", "font-size"…), lower case, or "".</summary>
        public string Style(string property)
        {
            foreach (var part in Attr("style").Split(';'))
            {
                int c = part.IndexOf(':');
                if (c > 0 && part[..c].Trim().Equals(property, StringComparison.OrdinalIgnoreCase))
                    return part[(c + 1)..].Replace("!important", "").Trim();
            }
            return "";
        }
    }

    /// <summary>
    /// A forgiving HTML reader for mail bodies: unclosed tags, stray end tags and unknown tags (mail editors add their own)
    /// are tolerated. Comments, head, style and script are dropped.
    /// </summary>
    public static class HtmlDom
    {
        private static readonly HashSet<string> Void = new(StringComparer.OrdinalIgnoreCase)
        { "br", "hr", "img", "meta", "link", "input", "col", "area", "base", "wbr", "source" };

        private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
        { "head", "style", "script", "title", "xml", "o:p" };

        /// <summary>Tags that close an open &lt;p&gt; / &lt;li&gt; / cell when they start.</summary>
        private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
        { "p", "div", "table", "ul", "ol", "li", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre", "hr", "tr", "td", "th" };

        private static readonly Regex Token = new(@"<!--.*?-->|<!\[CDATA\[.*?\]\]>|<![^>]*>|<\?[^>]*>|</?([A-Za-z][\w:\-]*)((?:[^>""']|""[^""]*""|'[^']*')*)>|[^<]+|<",
            RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex AttrRx = new(@"([^\s=/""']+)(?:\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+)))?", RegexOptions.Compiled);

        public static HtmlNode Parse(string html)
        {
            var root = new HtmlNode { Tag = "body" };
            var cur = root;
            string? skipping = null;
            foreach (Match m in Token.Matches(html))
            {
                string v = m.Value;
                if (v.StartsWith("<!") || v.StartsWith("<?")) continue;
                if (m.Groups[1].Success)
                {
                    string tag = m.Groups[1].Value.ToLowerInvariant();
                    bool end = v.StartsWith("</");
                    if (skipping != null)
                    {
                        if (end && tag == skipping) skipping = null;
                        continue;
                    }
                    if (end)
                    {
                        // close up to the matching open tag, if there is one
                        for (var n = cur; n != null && n != root; n = n.Parent)
                            if (n.Tag == tag) { cur = n.Parent ?? root; break; }
                        continue;
                    }
                    if (Skip.Contains(tag)) { if (!v.EndsWith("/>")) skipping = tag; continue; }
                    if (tag is "html" or "body") continue;
                    // implied end tags: <p> inside <p>, <li> after <li>, a new cell or row
                    if (Blocks.Contains(tag)) cur = CloseImplied(cur, tag, root);
                    var node = new HtmlNode { Tag = tag, Parent = cur };
                    foreach (Match a in AttrRx.Matches(m.Groups[2].Value))
                    {
                        string val = a.Groups[2].Success ? a.Groups[2].Value : a.Groups[3].Success ? a.Groups[3].Value : a.Groups[4].Value;
                        node.Attrs[a.Groups[1].Value] = WebUtility.HtmlDecode(val);
                    }
                    cur.Children.Add(node);
                    if (!Void.Contains(tag) && !v.EndsWith("/>")) cur = node;
                }
                else if (skipping == null)
                {
                    cur.Children.Add(new HtmlNode { Text = WebUtility.HtmlDecode(v), Parent = cur });
                }
            }
            return root;
        }

        private static HtmlNode CloseImplied(HtmlNode cur, string tag, HtmlNode root)
        {
            string[] closes = tag switch
            {
                "li" => new[] { "li" },
                "td" or "th" => new[] { "td", "th" },
                "tr" => new[] { "tr", "td", "th" },
                _ => new[] { "p" },
            };
            // only look up to the nearest table / list so a cell inside a nested table does not close the outer one
            for (var n = cur; n != null && n != root; n = n.Parent)
            {
                if (closes.Contains(n.Tag)) return n.Parent ?? root;
                if (n.Tag is "table" or "ul" or "ol" || (tag == "p" && Blocks.Contains(n.Tag) && n.Tag != "p")) break;
            }
            return cur;
        }
    }
}
