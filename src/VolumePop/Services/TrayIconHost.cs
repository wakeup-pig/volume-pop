using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Drawing = System.Drawing;

namespace VolumePop.Services;

/// <summary>
/// Owns the notification-area icon through Shell_NotifyIcon (v4 callbacks) so left / right /
/// middle clicks arrive directly and the icon + tooltip can be updated with full control.
/// Windows does not forward wheel events to notification icons, so a low-level mouse hook watches
/// for WM_MOUSEWHEEL over our icon and raises <see cref="Wheel"/>. Explorer also forwards a middle
/// click to the tray window only after the button is released; the same hook catches the middle
/// press itself so <see cref="MiddleClick"/> runs on button-down with no hold / dispatch delay.
/// </summary>
public sealed class TrayIconHost : IDisposable
{
    // Callback message id must sit in WM_USER .. 0x7FFF.
    private const int WM_TRAY = 0x0400 + 0x123;

    // NOTIFYICON_VERSION_4 callback events (LOWORD(lParam)).
    private const int NIN_SELECT = 0x0400;
    private const int NIN_KEYSELECT = 0x0401;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_CONTEXTMENU = 0x007B;

    private const uint TrayId = 1;
    private const uint NIM_ADD = 0;
    private const uint NIM_MODIFY = 1;
    private const uint NIM_DELETE = 2;
    private const uint NIM_SETVERSION = 4;
    private const uint NOTIFYICON_VERSION_4 = 4;
    private const uint NIF_MESSAGE = 0x01;
    private const uint NIF_ICON = 0x02;
    private const uint NIF_TIP = 0x04;
    private const uint NIF_SHOWTIP = 0x80;

    private const int WH_MOUSE_LL = 14;
    private const int WM_MOUSEWHEEL = 0x020A;

    public event Action? LeftClick;
    public event Action? RightClick;
    public event Action? MiddleClick;
    public event Action<int>? Wheel;

    /// <summary>Raised with the registered id when a global hotkey fires (WM_HOTKEY).</summary>
    public event Action<int>? HotkeyPressed;

    /// <summary>
    /// Raised when Windows broadcasts a theme / accent colour change (WM_SETTINGCHANGE
    /// "ImmersiveColorSet", WM_DWMCOLORIZATIONCOLORCHANGED, WM_THEMECHANGED). The handler only
    /// marshals to the UI thread; nothing heavy runs inside the window procedure.
    /// </summary>
    public event Action? ThemeChanged;

    /// <summary>Raised with the physical screen point of a real mouse press outside the tray icon and the flyout.</summary>
    public event Action<int, int>? OutsideClick;

    /// <summary>Raised when the notification icon was (re-)registered with Explorer.</summary>
    public event Action? IconAdded;

    /// <summary>True once Explorer accepted the icon (after the first successful add or re-add).</summary>
    public bool IconRegistered => _iconAdded;

    /// <summary>Raised on tray-icon button-down, before focus changes, so rapid clicks are never lost.</summary>
    public event Action? TrayPointerDown;

    /// <summary>Raised on tray-icon right-button-down, so the context menu can ignore its own focus loss.</summary>
    public event Action? TrayRightPointerDown;

    /// <summary>Set by App so the global mouse hook knows the flyout's screen rectangle (physical px).</summary>
    public Func<int, int, bool>? IsInsidePanel;

    private readonly HwndSource _source;
    private readonly IntPtr _hwnd;
    private readonly uint _taskbarCreated;
    private readonly Dispatcher _dispatcher;
    private readonly NativeMethods.HookProc _hookProc;
    private IntPtr _hook;
    // Number of Explorer middle-button reports still expected for a press acted on by the mouse
    // hook (Explorer sends both WM_MBUTTONDOWN and WM_MBUTTONUP, after the button is released).
    private int _middleHookReports;
    private long _lastMiddleTick = long.MinValue / 2;
    private DispatcherTimer? _middleHookReset;
    private uint _pendingModify;          // coalesced NIM_MODIFY flags for this UI turn
    private DispatcherTimer? _modifyTimer;
    private DispatcherTimer? _addRetry;
    private Drawing.Icon _icon;
    private string _tip;
    private bool _disposed;
    private bool _iconAdded;

