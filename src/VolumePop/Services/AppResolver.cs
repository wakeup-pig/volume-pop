using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace VolumePop.Services;

/// <summary>Identity of the application that owns an audio session.</summary>
public sealed class AppIdentity
{
    /// <summary>Stable per-app key (lower-case exe path, or "pid:123" when the path is unreadable).</summary>
    public required string Key { get; init; }
    public required string Name { get; init; }
    /// <summary>Executable to extract the icon from, when its path is readable.</summary>
    public string? IconPath { get; init; }
    /// <summary>Fallback icon source: a top-level window of this process (or of its ancestors).</summary>
    public IntPtr IconHwnd { get; init; }
    /// <summary>True when this process, or an ancestor below explorer, owns a top-level window.</summary>
    public bool HasWindow { get; init; }
    /// <summary>Wallpaper Engine (wallpaper32.exe / wallpaper64.exe) or one of its helpers.</summary>
    public bool IsWallpaper { get; init; }
}

/// <summary>
/// Resolves session PIDs to app names / icons the same way the Windows volume mixer does:
/// the exe path is queried with PROCESS_QUERY_LIMITED_INFORMATION (works for elevated / protected apps
/// such as WeGame, where Process.MainModule fails), the friendly name comes from FileDescription and
/// falls back to "process.exe". Background helper sessions without any window (e.g. a lighting service
/// that parks an idle session on the endpoint) are recognised so the caller can hide them.
/// </summary>
public static class AppResolver
{
    public static ProcessSnapshot Capture() => new();

    public sealed class ProcessSnapshot
    {
        private readonly Dictionary<int, int> _parent = new();
        private readonly Dictionary<int, string> _exeName = new();
        private readonly Dictionary<int, bool> _hasWindow = new();
        private readonly Dictionary<int, IntPtr> _windowIcon = new();
        private readonly Dictionary<int, IntPtr> _anyWindow = new();
        private readonly Dictionary<int, string?> _pathCache = new();
        private bool _windowsEnumerated;

        internal ProcessSnapshot()
        {
            TakeProcessSnapshot();
        }

        public AppIdentity Resolve(int pid)
        {
            EnsureWindows();

            // Walk the ancestor chain (stopping before explorer / services) to know whether the app
            // is visible on the desktop even when the audio session lives in a helper process.
            var chain = new List<int>();
            int cur = pid;
            for (int depth = 0; depth < 8 && cur > 0; depth++)
            {
                if (!_exeName.ContainsKey(cur)) break;
                string procName = _exeName[cur];
                if (IsShell(procName)) break;
                chain.Add(cur);
                if (!_parent.TryGetValue(cur, out int parent) || parent == cur) break;
                cur = parent;
            }

            bool hasWindow = false;
            IntPtr windowIcon = IntPtr.Zero;
            foreach (int p in chain)
            {
                if (_hasWindow.TryGetValue(p, out bool w) && w) hasWindow = true;
                if (windowIcon == IntPtr.Zero && _windowIcon.TryGetValue(p, out IntPtr h)) windowIcon = h;
                if (windowIcon == IntPtr.Zero && _anyWindow.TryGetValue(p, out IntPtr h2)) windowIcon = h2;
            }

            // Prefer the leaf process so helpers such as WeGame's "browser.exe" keep their own
            // identity, but when the leaf is only an embedded helper ("...WebHelper", crashpad,
            // CEF browser host …) present the owning application from the parent chain instead.
            var infos = new List<(string Path, string FileName, string? Desc, string? Product)>();
            foreach (int p in chain)
            {
                string? path = PathOf(p);
                if (path == null) continue;
                string fileName = System.IO.Path.GetFileName(path);
                string? d = null, pr = null;
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(path);
                    d = string.IsNullOrWhiteSpace(vi.FileDescription) ? null : vi.FileDescription.Trim();
                    pr = string.IsNullOrWhiteSpace(vi.ProductName) ? null : vi.ProductName.Trim();
                }
                catch { }
                infos.Add((path, fileName, d, pr));
            }

