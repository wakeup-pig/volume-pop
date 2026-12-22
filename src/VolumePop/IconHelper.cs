using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace VolumePop;

internal static class IconHelper
{
    private static readonly Dictionary<int, ImageSource?> Cache = new();

    /// <summary>Extracts the real icon from the process EXE. Returns null when unavailable.</summary>
    public static ImageSource? FromProcess(int pid)
    {
        if (pid <= 0) return null;
        if (Cache.TryGetValue(pid, out var cached)) return cached;

        ImageSource? result = null;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            string? path = null;
            try { path = p.MainModule?.FileName; } catch { }
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path) &&
                path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                using var icon = Drawing.Icon.ExtractAssociatedIcon(path);
                result = FromIcon(icon);
            }
        }
        catch { }

        Cache[pid] = result;
        return result;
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

    public static Drawing.Icon? AppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
                return Drawing.Icon.ExtractAssociatedIcon(exe);
        }
        catch { }
        return null;
    }

    private static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);
    }
}
