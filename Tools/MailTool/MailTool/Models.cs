using System.Text.Json.Serialization;

namespace MailTool
{
    /// <summary>A file kept in a mail's folder (a capture image or an attachment). Only the name is stored, never a full path.</summary>
    public class MailFile
    {
        public string Name { get; set; } = "";
        public long Size { get; set; }
        public string Sha256 { get; set; } = "";
        public DateTime AddedUtc { get; set; }
        public string AddedBy { get; set; } = "";

        /// <summary>Pixel size for images (0 = not an image / unknown).</summary>
        public int Width { get; set; }
        public int Height { get; set; }
    }

    /// <summary>One mail exchanged with a vendor: its details, screen captures of it, and the files that came with it.</summary>
    public class MailEntry
    {
        public const string Received = "받음";
        public const string Sent = "보냄";

        public Guid Id { get; set; } = Guid.NewGuid();
        public DateTime Date { get; set; } = DateTime.Now;
        public string Company { get; set; } = "";
        public string Subject { get; set; } = "";
        public string Direction { get; set; } = Received;
        public string Memo { get; set; } = "";

        /// <summary>보낸사람 / 받는사람 / 참조 as written in the mail (e.g. "\"이동호\" &lt;dhlee@kpint.co.kr&gt;").</summary>
        public string From { get; set; } = "";
        public string To { get; set; } = "";
        public string Cc { get; set; } = "";

        /// <summary>보낸날짜 / 받은날짜 of the mail (null = unknown). <see cref="Date"/> follows them for sorting.</summary>
        public DateTime? SentAt { get; set; }
        public DateTime? ReceivedAt { get; set; }

        /// <summary>Keeps <see cref="Date"/> (the list's default order) on 받은날짜, else 보낸날짜.</summary>
        public void SyncDate() => Date = ReceivedAt ?? SentAt ?? Date;

        /// <summary>
        /// Folder of this mail inside the project's files folder, with '/' separators (e.g. "mail/20261120_1530_업체_제목_ab12").
        /// "" until the first file is added. Relative, so the project can move to another PC or drive letter.
        /// </summary>
        public string Folder { get; set; } = "";

        public List<MailFile> Captures { get; set; } = new();
        public List<MailFile> Attachments { get; set; } = new();

        /// <summary>
        /// The mail file (.eml) this mail was read from, kept in the mail's folder but not listed as an attachment: its body
        /// is shown in the 메일 캡쳐 area, and it can be opened as the original.
        /// </summary>
        public MailFile? Source { get; set; }

        /// <summary>
        /// 저장(확정)된 메일: fields, captures and attachments can't be changed until someone presses 수정. Who saved it and
        /// when is kept so the list and the confirm dialog can show it. (A guard against accidental edits, not a permission.)
        /// </summary>
        public bool Locked { get; set; }
        public string LockedBy { get; set; } = "";
        public DateTime? LockedAt { get; set; }

        [JsonIgnore]
        public string Title => Subject.Length > 0 ? Subject : "(제목 없음)";
    }

    /// <summary>Everything one card keeps (SaveState/LoadState). The files themselves live in the project's files folder.</summary>
    public class MailState
    {
        public int Version { get; set; } = 1;
        public List<MailEntry> Mails { get; set; } = new();
        public Guid? Selected { get; set; }

        /// <summary>Our company's mail domain (e.g. "ourco.co.kr"), learned when the user sets 받음/보냄; tells the two apart.</summary>
        public string OwnDomain { get; set; } = "";

        /// <summary>List order: "received" (받은날짜), "sent" (보낸날짜), "company" (업체), "from" (보낸사람).</summary>
        public string SortBy { get; set; } = "received";

        /// <summary>Text scale of the whole tool (1 = original sizes), changed with − / + on the card; see <see cref="FontScaler"/>.</summary>
        public double FontScale { get; set; } = 1;

        public MailState Normalize()
        {
            FontScale = FontScaler.Clamp(FontScale);
            Mails ??= new();
            Mails.RemoveAll(m => m == null);
            foreach (var m in Mails)
            {
                m.Company ??= ""; m.Subject ??= ""; m.Memo ??= ""; m.Folder ??= ""; m.From ??= ""; m.To ??= ""; m.Cc ??= "";
                m.Direction = m.Direction == MailEntry.Sent ? MailEntry.Sent : MailEntry.Received;
                m.Captures ??= new(); m.Attachments ??= new();
                m.LockedBy ??= "";
                // mails from before 보낸날짜/받은날짜 existed: their single date becomes the one that fits the direction
                if (m.SentAt == null && m.ReceivedAt == null && (m.From.Length > 0 || m.Captures.Count > 0))
                {
                    if (m.Direction == MailEntry.Sent) m.SentAt = m.Date; else m.ReceivedAt = m.Date;
                }
                m.Captures.RemoveAll(f => f == null || string.IsNullOrWhiteSpace(f.Name));
                m.Attachments.RemoveAll(f => f == null || string.IsNullOrWhiteSpace(f.Name));
            }
            OwnDomain ??= "";
            if (SortBy is not ("received" or "sent" or "company" or "from")) SortBy = "received";
            if (Selected is { } id && Mails.All(m => m.Id != id)) Selected = null;
            return this;
        }
    }
}
