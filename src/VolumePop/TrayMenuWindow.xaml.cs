using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace VolumePop;

/// <summary>
/// Win11 style tray context menu (设置 / 退出). Replaces the classic WinForms ContextMenuStrip
/// with a themed rounded card that fades/slides in above the taskbar and closes on focus loss.
/// </summary>
public partial class TrayMenuWindow : Window
{
    public event Action? SettingsRequested;
    public event Action? SoundSettingsRequested;
    public event Action? ExitRequested;

    private readonly AcrylicBackdrop _backdrop = new();
    private bool _ready;
    private bool _closing;
    private long _suppressDeactivateUntil;

    /// <summary>Ignores the focus loss caused by right-clicking the tray icon itself.</summary>
    public void SuppressDeactivate(int ms) =>
        _suppressDeactivateUntil = Math.Max(_suppressDeactivateUntil, Environment.TickCount64 + ms);

    public TrayMenuWindow()
    {
        InitializeComponent();
        MenuSlide.Changed += (_, _) => SyncBackdrop();
        // Showing the flyout right after a click activates another window, which deactivates
        // this one; guard so Close() is never re-entered while the menu is already closing.
        Deactivated += (_, _) =>
        {
            if (_ready && Environment.TickCount64 >= _suppressDeactivateUntil) CloseMenu();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseMenu();
            }
        };
    }

    private void CloseMenu()
    {
        if (_closing) return;
        _closing = true;
        _backdrop.Hide();
        Close();
    }

    /// <summary>Closes the menu safely (no-op when it is already closing).</summary>
    public void Dismiss() => CloseMenu();

    /// <summary>Card rect (DIPs) inside the window: 12 px transparent margin on every side.</summary>
    private Rect CardRect() => new(Left + 12, Top + 12 + MenuSlide.Y,
        Math.Max(8, ActualWidth - 24), Math.Max(8, ActualHeight - 24));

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

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    public void ShowNearTray()
    {
        ThemeManager.Apply();
        // Measure and place BEFORE showing: no post-Show window move, and the acrylic capture
        // sees the desktop rather than this menu.
        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double w = DesiredSize.Width > 0 ? DesiredSize.Width : 148;
        double h = DesiredSize.Height > 0 ? DesiredSize.Height : 128;
        var wa = SystemParameters.WorkArea;
        GetCursorPos(out var pt);

        double left = Math.Clamp(pt.X - w / 2.0, wa.Left + 8, wa.Right - w - 8);
        Left = Math.Round(left);
        Top = Math.Round(wa.Bottom - h);
        Show();
        UpdateLayout();
        // SizeToContent's measured height can differ from the final one; align the real card bottom
        // to 12 px above the taskbar (Grid Margin 12), exactly matching the main flyout.
        Top = Math.Round(wa.Bottom - ActualHeight);
        // Real-time DWM acrylic + native shadow under the card; the menu window stays above it.
        var (sx, sy) = DpiScale();
        _backdrop.ShowAt(CardRect(), sx, sy);
        AcrylicBackdrop.RaiseContent(this);

        Activate();
        _ready = true;

        MenuSlide.Y = 8;
        MenuSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130)));
    }

    private void SettingsItem_Click(object sender, RoutedEventArgs e)
    {
        var handler = SettingsRequested;
        CloseMenu();
        handler?.Invoke();
    }

    private void SoundItem_Click(object sender, RoutedEventArgs e)
    {
        var handler = SoundSettingsRequested;
        CloseMenu();
        handler?.Invoke();
    }

    private void ExitItem_Click(object sender, RoutedEventArgs e)
    {
        var handler = ExitRequested;
        CloseMenu();
        handler?.Invoke();
    }
}
