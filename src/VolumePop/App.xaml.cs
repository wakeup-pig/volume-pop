using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using VolumePop.Services;

namespace VolumePop;

public partial class App : Application
{
    private Mutex? _mutex;
    private TrayIconHost? _tray;
    private MainWindow? _window;

    // Tray speaker icon state: keyboard / system volume changes arrive through OnVolumeNotification,
    // so the icon stays in sync even while the flyout is hidden (no polling timer).
    private AudioEndpointVolume? _hookedVolume;
    private bool _hasTrayVolume;
    private bool _trayMuted;
    private int _trayLevel = -1;
    private string _trayTip = string.Empty; // desired tooltip; hidden while a popup (panel / OSD) covers the tray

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
        // Put the tray icon up first: the app is live in the notification area almost immediately
        // after logon; the heavier audio / shortcut work runs right after at idle priority.
        CreateTray();

        Audio = new AudioService();
        Audio.DefaultDeviceChanged += OnDefaultDeviceChanged;

        _window = new MainWindow(Settings, Audio, OnOutputVolumeRead);
        MainWindow = _window;

        _window.TrayCenterX = () => _tray?.IconCenterX();
        _window.OsdVisibilityChanged += ApplyTrayTip;
        _window.IsVisibleChanged += (_, _) => ApplyTrayTip();
        _window.HotkeysChanged += ApplyHotkeys;
        if (_tray != null) _tray.HotkeyPressed += OnGlobalHotkey;
        ApplyHotkeys();

        try
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
        catch { }

        // Optional command line: --show opens the panel right away (handy for testing).
        if (e.Args.Any(a => string.Equals(a, "--show", StringComparison.OrdinalIgnoreCase)))
            _window.ShowNearTray();

        // One-time work after the tray icon is visible: auto-start entry, shortcuts, the initial
        // volume / tray icon sync and the first-use audio caches for an instant first open.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            try
            {
                Settings.ApplyAutoStart();
                if (ShortcutService.Ensure(Settings.Current)) Settings.Save();
                SyncTrayFromDevice();
                _window?.WarmUp();
            }
            catch { }
        }));
    }

    private void ApplyHotkeys()
    {
        if (_tray == null || _window == null) return;
        try
        {
            _tray.UnregisterHotkey(1);
            _tray.UnregisterHotkey(2);
            if (HotkeySpec.Parse(_window.OutputHotkey) is { } o) _tray.RegisterHotkey(1, o.Modifiers, o.VirtualKey);
            if (HotkeySpec.Parse(_window.InputHotkey) is { } i) _tray.RegisterHotkey(2, i.Modifiers, i.VirtualKey);
        }
        catch { }
    }

    private void OnGlobalHotkey(int id)
    {
        try
        {
            if (id == 1) _window?.SwitchToNextOutput();
            else if (id == 2) _window?.SwitchToNextInput();
        }
        catch { }
    }

    private void CreateTray()
    {
        _tray = new TrayIconHost("VolumePop · 音量", IconHelper.TrayIcon(ThemeManager.SystemUsesLightTaskbar(), false, 0) ?? IconHelper.AppIcon());
        _tray.LeftClick += () => _window?.ToggleFromTray();
        _tray.RightClick += ShowTrayMenu;
        _tray.MiddleClick += () => _window?.HandleTrayMiddleClick();
        _tray.Wheel += delta => _window?.AdjustTrayWheel(delta);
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
        menu.SoundSettingsRequested += () =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true });
            }
            catch { }
        };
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

    private void OnDefaultDeviceChanged(DataFlow flow)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (flow == DataFlow.Render) SyncTrayFromDevice();
                else _window?.RefreshNow();
                _window?.OnDefaultDeviceChanged(flow == DataFlow.Render, flow == DataFlow.Capture);
            }));
        }
        catch { }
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
            int pct = (int)Math.Round(Math.Clamp(volumePercent, 0, 100));
            string tip = muted ? "VolumePop · 已静音" : $"VolumePop · 音量 {pct}%";

            // Fast path for the 1 s refresh: same visual state, no icon swap.
            bool sameIcon = _hasTrayVolume && muted == _trayMuted && level == _trayLevel;
            if (!sameIcon)
            {
                var icon = IconHelper.TrayIcon(ThemeManager.SystemUsesLightTaskbar(), muted, volumePercent);
                if (icon != null)
                {
                    _hasTrayVolume = true;
                    _trayMuted = muted;
                    _trayLevel = level;
                    _tray?.SetIcon(icon);
                }
            }
            if (tip != _trayTip)
            {
                _trayTip = tip;
                ApplyTrayTip();
            }
        }
        catch { }
    }

    /// <summary>
    /// The Explorer tooltip for the tray icon always draws on top of every window, so while the big
    /// panel or the volume OSD is visible the tooltip is cleared and restored once both are gone.
    /// </summary>
    private void ApplyTrayTip()
    {
        try
        {
            bool suppress = _window is { IsVisible: true } || _window is { OsdVisible: true };
            _tray?.SetToolTip(suppress ? string.Empty : _trayTip);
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
        try { Audio.DefaultDeviceChanged -= OnDefaultDeviceChanged; } catch { }
        UnhookDefaultOutput();
        try { _tray?.Dispose(); } catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
