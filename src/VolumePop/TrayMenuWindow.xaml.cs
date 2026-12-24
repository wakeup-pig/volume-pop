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

    private bool _ready;
    private bool _closing;

    public TrayMenuWindow()
    {
        InitializeComponent();
        // Showing the flyout right after a click activates another window, which deactivates
        // this one; guard so Close() is never re-entered while the menu is already closing.
        Deactivated += (_, _) => { if (_ready) CloseMenu(); };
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
        Close();
    }

    /// <summary>Closes the menu safely (no-op when it is already closing).</summary>
    public void Dismiss() => CloseMenu();

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    public void ShowNearTray()
    {
        ThemeManager.Apply();
        Show();
        UpdateLayout();

        var wa = SystemParameters.WorkArea;
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : 0;
        GetCursorPos(out var pt);

        // Sit right above the taskbar near the pointer, fully on screen.
        double left = Math.Clamp(pt.X - w / 2.0, wa.Left + 8, wa.Right - w - 8);
        double top = wa.Bottom - h - 10;
        Left = Math.Round(left);
        Top = Math.Round(top);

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
