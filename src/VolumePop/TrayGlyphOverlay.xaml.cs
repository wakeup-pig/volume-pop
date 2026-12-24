using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VolumePop;

/// <summary>
/// Explorer's tray icon redraw is scheduled asynchronously and can lag 150–500 ms behind
/// NIM_MODIFY. For icon-state changes we briefly place the exact same glyph over the tray icon
/// so the user sees the muted/speaker symbol on the very click, then step aside once Explorer
/// has caught up. Hidden and idle almost all the time (no timers, no CPU cost).
/// </summary>
public partial class TrayGlyphOverlay : Window
{
    private readonly DispatcherTimer _timer;

    public TrayGlyphOverlay()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _timer.Tick += (_, _) => { _timer.Stop(); Hide(); };
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            long ex = GetWindowLongPtr(h, GwlExStyle).ToInt64();
            ex |= WsExTransparent | WsExNoActivate | WsExToolWindow;
            SetWindowLongPtr(h, GwlExStyle, new IntPtr(ex));
        };
    }

    public void Flash(Rect rect, System.Drawing.Icon icon)
    {
        if (rect.Width < 8 || rect.Height < 8) return;
        Width = rect.Width;
        Height = rect.Height;
        Left = rect.Left;
        Top = rect.Top;
        Img.Source = CreateBitmapSourceFromHIcon(icon.Handle);
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        Show();
        _timer.Stop();
        _timer.Start();
    }

    public void HideNow()
    {
        _timer.Stop();
        if (IsVisible) Hide();
    }

    private static ImageSource CreateBitmapSourceFromHIcon(IntPtr hIcon)
    {
        var src = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        src.Freeze();
        return src;
    }

    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
