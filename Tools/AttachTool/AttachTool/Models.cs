namespace AttachTool
{
    /// <summary>One attached file: it lives on the NAS (<see cref="Url"/>, WebDAV); the card only keeps this reference.</summary>
    public class AttachItem
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "";

        /// <summary>Full (escaped) WebDAV address of the uploaded file.</summary>
        public string Url { get; set; } = "";

        public long Size { get; set; }
        public DateTime AddedUtc { get; set; } = DateTime.UtcNow;
        public string AddedBy { get; set; } = "";
    }

    /// <summary>The card's own data (SaveState / LoadState). The NAS address and login are per user, not stored in the project.</summary>
    public class AttachState
    {
        public List<AttachItem> Items { get; set; } = new();

        /// <summary>Text scale of the tool (1 = original), changed with − / + on the card; see <see cref="FontScaler"/>.</summary>
        public double FontScale { get; set; } = 1;

        public AttachState Normalize()
        {
            Items ??= new();
            Items.RemoveAll(i => i == null || string.IsNullOrWhiteSpace(i.Url));
            foreach (var i in Items) { i.Name ??= ""; i.AddedBy ??= ""; }
            FontScale = FontScaler.Clamp(FontScale);
            return this;
        }
    }
}
