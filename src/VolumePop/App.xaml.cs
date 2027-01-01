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
    private string _trayTip = string.Empty; // desired tooltip; hidden while a popup (panel / OSD) covers the tray
    private string? _tipDeviceName;
    private string? _notifiedOutputId;      // last default output the tray resync ran for (dedupes Windows' burst of notifications)
    private int _tipNameLookup;             // 1 while a background FriendlyName lookup is in flight
    private int _tipNameAgain;              // 1 when another lookup was requested meanwhile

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
        // Shell_NotifyIcon call is the slowest single startup step, so the icon is on screen as
        // early as the runtime allows.
        CreateTray();

        // Only the tiny settings file is read synchronously. Theme resources, audio (COM), the
        // main window's XAML and the shell refresh are all created/run in later dispatcher steps,
        // so logon never blocks the icon or a click and a click right after boot cannot race them.
        Settings = new SettingsService();

        // Hotkeys (read straight from settings, no window needed yet).
        ApplyHotkeys();

        // After the icon is registered: palette, audio notifier and the window itself, in one
        // step right after the startup frame (DispatcherPriority.Send runs as soon as that frame
        // ends, before any further input). This keeps the Explorer icon hand-off first, makes the
        // very first click/hotkey after logon open instantly, and never lets the shell work below
        // sit ahead of a click.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Send, new Action(() =>
        {
            try
            {
                ThemeManager.Apply();
                EnsureAudio();
                try { SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged; } catch { }
                if (_window == null) EnsureMain();
            }
            catch { }
        }));
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            try { ScheduleStartupTasks(); } catch { }
        }));

        if (e.Args.Any(a => string.Equals(a, "--show", StringComparison.OrdinalIgnoreCase)))
        {
            // Optional command line: --show opens the panel right away (handy for testing).
            ThemeManager.Apply();
            EnsureMain().ShowNearTray();
        }
}

    /// <summary>
    /// After the icon is registered (first time or after an Explorer restart): re-read the default
    /// output and mirror its glyph/tooltip. Runs one weak interval later so it never sits in the
    /// click path at logon.
    /// </summary>
    private void StartPostAddSync()
    {
        try
        {
            // Never in the click path: wait briefly, then mirror the output glyph/tooltip.
            var t = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background,
                System.Windows.Threading.Dispatcher.CurrentDispatcher)
            { Interval = TimeSpan.FromMilliseconds(30) };
            t.Tick += (_, _) =>
            {
                t.Stop();
                try { EnsureAudio(); SyncTrayFromDevice(); } catch { }
            };
            t.Start();
        }
        catch { }
    }

    private void ApplyHotkeys()
    {
        if (_tray == null) return;
        if (Settings == null) return;
        try
        {
            var cfg = _window != null ? null : Settings.Current;
            var specs = new[]
            {
                _window?.OutputHotkey ?? cfg?.OutputHotkey,
                _window?.InputHotkey ?? cfg?.InputHotkey,
                _window?.PanelHotkey ?? cfg?.PanelHotkey,
                _window?.SpeakerMuteHotkey ?? cfg?.SpeakerMuteHotkey,
                _window?.MicMuteHotkey ?? cfg?.MicMuteHotkey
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

    private void EnsureAudio()
    {
        if (Audio != null) return;
        Audio = new AudioService();
        Audio.HiddenApps = () => Settings.Current.HiddenApps;
        Audio.DefaultDeviceChanged += OnDefaultDeviceChanged;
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
        EnsureAudio();
        _window = new MainWindow(Settings, Audio!, OnOutputVolumeRead);
        MainWindow = _window;
        _window.TrayCenterX = () => _tray?.IconCenterX();
        _window.IsTrayMenuOpen = () => _trayMenu != null;
        _window.IsPointOverTrayIcon = (x, y) => _tray?.IsPointOverIcon(x, y) == true;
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
        // Hotkeys are live from the very first moment after the tray icon exists (and again if
        // Explorer restarts and the icon is re-added).
        _tray.IconAdded += () => StartPostAddSync();
        _tray.TrayRightPointerDown += () => _trayMenu?.SuppressDeactivate(350);
        _tray.LeftClick += () =>
        {
            bool fromOverflow = _trayPointerOnOverflow;
            _trayPointerOnOverflow = false;
            EnsureMain().ToggleFromTray(fromOverflow);
        };
        _tray.RightClick += ShowTrayMenu;
        _tray.ThemeChanged += QueueThemeRefresh;
        _tray.OutsideClick += (x, y) => _window?.CloseFromOutsideClick(x, y);
        _tray.IsInsidePanel = IsInsideFlyout;
        _tray.MiddleClick += () => EnsureMain().HandleTrayMiddleClick();
        _tray.Wheel += delta => EnsureMain().AdjustTrayWheel(delta);
    }

    private TrayMenuWindow? _trayMenu;
    private bool _trayPointerOnOverflow;

    /// <summary>
    /// Idle work after the panel exists (auto-start entry, shortcuts, initial volume + icon sync,
    /// first-use caches), split into small pieces spaced over the first seconds after logon so a
    /// click right after boot is never stuck behind a long COM / shell call.
    /// </summary>
    private void ScheduleStartupTasks()
    {
        // Wait until the icon has actually been handed to Explorer (Explorer can be slow right
        // after logon, so the very first add may be retried), then run the remaining work in
        // small background steps: nothing here may delay the icon, a click or the first open.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() =>
        {
            var t = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background,
                System.Windows.Threading.Dispatcher.CurrentDispatcher)
            { Interval = TimeSpan.FromMilliseconds(TrayReady() ? 120 : 900) };
            int stage = 0;
            t.Tick += (_, _) =>
            {
                try
                {
                    if (!TrayReady()) return;
                    switch (stage++)
                    {
                        case 0:
                            try { Settings.ApplyAutoStart(); } catch { }
                            t.Interval = TimeSpan.FromMilliseconds(1200);
                            break;
                        case 1:
                            // Tray glyph / tooltip for the current output (idle fast path).
                            try { SyncTrayFromDevice(); } catch { }
                            break;
                        case 2:
                            try { if (ShortcutService.Ensure(Settings.Current)) Settings.Save(); } catch { }
                            break;
                        case 3:
                            try { ShortcutService.NotifyIconRefresh(); } catch { }
                            break;
                        case 4:
                            try { _window?.WarmUp(); } catch { }
                            break;
                        default:
                            t.Stop();
                            break;
                    }
                }
                catch { }
            };
            t.Start();
        }));
    }

    private bool TrayReady() => _tray is { IconRegistered: true };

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

    /// <param name="osdComing">True when the caller is about to show the volume OSD right after this
    /// call, so the tooltip is suppressed in the same NIM_MODIFY instead of being cleared by a
    /// second notification when the OSD becomes visible.</param>
    private void OnOutputVolumeRead(MMDevice? device, bool? muted, double? volume, bool osdComing = false)
    {
        HookDefaultOutput(device);
        if (muted.HasValue && volume.HasValue)
        {
            // Read-back of the state after a wheel / slider / device switch. This is the exact
            // state the endpoint is in, so no "stale notification" shield is needed (the old
            // 300 ms shield here swallowed real notifications, e.g. a quick un-mute). A middle-click
            // mute no longer reads back at all: it relies on its own OnVolumeNotification, which
            // arrives in order right after the write.
            SetTrayVolume(muted.Value, volume.Value, osdComing);
        }
    }

    private void OnDefaultDeviceChanged(DataFlow flow)
    {
        try
        {
            // Resolve the new default output's display name on a worker thread: reading FriendlyName
            // right after a default-endpoint switch can block inside the audio service for ~100 ms
            // (measured 104-110 ms on Bluetooth endpoints), and doing that inside the UI-thread
            // resync froze the device menu's close animation.
            if (flow == DataFlow.Render) QueueTipDeviceNameRefresh();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                EnsureAudio();
                void Apply()
                {
                    if (flow == DataFlow.Render)
                    {
                        // One switch raises several Multimedia notifications (Windows propagates the
                        // default across the three roles): resync the tray / panel only once.
                        string? id = null;
                        try { id = AudioService.DeviceId(Audio.DefaultOutput()); } catch { }
                        if (id != null && string.Equals(id, _notifiedOutputId, StringComparison.Ordinal)) return;
                        _notifiedOutputId = id;
                        SyncTrayFromDevice();
                    }
                    else _window?.RefreshNow();
                    _window?.OnDefaultDeviceChanged(flow == DataFlow.Render, flow == DataFlow.Capture);
                }
                // Let the device menu finish its exit animation first; the tray resync and panel
                // refresh run right after it instead of stalling its frames.
                var win = _window;
                if (win != null) win.RunAfterMenuClose(Apply);
                else Apply();
            }));
        }
        catch { }
    }

    /// <summary>
    /// Reads the default output's display name off the UI thread and updates the tray tooltip once
    /// it is known. Concurrent requests are coalesced (a request during a lookup re-runs it once).
    /// </summary>
    private void QueueTipDeviceNameRefresh()
    {
        if (Interlocked.Exchange(ref _tipNameLookup, 1) == 1)
        {
            Interlocked.Exchange(ref _tipNameAgain, 1);
            return;
        }
        System.Threading.Tasks.Task.Run(() =>
        {
            string name = "";
            try
            {
                var dev = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                name = dev?.FriendlyName ?? "";
            }
            catch { }
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _tipNameLookup = 0;
                    bool again = Interlocked.Exchange(ref _tipNameAgain, 0) == 1;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        string shortName = ShortTipName(name);
                        if (shortName != _tipDeviceName)
                        {
                            _tipDeviceName = shortName;
                            RefreshTrayTipText();
                        }
                    }
                    if (again) QueueTipDeviceNameRefresh();
                }));
            }
            catch { _tipNameLookup = 0; }
        });
    }

    /// <summary>Re-formats the tray tooltip with the current device name (shown unless the panel / OSD hides it).</summary>
    private void RefreshTrayTipText()
    {
        if (!_hasTrayVolume || double.IsNaN(_trayPercent)) return;
        int pct = (int)Math.Round(Math.Clamp(_trayPercent, 0, 100));
        _trayTip = _trayMuted ? $"扬声器 ({OutputTipName()}): 静音" : $"扬声器 ({OutputTipName()}): {pct}%";
        ApplyTrayTip();
    }

    private static string ShortTipName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "扬声器";
        int open = name.IndexOf('('), close = name.LastIndexOf(')');
        if (open > 0 && close > open) name = name[(open + 1)..close];
        name = name.Trim();
        return name.Length > 0 ? name : "扬声器";
    }

    private bool _volumeNotifyQueued;
    private bool _pendingMuted;
    private double _pendingVolume;

    private void Volume_OnVolumeNotification(AudioVolumeNotificationData data)
    {
        // Notifications arrive in order after the call that caused them and this handler always
        // applies the latest state, so no shield is needed here: an old shield (a few hundred ms
        // after our own reads) silently dropped real toggles, e.g. a quick un-mute after a mute.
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
            EnsureAudio();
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
    private void SetTrayVolume(bool muted, double volumePercent, bool osdComing = false)
    {
        try
        {
            int level = muted ? 0 : volumePercent >= 67 ? 3 : volumePercent >= 34 ? 2 : volumePercent > 0.5 ? 1 : 0;
            int pct = (int)Math.Round(Math.Clamp(volumePercent, 0, 100));

            // Swap the tray glyph FIRST — no COM / registry reads on this path, so a middle-click
            // mute shows the crossed speaker on the very same frame.
            bool sameIcon = _hasTrayVolume && muted == _trayMuted && level == _trayLevel;
            _trayPercent = volumePercent;
            System.Drawing.Icon? icon = null;
            if (!sameIcon)
            {
                bool lightTaskbar = ThemeManager.SystemUsesLightTaskbar();
                icon = IconHelper.TrayIcon(lightTaskbar, muted, volumePercent);
                if (icon != null)
                {
                    _hasTrayVolume = true;
                    _trayMuted = muted;
                    _trayPercent = volumePercent;
                    _trayLightTaskbar = lightTaskbar;
                    _trayLevel = level;
                }
            }
            // Native Win11 tray tooltip wording: "扬声器 (K02BS): 64%".
            string tip = muted ? $"扬声器 ({OutputTipName()}): 静音" : $"扬声器 ({OutputTipName()}): {pct}%";
            if (tip != _trayTip) _trayTip = tip;
            // Icon + tooltip go out in one synchronous NIM_MODIFY so the crossed speaker paints on
            // the same frame as the mute write; the tooltip still yields to the panel / OSD.
            // When the OSD is already visible — or the caller is just about to show it — the empty
            // tip rides along in this same notification, so no follow-up NIM_MODIFY is queued when
            // the OSD window becomes visible (a second update right after the icon one makes
            // Explorer coalesce the repaint and delayed the crossed speaker).
            bool suppressTip = osdComing || _window is { IsVisible: true } || _window is { OsdVisible: true };
            _tray?.SetVolumeState(icon, suppressTip ? string.Empty : _trayTip);
        }
        catch { }
    }

    /// <summary>Short default-output name for the tray tooltip, mirroring the native speaker readout.</summary>
    private string OutputTipName()
    {
        if (_tipDeviceName != null) return _tipDeviceName;
        // A background lookup is already running (the default output just changed): never do a
        // synchronous FriendlyName read on this path, it is the call that blocked the UI thread.
        if (Volatile.Read(ref _tipNameLookup) == 1)
        {
            QueueTipDeviceNameRefresh();
            return "扬声器";
        }
        try
        {
            EnsureAudio();
            string? name = Audio.DefaultOutput()?.FriendlyName;
            if (!string.IsNullOrWhiteSpace(name))
            {
                _tipDeviceName = ShortTipName(name);
                return _tipDeviceName;
            }
            return "扬声器";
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
        try { if (Audio != null) Audio.DefaultDeviceChanged -= OnDefaultDeviceChanged; } catch { }
        UnhookDefaultOutput();
        try { _tray?.Dispose(); } catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
