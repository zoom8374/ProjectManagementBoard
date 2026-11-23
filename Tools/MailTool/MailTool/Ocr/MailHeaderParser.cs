using System.Globalization;
using System.Text.RegularExpressions;

namespace MailTool.Ocr
{
    /// <summary>What could be read from the top of a mail capture. Null / "" = not found.</summary>
    public sealed class MailGuess
    {
        public string Subject { get; set; } = "";
        public string Company { get; set; } = "";
        public string From { get; set; } = "";
        public string To { get; set; } = "";
        public string Cc { get; set; } = "";
        /// <summary>보낸날짜 / 받은날짜; <see cref="Date"/> = 받은날짜 ?? 보낸날짜 ?? any date found.</summary>
        public DateTime? SentAt { get; set; }
        public DateTime? ReceivedAt { get; set; }
        public DateTime? Date { get; set; }
        public string? Direction { get; set; }
        public string SenderDomain { get; set; } = "";
        public string RecipientDomain { get; set; } = "";

        /// <summary>Sender of the vendor's original mail inside a forwarded one ("Original message ... From:").</summary>
        public string OriginalFrom { get; set; } = "";

        /// <summary>Our domain as read from the signed-in account line; worth remembering.</summary>
        public string DetectedOwnDomain { get; set; } = "";

        /// <summary>Attachment names listed in the mail ("[3.1MB] 사양정리_v1.4.xlsx") — to know what to drop in.</summary>
        public List<string> Attachments { get; set; } = new();

        public bool Any => Subject.Length > 0 || Company.Length > 0 || From.Length > 0 || Date != null;
    }

    /// <summary>
    /// Reads a web mail's header from OCR lines: labelled rows (보낸 사람 / 받는 사람 / 참조 / 날짜 / 제목, or From / To / Cc /
    /// Date / Subject) with the value on the same line or right of / under the label; the subject falls back to the
    /// largest-font line near the top. Company: a bracketed name ("[ABC비전] 홍길동") or the mail domain ("abcvision" of
    /// hong@abcvision.co.kr, free-mail domains excluded). OCR of Korean often inserts spaces, so labels are matched without spaces.
    /// </summary>
    public static class MailHeaderParser
    {
        private static readonly (string Key, string[] Labels)[] LabelSets =
        {
            // dates first: "보낸날짜" / "수신일시" must not be taken for 보낸사람 / 수신
            ("sentdate", new[] { "보낸날짜", "보낸시간", "보낸일시", "발송일시", "발신일시", "date", "sent" }),
            ("recvdate", new[] { "받은날짜", "받은시간", "받은일시", "수신일시" }),
            ("date", new[] { "날짜", "일시" }),
            ("bcc", new[] { "숨은참조", "bcc" }),
            ("from", new[] { "보낸사람", "보낸이", "발신자", "발신인", "보낸분", "from", "발신" }),
            ("to", new[] { "받는사람", "받는이", "수신자", "수신인", "받는분", "to", "수신" }),
            ("cc", new[] { "참조인", "참조", "cc" }),
            ("subject", new[] { "제목", "subject" }),
        };

        private static readonly string[] FreeMail =
            { "gmail", "naver", "daum", "hanmail", "nate", "outlook", "hotmail", "live", "kakao", "yahoo", "icloud", "me", "msn", "korea" };

        private static readonly HashSet<string> Suffixes = new(StringComparer.OrdinalIgnoreCase)
            { "com", "net", "org", "co", "kr", "or", "re", "ac", "go", "ne", "pe", "biz", "info", "io", "jp", "cn", "tw", "de", "us", "uk", "mail", "www" };

        private static readonly Regex Email = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+", RegexOptions.Compiled);
        private static readonly Regex DateRx = new(
            @"(?<y>2\s?0\s?\d\s?\d|\d{2})\s*[.\-/년]\s*(?<m>\d(?:\s?\d)?)\s*[.\-/월]\s*(?<d>\d(?:\d|\s\d(?=\s+\d{1,2}\s*[:;]|\s*$|\s*\())?)\s*일?",
            RegexOptions.Compiled);
        private static readonly Regex TimeRx = new(
            @"(?<ap>오전|오후|AM|PM|am|pm)?\s*(?<h>\d{1,2})\s*[:;시]\s*(?<min>\d{2})\s*(?<ap2>AM|PM|am|pm)?", RegexOptions.Compiled);

        /// <param name="knownPeople">"이름" &lt;주소&gt; lists from the mails already saved (보낸사람/받는사람/참조, as the user left them):
        /// an address OCR'd with a letter or two wrong ("juhwan.kirn") is replaced by the known one ("juhwan.kim"), and a known
        /// address gets the name it was saved with, so a correction made once carries over to later mails.</param>
        public static MailGuess Parse(IReadOnlyList<OcrLine> raw, string ownDomain, IEnumerable<string>? knownPeople = null)
        {
            textInput = raw.Count > 0 && raw.All(l => l.W == 0);
            try { return ParseCore(raw, ownDomain, knownPeople); }
            finally { textInput = false; }
        }

