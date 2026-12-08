using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Path = System.IO.Path;
using System.Windows.Threading;

namespace AttachTool
{
    /// <summary>
    /// The attachment card: a dashed drop zone ("첨부파일 추가") and the list of files already on the NAS. Click the zone (or drop
    /// files on the card) to upload; double-click a row to open the NAS file; the row buttons copy its link or delete it.
    /// Built in code, like the other tools' rows.
    /// </summary>
    public sealed class AttachView : UserControl, IDisposable
    {
        static readonly Color Orange = Dialogs.Orange;
        static readonly Color Line = Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF);
        static bool cacheCleaned;

        readonly AttachState data;
        readonly NasService nas = new();

        readonly RowDefinition zoneRow = new(), listRow = new();
        readonly Grid zone = new();
        readonly SolidColorBrush zoneStroke = new(Line), zoneFill = new(Color.FromArgb(0, Orange.R, Orange.G, Orange.B));
        readonly ScaleTransform iconScale = new(1, 1);
        readonly Viewbox icon = new();
        readonly TextBlock hintMain, hintSub, countText, statusText;
        readonly StackPanel list = new();
        readonly ProgressBar progress;
        readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromSeconds(4) };
        bool busy, hovering;

        public AttachView(AttachState state)
        {
            data = state.Normalize();
            if (!cacheCleaned) { cacheCleaned = true; NasService.CleanOldCache(); }

            FontFamily = new FontFamily("Malgun Gothic, Segoe UI");
            FontSize = 13;
            Foreground = Brushes.White;
            AllowDrop = true;
            Focusable = false;

            // ── header: count + NAS settings
            countText = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold, Opacity = 0.85, VerticalAlignment = VerticalAlignment.Center };
            var settings = IconButton("", "NAS 설정 (주소·ID·비밀번호)", () => Dialogs.NasSettingsDialog(this));
            var header = new Grid { Margin = new Thickness(16, 10, 10, 0) };
            header.Children.Add(countText);
            settings.HorizontalAlignment = HorizontalAlignment.Right;
            header.Children.Add(settings);

            // ── drop zone
            var rect = new Rectangle
            {
                RadiusX = 16, RadiusY = 16, StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 4, 4 },
                Stroke = zoneStroke, Fill = zoneFill, SnapsToDevicePixels = true,
            };
            icon.Child = BuildIcon();
            icon.Stretch = Stretch.Uniform;
            icon.RenderTransform = iconScale;
            icon.RenderTransformOrigin = new Point(0.5, 0.5);
            hintMain = new TextBlock { FontSize = 15, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
            hintSub = new TextBlock
            {
                Text = "클릭하거나 파일을 끌어다 놓으면 NAS에 올라가요", FontSize = 12, Opacity = 0.6, TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(12, 4, 12, 0),
            };
            var hint = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, IsHitTestVisible = false };
            hint.Children.Add(icon);
            hint.Children.Add(hintMain);
            hint.Children.Add(hintSub);

            zone.Margin = new Thickness(12, 8, 12, 8);
            zone.Background = Brushes.Transparent;   // the whole area is clickable
            zone.Cursor = Cursors.Hand;
            zone.Children.Add(rect);
            zone.Children.Add(hint);
            zone.MouseEnter += (_, _) => Hover(true);
            zone.MouseLeave += (_, _) => Hover(false);
            zone.MouseLeftButtonUp += (_, _) => PickFiles();
            zone.ToolTip = "클릭해서 NAS에 올릴 파일 선택";

            // ── file list
            list.Margin = new Thickness(12, 0, 8, 6);
            var scroller = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = list, Focusable = false,
            };

            // ── status line
            statusText = new TextBlock { FontSize = 12, Opacity = 0.8, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            progress = new ProgressBar
            {
                IsIndeterminate = true, Height = 3, Visibility = Visibility.Collapsed, BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Orange), Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Top,
            };
            var status = new Grid { Margin = new Thickness(16, 0, 12, 8), MinHeight = 20 };
            status.Children.Add(statusText);
            var bottom = new Grid();
            bottom.Children.Add(status);
            bottom.Children.Add(progress);

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(zoneRow);
            root.RowDefinitions.Add(listRow);
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Place(root, header, 0); Place(root, zone, 1); Place(root, scroller, 2); Place(root, bottom, 3);
            Content = root;

            // files dropped anywhere on the card
            DragEnter += (_, e) => OnDrag(e, true);
            DragOver += (_, e) => OnDrag(e, true);
            DragLeave += (_, _) => Hover(false);
            Drop += async (_, e) =>
            {
                Hover(false);
                if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) await UploadAsync(paths);
                e.Handled = true;
            };

            statusTimer.Tick += (_, _) => { statusTimer.Stop(); if (!busy) statusText.Text = ""; };

            // text scale: rows created later are scaled one by one from their Loaded event
            AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler((_, e) =>
            {
                if (e.OriginalSource is DependencyObject d) FontScaler.ApplyOne(d, data.FontScale);
            }), handledEventsToo: true);
            Loaded += (_, _) => FontScaler.Apply(this, data.FontScale);

            Refresh(null);
        }

        public AttachState Snapshot() => data;

        public void ChangeFontSize(int step)
        {
            data.FontScale = FontScaler.Clamp(data.FontScale + step * FontScaler.Step);
            FontScaler.Apply(this, data.FontScale);
        }

        public void Dispose() => nas.Dispose();

        static void Place(Grid g, UIElement e, int row) { Grid.SetRow(e, row); g.Children.Add(e); }

        // ───────────────────────── look ─────────────────────────

        /// <summary>The attachment glyph: a document with a folded corner and an arrow pointing up.</summary>
        static FrameworkElement BuildIcon()
        {
            var brush = new SolidColorBrush(Orange);
            System.Windows.Shapes.Path P(string d) => new()
            {
                Data = Geometry.Parse(d), Stroke = brush, StrokeThickness = 2.6, StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Fill = Brushes.Transparent,
            };
            var g = new Grid { Width = 48, Height = 48 };
            g.Children.Add(P("M 10,4 H 26 L 38,16 V 41 A 3,3 0 0 1 35,44 H 10 A 3,3 0 0 1 7,41 V 7 A 3,3 0 0 1 10,4 Z"));
            g.Children.Add(P("M 26,4 V 16 H 38"));
            g.Children.Add(P("M 21.5,38 V 24 M 15,30 L 21.5,23.5 L 28,30"));
            return g;
        }

        void Hover(bool on)
        {
            if (hovering == on) return;
            hovering = on;
            var dur = TimeSpan.FromMilliseconds(180);
            zoneStroke.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(on ? Orange : Line, dur));
            zoneFill.BeginAnimation(SolidColorBrush.ColorProperty,
                new ColorAnimation(Color.FromArgb(on ? (byte)0x22 : (byte)0, Orange.R, Orange.G, Orange.B), dur));
            var scale = new DoubleAnimation(on ? 1.12 : 1, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut },
            };
            iconScale.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
            iconScale.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        }

        void OnDrag(DragEventArgs e, bool over)
        {
            bool files = e.Data.GetDataPresent(DataFormats.FileDrop) && !busy;
            e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
            Hover(files && over);
            e.Handled = true;
        }

        /// <summary>Round flat icon button (Segoe MDL2 glyph) with a hover tint; swallows the press so the row does not see it.</summary>
        static Border IconButton(string glyph, string tip, Action click, Color? hover = null)
        {
            var bg = new SolidColorBrush(Colors.Transparent);
            var tint = hover ?? Color.FromArgb(0x33, 255, 255, 255);
            var b = new Border
            {
                Width = 30, Height = 30, CornerRadius = new CornerRadius(15), Background = bg, Cursor = Cursors.Hand, ToolTip = tip,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13, Opacity = 0.85,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            b.MouseEnter += (_, _) => bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(tint, TimeSpan.FromMilliseconds(120)));
            b.MouseLeave += (_, _) => bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Colors.Transparent, TimeSpan.FromMilliseconds(160)));
            b.MouseLeftButtonDown += (_, e) => { b.CaptureMouse(); e.Handled = true; };
            b.MouseLeftButtonUp += (_, e) =>
            {
                bool inside = b.IsMouseCaptured && b.IsMouseOver;
                b.ReleaseMouseCapture();
                e.Handled = true;
                if (inside) click();
            };
            return b;
        }

        // ───────────────────────── list ─────────────────────────

        /// <summary>Redraws zone layout and rows; the row of <paramref name="newId"/> slides in.</summary>
        void Refresh(Guid? newId)
        {
            bool has = data.Items.Count > 0;
            zoneRow.Height = has ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            listRow.Height = has ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            zone.MinHeight = has ? 86 : 0;
            icon.Width = icon.Height = has ? 34 : 64;
            hintMain.Text = has ? "파일 추가" : "첨부파일 추가";
            hintSub.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
            countText.Text = has ? $"첨부파일 {data.Items.Count}개" : "첨부파일";

            list.Children.Clear();
            foreach (var item in Enumerable.Reverse(data.Items))   // newest first
            {
                var row = BuildRow(item);
                list.Children.Add(row);
                if (item.Id == newId)
                {
                    var shift = new TranslateTransform(0, -10);
                    row.RenderTransform = shift;
                    row.Opacity = 0;
                    var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                    row.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
                    shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
                }
            }
        }

        static Color TypeColor(string ext) => ext switch
        {
            ".xls" or ".xlsx" or ".xlsm" or ".csv" => Color.FromRgb(0x2E, 0x8B, 0x57),
            ".ppt" or ".pptx" => Color.FromRgb(0xD2, 0x69, 0x1E),
            ".doc" or ".docx" or ".hwp" or ".hwpx" or ".txt" => Color.FromRgb(0x44, 0x72, 0xC4),
            ".pdf" => Color.FromRgb(0xC0, 0x39, 0x2B),
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" => Color.FromRgb(0x8E, 0x5B, 0xC2),
            ".zip" or ".7z" or ".rar" => Color.FromRgb(0x7F, 0x7F, 0x7F),
            _ => Color.FromRgb(0x5B, 0x7A, 0x99),
        };

        Border BuildRow(AttachItem item)
        {
            string ext = Path.GetExtension(item.Name).ToLowerInvariant();
            string label = ext.Length > 1 ? ext[1..].ToUpperInvariant() : "FILE";
            if (label.Length > 4) label = label[..4];

            var tile = new Border
            {
                Width = 38, Height = 38, CornerRadius = new CornerRadius(9), Background = new SolidColorBrush(TypeColor(ext)),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = label, FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };

            string when = item.AddedUtc.ToLocalTime().ToString("MM.dd HH:mm", CultureInfo.InvariantCulture);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(11, 0, 6, 0) };
            text.Children.Add(new TextBlock { Text = item.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock
            {
                Text = $"{SizeText(item.Size)} · {when}" + (item.AddedBy.Length > 0 ? $" · {item.AddedBy}" : ""),
                FontSize = 11.5, Opacity = 0.6, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(IconButton("", "링크 복사", () => CopyLink(item)));
            buttons.Children.Add(IconButton("", "NAS에서 삭제", () => _ = DeleteAsync(item), Color.FromArgb(0x66, 0xE0, 0x4B, 0x4B)));

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(text, 1); Grid.SetColumn(buttons, 2);
            grid.Children.Add(tile); grid.Children.Add(text); grid.Children.Add(buttons);

            var bg = new SolidColorBrush(Color.FromArgb(0x14, 255, 255, 255));
            var row = new Border
            {
                Child = grid, Background = bg, CornerRadius = new CornerRadius(11), Padding = new Thickness(9, 7, 6, 7),
                Margin = new Thickness(0, 0, 0, 6), Cursor = Cursors.Hand, ToolTip = "더블클릭하면 NAS의 파일을 열어요",
            };
            row.MouseEnter += (_, _) => bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Color.FromArgb(0x2A, 255, 255, 255), TimeSpan.FromMilliseconds(120)));
            row.MouseLeave += (_, _) => bg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(Color.FromArgb(0x14, 255, 255, 255), TimeSpan.FromMilliseconds(180)));
            row.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2) { _ = OpenAsync(item); e.Handled = true; return; }
                if (busy || dragging || settling) return;
                dragPending = row;
                dragStart = e.GetPosition(list);   // a drag starts once the mouse has moved far enough (see MouseMove)
            };
            row.MouseMove += (_, e) =>
            {
                if (dragPending != row || e.LeftButton != MouseButtonState.Pressed) return;
                var p = e.GetPosition(list);
                if (!dragging)
                {
                    if (Math.Abs(p.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                    BeginDrag(row);
                }
                UpdateDrag(row, p);
            };
            row.MouseLeftButtonUp += (_, _) => { if (dragging && dragRow == row) EndDrag(row, item); dragPending = null; };
            row.LostMouseCapture += (_, _) => { if (dragging && dragRow == row) EndDrag(row, item); };
            row.ToolTip = "드래그해서 순서 변경 · 더블클릭하면 NAS의 파일을 열어요";
            return row;
        }

        // ───────────────────────── reorder (drag a row up / down) ─────────────────────────

        Border? dragPending, dragRow;
        bool dragging, settling;
        Point dragStart;
        List<Border> dragRows = new();
        int dragFrom, dragTo;
        double dragSlot;

        void BeginDrag(Border row)
        {
            dragRows = list.Children.OfType<Border>().ToList();
            dragFrom = dragTo = dragRows.IndexOf(row);
            if (dragFrom < 0 || dragRows.Count < 2) { dragPending = null; return; }
            dragSlot = dragRows[0].ActualHeight + dragRows[0].Margin.Bottom;   // all rows are equally tall
            foreach (var r in dragRows) { r.BeginAnimation(OpacityProperty, null); r.Opacity = 1; r.RenderTransform = new TranslateTransform(); }

            dragging = true;
            dragRow = row;
            Panel.SetZIndex(row, 10);
            row.Opacity = 0.92;
            row.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.45 };
            row.Cursor = Cursors.SizeNS;
            row.CaptureMouse();
        }

        void UpdateDrag(Border row, Point p)
        {
            if (!dragging || dragRow != row) return;
            double dy = Math.Clamp(p.Y - dragStart.Y, -dragFrom * dragSlot, (dragRows.Count - 1 - dragFrom) * dragSlot);
            ((TranslateTransform)row.RenderTransform).Y = dy;

            int to = Math.Clamp((int)Math.Round(dragFrom + dy / dragSlot), 0, dragRows.Count - 1);
            if (to == dragTo) return;
            dragTo = to;
            // the rows the dragged one passes make room for it
            for (int j = 0; j < dragRows.Count; j++)
            {
                if (j == dragFrom) continue;
                double shift = dragFrom < dragTo && j > dragFrom && j <= dragTo ? -dragSlot
                             : dragFrom > dragTo && j >= dragTo && j < dragFrom ? dragSlot : 0;
                ((TranslateTransform)dragRows[j].RenderTransform).BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(shift, TimeSpan.FromMilliseconds(180)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
        }

        void EndDrag(Border row, AttachItem item)
        {
            if (!dragging) return;
            dragging = false;
            settling = true;
            int from = dragFrom, to = dragTo;
            row.ReleaseMouseCapture();

            // glide into the slot, then store the new order
            var glide = new DoubleAnimation((to - from) * dragSlot, TimeSpan.FromMilliseconds(150)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            glide.Completed += (_, _) =>
            {
                if (from != to)
                {
                    // the list shows data.Items newest-first, i.e. reversed: move within the displayed order, then write it back reversed
                    var shown = Enumerable.Reverse(data.Items).ToList();
                    shown.RemoveAt(from);
                    shown.Insert(to, item);
                    shown.Reverse();
                    data.Items.Clear();
                    data.Items.AddRange(shown);
                }
                dragRow = dragPending = null;
                settling = false;
                Refresh(null);
            };
            ((TranslateTransform)row.RenderTransform).BeginAnimation(TranslateTransform.YProperty, glide);
        }

        static string SizeText(long bytes) =>
            bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB"
            : bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0.0} MB"
            : bytes >= 1L << 10 ? $"{bytes / 1024.0:0} KB"
            : $"{bytes} B";

        // ───────────────────────── status ─────────────────────────

        void SetStatus(string text, bool autoClear = true)
        {
            statusText.Text = text;
            statusTimer.Stop();
            if (autoClear) statusTimer.Start();
        }

        void SetBusy(bool on)
        {
            busy = on;
            progress.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            zone.Cursor = on ? Cursors.Wait : Cursors.Hand;
            Cursor = on ? Cursors.AppStarting : null;
        }

        // ───────────────────────── NAS actions ─────────────────────────

        /// <summary>Makes sure the NAS login exists (asking for it the first time) and points the service at <paramref name="forUrl"/>.</summary>
        bool PrepareNas(string forUrl)
        {
            if (!NasSettings.IsConfigured && !Dialogs.NasSettingsDialog(this)) return false;
            if (NasSettings.LoadCredential() is not { } c) return false;
            nas.SetCredential(c.User, c.Password);
            nas.Configure(forUrl);
            return true;
        }

        void PickFiles()
        {
            if (busy) return;
            var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "NAS에 올릴 파일 선택" };
            if (dlg.ShowDialog(Window.GetWindow(this)) == true) _ = UploadAsync(dlg.FileNames);
        }

        async Task UploadAsync(string[] paths)
        {
            if (busy) return;
            var files = paths.Where(File.Exists).ToList();
            if (files.Count == 0)
            {
                if (paths.Length > 0) SetStatus("폴더는 올릴 수 없어요. 파일을 선택하세요.");
                return;
            }

            string folder = NasSettings.LoadUploadUrl();
            if (folder.Length == 0 && !Dialogs.NasSettingsDialog(this)) return;
            folder = NasSettings.LoadUploadUrl();
            if (folder.Length == 0 || !PrepareNas(folder)) return;

            SetBusy(true);
            int ok = 0;
            try
            {
                for (int i = 0; i < files.Count; i++)
                {
                    string path = files[i], name = Path.GetFileName(path);
                    SetStatus($"업로드 중 ({i + 1}/{files.Count}) · {name}", autoClear: false);

                    string unique = await nas.UniqueNameAsync(folder, name);   // never overwrites someone else's file
                    string remote = folder + Uri.EscapeDataString(unique);
                    await nas.UploadAsync(remote, path);

                    var item = new AttachItem { Name = unique, Url = remote, Size = new FileInfo(path).Length, AddedBy = Environment.UserName };
                    data.Items.Add(item);
                    ok++;
                    Refresh(item.Id);
                }
                SetStatus($"{ok}개 파일을 NAS에 올렸어요");
            }
            catch (Exception ex)
            {
                SetStatus(ok > 0 ? $"{ok}개 올린 뒤 중단됐어요" : "업로드하지 못했어요");
                Dialogs.Info(this, "업로드 오류", ex.Message);
            }
            finally { SetBusy(false); }
        }

        async Task OpenAsync(AttachItem item)
        {
            if (busy) return;
            if (!PrepareNas(item.Url)) return;
            SetBusy(true);
            SetStatus($"여는 중 · {item.Name}", autoClear: false);
            try
            {
                await nas.OpenAsync(item.Url);
                SetStatus($"{item.Name} 열기 완료");
            }
            catch (Exception ex)
            {
                SetStatus("열지 못했어요");
                Dialogs.Info(this, "열기 오류", ex.Message);
            }
            finally { SetBusy(false); }
        }

        async Task DeleteAsync(AttachItem item)
        {
            if (busy) return;
            if (!Dialogs.Confirm(this, "첨부파일 삭제", $"‘{item.Name}’ 파일을 NAS에서 삭제할까요?\n삭제하면 되돌릴 수 없어요.", "삭제")) return;
            if (!PrepareNas(item.Url)) return;

            SetBusy(true);
            SetStatus($"삭제 중 · {item.Name}", autoClear: false);
            try
            {
                await nas.DeleteAsync(item.Url);
                data.Items.Remove(item);
                Refresh(null);
                SetStatus($"{item.Name} 삭제 완료");
            }
            catch (Exception ex)
            {
                SetStatus("삭제하지 못했어요");
                // the file may be unreachable for good (moved, no permission): let the user at least drop the reference
                if (Dialogs.Confirm(this, "NAS에서 삭제하지 못했어요", ex.Message + "\n\n목록에서만 제거할까요? (NAS의 파일은 그대로 남아요)", "목록에서 제거"))
                {
                    data.Items.Remove(item);
                    Refresh(null);
                }
            }
            finally { SetBusy(false); }
        }

        void CopyLink(AttachItem item)
        {
            try
            {
                Clipboard.SetText(item.Url);
                SetStatus("링크를 복사했어요");
            }
            catch (Exception ex) { SetStatus("복사하지 못했어요: " + ex.Message); }
        }
    }
}
