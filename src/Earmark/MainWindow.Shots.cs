using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Earmark;

/// <summary>
/// Test remote "shot": saves a picture of Earmark's window, open popups included, to %LOCALAPPDATA%\Earmark\shots,
/// even when other windows cover it (PrintWindow with full content, so the Audible page shows too). For the README.
/// </summary>
public partial class MainWindow
{
    [StructLayout(LayoutKind.Sequential)]
    struct Rect32 { public int Left, Top, Right, Bottom; public int Width => Right - Left; public int Height => Bottom - Top; }

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rect32 rect);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll")] static extern bool EnumThreadWindows(uint threadId, EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out Rect32 value, int size);

    async Task SaveShotAsync(string name)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, 4); // SW_SHOWNOACTIVATE: restore without taking focus
            await Task.Delay(800);
        }
        await Task.Delay(150); // let the last layout pass draw

        // The window as you see it (no invisible resize borders).
        if (DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out var frame, Marshal.SizeOf<Rect32>()) != 0)
            GetWindowRect(hwnd, out frame);

        // This window, then the popups and tooltips over it (Earmark's other top-level windows on this thread).
        var windows = new List<IntPtr> { hwnd };
        EnumThreadWindows(GetCurrentThreadId(), (w, _) =>
        {
            if (w != hwnd && IsWindowVisible(w) && GetWindowRect(w, out var r) && r.Width > 4 && r.Height > 4 &&
                r.Left < frame.Right && r.Right > frame.Left && r.Top < frame.Bottom && r.Bottom > frame.Top)
                windows.Add(w);
            return true;
        }, IntPtr.Zero);

        var picture = new DrawingVisual();
        using (var dc = picture.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, frame.Width, frame.Height));
            foreach (var w in windows)
            {
                if ((w == hwnd ? Capture(w) : RenderPopup(w)) is not { } capture) continue;
                dc.DrawImage(capture.Image, new Rect(capture.Rect.Left - frame.Left, capture.Rect.Top - frame.Top, capture.Rect.Width, capture.Rect.Height));
            }
        }
        var bitmap = new RenderTargetBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(picture);

        string folder = Path.Combine(AppPaths.Root, "shots");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, string.Concat(name.Split(Path.GetInvalidFileNameChars())) + ".png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        await using (var stream = File.Create(file)) encoder.Save(stream);
        PlaybackLog.Write($"remote shot: {file} {frame.Width}x{frame.Height} ({windows.Count} window(s))");
    }

    /// <summary>A popup or tooltip: drawn by WPF itself, so its see-through edges and shadow stay see-through.</summary>
    static (BitmapSource Image, Rect32 Rect)? RenderPopup(IntPtr hwnd)
    {
        if (HwndSource.FromHwnd(hwnd)?.RootVisual is not Visual root || !GetWindowRect(hwnd, out var rect)) return Capture(hwnd);
        var dpi = VisualTreeHelper.GetDpi(root);
        var image = new RenderTargetBitmap(rect.Width, rect.Height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        image.Render(root);
        image.Freeze();
        return (image, rect);
    }

    static (BitmapSource Image, Rect32 Rect)? Capture(IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var rect) || rect.Width <= 0 || rect.Height <= 0) return null;
        IntPtr screen = GetDC(IntPtr.Zero), memory = CreateCompatibleDC(screen), bits = CreateCompatibleBitmap(screen, rect.Width, rect.Height);
        IntPtr old = SelectObject(memory, bits);
        try
        {
            if (!PrintWindow(hwnd, memory, 2 /* PW_RENDERFULLCONTENT */)) return null;
            SelectObject(memory, old);
            var image = Imaging.CreateBitmapSourceFromHBitmap(bits, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return (image, rect);
        }
        finally
        {
            SelectObject(memory, old);
            DeleteObject(bits);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }
}
