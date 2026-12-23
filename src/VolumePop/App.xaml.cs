using System.Windows;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using VolumePop.Services;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace VolumePop;

public partial class App : Application
{
    private Mutex? _mutex;
    private Forms.NotifyIcon? _tray;
    private MainWindow? _window;

    // Tray speaker icon state: keyboard / system volume changes arrive through OnVolumeNotification,
    // so the icon stays in sync even while the flyout is hidden (no polling timer).
    private AudioEndpointVolume? _hookedVolume;
    private bool _hasTrayVolume;
    private bool _trayMuted;
    private int _trayLevel = -1;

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
        if (ShortcutService.Ensure(Settings.Current)) Settings.Save();
        Audio = new AudioService();
        Audio.DefaultOutputChanged += OnDefaultOutputChanged;

        _window = new MainWindow(Settings, Audio, OnOutputVolumeRead);
        MainWindow = _window;

        CreateTray();
        SyncTrayFromDevice();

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
            Icon = IconHelper.TrayIcon(ThemeManager.SystemUsesLightTaskbar(), false, 0) ?? IconHelper.AppIcon() ?? Drawing.SystemIcons.Application,
            Text = "VolumePop · 音量",
            Visible = true
        };

        _tray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
                Dispatcher.Invoke(() => _window?.ToggleFromTray());
            else if (args.Button == Forms.MouseButtons.Middle)
                Dispatcher.Invoke(() => _window?.ToggleSpeakerMuteFromTray());
        };
        // Right click: our own Win11 style WPF menu (设置 / 退出) instead of the classic WinForms one.
        _tray.MouseUp += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Right)
                Dispatcher.BeginInvoke(new Action(ShowTrayMenu));
        };
    }

    private TrayMenuWindow? _trayMenu;

    private void ShowTrayMenu()
    {
        if (_trayMenu != null)
        {
            // right click again while the menu is open: toggle it closed
            try { _trayMenu.Dismiss(); } catch { }
            _trayMenu = null;
            return;
        }
        var menu = new TrayMenuWindow();
        _trayMenu = menu;
        menu.SettingsRequested += () => _window?.ShowNearTray(showSettings: true);
        menu.ExitRequested += () =>
        {
            _window?.AllowClose();
            Shutdown(0);
        };
        menu.Closed += (_, _) => { if (ReferenceEquals(_trayMenu, menu)) _trayMenu = null; };
        menu.ShowNearTray();
    }

    /* ================= tray icon follows the default output volume ================= */

    private void OnOutputVolumeRead(MMDevice? device, bool? muted, double? volume)
    {
        HookDefaultOutput(device);
        if (muted.HasValue && volume.HasValue) SetTrayVolume(muted.Value, volume.Value);
    }

    private void OnDefaultOutputChanged()
    {
        try { Dispatcher.BeginInvoke(SyncTrayFromDevice); } catch { }
    }

    private bool _volumeNotifyQueued;
    private bool _pendingMuted;
    private double _pendingVolume;

    private void Volume_OnVolumeNotification(AudioVolumeNotificationData data)
    {
        // Coalesce bursts (dragging a system slider / holding a volume key): one UI update per frame.
        _pendingMuted = data.Muted;
        _pendingVolume = Math.Clamp(data.MasterVolume * 100.0, 0.0, 100.0);
        if (_volumeNotifyQueued) return;
        _volumeNotifyQueued = true;
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _volumeNotifyQueued = false;
                bool muted = _pendingMuted;
                double volume = _pendingVolume;
                SetTrayVolume(muted, volume);
                _window?.OnDefaultOutputVolumeChanged(muted, volume);
            }));
        }
        catch { _volumeNotifyQueued = false; }
    }

    private void SyncTrayFromDevice()
    {
        try
        {
            var dev = Audio.DefaultOutput();
            bool? muted = Audio.TryGetMute(dev);
            double? volume = Audio.TryGetVolume(dev);
            HookDefaultOutput(dev);
            if (muted.HasValue && volume.HasValue) SetTrayVolume(muted.Value, volume.Value);
            _window?.RefreshNow();
        }
        catch { }
    }

    private void HookDefaultOutput(MMDevice? device)
    {
        try
        {
            var vol = Audio.VolumeFor(device);
            if (vol == null || ReferenceEquals(vol, _hookedVolume)) return;
            UnhookDefaultOutput();
            vol.OnVolumeNotification += Volume_OnVolumeNotification;
            _hookedVolume = vol;
        }
        catch { }
    }

    private void UnhookDefaultOutput()
    {
        try { if (_hookedVolume != null) _hookedVolume.OnVolumeNotification -= Volume_OnVolumeNotification; } catch { }
        _hookedVolume = null;
    }

    /// <summary>Mirrors the native speaker:</summary>
    /// <remarks>muted = speaker with x, 0 % = speaker, 1–33 % = one arc, 34–66 % = two, 67–100 % = three.</remarks>
    private void SetTrayVolume(bool muted, double volumePercent)
    {
        try
        {
            int level = muted ? 0 : volumePercent >= 67 ? 3 : volumePercent >= 34 ? 2 : volumePercent > 0.5 ? 1 : 0;
            // Fast path for the 1 s refresh: same visual state, no registry read / icon swap.
            if (_hasTrayVolume && muted == _trayMuted && level == _trayLevel) return;

            var icon = IconHelper.TrayIcon(ThemeManager.SystemUsesLightTaskbar(), muted, volumePercent);
            if (icon == null) return;
            _hasTrayVolume = true;
            _trayMuted = muted;
            _trayLevel = level;
            if (_tray != null) _tray.Icon = icon;
        }
        catch { }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color
            or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.Desktop)
        {
            Dispatcher.Invoke(() =>
            {
                ThemeManager.Apply();
                // light / dark theme may have flipped: rebuild the tray icon with the matching glyph colour
                _hasTrayVolume = false;
                SyncTrayFromDevice();
            });
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged; } catch { }
        try { Audio.DefaultOutputChanged -= OnDefaultOutputChanged; } catch { }
        UnhookDefaultOutput();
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
