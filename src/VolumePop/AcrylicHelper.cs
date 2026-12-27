using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VolumePop;

/// <summary>
/// Native Win11-style acrylic for every popup. Captures the real screen behind a popup BEFORE it
/// is shown (so it never captures itself), applies a strong separable box-blur, blends the theme
/// tint + fine acrylic grain, and caches the frozen ImageBrush while the popup is open. Zero CPU
/// during animations; the cache is dropped on hide so each reopen picks up the current background.
/// </summary>
public static class AcrylicHelper
{
    private const int CapturePad = 24;
    // Blur on a 1/3-resolution buffer and let WPF stretch it back: acrylic has no legible detail
    // anyway, and this cuts the per-open capture+blur cost by ~9x (no visible opening delay).
    private const int BlurDivisor = 3;

    private sealed class Target
    {
        public required Border Surface;
        public required string Tag;
        public required Func<Rect> RectProvider;
        public bool Dark, Compact;
    }

    private static readonly Dictionary<Border, Target> Targets = new();
    private static readonly Dictionary<string, (byte[] Buf, int W, int H)> Blurred = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, ImageBrush> Cache = new(StringComparer.Ordinal);

    public static void Apply(Border surface, string tag, Rect rectDip, bool dark, bool compact = false)
        => Apply(surface, tag, () => rectDip, dark, compact);

    public static void Apply(Border surface, string tag, Func<Rect> rectProvider, bool dark, bool compact = false)
    {
        var t = new Target { Surface = surface, Tag = tag, RectProvider = rectProvider, Dark = dark, Compact = compact };
        Targets[surface] = t;
        if (Update(t) is { } brush) surface.Background = brush;
    }

    public static void Detach(Border surface)
    {
        Targets.Remove(surface);
        // Drop cached backdrops so the next open captures the latest desktop state.
        if (Targets.Count == 0) { Blurred.Clear(); Cache.Clear(); }
    }

    public static void Retint(Border surface, string tag, Rect rectDip, bool dark, bool compact = false)
    {
        if (Targets.TryGetValue(surface, out var t))
        {
            t.Dark = dark;
            t.Compact = compact;
            if (Tint(t, rectDip) is { } brush) surface.Background = brush;
        }
    }

    public static void SetDark(bool dark)
    {
        foreach (var t in Targets.Values)
        {
            if (t.Dark == dark) continue;
            t.Dark = dark;
            if (Tint(t, t.RectProvider()) is { } brush) t.Surface.Background = brush;
        }
    }

    public static void ClearCache() { Blurred.Clear(); Cache.Clear(); }

    private static ImageBrush? Update(Target t)
    {
        try
        {
            var rect = t.RectProvider();
            if (rect.Width < 8 || rect.Height < 8) return null;
            double scale = ScaleOf(t.Surface);
            int outW = Math.Max(8, (int)Math.Round(rect.Width * scale));
            int outH = Math.Max(8, (int)Math.Round(rect.Height * scale));
            int x = (int)Math.Round(rect.X * scale) - CapturePad;
            int y = (int)Math.Round(rect.Y * scale) - CapturePad;
            string geoKey = $"{t.Tag}|{x}|{y}|{outW}|{outH}";
            if (!Blurred.ContainsKey(geoKey))
            {
                int fullW = outW + CapturePad * 2, fullH = outH + CapturePad * 2;
                if (CaptureScreen(x, y, fullW, fullH, BlurDivisor) is not var (buf, capW, capH))
                    return null;
                int radius = Math.Max(2, (int)Math.Round(10 * scale / BlurDivisor));
                BlurBgra(buf, capW, capH, radius);
                BlurBgra(buf, capW, capH, Math.Max(1, radius / 2));
                int pad = Math.Max(1, (int)Math.Round((double)CapturePad / BlurDivisor));
                int cw = Math.Max(1, (int)Math.Ceiling((double)outW / BlurDivisor));
                int ch = Math.Max(1, (int)Math.Ceiling((double)outH / BlurDivisor));
                cw = Math.Min(cw, Math.Max(1, capW - pad * 2));
                ch = Math.Min(ch, Math.Max(1, capH - pad * 2));
                var cropped = new byte[cw * ch * 4];
                for (int row = 0; row < ch; row++)
                    Array.Copy(buf, ((row + pad) * capW + pad) * 4,
                               cropped, row * cw * 4, cw * 4);
                Blurred[geoKey] = (cropped, cw, ch);
            }
            return Tint(t, rect, geoKey);
        }
        catch { return null; }
    }