        // Lines made from copied text (FromText) have no positions: no "wrapped line" joining, no position-based guesses.
        [ThreadStatic] private static bool textInput;

        /// <summary>
        /// Text copied from the web mail (select the header in the browser, Ctrl+C) as parser lines. No OCR, so no misread
        /// letters. Tabs between a label and its value (copied table cells) are kept on one line.
        /// </summary>
        public static List<OcrLine> FromText(string text) =>
            text.Replace("\r\n", "\n").Split('\n').Select(CleanCopiedLine).Where(t => t.Length > 0)
                .Select((t, i) => new OcrLine(t, 0, i * 40, 0, 30)).ToList();

        /// <summary>
        /// One copied line without what the browser/editor adds: links written as [text](url) keep only the text, bare
        /// addresses (https://…) and list bullets go, non-breaking spaces become spaces.
        /// </summary>
        private static string CleanCopiedLine(string t)
        {
            t = t.Replace('\u00A0', ' ').Replace("\u200B", "");
            t = Regex.Replace(t, @"\[((?:[^\[\]]|\[[^\[\]]*\])*)\]\(\s*[a-z]+://[^)\s]*\s*\)", "$1", RegexOptions.IgnoreCase);
            t = Regex.Replace(t, @"<?\b[a-z]+://[^\s<>]+>?", " ", RegexOptions.IgnoreCase);
            t = Regex.Replace(t, @"^\s*[*•·\-]\s+", "");
            return Regex.Replace(t, @"\s{2,}", " ").Trim();
        }

        /// <summary>True when copied text looks like a mail header (it has a 보낸사람/받는사람/From/To row).</summary>
        public static bool LooksLikeHeader(string text) =>
            FromText(text).Take(80).Any(l => MatchLabel(l.Text) is { Key: "from" or "to" });

        private static MailGuess ParseCore(IReadOnlyList<OcrLine> raw, string ownDomain, IEnumerable<string>? knownPeople)
        {
            var lines = raw.Where(l => l.Text.Trim().Length > 0).OrderBy(l => l.Y).ThenBy(l => l.X).ToList();
            var guess = new MailGuess();

            // A forwarded mail carries the vendor's original header below "Original message": read it separately.
            int marker = lines.FindIndex(l => IsForwardMarker(l.Text));
            var outer = marker < 0 ? lines : lines.Take(marker).ToList();
            var inner = marker < 0 ? new List<OcrLine>() : lines.Skip(marker + 1).ToList();

            var spots = new Dictionary<string, ValueSpot>();
            var (found, used, firstLabel) = ReadLabels(outer, spots);
            // 참조 whose label the OCR dropped: an address line right under the 받는사람 value, in the same column
            if (!textInput && !found.ContainsKey("cc") && spots.TryGetValue("to", out var toSpot))
            {
                var ccLine = outer.Where(l => !used.Contains(l) && l.Y >= toSpot.Bottom - toSpot.H * 0.3
                                              && l.Y - toSpot.Bottom < toSpot.H * 2.5 && Math.Abs(l.X - toSpot.Left) < toSpot.H * 2.5)
                                  .OrderBy(l => l.Y).FirstOrDefault();
                if (ccLine != null && Email.IsMatch(Tidy(ccLine.Text)))
                {
                    found["cc"] = StripButtons(ccLine.Text.Trim().TrimStart(':', '：', ' ', '|').Trim());
                    used.Add(ccLine);
                }
            }
            var (orig, _, _) = ReadLabels(inner);

            if (found.TryGetValue("subject", out var subject)) guess.Subject = CleanSubject(subject);
            var book = AddressBook(knownPeople);
            if (found.TryGetValue("from", out var from)) guess.From = FixKnown(Tidy(from), book);
            if (found.TryGetValue("to", out var to)) guess.To = FixKnown(Tidy(to), book);
            if (found.TryGetValue("cc", out var cc)) guess.Cc = FixKnown(Tidy(cc), book);
            guess.SentAt = found.TryGetValue("sentdate", out var sentDate) ? ParseDate(sentDate) : null;
            guess.ReceivedAt = found.TryGetValue("recvdate", out var recvDate) ? ParseDate(recvDate) : null;
            if (guess.SentAt == null && guess.ReceivedAt == null && found.TryGetValue("date", out var date)) guess.SentAt = ParseDate(date);
            guess.Date = guess.ReceivedAt ?? guess.SentAt ?? outer.Select(l => ParseDate(l.Text)).FirstOrDefault(d => d != null);
            if (orig.TryGetValue("from", out var origFrom)) guess.OriginalFrom = Tidy(origFrom);

            if (guess.Subject.Length == 0 && firstLabel != null)
                guess.Subject = textInput
                    ? outer.TakeWhile(l => l != firstLabel).Where(l => !used.Contains(l) && LooksLikeSubject(l.Text))
                           .Select(l => CleanSubject(l.Text)).FirstOrDefault() ?? ""
                    : SubjectAbove(outer, firstLabel, used);
            if (guess.Subject.Length == 0)
            {   // no 제목 label and nothing above the header: the biggest text near the top that isn't an address, a date or a label
                var top = outer.Take(Math.Max(6, outer.Count / 2)).Where(l => !used.Contains(l) && LooksLikeSubject(l.Text)).ToList();
                if (top.Count > 0)
                {
                    double maxH = top.Max(l => l.H);
                    guess.Subject = CleanSubject(top.First(l => l.H >= maxH * 0.92).Text);
                }
            }
            if (guess.Subject.Length == 0 && orig.TryGetValue("subject", out var origSubject)) guess.Subject = CleanSubject(origSubject);

            Classify(guess, ownDomain, lines);
            guess.Attachments = lines.Select(l => AttachmentRx.Match(l.Text)).Where(m => m.Success)
                                     .Select(m => $"{FixFileName(m.Groups["name"].Value, lines)} ({m.Groups["size"].Value.Replace(" ", "")})").ToList();
            return guess;
        }

