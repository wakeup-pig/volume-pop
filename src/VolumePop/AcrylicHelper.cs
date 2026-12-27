using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VolumePop;

/// <summary>
/// Native Win11-style acrylic surface for every popup. Captures the screen behind a popup ONCE
/// before it is shown, applies a fast separable box-blur directly on the BGRA pixels (2 passes
/// approximate a Gaussian), blends the theme tint and a 1px inner rim, and caches the frozen
/// ImageBrush by geometry/theme. Zero per-frame cost during open/close animations.
/// </summary>
public static class AcrylicHelper
{
    private const int CapturePad = 22; // extra physical pixels so blur never samples outside the screen

    private static readonly Dictionary<string, (byte[] Buf, int W, int H)> Blurred = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, ImageBrush> Cache = new(StringComparer.Ordinal);

    public static void Apply(Border surface, string tag, Rect rectDip, bool dark, bool compact = false)
    {
        if (rectDip.Width < 8 || rectDip.Height < 8) return;
        try
        {
            double scale = ScaleOf(surface);
            int outW = Math.Max(8, (int)Math.Round(rectDip.Width * scale));
            int outH = Math.Max(8, (int)Math.Round(rectDip.Height * scale));
            int x = (int)Math.Round(rectDip.X * scale) - CapturePad;
            int y = (int)Math.Round(rectDip.Y * scale) - CapturePad;
            string geoKey = $"{tag}|{x}|{y}|{outW}|{outH}";
            if (!Blurred.ContainsKey(geoKey))
            {
                if (CaptureScreen(x, y, outW + CapturePad * 2, outH + CapturePad * 2) is not var (buf, capW, capH))
                    return;
                int radius = Math.Max(3, (int)Math.Round(7 * scale));
                BlurBgra(buf, capW, capH, radius);
                BlurBgra(buf, capW, capH, Math.Max(2, radius / 2));
                var cropped = new byte[outW * outH * 4];
                for (int row = 0; row < outH; row++)
                    Array.Copy(buf, ((row + CapturePad) * capW + CapturePad) * 4,
                               cropped, row * outW * 4, outW * 4);
                if (Blurred.Count > 12) Blurred.Clear();
                Blurred[geoKey] = (cropped, outW, outH);
            }
            surface.Background = TintedBrush(geoKey, dark, compact);
        }
        catch
        {
            surface.SetResourceReference(Border.BackgroundProperty, compact ? "OsdBrush" : "CardBrush");
        }
    }

    /// <summary>Re-blends an already blurred backdrop with a new theme tint (no screen capture,
    /// so it is safe while the popup is already visible).</summary>
    public static void Retint(Border surface, string tag, Rect rectDip, bool dark, bool compact = false)
    {
        if (rectDip.Width < 8 || rectDip.Height < 8) return;
        try
        {
            double scale = ScaleOf(surface);
            int outW = Math.Max(8, (int)Math.Round(rectDip.Width * scale));
            int outH = Math.Max(8, (int)Math.Round(rectDip.Height * scale));
            int x = (int)Math.Round(rectDip.X * scale) - CapturePad;
            int y = (int)Math.Round(rectDip.Y * scale) - CapturePad;
            surface.Background = TintedBrush($"{tag}|{x}|{y}|{outW}|{outH}", dark, compact);
        }
        catch { }
    }

    public static void ClearCache() => Cache.Clear();

