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
        ("CardBrush",        "#F9F9F9", "#282828"),
        ("CardBorderBrush",  "#4A000000", "#26FFFFFF"),
        ("InkBrush",         "#1A1A1A", "#FFFFFF"),
        ("TrackBrush",       "#8A8A8A", "#9A9A9C"),
        ("PctBrush",         "#1A1A1A", "#FFFFFF"),
        ("DividerBrush",     "#E1E1E3", "#24FFFFFF"),
        ("LiveBrush",        "#14B82C", "#3EDB57"),
        ("HoverBrush",       "#E4E4E8", "#1AFFFFFF"),
        ("HoverFaintBrush",  "#14000000", "#14FFFFFF"),
        ("MenuHoverBrush",   "#E6E6E8", "#20FFFFFF"),
        ("SubTextBrush",     "#7A7A7E", "#C5C5C5"),
        ("ChipLabelBrush",   "#4A4A4F", "#D0D0D0"),
        ("RadioRingBrush",   "#8A8A90", "#A0A0A0"),
        ("SegmentOnBrush",   "#FFFFFF", "#FFFFFF"), // overwritten with an accent-contrast ink
        // Native Win11 tiles are translucent over the acrylic surface (~47% white) so the
        // wallpaper softly tints them instead of looking pure white, with a faint 1px stroke.
        ("SetCardBrush",     "#78FFFFFF", "#14FFFFFF"),
        ("SetBorderBrush",   "#24000000", "#12FFFFFF"),
        ("SetLineBrush",     "#14000000", "#12FFFFFF"),
        ("SwitchOffBrush",   "#C9C9CD", "#9A9A9A"),
        ("ThumbStrokeBrush", "#66000000", "#66000000"),
        ("SlotBrush",        "#78FFFFFF", "#14FFFFFF"),
        ("SlotHoverBrush",   "#98FFFFFF", "#20FFFFFF"),
        ("SlotPressedBrush", "#68E8E8E8", "#12FFFFFF"),
        ("OsdBrush",         "#A0FFFFFF", "#14FFFFFF"),
        // Self-drawn surfaces (no DWM backdrop) for the compact pills and the device dropdown.
        // Light: near-white fill, the whole card carries the translucency. Dark: native quick-settings
        // surface (~RGB 42,42,43) with visible 1px strokes, no see-through tint.
        ("OsdSurfaceBrush",  "#F7F7F7",   "#2C2C2E"),
        // Device dropdown: the popup is its own top-level window, so it cannot borrow the card's
        // translucency. It therefore uses the already-composited colours of the device chips it
        // drops out of: SlotBrush (light 47% white / dark 8% white) + SetBorderBrush (1px) over the
        // tinted card. Measured: light fill RGB 242,243,239 stroke 198,199,192; dark fill RGB
        // 60,62,59 stroke 75,75,73. Keeps the 8px radius + hairline so it reads as the same control.
        ("MenuSurfaceBrush", "#F2F3EF",   "#3C3E3B"),
        ("MenuBorderBrush",  "#C6C7C0",   "#4B4B49"),
        ("OsdBorderBrush",   "#E3E3E3",   "#3C3C3E"),
        ("OsdInkBrush",      "#000000",   "#FFFFFF"),
        ("OsdTrackBrush",    "#8A8A8A", "#9A9A9C"),
        ("OsdFillBrush",     "#0067C0", "#4CC2FF"),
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
    private static (Color Base, Color Light, Color Dark1) ReadAccent()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (key?.GetValue("AccentPalette") is byte[] pal && pal.Length >= 32)
            {
                var b = Color.FromRgb(pal[3 * 4], pal[3 * 4 + 1], pal[3 * 4 + 2]);
                var l = Color.FromRgb(pal[1 * 4], pal[1 * 4 + 1], pal[1 * 4 + 2]);
                var d = Color.FromRgb(pal[4 * 4], pal[4 * 4 + 1], pal[4 * 4 + 2]);
                if (b.R + b.G + b.B > 24 && l.R + l.G + l.B > 24 && d.R + d.G + d.B > 24)
                    return (b, l, d);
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
                    return (b, Mix(b, Colors.White, 0.45), Mix(b, Colors.Black, 0.16));
                }
            }
        }
        catch { }
        var def = Color.FromRgb(0x00, 0x78, 0xD4);
        return (def, Color.FromRgb(0x4C, 0xC2, 0xFF), Color.FromRgb(0x00, 0x67, 0xC0));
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

    private static bool _applied;
    private static bool _lastDark;

    private static void Set(ResourceDictionary res, string key, Color color)
    {
        if (res[key] is SolidColorBrush b && b.Color == color) return;
        res[key] = new SolidColorBrush(color);
    }

    public static void Apply()
    {
        bool dark = SystemPrefersDark();
        var res = Application.Current?.Resources;
        if (res == null) return;

        var (baseAccent, lightAccent, dark1Accent) = ReadAccent();
        var accent = dark ? lightAccent : baseAccent;
        // Windows sends bursts of theme broadcasts; skip redundant palette rebuilds entirely.
        if (_applied && dark == _lastDark && accent == Accent) return;
        _applied = true;
        _lastDark = IsDark = dark;
        Accent = accent;

        foreach (var (key, light, darkColor) in Palette)
            Set(res, key, (Color)ColorConverter.ConvertFromString(dark ? darkColor : light));

        // Native Win11 volume flyout uses AccentPalette[4] (e.g. #0067C0) for its slider fill,
        // while the tray wheel OSD uses the base accent (AccentPalette[3] = #0078D4).
        Set(res, "AccentBrush", accent);
        Set(res, "FlyoutFillBrush", IsDark ? lightAccent : dark1Accent);
        // Native wheel OSD uses the base accent (AccentPalette[3]), not the darker flyout fill.
        Set(res, "OsdFillBrush", accent);
        Set(res, "AccentSoftBrush", Color.FromArgb(IsDark ? (byte)0x2E : (byte)0x1F, accent.R, accent.G, accent.B));
        // Live peak band: a luminous translucent core plus a wider, faint halo (no white head).
        Set(res, "LivePeakBrush", Mix(accent, Colors.White, IsDark ? 0.30 : 0.14));
        var glowBase = Mix(accent, Colors.White, IsDark ? 0.16 : 0.05);
        Set(res, "LivePeakGlowBrush", Color.FromArgb(IsDark ? (byte)0x4D : (byte)0x38, glowBase.R, glowBase.G, glowBase.B));
        Set(res, "LivePeakHeadBrush", Mix(accent, Colors.White, IsDark ? 0.80 : 0.84));
        Set(res, "SegmentOnBrush", Luminance(accent) > 0.62 ? Color.FromRgb(0x17, 0x17, 0x17) : Colors.White);
    }
}
