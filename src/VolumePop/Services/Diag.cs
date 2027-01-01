using System.IO;

namespace VolumePop.Services;

/// <summary>
/// Opt-in file log for field diagnosis (outside-click dismissal timing in particular).
/// Writes only while a file named "VolumePop.diag" sits next to the executable, so shipped
/// builds stay completely silent; creating or deleting the marker switches it on / off.
/// </summary>
public static class Diag
{
    private static readonly bool Enabled = Probe();
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "VolumePop-diag.log");
    private static readonly object Gate = new();

    private static bool Probe()
    {
        try { return File.Exists(Path.Combine(AppContext.BaseDirectory, "VolumePop.diag")); }
        catch { return false; }
    }

    /// <summary>True in diagnostic builds (marker file present); gates test-only overrides too.</summary>
    public static bool Active => Enabled;

    public static void Log(string message)
    {
        if (!Enabled) return;
        try
        {
            lock (Gate)
                File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}\r\n");
        }
        catch { }
    }
}
