using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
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
    private double _trayPercent = double.NaN;
    private bool _trayLightTaskbar;
    private int _trayLevel = -1;
    private int _themeQueued;
    private long _ignoreVolumeNotifyUntil;
    private string _trayTip = string.Empty; // desired tooltip; hidden while a popup (panel / OSD) covers the tray
    private string? _tipDeviceName;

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

        // Register the tray icon FIRST, before any settings / audio / XAML work: Explorer's
        // Shell_NotifyIcon call is the slowest single startup step (~170 ms), so showing the icon
        // immediately makes the app feel live at logon while the rest initialises right after.
        CreateTray();

        ThemeManager.Apply();
        Settings = new SettingsService();

        Audio = new AudioService();
        Audio.HiddenApps = () => Settings.Current.HiddenApps;
        Audio.DefaultDeviceChanged += OnDefaultDeviceChanged;
        EnsureMain();

        try
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }
        catch { }

        // Optional command line: --show opens the panel right away (handy for testing).
        if (e.Args.Any(a => string.Equals(a, "--show", StringComparison.OrdinalIgnoreCase)))
            EnsureMain().ShowNearTray();

        // One-time work after the tray icon is visible: auto-start entry, shortcuts, the initial
        // volume / tray icon sync and the first-use audio caches for an instant first open.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            try
            {
                Settings.ApplyAutoStart();
                if (ShortcutService.Ensure(Settings.Current)) Settings.Save();
                ShortcutService.NotifyIconRefresh();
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
            var specs = new[]
            {
                _window.OutputHotkey, _window.InputHotkey, _window.PanelHotkey,
                _window.SpeakerMuteHotkey, _window.MicMuteHotkey
            };
            for (int id = 1; id <= specs.Length; id++)
            {
                _tray.UnregisterHotkey(id);
                if (HotkeySpec.Parse(specs[id - 1]) is { } h)
                    _tray.RegisterHotkey(id, h.Modifiers, h.VirtualKey);
            }
        }
        catch { }
    }

    private void OnGlobalHotkey(int id)
    {
        try
        {
            switch (id)
            {
                case 1: EnsureMain().SwitchToNextOutput(); break;
                case 2: EnsureMain().SwitchToNextInput(); break;
                case 3: EnsureMain().ToggleFromTray(); break;
                case 4: EnsureMain().ToggleSpeakerMuteFromTray(); break;
                case 5: EnsureMain().ToggleMicMuteFromTray(); break;
            }
        }
        catch { }
    }

    private MainWindow EnsureMain()
    {
        if (_window != null) return _window;
        _window = new MainWindow(Settings, Audio, OnOutputVolumeRead);
        MainWindow = _window;
        _window.TrayCenterX = () => _tray?.IconCenterX();
        _window.IsTrayMenuOpen = () => _trayMenu != null;
        _window.OsdVisibilityChanged += ApplyTrayTip;
        _window.IsVisibleChanged += (_, _) => ApplyTrayTip();
        _window.HotkeysChanged += ApplyHotkeys;
        if (_tray != null) _tray.HotkeyPressed += OnGlobalHotkey;
        ApplyHotkeys();
        return _window;
    }

    private void CreateTray()
    {
        _tray = new TrayIconHost("VolumePop · 音量", IconHelper.TrayIcon(ThemeManager.SystemUsesLightTaskbar(), false, 0) ?? IconHelper.AppIcon());
        _tray.TrayPointerDown += () =>
        {
            // Remember whether this press landed on the icon inside the tray overflow flyout:
            // Explorer collapses that flyout on click, and the panel should rise after it.
            _trayPointerOnOverflow = IsOverflowFlyoutUnderCursor();
            _window?.NoteTrayPointerDown();
        };
        _tray.TrayRightPointerDown += () => _trayMenu?.SuppressDeactivate(350);
        _tray.LeftClick += () =>
        {
            bool fromOverflow = _trayPointerOnOverflow;
            _trayPointerOnOverflow = false;
            EnsureMain().ToggleFromTray(fromOverflow);
        };
        _tray.RightClick += ShowTrayMenu;
        _tray.ThemeChanged += QueueThemeRefresh;
        _tray.OutsideClick += () => _window?.CloseFromOutsideClick();
        _tray.IsInsidePanel = IsInsideFlyout;
        _tray.MiddleClick += () => EnsureMain().HandleTrayMiddleClick();
        _tray.Wheel += delta => EnsureMain().AdjustTrayWheel(delta);
    }

    private TrayMenuWindow? _trayMenu;
    private bool _trayPointerOnOverflow;

    /// <summary>True when the cursor is over Explorer's tray overflow flyout (hidden-icons panel).</summary>
    private static bool IsOverflowFlyoutUnderCursor()
    {
        try
        {
            if (!GetCursorPos(out var pt)) return false;
            var h = WindowFromPoint(pt);
            if (h == IntPtr.Zero) return false;
            var root = GetAncestor(h, 2 /* GA_ROOT */);
            var cls = new StringBuilder(128);
            if (GetClassNameW(root, cls, cls.Capacity) <= 0) return false;
            string name = cls.ToString();
            return name.IndexOf("OverflowXamlIsland", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch { return false; }
    }

    private void ShowTrayMenu()
    {
        if (_trayMenu != null)
        {
            // Clear the reference first so the Closed handler cannot drop a newly created menu.
            var old = _trayMenu;
            _trayMenu = null;
            try { old.Dismiss(); } catch { }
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
        if (muted.HasValue && volume.HasValue)
        {
            // Synchronous result of a deliberate user action (middle-click mute, wheel, slider,
            // device switch): shield it briefly from stale COM notifications carrying the old mute
            // state, so the tray glyph flips on the very same click with zero delay.
            _ignoreVolumeNotifyUntil = Environment.TickCount64 + 300;
            SetTrayVolume(muted.Value, volume.Value);
        }
    }

    private void OnDefaultDeviceChanged(DataFlow flow)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (flow == DataFlow.Render) { _tipDeviceName = null; SyncTrayFromDevice(); }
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
        // A late notification from before our own mute action must not revert the tray glyph.
        if (Environment.TickCount64 < _ignoreVolumeNotifyUntil && data.Muted != _trayMuted) return;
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

            // Swap the tray glyph FIRST — no COM / registry reads on this path, so a middle-click
            // mute shows the crossed speaker on the very same frame.
            bool sameIcon = _hasTrayVolume && muted == _trayMuted && level == _trayLevel;
            _trayPercent = volumePercent;
            if (!sameIcon)
            {
                bool lightTaskbar = ThemeManager.SystemUsesLightTaskbar();
                var icon = IconHelper.TrayIcon(lightTaskbar, muted, volumePercent);
                if (icon != null)
                {
                    _hasTrayVolume = true;
                    _trayMuted = muted;
                    _trayPercent = volumePercent;
                    _trayLightTaskbar = lightTaskbar;
                    _trayLevel = level;
                    _tray?.SetIcon(icon);
                }
            }
            // Native Win11 tray tooltip wording: "扬声器 (K02BS): 64%".
            string tip = muted ? $"扬声器 ({OutputTipName()}): 静音" : $"扬声器 ({OutputTipName()}): {pct}%";
            if (tip != _trayTip)
            {
                _trayTip = tip;
                ApplyTrayTip();
            }
        }
        catch { }
    }

    /// <summary>Short default-output name for the tray tooltip, mirroring the native speaker readout.</summary>
    private string OutputTipName()
    {
        if (_tipDeviceName != null) return _tipDeviceName;
        try
        {
            string? name = Audio.DefaultOutput()?.FriendlyName;
            if (string.IsNullOrWhiteSpace(name)) return "扬声器";
            int open = name.IndexOf('('), close = name.LastIndexOf(')');
            if (open > 0 && close > open) name = name[(open + 1)..close];
            _tipDeviceName = name.Trim();
            return _tipDeviceName;
        }
        catch { return "扬声器"; }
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
            QueueThemeRefresh();
    }

    /// <summary>
    /// Coalesces the burst of broadcasts Windows sends while the accent colour / theme is being
    /// switched into one lightweight refresh on the UI thread: re-apply the DynamicResource palette
    /// (the open flyout recolours live) and rebuild the monochrome tray glyph if light/dark flipped.
    /// It deliberately does NOT re-read endpoints / sessions, so an open panel keeps animating
    /// smoothly and sliders don't hitch while the theme colour changes.
    /// </summary>
    private void QueueThemeRefresh()
    {
        if (Interlocked.Exchange(ref _themeQueued, 1) == 1) return;
        // Windows can steal focus repeatedly while applying an accent colour (Settings app + system
        // animations can span several seconds); keep an open flyout until the burst is truly over.
        _window?.SuppressDeactivate(4000);
        try
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
            {
                _themeQueued = 0;
                try
                {
                    bool wasDark = ThemeManager.IsDark;
                    ThemeManager.Apply();
                    if (wasDark != ThemeManager.IsDark)
                    {
                        AcrylicBackdrop.SetDark(ThemeManager.IsDark);
                    }
                }
                catch { }
                try
                {
                    bool light = ThemeManager.SystemUsesLightTaskbar();
                    if (!_hasTrayVolume || light != _trayLightTaskbar)
                    {
                        _hasTrayVolume = false;
                        if (!double.IsNaN(_trayPercent)) SetTrayVolume(_trayMuted, _trayPercent);
                        else SyncTrayFromDevice();
                    }
                }
                catch { }
            }));
        }
        catch { _themeQueued = 0; }
    }

    /// <summary>
    /// True only when the click hits the opaque card itself. The layered window is taller than the
    /// card (its upper area is transparent / click-through), so a window-rectangle check would treat
    /// clicks on the blank desktop above the card as "inside" and force the deferred close path.
    /// </summary>
    private bool IsInsideFlyout(int x, int y)
    {
        var w = _window;
        if (w == null || !w.IsVisible) return false;
        try
        {
            var h = new WindowInteropHelper(w).Handle;
            var hit = WindowFromPoint(new NativePoint { X = x, Y = y });
            if (hit == IntPtr.Zero) return false;
            var root = GetAncestor(hit, 2 /* GA_ROOT */);
            if (root == h) return true;
            // The device dropdown is an owned popup HWND: a click in it is still inside the flyout.
            return w.IsDevicePopupHwnd(root);
        }
        catch { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint pt);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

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
