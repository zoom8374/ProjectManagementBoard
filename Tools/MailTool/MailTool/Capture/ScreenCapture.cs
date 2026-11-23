using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MailTool.Capture
{
    /// <summary>Opaque BGR pixels of a screen area (4 bytes per pixel; the top byte is ignored).</summary>
    internal sealed class PixelFrame
    {
        public PixelFrame(int width, int height, int[] px) { Width = width; Height = height; Px = px; }

        public int Width { get; }
        public int Height { get; }
        public int[] Px { get; }

        public PixelFrame Crop(Int32Rect r)
        {
            var px = new int[r.Width * r.Height];
            for (int y = 0; y < r.Height; y++)
                Array.Copy(Px, (r.Y + y) * Width + r.X, px, y * r.Width, r.Width);
            return new PixelFrame(r.Width, r.Height, px);
        }

        public BitmapSource ToBitmap()
        {
            var b = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgr32, null, Px, Width * 4);
            b.Freeze();
            return b;
        }
    }

    /// <summary>Win32 helpers: GDI screen capture in physical pixels, cursor, mouse wheel, keys and click-through windows.</summary>
    internal static class Native
    {
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
        [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
        [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        private const int SRCCOPY = 0x00CC0020;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
        private static readonly IntPtr HWND_TOPMOST = new(-1);
        private const uint SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx, dy;
            public int mouseData;
            public uint dwFlags, time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint type;   // 0 = mouse
            public MOUSEINPUT mi;
        }

        /// <summary>The whole desktop (all monitors) in physical pixels.</summary>
        public static Int32Rect VirtualScreen => new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

        /// <summary>Copies a rectangle of the screen (physical pixels).</summary>
        public static PixelFrame Grab(Int32Rect r)
        {
            IntPtr screen = GetDC(IntPtr.Zero);
            IntPtr mem = CreateCompatibleDC(screen);
            IntPtr bmp = CreateCompatibleBitmap(screen, r.Width, r.Height);
            IntPtr old = SelectObject(mem, bmp);
            try
            {
                BitBlt(mem, 0, 0, r.Width, r.Height, screen, r.X, r.Y, SRCCOPY);
                SelectObject(mem, old);
                var src = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                var bgr = new FormatConvertedBitmap(src, PixelFormats.Bgr32, null, 0);
                var px = new int[r.Width * r.Height];
                bgr.CopyPixels(px, r.Width * 4, 0);
                for (int i = 0; i < px.Length; i++) px[i] |= unchecked((int)0xFF000000);   // opaque, stable for comparisons
                return new PixelFrame(r.Width, r.Height, px);
            }
            finally
            {
                DeleteObject(bmp);
                DeleteDC(mem);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        public static void MoveCursor(int x, int y) => SetCursorPos(x, y);

        /// <summary>Turns the wheel under the cursor; negative notches scroll down.</summary>
        public static void Wheel(int notches)
        {
            var input = new INPUT { type = 0, mi = new MOUSEINPUT { mouseData = 120 * notches, dwFlags = MOUSEEVENTF_WHEEL } };
            SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
        }

        public static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
        public const int VK_ESCAPE = 0x1B, VK_RETURN = 0x0D;

        /// <summary>Lets mouse input (clicks, the wheel) pass through the window to whatever is below it.</summary>
        public static void MakeClickThrough(Window w)
        {
            var hwnd = new WindowInteropHelper(w).EnsureHandle();
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        }

        public static void MakeNoActivate(Window w)
        {
            var hwnd = new WindowInteropHelper(w).EnsureHandle();
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        }

        /// <summary>Places a window at a rectangle given in physical pixels (WPF's Left/Top are in DIPs).</summary>
        public static void PlaceInPixels(Window w, Int32Rect r)
        {
            var hwnd = new WindowInteropHelper(w).EnsureHandle();
            SetWindowPos(hwnd, HWND_TOPMOST, r.X, r.Y, r.Width, r.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }

        /// <summary>Physical pixels per DIP of a shown window (1.25 at 125 % scaling).</summary>
        public static Vector Scale(Visual v)
        {
            var m = PresentationSource.FromVisual(v)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
            return new Vector(m.M11, m.M22);
        }
    }
}