        /// <summary>
        /// A mail read from a saved mail file (.eml): the fields are exact, so no OCR fixes or address-book corrections; only the
        /// vendor's original sender of a forwarded mail is looked up in the body, then 업체 and 받음/보냄 are decided as for a capture.
        /// </summary>
        public static MailGuess FromMail(string subject, string from, string to, string cc, DateTime? sentAt, DateTime? receivedAt,
                                         string bodyText, string ownDomain)
        {
            var guess = new MailGuess { Subject = subject, From = from, To = to, Cc = cc, SentAt = sentAt, ReceivedAt = receivedAt };
            guess.Date = receivedAt ?? sentAt;
            var body = FromText(bodyText.Replace("\uFEFF", ""));
            textInput = true;
            try
            {
                int cut = body.FindIndex(l => IsForwardMarker(l.Text));
                if (cut >= 0)
                {
                    var (orig, _, _) = ReadLabels(body.Skip(cut + 1).Take(40).ToList());
                    if (orig.TryGetValue("from", out var origFrom)) guess.OriginalFrom = Tidy(origFrom);
                }
                Classify(guess, ownDomain, body);
            }
            finally { textInput = false; }
            return guess;
        }

        /// <summary>업체 and 받음/보냄 from the people (and our own domain).</summary>
        private static void Classify(MailGuess guess, string ownDomain, List<OcrLine> lines)
        {
            // Our own domain: learned before, else the signed-in account ("이다흰[heeen@kpint.co.kr]님").
            guess.SenderDomain = DomainOf(guess.From);
            guess.RecipientDomain = DomainOf(guess.To);
            string own = ownDomain;
            if (own.Length == 0)
            {
                own = LoginDomain(lines);
                if (own.Length > 0) guess.DetectedOwnDomain = own;
            }
            // No guess from the commonest domain: a vendor mail cc'ing the vendor's colleagues would make the vendor "us".
            // Without our domain the mail counts as received (the usual case); flipping 받음/보냄 once teaches it.

            string other;
            bool fromUs = own.Length > 0 && guess.SenderDomain.Equals(own, StringComparison.OrdinalIgnoreCase);
            if (fromUs && guess.OriginalFrom.Length > 0 && !DomainOf(guess.OriginalFrom).Equals(own, StringComparison.OrdinalIgnoreCase))
            {   // a colleague forwarded a vendor's mail: it is a received mail from that vendor
                guess.Direction = MailEntry.Received;
                other = guess.OriginalFrom;
            }
            else if (fromUs)
            {
                guess.Direction = MailEntry.Sent;
                other = FirstOutside(guess.To, own) is { Length: > 0 } t ? t : FirstOutside(guess.Cc, own);
            }
            else
            {
                if (guess.SenderDomain.Length > 0) guess.Direction = MailEntry.Received;
                other = guess.From;
            }
            guess.Company = PreferWrittenForm(CompanyOf(other), lines);
        }

        /// <summary>Where a label's value was read: left edge, bottom of its last line, line height.</summary>
        private sealed record ValueSpot(double Left, double Bottom, double H);

        private static (Dictionary<string, string> Found, HashSet<OcrLine> Used, OcrLine? First) ReadLabels(List<OcrLine> lines) =>
            ReadLabels(lines, new Dictionary<string, ValueSpot>());

