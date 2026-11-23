using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace TaskSheetTool
{
    /// <summary>
    /// The task checklist of one card: the Excel layout (No · 검사 파트 · 항목 · 업무 내용 · 완료 예정일 · 상태 · 비고 · 회의 메모)
    /// with merged part / item cells, coloured status, summary chips that filter, and dated sheets as bottom tabs. A sheet
    /// copied with "+" keeps the row ids, so it marks every task whose status changed since the sheet it came from.
    /// </summary>
    public partial class TaskSheetView : UserControl
    {
        enum Field { Text, Due, Note, Meeting }

        const int CNo = 0, CPart = 1, CItem = 2, CText = 3, CDue = 4, CStatus = 5, CNote = 6, CMeet = 7, ColumnCount = 8;
        const string OverdueFilter = "지연";
        const double ProgressWidth = 180;

        static readonly IEasingFunction EaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };

        // Colours of the team's Excel checklist (conditional formats and header fills).
        static readonly Color Ink = Color.FromRgb(0x00, 0x00, 0x00);
        static readonly Color SubInk = Color.FromRgb(0x59, 0x59, 0x59);
        static readonly Color FaintInk = Color.FromRgb(0xA6, 0xA6, 0xA6);
        static readonly Color GridLine = Color.FromRgb(0xBF, 0xBF, 0xBF);
        static readonly Color HeaderDark = Color.FromRgb(0x40, 0x40, 0x40);
        static readonly Color White = Color.FromRgb(0xFF, 0xFF, 0xFF);
        static readonly Color ChangeColor = Color.FromRgb(0x44, 0x72, 0xC4);   // Office accent 5
        static readonly Color OverdueColor = Color.FromRgb(0xC0, 0x00, 0x00);  // Excel "dark red"
        static readonly Color SoonColor = Color.FromRgb(0xBF, 0x8F, 0x00);     // 진행중 yellow, darkened to read on white

        /// <summary>Status cell fill (Excel G column).</summary>
        static Color StatusColor(string s) => s switch
        {
            Statuses.Doing => Color.FromRgb(0xFF, 0xC0, 0x00),
            Statuses.Done => Color.FromRgb(0x70, 0xAD, 0x47),
            Statuses.Hold => Color.FromRgb(0xB4, 0xA7, 0xD6),
            _ => Color.FromRgb(0xD9, 0xD9, 0xD9),
        };

        /// <summary>Status cell text: white bold on 완료, black bold on 진행중/보류, black on 예정.</summary>
        static Color StatusInk(string s) => s == Statuses.Done ? White : Ink;
        static FontWeight StatusWeight(string s) => s == Statuses.Planned ? FontWeights.Normal : FontWeights.Bold;

        /// <summary>Whole-row tint per status (예정 stays white), as in the Excel conditional formatting.</summary>
        static Color RowTint(string s) => s switch
        {
            Statuses.Doing => Color.FromRgb(0xFF, 0xF2, 0xCC),
            Statuses.Done => Color.FromRgb(0xE2, 0xEF, 0xDA),
            Statuses.Hold => Color.FromRgb(0xED, 0xE7, 0xF6),
            _ => White,
        };

        static Color A(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);
        static SolidColorBrush B(Color c) => new(c);

        // ───────────────────────── state ─────────────────────────

        readonly TaskSheetState data;
        TaskSheet Active => data.Sheets[data.ActiveSheet];

        string? filter;                 // a status, OverdueFilter, or null (everything)
        TaskRow? selected;
        Guid? freshRowId;               // a just-added row: dropped again if left empty

        Action? undoAction;             // last delete / paste / import, also offered by the toast
        readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };
        Action? toastAction;

        sealed class RowVisual
        {
            public TaskRow R = null!;
            public Grid Root = null!;
            public SolidColorBrush Tint = null!, Overlay = null!;
            public Border SelBar = null!;
            public Border NoCell = null!, TextCell = null!, DueCell = null!, NoteCell = null!, MeetCell = null!, StatusCell = null!;
            public SolidColorBrush StatusBg = null!, StatusFg = null!;
            public TextBlock StatusText = null!;
            public ScaleTransform StatusScale = null!;
            public Ellipse Change = null!;
        }

        sealed class SpanVisual
        {
            public Border Cell = null!;
            public bool IsPart;
            public List<TaskRow> Rows = new();
        }

        readonly Dictionary<Guid, RowVisual> visuals = new();
        readonly List<RowVisual> order = new();          // visible rows, top to bottom
        readonly List<SpanVisual> spans = new();

        sealed class StatusChip
        {
            public string Key = "";
            public Border Root = null!;
            public SolidColorBrush Bg = null!, Line = null!;
            public TextBlock Count = null!;
            public ScaleTransform CountScale = null!;
            public int Last = -1;
        }

        readonly List<StatusChip> chips = new();

        /// <summary>Builds the view for <paramref name="state"/> (edited in place; read it back with <see cref="Snapshot"/>).</summary>
        public TaskSheetView(TaskSheetState state)
        {
            InitializeComponent();
            data = state.Normalize();

            ApplyColumns(HeaderGrid);
            ApplyColumns(BodyGrid);
            for (int c = CNo; c < CNote; c++)   // thin #BFBFBF separators between header cells
            {
                var sep = new Border { BorderBrush = B(GridLine), BorderThickness = new Thickness(0, 0, 1, 0), IsHitTestVisible = false };
                Grid.SetColumn(sep, c);
                HeaderGrid.Children.Add(sep);
            }
            BuildChips();
            BuildTabs();
            BuildRows(animate: false);

            toastTimer.Tick += (_, _) => HideToast();
            MeetingHeader.MouseEnter += (_, _) => MeetingPencil.BeginAnimation(OpacityProperty, new DoubleAnimation(0.8, TimeSpan.FromMilliseconds(120)));
            MeetingHeader.MouseLeave += (_, _) => MeetingPencil.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)));
            SizeChanged += (_, _) => TabHint.Visibility = ActualWidth >= 1180 ? Visibility.Visible : Visibility.Collapsed;
            TabScroll.ScrollChanged += (_, _) => UpdateTabScrollButtons();
            Loaded += (_, _) => AnimateIn(0);
        }

        /// <summary>The current state (any open editor committed first) for the board's SaveState.</summary>
        public TaskSheetState Snapshot()
        {
            // An open editor stays open (the board asks every 0.5 s), but what was typed is already part of the state.
            if (editor is { Live: true } ed) ed.Apply(ed.Box.Text.Replace("\r\n", "\n").Trim());
            return data;
        }

        // ───────────────────────── columns ─────────────────────────

        /// <summary>Same column set for the header, the body and every row, so they line up exactly.</summary>
        static void ApplyColumns(Grid g)
        {
            g.ColumnDefinitions.Clear();
            void Fixed(double w) => g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
            void Star(double w, double min) => g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star), MinWidth = min });
            Fixed(52);          // No
            Fixed(132);         // 검사 파트
            Fixed(100);         // 항목
            Star(2.4, 220);     // 업무 내용
            Fixed(118);         // 완료 예정일
            Fixed(100);         // 상태
            Star(1.5, 120);     // 비고
            Star(1.5, 120);     // 회의 메모
        }

        // ───────────────────────── rows ─────────────────────────

        bool Matches(TaskRow r) => filter switch
        {
            null => true,
            OverdueFilter => r.IsOverdue(DateTime.Today),
            _ => r.Status == filter,
        };

        /// <summary>Status of the same task in the sheet this one was copied from (by id, else by part|item|text).</summary>
        Func<TaskRow, string?>? PreviousStatusLookup(out string? sourceName)
        {
            sourceName = null;
            var src = Active.SourceId is { } sid ? data.Sheets.FirstOrDefault(s => s.Id == sid) : null;
            if (src == null || src == Active) return null;
            sourceName = src.Name;
            var byId = new Dictionary<Guid, string>();
            var byKey = new Dictionary<string, string>();
            foreach (var r in src.Rows)
            {
                byId.TryAdd(r.Id, r.Status);
                byKey.TryAdd(r.MatchKey, r.Status);
            }
            return r => byId.TryGetValue(r.Id, out var s) ? s : byKey.TryGetValue(r.MatchKey, out s) ? s : null;
        }

        /// <summary>Rebuilds the table of the active sheet. <paramref name="appear"/> fades in just that row.</summary>
        void BuildRows(bool animate, Guid? appear = null)
        {
            CommitEdit();
            BodyGrid.Children.Clear();
            BodyGrid.RowDefinitions.Clear();
            visuals.Clear();
            order.Clear();
            spans.Clear();

            var all = Active.Rows;
            var numbers = new Dictionary<Guid, int>();
            int no = 0;
            foreach (var r in all) if (!r.IsGroup) numbers[r.Id] = ++no;

            var prev = PreviousStatusLookup(out var sourceName);
            var visible = all.Where(Matches).ToList();

            for (int i = 0; i < visible.Count; i++)
            {
                BodyGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var v = MakeRow(visible[i], i, numbers, prev, sourceName);
                visuals[v.R.Id] = v;
                order.Add(v);
            }

            // merged 검사 파트 / 항목 cells over runs of equal values
            int start = 0;
            for (int i = 1; i <= visible.Count; i++)
            {
                if (i < visible.Count && visible[i].Part == visible[start].Part) continue;
                AddSpan(visible, start, i, isPart: true);
                int s2 = start;
                for (int k = start + 1; k <= i; k++)
                {
                    if (k < i && visible[k].Item == visible[s2].Item) continue;
                    AddSpan(visible, s2, k, isPart: false);
                    s2 = k;
                }
                start = i;
            }

            if (selected != null && !visuals.ContainsKey(selected.Id)) selected = null;
            if (selected != null) ApplySelection(visuals[selected.Id], true, animate: false);

            bool empty = all.Count == 0;
            EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            Scroller.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            AddRowBtn.Visibility = filter == null ? Visibility.Visible : Visibility.Collapsed;
            SheetTitle.Text = "·  " + Active.Name;
            MeetingHeaderText.Text = Active.MeetingTitle;

            if (animate) AnimateRows();
            else if (appear is { } id && visuals.TryGetValue(id, out var nv)) FadeIn(nv.Root, 0);

            UpdateSummary();
        }

        RowVisual MakeRow(TaskRow r, int gridRow, Dictionary<Guid, int> numbers, Func<TaskRow, string?>? prev, string? sourceName)
        {
            var v = new RowVisual { R = r };
            v.Tint = B(RowTint(r.Status));
            v.Overlay = B(Color.FromArgb(0, 0, 0, 0));

            var root = new Grid { Background = v.Tint, MinHeight = 36, RenderTransform = new TranslateTransform() };
            ApplyColumns(root);
            Grid.SetRow(root, gridRow);
            Grid.SetColumnSpan(root, ColumnCount);
            v.Root = root;

            var overlay = new Border { Background = v.Overlay, IsHitTestVisible = false };
            Grid.SetColumnSpan(overlay, ColumnCount);
            root.Children.Add(overlay);

            // No (bold, like Excel column B)
            var noStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            noStack.Children.Add(new TextBlock
            {
                Text = r.IsGroup ? "-" : numbers.TryGetValue(r.Id, out int n) ? n.ToString(CultureInfo.InvariantCulture) : "",
                Foreground = B(Ink), FontSize = 12.5, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center,
            });
            if (prev != null && prev(r) == null)
                noStack.Children.Add(new TextBlock
                {
                    Text = "NEW", FontSize = 9, FontWeight = FontWeights.Bold, Foreground = B(ChangeColor),
                    HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 1, 0, 0),
                    ToolTip = $"'{sourceName}' 시트에 없던 업무",
                });
            v.NoCell = Cell(CNo, noStack, editable: false);
            v.NoCell.Padding = new Thickness(4, 7, 4, 7);
            root.Children.Add(v.NoCell);

            v.TextCell = Cell(CText, null, editable: true);
            v.DueCell = Cell(CDue, null, editable: true);
            v.NoteCell = Cell(CNote, null, editable: true);
            v.MeetCell = Cell(CMeet, null, editable: true);
            v.MeetCell.Padding = new Thickness(12, 7, 10, 7);   // clear of the thick line on its left
            v.MeetCell.Background = B(White);                     // the meeting column is never tinted (as in Excel)
            root.Children.Add(v.TextCell);
            root.Children.Add(v.DueCell);
            root.Children.Add(v.NoteCell);
            root.Children.Add(v.MeetCell);

            // 상태: the whole cell is filled, as in Excel
            v.StatusBg = B(StatusColor(r.Status));
            v.StatusFg = B(StatusInk(r.Status));
            v.StatusScale = new ScaleTransform(1, 1);
            v.StatusText = new TextBlock
            {
                Text = r.Status, FontSize = 12.5, FontWeight = StatusWeight(r.Status), Foreground = v.StatusFg,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                RenderTransform = v.StatusScale, RenderTransformOrigin = new Point(0.5, 0.5),
            };
            v.Change = new Ellipse
            {
                Width = 8, Height = 8, Fill = B(ChangeColor), Stroke = B(White), StrokeThickness = 1.5,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 4, 0), Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            };
            var statusHost = new Grid();
            statusHost.Children.Add(v.StatusText);
            v.StatusCell = Cell(CStatus, statusHost, editable: false);
            v.StatusCell.Background = v.StatusBg;
            v.StatusCell.Cursor = Cursors.Hand;
            v.StatusCell.Padding = new Thickness(4, 7, 4, 7);
            root.Children.Add(v.StatusCell);
            var changeHost = new Grid { IsHitTestVisible = false };
            Grid.SetColumn(changeHost, CStatus);
            changeHost.Children.Add(v.Change);

            string? before = prev?.Invoke(r);
            if (before != null && before != r.Status)
            {
                v.Change.Visibility = Visibility.Visible;
                v.StatusCell.ToolTip = $"'{sourceName}' 시트: {before} → {r.Status}";
            }
            else v.StatusCell.ToolTip = "클릭해서 상태 변경 (1 예정 · 2 진행중 · 3 완료 · 4 보류)";

            // gridlines: thin #BFBFBF, a thick black line left of the meeting column (as in the Excel sheet)
            foreach (int c in new[] { CNo, CText, CDue, CStatus })
            {
                var vline = new Border { BorderBrush = B(GridLine), BorderThickness = new Thickness(0, 0, 1, 0), IsHitTestVisible = false };
                Grid.SetColumn(vline, c);
                root.Children.Add(vline);
            }
            var meetLine = new Border { BorderBrush = B(Ink), BorderThickness = new Thickness(2, 0, 0, 0), IsHitTestVisible = false };
            Grid.SetColumn(meetLine, CMeet);
            root.Children.Add(meetLine);
            var line = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Bottom, Background = B(GridLine), IsHitTestVisible = false };
            Grid.SetColumnSpan(line, ColumnCount);
            root.Children.Add(line);
            root.Children.Add(changeHost);

            v.SelBar = new Border
            {
                Width = 3, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 4),
                Background = B(HeaderDark), Opacity = 0, IsHitTestVisible = false,
            };
            root.Children.Add(v.SelBar);

            FillCells(v);

            // input
            root.MouseEnter += (_, _) => SetHover(v, true);
            root.MouseLeave += (_, _) => SetHover(v, false);
            root.MouseRightButtonUp += (_, e) => { Select(v.R); ShowRowMenu(v); e.Handled = true; };
            v.NoCell.MouseLeftButtonDown += (_, e) => { Select(v.R); e.Handled = true; };
            v.TextCell.MouseLeftButtonDown += (_, e) => { BeginEdit(v, Field.Text); e.Handled = true; };
            v.DueCell.MouseLeftButtonDown += (_, e) => { BeginEdit(v, Field.Due); e.Handled = true; };
            v.NoteCell.MouseLeftButtonDown += (_, e) => { BeginEdit(v, Field.Note); e.Handled = true; };
            v.MeetCell.MouseLeftButtonDown += (_, e) => { BeginEdit(v, Field.Meeting); e.Handled = true; };
            v.StatusCell.MouseLeftButtonDown += (_, e) => { Select(v.R); ShowStatusMenu(v); e.Handled = true; };

            BodyGrid.Children.Add(root);
            return v;
        }

        static Border Cell(int column, UIElement? child, bool editable)
        {
            var b = new Border
            {
                Background = Brushes.Transparent, Padding = new Thickness(10, 7, 10, 7), Child = child,
                Cursor = editable ? Cursors.IBeam : Cursors.Arrow,
            };
            Grid.SetColumn(b, column);
            return b;
        }

        /// <summary>Writes the row's values into its cells (text, date, notes) and its status colours.</summary>
        void FillCells(RowVisual v)
        {
            var r = v.R;
            bool done = r.Status == Statuses.Done;

            // 업무 내용
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, LineHeight = 18 };
            if (r.Level > 0) text.Inlines.Add(new Run("└ ") { Foreground = B(Ink) });
            if (r.Text.Length == 0) text.Inlines.Add(new Run("업무 내용 입력") { Foreground = B(FaintInk), FontStyle = FontStyles.Italic });
            else text.Inlines.Add(new Run(r.Text) { Foreground = B(Ink) });
            if (r.IsGroup) text.FontWeight = FontWeights.Bold;
            text.Margin = new Thickness(r.Level > 0 ? 8 : 0, 0, 0, 0);
            v.TextCell.Child = text;

            // 완료 예정일
            var due = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            if (r.DueDate is { } d)
            {
                var today = DateTime.Today;
                int days = (d - today).Days;
                bool overdue = r.IsOverdue(today);
                bool open = !r.IsGroup && r.Status != Statuses.Done && r.Status != Statuses.Hold;
                due.Children.Add(new TextBlock
                {
                    Text = d.ToString("MM'/'dd (ddd)", CultureInfo.GetCultureInfo("ko-KR")),
                    Foreground = B(overdue ? OverdueColor : Ink), FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Center,
                    FontWeight = overdue ? FontWeights.Bold : FontWeights.Normal,
                });
                if (open)
                    due.Children.Add(new TextBlock
                    {
                        Text = days < 0 ? $"{-days}일 지연" : days == 0 ? "오늘" : $"D-{days}",
                        FontSize = 10.5, Margin = new Thickness(0, 1, 0, 0), HorizontalAlignment = HorizontalAlignment.Center,
                        Foreground = B(days < 0 ? OverdueColor : days <= 3 ? SoonColor : SubInk),
                    });
            }
            else due.Children.Add(new TextBlock { Text = "", Foreground = B(FaintInk) });
            v.DueCell.Child = due;

            v.NoteCell.Child = Small(r.Note, done);
            v.MeetCell.Child = Small(r.Meeting, done);
        }

        static TextBlock Small(string s, bool done) => new()
        {
            Text = s, TextWrapping = TextWrapping.Wrap, FontSize = 12.5, LineHeight = 18,
            VerticalAlignment = VerticalAlignment.Center, Foreground = B(Ink),
        };

        void AddSpan(List<TaskRow> visible, int from, int to, bool isPart)
        {
            if (to <= from) return;
            var sv = new SpanVisual { IsPart = isPart, Rows = visible.GetRange(from, to - from) };
            string value = isPart ? visible[from].Part : visible[from].Item;
            var bg = B(White);
            var cell = new Border
            {
                Background = bg, BorderBrush = B(GridLine), BorderThickness = new Thickness(0, 0, 1, 1),
                Padding = new Thickness(8, 7, 8, 7), Cursor = Cursors.IBeam, RenderTransform = new TranslateTransform(),
                ToolTip = (isPart ? "검사 파트" : "항목") + $" · 클릭해서 이름 변경 (아래 업무 {sv.Rows.Count}개에 적용)",
                Child = new TextBlock
                {
                    Text = value, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
                    FontWeight = isPart ? FontWeights.Bold : FontWeights.Normal, FontSize = 12.5,
                    Foreground = B(Ink), LineHeight = 18,
                },
            };
            Grid.SetRow(cell, from);
            Grid.SetRowSpan(cell, to - from);
            Grid.SetColumn(cell, isPart ? CPart : CItem);
            Panel.SetZIndex(cell, 2);
            var baseColor = bg.Color;
            cell.MouseEnter += (_, _) => bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Color.FromRgb(0xF2, 0xF2, 0xF2), TimeSpan.FromMilliseconds(120)));
            cell.MouseLeave += (_, _) => bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(baseColor, TimeSpan.FromMilliseconds(180)));
            cell.MouseLeftButtonDown += (_, e) => { BeginSpanEdit(sv); e.Handled = true; };
            cell.MouseRightButtonUp += (_, e) => { Select(sv.Rows[0]); if (visuals.TryGetValue(sv.Rows[0].Id, out var v)) ShowRowMenu(v); e.Handled = true; };
            sv.Cell = cell;
            spans.Add(sv);
            BodyGrid.Children.Add(cell);
        }

        /// <summary>Re-colours a row after a status change (row tint, status cell) with a short animation.</summary>
        void ApplyStatusLook(RowVisual v, bool animate)
        {
            var s = v.R.Status;
            var dur = TimeSpan.FromMilliseconds(animate ? 260 : 0);
            void To(SolidColorBrush b, Color t)
            {
                if (animate) b.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(t, dur) { EasingFunction = EaseOut });
                else { b.BeginAnimation(SolidColorBrush.ColorProperty, null); b.Color = t; }
            }
            To(v.Tint, RowTint(s));
            To(v.StatusBg, StatusColor(s));
            To(v.StatusFg, StatusInk(s));
            v.StatusText.Text = s;
            v.StatusText.FontWeight = StatusWeight(s);
            FillCells(v);

            if (animate)
            {
                var pop = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(320) };
                pop.KeyFrames.Add(new EasingDoubleKeyFrame(0.8, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90))));
                pop.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320)), new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.6 }));
                v.StatusScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
                v.StatusScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
            }
        }

        // ───────────────────────── hover / selection ─────────────────────────

        void SetHover(RowVisual v, bool on)
        {
            bool sel = selected == v.R;
            var target = sel ? Color.FromArgb(0x16, 0, 0, 0) : on ? Color.FromArgb(0x0A, 0, 0, 0) : Color.FromArgb(0, 0, 0, 0);
            v.Overlay.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(target, TimeSpan.FromMilliseconds(on ? 90 : 180)));
        }

        void ApplySelection(RowVisual v, bool on, bool animate)
        {
            var d = TimeSpan.FromMilliseconds(animate ? 160 : 0);
            v.SelBar.BeginAnimation(OpacityProperty, new DoubleAnimation(on ? 1 : 0, d));
            var target = on ? Color.FromArgb(0x16, 0, 0, 0) : v.Root.IsMouseOver ? Color.FromArgb(0x0A, 0, 0, 0) : Color.FromArgb(0, 0, 0, 0);
            v.Overlay.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(target, d));
        }

        void Select(TaskRow? r, bool scroll = false)
        {
            if (selected == r) { if (scroll && r != null && visuals.TryGetValue(r.Id, out var cur)) cur.Root.BringIntoView(); return; }
            if (selected != null && visuals.TryGetValue(selected.Id, out var old)) ApplySelection(old, false, true);
            selected = r;
            if (r != null && visuals.TryGetValue(r.Id, out var v))
            {
                ApplySelection(v, true, true);
                if (scroll) v.Root.BringIntoView();
            }
        }

        void SelectStep(int dir)
        {
            if (order.Count == 0) return;
            int i = selected != null ? order.FindIndex(x => x.R == selected) : -1;
            int j = i < 0 ? (dir > 0 ? 0 : order.Count - 1) : Math.Clamp(i + dir, 0, order.Count - 1);
            Select(order[j].R, scroll: true);
        }

        // ───────────────────────── inline editing ─────────────────────────

        sealed class Editor
        {
            public TextBox Box = null!;
            public Border Host = null!;
            public UIElement? Old;
            public Func<string, bool> Apply = null!;   // false: value rejected (the old one stays)
            public Action After = null!;
            public bool Committed;
            public bool Live;                           // Apply may run while typing (Snapshot); not for dates
        }

        Editor? editor;

        void OpenEditor(Border host, string initial, bool multiline, Func<string, bool> apply, Action after,
                        Action<bool>? onTab = null, double fontSize = 13, bool live = true)
        {
            CommitEdit();
            var tb = new TextBox
            {
                Style = (Style)FindResource("Field"), Text = initial, FontSize = fontSize,
                TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center, MinWidth = 40,
            };
            var ed = new Editor { Box = tb, Host = host, Old = host.Child, Apply = apply, After = after, Live = live };
            editor = ed;
            host.Child = tb;

            tb.Loaded += (_, _) =>
            {
                tb.Focus();
                if (multiline) tb.CaretIndex = tb.Text.Length; else tb.SelectAll();
            };
            tb.PreviewKeyDown += (_, e) =>
            {
                bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                if (e.Key == Key.Enter && multiline && shift)
                {   // Shift+Enter: line break inside the cell
                    int at = tb.CaretIndex;
                    tb.Text = tb.Text.Insert(at, "\n");
                    tb.CaretIndex = at + 1;
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter) { CommitEdit(); Focus(); e.Handled = true; }
                else if (e.Key == Key.Escape) { CancelEdit(); Focus(); e.Handled = true; }
                else if (e.Key == Key.Tab && onTab != null) { CommitEdit(); onTab(shift); e.Handled = true; }
            };
            tb.LostKeyboardFocus += (_, _) => { if (editor == ed) CommitEdit(); };
        }

        void CommitEdit() => CloseEditor(apply: true);
        void CancelEdit() => CloseEditor(apply: false);

        void CloseEditor(bool apply)
        {
            var ed = editor;
            if (ed == null || ed.Committed) return;
            ed.Committed = true;
            editor = null;
            string text = ed.Box.Text.Replace("\r\n", "\n").Trim();
            bool ok = apply && ed.Apply(text);
            ed.Host.Child = ed.Old;
            if (!ok && apply) { /* rejected: the old content stays */ }
            ed.After();
        }

        void BeginEdit(RowVisual v, Field f)
        {
            // The click may land on a row that a just-committed edit has already rebuilt away.
            if (!visuals.TryGetValue(v.R.Id, out var live) || live != v) return;
            Select(v.R);
            var r = v.R;
            Border host = f switch { Field.Due => v.DueCell, Field.Note => v.NoteCell, Field.Meeting => v.MeetCell, _ => v.TextCell };
            string initial = f switch
            {
                Field.Due => r.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
                Field.Note => r.Note,
                Field.Meeting => r.Meeting,
                _ => r.Text,
            };
            OpenEditor(host, initial, multiline: f != Field.Due,
                apply: text => ApplyField(r, f, text),
                after: () =>
                {
                    if (visuals.TryGetValue(r.Id, out var cur)) FillCells(cur);
                    if (f == Field.Text && freshRowId == r.Id)
                    {
                        freshRowId = null;
                        if (r.Text.Length == 0) { Active.Rows.Remove(r); if (selected == r) selected = null; BuildRows(false); return; }
                    }
                    if (f == Field.Due) UpdateSummary();
                },
                onTab: back => MoveEdit(r, f, back),
                fontSize: f == Field.Text ? 13 : 12.5, live: f != Field.Due);
        }

        bool ApplyField(TaskRow r, Field f, string text)
        {
            switch (f)
            {
                case Field.Text: r.Text = text; return true;
                case Field.Note: r.Note = text; return true;
                case Field.Meeting: r.Meeting = text; return true;
                default:
                    if (text.Length == 0) { r.Due = null; return true; }
                    if (TableImport.ParseDate(text) is { } d) { r.Due = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); return true; }
                    ShowToast($"'{text}'은(는) 날짜로 읽을 수 없어요. 예: 10/4, 2026-10-04");
                    return false;
            }
        }

        /// <summary>Tab / Shift+Tab: next editable cell of the row, then the next row.</summary>
        void MoveEdit(TaskRow r, Field f, bool back)
        {
            Field[] seq = { Field.Text, Field.Due, Field.Note, Field.Meeting };
            int i = Array.IndexOf(seq, f) + (back ? -1 : 1);
            int ri = order.FindIndex(x => x.R == r);
            if (ri < 0) return;
            if (i >= seq.Length) { i = 0; ri++; }
            else if (i < 0) { i = seq.Length - 1; ri--; }
            if (ri < 0 || ri >= order.Count) { Focus(); return; }
            var v = order[ri];
            v.Root.BringIntoView();
            BeginEdit(v, seq[i]);
        }

        void BeginSpanEdit(SpanVisual sv)
        {
            if (!spans.Contains(sv)) return;   // rebuilt away meanwhile
            Select(sv.Rows[0]);
            string initial = sv.IsPart ? sv.Rows[0].Part : sv.Rows[0].Item;
            var ids = sv.Rows.ToList();
            OpenEditor(sv.Cell, initial, multiline: true,
                apply: text =>
                {
                    foreach (var r in ids) { if (sv.IsPart) r.Part = text; else r.Item = text; }
                    return true;
                },
                after: () =>
                {
                    string now = sv.IsPart ? ids[0].Part : ids[0].Item;
                    if (now != initial) Dispatcher.BeginInvoke(new Action(() => BuildRows(false)), DispatcherPriority.Background);
                },
                fontSize: sv.IsPart ? 13 : 12.5);
        }

        void MeetingHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            OpenEditor(MeetingHeader, Active.MeetingTitle, multiline: false,
                apply: text => { Active.MeetingTitle = text.Length == 0 ? "회의 메모" : text; return true; },
                after: () => MeetingHeaderText.Text = Active.MeetingTitle, fontSize: 12);
            e.Handled = true;
        }

        // ───────────────────────── row operations ─────────────────────────

        void SetStatus(TaskRow r, string status)
        {
            if (r.Status == status) return;
            r.Status = status;
            if (!Matches(r) && visuals.TryGetValue(r.Id, out var gone))
            {   // it no longer fits the filter: let it change colour, then fade out of the list
                ApplyStatusLook(gone, true);
                var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(260)) { BeginTime = TimeSpan.FromMilliseconds(380) };
                fade.Completed += (_, _) => BuildRows(false);
                gone.Root.BeginAnimation(OpacityProperty, fade);
            }
            else if (visuals.TryGetValue(r.Id, out var v)) ApplyStatusLook(v, true);
            UpdateSummary();
        }

        void InsertRow(TaskRow? anchor, bool below, int level)
        {
            CommitEdit();
            var list = Active.Rows;
            var model = anchor ?? list.LastOrDefault();
            var nr = new TaskRow { Part = model?.Part ?? "", Item = model?.Item ?? "", Level = level };
            int at = anchor == null ? list.Count : list.IndexOf(anchor) + (below ? 1 : 0);
            list.Insert(Math.Clamp(at, 0, list.Count), nr);
            if (!Matches(nr)) SetFilter(null, rebuild: false);
            selected = nr;
            freshRowId = nr.Id;
            BuildRows(false, appear: nr.Id);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!visuals.TryGetValue(nr.Id, out var v)) return;
                v.Root.BringIntoView();
                BeginEdit(v, Field.Text);
            }), DispatcherPriority.Loaded);
        }

        void DeleteRow(TaskRow r)
        {
            CommitEdit();
            var sheet = Active;
            int idx = sheet.Rows.IndexOf(r);
            if (idx < 0) return;
            int vi = order.FindIndex(x => x.R == r);
            var next = vi >= 0 && vi + 1 < order.Count ? order[vi + 1].R : vi > 0 ? order[vi - 1].R : null;
            sheet.Rows.RemoveAt(idx);
            selected = next;
            BuildRows(false);
            SetUndo(() =>
            {
                sheet.Rows.Insert(Math.Min(idx, sheet.Rows.Count), r);
                ShowSheet(sheet);
                selected = r;
                BuildRows(false, appear: r.Id);
            });
            ShowToast($"'{Shorten(r.Text)}' 업무를 삭제했어요", "되돌리기", undoAction);
        }

        /// <summary>
        /// Alt+↑/↓: swaps with the neighbour inside the same part/항목; at the edge of a group it joins the neighbouring
        /// group instead (the row's 파트/항목 become the neighbour's), like moving a line across a merged Excel cell.
        /// </summary>
        void MoveRow(TaskRow r, int dir)
        {
            CommitEdit();
            var list = Active.Rows;
            int i = list.IndexOf(r), j = i + dir;
            if (i < 0 || j < 0 || j >= list.Count) return;
            var n = list[j];
            if (n.Part != r.Part || n.Item != r.Item) { r.Part = n.Part; r.Item = n.Item; }
            else { list[i] = n; list[j] = r; }
            BuildRows(false);
            if (visuals.TryGetValue(r.Id, out var v))
            {
                v.Root.BringIntoView();
                var tt = (TranslateTransform)v.Root.RenderTransform;
                tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dir * 14, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut });
            }
        }

        /// <summary>"여기부터 새 파트/항목": this row and the rest of its run get a new name, then that name is edited.</summary>
        void StartNewSpan(TaskRow r, bool part)
        {
            CommitEdit();
            var list = Active.Rows;
            int i = list.IndexOf(r);
            if (i < 0) return;
            string oldPart = r.Part, oldItem = r.Item;
            string name = part ? "새 파트" : "새 항목";
            for (int k = i; k < list.Count; k++)
            {
                var x = list[k];
                if (x.Part != oldPart || (!part && x.Item != oldItem)) break;
                if (part) x.Part = name;
                else x.Item = name;
            }
            BuildRows(false);
            var sv = spans.FirstOrDefault(s => s.IsPart == part && s.Rows.Contains(r));
            if (sv != null) Dispatcher.BeginInvoke(new Action(() => BeginSpanEdit(sv)), DispatcherPriority.Loaded);
        }

        static string Shorten(string s) => s.Length <= 18 ? (s.Length == 0 ? "빈" : s) : s.Substring(0, 17) + "…";

        void AddRow_Click(object sender, RoutedEventArgs e) => InsertRow(null, below: true, level: 0);

        // ───────────────────────── menus ─────────────────────────

        ContextMenu NewMenu(UIElement target) => new()
        {
            Style = (Style)FindResource("DarkMenu"),
            FontFamily = FontFamily,
            PlacementTarget = target,
            Placement = PlacementMode.MousePoint,
        };

        MenuItem MenuEntry(string header, string glyph, Action act, bool enabled = true, Color? c = null, string? gesture = null)
        {
            var icon = new TextBlock
            {
                Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13,
                Foreground = B(c ?? SubInk),
            };
            var mi = new MenuItem { Header = header, Icon = icon, Style = (Style)FindResource("DarkMenuItem"), IsEnabled = enabled, InputGestureText = gesture ?? "" };
            mi.Click += (_, _) => act();
            return mi;
        }

        Separator Sep() => new() { Style = (Style)FindResource("DarkSep") };

        void ShowStatusMenu(RowVisual v)
        {
            CommitEdit();
            var menu = NewMenu(v.StatusCell);
            menu.Placement = PlacementMode.Bottom;
            menu.HorizontalOffset = -40;
            for (int i = 0; i < Statuses.All.Length; i++)
            {
                string s = Statuses.All[i];
                var c = StatusColor(s);
                var mi = new MenuItem
                {
                    Header = s, Style = (Style)FindResource("DarkMenuItem"),
                    Icon = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(2), Background = B(c), BorderBrush = B(GridLine), BorderThickness = new Thickness(s == Statuses.Planned ? 1 : 0) },
                    InputGestureText = (i + 1).ToString(CultureInfo.InvariantCulture),
                    FontWeight = v.R.Status == s ? FontWeights.Bold : FontWeights.Normal,
                };
                mi.Click += (_, _) => SetStatus(v.R, s);
                menu.Items.Add(mi);
            }
            menu.IsOpen = true;
        }

        void ShowRowMenu(RowVisual v)
        {
            CommitEdit();
            var r = v.R;
            var menu = NewMenu(v.Root);
            menu.Items.Add(MenuEntry("아래에 업무 추가", "", () => InsertRow(r, below: true, level: r.Level), gesture: "Insert"));
            menu.Items.Add(MenuEntry("위에 업무 추가", "", () => InsertRow(r, below: false, level: r.Level)));
            menu.Items.Add(MenuEntry("하위 업무 추가 (└)", "", () => InsertRow(r, below: true, level: 1)));
            menu.Items.Add(Sep());
            menu.Items.Add(r.Level == 0
                ? MenuEntry("하위 업무로 들이기 (└)", "", () => { r.Level = 1; BuildRows(false); })
                : MenuEntry("상위 업무로 내보내기", "", () => { r.Level = 0; BuildRows(false); }));
            menu.Items.Add(r.IsGroup
                ? MenuEntry("일반 업무로 바꾸기", "", () => { r.IsGroup = false; BuildRows(false); })
                : MenuEntry("묶음 제목으로 바꾸기 (번호·집계 제외)", "", () => { r.IsGroup = true; BuildRows(false); }));
            menu.Items.Add(Sep());
            menu.Items.Add(MenuEntry("여기부터 새 검사 파트", "", () => StartNewSpan(r, part: true)));
            menu.Items.Add(MenuEntry("여기부터 새 항목", "", () => StartNewSpan(r, part: false)));
            menu.Items.Add(Sep());
            int idx = Active.Rows.IndexOf(r);
            menu.Items.Add(MenuEntry("위로 이동", "", () => MoveRow(r, -1), enabled: idx > 0, gesture: "Alt+↑"));
            menu.Items.Add(MenuEntry("아래로 이동", "", () => MoveRow(r, 1), enabled: idx < Active.Rows.Count - 1, gesture: "Alt+↓"));
            menu.Items.Add(Sep());
            menu.Items.Add(MenuEntry("삭제", "", () => DeleteRow(r), c: OverdueColor, gesture: "Del"));
            menu.IsOpen = true;
        }

        void More_Click(object sender, RoutedEventArgs e)
        {
            CommitEdit();
            var menu = NewMenu(MoreBtn);
            menu.Placement = PlacementMode.Bottom;
            menu.HorizontalOffset = -190;
            menu.Items.Add(MenuEntry("엑셀 파일 가져오기…", "", () => ImportExcel_Click(this, new RoutedEventArgs())));
            menu.Items.Add(MenuEntry("클립보드에서 붙여넣기", "", PasteFromClipboard, gesture: "Ctrl+V"));
            menu.Items.Add(MenuEntry("엑셀에 붙여넣게 복사", "", CopyForExcel));
            if (filter != null)
            {
                menu.Items.Add(Sep());
                menu.Items.Add(MenuEntry("필터 해제 (전체 보기)", "", () => SetFilter(null)));
            }
            menu.IsOpen = true;
        }

        // ───────────────────────── summary chips (filters) ─────────────────────────

        void BuildChips()
        {
            ChipPanel.Children.Clear();
            chips.Clear();
            foreach (var s in Statuses.All) chips.Add(MakeChip(s, s, StatusColor(s)));
            chips.Add(MakeChip(OverdueFilter, "지연", OverdueColor));
        }

        StatusChip MakeChip(string key, string label, Color c)
        {
            var ink = key == OverdueFilter ? White : Ink;
            var chip = new StatusChip { Key = key, Bg = B(c), Line = B(A(Ink, 0)) };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(new TextBlock { Text = label, Foreground = B(ink), FontSize = 12.5, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
            chip.CountScale = new ScaleTransform(1, 1);
            chip.Count = new TextBlock
            {
                Text = "0", FontWeight = FontWeights.Bold, FontSize = 13.5, Foreground = B(ink), Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center, RenderTransform = chip.CountScale, RenderTransformOrigin = new Point(0.5, 0.5),
            };
            row.Children.Add(chip.Count);
            chip.Root = new Border
            {
                Background = chip.Bg, BorderBrush = chip.Line, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 3, 11, 3), Margin = new Thickness(0, 0, 8, 0), Child = row, Cursor = Cursors.Hand,
                ToolTip = key == OverdueFilter ? "완료 예정일이 지났는데 완료·보류가 아닌 업무만 보기" : $"'{label}' 업무만 보기 (다시 누르면 전체)",
                RenderTransform = new ScaleTransform(1, 1), RenderTransformOrigin = new Point(0.5, 0.5),
            };
            var scale = (ScaleTransform)chip.Root.RenderTransform;
            void Grow(double to)
            {
                var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(140)) { EasingFunction = EaseOut };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, a);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, a);
            }
            chip.Root.MouseEnter += (_, _) => Grow(1.05);
            chip.Root.MouseLeave += (_, _) => Grow(1);
            chip.Root.MouseLeftButtonDown += (_, e) => { SetFilter(filter == key ? null : key); e.Handled = true; };
            ChipPanel.Children.Add(chip.Root);
            return chip;
        }

        void SetFilter(string? key, bool rebuild = true)
        {
            CommitEdit();
            filter = key;
            foreach (var ch in chips)   // the active filter gets a black frame
                ch.Line.BeginAnimation(SolidColorBrush.ColorProperty,
                    new ColorAnimation(A(Ink, ch.Key == key ? (byte)0xFF : (byte)0x00), TimeSpan.FromMilliseconds(180)));
            if (rebuild) BuildRows(animate: true);
        }

        void UpdateSummary()
        {
            var tasks = Active.Rows.Where(r => !r.IsGroup).ToList();
            var today = DateTime.Today;
            foreach (var ch in chips)
            {
                int n = ch.Key == OverdueFilter ? tasks.Count(r => r.IsOverdue(today)) : tasks.Count(r => r.Status == ch.Key);
                if (ch.Last >= 0 && n != ch.Last)
                {
                    var pop = new DoubleAnimation(1.35, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = EaseOut };
                    ch.CountScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
                    ch.CountScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
                }
                ch.Last = n;
                ch.Count.Text = n.ToString(CultureInfo.InvariantCulture);
                if (ch.Key == OverdueFilter)
                    ch.Root.Visibility = n > 0 || filter == OverdueFilter ? Visibility.Visible : Visibility.Collapsed;
            }

            int total = tasks.Count, done = tasks.Count(r => r.Status == Statuses.Done);
            double pct = total == 0 ? 0 : (double)done / total;
            TotalText.Text = total.ToString(CultureInfo.InvariantCulture);
            PercentText.Text = $"{Math.Round(pct * 100):0}%";
            ProgressFill.BeginAnimation(WidthProperty, new DoubleAnimation(ProgressWidth * pct, TimeSpan.FromMilliseconds(450)) { EasingFunction = EaseOut });
        }

        // ───────────────────────── animation helpers ─────────────────────────

        static void FadeIn(FrameworkElement el, double delayMs, double fromY = 8)
        {
            el.Opacity = 0;
            var begin = TimeSpan.FromMilliseconds(delayMs);
            el.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { BeginTime = begin });
            if (el.RenderTransform is TranslateTransform tt)
                tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, TimeSpan.FromMilliseconds(300)) { BeginTime = begin, EasingFunction = EaseOut });
        }

        /// <summary>Rows (and their merged cells) cascade in from the top.</summary>
        void AnimateRows()
        {
            for (int i = 0; i < order.Count; i++) FadeIn(order[i].Root, Math.Min(i * 16, 320));
            foreach (var sv in spans)
            {
                int first = Grid.GetRow(sv.Cell);
                FadeIn(sv.Cell, Math.Min(first * 16, 320), 4);
            }
        }

        /// <summary>Sheet switch: the table slides in from the side it came from.</summary>
        void AnimateIn(int dir)
        {
            BodyShift.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(dir == 0 ? 0 : dir * 24, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = EaseOut });
            AnimateRows();
        }

        // ───────────────────────── toast / undo ─────────────────────────

        void SetUndo(Action undo) => undoAction = () => { undoAction = null; undo(); HideToast(); };

        void ShowToast(string message, string? actionText = null, Action? action = null)
        {
            ToastText.Text = message;
            toastAction = action;
            ToastAction.Content = actionText;
            ToastAction.Visibility = actionText != null && action != null ? Visibility.Visible : Visibility.Collapsed;
            Toast.Visibility = Visibility.Visible;
            Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
            ToastShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = EaseOut });
            toastTimer.Stop();
            toastTimer.Start();
        }

        void HideToast()
        {
            toastTimer.Stop();
            if (Toast.Visibility != Visibility.Visible) return;
            var a = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
            a.Completed += (_, _) => { if (Toast.Opacity < 0.05) Toast.Visibility = Visibility.Collapsed; };
            Toast.BeginAnimation(OpacityProperty, a);
        }

        void ToastAction_Click(object sender, RoutedEventArgs e)
        {
            var act = toastAction;
            toastAction = null;
            HideToast();
            act?.Invoke();
        }

        // ───────────────────────── keyboard / focus ─────────────────────────

        void View_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            // Keep keyboard input in the tool (status keys, Ctrl+V) unless an editor box was clicked.
            if (e.OriginalSource is DependencyObject d && FindParent<TextBox>(d) != null) return;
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
            var mods = Keyboard.Modifiers;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;

            if (mods == ModifierKeys.Control && key == Key.V) { PasteFromClipboard(); e.Handled = true; return; }
            if (mods == ModifierKeys.Control && key == Key.Z) { undoAction?.Invoke(); e.Handled = true; return; }

            if (mods == ModifierKeys.None && (key == Key.Down || key == Key.Up)) { SelectStep(key == Key.Down ? 1 : -1); e.Handled = true; return; }
            if (selected == null || !visuals.TryGetValue(selected.Id, out var v)) return;

            if (mods == ModifierKeys.Alt && (key == Key.Up || key == Key.Down)) { MoveRow(selected, key == Key.Down ? 1 : -1); e.Handled = true; return; }
            if (mods != ModifierKeys.None) return;

            int status = key switch
            {
                Key.D1 or Key.NumPad1 => 0, Key.D2 or Key.NumPad2 => 1,
                Key.D3 or Key.NumPad3 => 2, Key.D4 or Key.NumPad4 => 3, _ => -1,
            };
            if (status >= 0) { SetStatus(selected, Statuses.All[status]); e.Handled = true; return; }

            switch (key)
            {
                case Key.Enter: case Key.F2: BeginEdit(v, Field.Text); e.Handled = true; break;
                case Key.Delete: DeleteRow(selected); e.Handled = true; break;
                case Key.Insert: InsertRow(selected, below: true, level: selected.Level); e.Handled = true; break;
                case Key.Escape: Select(null); e.Handled = true; break;
            }
        }

        // ───────────────────────── Excel: import / paste / copy ─────────────────────────

        void ImportExcel_Click(object sender, RoutedEventArgs e)
        {
            CommitEdit();
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "체크리스트 엑셀 가져오기",
                Filter = "Excel 통합 문서 (*.xlsx)|*.xlsx",
            };
            var owner = Window.GetWindow(this);
            bool? ok = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
            if (ok != true) return;

            List<(string Name, List<string[]> Rows)> book;
            try { book = XlsxReader.Read(dlg.FileName); }
            catch (Exception ex)
            {
                ShowToast("엑셀 파일을 읽지 못했어요: " + ex.Message);
                return;
            }

            var sheets = new List<TaskSheet>();
            foreach (var (name, rows) in book)
            {
                var res = TableImport.Read(rows);
                if (res == null || res.Rows.Count == 0) continue;
                sheets.Add(new TaskSheet { Name = name, MeetingTitle = res.MeetingTitle ?? "회의 메모", Rows = res.Rows });
            }
            if (sheets.Count == 0)
            {
                ShowToast("가져올 표를 찾지 못했어요. '업무 내용' 열 제목이 있는 시트를 가져옵니다.");
                return;
            }
            LinkByDate(sheets);

            var before = data.Sheets.ToList();
            int beforeActive = data.ActiveSheet;
            if (data.Sheets.All(s => s.Rows.Count == 0)) data.Sheets.Clear();   // a fresh card: replace the empty sheet
            data.Sheets.InsertRange(0, sheets);
            data.ActiveSheet = 0;
            filter = null;
            selected = null;
            SetFilter(null);
            BuildTabs();

            SetUndo(() =>
            {
                data.Sheets.Clear();
                data.Sheets.AddRange(before);
                data.ActiveSheet = Math.Clamp(beforeActive, 0, data.Sheets.Count - 1);
                BuildTabs();
                BuildRows(animate: true);
            });
            int count = sheets.Sum(s => s.Rows.Count(r => !r.IsGroup));
            ShowToast($"시트 {sheets.Count}개 · 업무 {count}개를 가져왔어요", "되돌리기", undoAction);
        }

        /// <summary>
        /// Dated sheet names (e.g. 260930, 261013) compare with the previous date, so the newer one marks what changed.
        /// A name without a date (e.g. 초안) counts as the oldest.
        /// </summary>
        static void LinkByDate(List<TaskSheet> sheets)
        {
            static long SheetKey(string name)
            {
                string digits = new(name.Where(char.IsDigit).ToArray());
                return digits.Length is 6 or 8 && long.TryParse(digits, out long k) ? (digits.Length == 8 ? k % 1000000 : k) : -1;
            }
            foreach (var s in sheets)
            {
                long k = SheetKey(s.Name);
                if (k < 0) continue;
                var src = sheets.Where(o => o != s && SheetKey(o.Name) < k).OrderByDescending(o => SheetKey(o.Name)).FirstOrDefault();
                s.SourceId = src?.Id;
            }
        }

        void PasteFromClipboard()
        {
            CommitEdit();
            string text;
            try
            {
                if (!Clipboard.ContainsText()) return;
                text = Clipboard.GetText();
            }
            catch { return; }   // clipboard busy

            var table = TableImport.ParseTsv(text);
            var res = table.Count == 0 ? null : TableImport.Read(table);
            if (res == null || res.Rows.Count == 0)
            {
                ShowToast("붙여넣을 업무를 찾지 못했어요. 엑셀에서 표 범위를 복사해 주세요.");
                return;
            }

            var sheet = Active;
            bool singleColumn = table.Max(r => r.Length) == 1;
            if (singleColumn && selected != null)
                foreach (var r in res.Rows) { r.Part = selected.Part; r.Item = selected.Item; }
            if (res.MeetingTitle != null && sheet.Rows.Count == 0) sheet.MeetingTitle = res.MeetingTitle;

            int at = selected != null ? sheet.Rows.IndexOf(selected) + 1 : sheet.Rows.Count;
            sheet.Rows.InsertRange(Math.Clamp(at, 0, sheet.Rows.Count), res.Rows);
            var added = res.Rows.ToList();
            selected = null;
            if (filter != null) SetFilter(null); else BuildRows(animate: true);

            SetUndo(() =>
            {
                foreach (var r in added) sheet.Rows.Remove(r);
                ShowSheet(sheet);
                BuildRows(false);
            });
            ShowToast($"업무 {added.Count}개를 붙여넣었어요", "되돌리기", undoAction);
        }

        void CopyForExcel()
        {
            try
            {
                Clipboard.SetText(TableImport.ToTsv(Active));
                ShowToast("복사했어요. 엑셀에서 Ctrl+V 하면 표로 붙어요.");
            }
            catch { ShowToast("클립보드를 사용할 수 없어요. 잠시 후 다시 시도해 주세요."); }
        }

        // ───────────────────────── sheets (tabs) ─────────────────────────

        sealed class TabVisual
        {
            public TaskSheet S = null!;
            public Border Root = null!, TopLine = null!;
            public SolidColorBrush Bg = null!;
            public bool Active;
        }

        readonly Dictionary<Guid, TabVisual> tabVisuals = new();
        Guid? renamingId, dragId;
        bool renameCommitting;
        Point dragOrigin;

        public static readonly DependencyProperty TabOffsetProperty = DependencyProperty.Register(
            nameof(TabOffset), typeof(double), typeof(TaskSheetView),
            new PropertyMetadata(0.0, (d, e) => ((TaskSheetView)d).TabScroll.ScrollToHorizontalOffset((double)e.NewValue)));
        public double TabOffset { get => (double)GetValue(TabOffsetProperty); set => SetValue(TabOffsetProperty, value); }

        void ShowSheet(TaskSheet s)
        {
            int i = data.Sheets.IndexOf(s);
            if (i < 0 || i == data.ActiveSheet) return;
            data.ActiveSheet = i;
            BuildTabs();
        }

        void ActivateSheet(int i)
        {
            if (i < 0 || i >= data.Sheets.Count || i == data.ActiveSheet) return;
            CommitEdit();
            int dir = i > data.ActiveSheet ? 1 : -1;
            data.ActiveSheet = i;
            selected = null;
            filter = null;
            foreach (var ch in chips)
            {   // filters reset per sheet
                ch.Line.BeginAnimation(SolidColorBrush.ColorProperty, null);
                ch.Line.Color = A(Ink, 0);
                ch.Last = -1;
            }
            BuildTabs();
            BuildRows(animate: false);
            Scroller.ScrollToTop();
            AnimateIn(dir);
        }

        void BuildTabs()
        {
            TabsPanel.Children.Clear();
            tabVisuals.Clear();
            for (int i = 0; i < data.Sheets.Count; i++)
                TabsPanel.Children.Add(MakeTab(data.Sheets[i], i == data.ActiveSheet));
            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateTabScrollButtons();
                if (tabVisuals.TryGetValue(Active.Id, out var v)) v.Root.BringIntoView();
            }), DispatcherPriority.Loaded);
        }

        Border MakeTab(TaskSheet s, bool active)
        {
            var v = new TabVisual { S = s, Active = active, Bg = B(Color.FromArgb(0, 255, 255, 255)) };
            v.TopLine = new Border { Height = 2, VerticalAlignment = VerticalAlignment.Bottom, Background = B(HeaderDark), Visibility = active ? Visibility.Visible : Visibility.Collapsed };

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(14, 8, 14, 8) };
            if (renamingId == s.Id)
            {
                var tb = new TextBox
                {
                    Style = (Style)FindResource("Field"), Text = s.Name, Width = 120, MaxLength = 24,
                    Padding = new Thickness(6, 2, 6, 2), FontSize = 13,
                };
                tb.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
                tb.KeyDown += (_, e) =>
                {
                    if (e.Key == Key.Enter) { CommitRename(tb.Text); e.Handled = true; }
                    else if (e.Key == Key.Escape) { CommitRename(null); e.Handled = true; }
                };
                tb.LostFocus += (_, _) => CommitRename(tb.Text);
                row.Children.Add(tb);
            }
            else
            {
                row.Children.Add(new TextBlock
                {
                    Text = s.Name, FontSize = 13, VerticalAlignment = VerticalAlignment.Center,
                    FontWeight = active ? FontWeights.Bold : FontWeights.Normal,
                    Foreground = B(active ? Ink : SubInk),
                });
                int open = s.Rows.Count(r => !r.IsGroup && r.Status != Statuses.Done);
                if (s.Rows.Count > 0)
                    row.Children.Add(new TextBlock
                    {
                        Text = open.ToString(CultureInfo.InvariantCulture), FontSize = 11, Margin = new Thickness(8, 1, 0, 0),
                        Foreground = B(Color.FromRgb(0x7F, 0x7F, 0x7F)), VerticalAlignment = VerticalAlignment.Center, ToolTip = "완료되지 않은 업무 수",
                    });
            }

            var g = new Grid();
            g.Children.Add(row);
            g.Children.Add(v.TopLine);
            v.Root = new Border
            {
                Child = g, Background = v.Bg, CornerRadius = new CornerRadius(0, 0, 4, 4),
                BorderThickness = new Thickness(1, 0, 1, 1), Margin = new Thickness(0, 0, 2, 0),
                BorderBrush = active ? B(GridLine) : Brushes.Transparent,
                Cursor = Cursors.Hand, ToolTip = s.Name,
            };
            tabVisuals[s.Id] = v;

            if (active)
                v.Bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(White, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut });
            else
            {
                v.Root.MouseEnter += (_, _) => v.Bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Color.FromArgb(0x14, 0, 0, 0), TimeSpan.FromMilliseconds(110)));
                v.Root.MouseLeave += (_, _) => v.Bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Color.FromArgb(0, 255, 255, 255), TimeSpan.FromMilliseconds(180)));
            }

            v.Root.MouseLeftButtonDown += (_, e) =>
            {
                if (renamingId != null) return;
                dragId = s.Id;
                dragOrigin = e.GetPosition(null);
                if (e.ClickCount == 2) { StartRename(s.Id); e.Handled = true; return; }
                ActivateSheet(data.Sheets.IndexOf(s));
            };
            v.Root.MouseRightButtonDown += (_, _) => { if (renamingId == null) ActivateSheet(data.Sheets.IndexOf(s)); };
            v.Root.MouseRightButtonUp += (_, e) => { if (renamingId == null) { ShowTabMenu(s); e.Handled = true; } };
            return v.Root;
        }

        void StartRename(Guid id)
        {
            int i = data.Sheets.FindIndex(x => x.Id == id);
            if (i < 0) return;
            if (i != data.ActiveSheet) ActivateSheet(i);
            renamingId = id;
            BuildTabs();
        }

        void CommitRename(string? text)
        {
            if (renameCommitting || renamingId == null) return;
            renameCommitting = true;
            var s = data.Sheets.FirstOrDefault(x => x.Id == renamingId);
            if (s != null && !string.IsNullOrWhiteSpace(text)) s.Name = text.Trim();
            renamingId = null;
            BuildTabs();
            SheetTitle.Text = "·  " + Active.Name;
            renameCommitting = false;
        }

        string UniqueName(string name)
        {
            if (data.Sheets.All(s => s.Name != name)) return name;
            for (int k = 2; ; k++)
                if (data.Sheets.All(s => s.Name != $"{name} ({k})")) return $"{name} ({k})";
        }

        /// <summary>"+": copies the open sheet as today's sheet (left of it, newest first like the Excel workbook).</summary>
        void AddSheet_Click(object sender, RoutedEventArgs e)
        {
            CommitEdit();
            var copy = Active.CopyAs(UniqueName(TaskSheetState.TodayName()));
            int at = data.ActiveSheet;
            data.Sheets.Insert(at, copy);
            data.ActiveSheet = at + 1;   // so ActivateSheet sees a change and slides
            ActivateSheet(at);
            if (copy.Rows.Count > 0)
                ShowToast($"'{copy.Name}' 시트를 만들었어요. 이제부터 상태가 바뀐 업무에 ● 표시가 붙어요.");
        }

        void CopySheet(TaskSheet s)
        {
            CommitEdit();
            var c = s.CopyAs(UniqueName(s.Name + " 복사"));
            int at = data.Sheets.IndexOf(s);
            data.Sheets.Insert(at, c);
            data.ActiveSheet = at + 1;
            ActivateSheet(at);
        }

        void AddEmptySheet()
        {
            CommitEdit();
            var ns = new TaskSheet { Name = UniqueName(TaskSheetState.TodayName()) };
            int at = data.ActiveSheet;
            data.Sheets.Insert(at, ns);
            data.ActiveSheet = at + 1;
            ActivateSheet(at);
        }

        void DeleteSheet(TaskSheet s)
        {
            if (data.Sheets.Count <= 1) return;
            int tasks = s.Rows.Count(r => !r.IsGroup);
            string msg = $"'{s.Name}' 시트를 삭제하면 업무 {tasks}개가 모두 사라져요.\n이 작업은 되돌릴 수 없습니다.";
            if (!ConfirmDialog.Show(this, "시트 삭제", msg, "삭제")) return;
            CommitEdit();
            int idx = data.Sheets.IndexOf(s);
            bool wasActive = idx == data.ActiveSheet;
            data.Sheets.RemoveAt(idx);
            if (idx < data.ActiveSheet) data.ActiveSheet--;
            else if (wasActive) data.ActiveSheet = Math.Min(idx, data.Sheets.Count - 1);
            selected = null;
            BuildTabs();
            BuildRows(animate: wasActive);
        }

        void ShowTabMenu(TaskSheet s)
        {
            var menu = NewMenu(TabsPanel);
            menu.Items.Add(MenuEntry("이름 변경", "", () => StartRename(s.Id)));
            menu.Items.Add(MenuEntry("복사", "", () => CopySheet(s)));
            menu.Items.Add(MenuEntry("빈 시트 추가", "", AddEmptySheet));
            menu.Items.Add(Sep());
            menu.Items.Add(MenuEntry(data.Sheets.Count > 1 ? "삭제" : "삭제 (마지막 시트)", "", () => DeleteSheet(s),
                enabled: data.Sheets.Count > 1, c: OverdueColor));
            menu.IsOpen = true;
        }

        // drag to reorder
        void TabsPanel_MouseMove(object sender, MouseEventArgs e)
        {
            if (dragId == null || e.LeftButton != MouseButtonState.Pressed || renamingId != null) return;
            var p = e.GetPosition(null);
            if (Math.Abs(p.X - dragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(p.Y - dragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            var id = dragId.Value;
            dragId = null;
            DragDrop.DoDragDrop(TabsPanel, new DataObject("taskSheetId", id.ToString()), DragDropEffects.Move);
        }

        void TabsPanel_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => dragId = null;

        void TabsPanel_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent("taskSheetId") ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }

        void TabsPanel_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent("taskSheetId") || !Guid.TryParse((string)e.Data.GetData("taskSheetId")!, out var id)) return;
            int from = data.Sheets.FindIndex(x => x.Id == id);
            if (from < 0) return;

            double x = e.GetPosition(TabsPanel).X;
            int to = 0;
            foreach (FrameworkElement child in TabsPanel.Children)
                if (child.TranslatePoint(new Point(child.ActualWidth / 2, 0), TabsPanel).X < x) to++;
            if (from < to) to--;
            if (to == from) return;

            var moving = data.Sheets[from];
            var current = Active;
            data.Sheets.RemoveAt(from);
            data.Sheets.Insert(to, moving);
            data.ActiveSheet = data.Sheets.IndexOf(current);
            BuildTabs();
        }

        void UpdateTabScrollButtons()
        {
            bool over = TabScroll.ScrollableWidth > 0.5;
            TabLeft.Visibility = TabRight.Visibility = over ? Visibility.Visible : Visibility.Collapsed;
            TabLeft.Opacity = TabScroll.HorizontalOffset > 0.5 ? 1 : 0.3;
            TabRight.Opacity = TabScroll.HorizontalOffset < TabScroll.ScrollableWidth - 0.5 ? 1 : 0.3;
        }

        void ScrollTabs(double delta)
        {
            double from = TabScroll.HorizontalOffset;
            double to = Math.Clamp(from + delta, 0, TabScroll.ScrollableWidth);
            var a = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(220)) { EasingFunction = EaseOut };
            a.Completed += (_, _) => BeginAnimation(TabOffsetProperty, null);
            BeginAnimation(TabOffsetProperty, a);
        }

        void TabLeft_Click(object sender, RoutedEventArgs e) => ScrollTabs(-180);
        void TabRight_Click(object sender, RoutedEventArgs e) => ScrollTabs(180);

        void TabScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            ScrollTabs(-e.Delta);
            e.Handled = true;
        }
    }
}
