using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace VolumePop.Services;

/// <summary>
/// Creates the desktop and Start-menu shortcuts (VolumePop.lnk) that point at the running exe and
/// use its embedded app icon — ONLY when the shortcut does not exist yet. Existing shortcuts are
/// never deleted or rewritten, so the desktop icon and the Start-menu pinned entry stay untouched
/// across version updates (the exe keeps the same embedded icon, so they never need changing).
/// Skipped when hosted by dotnet.exe (development runs).
/// </summary>
public static class ShortcutService
{
    private const string ShortcutName = "VolumePop.lnk";
    private const string Description = "VolumePop 音量控制";

    /// <summary>Path of the real VolumePop.exe, or null when running under the dotnet host.</summary>
    public static string? StandaloneExe()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return null;
            if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
            if (string.Equals(Path.GetFileName(exe), "dotnet.exe", StringComparison.OrdinalIgnoreCase)) return null;
            return exe;
        }
        catch
        {
            return null;
        }
    }

    public static string DesktopShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ShortcutName);

    public static string StartMenuShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), ShortcutName);

    /// <summary>
    /// Creates only the shortcuts that are missing. An existing VolumePop.lnk (desktop or Start
    /// menu / pinned) is left byte-for-byte alone: updating the exe in place swaps the icon inside
    /// the executable, and the pinned Start entry or desktop icon must not be disturbed.
    /// Returns true when something was created and settings should be saved.
    /// </summary>
    public static bool Ensure(AppSettings settings)
    {
        var exe = StandaloneExe();
        if (exe == null) return false;
        bool created = false;
        // A half-present pair: only fill in what is absent; never recreate the other one.
        if (!File.Exists(DesktopShortcutPath) && Create(DesktopShortcutPath, exe)) created = true;
        if (!File.Exists(StartMenuShortcutPath) && Create(StartMenuShortcutPath, exe)) created = true;
        if (!created) return false;
        settings.ShortcutsCreated = true;
        settings.ShortcutExe = exe;
        return true;
    }

    /// <summary>
    /// Asks Explorer to re-read the embedded app icon for the existing shortcuts after the exe was
    /// replaced by a newer build. The .lnk files themselves are NOT touched — byte-for-byte intact,
    /// including pinned Start entries — only the stale Shell icon cache is invalidated.
    /// </summary>
    public static void NotifyIconRefresh()
    {
        try
        {
            var exe = StandaloneExe();
            if (exe == null) return;
            SHChangeNotify(0x00002000 /* SHCNE_UPDATEITEM */, 0x0005 /* SHCNF_PATHW */, exe, IntPtr.Zero);
            foreach (var lnk in new[] { DesktopShortcutPath, StartMenuShortcutPath })
                if (File.Exists(lnk))
                    SHChangeNotify(0x00002000, 0x0005, lnk, IntPtr.Zero);
        }
        catch { }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

    private static bool Create(string lnkPath, string exe)
    {
        try
        {
            var dir = Path.GetDirectoryName(lnkPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(lnkPath)) return true; // never overwrite an existing shortcut / pinned entry

            var type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046")); // ShellLink
            if (type == null) return false;
            var link = (IShellLinkW)Activator.CreateInstance(type)!;
            link.SetPath(exe);
            var workDir = Path.GetDirectoryName(exe);
            if (!string.IsNullOrEmpty(workDir)) link.SetWorkingDirectory(workDir);
            link.SetDescription(Description);
            link.SetIconLocation(exe, 0);
            ((IPersistFile)link).Save(lnkPath, false);
            return File.Exists(lnkPath);
        }
        catch
        {
            return false;
        }
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