        private static (Dictionary<string, string> Found, HashSet<OcrLine> Used, OcrLine? First) ReadLabels(
            List<OcrLine> lines, Dictionary<string, ValueSpot> spots)
        {
            var used = new HashSet<OcrLine>();
            var found = new Dictionary<string, string>();
            OcrLine? first = null;
            double pageRight = lines.Count == 0 ? 0 : lines.Max(l => l.X + l.W);
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                var m = MatchLabel(line.Text) ?? MatchLabel(line.Text, fuzzy: true);
                if (m == null || found.ContainsKey(m.Key)) continue;
                used.Add(line);
                first ??= line;
                string value = m.Rest;
                if (value.Length == 0)
                {
                    // the value sits right of the label — often split by OCR into several pieces on that row — else on the next line
                    var sameRow = lines.Where(o => o != line && !used.Contains(o) && o.X > line.X + line.W * 0.5
                                                  && Math.Abs(Center(o) - Center(line)) < Math.Max(o.H, line.H) * 0.7
                                                  && !IsLabelLine(o.Text))
                                       .OrderBy(o => o.X).ToList();
                    if (sameRow.Count == 0 && i + 1 < lines.Count && !IsLabelLine(lines[i + 1].Text)) sameRow.Add(lines[i + 1]);
                    if (sameRow.Count > 0)
                    {
                        value = string.Join(" ", sameRow.Select(o => o.Text.Trim())).TrimStart(':', '：', ' ', '|').Trim();
                        foreach (var o in sameRow) used.Add(o);
                        // a long address list wraps: lines just below, in the value column, up to the next label row. Only while
                        // the line above was cut — it ran to the right edge, or stopped inside an open <address> — otherwise
                        // the next line is the next row (e.g. 참조 whose label the OCR missed), not a continuation.
                        var last = sameRow[^1];
                        double left = sameRow.Min(o => o.X);
                        foreach (var o in lines.Where(o => o.Y > last.Y + last.H * 0.6 && !used.Contains(o)).OrderBy(o => o.Y))
                        {
                            bool cut = !textInput && (last.X + last.W >= pageRight * 0.8 || OpenAddress(value));
                            if (!cut || o.Y - (last.Y + last.H) > last.H * 1.2 || Math.Abs(o.X - left) > last.H * 2.5 || IsLabelLine(o.Text)
                                || lines.Any(l => l != o && IsLabelLine(l.Text) && Math.Abs(Center(l) - Center(o)) < l.H * 0.7)) break;
                            value = JoinWrapped(value, o.Text.Trim());
                            used.Add(o);
                            last = o;
                        }
                        spots[m.Key] = new ValueSpot(left, last.Y + last.H, last.H);
                    }
                }
                value = StripButtons(value);
                if (value.Length > 0) found[m.Key] = value;
            }
            return (found, used, first);
        }

        private static readonly Regex Person = new(@"(?:""(?<name>[^""<>]*)""\s*)?<(?<addr>[^<>]+)>", RegexOptions.Compiled);

        /// <summary>address (lower case) → the display name it was last saved with ("" when none).</summary>
        private static Dictionary<string, string> AddressBook(IEnumerable<string>? people)
        {
            var book = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (people == null) return book;
            foreach (var list in people)
                foreach (Match m in Person.Matches(Tidy(list ?? "")))
                {
                    var addr = m.Groups["addr"].Value.Trim();
                    if (!Email.IsMatch(addr) || Email.Match(addr).Value.Length != addr.Length) continue;
                    var name = m.Groups["name"].Value.Trim();
                    if (name.Length > 0 && !name.Contains('@')) book[addr] = name;
                    else book.TryAdd(addr, "");
                }
            return book;
        }

        /// <summary>
        /// Fixes OCR letter mistakes in addresses against <paramref name="book"/>: same domain, and the part before '@' at most
        /// 2 edits away (rn↔m, l↔I, a stray symbol…) with one clear closest match. A known address also gets its saved name.
        /// </summary>
        private static string FixKnown(string people, Dictionary<string, string> book)
        {
            if (book.Count == 0 || people.Length == 0) return people;
            return Person.Replace(people, m =>
            {
                string addr = m.Groups["addr"].Value.Trim(), name = m.Groups["name"].Value.Trim();
                string? hit = book.ContainsKey(addr) ? book.Keys.First(k => k.Equals(addr, StringComparison.OrdinalIgnoreCase)) : null;
                int at = addr.IndexOf('@');
                if (hit == null && at > 0)
                {
                    string local = new string(addr[..at].Where(c => c < 128).ToArray()).ToLowerInvariant(), domain = addr[(at + 1)..];
                    var close = book.Keys.Where(k => k.EndsWith("@" + domain, StringComparison.OrdinalIgnoreCase))
                                         .Select(k => (k, d: Edits(local, k[..k.IndexOf('@')].ToLowerInvariant())))
                                         .Where(x => x.d <= Math.Min(2, Math.Max(1, local.Length / 3)))
                                         .OrderBy(x => x.d).ToList();
                    if (close.Count > 0 && (close.Count == 1 || close[1].d > close[0].d)) hit = close[0].k;
                }
                if (hit == null) return m.Value;
                // a name that is the address itself stays the address; otherwise the saved spelling wins over OCR
                string known = book[hit];
                string shownName = name.Contains('@') ? hit : known.Length > 0 ? known : name;
                return shownName.Length > 0 ? $"\"{shownName}\" <{hit}>" : $"<{hit}>";
            });
        }

