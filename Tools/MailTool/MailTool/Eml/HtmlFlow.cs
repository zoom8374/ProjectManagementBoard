using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MailTool.Eml
{
    /// <summary>
    /// A mail body (HTML) as a WPF FlowDocument, so it can be read inside the card like a capture — it zooms and moves with
    /// the board (a browser control would not). Covers what mails use: paragraphs, line breaks, bold/italic/underline,
    /// colours, font sizes, links, lists, quotes, rules, tables (nested too) and pictures embedded in the mail (cid:).
    /// Anything unknown just shows its text.
    /// </summary>
    public static class HtmlFlow
    {
        private sealed record Fmt(bool Bold, bool Italic, bool Underline, Brush? Color, double? Size, string? Href, bool Pre)
        {
            public static readonly Fmt Plain = new(false, false, false, null, null, null, false);
        }

        public static FlowDocument Build(string html, IReadOnlyDictionary<string, byte[]> pictures, double baseSize = 13.5)
        {
            var doc = new FlowDocument
            {
                FontFamily = new FontFamily("Malgun Gothic, Segoe UI"),
                FontSize = baseSize,
                Foreground = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)),
                PagePadding = new Thickness(14, 10, 14, 14),
                TextAlignment = TextAlignment.Left,
            };
            var ctx = new Context(pictures, baseSize);
            ctx.Blocks(HtmlDom.Parse(html), doc.Blocks, Fmt.Plain);
            if (doc.Blocks.Count == 0) doc.Blocks.Add(new Paragraph(new Run("(본문 없음)")) { Foreground = Brushes.Gray });
            return doc;
        }

        /// <summary>Plain text (a mail without HTML) as a document.</summary>
        public static FlowDocument FromText(string text, double baseSize = 13.5)
        {
            var doc = new FlowDocument
            {
                FontFamily = new FontFamily("Malgun Gothic, Segoe UI"),
                FontSize = baseSize,
                PagePadding = new Thickness(14, 10, 14, 14),
            };
            foreach (var para in text.Replace("\r\n", "\n").Split("\n\n"))
            {
                var p = new Paragraph { Margin = new Thickness(0, 0, 0, 8) };
                var lines = para.Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    if (i > 0) p.Inlines.Add(new LineBreak());
                    p.Inlines.Add(new Run(lines[i]));
                }
                doc.Blocks.Add(p);
            }
            return doc;
        }

        private sealed class Context
        {
            private readonly IReadOnlyDictionary<string, byte[]> pictures;
            private readonly double baseSize;

            public Context(IReadOnlyDictionary<string, byte[]> pictures, double baseSize)
            {
                this.pictures = pictures;
                this.baseSize = baseSize;
            }

            private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
            { "p", "div", "table", "ul", "ol", "li", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre", "hr", "center", "section", "article", "header", "footer", "dl", "dt", "dd", "address" };

            /// <summary>Children of <paramref name="node"/> into a block collection; loose inline content is gathered into paragraphs.</summary>
            public void Blocks(HtmlNode node, BlockCollection into, Fmt fmt)
            {
                Paragraph? open = null;
                Paragraph Open()
                {
                    if (open == null)
                    {
                        open = new Paragraph { Margin = new Thickness(0) };
                        into.Add(open);
                    }
                    return open;
                }
                foreach (var child in node.Children)
                {
                    if (child.Text != null)
                    {
                        string t = fmt.Pre ? child.Text : Collapse(child.Text);
                        if (t.Length == 0 || (open == null && t.Trim().Length == 0)) continue;
                        AddText(Open().Inlines, t, fmt);
                        continue;
                    }
                    if (child.Tag == "br")
                    {
                        Open().Inlines.Add(new LineBreak());
                        continue;
                    }
                    if (!BlockTags.Contains(child.Tag) && child.Tag is not ("tr" or "td" or "th" or "tbody" or "thead" or "tfoot"))
                    {
                        Inlines(child, Open().Inlines, fmt);
                        continue;
                    }
                    open = null;
                    Block(child, into, fmt);
                }
                TrimTrailingBreak(into);
            }

            private void Block(HtmlNode n, BlockCollection into, Fmt fmt)
            {
                var f = Apply(n, fmt);
                switch (n.Tag)
                {
                    case "table":
                        into.Add(Table(n, f));
                        return;
                    case "tbody" or "thead" or "tfoot" or "tr" or "td" or "th":
                        // table parts outside a table: just their content
                        Blocks(n, into, f);
                        return;
                    case "hr":
                        into.Add(new Paragraph
                        {
                            Margin = new Thickness(0, 6, 0, 6), BorderBrush = new SolidColorBrush(Color.FromRgb(0xD0, 0xD0, 0xD0)),
                            BorderThickness = new Thickness(0, 0, 0, 1), FontSize = 2,
                        });
                        return;
                    case "ul" or "ol":
                        var list = new List
                        {
                            MarkerStyle = n.Tag == "ol" ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                            Margin = new Thickness(0, 2, 0, 6), Padding = new Thickness(22, 0, 0, 0),
                        };
                        foreach (var li in n.Children.Where(c => c.Tag == "li"))
                        {
                            var item = new ListItem();
                            Blocks(li, item.Blocks, Apply(li, f));
                            if (item.Blocks.Count == 0) item.Blocks.Add(new Paragraph());
                            list.ListItems.Add(item);
                        }
                        if (list.ListItems.Count > 0) into.Add(list);
                        return;
                }

                var section = new Section { Margin = new Thickness(0) };
                if (n.Tag == "blockquote")
                {
                    section.Margin = new Thickness(2, 6, 0, 6);
                    section.Padding = new Thickness(10, 2, 0, 2);
                    section.BorderBrush = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xC8));
                    section.BorderThickness = new Thickness(2, 0, 0, 0);
                }
                else if (n.Tag is "p")
                    section.Margin = new Thickness(0, 0, 0, 4);
                else if (n.Tag.Length == 2 && n.Tag[0] == 'h' && char.IsDigit(n.Tag[1]))
                    section.Margin = new Thickness(0, 6, 0, 4);
                if (Background(n) is { } bg) section.Background = bg;
                if (Align(n) is { } align) section.TextAlignment = align;
                Blocks(n, section.Blocks, f);
                if (section.Blocks.Count > 0) into.Add(section);
            }

            private Table Table(HtmlNode n, Fmt fmt)
            {
                var rows = Rows(n).ToList();
                int columns = Math.Max(1, rows.Count == 0 ? 1 : rows.Max(r => r.Children.Count(c => c.Tag is "td" or "th")));
                bool border = int.TryParse(n.Attr("border"), out int bw) && bw > 0 || n.Style("border").Length > 0 && !n.Style("border").StartsWith("0") && n.Style("border") != "none";
                var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 2, 0, 6) };
                for (int i = 0; i < columns; i++) table.Columns.Add(new TableColumn());
                var group = new TableRowGroup();
                table.RowGroups.Add(group);
                if (Background(n) is { } tbg) table.Background = tbg;
                foreach (var tr in rows)
                {
                    var row = new TableRow();
                    if (Background(tr) is { } rbg) row.Background = rbg;
                    var rf = Apply(tr, fmt);
                    foreach (var td in tr.Children.Where(c => c.Tag is "td" or "th"))
                    {
                        var cf = Apply(td, td.Tag == "th" ? rf with { Bold = true } : rf);
                        var cell = new TableCell { Padding = new Thickness(4, 2, 6, 2) };
                        if (int.TryParse(td.Attr("colspan"), out int span) && span > 1) cell.ColumnSpan = Math.Min(span, columns);
                        if (Background(td) is { } cbg) cell.Background = cbg;
                        if (border || td.Style("border").Length > 0 && td.Style("border") != "none")
                        {
                            cell.BorderBrush = new SolidColorBrush(Color.FromRgb(0xC0, 0xC0, 0xC0));
                            cell.BorderThickness = new Thickness(0.5);
                        }
                        if (Align(td) is { } align) cell.TextAlignment = align;
                        Blocks(td, cell.Blocks, cf);
                        if (cell.Blocks.Count == 0) cell.Blocks.Add(new Paragraph());
                        row.Cells.Add(cell);
                    }
                    if (row.Cells.Count > 0) group.Rows.Add(row);
                }
                return table;
            }

            /// <summary>The rows of a table, looking through tbody/thead/tfoot (not into nested tables).</summary>
            private static IEnumerable<HtmlNode> Rows(HtmlNode table)
            {
                foreach (var c in table.Children)
                {
                    if (c.Tag == "tr") yield return c;
                    else if (c.Tag is "tbody" or "thead" or "tfoot")
                        foreach (var r in c.Children.Where(x => x.Tag == "tr")) yield return r;
                }
            }

            private void Inlines(HtmlNode n, InlineCollection into, Fmt fmt)
            {
                if (n.Text != null)
                {
                    string t = fmt.Pre ? n.Text : Collapse(n.Text);
                    if (t.Length > 0) AddText(into, t, fmt);
                    return;
                }
                switch (n.Tag)
                {
                    case "br":
                        into.Add(new LineBreak());
                        return;
                    case "img":
                        if (Picture(n) is { } pic) into.Add(pic);
                        return;
                }
                var f = Apply(n, fmt);
                foreach (var c in n.Children)
                {
                    if (c.Text == null && (BlockTags.Contains(c.Tag) || c.Tag is "tr" or "td" or "th"))
                    {
                        // a block inside an inline (common in mail HTML): keep its text on its own line
                        if (into.Count > 0) into.Add(new LineBreak());
                        Inlines(c, into, f);
                        into.Add(new LineBreak());
                        continue;
                    }
                    Inlines(c, into, f);
                }
            }

            private static void AddText(InlineCollection into, string text, Fmt f)
            {
                var run = new Run(text);
                if (f.Bold) run.FontWeight = FontWeights.Bold;
                if (f.Italic) run.FontStyle = FontStyles.Italic;
                if (f.Underline) run.TextDecorations = TextDecorations.Underline;
                if (f.Color != null) run.Foreground = f.Color;
                if (f.Size is { } size) run.FontSize = size;
                if (f.Href is { } href && Uri.TryCreate(href, UriKind.Absolute, out var uri) && (uri.Scheme is "http" or "https" or "mailto"))
                {
                    var link = new Hyperlink(run) { NavigateUri = uri, ToolTip = href };
                    link.RequestNavigate += (_, e) =>
                    {
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
                        catch (Exception) { /* no browser: ignore */ }
                        e.Handled = true;
                    };
                    into.Add(link);
                    return;
                }
                into.Add(run);
            }

            private InlineUIContainer? Picture(HtmlNode img)
            {
                string src = img.Attr("src");
                if (!src.StartsWith("cid:", StringComparison.OrdinalIgnoreCase)) return null;   // outside pictures are not loaded
                string cid = src[4..].Trim('<', '>');
                if (!pictures.TryGetValue(cid, out var bytes)) return null;
                try
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = new MemoryStream(bytes);
                    bmp.EndInit();
                    bmp.Freeze();
                    var image = new Image { Source = bmp, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
                    if (Px(img.Attr("width")) is { } w) image.Width = w;
                    else if (Px(img.Style("width")) is { } sw) image.Width = sw;
                    else image.Width = Math.Min(bmp.PixelWidth, 900);
                    if (Px(img.Attr("height")) is { } h) image.Height = h;
                    RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                    return new InlineUIContainer(image) { BaselineAlignment = BaselineAlignment.Bottom };
                }
                catch (Exception) { return null; }
            }

            private Fmt Apply(HtmlNode n, Fmt f)
            {
                switch (n.Tag)
                {
                    case "b" or "strong" or "th": f = f with { Bold = true }; break;
                    case "i" or "em" or "cite": f = f with { Italic = true }; break;
                    case "u" or "ins": f = f with { Underline = true }; break;
                    case "a" when n.Attr("href").Length > 0: f = f with { Href = n.Attr("href"), Underline = true, Color = LinkBrush }; break;
                    case "pre": f = f with { Pre = true }; break;
                    case "h1": f = f with { Bold = true, Size = baseSize * 1.6 }; break;
                    case "h2": f = f with { Bold = true, Size = baseSize * 1.4 }; break;
                    case "h3": f = f with { Bold = true, Size = baseSize * 1.2 }; break;
                    case "h4" or "h5" or "h6": f = f with { Bold = true }; break;
                    case "font":
                        if (ParseColor(n.Attr("color")) is { } fc) f = f with { Color = fc };
                        if (int.TryParse(n.Attr("size"), out int fs)) f = f with { Size = baseSize * (fs switch { 1 => 0.7, 2 => 0.85, 3 => 1.0, 4 => 1.15, 5 => 1.45, 6 => 1.9, _ => 2.4 }) };
                        break;
                }
                string weight = n.Style("font-weight");
                if (weight is "bold" or "bolder" || int.TryParse(weight, out int wv) && wv >= 600) f = f with { Bold = true };
                else if (weight is "normal" or "400") f = f with { Bold = false };
                if (n.Style("font-style") == "italic") f = f with { Italic = true };
                if (n.Style("text-decoration").Contains("underline")) f = f with { Underline = true };
                if (ParseColor(n.Style("color")) is { } c) f = f with { Color = c };
                if (FontSize(n.Style("font-size")) is { } size) f = f with { Size = size };
                return f;
            }

            private static readonly Brush LinkBrush = Frozen(Color.FromRgb(0x05, 0x63, 0xC1));

            private double? FontSize(string css)
            {
                css = css.Trim().ToLowerInvariant();
                if (css.Length == 0) return null;
                double? v = null;
                if (css.EndsWith("px") && double.TryParse(css[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var px)) v = px;
                else if (css.EndsWith("pt") && double.TryParse(css[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var pt)) v = pt * 96 / 72;
                else if (css.EndsWith("em") && double.TryParse(css[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var em)) v = em * baseSize;
                else if (css.EndsWith('%') && double.TryParse(css[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pc)) v = pc / 100 * baseSize;
                else v = css switch { "x-small" => baseSize * 0.75, "small" => baseSize * 0.88, "medium" => baseSize, "large" => baseSize * 1.2, "x-large" => baseSize * 1.5, _ => null };
                return v is > 4 and < 72 ? v : null;
            }

            private static Brush? Background(HtmlNode n)
            {
                var c = ParseColor(n.Attr("bgcolor")) ?? ParseColor(n.Style("background-color"));
                if (c == null && n.Style("background") is { Length: > 0 } bg) c = ParseColor(bg.Split(' ')[0]);
                return c;
            }

            private static TextAlignment? Align(HtmlNode n) =>
                (n.Attr("align").Length > 0 ? n.Attr("align") : n.Style("text-align")).ToLowerInvariant() switch
                {
                    "center" => TextAlignment.Center,
                    "right" => TextAlignment.Right,
                    "justify" => TextAlignment.Justify,
                    "left" => TextAlignment.Left,
                    _ => null,
                };

            private static double? Px(string v)
            {
                v = v.Trim().ToLowerInvariant();
                if (v.EndsWith("px")) v = v[..^2];
                return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 && d < 4000 ? d : null;
            }

            private static string Collapse(string t) =>
                System.Text.RegularExpressions.Regex.Replace(t.Replace('\u00A0', ' ').Replace("\uFEFF", ""), @"[ \t\r\n]+", " ");

            /// <summary>A paragraph ending in a line break shows an empty line: drop it.</summary>
            private static void TrimTrailingBreak(BlockCollection blocks)
            {
                if (blocks.LastBlock is Paragraph p && p.Inlines.LastInline is LineBreak lb) p.Inlines.Remove(lb);
            }
        }

        private static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        /// <summary>#rgb, #rrggbb, rgb(r,g,b) and named colours; white text/background stays as given.</summary>
        private static Brush? ParseColor(string v)
        {
            v = v.Trim();
            if (v.Length == 0 || v.Equals("transparent", StringComparison.OrdinalIgnoreCase) || v.StartsWith("inherit") || v.StartsWith("initial")) return null;
            try
            {
                var m = System.Text.RegularExpressions.Regex.Match(v, @"^rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)");
                if (m.Success)
                    return Frozen(Color.FromRgb((byte)Math.Min(255, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)),
                                                (byte)Math.Min(255, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)),
                                                (byte)Math.Min(255, int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture))));
                if (System.Text.RegularExpressions.Regex.IsMatch(v, @"^[0-9a-fA-F]{6}$")) v = "#" + v;
                if (ColorConverter.ConvertFromString(v) is Color c) return Frozen(c);
            }
            catch (FormatException) { }
            catch (NotSupportedException) { }
            return null;
        }
    }
}
