using System.Globalization;
using System.Text.Json.Serialization;

namespace TaskSheetTool
{
    /// <summary>The four task states of the sheet (same as the Excel checklist's drop-down).</summary>
    public static class Statuses
    {
        public const string Planned = "예정";
        public const string Doing = "진행중";
        public const string Done = "완료";
        public const string Hold = "보류";

        public static readonly string[] All = { Planned, Doing, Done, Hold };

        /// <summary>Unknown or empty text becomes 예정.</summary>
        public static string Normalize(string? s)
        {
            s = (s ?? "").Trim().Replace(" ", "");
            return All.Contains(s) ? s : Planned;
        }
    }

    /// <summary>One line of the checklist (one Excel row).</summary>
    public class TaskRow
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        /// <summary>검사 파트 (e.g. "치수 검사"). Consecutive rows with the same value are drawn as one merged cell.</summary>
        public string Part { get; set; } = "";

        /// <summary>항목 (e.g. "카메라"). Merged like <see cref="Part"/>, inside a part.</summary>
        public string Item { get; set; } = "";

        /// <summary>업무 내용.</summary>
        public string Text { get; set; } = "";

        /// <summary>완료 예정일, "yyyy-MM-dd", or null.</summary>
        public string? Due { get; set; }

        public string Status { get; set; } = Statuses.Planned;

        /// <summary>비고.</summary>
        public string Note { get; set; } = "";

        /// <summary>The sheet's meeting-notes column (its header is <see cref="TaskSheet.MeetingTitle"/>).</summary>
        public string Meeting { get; set; } = "";

        /// <summary>A "-" row of the Excel sheet: the title of the sub-tasks below it. Not numbered and not counted.</summary>
        public bool IsGroup { get; set; }

        /// <summary>0 = normal, 1 = sub-task (shown with "└").</summary>
        public int Level { get; set; }

        public TaskRow Clone(bool keepId) => new()
        {
            Id = keepId ? Id : Guid.NewGuid(),
            Part = Part, Item = Item, Text = Text, Due = Due, Status = Status,
            Note = Note, Meeting = Meeting, IsGroup = IsGroup, Level = Level,
        };

        [JsonIgnore]
        public DateTime? DueDate =>
            DateTime.TryParseExact(Due, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

        /// <summary>Not finished (완료/보류) and its date has passed.</summary>
        public bool IsOverdue(DateTime today) =>
            !IsGroup && DueDate is { } d && d < today && Status != Statuses.Done && Status != Statuses.Hold;

        /// <summary>Matches the same task in another sheet when the ids differ (sheets imported from Excel).</summary>
        [JsonIgnore]
        public string MatchKey => $"{Part.Trim()}|{Item.Trim()}|{Text.Trim()}";
    }

    /// <summary>One sheet (bottom tab), e.g. a dated snapshot "261013" of the checklist.</summary>
    public class TaskSheet
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "시트";

        /// <summary>Header of the last column (e.g. "9/30 사내미팅").</summary>
        public string MeetingTitle { get; set; } = "회의 메모";

        /// <summary>The sheet this one was copied from: status changes are marked against it.</summary>
        public Guid? SourceId { get; set; }

        public List<TaskRow> Rows { get; set; } = new();

        /// <summary>A copy that keeps the row ids, so the new sheet can show what changed since this one.</summary>
        public TaskSheet CopyAs(string name) => new()
        {
            Name = name,
            MeetingTitle = MeetingTitle,
            SourceId = Id,
            Rows = Rows.Select(r => r.Clone(keepId: true)).ToList(),
        };
    }

    /// <summary>Everything one card keeps: this is what SaveState/LoadState (de)serialize.</summary>
    public class TaskSheetState
    {
        public List<TaskSheet> Sheets { get; set; } = new();
        public int ActiveSheet { get; set; }

        public static string TodayName() => DateTime.Today.ToString("yyMMdd", CultureInfo.InvariantCulture);

        /// <summary>Repairs whatever a hand-edited or older state may lack.</summary>
        public TaskSheetState Normalize()
        {
            Sheets ??= new();
            Sheets.RemoveAll(s => s == null);
            if (Sheets.Count == 0) Sheets.Add(new TaskSheet { Name = TodayName() });
            ActiveSheet = Math.Clamp(ActiveSheet, 0, Sheets.Count - 1);
            foreach (var s in Sheets)
            {
                s.Name = string.IsNullOrWhiteSpace(s.Name) ? "시트" : s.Name;
                s.MeetingTitle ??= "회의 메모";
                s.Rows ??= new();
                s.Rows.RemoveAll(r => r == null);
                foreach (var r in s.Rows)
                {
                    r.Part ??= ""; r.Item ??= ""; r.Text ??= ""; r.Note ??= ""; r.Meeting ??= "";
                    r.Status = Statuses.Normalize(r.Status);
                    r.Level = Math.Clamp(r.Level, 0, 1);
                    if (r.DueDate == null) r.Due = null;
                }
            }
            return this;
        }
    }
}