        /// <summary>Edit distance (insert / delete / replace one character).</summary>
        private static int Edits(string a, string b)
        {
            var prev = Enumerable.Range(0, b.Length + 1).ToArray();
            for (int i = 1; i <= a.Length; i++)
            {
                var cur = new int[b.Length + 1];
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                prev = cur;
            }
            return prev[b.Length];
        }

        private static bool IsLabelLine(string t) => MatchLabel(t) != null || MatchLabel(t, fuzzy: true) != null;

        /// <summary>A wrapped address list: "…&lt;heeen" + "@kpint.co.kr&gt;" is one address, so no space inside an open &lt;…&gt;.</summary>
        private static string JoinWrapped(string a, string b) => OpenAddress(a) ? a + b : a + " " + b;

        private static bool OpenAddress(string a) =>
            Math.Max(a.LastIndexOf('<'), a.LastIndexOf('〈')) > Math.Max(a.LastIndexOf('>'), a.LastIndexOf('〉'));

        /// <summary>The subject line of web mails without a 제목 label: just above the first header row, left-aligned with it.</summary>
        private static string SubjectAbove(List<OcrLine> lines, OcrLine firstLabel, HashSet<OcrLine> used)
        {
            double width = Math.Max(1, lines.Max(l => l.X + l.W));
            var cand = lines.Where(l => !used.Contains(l) && l.Y + l.H <= firstLabel.Y + firstLabel.H * 0.3
                                        && firstLabel.Y - l.Y < firstLabel.H * 4.5
                                        && Math.Abs(l.X - firstLabel.X) < width * 0.12
                                        && LooksLikeSubject(l.Text))
                            .OrderByDescending(l => l.Y).FirstOrDefault();
            return cand == null ? "" : CleanSubject(cand.Text);
        }

        private static bool IsForwardMarker(string t)
        {
            // "…#layer_original_message" in a link (the 원문보기 button) is not the divider of a forwarded mail
            if (t.Contains("://") || t.Length > 80) return false;
            var c = new string(t.Where(ch => !char.IsWhiteSpace(ch) && ch != '-' && ch != '_' && ch != '=').ToArray()).ToLowerInvariant();
            return c.Contains("originalmessage") || c.Contains("원본메시지") || c.Contains("전달된메시지") || c.Contains("forwardedmessage");
        }

        /// <summary>"이다흰[heeen@kpint.co.kr]님" (the signed-in account in the page header) → "kpint.co.kr".</summary>
        private static string LoginDomain(List<OcrLine> lines)
        {
            foreach (var l in lines)
            {
                var m = Regex.Match(Tidy(l.Text), @"[\[(<]\s*([A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+)\s*[\])>]\s*님");
                if (m.Success) return DomainOf(m.Groups[1].Value);
            }
            return "";
        }

        /// <summary>Every mail domain in a list of people, in order ("a@x.kr, b@y.com" → x.kr, y.com).</summary>
        public static IEnumerable<string> DomainsOf(string people) => AllDomains(people).Distinct();

        private static IEnumerable<string> AllDomains(string people) =>
            Email.Matches(Tidy(people)).Select(m => m.Value[(m.Value.IndexOf('@') + 1)..].ToLowerInvariant());

        /// <summary>The first address in a list whose domain isn't ours ("" when all are internal).</summary>
        private static string FirstOutside(string people, string own)
        {
            foreach (var part in Tidy(people).Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var d = DomainOf(part);
                if (d.Length > 0 && !d.Equals(own, StringComparison.OrdinalIgnoreCase)) return part.Trim();
            }
            return "";
        }

        /// <summary>The domain word as it is written in the mail, e.g. "pcnot" → "PCNOT" when the text says "PCNOT 김주환 차장".</summary>
        private static string PreferWrittenForm(string company, List<OcrLine> lines)
        {
            if (company.Length < 2 || !company.All(c => c < 128)) return company;
            foreach (var l in lines)
                foreach (Match w in Regex.Matches(l.Text, @"[A-Za-z][A-Za-z0-9&\-]+"))
                    if (w.Value.Equals(company, StringComparison.OrdinalIgnoreCase) && w.Value != company
                        && !l.Text.Contains('@')) return w.Value;
            return company;
        }

        private static readonly string[] Buttons = { "주소추가", "수신차단", "주소록추가", "차단", "번역" };

        /// <summary>Removes web mail buttons OCR'd next to a value ("… &lt;a@b.kr&gt; 주소추가 수신차단").</summary>
        private static string StripButtons(string v)
        {
            foreach (var b in Buttons)
            {
                var spaced = string.Join(@"\s*", b.Select(ch => Regex.Escape(ch.ToString())));
                v = Regex.Replace(v, @"[\[(]?\s*" + spaced + @"\s*[\])]?", " ");
            }
            // the buttons OCR'd as garbage after the last address ("<a@b.net〉 [흐至트기"): a bracket with no address in it
            v = Regex.Replace(v, @"(?<=[>〉])\s*[\[(【][^@<>〈〉]*$", "");
            return Regex.Replace(v, @"\s{2,}", " ").Trim().TrimEnd(',', ';').Trim();
        }

