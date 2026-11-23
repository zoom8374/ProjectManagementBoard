using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace MailTool.Capture
{
    /// <summary>
    /// Freezes the desktop (a screenshot over all monitors) and lets the user drag a rectangle on it, like Win+Shift+S.
    /// Positions are mapped by the screenshot's own pixel ratio, so the result is exact in screen pixels.
    /// </summary>
    internal static class RegionPicker
    {
        /// <param name="Rect">Selected area in screen pixels.</param>
        /// <param name="Screen">The frozen desktop; its pixel (0,0) is the virtual screen's top-left.</param>
        /// <param name="Origin">Screen position of <paramref name="Screen"/>'s (0,0).</param>
        public sealed record Picked(Int32Rect Rect, PixelFrame Screen, Point Origin)
        {
            public PixelFrame Crop() => Screen.Crop(new Int32Rect(Rect.X - (int)Origin.X, Rect.Y - (int)Origin.Y, Rect.Width, Rect.Height));
        }

        private static readonly Color Accent = Color.FromRgb(0xFF, 0xC0, 0x00);

        public static Picked? Pick(string hint)
        {
            var vs = Native.VirtualScreen;
            var shot = Native.Grab(vs);
            Picked? result = null;

            var canvas = new Canvas { Background = new ImageBrush(shot.ToBitmap()) { Stretch = Stretch.Fill } };
            var full = new RectangleGeometry();
            var hole = new RectangleGeometry();
            var dimGeo = new GeometryGroup { FillRule = FillRule.EvenOdd };
            dimGeo.Children.Add(full);
            dimGeo.Children.Add(hole);
            var dim = new System.Windows.Shapes.Path { Data = dimGeo, Fill = new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)), IsHitTestVisible = false };
            var frame = new Rectangle { Stroke = new SolidColorBrush(Accent), StrokeThickness = 2, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
            var sizeText = new TextBlock { Foreground = Brushes.White, FontSize = 12, FontFamily = new FontFamily("Malgun Gothic, Segoe UI") };
            var sizeBox = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x40, 0x40, 0x40)), CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 3, 8, 3), Child = sizeText, Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            };
            var hintBox = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xEE, 0x40, 0x40, 0x40)), CornerRadius = new CornerRadius(8),
                Padding = new Thickness(16, 9, 16, 9), IsHitTestVisible = false,
                Child = new TextBlock { Text = hint, Foreground = Brushes.White, FontSize = 14, FontFamily = new FontFamily("Malgun Gothic, Segoe UI") },
            };
            canvas.Children.Add(dim);
            canvas.Children.Add(frame);
            canvas.Children.Add(sizeBox);
            canvas.Children.Add(hintBox);

            var win = new Window
            {
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = true,
                Background = Brushes.Black, Content = canvas, Cursor = Cursors.Cross,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, Width = 200, Height = 200,
            };
            win.SourceInitialized += (_, _) => Native.PlaceInPixels(win, vs);

            Point? start = null;
            Rect sel = Rect.Empty;
            double PxX() => canvas.ActualWidth > 0 ? vs.Width / canvas.ActualWidth : 1;
            double PxY() => canvas.ActualHeight > 0 ? vs.Height / canvas.ActualHeight : 1;

            void Layout()
            {
                full.Rect = new Rect(0, 0, canvas.ActualWidth, canvas.ActualHeight);
                hole.Rect = sel.IsEmpty ? Rect.Empty : sel;
                Canvas.SetLeft(hintBox, Math.Max(0, (canvas.ActualWidth - hintBox.ActualWidth) / 2));
                Canvas.SetTop(hintBox, 28);
                if (sel.IsEmpty) { frame.Visibility = sizeBox.Visibility = Visibility.Collapsed; return; }
                frame.Visibility = sizeBox.Visibility = Visibility.Visible;
                Canvas.SetLeft(frame, sel.X - 1); Canvas.SetTop(frame, sel.Y - 1);
                frame.Width = sel.Width + 2; frame.Height = sel.Height + 2;
                sizeText.Text = $"{Math.Round(sel.Width * PxX())} × {Math.Round(sel.Height * PxY())}";
                Canvas.SetLeft(sizeBox, sel.X);
                Canvas.SetTop(sizeBox, sel.Y > 30 ? sel.Y - 28 : sel.Bottom + 6);
            }
            canvas.SizeChanged += (_, _) => Layout();
            hintBox.SizeChanged += (_, _) => Layout();

            canvas.MouseLeftButtonDown += (_, e) =>
            {
                start = e.GetPosition(canvas);
                sel = new Rect(start.Value, start.Value);
                canvas.CaptureMouse();
                Layout();
            };
            canvas.MouseMove += (_, e) =>
            {
                if (start is not { } s) return;
                sel = new Rect(s, e.GetPosition(canvas));
                Layout();
            };
            canvas.MouseLeftButtonUp += (_, _) =>
            {
                if (start == null) return;
                start = null;
                canvas.ReleaseMouseCapture();
                int x = (int)Math.Round(sel.X * PxX()), y = (int)Math.Round(sel.Y * PxY());
                int w = (int)Math.Round(sel.Width * PxX()), h = (int)Math.Round(sel.Height * PxY());
                x = Math.Clamp(x, 0, vs.Width - 1); y = Math.Clamp(y, 0, vs.Height - 1);
                w = Math.Min(w, vs.Width - x); h = Math.Min(h, vs.Height - y);
                if (w < 16 || h < 16) { sel = Rect.Empty; Layout(); return; }   // a click, not a drag
                result = new Picked(new Int32Rect(vs.X + x, vs.Y + y, w, h), shot, new Point(vs.X, vs.Y));
                win.Close();
            };
            canvas.MouseRightButtonUp += (_, _) => win.Close();
            win.KeyDown += (_, e) => { if (e.Key == Key.Escape) win.Close(); };
            win.Loaded += (_, _) => { Native.PlaceInPixels(win, vs); win.Activate(); win.Focus(); Layout(); };

            win.ShowDialog();
            return result;
        }
    }
}
