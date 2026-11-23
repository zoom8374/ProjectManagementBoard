using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace TaskSheetTool
{
    /// <summary>
    /// Turns a table of strings (an Excel sheet, or cells copied from Excel) into checklist rows. The header row is found
    /// by its titles (No / 검사 파트 / 항목 / 업무 내용 / 완료 예정일 / 상태 / 비고 / one extra column = meeting notes), so
    /// summary cells above the table and extra columns are ignored.
    /// </summary>
    public static class TableImport
    {
        enum Col { No, Part, Item, Text, Due, Status, Note, Meeting }

        public sealed class Result
        {
            public List<TaskRow> Rows { get; } = new();
            /// <summary>Header text of the meeting column, when the table had one.</summary>
            public string? MeetingTitle { get; set; }
        }

        /// <summary>
        /// Reads <paramref name="table"/>. Without a recognizable header row: a single column is taken as task texts, and
        /// 5+ columns as the layout "엑셀로 복사" writes (No, 파트, 항목, 업무, 예정일, 상태, 비고, 회의). Otherwise null.
        /// </summary>
        public static Result? Read(IReadOnlyList<string[]> table)
        {
            var (headerRow, map, meetingTitle) = FindHeader(table);
            int first = headerRow + 1;
            if (map == null)
            {
                int width = table.Count == 0 ? 0 : table.Max(r => r.Length);
                if (width == 1) map = new() { [Col.Text] = 0 };
                else if (width >= 5)
                    map = new() { [Col.No] = 0, [Col.Part] = 1, [Col.Item] = 2, [Col.Text] = 3, [Col.Due] = 4, [Col.Status] = 5, [Col.Note] = 6, [Col.Meeting] = 7 };
                else return null;
                first = 0;
            }

            var result = new Result { MeetingTitle = meetingTitle };
            string part = "", item = "";
            for (int i = first; i < table.Count; i++)
            {
                var cells = table[i];
                string Get(Col c) => map.TryGetValue(c, out int idx) && idx < cells.Length ? Clean(cells[idx]) : "";

                string text = Get(Col.Text);
                if (text.Length == 0) continue;   // blank or summary line

                // Merged cells arrive as blanks when copied from Excel: a blank part / item continues the one above.
                string p = Get(Col.Part), it = Get(Col.Item);
                if (p.Length > 0) { if (p != part) item = ""; part = p; }
                if (it.Length > 0) item = it;

                var row = new TaskRow
                {
                    Part = part, Item = item,
                    Status = Statuses.Normalize(Get(Col.Status)),
                    Note = Get(Col.Note),
                    Meeting = Get(Col.Meeting),
                    IsGroup = Get(Col.No) is "-" or "–" or "—",
                };

                string t = text.TrimStart();
                if (t.StartsWith('└') || t.StartsWith('ㄴ') && t.Length > 1 && t[1] == ' ')
                {
                    row.Level = 1;
                    t = t.Substring(1).TrimStart();
                }
                row.Text = t;

                string due = Get(Col.Due);
                if (due.Length > 0)
                {
                    if (ParseDate(due) is { } d) row.Due = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    else row.Note = row.Note.Length == 0 ? $"예정일: {due}" : $"예정일: {due} / {row.Note}";
                }
                result.Rows.Add(row);
            }
            return result;
        }

        static (int row, Dictionary<Col, int>? map, string? meeting) FindHeader(IReadOnlyList<string[]> table)
        {
            for (int r = 0; r < Math.Min(table.Count, 20); r++)
            {
                var cells = table[r];
                var map = new Dictionary<Col, int>();
                for (int c = 0; c < cells.Length; c++)
                {
                    string h = Clean(cells[c]).Replace(" ", "").Replace("\n", "");
                    if (h.Length == 0) continue;
                    Col? col =
                        h.Equals("No", StringComparison.OrdinalIgnoreCase) || h is "No." or "번호" or "#" ? Col.No :
                        h.Contains("업무") || h.Contains("작업내용") ? Col.Text :
                        h.Contains("파트") || h is "구분" ? Col.Part :
                        h is "항목" or "분류" ? Col.Item :
                        h.Contains("예정일") || h.Contains("완료일") || h.Contains("기한") || h is "일정" ? Col.Due :
                        h is "상태" or "진행상태" ? Col.Status :
                        h.Contains("비고") ? Col.Note : null;
                    if (col is { } k && !map.ContainsKey(k)) map[k] = c;
                }
                if (!map.ContainsKey(Col.Text) || map.Count < 3) continue;

                // The first titled column right of the known ones is the meeting-notes column (e.g. "9/30 사내미팅").
                string? meeting = null;
                int last = map.Values.Max();
                for (int c = last + 1; c < cells.Length; c++)
                {
                    string h = Clean(cells[c]);
                    if (h.Length == 0) continue;
                    map[Col.Meeting] = c;
                    meeting = h;
                    break;
                }
                return (r, map, meeting);
            }
            return (-1, null, null);
        }

        static string Clean(string? s) =>
            (s ?? "").Replace("_x000D_", "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();

        /// <summary>Excel serial numbers and the usual written forms (2026-10-04, 2026.10.4, 10/4, 10-4, 10.4).</summary>
        public static DateTime? ParseDate(string s)
        {
            s = s.Trim();
            if (s.Length == 0) return null;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double serial) && serial > 20000 && serial < 80000)
                return DateTime.FromOADate(Math.Floor(serial));

            string n = s.Replace(" ", "").Replace('.', '-').Replace('/', '-').TrimEnd('-');
            string[] full = { "yyyy-M-d", "yy-M-d", "yyyyMMdd" };
            if (DateTime.TryParseExact(n, full, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d.Date;
            if (DateTime.TryParseExact(n, "M-d", CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
                return new DateTime(DateTime.Today.Year, d.Month, d.Day);
            if (DateTime.TryParse(s, CultureInfo.GetCultureInfo("ko-KR"), DateTimeStyles.None, out d)) return d.Date;
            return null;
        }

        // ───────────────────────── clipboard (tab separated, as Excel copies) ─────────────────────────

        /// <summary>Splits text copied from Excel: tabs between cells, quoted cells may hold line breaks.</summary>
        public static List<string[]> ParseTsv(string text)
        {
            var rows = new List<string[]>();
            var row = new List<string>();
            var cell = new StringBuilder();
            bool quoted = false, atCellStart = true;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (quoted)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                        else quoted = false;
                    }
                    else cell.Append(ch);
                    continue;
                }
                if (ch == '"' && atCellStart) { quoted = true; atCellStart = false; continue; }
                if (ch == '\t') { row.Add(cell.ToString()); cell.Clear(); atCellStart = true; continue; }
                if (ch == '\r' || ch == '\n')
                {
                    if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    row.Add(cell.ToString()); cell.Clear(); atCellStart = true;
                    rows.Add(row.ToArray()); row.Clear();
                    continue;
                }
                cell.Append(ch);
                atCellStart = false;
            }
            if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row.ToArray()); }
            rows.RemoveAll(r => r.All(string.IsNullOrWhiteSpace));
            return rows;
        }

        /// <summary>The sheet as tab-separated text with a header row, ready to paste into Excel.</summary>
        public static string ToTsv(TaskSheet sheet)
        {
            static string Q(string s) => s.Contains('\n') || s.Contains('\t') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
            var sb = new StringBuilder();
            sb.Append(string.Join("\t", "No", "검사 파트", "항목", "업무 내용", "완료 예정일", "상태", "비고", Q(sheet.MeetingTitle))).Append("\r\n");
            int no = 0;
            foreach (var r in sheet.Rows)
            {
                string num = r.IsGroup ? "-" : (++no).ToString(CultureInfo.InvariantCulture);
                string text = (r.Level > 0 ? " └ " : "") + r.Text;
                string due = r.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
                sb.Append(string.Join("\t", num, Q(r.Part), Q(r.Item), Q(text), due, r.Status, Q(r.Note), Q(r.Meeting))).Append("\r\n");
            }
            return sb.ToString();
        }
    }

    /// <summary>Minimal .xlsx reader (no packages): every worksheet as a table of strings, merged ranges filled in.</summary>
    public static class XlsxReader
    {
        static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        static readonly XNamespace Pkg = "http://schemas.openxmlformats.org/package/2006/relationships";

        public static List<(string Name, List<string[]> Rows)> Read(string path)
        {
            // FileShare.ReadWrite: the workbook may still be open in Excel.
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

            XDocument? Load(string name)
            {
                var e = zip.GetEntry(name) ?? zip.Entries.FirstOrDefault(x => x.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (e == null) return null;
                using var st = e.Open();
                return XDocument.Load(st);
            }

            var shared = new List<string>();
            if (Load("xl/sharedStrings.xml") is { } sst)
                foreach (var si in sst.Root!.Elements(S + "si"))
                    shared.Add(string.Concat(si.Descendants(S + "t").Where(t => t.Parent?.Name != S + "rPh").Select(t => t.Value)));

            var rels = new Dictionary<string, string>();
            if (Load("xl/_rels/workbook.xml.rels") is { } relDoc)
                foreach (var rel in relDoc.Root!.Elements(Pkg + "Relationship"))
                {
                    string target = (string?)rel.Attribute("Target") ?? "";
                    target = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
                    rels[(string?)rel.Attribute("Id") ?? ""] = target;
                }

            var result = new List<(string, List<string[]>)>();
            var wb = Load("xl/workbook.xml") ?? throw new InvalidDataException("workbook.xml이 없습니다.");
            foreach (var sh in wb.Root!.Element(S + "sheets")?.Elements(S + "sheet") ?? Enumerable.Empty<XElement>())
            {
                string name = (string?)sh.Attribute("name") ?? "Sheet";
                string rid = (string?)sh.Attribute(R + "id") ?? "";
                if (!rels.TryGetValue(rid, out var target)) continue;
                var doc = Load(target);
                if (doc == null) continue;
                result.Add((name, ReadSheet(doc, shared)));
            }
            return result;
        }

        static List<string[]> ReadSheet(XDocument doc, List<string> shared)
        {
            var cells = new Dictionary<(int r, int c), string>();
            int maxR = -1, maxC = -1;
            foreach (var c in doc.Descendants(S + "c"))
            {
                if (!TryRef((string?)c.Attribute("r"), out int row, out int col)) continue;
                string type = (string?)c.Attribute("t") ?? "";
                string v = (string?)c.Element(S + "v") ?? "";
                string value = type switch
                {
                    "s" => int.TryParse(v, out int i) && i >= 0 && i < shared.Count ? shared[i] : "",
                    "inlineStr" => string.Concat(c.Element(S + "is")?.Descendants(S + "t").Select(t => t.Value) ?? Enumerable.Empty<string>()),
                    "b" => v == "1" ? "TRUE" : "FALSE",
                    _ => v,
                };
                if (value.Length == 0) continue;
                cells[(row, col)] = value;
                maxR = Math.Max(maxR, row); maxC = Math.Max(maxC, col);
            }

            // Merged ranges keep their value in the top-left cell only: copy it to the whole range.
            foreach (var m in doc.Descendants(S + "mergeCell"))
            {
                var parts = ((string?)m.Attribute("ref") ?? "").Split(':');
                if (parts.Length != 2 || !TryRef(parts[0], out int r0, out int c0) || !TryRef(parts[1], out int r1, out int c1)) continue;
                if (!cells.TryGetValue((r0, c0), out var v)) continue;
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c++)
                        cells[(r, c)] = v;
                maxR = Math.Max(maxR, r1); maxC = Math.Max(maxC, c1);
            }

            var rows = new List<string[]>();
            for (int r = 0; r <= maxR; r++)
            {
                var line = new string[maxC + 1];
                for (int c = 0; c <= maxC; c++) line[c] = cells.TryGetValue((r, c), out var v) ? v : "";
                rows.Add(line);
            }
            return rows;
        }

        /// <summary>"E12" → row 11, column 4 (zero based).</summary>
        static bool TryRef(string? a1, out int row, out int col)
        {
            row = col = -1;
            if (string.IsNullOrEmpty(a1)) return false;
            int i = 0, c = 0;
            while (i < a1.Length && char.IsLetter(a1[i])) { c = c * 26 + (char.ToUpperInvariant(a1[i]) - 'A' + 1); i++; }
            if (i == 0 || !int.TryParse(a1.AsSpan(i), NumberStyles.None, CultureInfo.InvariantCulture, out int r)) return false;
            row = r - 1; col = c - 1;
            return true;
        }
    }
}
