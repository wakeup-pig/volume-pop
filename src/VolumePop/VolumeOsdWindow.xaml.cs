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
        bool animateIn = !wasVisible || Opacity < 0.99;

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
            // Open off-screen enough that the final height can be measured first.
            Opacity = 0;
            Slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
            Slide.Y = 0;
            Top = SystemParameters.WorkArea.Bottom - 80;
            Show();
            UpdateLayout();
            var wa = SystemParameters.WorkArea;
            Top = Math.Round(wa.Bottom - ActualHeight - 2);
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
            var fade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(150))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            BeginAnimation(OpacityProperty, fade);
            Slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(190))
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
            VisibleChanged?.Invoke();
        };
        BeginAnimation(OpacityProperty, fade);
        Slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(0, 6, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        });
    }

    /// <summary>Hides immediately (panel opened, switch turned off, or the app exits).</summary>
    public void CloseNow()
    {
        bool was = IsVisible;
        _hideTimer.Stop();
        _gen++;
        _hiding = false;
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        Hide();
        if (was) VisibleChanged?.Invoke();
    }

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