    private static ImageBrush TintedBrush(string geoKey, bool dark, bool compact)
    {
        string key = geoKey + (dark ? "|D" : "|L") + (compact ? "|C" : "|F");
        if (Cache.TryGetValue(key, out var cached)) return cached;
        if (!Blurred.TryGetValue(geoKey, out var src)) throw new InvalidOperationException("no backdrop");
        var (buf, outW, outH) = src;

        byte ta = compact ? (byte)0xD6 : (byte)0xDC;
        byte tr = dark ? (compact ? (byte)0x2C : (byte)0x28) : (compact ? (byte)0xF3 : (byte)0xF9);
        int inv = 255 - ta;
        int rimA = dark ? 0x22 : 0xA8;
        var outBuf = new byte[outW * outH * 4];
        for (int row = 0; row < outH; row++)
        for (int col = 0; col < outW; col++)
        {
            int i = (row * outW + col) * 4;
            int b = (buf[i] * inv + tr * ta) / 255;
            int g = (buf[i + 1] * inv + tr * ta) / 255;
            int r = (buf[i + 2] * inv + tr * ta) / 255;
            if (row == 0 || row == outH - 1 || col == 0 || col == outW - 1)
            {
                b = (b * (255 - rimA) + 255 * rimA) / 255;
                g = (g * (255 - rimA) + 255 * rimA) / 255;
                r = (r * (255 - rimA) + 255 * rimA) / 255;
            }
            outBuf[i] = (byte)b;
            outBuf[i + 1] = (byte)g;
            outBuf[i + 2] = (byte)r;
            outBuf[i + 3] = 255;
        }
        var bmp = BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Bgra32, null, outBuf, outW * 4);
        bmp.Freeze();
        var brush = new ImageBrush(bmp) { Stretch = Stretch.Fill };
        brush.Freeze();
        if (Cache.Count > 16) Cache.Clear();
        Cache[key] = brush;
        return brush;
    }

    private static double ScaleOf(Visual visual)
    {
        try
        {
            double s = PresentationSource.FromVisual(visual)?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
            return s > 0.2 && s < 5 ? s : 1.0;
        }
        catch { return 1.0; }
    }

    /// <summary>In-place separable box blur on BGRA32 bytes; two passes approximate a Gaussian.</summary>
    private static void BlurBgra(byte[] buf, int w, int h, int radius)
    {
        if (radius < 1) return;
        var tmp = new byte[buf.Length];
        int win = radius * 2 + 1;
        // horizontal pass
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            int b = 0, g = 0, r = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int i = row + Math.Clamp(k, 0, w - 1) * 4;
                b += buf[i]; g += buf[i + 1]; r += buf[i + 2];
            }
            for (int x = 0; x < w; x++)
            {
                int di = row + x * 4;
                tmp[di] = (byte)(b / win);
                tmp[di + 1] = (byte)(g / win);
                tmp[di + 2] = (byte)(r / win);
                tmp[di + 3] = 255;
                int rem = Math.Clamp(x - radius, 0, w - 1) * 4;
                int add = Math.Clamp(x + radius + 1, 0, w - 1) * 4;
                b += buf[row + add] - buf[row + rem];
                g += buf[row + add + 1] - buf[row + rem + 1];
                r += buf[row + add + 2] - buf[row + rem + 2];
            }
        }
        // vertical pass
        for (int x = 0; x < w; x++)
        {
            int b = 0, g = 0, r = 0;
            for (int k = -radius; k <= radius; k++)
            {
                int i = (Math.Clamp(k, 0, h - 1) * w + x) * 4;
                b += tmp[i]; g += tmp[i + 1]; r += tmp[i + 2];
            }
            for (int y = 0; y < h; y++)
            {
                int di = (y * w + x) * 4;
                buf[di] = (byte)(b / win);
                buf[di + 1] = (byte)(g / win);
                buf[di + 2] = (byte)(r / win);
                buf[di + 3] = 255;
                int rem = Math.Clamp(y - radius, 0, h - 1) * w * 4 + x * 4;
                int add = Math.Clamp(y + radius + 1, 0, h - 1) * w * 4 + x * 4;
                b += tmp[add] - tmp[rem];
                g += tmp[add + 1] - tmp[rem + 1];
                r += tmp[add + 2] - tmp[rem + 2];
            }
        }
    }

    private static (byte[] Buf, int W, int H)? CaptureScreen(int x, int y, int w, int h)
    {
        if (w <= 0 || h <= 0) return null;
        var primary = System.Windows.Forms.Screen.PrimaryScreen;
        if (primary == null) return null;
        int vw = primary.Bounds.Width, vh = primary.Bounds.Height;
        x = Math.Max(0, Math.Min(x, vw - 1));
        y = Math.Max(0, Math.Min(y, vh - 1));
        w = Math.Min(w, vw - x);
        h = Math.Min(h, vh - y);
        if (w <= 0 || h <= 0) return null;

        using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(w, h));
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h),
            System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var buf = new byte[Math.Abs(data.Stride) * h];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            return (buf, w, h);
        }
        finally { bmp.UnlockBits(data); }
    }
}
