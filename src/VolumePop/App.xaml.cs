using System.Windows;
using Microsoft.Win32;
using VolumePop.Services;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace VolumePop;

public partial class App : Application
{
    private Mutex? _mutex;
    private Forms.NotifyIcon? _tray;
    private MainWindow? _window;

    public SettingsService Settings { get; private set; } = null!;
    public AudioService Audio { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, "VolumePop.SingleInstance.Mutex", out bool createdNew);
        if (!createdNew)
        {
            Shutdown(0);
            return;
        }

        ThemeManager.Apply();

        Settings = new SettingsService();
        Settings.ApplyAutoStart();
        Audio = new AudioService();

        _window = new MainWindow(Settings, Audio);
        MainWindow = _window;

        CreateTray();

        try
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
        catch { }

        // Optional command line: --show opens the panel right away (handy for testing).
        if (e.Args.Any(a => string.Equals(a, "--show", StringComparison.OrdinalIgnoreCase)))
            _window.ShowNearTray();
    }

    private void CreateTray()
    {
        _tray = new Forms.NotifyIcon
        {
            Icon = IconHelper.AppIcon() ?? Drawing.SystemIcons.Application,
            Text = "VolumePop · 音量",
            Visible = true
        };

        var menu = new Forms.ContextMenuStrip();
        var openItem = new Forms.ToolStripMenuItem("打开音量面板");
        openItem.Click += (_, _) => Dispatcher.Invoke(() => _window?.ShowNearTray());
        var settingsItem = new Forms.ToolStripMenuItem("设置");
        settingsItem.Click += (_, _) => Dispatcher.Invoke(() => _window?.ShowNearTray(showSettings: true));
        var exitItem = new Forms.ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => Dispatcher.Invoke(() =>
        {
            _window?.AllowClose();
            Shutdown(0);
        });
        menu.Items.Add(openItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);
        _tray.ContextMenuStrip = menu;

        _tray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                Dispatcher.Invoke(() => _window?.ToggleFromTray());
            else if (args.Button == Forms.MouseButtons.Middle)
                Dispatcher.Invoke(() => _window?.ToggleSpeakerMuteFromTray());
        };
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
            Dispatcher.Invoke(ThemeManager.Apply);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
        try
        {
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
            }
        }
        catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
