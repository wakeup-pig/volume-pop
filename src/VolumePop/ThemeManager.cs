using System.Windows;
using System.Windows.Media;

namespace VolumePop;

/// <summary>
/// Applies the light / dark palette and the Windows accent colour (user theme colour) to the
/// application resources. The app follows the Windows theme: neutral native dark surfaces, the
/// system accent for slider fills / switches / selections, and derived live-meter colours.
/// </summary>
public static class ThemeManager
{
    private static readonly (string Key, string Light, string Dark)[] Palette =
    {
        ("CardBrush",        "#F3F3F3", "#282828"),
        ("InkBrush",         "#191919", "#FFFFFF"),
        ("TrackBrush",       "#A6A6A8", "#9A9A9C"),
        ("PctBrush",         "#111113", "#FFFFFF"),
        ("DividerBrush",     "#E1E1E3", "#3A3A3A"),
        ("LiveBrush",        "#14B82C", "#3EDB57"),
        ("SlotBrush",        "#E7E7EA", "#353535"),
        ("SlotHoverBrush",   "#DEDEE2", "#3D3D3D"),
        ("SlotPressedBrush", "#D6D6DA", "#444444"),
        ("HoverBrush",       "#E4E4E8", "#3A3A3A"),
        ("HoverFaintBrush",  "#14000000", "#14FFFFFF"),
        ("MenuHoverBrush",   "#E6E6E8", "#3A3A3A"),
        ("SubTextBrush",     "#7A7A7E", "#C5C5C5"),
        ("ChipLabelBrush",   "#4A4A4F", "#D0D0D0"),
        ("RadioRingBrush",   "#8A8A90", "#A0A0A0"),
        ("SegmentOnBrush",   "#FFFFFF", "#FFFFFF"), // overwritten with an accent-contrast ink
        ("SetCardBrush",     "#FAFAFA", "#323232"),
        ("SetBorderBrush",   "#E4E4E7", "#444444"),
        ("SetLineBrush",     "#ECECEE", "#3E3E3E"),
        ("SwitchOffBrush",   "#C9C9CD", "#5C5C5C"),
        ("ThumbStrokeBrush", "#66000000", "#66000000"),
        ("OsdBrush",         "#D7D7D7", "#2C2C2C"),
        ("OsdInkBrush",      "#191919", "#FFFFFF"),
        ("OsdTrackBrush",    "#ABABAD", "#9A9A9C"),
        ("OsdFillBrush",     "#0078D4", "#4CC2FF"),
        ("LivePeakBrush",    "#52A3E2", "#8AD6FF"),
        ("LivePeakHeadBrush","#D1E9FA", "#E0F4FF"),
        ("DangerInkBrush",        "#C42B1C", "#FF8B80"),
        ("DangerSoftBrush",       "#16C42B1C", "#26FF8B80"),
        ("DangerSoftHoverBrush",  "#26C42B1C", "#3AFF8B80"),
        ("DangerSoftPressedBrush","#36C42B1C", "#4DFF8B80"),
    };

    public static bool IsDark { get; private set; }

    /// <summary>The accent colour currently applied (light or dark variant).</summary>
    public static Color Accent { get; private set; } = Color.FromRgb(0x00, 0x78, 0xD4);

    /// <summary>
    /// True when the system (taskbar) theme is light: tray glyphs are then drawn dark; in dark
    /// mode they are white. Only the Windows theme decides the colour.
    /// </summary>
    public static bool SystemUsesLightTaskbar()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var v = key?.GetValue("SystemUsesLightTheme");
            if (v is int i) return i != 0;
        }
        catch { }
        return false;
    }

    public static bool SystemPrefersDark()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var v = key?.GetValue("AppsUseLightTheme");
            if (v is int i) return i == 0;
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Windows stores the user's theme colour in the accent palette (8 RGBX entries): index 3 is
    /// the base accent (used in light mode), index 1 the light variant native controls use in dark
    /// mode (e.g. #0078D4 -> #4CC2FF). Falls back to the DWM AccentColor value and a computed tint.
    /// </summary>
    private static (Color Base, Color Light) ReadAccent()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (key?.GetValue("AccentPalette") is byte[] pal && pal.Length >= 32)
            {
                var b = Color.FromRgb(pal[3 * 4], pal[3 * 4 + 1], pal[3 * 4 + 2]);
                var l = Color.FromRgb(pal[1 * 4], pal[1 * 4 + 1], pal[1 * 4 + 2]);
                if (b.R + b.G + b.B > 24 && l.R + l.G + l.B > 24) return (b, l);
            }
        }
        catch { }
        try
        {
            using var dwm = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (dwm?.GetValue("AccentColor") is int v)
            {
                uint u = unchecked((uint)v);
                int r = (int)(u & 0xFF), g = (int)((u >> 8) & 0xFF), bl = (int)((u >> 16) & 0xFF);
                if (r + g + bl > 24)
                {
                    var b = Color.FromRgb((byte)r, (byte)g, (byte)bl);
                    return (b, Mix(b, Colors.White, 0.45));
                }
            }
        }
        catch { }
        var def = Color.FromRgb(0x00, 0x78, 0xD4);
        return (def, Color.FromRgb(0x4C, 0xC2, 0xFF));
    }

    private static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    private static double Luminance(Color c) =>
        (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    public static void Apply()
    {
        IsDark = SystemPrefersDark();
        var res = Application.Current?.Resources;
        if (res == null) return;

        var (baseAccent, lightAccent) = ReadAccent();
        var accent = IsDark ? lightAccent : baseAccent;
        Accent = accent;

        foreach (var (key, light, dark) in Palette)
        {
            var color = (Color)ColorConverter.ConvertFromString(IsDark ? dark : light);
            res[key] = new SolidColorBrush(color);
        }

        // Accent-driven colours: the system accent for controls, its lighter dark-mode variant for
        // the OSD, and two derived tints for the live activity band + its leading head.
        res["AccentBrush"] = new SolidColorBrush(accent);
        res["OsdFillBrush"] = new SolidColorBrush(accent);
        // Soft accent tint behind selected settings nav cells.
        res["AccentSoftBrush"] = new SolidColorBrush(Color.FromArgb(IsDark ? (byte)0x2E : (byte)0x1F, accent.R, accent.G, accent.B));
        // Live peak band: a luminous translucent core plus a wider, faint halo (no white head).
        res["LivePeakBrush"] = new SolidColorBrush(Mix(accent, Colors.White, IsDark ? 0.30 : 0.14));
        var glowBase = Mix(accent, Colors.White, IsDark ? 0.16 : 0.05);
        res["LivePeakGlowBrush"] = new SolidColorBrush(Color.FromArgb(IsDark ? (byte)0x4D : (byte)0x38, glowBase.R, glowBase.G, glowBase.B));
        res["LivePeakHeadBrush"] = new SolidColorBrush(Mix(accent, Colors.White, IsDark ? 0.80 : 0.84));
        res["SegmentOnBrush"] = new SolidColorBrush(Luminance(accent) > 0.62 ? Color.FromRgb(0x17, 0x17, 0x17) : Colors.White);
    }
}
