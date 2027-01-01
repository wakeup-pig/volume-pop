using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace VolumePop;

/// <summary>
/// Real-time Windows 11 acrylic surface backed by the DWM compositor (the same blurred backdrop
/// Windows uses for its own flyouts). Implemented as a tiny click-through raw Win32 popup: DWM
/// paints the acrylic, the rounded corners and the native drop shadow, and keeps the blur live on
/// every frame at zero application CPU — so it always shows the actual content behind the popup
/// (including native flyouts that opened first) instead of a frozen screen capture.
///
/// The large acrylic surfaces (main flyout, tray context menu) keep their existing WPF window
/// (content, border, animations, hit-testing) with a transparent card background and place one
/// of these surfaces directly underneath the card. The compact pills (volume OSD, device-switch
/// toast, device dropdown) draw their own light translucent surface + short soft shadow instead,
/// because DWM's acrylic drop shadow is far too large for them.
/// Because the surface HWND is sized exactly to the rounded card, DWM's native shadow appears
/// around the card without any WPF shadow effect.
/// </summary>
public sealed class AcrylicBackdrop : IDisposable
{
    private const string ClassName = "VolumePop.AcrylicBackdrop";

    private const int WmEraseBkgnd = 0x0014;
    private const int WmPaint = 0x000F;
    private const int WmNcHitTest = 0x0084;
    private const int WmMouseActivate = 0x0021;

    private const int WcaAccentPolicy = 19;
    private const int AccentEnableAcrylicBlurBehind = 4;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;
    private const int DwmwaBorderColor = 34;
    private const uint DwmColorNone = 0xFFFFFFFE;

    private const int SwShowNoActivate = 4;
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExTopMost = 0x00000008L;
    private const long WsExNoActivate = 0x08000000L;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly List<AcrylicBackdrop> Live = new();
    private static WndProcDelegate? _wndProc;
    private static bool _classRegistered;
    private static bool _dark = ThemeManager.IsDark;

    private IntPtr _hwnd;
    private bool _visible;
    private bool _tintApplied;
    private bool _appliedDark;
    private int _x, _y, _w, _h;
    // Guards the position state + SetWindowPos: since v1.2.2 the entrance backdrop is tracked
    // from a dedicated thread while the UI thread can still call ShowAt / MoveTo.
    private readonly object _moveLock = new();

    public bool IsVisible => _visible;

    /// <summary>Re-tints every live acrylic surface after a Windows light / dark theme switch.</summary>
    public static void SetDark(bool dark)
    {
        if (_dark == dark) return;
        _dark = dark;
        foreach (var b in Live) b.ApplyTint();
    }

    /// <summary>
    /// Shows (or moves) the acrylic surface under <paramref name="rectDip"/>. <paramref name="scaleX"/>
    /// / <paramref name="scaleY"/> convert the WPF DIP rectangle into physical screen pixels.
    /// </summary>
    public void ShowAt(Rect rectDip, double scaleX = 1.0, double scaleY = 1.0)
    {
        EnsureWindow();
        ApplyTint();
        _visible = true;
        lock (_moveLock) MoveToCore(rectDip, scaleX, scaleY, show: true);
    }

    public void MoveTo(Rect rectDip, double scaleX = 1.0, double scaleY = 1.0)
    {
        if (_hwnd == IntPtr.Zero || !_visible) return;
        lock (_moveLock) MoveToCore(rectDip, scaleX, scaleY, show: false);
    }