    private static ImageBrush? Tint(Target t, Rect rect, string? geoKey = null)
    {
        try
        {
            if (rect.Width < 8 || rect.Height < 8) return null;
            double scale = ScaleOf(t.Surface);
            int outW = Math.Max(8, (int)Math.Round(rect.Width * scale));
            int outH = Math.Max(8, (int)Math.Round(rect.Height * scale));
            int x = (int)Math.Round(rect.X * scale) - CapturePad;
            int y = (int)Math.Round(rect.Y * scale) - CapturePad;
            geoKey ??= $"{t.Tag}|{x}|{y}|{outW}|{outH}";
            string key = geoKey + (t.Dark ? "|D" : "|L") + (t.Compact ? "|C" : "|F");
            if (Cache.TryGetValue(key, out var cached)) return cached;
            if (!Blurred.TryGetValue(geoKey, out var src)) return null;
            var (buf, w, h) = src;

            // Native Win11 flyouts: ~78% tint so the wallpaper colour shows through clearly without
            // legible detail; compact OSD / toast ~85% so the readout stays crisp on any wallpaper.
            // No 1px rim blending here — the crisp native border is drawn by the WPF card Border.
            byte ta = t.Dark ? (t.Compact ? (byte)0xD8 : (byte)0xCC)
                             : (t.Compact ? (byte)0xD8 : (byte)0xC8);
            byte tr = t.Dark ? (t.Compact ? (byte)0x2A : (byte)0x28) : (t.Compact ? (byte)0xF8 : (byte)0xF7);
            int inv = 255 - ta;
            int grain = t.Dark ? 2 : 1;
            var outBuf = new byte[w * h * 4];
            for (int row = 0; row < h; row++)
            for (int col = 0; col < w; col++)
            {
                int i = (row * w + col) * 4;
                int n = (((row * 73856093) ^ (col * 19349663)) & 7) - 3;
                outBuf[i] = (byte)Math.Clamp((buf[i] * inv + tr * ta) / 255 + n * grain / 4, 0, 255);
                outBuf[i + 1] = (byte)Math.Clamp((buf[i + 1] * inv + tr * ta) / 255 + n * grain / 4, 0, 255);
                outBuf[i + 2] = (byte)Math.Clamp((buf[i + 2] * inv + tr * ta) / 255 + n * grain / 4, 0, 255);
                outBuf[i + 3] = 255;
            }
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, outBuf, w * 4);
            bmp.Freeze();
            var brush = new ImageBrush(bmp) { Stretch = Stretch.Fill };
            brush.Freeze();
            Cache[key] = brush;
            return brush;
        }
        catch { return null; }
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

    private static void BlurBgra(byte[] buf, int w, int h, int radius)
    {
        var tmp = new byte[buf.Length];
        int win = radius * 2 + 1;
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
                tmp[di] = (byte)(b / win); tmp[di + 1] = (byte)(g / win); tmp[di + 2] = (byte)(r / win); tmp[di + 3] = 255;
                int rem = row + Math.Clamp(x - radius, 0, w - 1) * 4;
                int add = row + Math.Clamp(x + radius + 1, 0, w - 1) * 4;
                b += buf[add] - buf[rem]; g += buf[add + 1] - buf[rem + 1]; r += buf[add + 2] - buf[rem + 2];
            }
        }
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
                buf[di] = (byte)(b / win); buf[di + 1] = (byte)(g / win); buf[di + 2] = (byte)(r / win); buf[di + 3] = 255;
                int rem = Math.Clamp(y - radius, 0, h - 1) * w * 4 + x * 4;
                int add = Math.Clamp(y + radius + 1, 0, h - 1) * w * 4 + x * 4;
                b += tmp[add] - tmp[rem]; g += tmp[add + 1] - tmp[rem + 1]; r += tmp[add + 2] - tmp[rem + 2];
            }
        }
    }

    private static (byte[] Buf, int W, int H)? CaptureScreen(int x, int y, int w, int h, int divisor)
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

        int cw = Math.Max(1, (w + divisor - 1) / divisor);
        int ch = Math.Max(1, (h + divisor - 1) / divisor);
        using var full = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(full))
            g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(w, h));
        using var bmp = new System.Drawing.Bitmap(cw, ch, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
            g.DrawImage(full, new System.Drawing.Rectangle(0, 0, cw, ch),
                        new System.Drawing.Rectangle(0, 0, w, h), System.Drawing.GraphicsUnit.Pixel);
        }
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, cw, ch),
            System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var buf = new byte[Math.Abs(data.Stride) * ch];
            Marshal.Copy(data.Scan0, buf, 0, buf.Length);
            return (buf, cw, ch);
        }
        finally { bmp.UnlockBits(data); }
    }
}
