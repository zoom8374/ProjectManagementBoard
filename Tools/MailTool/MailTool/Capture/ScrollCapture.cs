using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MailTool.Capture
{
    /// <summary>
    /// Scroll capture of a screen area (e.g. the body of a web mail in the browser):
    /// <list type="bullet">
    /// <item>auto: turns the mouse wheel over the area, waits for the page to settle, grabs, joins — until the page stops moving;</item>
    /// <item>manual: the user scrolls (slowly); every time the area is still for a moment the frame is grabbed and joined.</item>
    /// </list>
    /// A yellow frame (click-through, so the wheel reaches the browser) marks the area; a small panel outside it shows progress
    /// with 완료 / 취소. Esc or Enter also finishes.
    /// </summary>
    internal static class ScrollCapture
    {
        private const int MaxFrames = 150;

        /// <returns>The joined image, or null when cancelled.</returns>
        public static async Task<PixelFrame?> RunAsync(Int32Rect region, bool auto)
        {
            bool done = false, cancelled = false;

            var frameWin = MakeFrameWindow(region);
            var (panelWin, status) = MakePanel(region, () => done = true, () => cancelled = true);
            try
            {
                await Task.Delay(250);   // let the picker overlay disappear from the screen
                var first = Native.Grab(region);
                var st = new Stitcher(first);
                string? problem = null;

                if (auto)
                {
                    int notches = 1, still = 0;
                    // Keep the pointer inside the area but near its right edge, away from the text (hover effects).
                    int cx = region.X + Math.Max(region.Width - 40, region.Width / 2), cy = region.Y + region.Height / 2;
                    while (!done && !cancelled)
                    {
                        if (Native.IsKeyDown(Native.VK_ESCAPE) || Native.IsKeyDown(Native.VK_RETURN)) break;
                        Native.MoveCursor(cx, cy);
                        Native.Wheel(-notches);
                        var frame = await Settle(region);
                        if (cancelled) break;
                        switch (st.Add(frame))
                        {
                            case Stitcher.Result.Added:
                                still = 0;
                                double perNotch = Math.Max(1, st.LastShift / (double)notches);
                                notches = Math.Clamp((int)(st.LastBand * 0.55 / perNotch), 1, 8);
                                break;
                            case Stitcher.Result.NoChange:
                                if (++still >= 2) done = true;   // the page no longer moves: bottom reached
                                break;
                            case Stitcher.Result.NotFound:
                                problem = "이어붙일 위치를 찾지 못해 여기까지 저장했어요";
                                done = true;
                                break;
                            case Stitcher.Result.Full:
                                problem = "최대 길이에 도달해 여기까지 저장했어요";
                                done = true;
                                break;
                        }
                        status.Text = $"자동 스크롤 중 · {st.Frames}장 · {st.Height:N0}px   Esc 완료";
                        if (st.Frames >= MaxFrames) done = true;
                    }
                }
                else
                {
                    PixelFrame previous = first;
                    status.Text = "메일을 천천히 아래로 스크롤하세요 · 멈출 때마다 이어 붙여요   Esc 완료";
                    while (!done && !cancelled)
                    {
                        await Task.Delay(180);
                        if (Native.IsKeyDown(Native.VK_ESCAPE) || Native.IsKeyDown(Native.VK_RETURN)) break;
                        var frame = Native.Grab(region);
                        bool stable = frame.Px.AsSpan().SequenceEqual(previous.Px);
                        previous = frame;
                        if (!stable) continue;   // still moving
                        switch (st.Add(frame))
                        {
                            case Stitcher.Result.Added:
                                status.Text = $"{st.Frames}장 · {st.Height:N0}px · 계속 스크롤하세요   Esc 완료";
                                break;
                            case Stitcher.Result.NotFound:
                                status.Text = "한 번에 너무 많이 내렸어요 · 조금 위로 올려 주세요";
                                break;
                            case Stitcher.Result.Full:
                                problem = "최대 길이에 도달해 여기까지 저장했어요";
                                done = true;
                                break;
                        }
                        if (st.Frames >= MaxFrames) done = true;
                    }
                }

                if (cancelled) return null;
                if (problem != null) { status.Text = problem; await Task.Delay(1200); }
                return st.Build();
            }
            finally
            {
                frameWin.Close();
                panelWin.Close();
            }
        }

        /// <summary>Grabs once the page has stopped moving (smooth scrolling, images loading).</summary>
        private static async Task<PixelFrame> Settle(Int32Rect r)
        {
            await Task.Delay(260);
            var a = Native.Grab(r);
            for (int i = 0; i < 6; i++)
            {
                await Task.Delay(110);
                var b = Native.Grab(r);
                if (b.Px.AsSpan().SequenceEqual(a.Px)) return b;
                a = b;
            }
            return a;
        }

        /// <summary>A yellow frame just outside the area; mouse input passes through it.</summary>
        private static Window MakeFrameWindow(Int32Rect region)
        {
            const int gap = 2, line = 4;   // pixels
            var border = new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xC0, 0x00)) };
            var w = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = true, ShowActivated = false,
                Content = border, Left = 0, Top = 0, Width = 10, Height = 10,
            };
            Native.MakeClickThrough(w);
            var s = Native.Scale(w);
            border.BorderThickness = new Thickness(line / s.X, line / s.Y, line / s.X, line / s.Y);
            int o = gap + line;
            w.Show();
            Native.PlaceInPixels(w, new Int32Rect(region.X - o, region.Y - o, region.Width + 2 * o, region.Height + 2 * o));
            return w;
        }

        /// <summary>Progress text with 완료 / 취소, placed outside the area (below, above, or to a side).</summary>
        private static (Window, TextBlock) MakePanel(Int32Rect region, Action finish, Action cancel)
        {
            var font = new FontFamily("Malgun Gothic, Segoe UI");
            var status = new TextBlock { Foreground = Brushes.White, FontSize = 13, FontFamily = font, VerticalAlignment = VerticalAlignment.Center, Text = "준비 중…" };
            Button Btn(string text, Color bg, Color fg, Action act)
            {
                var b = new Button
                {
                    Content = text, FontFamily = font, FontSize = 12.5, FontWeight = FontWeights.Bold, Padding = new Thickness(12, 4, 12, 4),
                    Margin = new Thickness(8, 0, 0, 0), Foreground = new SolidColorBrush(fg), Background = new SolidColorBrush(bg),
                    BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand, Focusable = false,
                };
                b.Click += (_, _) => act();
                return b;
            }
            var row = new DockPanel { LastChildFill = true };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(Btn("완료", Color.FromRgb(0xFF, 0xC0, 0x00), Colors.Black, finish));
            buttons.Children.Add(Btn("취소", Color.FromRgb(0x59, 0x59, 0x59), Colors.White, cancel));
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            row.Children.Add(status);

            const double wDip = 560, hDip = 46;
            var w = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
                ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Topmost = true, ShowActivated = false,
                Left = 0, Top = 0, Width = wDip, Height = hDip,
                Content = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x40, 0x40, 0x40)), CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(14, 6, 8, 6), Child = row,
                },
            };
            Native.MakeNoActivate(w);
            var s = Native.Scale(w);
            int pw = (int)Math.Ceiling(wDip * s.X), ph = (int)Math.Ceiling(hDip * s.Y);
            var vs = Native.VirtualScreen;
            const int margin = 14;
            int x = Math.Clamp(region.X, vs.X, vs.X + vs.Width - pw);
            int y;
            if (region.Y + region.Height + margin + ph <= vs.Y + vs.Height) y = region.Y + region.Height + margin;   // below
            else if (region.Y - margin - ph >= vs.Y) y = region.Y - margin - ph;                                    // above
            else
            {   // the area is as tall as the screen: put it beside
                y = Math.Clamp(region.Y + region.Height - ph, vs.Y, vs.Y + vs.Height - ph);
                x = region.X + region.Width + margin + pw <= vs.X + vs.Width ? region.X + region.Width + margin
                    : Math.Max(vs.X, region.X - margin - pw);
            }
            w.Show();
            Native.PlaceInPixels(w, new Int32Rect(x, y, pw, ph));
            return (w, status);
        }
    }
}
