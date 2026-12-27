using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace VolumePop;

/// <summary>
/// Small floating volume indicator shown above the tray icon when the mouse wheel adjusts the
/// speaker volume; it follows the value live and fades away about two seconds after the last notch.
/// </summary>
public partial class VolumeOsdWindow : Window
{
    private static readonly TimeSpan VisibleTime = TimeSpan.FromMilliseconds(2000);

    private readonly DispatcherTimer _hideTimer;
    private int _gen;
    private bool _hiding;

    /// <summary>Raised when the OSD becomes visible or fully hides (the tray tooltip stays quiet meanwhile).</summary>
    public event Action? VisibleChanged;

    public VolumeOsdWindow()
    {
        InitializeComponent();
        // Create the HWND up front: the first wheel notch must not pay window-creation cost.
        try { new WindowInteropHelper(this).EnsureHandle(); } catch { }
        _hideTimer = new DispatcherTimer { Interval = VisibleTime };
        _hideTimer.Tick += (_, _) => BeginHide();
        SourceInitialized += (_, _) =>
        {
            // Never take focus, never intercept clicks meant for the taskbar / apps below.
            var h = new WindowInteropHelper(this).Handle;
            long ex = GetWindowLongPtr(h, GwlExStyle).ToInt64();
            ex |= WsExTransparent | WsExNoActivate | WsExToolWindow;
            SetWindowLongPtr(h, GwlExStyle, new IntPtr(ex));
        };
    }

    public void RetintAcrylic()
    {
        if (!IsVisible) return;
        AcrylicHelper.Retint(OsdCard, "osd",
            new Rect(Left + 8, Top + 8, Math.Max(8, Width - 16), Math.Max(8, Height - 16)),
            ThemeManager.IsDark, compact: true);
    }

    /// <summary>
    /// Shows the readout centred on <paramref name="anchorScreenX"/> (the tray icon in physical
    /// screen pixels) so it never drifts sideways with the pointer; falls back to the pointer when
    /// the icon has no rectangle (e.g. inside the overflow flyout).
    /// </summary>
    public void ShowVolume(double percent, bool muted, double? anchorScreenX = null)
    {
        percent = Math.Clamp(percent, 0.0, 100.0);
        int gen = ++_gen;
        _hiding = false;
        _hideTimer.Stop();

        bool wasVisible = IsVisible;
        // Only the first appearance animates; subsequent wheel notches update the value in place
        // so a rapid scroll never restarts the entrance animation and flickers.
        bool animateIn = !wasVisible;

        double w = Width;
        double? screenX = anchorScreenX;
        if (!screenX.HasValue && GetCursorPos(out var pt)) screenX = pt.X;
        if (screenX.HasValue)
        {
            var wa = SystemParameters.WorkArea;
            double center = DipsX(screenX.Value);
            double left = Math.Clamp(center - w / 2.0, wa.Left + 8, wa.Right - w - 8);
            Left = Math.Round(left);
        }

        int pct = (int)Math.Round(percent);
        Number.Text = pct.ToString();
        Glyph.Text = muted ? "\uE74F" : "\uE767";

        if (!wasVisible)
        {
            // Fixed window height: show directly at its final position, no post-measurement move.
            Opacity = 0;
            Slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
            Slide.Y = 22;
            var wa = SystemParameters.WorkArea;
            Top = Math.Round(wa.Bottom - Height - 2);
            AcrylicHelper.Apply(OsdCard, "osd",
                new Rect(Left + 8, Top + 8, Math.Max(8, Width - 16), Math.Max(8, Height - 16)),
                ThemeManager.IsDark, compact: true);
            Show();
            UpdateLayout();
            Fill.BeginAnimation(WidthProperty, null);
            Fill.Width = TrackBar.ActualWidth * percent / 100.0;
        }
        else
        {
            double targetW = TrackBar.ActualWidth * percent / 100.0;
            var anim = new DoubleAnimation(targetW, TimeSpan.FromMilliseconds(90))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            anim.Completed += (_, _) =>
            {
                if (gen != _gen) return;
                Fill.BeginAnimation(WidthProperty, null);
                Fill.Width = targetW;
            };
            Fill.BeginAnimation(WidthProperty, anim);
        }

        if (animateIn)
        {
            Opacity = Math.Max(Opacity, 0.0);
            var fade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            BeginAnimation(OpacityProperty, fade);
            Slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(22, 0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }

        _hideTimer.Interval = VisibleTime;
        _hideTimer.Start();
        if (!wasVisible) VisibleChanged?.Invoke();
    }

    /// <summary>Converts a physical screen X coordinate into the window's device-independent units.</summary>
    private double DipsX(double screenPx)
    {
        try
        {
            double scale = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (scale > 0.1) return screenPx / scale;
        }
        catch { }
        return screenPx;
    }

    private void BeginHide()
    {
        _hideTimer.Stop();
        if (!IsVisible || _hiding) return;
        _hiding = true;
        int gen = ++_gen;

        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        fade.Completed += (_, _) =>
        {
            if (gen != _gen) return;
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            _hiding = false;
            Hide();
            AcrylicHelper.Detach(OsdCard);
            VisibleChanged?.Invoke();
        };
        BeginAnimation(OpacityProperty, fade);
        Slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(0, 22, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        });
    }

    /// <summary>Dismisses with the same downward slide + fade as the normal timeout.</summary>
    public void CloseNow() => BeginHide();

    /* ================= Win32 ================= */

    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