        private static readonly Regex AttachmentRx = new(
            @"^\s*(?:\S{1,2}\s+)?\[\s*(?<size>[\d.,]+\s*[KMG]?B)\s*\]\s*(?<name>\S.*?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex FileExt = new(@"\.[A-Za-z0-9]{1,5}$", RegexOptions.Compiled);

        /// <summary>
        /// "…회의록20261029聿pt〉〈" (the extension misread): trailing junk is cut, and when another line (often the subject)
        /// spells the same name with an extension, that spelling is used.
        /// </summary>
        private static string FixFileName(string name, List<OcrLine> lines)
        {
            name = Regex.Replace(name.Trim(), @"[^\p{L}\p{N})\]]+$", "");
            if (FileExt.IsMatch(name)) return name;
            int keep = Math.Max(6, name.Length - 4);
            if (name.Length > keep)
            {
                string stem = name[..keep];
                foreach (var l in lines)
                {
                    var m = Regex.Match(l.Text, Regex.Escape(stem) + @"[^\s\[\]]{0,6}?\.[A-Za-z0-9]{1,5}");
                    if (m.Success) return m.Value;
                }
            }
            return name;
        }

        private sealed record LabelHit(string Key, string Rest);

        /// <summary>"보 낸 사 람 : 홍길동 &lt;a@b.kr&gt;" → (from, "홍길동 &lt;a@b.kr&gt;").</summary>
        private static LabelHit? MatchLabel(string text, bool fuzzy = false)
        {
            // OCR may put a symbol (the [+] box next to 보낸사람: "+", "田", "[+]") in front of the label: try without it too.
            var starts = new List<int> { 0 };
            int k = 0;
            while (k < text.Length && !IsWordChar(text[k])) k++;
            if (k > 0 && k < text.Length) starts.Add(k);
            int sp = text.IndexOf(' ', k);
            if (sp > k && sp - k <= 2 && sp + 1 < text.Length) starts.Add(sp + 1);
            foreach (int s in starts)
                if ((fuzzy ? FuzzyLabelAt(text, s) : MatchLabelAt(text, s)) is { } hit) return hit;
            // "구보낸사람" / "日참조": one stray character glued to a label that stands alone on its OCR line
            var t = text.Trim();
            if (t.Length >= 3 && (fuzzy ? FuzzyLabelAt(t, 1) : MatchLabelAt(t, 1)) is { Rest.Length: 0 } glued) return glued;
            return null;
        }

        /// <summary>
        /// OCR of small Korean text swaps single syllables (보낸사람 → 선낸사람, 받는사람 → 반는사람, 참조 → 참초). A Korean label
        /// with one wrong syllable is accepted when the label stands alone or is followed by ':' — i.e. when it looks like a
        /// header row, not like a sentence.
        /// </summary>
        private static LabelHit? FuzzyLabelAt(string full, int start)
        {
            string text = full[start..];
            LabelHit? best = null;
            int bestMiss = int.MaxValue;
            foreach (var (key, labels) in LabelSets)
                foreach (var label in labels.Where(l => l[0] >= 0xAC00))
                {
                    int i = 0, j = 0, miss = 0;
                    while (i < text.Length && j < label.Length)
                    {
                        if (char.IsWhiteSpace(text[i])) { i++; continue; }
                        if (text[i] != label[j]) miss++;
                        i++; j++;
                    }
                    if (j < label.Length || miss > 1 || miss >= label.Length) continue;
                    var after = text[i..].TrimStart(' ');
                    if (after.Length > 0 && after[0] != ':' && after[0] != '：') continue;
                    if (miss < bestMiss)
                    {
                        bestMiss = miss;
                        best = new LabelHit(key, after.TrimStart(':', '：', ' ', '|').Trim());
                    }
                }
            return best;
        }

        private static bool IsWordChar(char c) => c is >= '가' and <= '힣' || (c < 128 && char.IsLetterOrDigit(c));

        private static LabelHit? MatchLabelAt(string full, int start)
        {
            string text = full[start..];
            foreach (var (key, labels) in LabelSets)
                foreach (var label in labels.OrderByDescending(l => l.Length))
                {
                    int consumed = Consume(text, label);
                    if (consumed < 0) continue;
                    string rest = text[consumed..].TrimStart(' ', ':', '：', '|', '·', '\t').Trim();
                    bool latin = label[0] < 128;
                    // English labels must be followed by ':' (or end the line) — "To do" / "Date of ..." are not labels.
                    if (latin)
                    {
                        var after = text[consumed..].TrimStart(' ');
                        if (after.Length > 0 && after[0] != ':' && after[0] != '：') continue;
                    }
                    return new LabelHit(key, rest);
                }
            return null;
        }

        /// <summary>Length of the prefix of <paramref name="text"/> that spells <paramref name="label"/> ignoring spaces; -1 if none.</summary>
        private static int Consume(string text, string label)
        {
            int i = 0, j = 0;
            while (i < text.Length && j < label.Length)
            {
                if (char.IsWhiteSpace(text[i])) { i++; continue; }
                if (char.ToLowerInvariant(text[i]) != char.ToLowerInvariant(label[j])) return -1;
                i++; j++;
            }
            return j == label.Length ? i : -1;
        }

        private static double Center(OcrLine l) => l.Y + l.H / 2;

        /// <summary>Joins OCR-split addresses ("a @ b . kr") and fixes dots read as commas inside &lt;...&gt; and after '@'.</summary>
        private static string Tidy(string s)
        {
            s = Regex.Replace(s, @"[•∙●“”„″˝]{1,2}|·{2}|''", "\"");   // quotes read as dots / curly quotes
            s = s.Replace('〈', '<').Replace('〉', '>').Replace('＜', '<').Replace('＞', '>').Replace('《', '<').Replace('》', '>');
            s = Regex.Replace(s, @"\s*([@.])\s*", "$1");
            // inside <…> a space or comma between letters is a misread dot ("<a@pcnot net>", "<a@b,co,kr>")
            s = Regex.Replace(s, @"<[^<>]*>", m => Regex.Replace(m.Value, @"(?<=[A-Za-z0-9])[\s,]+(?=[A-Za-z0-9])", ".").Replace(" ", ""));
            // the comma between people read as a dot: <a@b.net>."김주환" → <a@b.net>, "김주환"
            s = Regex.Replace(s, @">\s*[.,]\s*(?=[""\p{L}])", ">, ");
            // an address cut by the line wrap whose display name is the address itself: "x@kpint.co.kr" <xo.kr> → <x@kpint.co.kr>
            s = Regex.Replace(s, @"""([A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+)""\s*<[^<>@]*>", "\"$1\" <$1>");
            // a display name missing its closing quote: "이현로 <…> → "이현로" <…>; and the stray space in "차동현 "
            s = Regex.Replace(s, @"""([^""<>,]+?)\s*""?\s*<", m => "\"" + m.Groups[1].Value.Trim() + "\" <");
            // …and one missing its opening quote: 유봉준" <…> → "유봉준" <…>
            s = Regex.Replace(s, @"(^|,\s*)([^""<>,\s][^""<>,]*?)""+\s*<", m => m.Groups[1].Value + "\"" + m.Groups[2].Value.Trim() + "\" <");
            s = Regex.Replace(s, @"@[A-Za-z0-9\-]+(?:[.,][A-Za-z0-9\-]+)+", m => m.Value.Replace(',', '.'));
            return Regex.Replace(s, @"\s{2,}", " ").Trim();
        }

        /// <summary>
        /// Drops the favourite star in front of the subject: OCR reads ☆ as a symbol ("*", "#", "☆") or as a stray single
        /// character ("女", "ㅎ"), so leading symbols and a lone non-Hangul, non-ASCII character before a space are removed.
        /// </summary>
        private static string CleanSubject(string s)
        {
            s = Regex.Replace(s, @"\s{2,}", " ").Trim().Trim(':', '：');
            s = Regex.Replace(s, @"^[^\p{L}\p{N}\[\(【]+", "").Trim();
            s = Regex.Replace(s, @"^(?:[^\x00-\x7F가-힣]|[ㄱ-ㅣ])\s+", "").Trim();
            return Regex.Replace(s, @"^[^\p{L}\p{N}\[\(【]+", "").Trim();
        }

        private static bool LooksLikeSubject(string t)
        {
            var s = t.Trim();
            if (s.Length < 3 || s[0] == ':' || s[0] == '：') return false;
            if (MatchLabel(s, fuzzy: true) != null) return false;   // a misread label ("선낸사람") is not a subject
            if (IsToolbar(s)) return false;
            if (Email.IsMatch(Tidy(s)) || DateRx.IsMatch(s) || MatchLabel(s) != null) return false;
            return s.Count(char.IsLetterOrDigit) >= 3;
        }

        private static readonly string[] ToolbarWords = { "원문보기", "외국어메일", "파일로저장", "메일인쇄", "답장", "전체답장", "전달", "스팸신고" };

        private static readonly HashSet<string> ButtonWords = new()
            { "외국어메일보기", "원문보기", "인쇄", "파일로", "저장", "파일로저장", "답장", "전체답장", "전달", "삭제", "스팸신고", "목록", "이전", "다음", "모두저장" };

        /// <summary>The web mail's button row above the header ("외국어메일보기 원문보기 인쇄 파일로 저장") — not the subject.</summary>
        private static bool IsToolbar(string t)
        {
            var c = new string(t.Where(ch => !char.IsWhiteSpace(ch)).ToArray());
            if (ToolbarWords.Count(w => c.Contains(w)) >= 2 || ToolbarWords.Contains(c)) return true;
            // copied as separate lines ("파일로 저장", "인쇄"): every word is a button word — "자료 전달" stays a subject
            var words = t.Split(new[] { ' ', '\t', '|' }, StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('[', ']', '(', ')')).ToList();
            return words.Count > 0 && words.All(ButtonWords.Contains);
        }

        public static string DomainOf(string person)
        {
            var m = Email.Match(Tidy(person));
            return m.Success ? m.Value[(m.Value.IndexOf('@') + 1)..].ToLowerInvariant() : "";
        }

        /// <summary>"[ABC비전] 홍길동 &lt;hong@abc.co.kr&gt;" → "ABC비전"; "홍길동 &lt;hong@abcvision.co.kr&gt;" → "abcvision".</summary>
        public static string CompanyOf(string person)
        {
            if (person.Length == 0) return "";
            var first = person.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? person;
            var bracket = Regex.Match(first, @"[\[\(【（]\s*([^\]\)】）]{2,30})\s*[\]\)】）]");
            if (bracket.Success && !bracket.Groups[1].Value.Contains('@')) return bracket.Groups[1].Value.Trim();

            string domain = DomainOf(first);
            if (domain.Length == 0) return "";
            var parts = domain.Split('.').Where(p => !Suffixes.Contains(p)).ToList();
            string name = parts.Count > 0 ? parts[^1] : "";
            if (name.Length == 0 || FreeMail.Contains(name, StringComparer.OrdinalIgnoreCase)) return "";
            return name;
        }

        /// <summary>
        /// OCR damage inside numbers: "2026-1 1-20" (a space inside 11), "1O:4O" / "l0:40" (letters for 0 and 1),
        /// "10:4 0", "1 0:40". Only touches characters next to digits.
        /// </summary>
        private static string NormalizeDigits(string text)
        {
            text = Regex.Replace(text, @"(?<=\d)[Oo○](?=[\d\s:;.\-/]|$)|(?<=[\s:;.\-/]|^)[Oo○](?=\d)", "0");
            text = Regex.Replace(text, @"(?<=\d)[lI|ㅣ!](?=[\d\s:;.\-/]|$)|(?<=[\s:;.\-/]|^)[lI|ㅣ](?=\d)", "1");
            text = Regex.Replace(text, @"(?<=[:;]\s?\d)\s(?=\d(?!\d))", "");          // 10:4 0  → 10:40
            text = Regex.Replace(text, @"(?<=(?:^|\s)\d)\s(?=\d\s*[:;])", "");         // 1 0:40  → 10:40
            text = Regex.Replace(text, @"(?<=\d)\s*[:;]\s+(?=\d)", ":");              // 15:02: 15 → 15:02:15
            return text;
        }

        private static int Num(Group g) => int.Parse(Regex.Replace(g.Value, @"\s", ""), CultureInfo.InvariantCulture);

        public static DateTime? ParseDate(string text)
        {
            text = NormalizeDigits(text);
            var m = DateRx.Match(text);
            if (!m.Success) return null;
            int y = Num(m.Groups["y"]);
            if (y < 100) y += 2000;
            int mo = Num(m.Groups["m"]);
            int d = Num(m.Groups["d"]);
            if (mo is < 1 or > 12 || d is < 1 or > 31 || y is < 2000 or > 2100) return null;
            int h = 0, min = 0;
            // the time usually follows the date ("2026.11.20 (금) 오후 3:30"); "오후" may also come first
            var tm = TimeRx.Match(text, m.Index + m.Length);
            if (!tm.Success) tm = TimeRx.Match(text);
            // "12:30:58" read without the first colon ("1230:58"): hours and minutes are the four digits before it
            var packed = Regex.Match(text[(m.Index + m.Length)..], @"(?<!\d)(?<h>[01]\d|2[0-3])(?<min>[0-5]\d)\s*[:;]\s*\d{2}(?!\d)");
            if (packed.Success && (!tm.Success || int.Parse(tm.Groups["h"].Value, CultureInfo.InvariantCulture) > 23))
            {
                h = int.Parse(packed.Groups["h"].Value, CultureInfo.InvariantCulture);
                min = int.Parse(packed.Groups["min"].Value, CultureInfo.InvariantCulture);
            }
            else if (tm.Success && (tm.Index >= m.Index + m.Length || tm.Index + tm.Length <= m.Index))
            {
                h = int.Parse(tm.Groups["h"].Value, CultureInfo.InvariantCulture);
                min = int.Parse(tm.Groups["min"].Value, CultureInfo.InvariantCulture);
                string ap = (tm.Groups["ap"].Value + tm.Groups["ap2"].Value).ToUpperInvariant();
                if ((ap == "오후" || ap == "PM") && h < 12) h += 12;
                if ((ap == "오전" || ap == "AM") && h == 12) h = 0;
                if (h > 23 || min > 59) { h = 0; min = 0; }
            }
            try { return new DateTime(y, mo, Math.Min(d, DateTime.DaysInMonth(y, mo)), h, min, 0); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
    }
}
