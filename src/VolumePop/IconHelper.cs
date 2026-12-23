using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;

namespace VolumePop;

internal static class IconHelper
{
    private static readonly Dictionary<string, ImageSource?> PathCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Extracts the icon of an executable, cached by path.</summary>
    public static ImageSource? FromPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (PathCache.TryGetValue(path, out var cached)) return cached;

        ImageSource? result = null;
        try
        {
            if (System.IO.File.Exists(path))
            {
                using var icon = Drawing.Icon.ExtractAssociatedIcon(path);
                result = FromIcon(icon);
            }
        }
        catch { }
        PathCache[path] = result;
        return result;
    }

    /// <summary>Fallback icon source: ask a window for its icon handle (works across processes).</summary>
    public static ImageSource? FromWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        try
        {
            IntPtr hIcon = IntPtr.Zero;
            foreach (int kind in new[] { 1 /* ICON_BIG */, 0 /* ICON_SMALL */, 2 /* ICON_SMALL2 */ })
            {
                if (NativeMethods.SendMessageTimeout(hwnd, 0x007F /* WM_GETICON */, (IntPtr)kind, IntPtr.Zero, 0x0002, 80, out IntPtr res) != IntPtr.Zero && res != IntPtr.Zero)
                {
                    hIcon = res;
                    break;
                }
            }
            if (hIcon == IntPtr.Zero)
            {
                hIcon = NativeMethods.GetClassLongPtr(hwnd, -14 /* GCLP_HICON */);
                if (hIcon == IntPtr.Zero) hIcon = NativeMethods.GetClassLongPtr(hwnd, -34 /* GCLP_HICONSM */);
            }
            if (hIcon == IntPtr.Zero) return null;

            using var ico = Drawing.Icon.FromHandle(hIcon);
            return FromIcon(ico);
        }
        catch { return null; }
    }

    public static ImageSource? FromIcon(Drawing.Icon? icon)
    {
        using var bmp = icon?.ToBitmap();
        if (bmp == null) return null;
        var hBitmap = bmp.GetHbitmap();
        try
        {
            var src = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally
        {
            NativeMethods.DeleteObject(hBitmap);
        }
    }

    /// <summary>App icon from the embedded multi-size .ico (used for the window).</summary>
    public static Drawing.Icon? AppIcon()
    {
        try
        {
            using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/VolumePop.ico"))?.Stream;
            if (stream != null) return new Drawing.Icon(stream);
        }
        catch { }
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe)) return Drawing.Icon.ExtractAssociatedIcon(exe);
        }
        catch { }
        return null;
    }

    private static readonly Dictionary<string, Drawing.Icon> TrayIcons = new();

    /// <summary>
    /// Tray icon that mirrors the native Windows speaker: mute = speaker with a cross, 0 % = speaker
    /// without arcs, then 1 / 2 / 3 arcs for low (1–33 %), medium (34–66 %) and loud (67–100 %).
    /// Images come from Assets/tray_{dark|light}_{0..3|mute}.ico; dark = white glyph for dark taskbars.
    /// </summary>
    public static Drawing.Icon? TrayIcon(bool lightTaskbar, bool muted, double volumePercent)
    {
        string state = muted ? "mute" : volumePercent >= 67 ? "3" : volumePercent >= 34 ? "2" : volumePercent > 0.5 ? "1" : "0";
        string name = (lightTaskbar ? "tray_light_" : "tray_dark_") + state + ".ico";
        if (TrayIcons.TryGetValue(name, out var cached)) return cached;
        try
        {
            using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/" + name))?.Stream;
            if (stream == null) return null;
            int cx = GetSystemMetrics(SmCxSmIcon);
            int cy = GetSystemMetrics(SmCySmIcon);
            var icon = new Drawing.Icon(stream, new Drawing.Size(cx > 0 ? cx : 16, cy > 0 ? cy : 16));
            TrayIcons[name] = icon;
            return icon;
        }
        catch { return null; }
    }

    private static int GetSystemMetrics(int index) => NativeMethods.GetSystemMetrics(index);

    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;

    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam,
            uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
        public static extern IntPtr GetClassLongPtr(IntPtr hWnd, int nIndex);
    }
}
