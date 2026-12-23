using System.Windows;
using System.Windows.Media;

namespace VolumePop;

/// <summary>Applies the light / dark palette. The app simply follows the Windows theme.</summary>
public static class ThemeManager
{
    private static readonly (string Key, string Light, string Dark)[] Palette =
    {
        ("CardBrush",        "#F3F3F3", "#2B2B2E"),
        ("InkBrush",         "#191919", "#FFFFFF"),
        ("TrackBrush",       "#A6A6A8", "#8A8A8E"),
        ("PctBrush",         "#111113", "#F5F5F7"),
        ("DividerBrush",     "#E1E1E3", "#3D3D42"),
        ("AccentBrush",      "#1A6FD0", "#4C8DFF"),
        ("LiveBrush",        "#14B82C", "#3EDB57"),
        ("SlotBrush",        "#E7E7EA", "#3A3A3F"),
        ("SlotHoverBrush",   "#DEDEE2", "#45454B"),
        ("SlotPressedBrush", "#D6D6DA", "#505057"),
        ("HoverBrush",       "#E4E4E8", "#3F3F45"),
        ("HoverFaintBrush",  "#14000000", "#1FFFFFFF"),
        ("MenuHoverBrush",   "#E6E6E8", "#3F3F45"),
        ("SubTextBrush",     "#7A7A7E", "#ACACB2"),
        ("ChipLabelBrush",   "#4A4A4F", "#C8C8CE"),
        ("RadioRingBrush",   "#8A8A90", "#8E8E96"),
        ("SegmentOnBrush",   "#FFFFFF", "#FFFFFF"),
        ("SetCardBrush",     "#FAFAFA", "#333338"),
        ("SetBorderBrush",   "#E4E4E7", "#47474D"),
        ("SetLineBrush",     "#ECECEE", "#3E3E44"),
        ("SwitchOffBrush",   "#C9C9CD", "#5E5E64"),
        ("ThumbStrokeBrush", "#66000000", "#66000000"),
        ("OsdBrush",         "#D7D7D7", "#2C2C2E"),
        ("OsdInkBrush",      "#191919", "#FFFFFF"),
        ("OsdTrackBrush",    "#ABABAD", "#66666C"),
        ("OsdFillBrush",     "#2E7CD6", "#5AB4F7"),
        ("LivePeakBrush",    "#4F9BF0", "#82C4FF"),
        ("DangerInkBrush",        "#C42B1C", "#FF8B80"),
        ("DangerSoftBrush",       "#16C42B1C", "#26FF8B80"),
        ("DangerSoftHoverBrush",  "#26C42B1C", "#3AFF8B80"),
        ("DangerSoftPressedBrush","#36C42B1C", "#4DFF8B80"),
    };

    public static bool IsDark { get; private set; }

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

    public static void Apply()
    {
        IsDark = SystemPrefersDark();
        var res = Application.Current?.Resources;
        if (res == null) return;
        foreach (var (key, light, dark) in Palette)
        {
            var color = (Color)ColorConverter.ConvertFromString(IsDark ? dark : light);
            res[key] = new SolidColorBrush(color);
        }
    }
}