    public void Hide()
    {
        if (!_visible) return;
        _visible = false;
        if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, 0);
    }

    /// <summary>Brings this surface to the top of the topmost band (call before raising its content).</summary>
    public void Raise()
    {
        if (_hwnd == IntPtr.Zero || !_visible) return;
        SetWindowPos(_hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    /// <summary>
    /// Inserts this surface directly BELOW <paramref name="hwndBelow"/> in the z-order. Used for
    /// popups: an owned popup always travels together with its owner when raised, so instead of
    /// raising the popup over the surface we slot the surface right under the popup (above the
    /// main window underneath it).
    /// </summary>
    public void PlaceBelow(IntPtr hwndBelow)
    {
        if (_hwnd == IntPtr.Zero || !_visible || hwndBelow == IntPtr.Zero) return;
        SetWindowPos(_hwnd, hwndBelow, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    /// <summary>Raises a WPF content window above the acrylic surfaces without activating it.</summary>
    public static void RaiseContent(Window content)
    {
        try { RaiseHwnd(new WindowInteropHelper(content).Handle); }
        catch { }
    }

    /// <summary>Raises any top-level window (e.g. the device-menu popup) to the top of the topmost band.</summary>
    public static void RaiseHwnd(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero) SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    public void Dispose()
    {
        Live.Remove(this);
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        _visible = false;
    }

    private void MoveToCore(Rect r, double sx, double sy, bool show)
    {
        int x = (int)Math.Round(r.X * sx);
        int y = (int)Math.Round(r.Y * sy);
        int w = Math.Max(1, (int)Math.Round(r.Width * sx));
        int h = Math.Max(1, (int)Math.Round(r.Height * sy));
        bool changed = x != _x || y != _y || w != _w || h != _h;
        if (changed || show)
        {
            uint flags = SwpNoActivate;
            if (!show) flags |= SwpNoZOrder;
            SetWindowPos(_hwnd, show ? HwndTopmost : IntPtr.Zero, x, y, w, h, flags);
            _x = x; _y = y; _w = w; _h = h;
        }
        if (show) ShowWindow(_hwnd, SwShowNoActivate);
    }

    private void EnsureWindow()
    {
        if (_hwnd != IntPtr.Zero) return;
        EnsureClass();
        long ex = WsExToolWindow | WsExTopMost | WsExNoActivate | WsExTransparent;
        _hwnd = CreateWindowExW((int)ex, ClassName, "VolumePop", unchecked((int)0x80000000) /* WS_POPUP */,
            0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        Live.Add(this);
    }

    private void ApplyTint()
    {
        if (_hwnd == IntPtr.Zero) return;
        // The tint only changes with the light / dark theme: skip the re-apply on every show so
        // opening the flyout never pays for redundant composition attribute calls.
        if (_tintApplied && _appliedDark == _dark) return;
        _tintApplied = true;
        _appliedDark = _dark;
        // Calibrated against the native Win11 surfaces: large flyouts read like the real acrylic
        // (v1.0.5's 78% snapshot looked washed out), while the wallpaper hue still tints through.
        uint tint = _dark ? 0xD8242424u : 0xDEF5F5F5u;

        var policy = new AccentPolicy
        {
            AccentState = AccentEnableAcrylicBlurBehind,
            AccentFlags = 0,
            GradientColor = tint,
            AnimationId = 0
        };
        int size = Marshal.SizeOf<AccentPolicy>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new WindowCompositionAttributeData { Attribute = WcaAccentPolicy, Data = ptr, SizeOfData = size };
            SetWindowCompositionAttribute(_hwnd, ref data);
        }
        finally { Marshal.FreeHGlobal(ptr); }

        int round = DwmwcpRound;
        DwmSetWindowAttribute(_hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
        // Suppress DWM's own dark rim around the rounded acrylic frame. It stacks with the WPF
        // hairline stroke on top and reads as a thick black outline (device menu / tray menu);
        // the cards draw their own calibrated native hairline instead.
        int none = unchecked((int)DwmColorNone);
        DwmSetWindowAttribute(_hwnd, DwmwaBorderColor, ref none, sizeof(int));
    }

    private static void EnsureClass()
    {
        if (_classRegistered) return;
        _classRegistered = true;
        _wndProc = WndProc;
        var namePtr = Marshal.StringToHGlobalUni(ClassName);
        try
        {
            var wc = new WndClassEx
            {
                cbSize = Marshal.SizeOf<WndClassEx>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
                hInstance = GetModuleHandleW(null),
                lpszClassName = namePtr
            };
            RegisterClassExW(ref wc);
        }
        finally { Marshal.FreeHGlobal(namePtr); }
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmNcHitTest: return new IntPtr(-1); // HTTRANSPARENT — clicks fall through
            case WmMouseActivate: return new IntPtr(3); // MA_NOACTIVATE
            case WmEraseBkgnd: return new IntPtr(1);
            case WmPaint: ValidateRect(hWnd, IntPtr.Zero); return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public int cbSize;
        public int style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassEx wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string title, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ValidateRect(IntPtr hWnd, IntPtr rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowCompositionAttribute(IntPtr hWnd, ref WindowCompositionAttributeData data);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attr, ref int value, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
}