    public TrayIconHost(string tooltip, Drawing.Icon? icon)
    {
        _icon = icon ?? Drawing.SystemIcons.Application;
        _tip = tooltip;
        _dispatcher = Dispatcher.CurrentDispatcher;

        // A hidden top-level window (not message-only: it must also receive the TaskbarCreated broadcast).
        var p = new HwndSourceParameters("VolumePop.TrayMessageWindow")
        {
            PositionX = 0,
            PositionY = 0,
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = 0,
            ParentWindow = IntPtr.Zero
        };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
        _hwnd = _source.Handle;
        _taskbarCreated = NativeMethods.RegisterWindowMessageW("TaskbarCreated");
        Add();

        _hookProc = MouseHookProc;
        _hook = NativeMethods.SetWindowsHookExW(WH_MOUSE_LL, _hookProc, NativeMethods.GetModuleHandleW(null), 0);
    }

    public void SetIcon(Drawing.Icon? icon)
    {
        if (_disposed || icon == null || ReferenceEquals(icon, _icon)) return;
        _icon = icon;
        QueueModify(NIF_ICON);
    }

    /// <summary>Sets the hover tooltip; an empty string clears it (no tooltip at all).</summary>
    public void SetToolTip(string? tip)
    {
        tip ??= string.Empty;
        if (_disposed || tip == _tip) return;
        _tip = tip;
        QueueModify(NIF_TIP | NIF_SHOWTIP);
    }

    /// <summary>
    /// Applies the volume icon and tooltip in one synchronous NIM_MODIFY. Used on the middle-click
    /// mute and wheel paths, where waiting even 1 ms for a coalescing timer — or sending several
    /// separate notifications — lets Explorer queue the crossed-speaker repaint for hundreds of ms.
    /// </summary>
    public void SetVolumeState(Drawing.Icon? icon, string? tip)
    {
        if (_disposed) return;
        uint flags = 0;
        if (icon != null && !ReferenceEquals(icon, _icon))
        {
            _icon = icon;
            flags |= NIF_ICON;
        }
        tip ??= string.Empty;
        if (tip != _tip)
        {
            _tip = tip;
            flags |= NIF_TIP | NIF_SHOWTIP;
        }
        if (flags == 0) return;
        _modifyTimer?.Stop();
        _pendingModify = 0;
        Modify(flags);
    }

