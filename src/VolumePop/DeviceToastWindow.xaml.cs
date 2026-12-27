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
    private int _gen;
    private bool _hiding;

    public DeviceToastWindow()
    {
        InitializeComponent();
        try { new WindowInteropHelper(this).EnsureHandle(); } catch { }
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

    public void RetintAcrylic()
    {
        if (!IsVisible) return;
        AcrylicHelper.Retint(ToastCard, "toast",
            new Rect(Left + 8, Top + 8, Math.Max(8, Width - 16), Math.Max(8, Height - 16)),
            ThemeManager.IsDark, compact: true);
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
            AcrylicHelper.Apply(ToastCard, "toast",
                new Rect(Left + 8, Top + 8, Math.Max(8, Width - 16), Math.Max(8, Height - 16)),
                ThemeManager.IsDark, compact: true);
            Show();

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
            AcrylicHelper.Detach(ToastCard);
        };
        BeginAnimation(OpacityProperty, fade);
        Slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 6, TimeSpan.FromMilliseconds(180))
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
