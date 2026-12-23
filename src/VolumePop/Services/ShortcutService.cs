using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace VolumePop.Services;

/// <summary>
/// Creates the desktop and Start-menu shortcuts (VolumePop.lnk) that point at the running exe and
/// use its embedded app icon. Runs once on first launch, and again whenever the exe path changes
/// (e.g. the user moves to a new release). Skipped when hosted by dotnet.exe (development runs).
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

    /// <summary>Creates both shortcuts when missing for this exe. Returns true if settings changed.</summary>
    public static bool Ensure(AppSettings settings)
    {
        var exe = StandaloneExe();
        if (exe == null) return false;
        bool sameExe = string.Equals(settings.ShortcutExe, exe, StringComparison.OrdinalIgnoreCase);
        if (settings.ShortcutsCreated && sameExe) return false;
        if (!CreateBoth(exe)) return false;
        settings.ShortcutsCreated = true;
        settings.ShortcutExe = exe;
        return true;
    }

    private static bool CreateBoth(string exe)
    {
        bool desktop = Create(DesktopShortcutPath, exe);
        bool startMenu = Create(StartMenuShortcutPath, exe);
        return desktop && startMenu;
    }

    private static bool Create(string lnkPath, string exe)
    {
        try
        {
            var dir = Path.GetDirectoryName(lnkPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(lnkPath)) File.Delete(lnkPath);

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