            string? exePath = null, exeName = null, desc = null, product = null;
            if (infos.Count > 0)
            {
                var pick = infos[0];
                if (IsHelperProcess(pick.FileName, pick.Desc))
                {
                    for (int i = 1; i < infos.Count; i++)
                    {
                        if (IsHelperProcess(infos[i].FileName, infos[i].Desc)) continue;
                        pick = infos[i];
                        if (pick.Desc != null || pick.Product != null) break;
                    }
                }
                exePath = pick.Path;
                exeName = pick.FileName;
                desc = pick.Desc;
                product = pick.Product;
            }
            exeName ??= _exeName.TryGetValue(pid, out var leafName) ? leafName : "app";

            string name;
            if (!string.IsNullOrWhiteSpace(desc)) name = desc!;
            else if (!string.IsNullOrWhiteSpace(product)) name = product!;
            else name = exeName;

            bool isWallpaper =
                exeName.StartsWith("wallpaper", StringComparison.OrdinalIgnoreCase) ||
                (product?.Contains("Wallpaper Engine", StringComparison.OrdinalIgnoreCase) ?? false);

            // Helpers that have no readable exe path and no window: check the process name list.
            if (exePath == null)
            {
                foreach (int p in chain)
                    if (_exeName.TryGetValue(p, out var n) && n.StartsWith("wallpaper", StringComparison.OrdinalIgnoreCase))
                        isWallpaper = true;
            }

            return new AppIdentity
            {
                Key = exePath != null ? exePath.ToLowerInvariant() : "pid:" + pid,
                Name = name,
                IconPath = exePath,
                IconHwnd = windowIcon,
                HasWindow = hasWindow,
                IsWallpaper = isWallpaper
            };
        }

        private static bool IsShell(string exeName) =>
            exeName.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("services.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("wininit.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("smss.exe", StringComparison.OrdinalIgnoreCase) ||
            exeName.Equals("winlogon.exe", StringComparison.OrdinalIgnoreCase);

        /// <summary>Embedded helper executables that should be shown under their parent application.</summary>
        private static bool IsHelperProcess(string exeName, string? description)
        {
            if (description != null && description.Contains("helper", StringComparison.OrdinalIgnoreCase)) return true;
            return exeName.Contains("crashpad", StringComparison.OrdinalIgnoreCase)
                || exeName.Equals("crashreporter.exe", StringComparison.OrdinalIgnoreCase)
                || exeName.Equals("browser.exe", StringComparison.OrdinalIgnoreCase)
                || exeName.Equals("webengineprocess.exe", StringComparison.OrdinalIgnoreCase);
        }

        private void TakeProcessSnapshot()
        {
            IntPtr snap = CreateToolhelp32Snapshot(0x00000002 /* TH32CS_SNAPPROCESS */, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return;
            try
            {
                var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (!Process32FirstW(snap, ref entry)) return;
                do
                {
                    int id = (int)entry.th32ProcessID;
                    _exeName[id] = entry.szExeFile ?? "";
                    _parent[id] = (int)entry.th32ParentProcessID;
                } while (Process32NextW(snap, ref entry));
            }
            catch { }
            finally { CloseHandle(snap); }
        }

        private void EnsureWindows()
        {
            if (_windowsEnumerated) return;
            _windowsEnumerated = true;
            try
            {
                EnumWindows((hWnd, _) =>
                {
                    try
                    {
                        GetWindowThreadProcessId(hWnd, out uint wpid);
                        int p = (int)wpid;
                        if (p <= 0) return true;
                        _hasWindow[p] = true;
                        if (IsWindowVisible(hWnd) && GetWindowTextLengthW(hWnd) > 0)
                        {
                            if (!_windowIcon.ContainsKey(p)) _windowIcon[p] = hWnd;
                        }
                        else if (!_anyWindow.ContainsKey(p))
                        {
                            _anyWindow[p] = hWnd;
                        }
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
        }

        private string? PathOf(int pid)
        {
            if (_pathCache.TryGetValue(pid, out var cached)) return cached;
            string? result = null;
            try
            {
                IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
                if (h != IntPtr.Zero)
                {
                    try
                    {
                        var sb = new StringBuilder(520);
                        int size = sb.Capacity;
                        if (QueryFullProcessImageNameW(h, 0, sb, ref size))
                        {
                            string p = sb.ToString();
                            if (p.Length > 0 && p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
                                result = p;
                        }
                    }
                    finally { CloseHandle(h); }
                }
            }
            catch { }
            _pathCache[pid] = result;
            return result;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
}
