using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Text;
using MailTool.Capture;
using MailTool.Eml;
using MailTool.Ocr;

namespace MailTool
{
    /// <summary>
    /// Mails exchanged with vendors: a searchable list on the left; on the right the mail's details, its screen captures
    /// (scroll capture of the web mail, region capture, pasted images) and its attachments. Files are copied into the
    /// project's files folder next to the *.pmb (see <see cref="MailStore"/>); the card state only keeps names.
    /// </summary>
    public partial class MailView : UserControl
    {
        static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        static readonly Color Ink = Color.FromRgb(0, 0, 0);
        static readonly Color SubInk = Color.FromRgb(0x59, 0x59, 0x59);
        static readonly Color Gray = Color.FromRgb(0x7F, 0x7F, 0x7F);
        static readonly Color GridLine = Color.FromRgb(0xBF, 0xBF, 0xBF);
        static readonly Color Dark = Color.FromRgb(0x40, 0x40, 0x40);
        static readonly Color Yellow = Color.FromRgb(0xFF, 0xC0, 0x00);
        static readonly Color Red = Color.FromRgb(0xC0, 0x00, 0x00);
        static readonly Color Selected = Color.FromRgb(0xF2, 0xF2, 0xF2);
        static SolidColorBrush B(Color c) => new(c);

        readonly MailState data;
        string? projectFile;
        bool readOnly;
        bool loadingFields;
        int busyCount;
        readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };
        string lastOcr = "";   // the last OCR result, line by line with positions (right-click 정보 읽기 → copy)

        MailEntry? Current => data.Selected is { } id ? data.Mails.FirstOrDefault(m => m.Id == id) : null;
        string? FilesRoot => projectFile == null ? null : MailStore.Root(projectFile);

