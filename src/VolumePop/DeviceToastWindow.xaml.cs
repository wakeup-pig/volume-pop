using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace VolumePop;

/// <summary>
/// Bottom-right pill that names the speaker or microphone just switched to. Same look as the volume
/// OSD (208 × 47, light surface, glyph + text). Shown only when the "设备切换提示" setting is on and
/// only for the side that changed; never steals focus.
/// </summary>
public partial class DeviceToastWindow : Window
{
    private const double PanelReserve = 384; // width taken by the flyout, so the toast can step aside
    private static readonly TimeSpan VisibleTime = TimeSpan.FromMilliseconds(3000);

    private readonly DispatcherTimer _hideTimer;
    // Real-time DWM acrylic + native shadow behind the card.
    private readonly AcrylicBackdrop _backdrop = new(compact: true);
    private int _gen;
    private bool _hiding;

    public DeviceToastWindow()
    {
        InitializeComponent();
        try { new WindowInteropHelper(this).EnsureHandle(); } catch { }
        Slide.Changed += (_, _) => SyncBackdrop();
        _hideTimer = new DispatcherTimer { Interval = VisibleTime };
        _hideTimer.Tick += (_, _) => BeginHide();
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            long ex = GetWindowLongPtr(h, GwlExStyle).ToInt64();
            ex |= WsExTransparent | WsExNoActivate | WsExToolWindow;
            SetWindowLongPtr(h, GwlExStyle, new IntPtr(ex));
        };
    }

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

    /// <summary>Shows one device: <paramref name="isInput"/> picks the microphone glyph, otherwise the speaker.</summary>
    public void ShowDevice(string name, bool isInput, bool avoidPanel)
    {
        if (string.IsNullOrWhiteSpace(name)) return;

        _gen++;
        _hiding = false;
        _hideTimer.Stop();

        bool wasVisible = IsVisible && Opacity > 0.99;

        Glyph.Text = isInput ? "\uE720" : "\uE767";
        DeviceName.Text = name;

        var wa = SystemParameters.WorkArea;
        double left = wa.Right - Width - (avoidPanel ? PanelReserve : 0) - (avoidPanel ? 0 : 2);
        left = Math.Max(wa.Left + 8, left);

        if (!wasVisible)
        {
            Opacity = 0;
            Slide.BeginAnimation(TranslateTransform.YProperty, null);
            Slide.Y = 22;
            Left = Math.Round(left);
            Top = Math.Round(wa.Bottom - Height - 2);
            ShowBackdrop();
            Show();
            UpdateLayout();
            AcrylicBackdrop.RaiseContent(this);

            BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
            Slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(22, 0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        else
        {
            Left = Math.Round(left);
            Top = Math.Round(wa.Bottom - Height - 2);
            SyncBackdrop();
        }

        _hideTimer.Interval = VisibleTime;
        _hideTimer.Start();
    }

    /// <summary>Dismisses with the same downward slide + fade as the normal timeout.</summary>
    public void HideNow() => BeginHide();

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
        };
        BeginAnimation(OpacityProperty, fade);
        // Slide the pill down past the window's bottom clip so the acrylic surface leaves the
        // screen smoothly instead of blinking out at the end of the fade.
        Slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 52, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        });
    }

    /* ================= Win32 ================= */

    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
