using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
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
    // Real-time DWM acrylic + native shadow behind the card (this window only draws content,
    // the 1px border, and the slide/fade animation).
    private readonly AcrylicBackdrop _backdrop = new(compact: true);
    private int _gen;
    private bool _hiding;

    /// <summary>Raised when the OSD becomes visible or fully hides (the tray tooltip stays quiet meanwhile).</summary>
    public event Action? VisibleChanged;

    public VolumeOsdWindow()
    {
        InitializeComponent();
        // Create the HWND up front: the first wheel notch must not pay window-creation cost.
        try { new WindowInteropHelper(this).EnsureHandle(); } catch { }
        Slide.Changed += (_, _) => SyncBackdrop();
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
    /// Visible card rectangle (DIPs): the card rect translated by the slide transform, clipped to
    /// the window bottom so the backdrop never spills below the OSD's own animation clip.
    /// </summary>
    private Rect CardRect()
    {
        double x = Left + 8;
        double y = Top + 8 + Slide.Y;
        double w = Math.Max(8, Width - 16);
        double h = Math.Max(8, Height - 16);
        double visH = Math.Min(y + h, Top + Height) - y;
        if (visH < 1) return new Rect(x, -400, w, 1);
        return new Rect(x, y, w, visH);
    }

    private (double X, double Y) DpiScale()
    {
        try
        {
            var d = VisualTreeHelper.GetDpi(this);
            return (d.DpiScaleX > 0.2 && d.DpiScaleX < 5 ? d.DpiScaleX : 1.0,
                    d.DpiScaleY > 0.2 && d.DpiScaleY < 5 ? d.DpiScaleY : 1.0);
        }
        catch { return (1.0, 1.0); }
    }

    private void SyncBackdrop()
    {
        if (!_backdrop.IsVisible) return;
        var (sx, sy) = DpiScale();
        _backdrop.MoveTo(CardRect(), sx, sy);
    }

    private void ShowBackdrop()
    {
        var (sx, sy) = DpiScale();
        _backdrop.ShowAt(CardRect(), sx, sy);
        AcrylicBackdrop.RaiseContent(this);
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
        bool wasHiding = _hiding;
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
            ShowBackdrop();
            Show();
            UpdateLayout();
            AcrylicBackdrop.RaiseContent(this);
            Fill.BeginAnimation(WidthProperty, null);
            Fill.Width = TrackBar.ActualWidth * percent / 100.0;
        }
        else
        {
            if (wasHiding)
            {
                // A wheel notch arrived while the fade-out was still in flight: bring the readout
                // back instead of letting the old fade finish and leave the surface empty.
                var back = new DoubleAnimation(1, TimeSpan.FromMilliseconds(120))
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                };
                back.Completed += (_, _) =>
                {
                    if (gen != _gen || _hiding) return;
                    BeginAnimation(OpacityProperty, null);
                    Opacity = 1;
                };
                BeginAnimation(OpacityProperty, back);
                Slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(150))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            }
            SyncBackdrop();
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
            _backdrop.Hide();
            VisibleChanged?.Invoke();
        };
        BeginAnimation(OpacityProperty, fade);
        // Slide the whole pill down past the window's bottom clip (just above the taskbar) so the
        // acrylic surface leaves the screen smoothly instead of blinking out at the end of the fade.
        Slide.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, new DoubleAnimation(0, 58, TimeSpan.FromMilliseconds(180))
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
