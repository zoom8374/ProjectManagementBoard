using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MailTool.Eml
{
    /// <summary>A file attached to the mail, decoded.</summary>
    public sealed record EmlAttachment(string Name, byte[] Data);

    /// <summary>What a saved mail file (.eml, "파일로 저장" of the web mail) holds — exact text, no OCR.</summary>
    public sealed class EmlMail
    {
        public string Subject { get; set; } = "";
        /// <summary>People as "이름" &lt;주소&gt;, separated by ", " (the same form the 보낸사람/받는사람/참조 fields use).</summary>
        public string From { get; set; } = "";
        public string To { get; set; } = "";
        public string Cc { get; set; } = "";
        /// <summary>Date header (보낸날짜) and the newest Received header (받은날짜), in this PC's local time.</summary>
        public DateTime? SentAt { get; set; }
        public DateTime? ReceivedAt { get; set; }
        public string BodyText { get; set; } = "";
        public string BodyHtml { get; set; } = "";
        public List<EmlAttachment> Attachments { get; } = new();
        /// <summary>Pictures the HTML body shows through "cid:" (signature logos, pasted screenshots), by Content-ID.</summary>
        public Dictionary<string, byte[]> Pictures { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A small MIME reader for saved mail files: headers (RFC 2047 encoded words, folded lines, and the broken folding some web
    /// mails write), multipart bodies, base64 / quoted-printable, attachment names (RFC 2231 included), UTF-8 and EUC-KR.
    /// </summary>
    public static class EmlReader
    {
        static EmlReader()
        {
            // EUC-KR / CP949 (ks_c_5601-1987) mails
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch (Exception) { /* already there */ }
        }

        public static EmlMail Read(string path) => Read(File.ReadAllBytes(path));

        public static EmlMail Read(byte[] raw)
        {
            var mail = new EmlMail();
            var top = ParsePart(raw);
            mail.Subject = DecodeWords(top.Header("subject")).Trim();
            mail.From = People(top.Header("from"));
            mail.To = People(top.Header("to"));
            mail.Cc = People(top.Header("cc"));
            mail.SentAt = ParseDate(top.Header("date"));
            // Received headers are added on top: the first one is the delivery to our mailbox
            var received = top.Headers.FirstOrDefault(h => h.Name == "received").Value ?? "";
            int semi = received.LastIndexOf(';');
            mail.ReceivedAt = semi >= 0 ? ParseDate(received[(semi + 1)..]) : null;
            Collect(top, mail);
            if (mail.BodyText.Length == 0 && mail.BodyHtml.Length > 0) mail.BodyText = HtmlToText(mail.BodyHtml);
            return mail;
        }

        // ───────────────────────── parts ─────────────────────────

        private sealed class Part
        {
            public List<(string Name, string Value)> Headers { get; } = new();
            public byte[] Body { get; set; } = Array.Empty<byte>();
            public List<Part> Children { get; } = new();
            public string Header(string name) => Headers.FirstOrDefault(h => h.Name == name).Value ?? "";
            public string ContentType => MainValue(Header("content-type")).ToLowerInvariant() is { Length: > 0 } t ? t : "text/plain";
        }

        private static Part ParsePart(byte[] raw)
        {
            int split = HeaderEnd(raw, out int bodyStart);
            var part = new Part();
            ReadHeaders(Text(raw, 0, split), part.Headers);
            part.Body = raw[Math.Min(bodyStart, raw.Length)..];
            if (part.ContentType.StartsWith("multipart/") && Param(part.Header("content-type"), "boundary") is { Length: > 0 } boundary)
                foreach (var child in SplitMultipart(part.Body, boundary))
                    part.Children.Add(ParsePart(child));
            return part;
        }

        /// <summary>End of the header block (first empty line); <paramref name="bodyStart"/> = first byte after it.</summary>
        private static int HeaderEnd(byte[] raw, out int bodyStart)
        {
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] != '\n') continue;
                int j = i + 1;
                if (j < raw.Length && raw[j] == '\r') j++;
                if (j < raw.Length && raw[j] == '\n') { bodyStart = j + 1; return i; }
                if (i == 0) { bodyStart = 1; return 0; }
            }
            bodyStart = raw.Length;
            return raw.Length;
        }

        private static readonly Regex HeaderLine = new(@"^([!-9;-~]+)[ \t]*:(.*)$", RegexOptions.Compiled);

        /// <summary>
        /// Unfolds and splits headers. A line that is neither "Name: value" nor indented continues the previous header — some
        /// web mails write "Received: from x\nby y …" without the indent the standard asks for.
        /// </summary>
        private static void ReadHeaders(string block, List<(string, string)> into)
        {
            string? name = null;
            var value = new StringBuilder();
            void Flush()
            {
                if (name != null) into.Add((name, value.ToString().Trim()));
                name = null;
                value.Clear();
            }
            foreach (var rawLine in block.Replace("\r\n", "\n").Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (line.Length == 0) continue;
                var m = HeaderLine.Match(line);
                if (m.Success && line[0] != ' ' && line[0] != '\t')
                {
                    Flush();
                    name = m.Groups[1].Value.ToLowerInvariant();
                    value.Append(m.Groups[2].Value);
                }
                else if (name != null) value.Append(' ').Append(line.Trim());
            }
            Flush();
        }

        private static IEnumerable<byte[]> SplitMultipart(byte[] body, string boundary)
        {
            var marker = Encoding.ASCII.GetBytes("--" + boundary);
            var starts = new List<int>();
            for (int i = IndexOf(body, marker, 0); i >= 0; i = IndexOf(body, marker, i + marker.Length))
                if (i == 0 || body[i - 1] == '\n') starts.Add(i);
            for (int k = 0; k < starts.Count; k++)
            {
                int s = starts[k] + marker.Length;
                if (s + 1 < body.Length && body[s] == '-' && body[s + 1] == '-') yield break;   // closing --boundary--
                while (s < body.Length && body[s] != '\n') s++;                                // rest of the boundary line
                s++;
                int e = k + 1 < starts.Count ? starts[k + 1] : body.Length;
                // the line break before the next boundary belongs to the boundary
                if (e > s && body[e - 1] == '\n') e--;
                if (e > s && body[e - 1] == '\r') e--;
                if (e > s) yield return body[s..e];
            }
        }

        private static int IndexOf(byte[] hay, byte[] needle, int from)
        {
            for (int i = from; i <= hay.Length - needle.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && hay[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        private static void Collect(Part p, EmlMail mail)
        {
            if (p.Children.Count > 0)
            {
                foreach (var c in p.Children) Collect(c, mail);
                return;
            }
            string type = p.ContentType;
            string disposition = p.Header("content-disposition");
            string name = FileName(p);
            bool attachment = MainValue(disposition).Equals("attachment", StringComparison.OrdinalIgnoreCase)
                              || type == "message/rfc822"
                              || (name.Length > 0 && !type.StartsWith("text/"))
                              || (name.Length > 0 && !MainValue(disposition).Equals("inline", StringComparison.OrdinalIgnoreCase));
            // inline pictures of the body / signature (Content-ID, no attachment disposition) are not mail attachments
            if (attachment && p.Header("content-id").Length > 0 && MainValue(disposition).Equals("inline", StringComparison.OrdinalIgnoreCase))
                attachment = false;
            var data = Decode(p.Body, p.Header("content-transfer-encoding"));
            if (p.Header("content-id") is { Length: > 0 } cid && type.StartsWith("image/"))
                mail.Pictures[cid.Trim().Trim('<', '>')] = data;
            if (attachment)
            {
                if (name.Length == 0) name = type == "message/rfc822" ? "첨부메일.eml" : $"첨부{mail.Attachments.Count + 1}";
                mail.Attachments.Add(new EmlAttachment(SafeName(name), data));
                return;
            }
            if (type.StartsWith("image/")) return;   // an inline picture, kept in Pictures
            if (type == "text/plain" && mail.BodyText.Length == 0) mail.BodyText = Charset(p).GetString(data).Trim();
            else if (type == "text/html" && mail.BodyHtml.Length == 0) mail.BodyHtml = Charset(p).GetString(data);
        }

        private static string FileName(Part p)
        {
            foreach (var header in new[] { p.Header("content-disposition"), p.Header("content-type") })
            {
                var star = Rfc2231(header, header == p.Header("content-disposition") ? "filename" : "name");
                if (star.Length > 0) return star;
                var plain = Param(header, header == p.Header("content-disposition") ? "filename" : "name");
                if (plain.Length > 0) return DecodeWords(plain);
            }
            return "";
        }

        /// <summary>filename*=UTF-8''%EB%B0... and the split form filename*0*=…; filename*1*=…</summary>
        private static string Rfc2231(string header, string key)
        {
            var pieces = Regex.Matches(header, $@"(?i)\b{key}\*(?:(?<n>\d+)\*?|)=(?<v>""[^""]*""|[^;\s]+)")
                .Select(m => (n: m.Groups["n"].Success ? int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture) : 0,
                              v: m.Groups["v"].Value.Trim('"')))
                .OrderBy(x => x.n).ToList();
            if (pieces.Count == 0) return "";
            string first = pieces[0].v;
            var enc = Encoding.UTF8;
            int q1 = first.IndexOf('\''), q2 = q1 >= 0 ? first.IndexOf('\'', q1 + 1) : -1;
            if (q2 > q1 && q1 >= 0)
            {
                enc = EncodingFor(first[..q1]);
                pieces[0] = (pieces[0].n, first[(q2 + 1)..]);
            }
            var bytes = new List<byte>();
            foreach (var (_, v) in pieces)
                for (int i = 0; i < v.Length; i++)
                {
                    if (v[i] == '%' && i + 2 < v.Length && byte.TryParse(v.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                    { bytes.Add(b); i += 2; }
                    else bytes.AddRange(Encoding.UTF8.GetBytes(v[i].ToString()));
                }
            return enc.GetString(bytes.ToArray());
        }

        private static string SafeName(string name)
        {
            name = Path.GetFileName(name.Replace('\\', '/').Split('/').Last());
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name.Trim().Length == 0 ? "첨부" : name.Trim();
        }

        // ───────────────────────── values ─────────────────────────

        private static string MainValue(string header) => header.Split(';')[0].Trim();

        private static string Param(string header, string key)
        {
            var m = Regex.Match(header, $@"(?i)(?:^|;)\s*{key}\s*=\s*(?:""(?<v>(?:[^""\\]|\\.)*)""|(?<v>[^;\s]+))");
            return m.Success ? m.Groups["v"].Value.Replace("\\\"", "\"") : "";
        }

        private static Encoding EncodingFor(string charset)
        {
            charset = charset.Trim().Trim('"').ToLowerInvariant();
            if (charset is "ks_c_5601-1987" or "ks_c_5601" or "euc_kr" or "x-windows-949" or "windows-949" or "cp949") charset = "euc-kr";
            try { return charset.Length == 0 ? Encoding.UTF8 : Encoding.GetEncoding(charset); }
            catch (ArgumentException) { return Encoding.UTF8; }
        }

        private static Encoding Charset(Part p) => EncodingFor(Param(p.Header("content-type"), "charset"));

        private static byte[] Decode(byte[] body, string transferEncoding)
        {
            switch (transferEncoding.Trim().ToLowerInvariant())
            {
                case "base64":
                    var clean = new string(Encoding.ASCII.GetString(body).Where(c => char.IsLetterOrDigit(c) || c is '+' or '/' or '=').ToArray());
                    clean = clean.TrimEnd('=');
                    clean = clean.PadRight(clean.Length + (4 - clean.Length % 4) % 4, '=');
                    try { return Convert.FromBase64String(clean); }
                    catch (FormatException) { return body; }
                case "quoted-printable":
                    return QuotedPrintable(body, header: false);
                default:
                    return body;
            }
        }

        private static byte[] QuotedPrintable(byte[] s, bool header)
        {
            var o = new List<byte>(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                byte c = s[i];
                if (header && c == '_') { o.Add((byte)' '); continue; }
                if (c != '=') { o.Add(c); continue; }
                if (i + 1 < s.Length && s[i + 1] == '\n') { i += 1; continue; }                       // soft line break
                if (i + 2 < s.Length && s[i + 1] == '\r' && s[i + 2] == '\n') { i += 2; continue; }
                if (i + 2 < s.Length && Hex(s[i + 1]) is int hi && Hex(s[i + 2]) is int lo) { o.Add((byte)(hi * 16 + lo)); i += 2; continue; }
                o.Add(c);
            }
            return o.ToArray();
        }

        private static int? Hex(byte b) => b switch
        {
            >= (byte)'0' and <= (byte)'9' => b - '0',
            >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
            >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
            _ => null,
        };

        /// <summary>Header bytes as text: UTF-8 when valid, else EUC-KR (old Korean mailers put raw bytes in headers).</summary>
        private static string Text(byte[] raw, int start, int end)
        {
            var span = raw.AsSpan(start, Math.Max(0, end - start));
            try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(span); }
            catch (DecoderFallbackException) { return EncodingFor("euc-kr").GetString(span); }
        }

        private static readonly Regex EncodedWord = new(@"=\?(?<cs>[^?]+)\?(?<e>[BbQq])\?(?<t>[^?]*)\?=", RegexOptions.Compiled);

        /// <summary>RFC 2047: =?UTF-8?B?…?= / =?euc-kr?Q?…?=; whitespace between two encoded words is dropped.</summary>
        public static string DecodeWords(string s)
        {
            s = Regex.Replace(s, @"(\?=)\s+(=\?)", "$1$2");
            return EncodedWord.Replace(s, m =>
            {
                var enc = EncodingFor(m.Groups["cs"].Value.Split('*')[0]);
                string t = m.Groups["t"].Value;
                try
                {
                    byte[] bytes = m.Groups["e"].Value is "B" or "b"
                        ? Convert.FromBase64String(t.PadRight(t.Length + (4 - t.Length % 4) % 4, '='))
                        : QuotedPrintable(Encoding.ASCII.GetBytes(t), header: true);
                    return enc.GetString(bytes);
                }
                catch (FormatException) { return m.Value; }
            });
        }

        /// <summary>An address header as "이름" &lt;주소&gt;, "이름2" &lt;주소2&gt;.</summary>
        private static string People(string header)
        {
            var list = new List<string>();
            foreach (var item in SplitAddresses(header))
            {
                var m = Regex.Match(item, @"^(?<name>.*?)<(?<addr>[^<>]+)>\s*$");
                string name, addr;
                if (m.Success) { name = m.Groups["name"].Value; addr = m.Groups["addr"].Value.Trim(); }
                else { name = ""; addr = item.Trim(); }
                name = DecodeWords(name).Trim().Trim('"', '\'').Trim().Replace("\\\"", "\"");
                if (addr.Length == 0) continue;
                list.Add(name.Length > 0 ? $"\"{name}\" <{addr}>" : $"<{addr}>");
            }
            return string.Join(", ", list);
        }

        /// <summary>Splits on commas that are not inside quotes or &lt;…&gt;.</summary>
        private static IEnumerable<string> SplitAddresses(string header)
        {
            var sb = new StringBuilder();
            bool quoted = false;
            int angle = 0;
            foreach (char c in header)
            {
                if (c == '"') quoted = !quoted;
                else if (!quoted && c == '<') angle++;
                else if (!quoted && c == '>') angle = Math.Max(0, angle - 1);
                if ((c == ',' || c == ';') && !quoted && angle == 0)
                {
                    if (sb.ToString().Trim().Length > 0) yield return sb.ToString().Trim();
                    sb.Clear();
                    continue;
                }
                sb.Append(c);
            }
            if (sb.ToString().Trim().Length > 0) yield return sb.ToString().Trim();
        }

        private static readonly Dictionary<string, int> Months = new(StringComparer.OrdinalIgnoreCase)
        { ["jan"] = 1, ["feb"] = 2, ["mar"] = 3, ["apr"] = 4, ["may"] = 5, ["jun"] = 6, ["jul"] = 7, ["aug"] = 8, ["sep"] = 9, ["oct"] = 10, ["nov"] = 11, ["dec"] = 12 };

        /// <summary>RFC 2822 date ("Thu, 15 Oct 2026 11:46:46 +0900") → this PC's local time.</summary>
        public static DateTime? ParseDate(string s)
        {
            var m = Regex.Match(s, @"(?<d>\d{1,2})\s+(?<mon>[A-Za-z]{3})[a-z]*\s+(?<y>\d{2,4})\s+(?<h>\d{1,2}):(?<mi>\d{2})(?::(?<s>\d{2}))?\s*(?<z>[+-]\d{4}|[A-Za-z]{1,5})?");
            if (!m.Success || !Months.TryGetValue(m.Groups["mon"].Value, out int mon)) return null;
            int y = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
            if (y < 100) y += 2000;
            int d = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
            int h = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture), mi = int.Parse(m.Groups["mi"].Value, CultureInfo.InvariantCulture);
            int sec = m.Groups["s"].Success ? int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture) : 0;
            string z = m.Groups["z"].Value;
            TimeSpan offset = z.Length == 5 && (z[0] == '+' || z[0] == '-')
                ? new TimeSpan(int.Parse(z.Substring(1, 2), CultureInfo.InvariantCulture), int.Parse(z.Substring(3, 2), CultureInfo.InvariantCulture), 0) * (z[0] == '-' ? -1 : 1)
                : z.ToUpperInvariant() switch { "KST" => TimeSpan.FromHours(9), "EST" => TimeSpan.FromHours(-5), "EDT" => TimeSpan.FromHours(-4), "PST" => TimeSpan.FromHours(-8), "PDT" => TimeSpan.FromHours(-7), _ => TimeSpan.Zero };
            try { return new DateTimeOffset(y, mon, Math.Min(d, DateTime.DaysInMonth(y, mon)), h, mi, sec, offset).LocalDateTime; }
            catch (ArgumentOutOfRangeException) { return null; }
        }

        /// <summary>HTML body as plain text (line breaks kept), for search and the forwarded-mail sender.</summary>
        public static string HtmlToText(string html)
        {
            var t = Regex.Replace(html, @"(?is)<(style|script|head)\b.*?</\1>", "");
            t = Regex.Replace(t, @"(?i)<br\s*/?>|</(p|div|tr|li|h\d|blockquote|table)>", "\n");
            t = Regex.Replace(t, @"(?s)<[^>]+>", "");
            t = WebUtility.HtmlDecode(t).Replace('\u00A0', ' ');
            t = Regex.Replace(t, @"[ \t]+\n", "\n");
            t = Regex.Replace(t, @"\n{3,}", "\n\n");
            return t.Trim();
        }
    }
}