    /// <summary>
    /// Sends at most one NIM_MODIFY per UI turn, merging icon + tooltip updates. Explorer throttles
    /// back-to-back NIM_MODIFY calls for the same icon; a middle-click mute used to fire three of
    /// them (icon, tooltip, then tooltip cleared by the OSD) within ~50 ms and the crossed speaker
    /// could be held back until Explorer's next refresh tick. One merged call paints immediately.
    /// </summary>
    private void QueueModify(uint flags)
    {
        _pendingModify |= flags;
        if (_modifyTimer == null)
        {
            _modifyTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(1)
            };
            _modifyTimer.Tick += (_, _) => FlushModify();
        }
        if (!_modifyTimer.IsEnabled) _modifyTimer.Start();
    }

    private void FlushModify()
    {
        _modifyTimer?.Stop();
        uint flags = _pendingModify;
        _pendingModify = 0;
        if (flags != 0 && !_disposed) Modify(flags);
    }

    private void Add()
    {
        if (_disposed) return;
        // The mouse hook compares the raw cursor point (physical pixels) with Shell_NotifyIconGetRect.
        // The shell can report that rect in virtualised coordinates when the process is not yet
        // per-monitor DPI aware (manifest not applied before the first shell call, e.g. at logon),
        // which made every press fail the "over the icon" test (outside click -> no toggle on
        // the very first clicks). Force awareness first and verify the rect against the real
        // cursor once the icon is in place.
        var data = MakeData(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        if (NativeMethods.Shell_NotifyIconW(NIM_ADD, ref data))
        {
            var ver = data;
            ver.uVersion = NOTIFYICON_VERSION_4;
            ver.uFlags = 0;
            NativeMethods.Shell_NotifyIconW(NIM_SETVERSION, ref ver);
            _addRetry?.Stop();
            if (!_iconAdded)
            {
                _iconAdded = true;
                try { IconAdded?.Invoke(); } catch { }
            }
            return;
        }
        // At logon the taskbar may not be ready yet: retry shortly instead of waiting for the
        // TaskbarCreated broadcast (which can have fired before our window existed).
        if (_addRetry == null)
        {
            _addRetry = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _addRetry.Tick += (_, _) => Add();
        }
        if (!_addRetry.IsEnabled) _addRetry.Start();
    }

    /// <summary>Registers a system-wide hotkey on the hidden tray message window.</summary>
    public bool RegisterHotkey(int id, uint modifiers, uint vk)
    {
        if (_disposed) return false;
        try { return NativeMethods.RegisterHotKey(_hwnd, id, modifiers | 0x4000 /* MOD_NOREPEAT */, vk); }
        catch { return false; }
    }

    public void UnregisterHotkey(int id)
    {
        if (_disposed) return;
        try { NativeMethods.UnregisterHotKey(_hwnd, id); } catch { }
    }

    private void Modify(uint flags)
    {
        var data = MakeData(flags);
        NativeMethods.Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    private NOTIFYICONDATAW MakeData(uint flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = TrayId,
        uFlags = flags,
        uCallbackMessage = WM_TRAY,
        hIcon = _icon.Handle,
        szTip = Truncate(_tip, 127),
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAY)
        {
            int ev = unchecked((ushort)((long)lParam & 0xFFFF));
            switch (ev)
            {
                case NIN_SELECT:
                case NIN_KEYSELECT:
                    LeftClick?.Invoke();
                    handled = true;
                    break;
                case WM_CONTEXTMENU:
                    RightClick?.Invoke();
                    handled = true;
                    break;
                case WM_MBUTTONDOWN:
                case WM_MBUTTONUP:
                    // Explorer forwards middle-button events only after the button is released
                    // (one report for the press and one for the release). The mouse hook already
                    // acted on the press itself — consume those late reports so a single click
                    // never toggles twice. Programmatic input the hook never saw still works.
                    if (Interlocked.Decrement(ref _middleHookReports) >= 0)
                    {
                        handled = true;
                        break;
                    }
                    Interlocked.Exchange(ref _middleHookReports, 0);
                    long now = Environment.TickCount64;
                    if (now - _lastMiddleTick > 250)
                    {
                        _lastMiddleTick = now;
                        try { MiddleClick?.Invoke(); } catch { }
                    }
                    handled = true;
                    break;
            }
        }
        else if (_taskbarCreated != 0 && msg == unchecked((int)_taskbarCreated))
        {
            Add();
        }
        else if (msg == 0x0312 /* WM_HOTKEY */)
        {
            int id = (int)wParam;
            try { HotkeyPressed?.Invoke(id); } catch { }
            handled = true;
        }
        else if (msg == 0x001A /* WM_SETTINGCHANGE */)
        {
            bool relevant = false;
            try
            {
                string? area = lParam != IntPtr.Zero ? Marshal.PtrToStringUni(lParam) : null;
                relevant = area is "ImmersiveColorSet" or "Colorthemes" or "General" or "Color";
            }
            catch { }
            if (relevant) { try { ThemeChanged?.Invoke(); } catch { } }
        }
        else if (msg == 0x031A /* WM_THEMECHANGED */ || msg == 0x0320 /* WM_DWMCOLORIZATIONCOLORCHANGED */)
        {
            try { ThemeChanged?.Invoke(); } catch { }
        }
        return IntPtr.Zero;
    }

    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // A real click outside the icon and flyout must dismiss immediately; Deactivated alone is
        // deliberately deferred to survive the focus steal that precedes a theme-colour change.
        if (nCode >= 0 && !_disposed && (wParam == (IntPtr)0x0201 /* WM_LBUTTONDOWN */
                                      || wParam == (IntPtr)0x0204 /* WM_RBUTTONDOWN */))
        {
            try
            {
                var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                // A single press is over the icon or not — never ask Explorer twice (the icon can
                // move between the two queries, e.g. while the tray is rearranging at logon).
                bool overIcon = IsOverIcon(info.pt);
                if (overIcon)
                {
                    if (wParam == (IntPtr)0x0201) { try { TrayPointerDown?.Invoke(); } catch { } }
                    else if (wParam == (IntPtr)0x0204) { try { TrayRightPointerDown?.Invoke(); } catch { } }
                }
                // Any real click outside the icon and flyout dismisses immediately, EXCEPT clicks
                // inside Windows Settings / theme tools: those go through Deactivated's deferred
                // close so the theme broadcast can cancel it and keep the flyout open.
                if (!overIcon && IsInsidePanel?.Invoke(info.pt.X, info.pt.Y) != true
                    && !IsSettingsOrThemeWindow(info.pt))
                {
                    Diag.Log($"hook outside ({info.pt.X},{info.pt.Y})");
                    var handler = OutsideClick;
                    if (handler != null)
                    {
                        int px = info.pt.X, py = info.pt.Y;
                        _dispatcher.BeginInvoke(new Action(() => { if (!_disposed) handler(px, py); }));
                    }
                }
            }
            catch { }
        }
        if (nCode >= 0 && !_disposed && wParam == (IntPtr)WM_MBUTTONDOWN)
        {
            // A middle press on the tray icon. Run the action right here in the hook callback:
            // the button is still down and the taskbar has not processed anything yet, so the
            // mute write (and the tray glyph swap) start immediately — no hold time and no wait
            // for Explorer's post-release callback. The real press is passed through untouched;
            // Explorer's report of it arrives later and is ignored via _middleHookReports.
            try
            {
                var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                if (IsOverIcon(info.pt))
                {
                    Interlocked.Exchange(ref _middleHookReports, 2);
                    _lastMiddleTick = Environment.TickCount64;
                    // Safety net: if Explorer forwards fewer than two reports (e.g. the middle
                    // button was re-mapped while held), clear the count after 2 s so the next
                    // programmatic middle press is not lost.
                    if (_middleHookReset == null)
                    {
                        _middleHookReset = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
                        {
                            Interval = TimeSpan.FromMilliseconds(2000)
                        };
                        _middleHookReset.Tick += (_, _) =>
                        {
                            _middleHookReset?.Stop();
                            Interlocked.Exchange(ref _middleHookReports, 0);
                        };
                    }
                    _middleHookReset.Stop();
                    _middleHookReset.Start();

                    var handler = MiddleClick;
                    if (handler != null) handler();
                }
            }
            catch { Interlocked.Exchange(ref _middleHookReports, 0); }
        }
        if (nCode >= 0 && !_disposed && wParam == (IntPtr)WM_MOUSEWHEEL)
        {
            try
            {
                var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                int delta = unchecked((short)((info.mouseData >> 16) & 0xFFFF));
                if (delta != 0 && IsOverIcon(info.pt))
                {
                    var handler = Wheel;
                    if (handler != null)
                    {
                        // Never do audio / UI work inside the hook callback: hand it to the UI thread.
                        _dispatcher.BeginInvoke(new Action(() => { if (!_disposed) handler(delta); }));
                    }
                }
            }
            catch { }
        }
        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>
    /// Horizontal centre of the tray icon in physical screen pixels (null when the icon is not in the
    /// notification area right now, e.g. inside the overflow flyout).
    /// </summary>
    public double? IconCenterX()
    {
        if (_disposed) return null;
        try
        {
            var id = new NativeMethods.NOTIFYICONIDENTIFIER
            {
                cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONIDENTIFIER>(),
                hWnd = _hwnd,
                uID = TrayId
            };
            if (NativeMethods.Shell_NotifyIconGetRect(ref id, out var r) != 0) return null;
            return (r.left + r.right) / 2.0;
        }
        catch { return null; }
    }

    private static bool IsSettingsOrThemeWindow(NativeMethods.POINT pt)
    {
        try
        {
            var h = NativeMethods.WindowFromPoint(pt);
            if (h == IntPtr.Zero) return false;
            h = NativeMethods.GetAncestor(h, 2 /* GA_ROOT */);
            var cls = new StringBuilder(128);
            NativeMethods.GetClassNameW(h, cls, cls.Capacity);
            string clsName = cls.ToString();
            if (clsName is "ApplicationFrameWindow" or "CabinetWClass" or "Windows.UI.Core.CoreWindow")
                return true;
            // Only dialog-class windows can be the classic control / rundll32 theme tools: looking
            // the process up for every other class (a fullscreen game's window above all) can
            // stall this hook callback inside a protected process.
            if (clsName != "#32770") return false;
            NativeMethods.GetWindowThreadProcessId(h, out uint pid);
            if (pid != 0)
            {
                string name = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName;
                if (name is "SystemSettings" or "control" or "rundll32" or "ShellExperienceHost")
                    return true;
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>True when the physical screen point lies on this tray icon.</summary>
    public bool IsPointOverIcon(int x, int y)
        => !_disposed && IsOverIcon(new NativeMethods.POINT { X = x, Y = y });

    private bool IsOverIcon(NativeMethods.POINT pt)
    {
        var id = new NativeMethods.NOTIFYICONIDENTIFIER
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONIDENTIFIER>(),
            hWnd = _hwnd,
            uID = TrayId
        };
        if (NativeMethods.Shell_NotifyIconGetRect(ref id, out var r) != 0) return false;
        if (pt.X >= r.left && pt.X < r.right && pt.Y >= r.top && pt.Y < r.bottom) return true;
        // Normally the rect is physical pixels (the process is per-monitor DPI aware). Should the
        // shell hand back a DPI-virtualised rect (rare: cached while the process was not yet
        // aware), every press would look "outside the icon" and the first clicks after start would
        // do nothing. Fall back to the OS hit-test: the cursor is over our icon when the window
        // under it is not the taskbar itself (Explorer's icon WindowFromPoint is the hidden
        // "SysPixels"/icon host, never a Shell_TrayWnd child we could mistake for our own UI).
        try
        {
            var h = WindowFromPoint(pt);
            if (h == IntPtr.Zero) return false;
            var cls = new StringBuilder(128);
            GetClassNameW(h, cls, cls.Capacity);
            string name = cls.ToString();
            // Explorer's tray icon windows: SysPixels / SysListView32 (overflow) / TrayNotifyWnd
            // hosts the icons; anything that belongs to VolumePop itself is handled elsewhere.
            if (name.StartsWith("SysPixels", StringComparison.OrdinalIgnoreCase) ||
                name.IndexOf("NotifyIcon", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var root = GetAncestor(h, 2);
                var rcls = new StringBuilder(128);
                GetClassNameW(root, rcls, rcls.Capacity);
                if (!rcls.ToString().StartsWith("VolumePop", StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch { }
        return false;
    }

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativeMethods.POINT pt);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _addRetry?.Stop();
            _middleHookReset?.Stop();
            _modifyTimer?.Stop();
            _pendingModify = 0;
            if (_hook != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
        catch { }
        try
        {
            var data = MakeData(0);
            NativeMethods.Shell_NotifyIconW(NIM_DELETE, ref data);
        }
        catch { }
        try
        {
            _source.RemoveHook(WndProc);
            _source.Dispose();
        }
        catch { }
    }

    /* ================= Win32 ================= */

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct NOTIFYICONIDENTIFIER
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uID;
            public Guid guidItem;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int left, top, right, bottom; }

        public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

        [DllImport("shell32.dll")]
        public static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER id, out RECT iconLocation);

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern uint RegisterWindowMessageW(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookExW(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandleW(string? lpModuleName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    }
}
