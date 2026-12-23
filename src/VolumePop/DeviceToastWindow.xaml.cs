using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace VolumePop;

/// <summary>
/// Bottom-right notification card listing the current speaker and microphone after the default
/// output or input device changes. Shown only when the "设备切换提示" setting is on; never steals focus.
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

    public void ShowDevices(string outputName, bool outputChanged, string inputName, bool inputChanged, bool avoidPanel)
    {
        // Only the side that actually changed is listed, so each toast is a single clean row.
        bool showOut = outputChanged && !string.IsNullOrWhiteSpace(outputName);
        bool showIn = inputChanged && !string.IsNullOrWhiteSpace(inputName);
        if (!showOut && !showIn) return;

        _gen++;
        _hiding = false;
        _hideTimer.Stop();

        bool wasVisible = IsVisible && Opacity > 0.99;

        OutRow.Visibility = showOut ? Visibility.Visible : Visibility.Collapsed;
        InRow.Visibility = showIn ? Visibility.Visible : Visibility.Collapsed;
        OutRow.Margin = showOut && showIn ? new Thickness(0, 0, 0, 8) : new Thickness(0);
        OutName.Text = outputName;
        InName.Text = inputName;

        var accent = TryFindResource("AccentBrush") as SolidColorBrush ?? new SolidColorBrush(Color.FromRgb(0x1A, 0x6F, 0xD0));
        var soft = new SolidColorBrush(Color.FromArgb(0x24, accent.Color.R, accent.Color.G, accent.Color.B));
        OutBadge.Background = soft;
        InBadge.Background = soft;

        var wa = SystemParameters.WorkArea;
        double left = wa.Right - Width - (avoidPanel ? PanelReserve : 0) - (avoidPanel ? 0 : 2);
        left = Math.Max(wa.Left + 8, left);

        if (!wasVisible)
        {
            Opacity = 0;
            Left = Math.Round(left);
            Top = wa.Bottom - 120;
            Show();
            UpdateLayout();
            Left = Math.Round(left);
            Top = Math.Round(wa.Bottom - ActualHeight - 2);

            BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
            Slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(210))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        else
        {
            Left = Math.Round(left);
            Top = Math.Round(wa.Bottom - ActualHeight - 2);
        }

        _hideTimer.Interval = VisibleTime;
        _hideTimer.Start();
    }

    public void HideNow()
    {
        _hideTimer.Stop();
        _gen++;
        _hiding = false;
        if (!IsVisible) return;
        BeginAnimation(OpacityProperty, null);
        Opacity = 0;
        Hide();
    }

    private void BeginHide()
    {
        _hideTimer.Stop();
        if (!IsVisible || _hiding) return;
        _hiding = true;
        int gen = ++_gen;

        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(190))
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
        };
        BeginAnimation(OpacityProperty, fade);
        Slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 6, TimeSpan.FromMilliseconds(190))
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