        public MailView(MailState state)
        {
            InitializeComponent();
            data = state.Normalize();
            DropFrame.Fill = dropFill;
            toastTimer.Tick += (_, _) => HideToast();
            SpinnerTurn.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever });
            BuildList();
            ShowDetail(animate: false);
            UpdateAvailability();

            // text scale: rows / captures / buttons created later are scaled one by one from their Loaded event
            AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler((_, e) =>
            {
                if (e.OriginalSource is RichTextBox box) ScaleBody(box);
                else if (e.OriginalSource is DependencyObject d) FontScaler.ApplyOne(d, data.FontScale);
            }), handledEventsToo: true);
            Loaded += (_, _) => FontScaler.Apply(this, data.FontScale);
        }

        public MailState Snapshot() => data;

        /// <summary>One step bigger (+1) / smaller (-1) for all text of the tool.</summary>
        public void ChangeFontSize(int step)
        {
            data.FontScale = FontScaler.Clamp(data.FontScale + step * FontScaler.Step);
            FontScaler.Apply(this, data.FontScale);
            ScaleBodies(this);
        }

        /// <summary>
        /// The mail body is a FlowDocument with its own absolute sizes (CSS), which the tree walk cannot reach, so the whole
        /// RichTextBox is scaled instead; being a LayoutTransform the text re-wraps to the card's width.
        /// </summary>
        void ScaleBody(RichTextBox box) =>
            box.LayoutTransform = Math.Abs(data.FontScale - 1) < 0.001 ? Transform.Identity : new ScaleTransform(data.FontScale, data.FontScale);

        void ScaleBodies(DependencyObject root)
        {
            if (root is RichTextBox box) { ScaleBody(box); return; }
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++) ScaleBodies(VisualTreeHelper.GetChild(root, i));
        }

        /// <summary>From the board (IBoardToolProjectFile): where the project lives and whether we may write.</summary>
        public void SetProjectFile(string? path, bool isReadOnly)
        {
            projectFile = path;
            readOnly = isReadOnly;
            UpdateAvailability();
            ShowDetail(animate: false);   // re-check which files exist under the (new) folder
        }

        // ───────────────────────── availability ─────────────────────────

        void UpdateAvailability()
        {
            string? why = projectFile == null
                ? "프로젝트를 먼저 저장해 주세요. 캡쳐와 첨부파일은 프로젝트 파일 옆 ‘이름.files’ 폴더에 저장돼요."
                : readOnly
                    ? "다른 사람이 이 프로젝트를 편집 중이라 읽기 전용이에요. 보기와 열기만 할 수 있어요."
                    : null;
            Banner.Visibility = why == null ? Visibility.Collapsed : Visibility.Visible;
            BannerText.Text = why ?? "";

            bool hasMail = Current != null;
            bool locked = Current is { Locked: true };
            bool write = why == null && !locked;
            foreach (var b in new[] { ScrollCaptureBtn, RegionCaptureBtn, PasteBtn, AddFileBtn })
                b.IsEnabled = write && hasMail;
            DeleteMailBtn.IsEnabled = write && hasMail;
            // also after pasting copied text, so right-click can copy back what was read
            ReadInfoBtn.IsEnabled = write && (Current is { Captures.Count: > 0 } || lastOcr.Length > 0);
            ApplyLock(Current);
            OpenRootBtn.IsEnabled = FilesRoot != null;
            OpenMailFolderBtn.IsEnabled = FilesRoot != null && Current is { Folder.Length: > 0 };
            foreach (var t in new[] { SubjectBox, CompanyBox, FromBox, ToBox, CcBox, SentBox, ReceivedBox, MemoBox }) t.IsReadOnly = readOnly || locked;
            foreach (var b in new[] { ScrollCaptureBtn, RegionCaptureBtn, PasteBtn, AddFileBtn, DeleteMailBtn, OpenRootBtn, OpenMailFolderBtn, ReadInfoBtn })
                b.Opacity = b.IsEnabled ? 1 : 0.4;
        }

        /// <summary>True when files may be added/removed now; otherwise says why.</summary>
        bool CanWrite()
        {
            if (projectFile == null) { ShowToast("프로젝트를 먼저 저장해 주세요 (Ctrl+S). 파일은 프로젝트 옆 폴더에 저장돼요."); return false; }
            if (readOnly) { ShowToast("읽기 전용으로 열려 있어서 추가하거나 지울 수 없어요."); return false; }
            if (Current is { Locked: true }) { ShowToast(LockedHint); return false; }
            return true;
        }

        // ───────────────────────── 저장 / 수정 (lock) ─────────────────────────

        const string LockedHint = "저장된 메일이에요. 고치려면 오른쪽 위 ‘수정’을 눌러 주세요.";
        static readonly Color LockedField = Color.FromRgb(0xF7, 0xF7, 0xF7);
        readonly Dictionary<TextBox, SolidColorBrush> fieldBrushes = new();

        /// <summary>The 저장/수정 button, the green "저장됨" strip and the grey (locked) field background, eased in or out.</summary>
        void ApplyLock(MailEntry? m)
        {
            bool locked = m is { Locked: true };
            LockBtn.Visibility = m == null ? Visibility.Collapsed : Visibility.Visible;
            LockBtn.IsEnabled = !readOnly;
            LockBtn.Opacity = readOnly ? 0.4 : 1;
            LockGlyph.Text = locked ? "\uE70F" : "\uE74E";   // edit : save
            LockText.Text = locked ? "수정" : "저장";
            LockBtn.ToolTip = locked
                ? "저장된 메일을 다시 고칠 수 있게 해요"
                : "다 고쳤으면 저장해서 잠가요 (잠긴 메일은 ‘수정’을 눌러야 고칠 수 있어요)";
            LockStrip.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            LockInfo.Text = locked ? $"저장됨 · {LockLine(m!)} · 고치려면 ‘수정’을 누르세요" : "";
            foreach (var t in new[] { SubjectBox, CompanyBox, FromBox, ToBox, CcBox, SentBox, ReceivedBox, MemoBox })
            {
                if (!fieldBrushes.TryGetValue(t, out var brush)) { brush = new SolidColorBrush(Colors.White); fieldBrushes[t] = brush; t.Background = brush; }
                brush.BeginAnimation(SolidColorBrush.ColorProperty,
                    new ColorAnimation(locked ? LockedField : Colors.White, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut });
            }
            foreach (var d in new[] { DirReceived, DirSent }) d.Cursor = locked || readOnly ? Cursors.Arrow : Cursors.Hand;
        }

        static string LockLine(MailEntry m) =>
            string.Join(" · ", new[] { m.LockedBy, m.LockedAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "" }.Where(x => x.Length > 0));

        void Lock_Click(object sender, RoutedEventArgs e)
        {
            if (Current is not { } m || readOnly) return;
            CommitFields();
            if (!m.Locked)
            {
                if (m.Subject.Length == 0 &&
                    !ConfirmDialog.Show(this, "메일 저장", "제목이 비어 있어요. 이대로 저장할까요?", "저장", danger: false)) return;
                m.Locked = true;
                m.LockedBy = Environment.UserName;
                m.LockedAt = DateTime.Now;
                Focus();   // leave the field being typed in
                ShowToast("메일을 저장했어요. 이제 ‘수정’을 눌러야 고칠 수 있어요. 보드 프로젝트 저장(Ctrl+S)도 해 주세요.");
            }
            else
            {
                string who = LockLine(m);
                if (!ConfirmDialog.Show(this, "메일 수정",
                        (who.Length > 0 ? $"{who}에 저장한 메일이에요.\n" : "") + "수정할 수 있게 열까요? 다 고친 뒤에는 다시 ‘저장’을 눌러 주세요.",
                        "수정", danger: false)) return;
                m.Locked = false;
                ShowToast("수정할 수 있어요. 다 고친 뒤 ‘저장’을 눌러 주세요.");
            }
            BuildList();
            ShowDetail(animate: false);   // the file rows' 지우기 buttons follow the lock
            UpdateAvailability();
        }

        // ───────────────────────── list ─────────────────────────

        IEnumerable<MailEntry> Filtered()
        {
            var q = SearchBox.Text.Trim();
            var list = data.SortBy switch
            {
                "sent" => data.Mails.OrderByDescending(m => m.SentAt ?? m.Date),
                "company" => data.Mails.OrderBy(m => m.Company.Length == 0).ThenBy(m => m.Company, StringComparer.CurrentCultureIgnoreCase).ThenByDescending(m => m.Date),
                "from" => data.Mails.OrderBy(m => m.From.Length == 0).ThenBy(m => PersonName(m.From), StringComparer.CurrentCultureIgnoreCase).ThenByDescending(m => m.Date),
                _ => data.Mails.OrderByDescending(m => m.ReceivedAt ?? m.Date),
            };
            if (q.Length == 0) return list;
            return list.Where(m =>
                m.Cc.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.Company.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.Subject.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.Memo.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.From.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.To.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                m.Attachments.Any(f => f.Name.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        void BuildList()
        {
            ListPanel.Children.Clear();
            var items = Filtered().ToList();
            foreach (var m in items) ListPanel.Children.Add(MakeListItem(m));
            ListEmpty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ListEmptyText.Text = data.Mails.Count == 0 ? "아직 메일이 없어요" : "검색 결과가 없어요";
            CountText.Text = data.Mails.Count == 0 ? "" : $"· {data.Mails.Count}건";
            SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            SortText.Text = SortLabels.First(s => s.Key == data.SortBy).Label;
        }

        static readonly (string Key, string Label)[] SortLabels =
            { ("received", "받은날짜"), ("sent", "보낸날짜"), ("company", "업체"), ("from", "보낸사람") };

        /// <summary>"\"이동호\" &lt;dhlee@kpint.co.kr&gt;" → "이동호" (for sorting and the list).</summary>
        static string PersonName(string person)
        {
            var s = person.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            int lt = s.IndexOf('<');
            var name = (lt > 0 ? s[..lt] : s).Trim().Trim('"', '\'', ' ');
            return name.Length > 0 ? name : s.Trim().Trim('<', '>');
        }

        void Sort_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu
            {
                Style = (Style)FindResource("DarkMenu"), FontFamily = FontFamily,
                PlacementTarget = SortBtn, Placement = PlacementMode.Bottom,
            };
            foreach (var (key, label) in SortLabels)
            {
                var mi = new MenuItem
                {
                    Header = label + " 순", Style = (Style)FindResource("DarkMenuItem"),
                    FontWeight = data.SortBy == key ? FontWeights.Bold : FontWeights.Normal,
                    Icon = new TextBlock { Text = data.SortBy == key ? "\uE73E" : "", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12 },
                };
                mi.Click += (_, _) => { data.SortBy = key; BuildList(); };
                menu.Items.Add(mi);
            }
            menu.IsOpen = true;
        }

        Border MakeListItem(MailEntry m)
        {
            bool sel = data.Selected == m.Id;
            var bg = B(sel ? Selected : Colors.White);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var bar = new Border { Background = B(Dark), Opacity = sel ? 1 : 0 };
            grid.Children.Add(bar);

            // the date as its own column: day big, weekday + time under it (year only when not this year)
            var when = data.SortBy == "sent" ? m.SentAt ?? m.Date : m.ReceivedAt ?? m.SentAt ?? m.Date;
            var ko = CultureInfo.GetCultureInfo("ko-KR");
            var dateBox = new StackPanel { Width = 52, Margin = new Thickness(10, 9, 0, 9), VerticalAlignment = VerticalAlignment.Top };
            if (when.Year != DateTime.Now.Year)
                dateBox.Children.Add(new TextBlock { Text = when.Year.ToString(CultureInfo.InvariantCulture), FontSize = 10.5, Foreground = B(Gray), HorizontalAlignment = HorizontalAlignment.Center });
            dateBox.Children.Add(new TextBlock
            {
                Text = when.ToString("MM.dd", CultureInfo.InvariantCulture), FontSize = 17, FontWeight = FontWeights.Bold,
                Foreground = B(when.Date == DateTime.Today ? Red : Ink), HorizontalAlignment = HorizontalAlignment.Center,
            });
            dateBox.Children.Add(new TextBlock
            {
                Text = when.ToString("ddd HH:mm", ko), FontSize = 11, Foreground = B(SubInk), HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 0),
            });
            dateBox.ToolTip = (data.SortBy == "sent" ? "보낸날짜 " : "받은날짜 ") + when.ToString("yyyy-MM-dd (ddd) HH:mm", ko);
            Grid.SetColumn(dateBox, 1);
            grid.Children.Add(dateBox);
            var divider = new Border { Width = 1, Background = B(Color.FromRgb(0xE7, 0xE6, 0xE6)), Margin = new Thickness(0, 10, 0, 10), HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetColumn(divider, 1);
            grid.Children.Add(divider);

            var body = new StackPanel { Margin = new Thickness(12, 9, 12, 9) };
            Grid.SetColumn(body, 2);
            var top = new DockPanel();
            var dir = new Border
            {
                Background = B(m.Direction == MailEntry.Sent ? Color.FromRgb(0xD9, 0xD9, 0xD9) : Yellow),
                CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 0, 5, 1), Margin = new Thickness(0, 0, 6, 0),
                Child = new TextBlock { Text = m.Direction, FontSize = 11, FontWeight = FontWeights.Bold },
                VerticalAlignment = VerticalAlignment.Center,
            };
            top.Children.Add(dir);
            top.Children.Add(new TextBlock
            {
                Text = m.Company.Length > 0 ? m.Company : "업체 미지정", FontWeight = FontWeights.Bold, FontSize = 13,
                Foreground = B(m.Company.Length > 0 ? Ink : Gray), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            });
            body.Children.Add(top);
            body.Children.Add(new TextBlock
            {
                Text = m.Title, Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = B(m.Subject.Length > 0 ? Ink : Gray),
            });
            if (PeopleLine(m) is { } people) body.Children.Add(people);
            var counts = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
            void AddCount(string glyph, int n, string tip)
            {
                if (n == 0) return;
                counts.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 11, Foreground = B(SubInk), Margin = new Thickness(0, 1, 4, 0), ToolTip = tip });
                counts.Children.Add(new TextBlock { Text = n.ToString(CultureInfo.InvariantCulture), FontSize = 11.5, Foreground = B(SubInk), Margin = new Thickness(0, 0, 12, 0), ToolTip = tip });
            }
            if (m.Locked)
            {
                var tip = "저장됨" + (LockLine(m) is { Length: > 0 } line ? $" · {line}" : "");
                var green = Color.FromRgb(0x54, 0x82, 0x35);
                counts.Children.Add(new TextBlock { Text = "\uE72E", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 11, Foreground = B(green), Margin = new Thickness(0, 1, 4, 0), ToolTip = tip });
                counts.Children.Add(new TextBlock { Text = "저장됨", FontSize = 11.5, Foreground = B(green), Margin = new Thickness(0, 0, 12, 0), ToolTip = tip });
            }
            AddCount("", m.Captures.Count, "캡쳐");
            AddCount("", m.Attachments.Count, "첨부파일");
            if (counts.Children.Count > 0) body.Children.Add(counts);
            grid.Children.Add(body);

            var item = new Border
            {
                Background = bg, BorderBrush = B(Color.FromRgb(0xE7, 0xE6, 0xE6)), BorderThickness = new Thickness(0, 0, 0, 1),
                Child = grid, Cursor = Cursors.Hand, Tag = m.Id,
            };
            item.MouseEnter += (_, _) => { if (data.Selected != m.Id) bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Color.FromRgb(0xF7, 0xF7, 0xF7), TimeSpan.FromMilliseconds(100))); };
            item.MouseLeave += (_, _) => { if (data.Selected != m.Id) bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Colors.White, TimeSpan.FromMilliseconds(160))); };
            item.MouseLeftButtonDown += (_, e) => { Select(m); e.Handled = true; };
            return item;
        }

        /// <summary>"이동호 → 김혁수 외 2명" (names only; 받는사람 then 참조), the full lists in the tooltip.</summary>
        TextBlock? PeopleLine(MailEntry m)
        {
            var from = ShortNames(m.From);
            var to = ShortNames(m.To).Concat(ShortNames(m.Cc)).Distinct().ToList();
            if (from.Count == 0 && to.Count == 0) return null;
            var t = new TextBlock { Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12 };
            t.Inlines.Add(new System.Windows.Documents.Run(from.Count > 0 ? from[0] : "?") { FontWeight = FontWeights.SemiBold, Foreground = B(SubInk) });
            t.Inlines.Add(new System.Windows.Documents.Run("  →  ") { Foreground = B(Gray) });
            t.Inlines.Add(new System.Windows.Documents.Run(to.Count == 0 ? "?" : to[0]) { Foreground = B(SubInk) });
            if (to.Count > 1) t.Inlines.Add(new System.Windows.Documents.Run($" 외 {to.Count - 1}명") { Foreground = B(Gray) });
            var tip = new List<string>();
            if (m.From.Length > 0) tip.Add("보낸사람  " + m.From);
            if (m.To.Length > 0) tip.Add("받는사람  " + m.To.Replace(", ", "\n               "));
            if (m.Cc.Length > 0) tip.Add("참조        " + m.Cc.Replace(", ", "\n               "));
            t.ToolTip = string.Join("\n", tip);
            return t;
        }

        /// <summary>Display names of a people field ("\"이동호\" &lt;dhlee@…&gt;, &lt;a@b.kr&gt;" → 이동호, a); the part before @ when there is no name.</summary>
        static List<string> ShortNames(string people)
        {
            var names = new List<string>();
            foreach (System.Text.RegularExpressions.Match x in System.Text.RegularExpressions.Regex.Matches(people,
                         @"(?:""(?<n>[^""]*)""\s*)?<(?<a>[^<>]+)>|(?<a>[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+)"))
            {
                string n = x.Groups["n"].Value.Trim(), a = x.Groups["a"].Value.Trim();
                if (n.Length == 0 || n.Contains('@')) n = a.Contains('@') ? a[..a.IndexOf('@')] : a;
                if (n.Length > 0) names.Add(n);
            }
            if (names.Count == 0 && people.Trim().Length > 0) names.Add(people.Trim());
            return names;
        }

        void Select(MailEntry? m)
        {
            if (m?.Id == data.Selected) return;
            CommitFields();
            data.Selected = m?.Id;
            BuildList();
            ShowDetail(animate: true);
            UpdateAvailability();
        }

        void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => BuildList();

        // ───────────────────────── detail ─────────────────────────

        void ShowDetail(bool animate)
        {
            var m = Current;
            DetailEmpty.Visibility = m == null ? Visibility.Visible : Visibility.Collapsed;
            DetailScroll.Visibility = m == null ? Visibility.Collapsed : Visibility.Visible;
            if (m == null) return;

            loadingFields = true;
            SubjectBox.Text = m.Subject;
            CompanyBox.Text = m.Company;
            FromBox.Text = m.From;
            ToBox.Text = m.To;
            CcBox.Text = m.Cc;
            SentBox.Text = DateText(m.SentAt);
            ReceivedBox.Text = DateText(m.ReceivedAt);
            MemoBox.Text = m.Memo;
            loadingFields = false;
            SubjectHint.Visibility = m.Subject.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            ApplyDirection(m);
            TidyImported(m);
            BuildCaptures(m);
            BuildAttachments(m);

            if (animate)
            {
                Detail.Opacity = 0;
                Detail.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
                DetailShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(280)) { EasingFunction = EaseOut });
                DetailScroll.ScrollToTop();
            }
        }

        void ApplyDirection(MailEntry m)
        {
            bool sent = m.Direction == MailEntry.Sent;
            DirReceived.Background = B(sent ? Colors.White : Dark);
            DirReceivedText.Foreground = B(sent ? Dark : Colors.White);
            DirSent.Background = B(sent ? Dark : Colors.White);
            DirSentText.Foreground = B(sent ? Colors.White : Dark);
        }

        void DirReceived_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => SetDirection(MailEntry.Received);
        void DirSent_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => SetDirection(MailEntry.Sent);

        void SetDirection(string d)
        {
            if (Current is not { } m || readOnly || m.Direction == d) return;
            if (m.Locked) { ShowToast(LockedHint); return; }
            m.Direction = d;
            // Learn our own domain: the sender of a mail we sent; for one we received, the first 받는사람/참조 domain that is not
            // the sender's (vendors often put their own colleagues first in 받는사람).
            var senderDomain = MailHeaderParser.DomainOf(m.From);
            var own = d == MailEntry.Sent ? senderDomain
                : MailHeaderParser.DomainsOf(m.To + ", " + m.Cc).FirstOrDefault(x => !x.Equals(senderDomain, StringComparison.OrdinalIgnoreCase)) ?? "";
            if (own.Length > 0) data.OwnDomain = own;
            ApplyDirection(m);
            BuildList();
        }

        void Field_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (loadingFields || Current is not { } m) return;
            if (sender == SubjectBox) { m.Subject = SubjectBox.Text.Trim(); SubjectHint.Visibility = SubjectBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; }
            else if (sender == CompanyBox) m.Company = CompanyBox.Text.Trim();
            else if (sender == FromBox) m.From = FromBox.Text.Trim();
            else if (sender == ToBox) m.To = ToBox.Text.Trim();
            else if (sender == CcBox) m.Cc = CcBox.Text.Trim();
            else if (sender == MemoBox) m.Memo = MemoBox.Text.Replace("\r\n", "\n");
        }

        void Field_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => BuildList();

        static string DateText(DateTime? d) => d?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "";

        /// <summary>보낸날짜 / 받은날짜: empty clears it, otherwise it must read as a date (else the old value comes back).</summary>
        void DateField_LostFocus(object sender, KeyboardFocusChangedEventArgs? e)
        {
            if (Current is not { } m || sender is not TextBox box) return;
            bool sent = box == SentBox;
            var text = box.Text.Trim();
            DateTime? value = sent ? m.SentAt : m.ReceivedAt;
            if (text.Length == 0) value = null;
            else if (ParseDate(text) is { } d) value = d;
            else ShowToast("날짜를 읽을 수 없어요. 예: 2026-09-29 12:30");
            if (sent) m.SentAt = value; else m.ReceivedAt = value;
            m.SyncDate();
            loadingFields = true;
            box.Text = DateText(value);
            loadingFields = false;
            BuildList();
        }

        static DateTime? ParseDate(string s)
        {
            s = s.Trim().Replace('.', '-').Replace('/', '-');
            string[] f = { "yyyy-M-d H:mm", "yyyy-M-d HH:mm", "yyyy-M-d", "M-d H:mm", "M-d HH:mm", "M-d", "yy-M-d H:mm", "yy-M-d" };
            // Formats without a year ("11-20 15:30") take the current year.
            if (DateTime.TryParseExact(s, f, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var d)) return d;
            return DateTime.TryParse(s, CultureInfo.GetCultureInfo("ko-KR"), DateTimeStyles.None, out d) ? d : null;
        }

        /// <summary>Text boxes write through on every change; this just refreshes the list (e.g. before switching mails).</summary>
        void CommitFields()
        {
            if (SentBox.IsKeyboardFocusWithin) DateField_LostFocus(SentBox, null);
            if (ReceivedBox.IsKeyboardFocusWithin) DateField_LostFocus(ReceivedBox, null);
        }

        // ───────────────────────── mails ─────────────────────────

        void NewMail_Click(object sender, RoutedEventArgs e)
        {
            CommitFields();
            var last = data.Mails.OrderByDescending(x => x.Date).FirstOrDefault();
            var m = new MailEntry { Company = last?.Company ?? "", Date = DateTime.Now };
            data.Mails.Add(m);
            SearchBox.Text = "";
            data.Selected = m.Id;
            BuildList();
            ShowDetail(animate: true);
            UpdateAvailability();
            if (ListPanel.Children.OfType<Border>().FirstOrDefault(b => b.Tag is Guid g && g == m.Id) is { } item)
            {
                item.Opacity = 0;
                item.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
                item.BringIntoView();
            }
            Dispatcher.BeginInvoke(new Action(() => { SubjectBox.Focus(); }), DispatcherPriority.Input);
        }

        void DeleteMail_Click(object sender, RoutedEventArgs e)
        {
            if (Current is not { } m || !CanWrite()) return;
            int files = m.Captures.Count + m.Attachments.Count;
            string msg = files > 0
                ? $"‘{m.Title}’ 메일을 목록에서 지우고, 파일 {files}개는 첨부 폴더의 ‘{MailStore.TrashFolder}’ 폴더로 옮겨요.\n필요하면 그 폴더에서 다시 꺼낼 수 있어요."
                : $"‘{m.Title}’ 메일을 목록에서 지울까요?";
            if (!ConfirmDialog.Show(this, "메일 삭제", msg, "삭제")) return;
            if (m.Folder.Length > 0 && FilesRoot is { } root)
            {
                try { MailStore.MoveToTrash(root, MailStore.Full(root, m.Folder)); }
                catch (Exception ex) { ShowToast($"폴더를 옮기지 못했어요: {ex.Message}"); return; }
            }
            var ordered = Filtered().ToList();
            int i = ordered.IndexOf(m);
            data.Mails.Remove(m);
            var next = ordered.Count > 1 ? ordered[i + 1 < ordered.Count ? i + 1 : i - 1] : null;
            data.Selected = next?.Id;
            BuildList();
            ShowDetail(animate: true);
            UpdateAvailability();
            ShowToast($"‘{m.Title}’ 메일을 지웠어요");
        }

        void OpenRoot_Click(object sender, RoutedEventArgs e)
        {
            if (FilesRoot is not { } root) return;
            try { Directory.CreateDirectory(root); MailStore.ShowInExplorer(root); }
            catch (Exception ex) { ShowToast($"폴더를 열지 못했어요: {ex.Message}"); }
        }

        void OpenMailFolder_Click(object sender, RoutedEventArgs e)
        {
            if (FilesRoot is not { } root || Current is not { Folder.Length: > 0 } m) return;
            var dir = MailStore.Full(root, m.Folder);
            if (Directory.Exists(dir)) MailStore.ShowInExplorer(dir);
            else ShowToast("폴더가 없어요. 누군가 옮기거나 지웠을 수 있어요.");
        }

        // ───────────────────────── captures ─────────────────────────

        /// <summary>
        /// The first mail-file import listed the .eml and a 본문.html as attachments: the .eml becomes the source (shown as
        /// the body) and 본문.html goes to the trash folder.
        /// </summary>
        void TidyImported(MailEntry m)
        {
            if (m.Source != null || readOnly || FilesRoot is not { } root || m.Folder.Length == 0) return;
            var page = m.Attachments.FirstOrDefault(a => a.Name.Equals("본문.html", StringComparison.OrdinalIgnoreCase));
            var eml = m.Attachments.FirstOrDefault(a => a.Name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase));
            if (page == null || eml == null) return;
            m.Source = eml;
            m.Attachments.Remove(eml);
            m.Attachments.Remove(page);
            try { MailStore.MoveToTrash(root, Path.Combine(MailStore.Full(root, m.Folder), page.Name)); }
            catch (Exception) { /* the file stays; it is no longer listed */ }
            BuildList();
        }

        void BuildCaptures(MailEntry m)
        {
            CapturePanel.Children.Clear();
            bool body = SourcePath(m) != null;
            if (body) CapturePanel.Children.Add(MakeBodyCard(m));
            foreach (var f in m.Captures) CapturePanel.Children.Add(MakeCaptureCard(m, f));
            CaptureEmpty.Visibility = m.Captures.Count == 0 && !body ? Visibility.Visible : Visibility.Collapsed;
            CaptureCount.Text = (body ? "본문" : "") + (m.Captures.Count > 0 ? (body ? " · " : "") + $"캡쳐 {m.Captures.Count}장" : "");
        }

        string? SourcePath(MailEntry m) =>
            m.Source is { } f && FilesRoot is { } root && m.Folder.Length > 0 ? Path.Combine(MailStore.Full(root, m.Folder), f.Name) : null;

        /// <summary>The body of the mail file, read like a capture: text, tables and pictures, in the card.</summary>
        FrameworkElement MakeBodyCard(MailEntry m)
        {
            string path = SourcePath(m)!;
            bool exists = File.Exists(path);
            var card = new Border
            {
                BorderBrush = B(GridLine), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 0, 10), Background = Brushes.White, ClipToBounds = true,
            };
            var stack = new StackPanel();
            card.Child = stack;

            var head = new DockPanel { Margin = new Thickness(10, 6, 6, 6) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            Button Btn(string glyph, string tip, Action act)
            {
                var b = new Button { Style = (Style)FindResource("IconBtn"), Content = glyph, ToolTip = tip, IsEnabled = exists, Opacity = exists ? 1 : 0.35 };
                b.Click += (_, e) => { act(); e.Handled = true; };
                return b;
            }
            actions.Children.Add(Btn("\uE8A7", "원본 메일 열기 (메일 프로그램)", () => OpenPath(path)));
            actions.Children.Add(Btn("\uE838", "폴더에서 보기", () => MailStore.ShowInExplorer(path)));
            DockPanel.SetDock(actions, Dock.Right);
            head.Children.Add(actions);
            var info = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            info.Inlines.Add(new System.Windows.Documents.Run("메일 본문") { FontWeight = FontWeights.Bold });
            info.Inlines.Add(new System.Windows.Documents.Run($"   원본 메일 파일에서 · {MailStore.SizeText(m.Source!.Size)}") { Foreground = B(Gray), FontSize = 11.5 });
            head.Children.Add(info);
            stack.Children.Add(head);
            if (!exists)
            {
                stack.Children.Add(Missing());
                return card;
            }

            var view = new RichTextBox
            {
                IsReadOnly = true, IsDocumentEnabled = true, BorderThickness = new Thickness(0), Background = Brushes.White,
                Padding = new Thickness(0), IsTabStop = false, Cursor = Cursors.Arrow,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Document = new System.Windows.Documents.FlowDocument(new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run("본문을 불러오는 중…")) { Foreground = B(Gray) })
                { PagePadding = new Thickness(14, 10, 14, 14) },
            };
            var sep = new Border { BorderBrush = B(GridLine), BorderThickness = new Thickness(0, 1, 0, 0), Child = view };
            stack.Children.Add(sep);
            _ = LoadBodyAsync(view, path, m);
            return card;
        }

        /// <summary>Last bodies read (path + write time → body), so switching mails does not re-read a large file each time.</summary>
        readonly List<(string Key, EmlMail Mail)> bodyCache = new();

        async Task LoadBodyAsync(RichTextBox view, string path, MailEntry m)
        {
            try
            {
                string key = path + "|" + File.GetLastWriteTimeUtc(path).Ticks;
                var mail = bodyCache.FirstOrDefault(c => c.Key == key).Mail;
                if (mail == null)
                {
                    mail = await Task.Run(() => EmlReader.Read(path));
                    mail.Attachments.Clear();   // keep only the body and its pictures in memory
                    bodyCache.Insert(0, (key, mail));
                    if (bodyCache.Count > 4) bodyCache.RemoveAt(bodyCache.Count - 1);
                }
                if (Current != m) return;
                view.Document = mail.BodyHtml.Length > 0 ? HtmlFlow.Build(mail.BodyHtml, mail.Pictures) : HtmlFlow.FromText(mail.BodyText);
            }
            catch (Exception ex)
            {
                view.Document = new System.Windows.Documents.FlowDocument(new System.Windows.Documents.Paragraph(
                    new System.Windows.Documents.Run($"본문을 표시하지 못했어요: {ex.Message}")) { Foreground = B(Red) });
            }
        }

        const double PreviewMaxHeight = 520;

        FrameworkElement MakeCaptureCard(MailEntry m, MailFile f)
        {
            string? path = FilesRoot is { } root && m.Folder.Length > 0 ? Path.Combine(MailStore.Full(root, m.Folder), f.Name) : null;
            bool exists = path != null && File.Exists(path);

            var card = new Border
            {
                BorderBrush = B(GridLine), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 0, 10), Background = Brushes.White, ClipToBounds = true,
            };
            var stack = new StackPanel();
            card.Child = stack;

            // caption: name · size · pixels · who/when, actions on the right
            var head = new DockPanel { Margin = new Thickness(10, 6, 6, 6) };
            var actions = ActionButtons(path, exists, () => RemoveFile(m, f, capture: true));
            DockPanel.SetDock(actions, Dock.Right);
            head.Children.Add(actions);
            var info = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            info.Inlines.Add(new System.Windows.Documents.Run(f.Name) { FontWeight = FontWeights.Bold });
            string px = f.Width > 0 ? $" · {f.Width}×{f.Height}" : "";
            info.Inlines.Add(new System.Windows.Documents.Run($"   {MailStore.SizeText(f.Size)}{px} · {f.AddedUtc.ToLocalTime():MM/dd HH:mm} {f.AddedBy}") { Foreground = B(Gray), FontSize = 11.5 });
            head.Children.Add(info);
            stack.Children.Add(head);

            if (!exists)
            {
                stack.Children.Add(Missing());
                return card;
            }

            // preview: the top of the image at the card's width; tall scroll captures fade out with a "전체 보기" hint
            var image = new Image { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left, Cursor = Cursors.Hand };
            var frame = new Grid { MaxHeight = PreviewMaxHeight, ClipToBounds = true, Background = B(Color.FromRgb(0xF7, 0xF7, 0xF7)) };
            frame.Children.Add(image);
            bool tall = f.Width > 0 && f.Height > f.Width * 1.2;
            if (tall)
            {
                var fade = new Border
                {
                    Height = 90, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false,
                    Background = new LinearGradientBrush(Color.FromArgb(0, 255, 255, 255), Colors.White, 90),
                };
                var more = new Border
                {
                    Background = B(Dark), CornerRadius = new CornerRadius(5), Padding = new Thickness(12, 5, 12, 5),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 12),
                    Child = new TextBlock { Text = $"긴 캡쳐 · 전체 보기 ({f.Height:N0}px)", Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontSize = 12 },
                    IsHitTestVisible = false,
                };
                frame.Children.Add(fade);
                frame.Children.Add(more);
            }
            frame.MouseLeftButtonUp += (_, _) => OpenPath(path!);
            frame.ToolTip = "클릭하면 원본 크기로 열어요";
            stack.Children.Add(frame);
            _ = LoadPreviewAsync(image, path!, f);
            return card;
        }

        /// <summary>Decodes only what the preview shows (the top part, ~900 px wide) off the UI thread; NAS files never stay locked.</summary>
        static async Task LoadPreviewAsync(Image target, string path, MailFile f)
        {
            var bmp = await Task.Run(() =>
            {
                try
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                    bi.UriSource = new Uri(path);
                    if (f.Width > 0 && f.Height > 0)
                    {
                        int h = Math.Min(f.Height, (int)(f.Width * 1.2));
                        if (h < f.Height) bi.SourceRect = new Int32Rect(0, 0, f.Width, h);
                        if (f.Width > 900) bi.DecodePixelWidth = 900;
                    }
                    else bi.DecodePixelWidth = 900;
                    bi.EndInit();
                    bi.Freeze();
                    return (BitmapSource?)bi;
                }
                catch (Exception) { return null; }
            });
            if (bmp == null) return;
            target.Source = bmp;
            target.Opacity = 0;
            target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        }

        async void RegionCapture_Click(object sender, RoutedEventArgs e)
        {
            if (Current is not { } m || !CanWrite()) return;
            RegionPicker.Picked? picked = null;
            await WithBoardHidden(() => { picked = RegionPicker.Pick("캡쳐할 영역을 드래그하세요 · Esc 취소"); return Task.CompletedTask; });
            if (picked == null) return;
            await SaveCaptureAsync(m, picked.Crop().ToBitmap());
        }

        void ScrollCapture_Click(object sender, RoutedEventArgs e)
        {
            if (Current == null || !CanWrite()) return;
            var menu = new ContextMenu
            {
                Style = (Style)FindResource("DarkMenu"), FontFamily = FontFamily,
                PlacementTarget = ScrollCaptureBtn, Placement = PlacementMode.Bottom,
            };
            menu.Items.Add(MenuEntry("자동 스크롤", "영역을 고르면 알아서 끝까지 내려가며 캡쳐", "", () => _ = ScrollCaptureAsync(auto: true)));
            menu.Items.Add(MenuEntry("직접 스크롤", "내가 천천히 내리면 멈출 때마다 이어 붙임 (자동이 안 될 때)", "", () => _ = ScrollCaptureAsync(auto: false)));
            menu.IsOpen = true;
        }

        MenuItem MenuEntry(string title, string sub, string glyph, Action act)
        {
            var header = new StackPanel();
            header.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Bold });
            header.Children.Add(new TextBlock { Text = sub, FontSize = 11.5, Foreground = B(Gray), Margin = new Thickness(0, 2, 0, 0) });
            var mi = new MenuItem
            {
                Header = header, Style = (Style)FindResource("DarkMenuItem"),
                Icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13, Foreground = B(SubInk) },
            };
            mi.Click += (_, _) => act();
            return mi;
        }

        async Task ScrollCaptureAsync(bool auto)
        {
            if (Current is not { } m || !CanWrite()) return;
            PixelFrame? result = null;
            await WithBoardHidden(async () =>
            {
                var picked = RegionPicker.Pick(auto
                    ? "메일 본문 영역을 드래그하세요 (스크롤되는 부분) · 자동으로 끝까지 내려가며 캡쳐해요 · Esc 취소"
                    : "메일 본문 영역을 드래그하세요 · 그다음 직접 천천히 스크롤하면 이어 붙여요 · Esc 취소");
                if (picked == null) return;
                result = await ScrollCapture.RunAsync(picked.Rect, auto);
            });
            if (result == null) return;
            await SaveCaptureAsync(m, result.ToBitmap());
        }

        /// <summary>Minimizes the board while capturing (so it doesn't cover the browser), then brings it back.</summary>
        async Task WithBoardHidden(Func<Task> work)
        {
            var host = Window.GetWindow(this);
            var before = host?.WindowState ?? WindowState.Normal;
            try
            {
                if (host != null)
                {
                    host.WindowState = WindowState.Minimized;
                    await Task.Delay(350);   // let the minimize animation finish before freezing the screen
                }
                await work();
            }
            catch (Exception ex)
            {
                ShowToast($"캡쳐하지 못했어요: {ex.Message}");
            }
            finally
            {
                if (host != null)
                {
                    host.WindowState = before;
                    host.Activate();
                }
            }
        }

        async Task SaveCaptureAsync(MailEntry m, BitmapSource image)
        {
            if (FilesRoot is not { } root) return;
            // The first capture of a new mail fills in its details (subject, 업체, 날짜, 받음/보냄, 보낸·받는 사람).
            bool autoFill = m.Captures.Count == 0 && m.Subject.Length == 0;
            SetBusy(true, "캡쳐를 저장하는 중…");
            try
            {
                var dir = MailStore.EnsureFolder(root, m);
                var file = await Task.Run(() => MailStore.SavePng(image, dir, "캡쳐"));
                m.Captures.Add(file);
                AfterFilesChanged(m);
                ShowToast($"캡쳐를 저장했어요 · {file.Width}×{file.Height}");
            }
            catch (Exception ex) { ShowToast($"캡쳐를 저장하지 못했어요: {ex.Message}"); autoFill = false; }
            finally { SetBusy(false); }
            if (autoFill) await AutoFillAsync(m, image, explicitRequest: false);
        }

        // ───────────────────────── reading the capture (OCR) ─────────────────────────

        async void ReadInfo_Click(object sender, RoutedEventArgs e)
        {
            if (Current is not { } m || !CanWrite() || FilesRoot is not { } root) return;
            if (m.Captures.Count == 0) { ShowToast("캡쳐가 없어서 읽을 이미지가 없어요. (오른쪽 클릭: 마지막으로 읽은 내용 복사)"); return; }
            var f = m.Captures[0];
            var path = Path.Combine(MailStore.Full(root, m.Folder), f.Name);
            if (!File.Exists(path)) { ShowToast("첫 캡쳐 파일이 없어요."); return; }
            BitmapSource? image = await Task.Run(() =>
            {
                try
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                    bi.UriSource = new Uri(path);
                    if (f.Width > 0 && f.Height > 1400) bi.SourceRect = new Int32Rect(0, 0, f.Width, 1400);   // the header is at the top
                    bi.EndInit();
                    bi.Freeze();
                    return (BitmapSource?)bi;
                }
                catch (Exception) { return null; }
            });
            if (image == null) { ShowToast("캡쳐 이미지를 열지 못했어요."); return; }
            await AutoFillAsync(m, image, explicitRequest: true);
        }

        /// <summary>Right-click 정보 읽기: copies what OCR read last (to see why a field came out wrong).</summary>
        void ReadInfo_RightClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (lastOcr.Length == 0) { ShowToast("아직 글자 인식을 하지 않았어요. 먼저 정보 읽기를 눌러 주세요."); return; }
            try { Clipboard.SetText(lastOcr); ShowToast("마지막 글자 인식 결과를 복사했어요. 메모장 등에 붙여넣어 확인할 수 있어요."); }
            catch (Exception) { ShowToast("클립보드를 사용할 수 없어요. 잠시 후 다시 시도해 주세요."); }
        }

        /// <summary>
        /// Reads the mail header from <paramref name="image"/> with Windows OCR and fills the fields. Automatically (first
        /// capture of a new mail) it replaces only guesses (the 업체 copied from the previous mail, today's date); when the
        /// user asks (정보 읽기) it replaces whatever it found. The memo gets the sender/recipient lines when it is empty.
        /// </summary>
        async Task AutoFillAsync(MailEntry m, BitmapSource? image, bool explicitRequest, List<OcrLine>? textLines = null)
        {
            string src = textLines != null ? "복사한 메일 내용에서" : "캡쳐에서";
            SetBusy(true, textLines != null ? "복사한 메일 내용을 읽는 중…" : "캡쳐에서 메일 정보를 읽는 중… (Windows 글자 인식)");
            try
            {
                var (lines, lang) = textLines != null ? (textLines, "") : await WindowsOcr.RecognizeTopAsync(image!);
                lastOcr = string.Join("\n", lines.Select(l => $"[x{l.X:0} y{l.Y:0} w{l.W:0} h{l.H:0}] {l.Text}"));
                UpdateAvailability();
                // addresses as saved in the other mails: fixes OCR letter mistakes and carries name corrections over
                var known = data.Mails.Where(x => x != m).SelectMany(x => new[] { x.From, x.To, x.Cc });
                var g = MailHeaderParser.Parse(lines, data.OwnDomain, known);
                if (!g.Any)
                {
                    string note = lang.Length > 0 && !lang.StartsWith("ko", StringComparison.OrdinalIgnoreCase) ? $" (인식 언어: {lang})" : "";
                    ShowToast(textLines != null
                        ? "복사한 내용에서 제목·보낸 사람·날짜를 찾지 못했어요. 메일의 제목부터 참조까지 선택해서 복사해 주세요."
                        : $"캡쳐에서 제목·보낸 사람·날짜를 찾지 못했어요{note}. 메일 머리 부분이 보이게 캡쳐했는지 확인해 주세요.");
                    return;
                }
                var filled = new List<string>();
                if (g.Subject.Length > 0 && (explicitRequest || m.Subject.Length == 0)) { m.Subject = g.Subject; filled.Add("제목"); }
                if (g.Company.Length > 0) { m.Company = g.Company; filled.Add("업체"); }
                void Set(string value, string current, Action<string> apply, string name)
                {
                    if (value.Length == 0 || value == current || (!explicitRequest && current.Length > 0)) return;
                    apply(value);
                    filled.Add(name);
                }
                Set(g.From, m.From, v => m.From = v, "보낸사람");
                Set(g.To, m.To, v => m.To = v, "받는사람");
                Set(g.Cc, m.Cc, v => m.Cc = v, "참조");
                if (g.SentAt is { } sentAt && (explicitRequest || m.SentAt == null)) { m.SentAt = sentAt; filled.Add("보낸날짜"); }
                if (g.ReceivedAt is { } receivedAt && (explicitRequest || m.ReceivedAt == null)) { m.ReceivedAt = receivedAt; filled.Add("받은날짜"); }
                m.SyncDate();
                if (g.Direction is { } dir) { m.Direction = dir; filled.Add(dir); }
                if (g.DetectedOwnDomain.Length > 0 && data.OwnDomain.Length == 0) data.OwnDomain = g.DetectedOwnDomain;
                var header = string.Join("\n", new[]
                    {
                        ("원본 보낸 사람", g.OriginalFrom), ("메일 첨부", string.Join(", ", g.Attachments)),
                    }
                    .Where(p => p.Item2.Length > 0).Select(p => $"{p.Item1}: {p.Item2}"));
                if (header.Length > 0 && !m.Memo.Contains(header))
                {
                    m.Memo = m.Memo.Length == 0 ? header : header + "\n" + m.Memo;
                    filled.Add("메모");
                }

                if (Current == m)
                {
                    ShowDetail(animate: false);
                    Flash(filled);
                }
                BuildList();
                string hint = data.OwnDomain.Length == 0 && g.SenderDomain.Length > 0
                    ? " 받음/보냄을 한 번 골라 주면 다음부터 자동으로 구분해요." : "";
                ShowToast(filled.Count == 0
                    ? "읽은 내용이 지금 입력과 같아요."
                    : $"{src} {string.Join("·", filled)}을(를) 채웠어요. 맞는지 확인해 주세요.{hint}");
            }
            catch (WindowsOcr.OcrUnavailableException ex) { ShowToast(ex.Message); }
            catch (Exception ex) { ShowToast($"글자 인식에 실패했어요: {ex.Message}"); }
            finally { SetBusy(false); }
        }

        /// <summary>Filled-in fields glow yellow for a moment, so it is clear what to check.</summary>
        void Flash(IEnumerable<string> fields)
        {
            foreach (var name in fields)
            {
                Control? target = name switch
                {
                    "제목" => SubjectBox, "업체" => CompanyBox, "메모" => MemoBox,
                    "보낸사람" => FromBox, "받는사람" => ToBox, "참조" => CcBox, "보낸날짜" => SentBox, "받은날짜" => ReceivedBox,
                    _ => null,
                };
                if (target == null) continue;
                var brush = new SolidColorBrush(Color.FromRgb(0xFF, 0xF2, 0xCC));
                target.Background = brush;
                brush.BeginAnimation(SolidColorBrush.ColorProperty,
                    new ColorAnimation(Colors.White, TimeSpan.FromMilliseconds(1800)) { BeginTime = TimeSpan.FromMilliseconds(600), EasingFunction = EaseOut });
            }
        }

        // ───────────────────────── attachments ─────────────────────────

        void BuildAttachments(MailEntry m)
        {
            AttachPanel.Children.Clear();
            foreach (var f in m.Attachments) AttachPanel.Children.Add(MakeAttachmentRow(m, f));
            DropHint.Margin = m.Attachments.Count == 0 ? new Thickness(0, 14, 0, 14) : new Thickness(0, 8, 0, 4);
            long total = m.Attachments.Sum(f => f.Size);
            AttachCount.Text = m.Attachments.Count == 0 ? "" : $"{m.Attachments.Count}개 · {MailStore.SizeText(total)}";
        }

        FrameworkElement MakeAttachmentRow(MailEntry m, MailFile f)
        {
            string? path = FilesRoot is { } root && m.Folder.Length > 0 ? Path.Combine(MailStore.Full(root, m.Folder), f.Name) : null;
            bool exists = path != null && File.Exists(path);
            var bg = B(Colors.White);
            var row = new Border { Background = bg, CornerRadius = new CornerRadius(5), Padding = new Thickness(8, 6, 6, 6), Margin = new Thickness(0, 0, 0, 2) };
            var dock = new DockPanel();
            row.Child = dock;

            var (label, color, dark) = Badge(f.Name);
            var badge = new Border
            {
                Width = 38, Height = 30, CornerRadius = new CornerRadius(4), Background = B(color), Margin = new Thickness(0, 0, 10, 0),
                Child = new TextBlock
                {
                    Text = label, FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = dark ? Brushes.Black : Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            DockPanel.SetDock(badge, Dock.Left);
            dock.Children.Add(badge);

            var actions = ActionButtons(path, exists, () => RemoveFile(m, f, capture: false));
            actions.Opacity = 0.35;
            DockPanel.SetDock(actions, Dock.Right);
            dock.Children.Add(actions);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = f.Name, FontWeight = FontWeights.Bold, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = B(exists ? Ink : Gray) });
            var sub = new TextBlock { FontSize = 11.5, Foreground = B(Gray), Margin = new Thickness(0, 1, 0, 0) };
            sub.Text = $"{MailStore.SizeText(f.Size)} · {f.AddedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {f.AddedBy}";
            text.Children.Add(sub);
            if (!exists)
                text.Children.Add(new TextBlock { Text = "파일 없음 · 폴더에서 옮겨졌거나 지워졌어요", FontSize = 11.5, Foreground = B(Red), FontWeight = FontWeights.Bold });
            dock.Children.Add(text);

            row.MouseEnter += (_, _) =>
            {
                bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Selected, TimeSpan.FromMilliseconds(100)));
                actions.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
            };
            row.MouseLeave += (_, _) =>
            {
                bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Colors.White, TimeSpan.FromMilliseconds(160)));
                actions.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, TimeSpan.FromMilliseconds(160)));
            };
            row.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2 && exists) OpenPath(path!); };
            row.ToolTip = exists ? "더블클릭해서 열기" : null;
            return row;
        }

        /// <summary>File-type badge in the Office theme colours of the team's Excel.</summary>
        static (string Label, Color Color, bool DarkText) Badge(string name)
        {
            var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
            var label = ext.Length == 0 ? "FILE" : ext.Length > 4 ? ext[..4].ToUpperInvariant() : ext.ToUpperInvariant();
            return ext switch
            {
                "png" or "jpg" or "jpeg" or "bmp" or "gif" or "tif" or "tiff" or "webp" or "heic" => (label, Color.FromRgb(0x70, 0xAD, 0x47), false),
                "pdf" => (label, Color.FromRgb(0xC0, 0x00, 0x00), false),
                "xls" or "xlsx" or "xlsm" or "csv" => (label, Color.FromRgb(0x54, 0x82, 0x35), false),
                "doc" or "docx" or "hwp" or "hwpx" or "txt" => (label, Color.FromRgb(0x44, 0x72, 0xC4), false),
                "ppt" or "pptx" => (label, Color.FromRgb(0xED, 0x7D, 0x31), false),
                "zip" or "7z" or "rar" or "tar" or "gz" => (label, Color.FromRgb(0x7F, 0x60, 0x00), false),
                "eml" or "msg" => (label, Color.FromRgb(0xFF, 0xC0, 0x00), true),
                "exe" or "msi" or "dll" or "bat" or "ps1" => (label, Color.FromRgb(0x40, 0x40, 0x40), false),
                _ => (label, Color.FromRgb(0x7F, 0x7F, 0x7F), false),
            };
        }

        StackPanel ActionButtons(string? path, bool exists, Action remove)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            Button Btn(string glyph, string tip, Action act, bool enabled, Color? fg = null)
            {
                var b = new Button { Style = (Style)FindResource("IconBtn"), Content = glyph, ToolTip = tip, IsEnabled = enabled, Opacity = enabled ? 1 : 0.35 };
                if (fg is { } c) b.Foreground = B(c);
                b.Click += (_, e) => { act(); e.Handled = true; };
                return b;
            }
            panel.Children.Add(Btn("", "열기", () => OpenPath(path!), exists));
            panel.Children.Add(Btn("", "폴더에서 보기", () => MailStore.ShowInExplorer(path!), exists));
            panel.Children.Add(Btn("", $"지우기 (‘{MailStore.TrashFolder}’ 폴더로 옮겨요)", remove, projectFile != null && !readOnly && Current is not { Locked: true }, Red));
            return panel;
        }

        Border Missing() => new()
        {
            Background = B(Color.FromRgb(0xFF, 0xF2, 0xCC)), Padding = new Thickness(12, 10, 12, 10),
            Child = new TextBlock { Text = "파일이 없어요. 첨부 폴더에서 옮겨졌거나 지워졌을 수 있어요.", Foreground = B(Red), FontWeight = FontWeights.Bold },
        };

        void OpenPath(string path)
        {
            try { MailStore.Open(path); }
            catch (Exception ex) { ShowToast($"열지 못했어요: {ex.Message}"); }
        }

        void RemoveFile(MailEntry m, MailFile f, bool capture)
        {
            if (!CanWrite() || FilesRoot is not { } root) return;
            if (!ConfirmDialog.Show(this, capture ? "캡쳐 지우기" : "첨부파일 지우기",
                    $"‘{f.Name}’을(를) 목록에서 지우고 ‘{MailStore.TrashFolder}’ 폴더로 옮겨요.", "지우기")) return;
            try
            {
                var path = Path.Combine(MailStore.Full(root, m.Folder), f.Name);
                MailStore.MoveToTrash(root, path);
            }
            catch (Exception ex) { ShowToast($"파일을 옮기지 못했어요: {ex.Message}"); return; }
            (capture ? m.Captures : m.Attachments).Remove(f);
            AfterFilesChanged(m);
        }

        // ───────────────────────── 메일 파일 (.eml) ─────────────────────────

        static bool IsMailFile(string path) => path.EndsWith(".eml", StringComparison.OrdinalIgnoreCase) && File.Exists(path);

        /// <summary>
        /// Mail files among <paramref name="paths"/> are imported (one .eml = one mail); the other files go on as attachments of
        /// the last imported mail. False when there is no mail file (the caller handles the paths as before).
        /// </summary>
        bool TakeMailFiles(IReadOnlyList<string> paths, out List<string> others)
        {
            var mails = paths.Where(IsMailFile).ToList();
            others = paths.Where(p => !IsMailFile(p)).ToList();
            if (mails.Count == 0) return false;
            if (projectFile == null) { ShowToast("프로젝트를 먼저 저장해 주세요 (Ctrl+S). 파일은 프로젝트 옆 폴더에 저장돼요."); return true; }
            if (readOnly) { ShowToast("읽기 전용으로 열려 있어서 추가할 수 없어요."); return true; }
            _ = ImportMailFilesAsync(mails, others);
            return true;
        }

        async Task ImportMailFilesAsync(List<string> mails, List<string> others)
        {
            MailEntry? last = null;
            foreach (var path in mails) last = await ImportMailFileAsync(path) ?? last;
            if (others.Count > 0 && last != null && !last.Locked) await AddFilesAsync(last, others, asCaptures: false);
        }

        static bool IsBlank(MailEntry m) =>
            m.Subject.Length == 0 && m.From.Length == 0 && m.To.Length == 0 && m.Captures.Count == 0 && m.Attachments.Count == 0;

        /// <summary>
        /// Reads a saved mail file ("파일로 저장" of the web mail): fields exactly as written (no OCR), the attachments unpacked,
        /// and the .eml itself plus its body (본문.html, opens in the browser) kept with the mail.
        /// </summary>
        async Task<MailEntry?> ImportMailFileAsync(string path)
        {
            if (FilesRoot == null) return null;
            EmlMail mail;
            SetBusy(true, $"메일 파일 읽는 중 · {Path.GetFileName(path)}");
            try { mail = await Task.Run(() => EmlReader.Read(path)); }
            catch (Exception ex) { ShowToast($"메일 파일을 읽지 못했어요: {ex.Message}"); return null; }
            finally { SetBusy(false); }
            if (mail.Subject.Length == 0 && mail.From.Length == 0)
            {
                ShowToast($"‘{Path.GetFileName(path)}’에서 메일 정보를 찾지 못했어요. 메일 파일(.eml)이 맞는지 확인해 주세요.");
                return null;
            }

            // the selected mail while it is still blank, otherwise a new one
            CommitFields();
            MailEntry m;
            if (Current is { Locked: false } c && IsBlank(c)) m = c;
            else
            {
                m = new MailEntry { Date = DateTime.Now };
                data.Mails.Add(m);
                SearchBox.Text = "";
                data.Selected = m.Id;
            }
            var g = MailHeaderParser.FromMail(mail.Subject, mail.From, mail.To, mail.Cc, mail.SentAt, mail.ReceivedAt, mail.BodyText, data.OwnDomain);
            m.Subject = mail.Subject;
            m.From = mail.From;
            m.To = mail.To;
            m.Cc = mail.Cc;
            m.SentAt = mail.SentAt;
            m.ReceivedAt = mail.ReceivedAt ?? mail.SentAt;
            m.SyncDate();
            if (g.Company.Length > 0) m.Company = g.Company;
            if (g.Direction is { } dir) m.Direction = dir;
            if (g.OriginalFrom.Length > 0 && !m.Memo.Contains(g.OriginalFrom))
                m.Memo = $"원본 보낸 사람: {g.OriginalFrom}" + (m.Memo.Length > 0 ? "\n" + m.Memo : "");
            BuildList();
            ShowDetail(animate: true);
            UpdateAvailability();

            // the mail file itself: kept in the mail's folder as the original, shown as the body — not an attachment
            try
            {
                string folder = MailStore.EnsureFolder(FilesRoot, m);
                var source = await Task.Run(() => MailStore.CopyInAsync(path, folder));
                if (m.Source is { } old && old.Sha256 == source.Sha256 && old.Name != source.Name)
                    try { File.Delete(Path.Combine(folder, source.Name)); } catch (Exception) { /* keep both */ }
                else m.Source = source;
            }
            catch (Exception ex) { ShowToast($"메일 파일을 저장하지 못했어요: {ex.Message}"); }

            // the attachments: through the normal copy (hash, duplicates, folder)
            if (mail.Attachments.Count > 0)
            {
                var temp = Path.Combine(Path.GetTempPath(), "MailTool_" + Guid.NewGuid().ToString("N"));
                try
                {
                    Directory.CreateDirectory(temp);
                    var files = new List<string>();
                    foreach (var a in mail.Attachments)
                    {
                        var f = Path.Combine(temp, MailStore.UniqueName(temp, a.Name));
                        await File.WriteAllBytesAsync(f, a.Data);
                        files.Add(f);
                    }
                    await AddFilesAsync(m, files, asCaptures: false);
                }
                catch (Exception ex) { ShowToast($"첨부를 저장하지 못했어요: {ex.Message}"); }
                finally { try { Directory.Delete(temp, recursive: true); } catch (Exception) { /* temp: leave it */ } }
            }

            if (Current == m)
            {
                ShowDetail(animate: false);
                Flash(new[] { "제목", "업체", "보낸사람", "받는사람", "참조", "보낸날짜", "받은날짜" });
            }
            BuildList();
            ShowToast($"메일 파일에서 제목·보낸사람·받는사람·참조·날짜와 본문을 넣고, 첨부 {mail.Attachments.Count}개를 저장했어요." +
                      (data.OwnDomain.Length == 0 ? " 받음/보냄을 한 번 골라 주면 다음부터 자동으로 구분해요." : ""));
            return m;
        }

        void AddFiles_Click(object sender, RoutedEventArgs e)
        {
            if (Current is not { } m || !CanWrite()) return;
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = "첨부파일 추가 (메일 파일 .eml을 고르면 메일 정보와 첨부를 한 번에 넣어요)", Multiselect = true };
            var owner = Window.GetWindow(this);
            if ((owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog()) != true) return;
            if (TakeMailFiles(dlg.FileNames, out _)) return;
            _ = AddFilesAsync(m, dlg.FileNames, asCaptures: false);
        }

        /// <summary>Copies files into the mail's folder one by one (progress on top), skipping exact duplicates.</summary>
        async Task AddFilesAsync(MailEntry m, IReadOnlyList<string> sources, bool asCaptures)
        {
            if (FilesRoot is not { } root) return;
            var folders = sources.Where(Directory.Exists).ToList();
            var files = sources.Where(File.Exists).ToList();
            if (files.Count == 0)
            {
                if (folders.Count > 0) ShowToast("폴더는 넣을 수 없어요. 압축(zip)해서 넣어 주세요.");
                return;
            }
            int added = 0, skipped = 0;
            var failed = new List<string>();
            string dir;
            try { dir = MailStore.EnsureFolder(root, m); }
            catch (Exception ex) { ShowToast($"폴더를 만들지 못했어요: {ex.Message}"); return; }

            SetBusy(true, "");
            try
            {
                for (int i = 0; i < files.Count; i++)
                {
                    var src = files[i];
                    try
                    {
                        BusyText.Text = $"복사 중 {i + 1}/{files.Count} · {Path.GetFileName(src)} ({MailStore.SizeText(new FileInfo(src).Length)})";
                        var file = await Task.Run(() => MailStore.CopyInAsync(src, dir));
                        var list = asCaptures ? m.Captures : m.Attachments;
                        if (list.Any(x => x.Sha256 == file.Sha256))
                        {   // the same content is already there
                            try { File.Delete(Path.Combine(dir, file.Name)); } catch { /* leave it */ }
                            skipped++;
                            continue;
                        }
                        list.Add(file);
                        added++;
                        if (Current == m) AfterFilesChanged(m);
                    }
                    catch (Exception ex) { failed.Add($"{Path.GetFileName(src)} ({ex.Message})"); }
                }
            }
            finally { SetBusy(false); }

            AfterFilesChanged(m);
            var parts = new List<string>();
            if (added > 0) parts.Add($"{added}개를 넣었어요");
            if (skipped > 0) parts.Add($"같은 파일 {skipped}개는 이미 있어서 건너뛰었어요");
            if (folders.Count > 0) parts.Add($"폴더 {folders.Count}개는 제외했어요 (zip으로 넣어 주세요)");
            if (failed.Count > 0) parts.Add($"실패: {string.Join(", ", failed.Take(2))}");
            ShowToast(string.Join(" · ", parts));
        }

        void AfterFilesChanged(MailEntry m)
        {
            if (Current == m)
            {
                BuildCaptures(m);
                BuildAttachments(m);
            }
            BuildList();
            UpdateAvailability();
        }

        // ───────────────────────── paste / drop ─────────────────────────

        void Paste_Click(object sender, RoutedEventArgs e) => PasteFromClipboard();

        void PasteFromClipboard()
        {
            if (Current is not { } m || !CanWrite()) return;
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    var list = Clipboard.GetFileDropList().Cast<string>().ToList();
                    if (TakeMailFiles(list, out _)) return;
                    _ = AddFilesAsync(m, list, asCaptures: false);
                    return;
                }
                if (ClipboardImage() is { } img)
                {
                    _ = SaveCaptureAsync(m, img);
                    return;
                }
                // the mail header selected in the browser and copied (Ctrl+C): exact text, no OCR guessing
                if (Clipboard.ContainsText() && Clipboard.GetText() is { } text && MailHeaderParser.LooksLikeHeader(text))
                {
                    _ = AutoFillAsync(m, null, explicitRequest: true, MailHeaderParser.FromText(text));
                    return;
                }
            }
            catch (Exception ex) { ShowToast($"붙여넣지 못했어요: {ex.Message}"); return; }
            ShowToast("붙여넣을 이미지·파일·메일 내용이 클립보드에 없어요. 캡쳐(Win+Shift+S)하거나, 웹메일에서 제목~참조를 선택해 복사(Ctrl+C)한 뒤 다시 해 보세요.");
        }

        /// <summary>The clipboard image; prefers the "PNG" format (browsers, Snipping Tool) whose colours survive intact.</summary>
        static BitmapSource? ClipboardImage()
        {
            var data = Clipboard.GetDataObject();
            if (data?.GetDataPresent("PNG") == true && data.GetData("PNG") is MemoryStream png)
            {
                var frame = BitmapFrame.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                frame.Freeze();
                return frame;
            }
            if (!Clipboard.ContainsImage()) return null;
            var img = Clipboard.GetImage();
            if (img == null) return null;
            var opaque = new FormatConvertedBitmap(img, PixelFormats.Bgr32, null, 0);   // the DIB's alpha is often 0
            opaque.Freeze();
            return opaque;
        }

        bool dropToCaptures;

        void View_DragOver(object sender, DragEventArgs e)
        {
            bool files = e.Data.GetDataPresent(DataFormats.FileDrop) && projectFile != null && !readOnly
                         && (Current != null || DroppedPaths(e).Any(IsMailFile));
            e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            dropToCaptures = files && (IsOver(e, CapturePanel) || IsOver(e, CaptureEmpty));
            HighlightDrop(files && !dropToCaptures);
        }

        void View_DragLeave(object sender, DragEventArgs e) => HighlightDrop(false);

        void View_Drop(object sender, DragEventArgs e)
        {
            HighlightDrop(false);
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            if (TakeMailFiles(DroppedPaths(e), out _)) { e.Handled = true; return; }
            if (Current is not { } m || !CanWrite()) return;
            var paths = DroppedPaths(e);
            bool toCaptures = dropToCaptures && paths.All(MailStore.IsImage);
            _ = AddFilesAsync(m, paths, asCaptures: toCaptures);
            e.Handled = true;
        }

        static List<string> DroppedPaths(DragEventArgs e) =>
            e.Data.GetData(DataFormats.FileDrop) is string[] p ? p.ToList() : new List<string>();

        static bool IsOver(DragEventArgs e, FrameworkElement el)
        {
            if (!el.IsVisible) return false;
            var p = e.GetPosition(el);
            return p.X >= 0 && p.Y >= 0 && p.X <= el.ActualWidth && p.Y <= el.ActualHeight;
        }

        bool dropLit;
        readonly SolidColorBrush dropFill = new(Color.FromArgb(0, 0xFF, 0xC0, 0x00));

        void HighlightDrop(bool on)
        {
            if (on == dropLit) return;
            dropLit = on;
            var d = TimeSpan.FromMilliseconds(150);
            dropFill.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Color.FromArgb(on ? (byte)0x30 : (byte)0, 0xFF, 0xC0, 0x00), d));
            DropFrame.Stroke = B(on ? Yellow : GridLine);
            DropFrame.StrokeThickness = on ? 2 : 1.5;
        }

        // ───────────────────────── keyboard / misc ─────────────────────────

        void View_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject d && FindParent<TextBox>(d) is { } box)
            {
                // a click into a field of a saved mail: say why typing does nothing
                if (Current is { Locked: true } && fieldBrushes.ContainsKey(box)) ShowToast(LockedHint);
                return;
            }
            Focus();
        }

        static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
        {
            while (d != null && d is not T)
                d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            return d as T;
        }

        void View_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.OriginalSource is TextBox) return;
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.V) { PasteFromClipboard(); e.Handled = true; return; }
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            if (e.Key is Key.Down or Key.Up)
            {
                var list = Filtered().ToList();
                if (list.Count == 0) return;
                int i = Current is { } m ? list.IndexOf(m) : -1;
                int j = Math.Clamp(i + (e.Key == Key.Down ? 1 : -1), 0, list.Count - 1);
                Select(list[j]);
                e.Handled = true;
            }
        }

        void SetBusy(bool on, string text = "")
        {
            busyCount = Math.Max(0, busyCount + (on ? 1 : -1));
            if (on) BusyText.Text = text;
            Busy.Visibility = busyCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void ShowToast(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            ToastText.Text = message;
            Toast.Visibility = Visibility.Visible;
            Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
            ToastShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = EaseOut });
            toastTimer.Stop();
            toastTimer.Start();
        }

        void HideToast()
        {
            toastTimer.Stop();
            var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
            a.Completed += (_, _) => { if (Toast.Opacity < 0.05) Toast.Visibility = Visibility.Collapsed; };
            Toast.BeginAnimation(OpacityProperty, a);
        }
    }
}
