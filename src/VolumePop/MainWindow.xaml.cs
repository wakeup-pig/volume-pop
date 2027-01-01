using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using VolumePop.Services;

namespace VolumePop;

public partial class MainWindow : Window
{
    // The card slides its full height up from behind the taskbar edge (and back down again), like
    // the native Wi-Fi / volume flyout; SlideExtra keeps the shadow fully outside the window.
    private const double SlideExtra = 11;
    private static readonly TimeSpan OpenDuration = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan CloseDuration = TimeSpan.FromMilliseconds(210);
    private static readonly TimeSpan PageHeightDuration = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan PageHeightBackDuration = TimeSpan.FromMilliseconds(280);

    /// <summary>Wheel step in percent (1–5), configurable in settings; factory default 3.</summary>
    private int WheelStep => Math.Clamp(_settings.Current.WheelStep, 1, 5);

    private readonly SettingsService _settings;
    private readonly AudioService _audio;
    private readonly Action<MMDevice?, bool?, double?, bool>? _outputSync;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _peakTimer;
    private readonly PeakPoller _peakPoller = new();
    // Created on first use so logon only pays for the main flyout.
    // Real-time DWM acrylic surface under the main card (the device dropdown draws its own light
    // translucent card + soft shadow; compact pills do the same in their own windows).
    private AcrylicBackdrop? _backdrop;
    private AcrylicBackdrop Backdrop => _backdrop ??= new AcrylicBackdrop();
    private VolumeOsdWindow? _osd;
    private DeviceToastWindow? _deviceToast;
    private VolumeOsdWindow Osd => _osd ??= CreateOsd();
    private DeviceToastWindow DeviceToast => _deviceToast ??= new DeviceToastWindow();

    private VolumeOsdWindow CreateOsd()
    {
        var w = new VolumeOsdWindow();
        w.VisibleChanged += () => OsdVisibilityChanged?.Invoke();
        return w;
    }
    private DispatcherTimer? _deviceToastTimer;
    private bool _pendingOutChange, _pendingInChange;
    private long _suppressToastUntil;
    private readonly List<(TextBlock Text, FrameworkElement Clip, FrameworkElement Strip)> _menuMarquee = new();

    /// <summary>Screen X (physical pixels) of the tray icon; the volume OSD centres on it.</summary>
    public Func<double?>? TrayCenterX { get; set; }

    /// <summary>
    /// True while the tray context menu is on screen. It is an independent topmost window, so the
    /// flyout must not re-raise itself above it when it refreshes.
    /// </summary>
    public Func<bool>? IsTrayMenuOpen { get; set; }

    /// <summary>True when a physical screen point is over the VolumePop tray icon.</summary>
    public Func<int, int, bool>? IsPointOverTrayIcon { get; set; }

    /// <summary>Raised when the volume OSD shows or hides (the tray tooltip yields to it).</summary>
    public event Action? OsdVisibilityChanged;

    /// <summary>Raised when the global hotkey assignments change (App re-registers them).</summary>
    public event Action? HotkeysChanged;

    public string? OutputHotkey => _settings.Current.OutputHotkey;
    public string? InputHotkey => _settings.Current.InputHotkey;
    public string? PanelHotkey => _settings.Current.PanelHotkey;
    public string? SpeakerMuteHotkey => _settings.Current.SpeakerMuteHotkey;
    public string? MicMuteHotkey => _settings.Current.MicMuteHotkey;

    public bool OsdVisible => _osd?.IsVisible == true;

    private readonly Dictionary<string, AppRow> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = new();

    private string? _outputId;
    private string? _inputId;

    private bool _loading;
    private bool _refreshing;
    private bool _loadingSettings;
    private bool _allowClose;
    private bool _spkDragging;
    private bool _micDragging;
    private bool _menuClosing;
    private long _menuCloseDeadline;
    private bool _deviceSwitchInFlight;
    private int _menuGen;
    private int _sizeGen;
    private double _settingsHeight = -1;
    private double _mainHeight = -1;
    private int _settingsTab = -1;
    private bool _pageSwitching;
    private const double PeakPollMs = 33;
    private FrameworkElement? _menuAnchor;
    private string? _lastSpkName, _lastMicName, _lastSpkTip, _lastMicTip;
    private bool? _lastSpkMuted, _lastMicMuted;
    private int _hotkeyCapture; // 0 none, 1..5 = hotkey slot id

    // flyout open/close state + animation generation (so stale Completed callbacks are ignored)
    private bool _isOpen;
    private bool _closing;
    private int _animGen;
    private int _genAtClose;
    private long _lastTrayClickTick = long.MinValue / 2;
    private long _lastTrayToggleTick = long.MinValue / 2;
    private long _openUntil;
    // Entrance backdrop tracking (v1.2.2): a dedicated thread replays the entrance easing and
    // moves the acrylic surface directly, so a game-busy UI thread can no longer let the white
    // card lag behind the content. The WPF entrance animation itself is untouched.
    private readonly object _entranceTrackLock = new();
    private volatile bool _entranceTracking;   // true while the thread owns the surface movement
    private volatile bool _entranceTrackWanted;
    private Thread? _entranceTrackThread;
    private int _entranceGen;
    private long _entranceStartTick;
    private double _entranceFrom;
    private double _entranceDurMs;
    private double _entranceL;
    private double _entranceCardTopBase;
    private double _entranceCh;
    private double _entranceCw;
    private double _entranceWindowBottom;
    private double _entranceSX;
    private double _entranceSY;
    private DispatcherTimer _openRefreshTimer = null!;
    private int _openRefreshGen;
    private DispatcherTimer? _overflowOpenTimer;
    private DispatcherTimer? _trimTimer;
    private DispatcherTimer? _hideGuardTimer;
    // Ticks while the flyout is open/closing: WPF's composition frame heartbeat. If it stops
    // (a fullscreen game owns the output), the close animation cannot be seen, so the hide is
    // finished right away instead of waiting out the animation's duration.
    private long _lastRenderTick;
    private bool _renderHooked;
    private long _closeStartTick;
    private long _closeDeadlineTick;
    // Outside-click fallback that does not depend on the low-level mouse hook or window focus.
    // Runs on its own thread (never on the dispatcher) so a busy UI thread over a fullscreen
    // game cannot delay the press detection.
    private readonly object _pollLock = new();
    private Thread? _outsidePollThread;
    private volatile bool _outsidePollWanted;
    // Physical-pixel screen rectangle of the card, refreshed on the UI thread (SyncBackdrop)
    // and read by the polling thread to recognise a press on the card without touching WPF.
    private sealed class ScreenRect { public int L, T, R, B; }
    private volatile ScreenRect? _cardScreen;
    private static int _ownIntegrityRid = -1;

    // Foreground guard (v1.2.1): while the flyout owns the foreground, the moment a window of a
    // higher-integrity process (an administrator / anti-cheat game) takes the foreground the
    // flyout is dismissed on the spot. It does not depend on the mouse hook, the button polling
    // or WPF's Deactivated event — only on the foreground HWND changing, which every real click
    // into the game produces. `_fgOwned` records that this open actually got the foreground
    // (when a game refuses to give it up the guard stays off and the click paths handle it).
    private volatile bool _fgOwned;
    private long _fgGuardArmAt;
    private readonly object _fgGuardLock = new();
    private Thread? _fgGuardThread;
    private volatile bool _fgGuardWanted;
    private int _fgDbgState = -1;
    private readonly Dictionary<int, (int Rid, long Tick)> _ridCache = new();
    private readonly object _ridCacheLock = new();

    private bool _settingsShown;
    private int _pageGen;
    private long _suppressDeactivateUntil;
    private DispatcherTimer? _deactivateTimer;

    /// <summary>
    /// Keeps the flyout open across a theme/accent change: Windows steals focus BEFORE it broadcasts
    /// the colour change, so a short deferred close gives the broadcast time to arrive and cancel it.
    /// </summary>
    public void SuppressDeactivate(int ms)
    {
        _suppressDeactivateUntil = Math.Max(_suppressDeactivateUntil, Environment.TickCount64 + ms);
        _deactivateTimer?.Stop();
    }

    private void ScheduleDeactivateHide()
    {
        // A tray click momentarily deactivates this window before the click event arrives; never
        // start a delayed close that could race with a rapid open/close click sequence.
        if (Environment.TickCount64 - _lastTrayClickTick < 350) return;
        if (_deactivateTimer == null)
        {
            _deactivateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
            _deactivateTimer.Tick += (_, _) =>
            {
                _deactivateTimer.Stop();
                if (Environment.TickCount64 >= _suppressDeactivateUntil) HidePanel();
            };
        }
        _deactivateTimer.Stop();
        _deactivateTimer.Start();
    }

    /* Per-second polling must not touch WPF properties with unchanged values: the flyout is a
       layered (transparent) window rendered in software, so every needless invalidation costs CPU. */
    private static void SetChipText(TextBlock tb, Button chip, ref string? last, string value)
    {
        if (last == value) return;
        last = value;
        tb.Text = value;
    }

    private static void SetToolTip(FrameworkElement el, ref string? last, string value)
    {
        if (last == value) return;
        last = value;
        el.ToolTip = value;
    }

    private sealed class AppRow
    {
        public required string Key { get; init; }
        public required int Pid { get; set; }
        public required bool IsSystem { get; init; }
        public required string DisplayName { get; set; }
        public required Grid Root { get; init; }
        public required Button IconBtn { get; init; }
        public required FrameworkElement IconVisual { get; init; }
        public required FrameworkElement IconBadge { get; init; }
        public required Slider Slider { get; init; }
        public required TextBlock Pct { get; init; }
        public AudioSessionControl? Session { get; set; }
        /// <summary>All sessions of the grouped app (Edge etc. can have several); used for peak metering.</summary>
        public IReadOnlyList<AudioSessionControl> Controls { get; set; } = Array.Empty<AudioSessionControl>();
        public bool Dragging { get; set; }
        public bool Applied { get; set; }
        public bool? MutedVisual { get; set; }
        // Live output meter: one continuous soft halo + luminous core behind the slider thumb.
        public required FrameworkElement PeakBand { get; init; }
        public double Peak { get; set; }
        public double PeakW { get; set; } = -1;
        public double PeakOpacity { get; set; } = -1;
        public int QuietTicks { get; set; }
    }

    public MainWindow(SettingsService settings, AudioService audio, Action<MMDevice?, bool?, double?, bool>? outputSync = null)
    {
        _settings = settings;
        _audio = audio;
        _outputSync = outputSync;
        InitializeComponent();
        // Alt+Tab / task switcher must never list the volume flyout: mark the window as a tool
        // window (WS_EX_TOOLWINDOW, with WS_EX_APPWINDOW cleared) as soon as its HWND exists.
        SourceInitialized += (_, _) =>
        {
            try
            {
                var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                long ex = NativeMethods.GetWindowLongPtr(h, -20 /* GWL_EXSTYLE */).ToInt64();
                ex = (ex | 0x00000080L /* WS_EX_TOOLWINDOW */) & ~0x00040000L /* WS_EX_APPWINDOW */;
                NativeMethods.SetWindowLongPtr(h, -20, new IntPtr(ex));
            }
            catch { }
        };
        _peakTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(PeakPollMs) };
        _peakTimer.Tick += (_, _) => UpdatePeaks();

        // Each settings pane gets its own slide transform (tab switch = fade + 8 px slide inside a
        // fixed-height box; the card itself never resizes).
        GeneralPane.RenderTransform = new TranslateTransform();
        TrayPane.RenderTransform = new TranslateTransform();
        NotifyPane.RenderTransform = new TranslateTransform();
        KeysPane.RenderTransform = new TranslateTransform();
        // SettingsTotalHeight() measures lazily on first open instead of during logon.

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1000) };
        _timer.Tick += (_, _) => Refresh();

        // Note: the window's transparent upper area and the gap below the card already fall
        // through to whatever is underneath (WPF layered windows pass clicks on pixels with alpha 0
        // to the window below). Never toggle IsHitTestVisible from MouseMove: the pointer can leave
        // the window while the cursor is over the card and the root would stay un-hittable, making
        // the sliders, device chips and the settings button dead until the app is restarted.

        // Keep the real-time acrylic backdrop glued to the card's visible rect through every
        // slide, page resize and menu animation frame. LayoutUpdated fires once per layout pass
        // (after every element, including Stage, has its new size) so the DWM surface moves in
        // the same frame as the card instead of one frame late.
        CardSlide.Changed += (_, _) => SyncBackdrop();
        Stage.SizeChanged += (_, _) => SyncBackdrop();
        LayoutUpdated += (_, _) => SyncBackdrop();

        // Live audio refresh runs once the open slide has settled: doing the COM session scan
        // before showing blocked the UI thread for tens of milliseconds on every click, which is
        // what made rapid open/close clicking stutter. The panel shows its cached values instantly
        // and updates in place a moment later.
        _openRefreshTimer = new DispatcherTimer { Interval = OpenDuration };
        _openRefreshTimer.Tick += (_, _) =>
        {
            _openRefreshTimer.Stop();
            if (!_isOpen || _closing || !IsVisible || _openRefreshGen != _animGen) return;
            Refresh(force: true);
        };

        Loaded += (_, _) =>
        {
            LoadSettingsUi();
            Refresh(force: true);
        };

        Deactivated += (_, _) =>
        {
            if (Environment.TickCount64 < _suppressDeactivateUntil) return;
            if (_hotkeyCapture != 0)
            {
                _hotkeyCapture = 0;
                UpdateHotkeyTexts();
            }
            if (ConfirmLayer.Visibility == Visibility.Visible)
            {
                HideConfirm();
                HidePanel();
                return;
            }
            if (DevicePopup.IsOpen)
            {
                CloseDeviceMenu(animate: false);
                return;
            }
            // Clicking into a higher-integrity game takes the foreground from the flyout and
            // fires Deactivated right away: start the normal slide-down collapse the moment the
            // event arrives (v1.2.2). Recognition must be instant; the dismissal itself keeps
            // the animated motion so the game behaves exactly like the desktop.
            if (_fgOwned && IsForegroundHigherIntegrityOther())
            {
                Diag.Log("deactivated by elevated foreground -> animated hide");
                HidePanel();
                return;
            }
            ScheduleDeactivateHide();
        };

        Activated += (_, _) => { _fgOwned = true; _deactivateTimer?.Stop(); KeepTopmost(); };

        // The device menu stays open on its own (StaysOpen=True) so the chip click toggles it
        // reliably: a press anywhere else in the panel closes it.
        PreviewMouseDown += (_, e) =>
        {
            if (!DevicePopup.IsOpen) return;
            if (!IsDescendantOf(e.OriginalSource as DependencyObject, MicChip) &&
                !IsDescendantOf(e.OriginalSource as DependencyObject, SpkChip))
                CloseDeviceMenu(animate: true);
        };
        MicChip.PreviewMouseLeftButtonDown += (_, e) => ChipPreviewDown(MicChip, e);
        SpkChip.PreviewMouseLeftButtonDown += (_, e) => ChipPreviewDown(SpkChip, e);

        // Pressing the dimmed backdrop outside the confirmation card cancels it.
        ConfirmLayer.MouseLeftButtonDown += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, ConfirmLayer)) HideConfirm();
        };

        Closing += (_, e) =>
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                HidePanel();
            }
        };

        PreviewKeyDown += (_, e) =>
        {
            if (HandleHotkeyCapture(e)) return;
            if (e.Key != Key.Escape) return;
            if (ConfirmLayer.Visibility == Visibility.Visible)
            {
                HideConfirm();
                return;
            }
            if (DevicePopup.IsOpen)
            {
                CloseDeviceMenu(animate: true);
                return;
            }
            if (_settingsShown) CloseSettings();
            else HidePanel();
        };

        SizeChanged += (_, _) =>
        {
            if (IsVisible && !_closing) Reposition();
        };

        // wheel on the two volume rows adjusts that row
        SpkRow.PreviewMouseWheel += (_, e) =>
        {
            e.Handled = true;
            int step = WheelStep;
            if (SpkSlider.IsEnabled)
                SpkSlider.Value = Math.Clamp(SpkSlider.Value + (e.Delta > 0 ? step : -step), 0, 100);
        };
        MicRow.PreviewMouseWheel += (_, e) =>
        {
            e.Handled = true;
            int step = WheelStep;
            if (MicSlider.IsEnabled)
                MicSlider.Value = Math.Clamp(MicSlider.Value + (e.Delta > 0 ? step : -step), 0, 100);
        };

        WireSliderDrag(SpkSlider, dragging => _spkDragging = dragging);
        WireSliderDrag(MicSlider, dragging => _micDragging = dragging);
    }

    /// <summary>
    /// Native-like slider dragging: pressing anywhere on the track moves the thumb to the pointer and
    /// keeps following it smoothly until release. Handlers are registered with handledEventsToo and
    /// the style sets IsMoveToPointEnabled=False: WPF's built-in move-to-point handled the preview
    /// press (e.Handled=true) whenever a press landed on the track instead of the thumb, so this
    /// handler never ran and "press, hold, then drag" on the track only jumped once and ignored the
    /// drag. Every press — thumb or track — is now owned by this drag logic.
    /// </summary>
    private static void WireSliderDrag(Slider slider, Action<bool> setDragging)
    {
        const double thumbSize = 18.0;
        bool dragging = false;
        double grabOffset = 0;

        double Travel() => Math.Max(1.0, slider.ActualWidth - thumbSize);
        double XOf(double value) => thumbSize / 2 + (value - slider.Minimum) / Math.Max(1e-6, slider.Maximum - slider.Minimum) * Travel();
        double ValueAt(double x) => Math.Clamp((x - thumbSize / 2) / Travel() * (slider.Maximum - slider.Minimum) + slider.Minimum, slider.Minimum, slider.Maximum);

        void End(bool releaseCapture)
        {
            if (!dragging) return;
            dragging = false;
            setDragging(false);
            if (releaseCapture && slider.IsMouseCaptured) slider.ReleaseMouseCapture();
        }

        slider.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (!slider.IsEnabled) return;
            double px = e.GetPosition(slider).X;
            double thumbX = XOf(slider.Value);
            // pressing the knob keeps the grab point; pressing the track centres the knob on the pointer
            grabOffset = Math.Abs(px - thumbX) <= thumbSize / 2 + 1.5 ? px - thumbX : 0;
            dragging = true;
            setDragging(true);
            slider.CaptureMouse();
            slider.Value = Math.Round(ValueAt(px - grabOffset));
            e.Handled = true;
        }), true);
        slider.AddHandler(UIElement.PreviewMouseMoveEvent, new MouseEventHandler((_, e) =>
        {
            if (!dragging) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                End(true);
                return;
            }
            slider.Value = Math.Round(ValueAt(e.GetPosition(slider).X - grabOffset));
            e.Handled = true;
        }), true);
        slider.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (!dragging) return;
            End(true);
            e.Handled = true;
        }), true);
        slider.LostMouseCapture += (_, _) => End(false);
        slider.IsEnabledChanged += (_, _) => End(true);
    }

    /* ================= show / hide ================= */

    /// <summary>True when <paramref name="rootHwnd"/> is the open device-dropdown popup of this flyout.</summary>
    public bool IsDevicePopupHwnd(IntPtr rootHwnd)
    {
        try
        {
            return DevicePopup.IsOpen && PresentationSource.FromVisual(MenuBorder) is HwndSource src
                   && src.Handle == rootHwnd;
        }
        catch { return false; }
    }

    public void AllowClose() => _allowClose = true;

    /// <summary>
    /// Runs once while hidden (idle after startup): touches the slow first-use COM / property-store
    /// paths and builds the session rows, so the first open skips the cold-start work.
    /// </summary>
    public void WarmUp()
    {
        try
        {
            var outDev = _audio.DefaultOutput();
            var inDev = _audio.DefaultInput();
            if (outDev != null) FriendlyOf(outDev);
            if (inDev != null)
            {
                FriendlyOf(inDev);
                _audio.TryGetVolume(inDev);
                _audio.TryGetMute(inDev);
            }
            Refresh(force: true);
        }
        catch { }
    }

    /// <summary>How far the card must travel to sit completely below the window's bottom edge.</summary>
    private double SlideDistance() => Math.Max(Stage.Height, 1) + SlideExtra;

    public void ShowNearTray(bool showSettings = false)
    {
        Diag.Log("open");
        _fgOwned = false;
        // Marks the tray press as handled, so a genuine outside click right after the panel
        // opens is never mistaken for a stray report from that same press.
        _lastTrayToggleTick = Environment.TickCount64;
        _deactivateTimer?.Stop();
        AttachRenderHeartbeat();
        _trimTimer?.Stop();
        _overflowOpenTimer?.Stop();
        _openRefreshTimer.Stop();
        _osd?.HideInstantly(); // big panel outranks the medium OSD: cut it at once, no downward ghost
        if (!showSettings) HideDeviceToast(instant: true); // main page visible: no device-switch toast
        _sizeGen++;
        ThemeManager.Apply();
        // Lay out from the cached state so the card starts moving on this very frame. The live
        // audio / session scan is deferred until the slide has settled (_openRefreshTimer):
        // running it here blocked the UI thread for tens of milliseconds on every open, which is
        // what made rapid clicking stutter. A stale row is removed right now (its process is
        // already gone), though: opening right after an app exits must never show the dead row
        // for the length of the entrance and then have the card shrink away.
        if (!showSettings) PruneDeadRows();
        SnapPage(showSettings);
        // The device values are written straight into the (still invisible) controls before the
        // first frame, so the card shows the volume as it is right now from the very first frame.
        // The cached slider value can be outdated (the volume was changed while the flyout was
        // hidden, e.g. with the wheel over the tray icon); the full scan below still fills in
        // rows / chips once the slide has settled.
        if (!showSettings) SyncDeviceValuesNow();

        bool wasVisible = IsVisible;
        bool reversing = _closing; // a close was still in flight when the user clicked again
        double currentY = CardSlide.Y; // animated value, if a close was still in flight
        double currentOpacity = Opacity;

        _animGen++;
        int gen = _animGen;
        _closing = false;
        _isOpen = true;

        // Reversing a close in flight: cover only the remaining distance so rapid clicking snaps
        // back at once instead of replaying the whole 260 ms entrance from wherever the card was.
        var openDur = OpenDuration;
        if (reversing && wasVisible)
        {
            double frac = Math.Clamp(Math.Abs(currentY) / Math.Max(1.0, SlideDistance()), 0, 1);
            openDur = TimeSpan.FromMilliseconds(Math.Clamp(110 + 150 * frac, 110, OpenDuration.TotalMilliseconds));
        }
        _openUntil = Environment.TickCount64 + (long)openDur.TotalMilliseconds;

        if (!wasVisible)
        {
            // The window always sits at its final spot (bottom edge on the taskbar's top edge) and
            // is already tall enough for both pages. The card starts translated a full stage height
            // below that edge and rises while the window clips it.
            Opacity = 0;
            CardSlide.Y = 3000;
            Reposition();
            // Show the real-time DWM acrylic surface first (parked off-screen), then the content
            // window so the card stays above its backdrop. The surface is revealed as the card
            // rises into view and tracks its visible rectangle every frame.
            var (sx, sy) = DpiScale();
            Backdrop.ShowAt(new Rect(Left + Card.Margin.Left, -400,
                Math.Max(8, Width - Card.Margin.Left - Card.Margin.Right), 1), sx, sy);
            Show();
            UpdateLayout();
            CardSlide.Y = SlideDistance();
            Reposition();
            AcrylicBackdrop.RaiseContent(this);
        }
        else
        {
            // Reversing a close in flight: keep its current position/opacity so there is no flash.
            // The running close animations stay attached and the entrance below simply retargets
            // them from their current animated values (no detach -> snap -> reattach blink).
            Reposition();
        }

        Activate();
        Topmost = true;
        KeepTopmost();

        double from = wasVisible ? currentY : SlideDistance();
        var slide = new DoubleAnimation(from, 0, openDur)
        {
            // Fast lift-off followed by a long soft landing, like the native taskbar flyouts
            EasingFunction = new QuinticEase { EasingMode = EasingMode.EaseOut }
        };
        slide.Completed += (_, _) =>
        {
            if (gen != _animGen) return;
            // Set the base value BEFORE detaching the animation: detaching first momentarily
            // restores the pre-animation base (SlideDistance), firing CardSlide.Changed ->
            // SyncBackdrop and parking the acrylic surface off-screen for one frame (flash).
            CardSlide.Y = 0;
            CardSlide.BeginAnimation(TranslateTransform.YProperty, null);
            StopEntranceBackdropTracking();
        };
        CardSlide.BeginAnimation(TranslateTransform.YProperty, slide);

        // The surface fades in while it rises so the leading edge never pops in as a hard line.
        double fadeFrom = wasVisible ? currentOpacity : 0;
        var fade = new DoubleAnimation(fadeFrom, 1, TimeSpan.FromMilliseconds(Math.Min(150, openDur.TotalMilliseconds)))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) =>
        {
            if (gen != _animGen) return;
            // Same base-value ordering: Opacity's base is 0 before the entrance, so detaching
            // first would blank the whole card for a frame.
            Opacity = 1;
            BeginAnimation(OpacityProperty, null);
        };
        BeginAnimation(OpacityProperty, fade);
        // v1.2.2: the entrance animation itself is untouched (WPF animation, exactly as before).
        // Only the acrylic backdrop's per-frame tracking moved off the UI thread: over a game the
        // starved UI thread used to sync the backdrop late, so the volume rows appeared first and
        // the white card visibly "opened" underneath them a beat later. A dedicated thread now
        // replays the SAME easing from the SAME clock and moves the surface directly.
        StartEntranceBackdropTracking(gen, from, openDur.TotalMilliseconds);

        _timer.Start();
        if (_settingsShown) StopPeakLoop();
        else StartPeakLoop();

        _openRefreshGen = gen;
        _openRefreshTimer.Interval = openDur + TimeSpan.FromMilliseconds(20);
        _openRefreshTimer.Start();
        StartOutsideClickPoll();
        StartForegroundGuard();
        // SnapPage() laid the card out from the pruned rows above, so it already rises at its
        // final height; the deferred Refresh(force:true) only fills in live values.
    }

    /// <summary>
    /// Tracks the acrylic backdrop during the entrance from a dedicated thread (v1.2.2). The
    /// entrance animation itself is the untouched WPF animation, but the UI-thread backdrop sync
    /// (CardSlide.Changed → SyncBackdrop) can fall hundreds of milliseconds behind the render
    /// thread while a game keeps it busy — the volume rows appeared first and the white card
    /// visibly "opened" underneath them afterwards. This thread replays the SAME easing curve
    /// (QuinticEase EaseOut) from the SAME clock as the DoubleAnimation and moves the Win32
    /// surface directly (plain SetWindowPos, no dispatcher involved), so the surface can never
    /// lag behind the card. The UI thread keeps updating the hit-test snapshot; while tracking,
    /// SyncBackdrop skips its own MoveTo so the surface has exactly one writer.
    /// </summary>
    private void StartEntranceBackdropTracking(int gen, double from, double durMs)
    {
        // Geometry snapshot: every input of CardRect() that is constant for this entrance,
        // read once on the UI thread so the tracking thread never touches WPF objects.
        _entranceGen = gen;
        _entranceFrom = from;
        _entranceDurMs = Math.Max(1, durMs);
        _entranceL = Left + Card.Margin.Left;
        _entranceCardTopBase = Top + (Height - Stage.Height) + Card.Margin.Top;
        _entranceCh = Math.Max(8, Stage.Height - Card.Margin.Top - Card.Margin.Bottom);
        _entranceCw = Math.Max(8, Width - Card.Margin.Left - Card.Margin.Right);
        _entranceWindowBottom = Top + Height;
        var (sx, sy) = DpiScale();
        _entranceSX = sx;
        _entranceSY = sy;
        _entranceStartTick = Environment.TickCount64;
        lock (_entranceTrackLock)
        {
            _entranceTracking = true;
            _entranceTrackWanted = true;
            if (_entranceTrackThread is { IsAlive: true }) return;
            var t = new Thread(EntranceBackdropLoop)
            {
                IsBackground = true,
                Name = "VolumePop.EntranceBackdrop"
            };
            _entranceTrackThread = t;
            t.Start();
        }
    }

    private void StopEntranceBackdropTracking()
    {
        _entranceTracking = false;
        _entranceTrackWanted = false;
    }

    private void EntranceBackdropLoop()
    {
        while (true)
        {
            Thread.Sleep(8);
            bool wanted;
            int gen;
            lock (_entranceTrackLock)
            {
                wanted = _entranceTrackWanted;
                gen = _entranceGen;
            }
            if (!wanted || gen != _animGen)
            {
                _entranceTracking = false;
                return;
            }
            double now = Environment.TickCount64 - _entranceStartTick;
            double t = Math.Min(1.0, now / _entranceDurMs);
            // QuinticEase EaseOut — the entrance animation's exact curve.
            double k = 1.0 - t;
            double y = _entranceFrom * k * k * k * k * k;
            double cardTop = _entranceCardTopBase + y;
            double h = Math.Min(cardTop + _entranceCh, _entranceWindowBottom) - cardTop;
            var rc = h < 2
                ? new Rect(_entranceL, -400, _entranceCw, 1)
                : new Rect(_entranceL, cardTop, _entranceCw, h);
            _backdrop?.MoveTo(rc, _entranceSX, _entranceSY);
            if (t >= 1.0)
            {
                // Hand the surface back to the UI thread at the settled position.
                _entranceTracking = false;
                try { Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                {
                    if (gen != _animGen) return;
                    SyncBackdrop();
                })); } catch { }
                return;
            }
        }
    }

    /// <summary>
    /// Starts the outside-click fallback: a dedicated thread polling the physical mouse buttons
    /// through GetAsyncKeyState. It exists because the global low-level mouse hook can be silent
    /// while a higher-integrity (administrator / anti-cheat protected) game owns the foreground,
    /// and the flyout — which never receives activation there — gets no Deactivated event either.
    /// The poll lives off the UI thread on purpose: over a fullscreen game the layered WPF
    /// window's software rendering can keep the dispatcher busy for long stretches, which delayed
    /// a DispatcherTimer tick by hundreds of milliseconds — the press was noticed late and the
    /// panel lingered. A plain thread keeps its 6 ms cadence and hands the dismissal to the
    /// dispatcher at Send priority (ahead of pending render work).
    /// </summary>
    private void StartOutsideClickPoll()
    {
        lock (_pollLock)
        {
            _outsidePollWanted = true;
            if (_outsidePollThread is { IsAlive: true }) return;
            var t = new Thread(OutsidePollLoop)
            {
                IsBackground = true,
                Name = "VolumePop.OutsideClickPoll"
            };
            _outsidePollThread = t;
            t.Start();
        }
    }

    private void StopOutsideClickPoll() => _outsidePollWanted = false;

    private void OutsidePollLoop()
    {
        bool prevL = (NativeMethods.GetAsyncKeyState(0x01) & 0x8000) != 0;
        bool prevR = (NativeMethods.GetAsyncKeyState(0x02) & 0x8000) != 0;
        while (true)
        {
            Thread.Sleep(6);
            lock (_pollLock)
            {
                if (!_outsidePollWanted)
                {
                    _outsidePollThread = null;
                    return;
                }
            }
            bool l = (NativeMethods.GetAsyncKeyState(0x01) & 0x8000) != 0;
            bool r = (NativeMethods.GetAsyncKeyState(0x02) & 0x8000) != 0;
            bool pressed = (l && !prevL) || (r && !prevR);
            prevL = l;
            prevR = r;
            if (!pressed) continue;
            if (!NativeMethods.GetCursorPos(out var pt)) continue;
            int x = pt.X, y = pt.Y;
            // A press on the tray icon belongs to the tray toggle; a press on the card (or inside
            // the open device menu, which the UI-thread check filters) is inside our own UI.
            // Everything else starts the normal animated dismissal.
            try { if (IsPointOverTrayIcon?.Invoke(x, y) == true) continue; } catch { }
            if (IsPointInCardAnyThread(x, y)) continue;
            Diag.Log($"poll press ({x},{y})");
            Diag.Log($"poll press elevated={IsPointOverElevatedWindow(x, y)}");
            int gen = Volatile.Read(ref _animGen);
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                {
                    if (gen != _animGen || _closing || !IsVisible) return;
                    CloseFromOutsideClick(x, y);
                }));
            }
            catch { }
        }
    }

    /// <summary>Starts the foreground guard for the current open (see <see cref="_fgOwned"/>).</summary>
    private void StartForegroundGuard()
    {
        _fgGuardArmAt = Environment.TickCount64 + 150;
        lock (_fgGuardLock)
        {
            _fgGuardWanted = true;
            if (_fgGuardThread is { IsAlive: true }) return;
            var t = new Thread(ForegroundGuardLoop)
            {
                IsBackground = true,
                Name = "VolumePop.ForegroundGuard"
            };
            _fgGuardThread = t;
            t.Start();
        }
    }

    private void StopForegroundGuard() => _fgGuardWanted = false;

    /// <summary>
    /// Watches the foreground window while the flyout is open. A click into the game (elevated /
    /// anti-cheat protected process) moves the foreground to the game window immediately; unlike
    /// the mouse hook, the button polling or WPF's Deactivated event, this signal cannot be
    /// swallowed by the game or delayed by a busy UI thread. The hide itself is still performed
    /// on the UI thread, with the normal animated collapse — only when the foreground really is
    /// a higher-integrity window other than this process (v1.2.2).
    /// </summary>
    private void ForegroundGuardLoop()
    {
        while (true)
        {
            Thread.Sleep(25);
            lock (_fgGuardLock)
            {
                if (!_fgGuardWanted)
                {
                    _fgGuardThread = null;
                    return;
                }
            }
            if (Environment.TickCount64 < _fgGuardArmAt) continue;
            bool owned = _fgOwned;
            bool higher = owned && IsForegroundHigherIntegrityOther();
            int st = (owned ? 1 : 0) | (higher ? 2 : 0);
            if (st != _fgDbgState)
            {
                _fgDbgState = st;
                Diag.Log($"fg guard state owned={owned} higher={higher}");
            }
            if (!higher) continue;
            Diag.Log("fg guard: elevated foreground");
            try
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                {
                    if (!_isOpen || _closing || !IsVisible) return;
                    if (!IsForegroundHigherIntegrityOther()) return;
                    Diag.Log("fg guard: hide");
                    HidePanel();
                }));
            }
            catch { }
        }
    }

    /// <summary>
    /// True when the foreground window belongs to another process at a higher integrity level
    /// than this one (the administrator / anti-cheat game the user is playing). Cheap: one
    /// GetForegroundWindow + cached token-query per pid; safe to call off the UI thread.
    /// </summary>
    private bool IsForegroundHigherIntegrityOther()
    {
        try
        {
            var fg = NativeMethods.GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            NativeMethods.GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return false;
            // Test-only override, honoured solely in diagnostic builds (VolumePop.diag present):
            // the foreground window counts as elevated only when its title contains the given text.
            if (Diag.Active)
            {
                var want = Environment.GetEnvironmentVariable("VP_DIAG_FG_TITLE");
                if (!string.IsNullOrEmpty(want))
                {
                    var sb = new StringBuilder(256);
                    NativeMethods.GetWindowTextW(fg, sb, sb.Capacity);
                    return sb.ToString().Contains(want, StringComparison.Ordinal);
                }
            }
            return ProcessIntegrityRidCached((int)pid) > OwnIntegrityRid();
        }
        catch { return false; }
    }

    private int ProcessIntegrityRidCached(int pid)
    {
        long now = Environment.TickCount64;
        lock (_ridCacheLock)
        {
            if (_ridCache.TryGetValue(pid, out var hit) && now - hit.Tick < 2000) return hit.Rid;
        }
        int rid = ProcessIntegrityRid(pid);
        lock (_ridCacheLock) { _ridCache[pid] = (rid, now); }
        return rid;
    }

    /// <summary>
    /// True when the physical point lies on a window owned by a process at a higher integrity
    /// level than this one — in practice the administrator / anti-cheat protected game the user
    /// is playing. Since v1.2.2 this no longer changes how the dismissal animates (the collapse
    /// keeps its slide-down everywhere); it is only reported to the diag log, where it explains
    /// whether a press landed on the game while the hook was silent.
    /// </summary>
    private bool IsPointOverElevatedWindow(int x, int y)
    {
        try
        {
            var hit = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = x, Y = y });
            if (hit == IntPtr.Zero) return false;
            var root = NativeMethods.GetAncestor(hit, 2 /* GA_ROOT */);
            if (root == IntPtr.Zero) return false;
            NativeMethods.GetWindowThreadProcessId(root, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return false;
            return ProcessIntegrityRid((int)pid) > OwnIntegrityRid();
        }
        catch { return false; }
    }

    private static int OwnIntegrityRid()
    {
        if (_ownIntegrityRid < 0) _ownIntegrityRid = ProcessIntegrityRid(Environment.ProcessId);
        return _ownIntegrityRid;
    }

    /// <summary>
    /// Mandatory-label RID of a process token (0x2000 medium, 0x3000 high, 0x4000 system).
    /// A protected process that refuses PROCESS_QUERY_LIMITED_INFORMATION (access denied) counts
    /// as System so it always outranks us; a process that already exited counts as ours.
    /// </summary>
    private static int ProcessIntegrityRid(int pid)
    {
        try
        {
            IntPtr h = NativeMethods.OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (h == IntPtr.Zero)
                return Marshal.GetLastWin32Error() == 5 ? 0x4000 : 0x2000;
            try
            {
                if (!NativeMethods.OpenProcessToken(h, 0x0008 /* TOKEN_QUERY */, out var tok)) return 0x2000;
                try
                {
                    NativeMethods.GetTokenInformation(tok, 25 /* TokenIntegrityLevel */, IntPtr.Zero, 0, out int size);
                    if (size <= 0) return 0x2000;
                    IntPtr buf = Marshal.AllocHGlobal(size);
                    try
                    {
                        if (!NativeMethods.GetTokenInformation(tok, 25, buf, size, out _)) return 0x2000;
                        IntPtr sid = Marshal.ReadIntPtr(buf); // TOKEN_MANDATORY_LABEL.Label.Sid
                        int count = Marshal.ReadByte(sid, 1); // SID.SubAuthorityCount
                        if (count < 1) return 0x2000;
                        return Marshal.ReadInt32(sid, 8 + 4 * (count - 1)); // last SubAuthority = RID
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
                finally { NativeMethods.CloseHandle(tok); }
            }
            finally { NativeMethods.CloseHandle(h); }
        }
        catch { return 0x2000; }
    }

    private void AttachRenderHeartbeat()
    {
        _lastRenderTick = Environment.TickCount64;
        if (_renderHooked) return;
        _renderHooked = true;
        CompositionTarget.Rendering += OnCompositionFrame;
    }

    private void OnCompositionFrame(object? sender, EventArgs e) => Volatile.Write(ref _lastRenderTick, Environment.TickCount64);

    private void DetachRenderHeartbeat()
    {
        if (!_renderHooked) return;
        _renderHooked = false;
        CompositionTarget.Rendering -= OnCompositionFrame;
    }

    /// <summary>True when the physical point lies on the open device dropdown (a popup HWND of
    /// this process, checked by its screen rect on the UI thread).</summary>
    private bool IsPointInOpenDeviceMenu(int x, int y)
    {
        try
        {
            if (!DevicePopup.IsOpen) return false;
            if (PresentationSource.FromVisual(MenuBorder) is not HwndSource src) return false;
            if (!NativeMethods.GetWindowRect(src.Handle, out var r)) return false;
            return x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom;
        }
        catch { return false; }
    }

    /// <summary>
    /// Writes the current default output / input volume and mute state into the main page controls
    /// (cheap endpoint reads only — no session scan). Used right before an open so the entrance
    /// never shows the previous volume first.
    /// </summary>
    private void SyncDeviceValuesNow()
    {
        bool prevLoading = _loading;
        _loading = true;
        try
        {
            var outDev = _audio.DefaultOutput();
            if (outDev != null)
            {
                if (!_spkDragging)
                {
                    double? v = _audio.TryGetVolume(outDev);
                    if (v.HasValue)
                    {
                        if (Math.Abs(SpkSlider.Value - v.Value) > 0.05) SpkSlider.Value = v.Value;
                        string pct = $"{(int)Math.Round(v.Value)}";
                        if (SpkPct.Text != pct) SpkPct.Text = pct;
                    }
                }
                SetDeviceMute(SpkGlyph, SpkMuteBtn, SpkSlider, SpkPct, ref _lastSpkMuted, _audio.TryGetMute(outDev), "\uE767", "\uE74F");
            }
            var inDev = _audio.DefaultInput();
            if (inDev != null)
            {
                if (!_micDragging)
                {
                    double? v = _audio.TryGetVolume(inDev);
                    if (v.HasValue)
                    {
                        if (Math.Abs(MicSlider.Value - v.Value) > 0.05) MicSlider.Value = v.Value;
                        string pct = $"{(int)Math.Round(v.Value)}";
                        if (MicPct.Text != pct) MicPct.Text = pct;
                    }
                }
                SetDeviceMute(MicGlyph, MicMuteBtn, MicSlider, MicPct, ref _lastMicMuted, _audio.TryGetMute(inDev), "\uE720", "\uEC54");
            }
        }
        catch
        {
            // keep the cached values if a device disappears mid-read
        }
        finally { _loading = prevLoading; }
    }

    /// <summary>Called from the low-level mouse hook on tray-icon press, before focus changes.</summary>
    public void NoteTrayPointerDown() => _lastTrayClickTick = Environment.TickCount64;

    /// <summary>
    /// Removes rows whose process has already exited (checked in the process table only — no
    /// audio COM calls). Runs before the card is laid out for an open, so a row for an app that
    /// just quit never appears in the flyout and never leaves the card one row too tall.
    /// </summary>
    private void PruneDeadRows()
    {
        if (_rows.Count == 0) return;
        bool removed = false;
        foreach (var key in _rows.Keys.ToList())
        {
            var row = _rows[key];
            if (row.IsSystem || row.Pid <= 0) continue;
            bool alive;
            try { alive = !System.Diagnostics.Process.GetProcessById(row.Pid).HasExited; }
            catch { alive = false; }
            if (alive) continue;
            AppList.Children.Remove(row.Root);
            _rows.Remove(key);
            _order.Remove(key);
            removed = true;
        }
        if (removed) _mainHeight = -1;
    }

    /// <summary>
    /// Tray icon click / panel hotkey. When the icon lives in the tray overflow flyout
    /// (<paramref name="fromOverflow"/>), Explorer collapses that flyout on click, so the panel
    /// waits for the collapse to finish instead of rising on top of it mid-animation.
    /// </summary>
    public void ToggleFromTray(bool fromOverflow = false)
    {
        long now = Environment.TickCount64;
        long sinceDown = now - _lastTrayClickTick;
        _lastTrayClickTick = now;
        _lastTrayToggleTick = now;
        if (_isOpen)
        {
            HidePanel();
            return;
        }
        if (!fromOverflow)
        {
            _overflowOpenTimer?.Stop();
            ShowNearTray();
            return;
        }
        if (_overflowOpenTimer == null)
        {
            _overflowOpenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(170) };
            _overflowOpenTimer.Tick += (_, _) =>
            {
                _overflowOpenTimer?.Stop();
                _lastTrayToggleTick = Environment.TickCount64;
                if (!_isOpen) ShowNearTray();
            };
        }
        // Mouse-down time was recorded by NoteTrayPointerDown: only wait for what is left of
        // the overflow collapse (~190 ms from the press).
        _overflowOpenTimer.Stop();
        _overflowOpenTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(190 - sinceDown, 40, 170));
        _overflowOpenTimer.Start();
    }

    /// <summary>Device-Independent-Pixel scale of this window's monitor (1.0 at 96 DPI).</summary>
    private (double X, double Y) DpiScale()
    {
        try
        {
            var d = VisualTreeHelper.GetDpi(this);
            double x = d.DpiScaleX, y = d.DpiScaleY;
            return (x > 0.2 && x < 5 ? x : 1.0, y > 0.2 && y < 5 ? y : 1.0);
        }
        catch { return (1.0, 1.0); }
    }

    /// <summary>
    /// Visible screen rectangle (DIPs) of the card: the full card rect translated by CardSlide,
    /// clipped to the content window's bottom edge (which sits on the taskbar's top edge) so the
    /// acrylic surface never slides over the taskbar.
    /// </summary>
    private Rect CardRect()
    {
        double cw = Math.Max(8, Width - Card.Margin.Left - Card.Margin.Right);
        double ch = Math.Max(8, Stage.Height - Card.Margin.Top - Card.Margin.Bottom);
        double stageTop = Top + (Height - Stage.Height);
        double cardTop = stageTop + Card.Margin.Top + CardSlide.Y;
        double windowBottom = Top + Height;
        double h = Math.Min(cardTop + ch, windowBottom) - cardTop;
        if (h < 2) return new Rect(Left + Card.Margin.Left, -400, cw, 1);
        return new Rect(Left + Card.Margin.Left, cardTop, cw, h);
    }

    private void SyncBackdrop()
    {
        var (sx, sy) = DpiScale();
        var rc = CardRect();
        _cardScreen = new ScreenRect
        {
            L = (int)Math.Floor(rc.X * sx),
            T = (int)Math.Floor(rc.Y * sy),
            R = (int)Math.Ceiling((rc.X + rc.Width) * sx),
            B = (int)Math.Ceiling((rc.Y + rc.Height) * sy)
        };
        if (_backdrop is not { IsVisible: true }) return;
        // During the entrance the tracking thread owns the surface movement (a game-busy UI
        // thread syncs too late — see StartEntranceBackdropTracking); don't fight it. The
        // hit-test snapshot above still updates.
        if (_entranceTracking) return;
        _backdrop.MoveTo(rc, sx, sy);
    }

    /// <summary>
    /// True when a physical screen point is over the visible card, using the rectangle snapshot
    /// published by <see cref="SyncBackdrop"/>: safe to call from the polling thread (no WPF
    /// objects, no WindowFromPoint — layered WPF windows are invisible to WindowFromPoint, it
    /// reports the desktop underneath them). Authoritative hit-testing still happens on the UI
    /// thread in CloseFromOutsideClick.
    /// </summary>
    private bool IsPointInCardAnyThread(int x, int y)
    {
        var r = _cardScreen;
        return r != null && x >= r.L && x <= r.R && y >= r.T && y <= r.B;
    }

    /// <summary>
    /// Keeps DWM z-order right while everything is topmost: the acrylic surface under the main
    /// card, with the card content above it. The device dropdown is an owned popup and travels
    /// with this window automatically.
    /// </summary>
    private void KeepTopmost()
    {
        if (!_isOpen || !IsVisible) return;
        if (IsTrayMenuOpen?.Invoke() == true) return;
        try
        {
            _backdrop?.Raise();
            AcrylicBackdrop.RaiseContent(this);
        }
        catch { }
    }

    /// <summary>Re-applies the live acrylic tint after a light/dark theme switch.</summary>
    public void RefreshAcrylic() => AcrylicBackdrop.SetDark(ThemeManager.IsDark);

    /// <summary>
    /// True when a point (window DIPs) lies on the visible card. Used both for the root hit-test
    /// and to ignore the mouse hook's "outside click" report for presses on the card, whose
    /// window rectangle is much larger than the card itself.
    /// </summary>
    private bool IsPointInCard(Point p)
    {
        double stageH = Stage.ActualHeight > 0 ? Stage.ActualHeight : Stage.Height;
        double stageTop = Height - stageH;
        double pad = 0.5;
        double left = Card.Margin.Left - pad;
        double right = Width - Card.Margin.Right + pad;
        double top = stageTop + Card.Margin.Top + CardSlide.Y - pad;
        double bottom = top + Math.Max(0, stageH - Card.Margin.Top - Card.Margin.Bottom) + pad * 2;
        return p.X >= left && p.X <= right && p.Y >= top && p.Y <= bottom;
    }

    /// <summary>
    /// Mouse-hook report of a click that is not on the tray icon. A click that landed on the card
    /// itself is never an "outside" click — the layered window's rectangle is taller than the card,
    /// so the hook cannot tell by rectangle alone. Only a genuine click outside dismisses at once.
    /// </summary>
    public void CloseFromOutsideClick(int x, int y, bool instant = false)
    {
        if (!IsVisible || _closing) return;
        // A fresh tray-icon press precedes Explorer's NIN_SELECT callback by a few tens of
        // milliseconds: ignore ONLY a stray outside report belonging to that same, not-yet-
        // handled press (e.g. the press was mis-classified because the icon sits in the
        // overflow flyout). Once ToggleFromTray/ShowNearTray has run, a click on the blank
        // area is genuine — even 10 ms later — and must dismiss with zero delay. A blanket
        // 600 ms suppression used to swallow legitimate early outside clicks.
        long sinceTrayDown = Environment.TickCount64 - _lastTrayClickTick;
        if (_lastTrayClickTick != 0 && sinceTrayDown >= 0 && sinceTrayDown < 150
            && _lastTrayToggleTick < _lastTrayClickTick) return;
        try
        {
            var (sx, sy) = DpiScale();
            var p = PointFromScreen(new Point(x / sx, y / sy));
            if (IsPointInCard(p)) return;
        }
        catch { }
        if (IsPointInOpenDeviceMenu(x, y)) return;
        // Start the normal slide-down + fade immediately (no 600 ms suppression, no pre-delay),
        // and keep the collapse animation everywhere (v1.2.2): over a game too. What must be
        // instant is the recognition — the mouse hook, the button poll and the foreground guard
        // all start the close within tens of milliseconds — not the motion. The animation itself
        // is short (110-210 ms) and the hide-guard timer in HidePanel completes it even when the
        // compositor stalls frames behind a fullscreen game, so nothing lingers.
        Diag.Log($"outside-close ({x},{y}) instant={instant}");
        HidePanel(instant);
    }

    /// <summary>
    /// Called by the endpoint notification callback the moment the default output volume / mute
    /// changes from anywhere (system slider, media keys, other mixers), so the open flyout follows
    /// smoothly instead of stepping once per second.
    /// </summary>
    public void OnDefaultOutputVolumeChanged(bool muted, double volumePercent)
    {
        // No early return while the flyout is hidden: the controls keep the live value in place
        // (they stay laid out between opens), so the next open already shows the current volume
        // from its first frame instead of the value from when it last closed.
        try
        {
            // A volume change is never a reason to dismiss the flyout: it can coincide with a
            // deactivate (e.g. a media key / the system OSD taking focus). The device menu is an
            // owned popup and stays glued to the card.
            if (IsVisible && !_closing) SuppressDeactivate(1500);
            SetDeviceMute(SpkGlyph, SpkMuteBtn, SpkSlider, SpkPct, ref _lastSpkMuted, muted, "\uE767", "\uE74F");
            if (_spkDragging) return; // our own slider already tracks the pointer
            bool prevLoading = _loading;
            _loading = true;
            try
            {
                double v = Math.Clamp(volumePercent, 0.0, 100.0);
                if (Math.Abs(SpkSlider.Value - v) > 0.01) SpkSlider.Value = v;
                string pct = $"{(int)Math.Round(v)}";
                if (SpkPct.Text != pct) SpkPct.Text = pct;
            }
            finally { _loading = prevLoading; }
        }
        catch { }
    }

    /// <summary>Re-read the device state right away (e.g. after the default output device changed).</summary>
    public void RefreshNow()
    {
        if (IsVisible && !_closing) Refresh(force: true);
    }

    /// <summary>True when ShowOsd will actually show the OSD (panel hidden and the switch is on).</summary>
    private bool OsdWillShow => !IsVisible && _settings.Current.ShowVolumeOsd;

    /// <summary>Shows the volume readout unless the "音量调节提示" switch is off.</summary>
    private void ShowOsd(double volume, bool muted)
    {
        // While the big panel is open the OSD stays hidden (the panel itself shows the value).
        if (!OsdWillShow) return;
        Osd.ShowVolume(volume, muted, TrayCenterX?.Invoke());
    }

    public void ToggleSpeakerMuteFromTray()
    {
        var dev = _audio.DefaultOutput();
        if (dev == null) return;
        bool? m = _audio.TryGetMute(dev);
        if (!m.HasValue) return;
        bool muted = !m.Value;
        double v = _audio.TryGetVolume(dev) ?? 0;
        _audio.SetMute(dev, muted);
        // Mirror the new state onto the tray glyph immediately, in the same call as the mute
        // write (no waiting for the endpoint notification). SetTrayVolume de-duplicates, so the
        // notification that follows with the same state does not send a second icon update.
        // The OSD is about to appear: its tooltip suppression travels with this same single
        // NIM_MODIFY, so the OSD becoming visible does not queue a second notification.
        _outputSync?.Invoke(dev, muted, v, OsdWillShow);
        // This method runs inside the low-level mouse hook callback, which holds up all mouse input
        // until it returns. The mute write and the tray icon notification are already out, so hand
        // the rest to the next dispatcher turn: the hook returns immediately and Explorer gets the
        // click (and our icon update) without waiting for the OSD window / panel refresh.
        bool panelOpen = IsVisible;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            // OnDefaultOutputVolumeChanged (from the notification) keeps an open flyout in sync;
            // Refresh() only when it was open so the cached row values stay current for the next open.
            if (panelOpen && IsVisible) Refresh();
            ShowOsd(v, muted);
        }));
    }

    public void ToggleMicMuteFromTray()
    {
        var dev = _audio.DefaultInput();
        if (dev == null) return;
        bool? m = _audio.TryGetMute(dev);
        if (!m.HasValue) return;
        _audio.SetMute(dev, !m.Value);
        if (IsVisible) Refresh();
    }

    /// <summary>Action chosen in settings for a middle click on the tray icon.</summary>
    public void HandleTrayMiddleClick()
    {
        switch (_settings.Current.TrayMiddleClick)
        {
            case TrayMiddleAction.ToggleMute:
                ToggleSpeakerMuteFromTray();
                break;
            case TrayMiddleAction.NextOutput:
                SwitchToNextOutput();
                break;
            case TrayMiddleAction.NextInput:
                SwitchToNextInput();
                break;
            default:
                break;
        }
    }

    /// <summary>Makes the next active playback device the default output (cycling through the list).</summary>
    public void SwitchToNextOutput()
    {
        var devices = _audio.Devices(DataFlow.Render);
        if (devices.Count < 2) return;
        string? curId = AudioService.DeviceId(_audio.DefaultOutput());
        int index = devices.FindIndex(d => string.Equals(AudioService.DeviceId(d), curId, StringComparison.Ordinal));
        var next = devices[(index + 1) % devices.Count];
        if (!AudioService.SetDefault(next, capture: false)) return;
        _outputId = null;
        if (IsVisible) Refresh(force: true);
        // Update the tray icon immediately; the endpoint notification also fires and shows the toast.
        var vol = _audio.TryGetVolume(next);
        var mute = _audio.TryGetMute(next);
        if (vol.HasValue && mute.HasValue) _outputSync?.Invoke(next, mute, vol, false);
    }

    /// <summary>Makes the next active recording device the default microphone (cycling through the list).</summary>
    public void SwitchToNextInput()
    {
        var devices = _audio.Devices(DataFlow.Capture);
        if (devices.Count < 2) return;
        string? curId = AudioService.DeviceId(_audio.DefaultInput());
        int index = devices.FindIndex(d => string.Equals(AudioService.DeviceId(d), curId, StringComparison.Ordinal));
        var next = devices[(index + 1) % devices.Count];
        if (!AudioService.SetDefault(next, capture: true)) return;
        _inputId = null;
        if (IsVisible) Refresh(force: true);
    }

    /// <summary>Mouse wheel over the tray icon: change speaker volume by the configured step and show the OSD.</summary>
    public void AdjustTrayWheel(int delta)
    {
        if (delta == 0) return;
        var dev = _audio.DefaultOutput();
        if (dev == null) return;
        double? current = _audio.TryGetVolume(dev);
        if (!current.HasValue) return;
        bool muted = _audio.TryGetMute(dev) ?? false;
        int step = WheelStep;
        int target = Math.Clamp((int)Math.Round(current.Value) + (delta > 0 ? step : -step), 0, 100);
        _audio.SetVolume(dev, target);
        if (delta > 0 && muted)
        {
            // scrolling up while muted brings the sound back
            _audio.SetMute(dev, false);
            muted = false;
        }
        _outputSync?.Invoke(dev, muted, target, OsdWillShow);
        if (IsVisible) OnDefaultOutputVolumeChanged(muted, target);
        ShowOsd(target, muted);
    }

    /* ================= device change notification ================= */

    public void OnDefaultDeviceChanged(bool outputChanged, bool inputChanged)
    {
        if (!_settings.Current.DeviceSwitchToast) return;
        // Switching a device from the panel's own menu needs no toast: the panel is right there.
        if (Environment.TickCount64 < _suppressToastUntil) return;
        // While the main volume page is on screen it shows the new device itself — no toast.
        // On the settings page the toast is still shown (as chosen in settings).
        if (IsVisible && !_settingsShown) return;
        _pendingOutChange |= outputChanged;
        _pendingInChange |= inputChanged;
        if (_deviceToastTimer == null)
        {
            _deviceToastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
            _deviceToastTimer.Tick += (_, _) => FlushDeviceToast();
        }
        _deviceToastTimer.Stop();
        _deviceToastTimer.Start();
    }

    private void FlushDeviceToast()
    {
        _deviceToastTimer?.Stop();
        bool outChanged = _pendingOutChange, inChanged = _pendingInChange;
        _pendingOutChange = _pendingInChange = false;
        if (!_settings.Current.DeviceSwitchToast) return;
        if (IsVisible && !_settingsShown) return;
        if (!outChanged && !inChanged) return;
        string outName = outChanged ? ToastName(FriendlyOf(_audio.DefaultOutput())) : "";
        string inName = inChanged ? ToastName(FriendlyOf(_audio.DefaultInput())) : "";
        ThemeManager.Apply();
        // One pill at a time: output wins if both changed inside the debounce window.
        if (!string.IsNullOrWhiteSpace(outName)) DeviceToast.ShowDevice(outName, isInput: false, avoidPanel: IsVisible);
        else if (!string.IsNullOrWhiteSpace(inName)) DeviceToast.ShowDevice(inName, isInput: true, avoidPanel: IsVisible);
    }

    /// <summary>Dismisses the device-switch toast and cancels any queued one.</summary>
    private void HideDeviceToast(bool instant = false)
    {
        _pendingOutChange = _pendingInChange = false;
        _deviceToastTimer?.Stop();
        if (instant) _deviceToast?.HideInstantly();
        else _deviceToast?.HideNow();
    }

    private void HidePanel(bool instant = false)
    {
        Diag.Log($"hide-panel instant={instant} open={_isOpen} closing={_closing}");
        _deactivateTimer?.Stop();
        StopEntranceBackdropTracking(); // a close always supersedes the running entrance
        StopOutsideClickPoll();
        StopForegroundGuard();
        if (!_isOpen && !_closing)
        {
            // already hidden / hiding, just make sure the timer is idle
            _timer.Stop();
            StopPeakLoop();
            return;
        }

        _isOpen = false;
        _openRefreshTimer.Stop();
        CloseDeviceMenu(animate: false);
        HideConfirm();
        _sizeGen++;
        _pageGen++;
        _pageSwitching = false;
        _timer.Stop();
        StopPeakLoop();

        if (!IsVisible || _closing)
            return;

        // Clicking the blank area outside the card dismisses on the spot: no slide-down or
        // fade tail, no waiting for an animation timer to finish hiding the window.
        if (instant)
        {
            _genAtClose = ++_animGen;
            FinishHide();
            return;
        }

        _closing = true;
        int gen = ++_animGen;
        _closeStartTick = Environment.TickCount64;

        // Finish any running height animation at its current value so the slide-down is smooth.
        double stageNow = Stage.ActualHeight > 0 ? Stage.ActualHeight : Stage.Height;
        Stage.Height = stageNow;
        Stage.BeginAnimation(HeightProperty, null);
        _genAtClose = gen;

        // Slide the whole card down behind the taskbar's top edge while it dissolves, so the
        // dismissal reads as one soft motion instead of a long hard slide. If the card was only
        // partly up (clicked again mid-entrance) only the remaining distance is left to cover, so
        // the dismissal finishes sooner and never lingers as a sliver.
        // Capture the live animated value BEFORE detaching: detaching first snaps Y back to its
        // base (0), so a close triggered mid-entrance would jump to fully open before sliding down.
        double from = CardSlide.Y;
        CardSlide.BeginAnimation(TranslateTransform.YProperty, null);
        double to = SlideDistance();
        double remain = Math.Clamp((to - from) / Math.Max(1.0, to), 0.05, 1.0);
        double closeMs = Math.Clamp(110 + 100 * remain, 110, CloseDuration.TotalMilliseconds);
        double fadeMs = Math.Clamp(closeMs - 50, 90, 160);
        double fadeDelayMs = Math.Clamp(closeMs - fadeMs, 0, 45);
        var slide = new DoubleAnimation(from, Math.Max(from, to), TimeSpan.FromMilliseconds(closeMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(fadeMs))
        {
            BeginTime = TimeSpan.FromMilliseconds(fadeDelayMs),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        fade.Completed += (_, _) =>
        {
            if (gen != _animGen || !_closing) return;
            FinishHide();
        };
        CardSlide.BeginAnimation(TranslateTransform.YProperty, slide);
        BeginAnimation(OpacityProperty, fade);
        // Make sure the hide still completes if the fade was skipped for any reason.
        slide.Completed += (_, _) =>
        {
            if (gen != _animGen || !_closing) return;
            FinishHide();
        };
        // Render-free completion guard: the fade/slide Completed callbacks are driven by WPF
        // composition frames. Behind a fullscreen game the compositor stops presenting our
        // window, so those callbacks never fire and the flyout would stay on screen forever.
        // A dispatcher timer runs off the message loop, so it still fires while the game owns
        // the screen. It also watches the composition-frame heartbeat: if no frame has been
        // presented since the close began (the animation is not actually visible), there is no
        // point waiting out its duration — finish the hide right away. When frames do flow the
        // animation runs normally and the Completed callbacks finish it at their natural end.
        _closeDeadlineTick = _closeStartTick + (long)Math.Ceiling(closeMs) + 150;
        if (_hideGuardTimer == null)
        {
            _hideGuardTimer = new DispatcherTimer(DispatcherPriority.Normal)
            {
                Interval = TimeSpan.FromMilliseconds(30)
            };
            _hideGuardTimer.Tick += (_, _) =>
            {
                var guard = _hideGuardTimer;
                if (guard?.Tag is not int guardGen || guardGen != _animGen || !_closing || _genAtClose != guardGen)
                {
                    guard?.Stop();
                    return;
                }
                long now = Environment.TickCount64;
                long elapsed = now - _closeStartTick;
                bool framesStalled = elapsed >= 80 && now - Volatile.Read(ref _lastRenderTick) >= 80;
                if (framesStalled || now >= _closeDeadlineTick)
                {
                    guard?.Stop();
                    FinishHide();
                }
            };
        }
        var hideGuard = _hideGuardTimer;
        hideGuard.Stop();
        hideGuard.Tag = gen;
        hideGuard.Start();
    }

    private void FinishHide()
    {
        if (_isOpen || _animGen != _genAtClose) return; // a reopen already took over
        _hideGuardTimer?.Stop();
        DetachRenderHeartbeat();
        StopOutsideClickPoll();
        StopForegroundGuard();
        _closing = false;
        _animGen++;
        _openRefreshTimer.Stop();
        CardSlide.Y = 0;
        CardSlide.BeginAnimation(TranslateTransform.YProperty, null);
        Opacity = 1;
        BeginAnimation(OpacityProperty, null);
        StopPeakLoop();
        _backdrop?.Hide();
        Hide();
        Diag.Log("hidden");

        // Give memory back only once the flyout stays closed: doing this on every hide stuttered
        // during rapid open/close clicking.
        _trimTimer?.Stop();
        _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(4000) };
        _trimTimer.Tick += (_, _) =>
        {
            _trimTimer.Stop();
            if (_isOpen || _closing || IsVisible) return;
            try
            {
                GC.Collect();
                NativeMethods.EmptyWorkingSet(NativeMethods.GetCurrentProcess());
            }
            catch { }
        };
        _trimTimer.Start();
    }

    private static bool IsDown(int vk) => (NativeMethods.GetKeyState(vk) & 0x8000) != 0;

    private static class NativeMethods
    {
        [DllImport("user32.dll")]
        public static extern short GetKeyState(int nVirtKey);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int nVirtKey);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int count);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returnLength);

        [DllImport("kernel32.dll")]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("psapi.dll")]
        public static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    }

    private void Reposition()
    {
        // The layered window's bottom edge sits exactly on the taskbar's top edge, so the card
        // slides in/out above that line and never crosses over the taskbar. The card's own bottom
        // margin is 12 px (native flyout gap), with the shadow drawn inside that margin.
        var wa = SystemParameters.WorkArea;
        double l = wa.Right - Width, t = wa.Bottom - Height;
        // MoveToTopmost(): the open card (and any popup glued to it) must keep its topmost band;
        // a plain Left/Top write can drop it behind a normal window that was activated meanwhile.
        if (IsVisible) AcrylicBackdrop.RaiseHwnd(new WindowInteropHelper(this).Handle);
        if (Left != l) Left = l;
        if (Top != t) Top = t;
    }

    /* ================= refresh loop ================= */

    private void Refresh(bool force = false)
    {
        if (_isOpen && IsVisible) KeepTopmost();
        if (_refreshing) return;
        _refreshing = true;
        _loading = true;
        try
        {
            var outDev = _audio.DefaultOutput();
            var inDev = _audio.DefaultInput();
            string? outId = AudioService.DeviceId(outDev);
            string? inId = AudioService.DeviceId(inDev);

            if (!string.Equals(outId, _outputId, StringComparison.Ordinal))
            {
                _outputId = outId;
                force = true;
            }
            if (!string.Equals(inId, _inputId, StringComparison.Ordinal))
            {
                _inputId = inId;
                force = true;
            }

            // ---- speaker row / chip ----
            if (outDev != null)
            {
                string full = FriendlyOf(outDev);
                SetChipText(SpkChipName, SpkChip, ref _lastSpkName, ShortName(full));
                SetToolTip(SpkChip, ref _lastSpkTip, "当前扬声器：" + full + " · 点击切换");
                SpkSlider.IsEnabled = true;
                double? spkVol = null;
                if (!_spkDragging)
                {
                    double? v = _audio.TryGetVolume(outDev);
                    spkVol = v;
                    if (v.HasValue)
                    {
                        if (Math.Abs(SpkSlider.Value - v.Value) > 0.05) SpkSlider.Value = v.Value;
                        string pct = $"{(int)Math.Round(v.Value)}";
                        if (SpkPct.Text != pct) SpkPct.Text = pct;
                    }
                }
                bool? spkMute = _audio.TryGetMute(outDev);
                SetDeviceMute(SpkGlyph, SpkMuteBtn, SpkSlider, SpkPct, ref _lastSpkMuted, spkMute, "\uE767", "\uE74F");
                _outputSync?.Invoke(outDev, spkMute, spkVol, false);
            }
            else
            {
                _lastSpkName = null;
                SpkChipName.Text = "无设备";
                SpkSlider.IsEnabled = false;
            }

            // ---- microphone row / chip ----
            if (inDev != null)
            {
                string full = FriendlyOf(inDev);
                SetChipText(MicChipName, MicChip, ref _lastMicName, ShortName(full));
                SetToolTip(MicChip, ref _lastMicTip, "当前麦克风：" + full + " · 点击切换");
                MicSlider.IsEnabled = true;
                if (!_micDragging)
                {
                    double? v = _audio.TryGetVolume(inDev);
                    if (v.HasValue)
                    {
                        if (Math.Abs(MicSlider.Value - v.Value) > 0.05) MicSlider.Value = v.Value;
                        string pct = $"{(int)Math.Round(v.Value)}";
                        if (MicPct.Text != pct) MicPct.Text = pct;
                    }
                }
                SetDeviceMute(MicGlyph, MicMuteBtn, MicSlider, MicPct, ref _lastMicMuted, _audio.TryGetMute(inDev), "\uE720", "\uEC54");
            }
            else
            {
                _lastMicName = null;
                MicChipName.Text = "无设备";
                MicSlider.IsEnabled = false;
            }

            // ---- application sessions on the default output ----
            bool rowsChanged = outDev != null ? RefreshSessions(outDev, outId, force) : ClearRows();
            // A device switch can add / drop rows: glide the window height instead of snapping it
            // (snapping both jumped the whole card and briefly flashed the old layout).
            if (rowsChanged)
            {
                if (_settingsShown) _mainHeight = -1; // rows changed off-screen: re-measure on return
                else if (_pageSwitching) _mainHeight = -1; // a row change mid-transition: settle afterwards
                else if (IsVisible && !_closing && ConfirmLayer.Visibility != Visibility.Visible)
                    GlideToContentHeight();
            }
        }
        catch
        {
            // keep the UI alive even if a device disappears mid-refresh
        }
        finally
        {
            _loading = false;
            _refreshing = false;
        }
    }

    private static void SetDeviceMute(TextBlock glyph, Button btn, Slider slider, TextBlock pct, ref bool? last, bool? muted, string normalGlyph, string mutedGlyph)
    {
        if (!muted.HasValue) return; // read failure: keep the previous visual
        bool m = muted.Value;
        if (last == m) return;
        last = m;
        glyph.Text = m ? mutedGlyph : normalGlyph;
        btn.Opacity = m ? 0.6 : 1.0;
        // same greyed-out look as a muted app row
        slider.Opacity = m ? 0.42 : 1.0;
        pct.Opacity = m ? 0.7 : 1.0;
    }

    private bool RefreshSessions(MMDevice outDev, string? outId, bool force)
    {
        var sessions = _audio.GetSessions(outDev, !_settings.Current.HideSystemSounds, _settings.Current.HideWallpaper, Environment.ProcessId);
        var pidMap = new Dictionary<int, string>();
        foreach (var si in sessions)
        {
            if (si.IsSystem) continue;
            foreach (int pid in si.Pids) pidMap[pid] = si.Key;
        }
        _peakPoller.SetPidMap(pidMap);
        var map = outId != null ? _settings.MapFor(outId) : null;
        bool changed = false;
        bool layoutChanged = false;

        var alive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sessions)
        {
            string key = s.Key;
            alive.Add(key);

            if (!_rows.TryGetValue(key, out var row))
            {
                row = CreateRow(s);
                _rows[key] = row;
                _order.Add(key);
                AppList.Children.Add(row.Root);
                changed = true;
                layoutChanged = true;
            }
            row.Session = s.Control;
            row.Controls = s.Controls;
            // A grouped app's sessions can come and go (e.g. 网易云 recreating its session):
            // follow the group's current lead process so the dead-process pre-check stays right.
            if (s.Pid > 0) row.Pid = s.Pid;
            if (row.DisplayName != s.DisplayName)
            {
                row.DisplayName = s.DisplayName;
                row.IconBtn.ToolTip = $"{s.DisplayName} · 点击静音 / 滚轮调音量";
            }

            // apply remembered per-device configuration
            AppVolumeSetting? saved = null;
            if (map != null)
            {
                if (!map.TryGetValue(key, out saved))
                {
                    // pre-1.1 settings were keyed by PID; migrate once to the exe-path key
                    if (!s.IsSystem && !key.StartsWith("pid:", StringComparison.Ordinal) &&
                        !string.Equals(key, s.LegacyKey, StringComparison.OrdinalIgnoreCase) &&
                        map.TryGetValue(s.LegacyKey, out var legacy))
                    {
                        saved = legacy;
                        map[key] = saved;
                        map.Remove(s.LegacyKey);
                    }
                    else
                    {
                        saved = new AppVolumeSetting
                        {
                            Volume = TrySessionVolume(s.Control) ?? 0,
                            Mute = TrySessionMute(s.Control) ?? false
                        };
                        map[key] = saved;
                    }
                    changed = true;
                }
                if (!row.Applied || force)
                {
                    SafeSetVolume(s.Control, saved.Volume);
                    SafeSetMute(s.Control, saved.Mute);
                    row.Applied = true;
                }
            }

            // reflect current values into the row; a failed COM read is skipped, never shown as 0
            bool? rowMuted = TrySessionMute(s.Control);
            if (rowMuted.HasValue) SetRowMuted(row, rowMuted.Value);
            if (!row.Dragging && !row.Slider.IsMouseCaptureWithin)
            {
                double? cur = TrySessionVolume(s.Control);
                if (cur.HasValue)
                {
                    double v = cur.Value * 100.0;
                    if (Math.Abs(row.Slider.Value - v) > 0.05) row.Slider.Value = v;
                    string pct = $"{(int)Math.Round(v)}";
                    if (row.Pct.Text != pct) row.Pct.Text = pct;
                }
            }
        }

        // remove dead sessions
        var dead = _rows.Keys.Where(k => !alive.Contains(k)).ToList();
        foreach (var k in dead)
        {
            var row = _rows[k];
            AppList.Children.Remove(row.Root);
            _rows.Remove(k);
            _order.Remove(k);
        }
        if (dead.Count > 0) layoutChanged = true;

        // Fixed order: system row first, Latin names A–Z, then Chinese names by pinyin.
        var sorted = new List<string>(_order.Count);
        foreach (var k in _order) if (_rows.ContainsKey(k)) sorted.Add(k);
        sorted.Sort((x, y) =>
        {
            var a = _rows[x];
            var b = _rows[y];
            if (a.IsSystem != b.IsSystem) return a.IsSystem ? -1 : 1;
            return AudioService.CompareDisplayNames(a.DisplayName, b.DisplayName);
        });
        bool orderChanged = sorted.Count != _order.Count;
        if (!orderChanged)
        {
            for (int i = 0; i < sorted.Count; i++)
                if (!string.Equals(sorted[i], _order[i], StringComparison.OrdinalIgnoreCase)) { orderChanged = true; break; }
        }
        if (orderChanged)
        {
            _order.Clear();
            _order.AddRange(sorted);
        }

        int index = 0;
        foreach (var k in _order)
        {
            if (!_rows.TryGetValue(k, out var row)) continue;
            int cur = AppList.Children.IndexOf(row.Root);
            if (cur != index)
            {
                AppList.Children.Remove(row.Root);
                AppList.Children.Insert(index, row.Root);
            }
            index++;
        }
        if (changed) _settings.SaveSoon();
        return layoutChanged;
    }

    /// <summary>
    /// Animates the card stage between its current height and the height the main page now needs
    /// (rows appear / disappear after an app starts or exits). The layered window stays fixed.
    /// </summary>
    private void GlideToContentHeight()
    {
        // A freshly added / removed row sits in AppList with an explicit Height but is not laid
        // out yet until the next layout pass: Measure() on the page can report the previous row
        // count. The pending layout is forced first, so the target is always the height of the
        // CURRENT row set (and the card can never glide to a height its content no longer has).
        try { AppList.UpdateLayout(); } catch { }
        double to = MainPageTotalHeight();
        _mainHeight = to;
        double from = Stage.ActualHeight;
        if (Math.Abs(to - from) < 0.6) return;
        // During the slide-in the card is off-screen / partially revealed, so snapping the height
        // is invisible and avoids a competing height animation that could leave blank space below
        // the device row.
        if (Environment.TickCount64 < _openUntil)
        {
            _sizeGen++;
            Stage.Height = to;
            Stage.BeginAnimation(HeightProperty, null);
            return;
        }
        int gen = ++_sizeGen;
        Stage.Height = from;
        Stage.BeginAnimation(HeightProperty, null);
        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(230))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) =>
        {
            if (gen != _sizeGen) return;
            Stage.Height = to;
            Stage.BeginAnimation(HeightProperty, null);
        };
        Stage.BeginAnimation(HeightProperty, anim);
    }

    /// <summary>Starts the background meter reader + the lightweight UI interpolation timer.</summary>
    private void StartPeakLoop()
    {
        if (_settingsShown || _closing) return;
        _peakPoller.Start();
        if (!_peakTimer.IsEnabled) _peakTimer.Start();
    }

    private void StopPeakLoop()
    {
        if (_peakTimer.IsEnabled) _peakTimer.Stop();
        _peakPoller.Stop();
        foreach (var row in _rows.Values)
        {
            row.QuietTicks = 0;
            if (row.Peak != 0)
            {
                row.Peak = 0;
                ApplyPeak(row);
            }
        }
    }

    /// <summary>
    /// UI-side peak interpolation only (no COM here): reads the snapshot published by the background
    /// poller, applies a soft instant attack, a gentle musical decay, and a fast fade-out once the
    /// app goes silent (pause / mute / exit) so the light band disappears without a noticeable lag.
    /// </summary>
    private void UpdatePeaks()
    {
        if (!IsVisible || _closing || _settingsShown) return;
        foreach (var row in _rows.Values)
        {
            double target = 0;
            if (row.MutedVisual != true)
            {
                float raw = _peakPoller.PeakFor(row.Key);
                if (raw > 0.0012f)
                    target = Math.Min(0.92, Math.Pow(raw, 0.60) * 1.22);
            }
            double p = row.Peak;
            if (target > 0) row.QuietTicks = 0;
            if (target >= p)
            {
                p += (target - p) * 0.68;             // soft instant attack
            }
            else if (target <= 0)
            {
                row.QuietTicks++;
                if (row.QuietTicks >= 1) p *= 0.52;   // paused / silent: fades out within ~200 ms
                else p = Math.Max(0, p - 0.04);
            }
            else
            {
                p = Math.Max(target, p - 0.040);      // musical decay between beats
            }
            if (p < 0.02) { p = 0; row.QuietTicks = 0; }
            if (Math.Abs(p - row.Peak) < 0.0004) continue;
            row.Peak = p;
            ApplyPeak(row);
        }
    }

    private static void ApplyPeak(AppRow row)
    {
        double p = row.Peak;
        double w = row.Slider.ActualWidth;
        if (p <= 0 || w < 24)
        {
            HidePeak(row);
            return;
        }

        // Start at the very left edge of the track, matching the slider's fill bar.
        double travel = w;
        double bandW = Math.Max(0, p * travel);

        // Low levels glow a little softer, loud ones a touch brighter.
        double op = 0.5 + 0.5 * Math.Min(1.0, p / 0.78);
        if (Math.Abs(op - row.PeakOpacity) > 0.015)
        {
            row.PeakOpacity = op;
            row.PeakBand.Opacity = op;
        }

        if (Math.Abs(bandW - row.PeakW) > 0.4)
        {
            row.PeakW = bandW;
            row.PeakBand.Width = bandW;
            row.PeakBand.Visibility = bandW > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static void HidePeak(AppRow row)
    {
        if (row.PeakW != 0)
        {
            row.PeakW = 0;
            row.PeakBand.Visibility = Visibility.Collapsed;
        }
    }

    private bool ClearRows()
    {
        bool had = _rows.Count > 0 || AppList.Children.Count > 0;
        AppList.Children.Clear();
        _rows.Clear();
        _order.Clear();
        _peakPoller.SetPidMap(new Dictionary<int, string>());
        return had;
    }

    private static void SetRowMuted(AppRow row, bool muted)
    {
        if (row.MutedVisual == muted) return;
        row.MutedVisual = muted;
        row.IconBadge.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
        row.IconVisual.Opacity = muted ? 0.45 : 1.0;
        row.Slider.Opacity = muted ? 0.42 : 1.0;
        row.Pct.Opacity = muted ? 0.7 : 1.0;
    }

    /* ================= row construction ================= */

    private static readonly string[] TileColors =
    {
        "#2C63E8", "#1DB954", "#0F7B8A", "#8B5CF6", "#D9468F", "#E07B39", "#3B82F6", "#0E9F6E"
    };

    /// <summary>One side of the live band: wide faint halo + narrower luminous core.</summary>
    private static Grid MakePeakSegment()
    {
        var seg = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Height = 26,
            Width = 0,
            Visibility = Visibility.Collapsed
        };
        var glow = new Border
        {
            Height = 10,
            CornerRadius = new CornerRadius(5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        glow.SetResourceReference(Border.BackgroundProperty, "LivePeakGlowBrush");
        var core = new Border
        {
            Height = 4,
            CornerRadius = new CornerRadius(2),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        core.SetResourceReference(Border.BackgroundProperty, "LivePeakBrush");
        seg.Children.Add(glow);
        seg.Children.Add(core);
        return seg;
    }

    private AppRow CreateRow(SessionInfo s)
    {
        string key = s.Key;

        var root = new Grid
        {
            Height = 50,
            Margin = new Thickness(20, 0, 14, 0),
            Background = Brushes.Transparent
        };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });

        // ---- icon + mute badge ----
        var iconBtn = new Button
        {
            Style = (Style)FindResource("IconButtonStyle"),
            ToolTip = $"{s.DisplayName} · 点击静音 / 滚轮调音量",
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var iconHost = new Grid { Width = 26, Height = 26, Background = Brushes.Transparent };
        FrameworkElement visual;
        if (s.IsSystem)
        {
            var sysText = new TextBlock
            {
                Text = "\uE767",
                FontFamily = (FontFamily)FindResource("GlyphFont"),
                FontSize = 15,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            sysText.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
            visual = sysText;
        }
        else
        {
            var img = IconHelper.FromPath(s.IconPath) ?? IconHelper.FromWindow(s.IconHwnd);
            if (img != null)
            {
                visual = new Image
                {
                    Source = img,
                    Width = 24,
                    Height = 24,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                string text = string.IsNullOrWhiteSpace(s.DisplayName) ? "?" : s.DisplayName.Trim()[..1].ToUpperInvariant();
                var tile = new Border
                {
                    Width = 24,
                    Height = 24,
                    CornerRadius = new CornerRadius(5),
                    Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(
                        TileColors[Math.Abs(s.DisplayName.GetHashCode()) % TileColors.Length])),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = text,
                        Foreground = Brushes.White,
                        FontWeight = FontWeights.SemiBold,
                        FontSize = 12,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                visual = tile;
            }
        }
        iconHost.Children.Add(visual);

        var badgeGlyph = new TextBlock
        {
            Text = "\uE74F",
            FontFamily = (FontFamily)FindResource("GlyphFont"),
            FontSize = 7.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        badgeGlyph.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        var badge = new Border
        {
            Width = 13,
            Height = 13,
            CornerRadius = new CornerRadius(6.5),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -4, -3),
            Visibility = Visibility.Collapsed,
            Child = badgeGlyph
        };
        badge.SetResourceReference(Border.BackgroundProperty, "CardBrush");
        badge.SetResourceReference(Border.BorderBrushProperty, "SetBorderBrush");
        iconHost.Children.Add(badge);
        iconBtn.Content = iconHost;

        Grid.SetColumn(iconBtn, 0);
        root.Children.Add(iconBtn);

        // ---- slider ----
        var slider = new Slider
        {
            Style = (Style)FindResource("FlyoutSliderStyle"),
            Minimum = 0,
            Maximum = 100,
            SmallChange = 1,
            LargeChange = WheelStep,
            Margin = new Thickness(14, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(slider, 1);
        root.Children.Add(slider);

        // Live output light band: one continuous halo + luminous core drawn OVER the slider fill
        // so it starts right at the left end of the track (an underlay would be hidden by the
        // accent-filled RepeatButton). No split around the thumb => no gap in the middle.
        var peakLayer = new Grid
        {
            Margin = new Thickness(14, 0, 6, 0),
            Height = 26,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            ClipToBounds = true
        };
        var peakBand = MakePeakSegment();
        peakLayer.Children.Add(peakBand);
        Grid.SetColumn(peakLayer, 1);
        root.Children.Add(peakLayer);

        // ---- percentage ----
        var pct = new TextBlock
        {
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 2, 0)
        };
        pct.SetResourceReference(TextBlock.ForegroundProperty, "PctBrush");
        Grid.SetColumn(pct, 2);
        root.Children.Add(pct);

        var row = new AppRow
        {
            Key = key,
            Pid = s.Pid,
            IsSystem = s.IsSystem,
            DisplayName = s.DisplayName,
            Root = root,
            IconBtn = iconBtn,
            IconVisual = visual,
            IconBadge = badge,
            Slider = slider,
            Pct = pct,
            PeakBand = peakBand,
            Session = s.Control,
            Controls = s.Controls
        };

        // ---- events ----
        slider.ValueChanged += (_, e) =>
        {
            if (_loading) return;
            pct.Text = $"{(int)Math.Round(e.NewValue)}";
            ApplyAppVolume(row);
        };
        WireSliderDrag(slider, dragging => row.Dragging = dragging);

        root.PreviewMouseWheel += (_, e) =>
        {
            e.Handled = true;
            double dir = e.Delta > 0 ? 1 : -1;
            slider.Value = Math.Clamp(slider.Value + dir * WheelStep, 0, 100);
        };

        iconBtn.Click += (_, _) =>
        {
            if (row.Session == null) return;
            bool? current = TrySessionMute(row.Session);
            if (!current.HasValue) return;
            bool newMute = !current.Value;
            SafeSetMute(row.Session, newMute);
            SetRowMuted(row, newMute);
            SaveAppSetting(row, newMute, null);
        };

        return row;
    }

    private void ApplyAppVolume(AppRow row)
    {
        if (row.Session == null) return;
        double v = row.Slider.Value;
        SafeSetVolume(row.Session, v / 100.0);
        SaveAppSetting(row, TrySessionMute(row.Session), v / 100.0);
    }

    private void SaveAppSetting(AppRow row, bool? mute, double? volume)
    {
        if (_outputId == null) return;
        try
        {
            var map = _settings.MapFor(_outputId);
            if (!map.TryGetValue(row.Key, out var entry))
            {
                entry = new AppVolumeSetting
                {
                    Volume = TrySessionVolume(row.Session) ?? 0,
                    Mute = TrySessionMute(row.Session) ?? false
                };
                map[row.Key] = entry;
            }
            if (mute.HasValue) entry.Mute = mute.Value;
            if (volume.HasValue) entry.Volume = volume.Value;
            _settings.SaveSoon();
        }
        catch { }
    }

    /* ================= NAudio safe wrappers ================= */

    /// <summary>Null (not 0) when the session could not be read, so the row keeps its last value.</summary>
    private static double? TrySessionVolume(AudioSessionControl? s)
    {
        try { return s == null ? null : s.SimpleAudioVolume.Volume; } catch { return null; }
    }

    private static bool? TrySessionMute(AudioSessionControl? s)
    {
        try { return s == null ? null : s.SimpleAudioVolume.Mute; } catch { return null; }
    }

    private static void SafeSetVolume(AudioSessionControl? s, double volume)
    {
        try
        {
            if (s == null) return;
            s.SimpleAudioVolume.Volume = (float)Math.Clamp(volume, 0.0, 1.0);
        }
        catch { }
    }

    private static void SafeSetMute(AudioSessionControl? s, bool mute)
    {
        try { if (s != null) s.SimpleAudioVolume.Mute = mute; }
        catch { }
    }

    private readonly Dictionary<string, string> _friendlyCache = new();

    /// <summary>FriendlyName opens the device property store (~100 ms on some machines); cache per device id.</summary>
    private string FriendlyOf(MMDevice? d)
    {
        if (d == null) return "";
        string id;
        try { id = d.ID; } catch { return ""; }
        if (_friendlyCache.TryGetValue(id, out var cached)) return cached;
        string name;
        try { name = d.FriendlyName ?? ""; } catch { name = ""; }
        _friendlyCache[id] = name;
        return name;
    }

    /// <summary>
    /// "扬声器 (EDIFIER M30)" → "EDIFIER M30" for the device toast, whose rows already carry the
    /// 扬声器 / 麦克风 caption. Names without a generic prefix are shown untouched.
    /// </summary>
    private static string ToastName(string friendly)
    {
        if (string.IsNullOrWhiteSpace(friendly)) return "";
        string s = friendly.Trim();
        int open = s.IndexOf('(');
        int close = s.LastIndexOf(')');
        if (open > 0 && close > open + 1)
        {
            string prefix = s[..open].Trim();
            string inner = s.Substring(open + 1, close - open - 1).Trim();
            bool generic = prefix is "扬声器" or "麦克风" or "耳机" or "头戴式耳机" or "通信耳机"
                or "Speakers" or "Speaker" or "Headphones" or "Headset" or "Microphone" or "Mic";
            if (generic && inner.Length > 0) return inner;
        }
        return s;
    }

    /// <summary>"扬声器 (EDIFIER M30)" → "EDIFIER M30" so it fits the compact chip.</summary>
    private static string ShortName(string friendly)
    {
        if (string.IsNullOrWhiteSpace(friendly)) return "—";
        int open = friendly.IndexOf('(');
        int close = friendly.LastIndexOf(')');
        if (open >= 0 && close > open + 1)
        {
            string inner = friendly.Substring(open + 1, close - open - 1).Trim();
            if (inner.Length > 0) return inner;
        }
        return friendly.Trim();
    }

    /* ================= slider / mute handlers ================= */

    private void SpkSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || SpkPct is null) return;
        SpkPct.Text = $"{(int)Math.Round(e.NewValue)}";
        var dev = _audio.DefaultOutput();
        _audio.SetVolume(dev, e.NewValue);
    }

    private void MicSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || MicPct is null) return;
        MicPct.Text = $"{(int)Math.Round(e.NewValue)}";
        var dev = _audio.DefaultInput();
        _audio.SetVolume(dev, e.NewValue);
    }

    private void SpkMute_Click(object sender, RoutedEventArgs e)
    {
        var dev = _audio.DefaultOutput();
        if (dev == null) return;
        bool? m = _audio.TryGetMute(dev);
        if (!m.HasValue) return;
        _audio.SetMute(dev, !m.Value);
        Refresh();
    }

    private void MicMute_Click(object sender, RoutedEventArgs e)
    {
        var dev = _audio.DefaultInput();
        if (dev == null) return;
        bool? m = _audio.TryGetMute(dev);
        if (!m.HasValue) return;
        _audio.SetMute(dev, !m.Value);
        Refresh();
    }

    /* ================= device menus ================= */

    private void MicChip_Click(object sender, RoutedEventArgs e) => OpenDeviceMenu(capture: true, MicChip, MicChev);
    private void SpkChip_Click(object sender, RoutedEventArgs e) => OpenDeviceMenu(capture: false, SpkChip, SpkChev);

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        int guard = 0;
        while (source != null && guard++ < 256)
        {
            if (ReferenceEquals(source, ancestor)) return true;
            try
            {
                source = source is Visual or System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(source)
                    : LogicalTreeHelper.GetParent(source);
            }
            catch { return false; }
        }
        return false;
    }

    /// <summary>Pressing the chip whose menu is already open closes it (toggle), instead of reopening.</summary>
    private void ChipPreviewDown(Button anchor, MouseButtonEventArgs e)
    {
        if (!DevicePopup.IsOpen || _menuClosing || !ReferenceEquals(_menuAnchor, anchor)) return;
        e.Handled = true;
        CloseDeviceMenu(animate: true);
    }

    /// <summary>
    /// Hides the device menu. With <paramref name="animate"/> it fades and slides down first
    /// (mirroring the open motion) instead of vanishing in one frame.
    /// </summary>
    private void CloseDeviceMenu(bool animate)
    {
        if (!DevicePopup.IsOpen)
        {
            _menuClosing = false;
            return;
        }
        _menuAnchor = null;
        SetChevron(MicChev, 0);
        SetChevron(SpkChev, 0);
        if (!animate)
        {
            _menuGen++;
            _menuClosing = false;
            DevicePopup.IsOpen = false;
            return;
        }
        if (_menuClosing) return; // exit animation already running
        _menuClosing = true;
        // Slide 250 ms + fade 220 ms: callers that must not stall this motion defer their work
        // with RunAfterMenuClose (Environment.TickCount64 based, so it also works after the
        // animation's Completed callback would have closed the popup).
        _menuCloseDeadline = Environment.TickCount64 + 270;
        int gen = ++_menuGen;
        // Mirror of the opening motion (slide down 10 px + fade 220 ms). Both animations start
        // from the current animated values, so clicking again mid-entrance continues smoothly
        // instead of snapping to full opacity and flashing before it fades.
        var slide = new DoubleAnimation(10, TimeSpan.FromMilliseconds(250))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        slide.Completed += (_, _) =>
        {
            if (gen != _menuGen) return;
            _menuClosing = false;
            DevicePopup.IsOpen = false;
        };
        fade.Completed += (_, _) =>
        {
            if (gen != _menuGen || !_menuClosing) return;
            // safety in case the slide callback was dropped
            _menuClosing = false;
            DevicePopup.IsOpen = false;
        };
        MenuSlide.BeginAnimation(TranslateTransform.YProperty, slide);
        MenuFade.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// Runs <paramref name="action"/> once the device menu's exit animation has finished. Choosing a
    /// device closes the menu with a 250 ms slide/fade, while the switch itself (a synchronous COM
    /// call) and the panel reset + tray resync that follow are heavy enough to drop every frame of
    /// that motion if they run inside the click handler. Everything that is not needed to start the
    /// exit animation is therefore deferred past the close; when no menu is closing the action runs
    /// immediately.
    /// </summary>
    public void RunAfterMenuClose(Action action)
    {
        long left = _menuCloseDeadline - Environment.TickCount64;
        if (left <= 0 || !DevicePopup.IsOpen)
        {
            try { action(); } catch { }
            return;
        }
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(left + 10) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try { action(); } catch { }
        };
        timer.Start();
    }

    /// <summary>
    /// Plays the device menu's exit motion (fade + slide down) and then closes the popup. Used when
    /// the menu is leaving to make room for the other chip's menu: the old popup stays where it
    /// is (above its own chip) while it fades away, and only after that the new popup opens above
    /// the other chip — never by re-placing one popup onto another target.
    /// </summary>
    private void AnimateOutThen(Action after)
    {
        if (!DevicePopup.IsOpen)
        {
            after();
            return;
        }
        _menuAnchor = null;
        SetChevron(MicChev, 0);
        SetChevron(SpkChev, 0);
        _menuClosing = true;
        int gen = ++_menuGen;
        var slide = new DoubleAnimation(10, TimeSpan.FromMilliseconds(250))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        bool done = false;
        void finish()
        {
            if (done) return;
            done = true;
            if (gen != _menuGen) return;
            _menuClosing = false;
            DevicePopup.IsOpen = false;
            after();
        }
        slide.Completed += (_, _) => finish();
        fade.Completed += (_, _) => finish();
        MenuSlide.BeginAnimation(TranslateTransform.YProperty, slide);
        MenuFade.BeginAnimation(OpacityProperty, fade);
    }

    private void OpenDeviceMenu(bool capture, Button anchor, TextBlock chevron)
    {
        ThemeManager.Apply();
        // Switching chips while the menu is on screen: the old menu slides/fades away above ITS
        // chip, then a fresh popup opens above the NEW chip. Reusing one popup and re-targeting
        // it (or closing/reopening it in the same frame) made the old list teleport onto the other
        // chip or vanish for a frame — the switch must read as "old menu closes, new menu opens".
        if (DevicePopup.IsOpen)
        {
            if (ReferenceEquals(_menuAnchor, anchor) && !_menuClosing)
            {
                // Same chip again (should normally be handled by ChipPreviewDown): restart cleanly.
                CloseDeviceMenu(animate: false);
            }
            else
            {
                AnimateOutThen(() => BuildAndOpenDeviceMenu(capture, anchor, chevron));
                return;
            }
        }
        BuildAndOpenDeviceMenu(capture, anchor, chevron);
    }

    private void BuildAndOpenDeviceMenu(bool capture, Button anchor, TextBlock chevron)
    {
        _menuGen++;
        _menuClosing = false;
        if (DevicePopup.IsOpen) DevicePopup.IsOpen = false;

        var devices = _audio.Devices(capture ? DataFlow.Capture : DataFlow.Render);
        string? defaultId = null;
        try
        {
            defaultId = capture ? _audio.DefaultInput()?.ID : _audio.DefaultOutput()?.ID;
        }
        catch { }

        // The visible pill is exactly as wide as the chip that opened it (the popup host wraps it
        // in a 10 px transparent shadow margin, which WPF centres on the placement target itself).
        double chipWidth = anchor.ActualWidth > 1 ? anchor.ActualWidth : 140;
        double menuWidth = Math.Max(84, chipWidth);

        MenuPanel.Children.Clear();
        MenuBorder.Width = menuWidth;
        string glyph = capture ? "\uE720" : "\uE767";
        var glyphFont = (FontFamily)FindResource("GlyphFont");

        // Fixed alphabetical list: Latin / digit device names first, then Chinese by pinyin.
        var items = new List<(MMDevice Dev, string Full, string Id, string Shown)>();
        foreach (var dev in devices)
        {
            try
            {
                string full = FriendlyOf(dev);
                items.Add((dev, full, dev.ID, ShortName(full)));
            }
            catch { }
        }
        items.Sort((a, b) => AudioService.CompareDisplayNames(a.Shown, b.Shown));

        _menuMarquee.Clear();
        foreach (var item in items)
        {
            var dev = item.Dev;
            string full = item.Full, id = item.Id, shown = item.Shown;

            var btn = new Button
            {
                Style = (Style)FindResource("MenuItemButtonStyle"),
                ToolTip = full
            };

            // Each row: green dot (current default) · microphone / speaker glyph · device name
            // ("K02BS", "EDIFIER M30" — the generic 扬声器 / 麦克风 prefix is dropped, like the
            // chip below). Names wider than the menu scroll sideways inside their clip.
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(21) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = string.Equals(id, defaultId, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Hidden
            };
            dot.SetResourceReference(Shape.FillProperty, "LiveBrush");
            Grid.SetColumn(dot, 0);
            grid.Children.Add(dot);

            var icon = new TextBlock
            {
                Text = glyph,
                FontFamily = glyphFont,
                FontSize = 15,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
            Grid.SetColumn(icon, 1);
            grid.Children.Add(icon);

            var clip = new Grid { ClipToBounds = true, VerticalAlignment = VerticalAlignment.Center };
            var label = new TextBlock
            {
                Text = shown,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
            var strip = new StackPanel { Orientation = Orientation.Horizontal };
            strip.Children.Add(label);
            clip.Children.Add(strip);
            Grid.SetColumn(clip, 2);
            grid.Children.Add(clip);
            _menuMarquee.Add((label, clip, strip));

            btn.Content = grid;
            btn.Click += (_, _) =>
            {
                if (_deviceSwitchInFlight) return;
                _deviceSwitchInFlight = true;
                CloseDeviceMenu(animate: true);
                // Our own menu choice: silence the device-switch toast for this change.
                _suppressToastUntil = Environment.TickCount64 + 1500;
                _pendingOutChange = _pendingInChange = false;
                _deviceToastTimer?.Stop();
                // SetDefault is a synchronous COM call (tens of ms, more on Bluetooth endpoints)
                // and the refresh that follows re-reads the new endpoint + sessions: both used to
                // run inside this click handler on the UI thread and froze the menu's close
                // animation for its entire duration. The COM switch now runs on a worker thread and
                // the panel refresh waits until the close animation has finished.
                string targetId = id;
                bool toCapture = capture;
                System.Threading.Tasks.Task.Run(() =>
                {
                    bool ok = false;
                    try { ok = PolicyConfig.SetDefaultEndpoint(targetId, toCapture); }
                    catch { }
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            _deviceSwitchInFlight = false;
                            if (!ok) return;
                            if (toCapture) _inputId = null; else _outputId = null;
                            RunAfterMenuClose(() => Refresh(force: true));
                        }));
                    }
                    catch { }
                });
            };
            MenuPanel.Children.Add(btn);
        }

        if (MenuPanel.Children.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "无设备",
                Margin = new Thickness(14, 8, 14, 8),
                HorizontalAlignment = HorizontalAlignment.Center,
                FontSize = 12.5
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
            MenuPanel.Children.Add(empty);
        }

        _menuAnchor = anchor;
        DevicePopup.PlacementTarget = anchor;
        DevicePopup.HorizontalOffset = (chipWidth - menuWidth) / 2.0;

        // Entrance: slide up 10 px + fade in from the chip's own position. Placement is set while
        // the popup is closed, so the popup opens directly above the clicked chip.
        MenuFade.BeginAnimation(OpacityProperty, null);
        MenuSlide.BeginAnimation(TranslateTransform.YProperty, null);
        MenuFade.Opacity = 0;
        MenuSlide.Y = 10;
        DevicePopup.IsOpen = true;

        var slide = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
        };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
        };
        MenuFade.BeginAnimation(OpacityProperty, fade);
        MenuSlide.BeginAnimation(TranslateTransform.YProperty, slide);

        SetChevron(chevron, 180);
        if (_menuMarquee.Count > 0)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(StartMenuMarquee));
    }

    /// <summary>Device names wider than their row scroll left / right while the menu is open.</summary>
    private void StartMenuMarquee()
    {
        if (!DevicePopup.IsOpen) return;
        foreach (var (label, clip, strip) in _menuMarquee)
        {
            // Measure the row against the width the popup is giving it (the popup host may still
            // be laying out on the first pass right after IsOpen), not the pre-layout values.
            clip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double avail = clip.ActualWidth, natural = label.ActualWidth;
            if (avail < 12 || natural <= avail + 1.5) continue;
            double travel = natural - avail + 2;
            var tt = new TranslateTransform();
            strip.RenderTransform = tt;
            var anim = new DoubleAnimation(0, -travel, TimeSpan.FromSeconds(Math.Clamp(travel / 26.0, 1.2, 4.0)))
            {
                BeginTime = TimeSpan.FromMilliseconds(650),
                AutoReverse = true,
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            tt.BeginAnimation(TranslateTransform.XProperty, anim);
        }
        _menuMarquee.Clear();
    }

    private void DevicePopup_Closed(object? sender, EventArgs e)
    {
        // Popup events can arrive a beat late: when the menu was already reopened (anchor switch
        // or rapid chip clicks), a stale Closed must not wipe the freshly opened menu (which
        // left it on screen but fully transparent).
        if (DevicePopup.IsOpen) return;
        _menuGen++;
        _menuClosing = false;
        MenuSlide.BeginAnimation(TranslateTransform.YProperty, null);
        MenuFade.BeginAnimation(OpacityProperty, null);
        MenuSlide.Y = 0;
        MenuFade.Opacity = 0;
        SetChevron(MicChev, 0);
        SetChevron(SpkChev, 0);
        _menuAnchor = null;
        _menuMarquee.Clear();
    }

    private static void SetChevron(TextBlock chev, double angle)
    {
        if (chev.RenderTransform is RotateTransform rt) rt.Angle = angle;
    }

    /* ================= settings panel ================= */

    private void SettingsBtn_Click(object sender, RoutedEventArgs e) => OpenSettings();
    private void BackBtn_Click(object sender, RoutedEventArgs e) => CloseSettings();

    /// <summary>Shows one page or the other without animation (used before the flyout appears).</summary>
    private void SnapPage(bool settings)
    {
        _pageGen++;
        _sizeGen++;
        _settingsShown = settings;
        _hotkeyCapture = 0;
        _pageSwitching = false;
        StopPeakLoop();
        HideConfirm();
        if (settings) LoadSettingsUi();

        Stage.BeginAnimation(HeightProperty, null);
        // A newly added session row (or the last one going away) sits in AppList with an explicit
        // Height but is not laid out yet: Measure() can report the previous row count (e.g. 207
        // instead of 257), so the card would open at last time's height and visibly jump when the
        // new row lays out. Force the pending layout before reading the height so the card opens
        // directly at its final height with every row already inside.
        try
        {
            AppList.UpdateLayout();
            if (settings) SettingsPanel.UpdateLayout();
        }
        catch { }
        double target = settings ? SettingsTotalHeight() : MainPageTotalHeight();
        if (!settings) _mainHeight = target;
        Stage.Height = target;

        MainPanel.Opacity = 1;
        MainSlide.X = 0;
        SettingsPanel.Opacity = settings ? 1 : 0;
        SettingsSlide.X = 0;
        MainPanel.BeginAnimation(OpacityProperty, null);
        MainSlide.BeginAnimation(TranslateTransform.XProperty, null);
        SettingsPanel.BeginAnimation(OpacityProperty, null);
        SettingsSlide.BeginAnimation(TranslateTransform.XProperty, null);
        MainPanel.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        SettingsPanel.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        MainPanel.IsHitTestVisible = true;
        SettingsPanel.IsHitTestVisible = true;
        Panel.SetZIndex(MainPanel, settings ? 0 : 1);
        Panel.SetZIndex(SettingsPanel, settings ? 1 : 0);
        Reposition();
    }

    /// <summary>Vertical window chrome around the page content (card margins + bottom padding).</summary>
    private double PageChrome() =>
        Card.Margin.Top + Card.Margin.Bottom + Card.Padding.Bottom + Card.BorderThickness.Top + Card.BorderThickness.Bottom;

    /// <summary>
    /// Unclamped desired height of a page. Layout reports DesiredSize capped by the window's current
    /// height — which is exactly wrong when a short page grows into the taller settings page, so the
    /// page is measured against infinite height here (temporarily visible if it is collapsed).
    /// </summary>
    private double PageHeight(FrameworkElement page)
    {
        var vis = page.Visibility;
        if (vis != Visibility.Visible) page.Visibility = Visibility.Visible;
        try
        {
            double availW = Math.Max(1,
                Width - Card.Margin.Left - Card.Margin.Right - Card.BorderThickness.Left - Card.BorderThickness.Right
                - Card.Padding.Left - Card.Padding.Right);
            page.Measure(new Size(availW, double.PositiveInfinity));
            double h = page.DesiredSize.Height;
            page.InvalidateMeasure();
            return h;
        }
        finally
        {
            if (vis != Visibility.Visible) page.Visibility = vis;
        }
    }

    /// <summary>Total window height needed by the settings page (fixed: nav + locked pane area).</summary>
    private double SettingsTotalHeight()
    {
        if (_settingsHeight <= 0) _settingsHeight = PageChrome() + PageHeight(SettingsPanel);
        return _settingsHeight;
    }

    private double MainPageTotalHeight() => PageChrome() + PageHeight(MainPanel);

    /// <summary>
    /// Cross-fade between pages using only compositor properties (Opacity + TranslateTransform)
    /// plus a single Stage.Height animation. The layered window itself is a fixed 408×480 surface
    /// that never resizes or moves during the transition — no window flicker, no content gap, no
    /// per-frame window resizing.
    /// </summary>
    private void AnimatePageChange(int gen, bool toSettings, double targetHeight)
    {
        var outgoing = toSettings ? MainPanel : SettingsPanel;
        var outgoingSlide = toSettings ? MainSlide : SettingsSlide;
        var incoming = toSettings ? SettingsPanel : MainPanel;
        var incomingSlide = toSettings ? SettingsSlide : MainSlide;

        _pageSwitching = true;
        StopPeakLoop();
        HideConfirm();

        Panel.SetZIndex(incoming, 2);
        Panel.SetZIndex(outgoing, 1);

        double from = Stage.ActualHeight > 0 ? Stage.ActualHeight : Stage.Height;
        double inX = toSettings ? 14 : -14;
        double outX = toSettings ? -8 : 8;

        outgoing.BeginAnimation(OpacityProperty, null);
        outgoingSlide.BeginAnimation(TranslateTransform.XProperty, null);
        outgoing.Visibility = Visibility.Visible;
        outgoing.Opacity = 1;
        outgoingSlide.X = 0;
        // The outgoing page is only still visible here so it can fade out; it must not keep
        // receiving hit tests or it shadows the incoming page for the whole transition (the
        // incoming page becomes visible underneath, but the outgoing page stays on top at the
        // higher z-index and swallows the press). The outgoing page becomes hit-testable again
        // when it is next shown (SnapPage / the next transition).
        outgoing.IsHitTestVisible = false;
        incoming.IsHitTestVisible = true;

        incoming.BeginAnimation(OpacityProperty, null);
        incomingSlide.BeginAnimation(TranslateTransform.XProperty, null);
        incoming.Visibility = Visibility.Visible;
        incoming.Opacity = 0;
        incomingSlide.X = inX;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        outgoing.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
        outgoingSlide.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(0, outX, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
        incoming.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(190))
        {
            BeginTime = TimeSpan.FromMilliseconds(25),
            EasingFunction = ease
        });
        incomingSlide.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(inX, 0, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });

        Stage.Height = from;
        Stage.BeginAnimation(HeightProperty, null);
        bool finished = false;
        var heightAnim = new DoubleAnimation(from, targetHeight, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
        };
        void Finish()
        {
            if (finished || gen != _pageGen) return;
            finished = true;
            Stage.Height = targetHeight;
            Stage.BeginAnimation(HeightProperty, null);

            incoming.Opacity = 1;
            incomingSlide.X = 0;
            incoming.BeginAnimation(OpacityProperty, null);
            incomingSlide.BeginAnimation(TranslateTransform.XProperty, null);
            incoming.Visibility = Visibility.Visible;
            incoming.IsHitTestVisible = true;
            Panel.SetZIndex(incoming, 1);

            outgoing.Opacity = 1;
            outgoingSlide.X = 0;
            outgoing.BeginAnimation(OpacityProperty, null);
            outgoingSlide.BeginAnimation(TranslateTransform.XProperty, null);
            outgoing.Visibility = Visibility.Collapsed;
            outgoing.IsHitTestVisible = true;
            Panel.SetZIndex(outgoing, 0);

            _pageSwitching = false;
            if (toSettings) StopPeakLoop();
            else
            {
                StartPeakLoop();
                if (_mainHeight <= 0) _mainHeight = MainPageTotalHeight();
            }
        }
        heightAnim.Completed += (_, _) => Finish();
        Stage.BeginAnimation(HeightProperty, heightAnim);
    }

    private void OpenSettings()
    {
        if (_settingsShown || !IsVisible) return;
        HideConfirm();
        CloseDeviceMenu(animate: false);
        _hotkeyCapture = 0;
        _settingsShown = true;
        StopPeakLoop();
        LoadSettingsUi();
        int gen = ++_pageGen;
        _sizeGen++;
        AnimatePageChange(gen, toSettings: true, SettingsTotalHeight());
    }

    private void CloseSettings()
    {
        if (!_settingsShown || !IsVisible) return;
        HideConfirm();
        HideDeviceToast(); // main volume page no longer shows the device-switch toast
        _hotkeyCapture = 0;
        _settingsShown = false;
        int gen = ++_pageGen;
        _sizeGen++;
        double target = _mainHeight > 0 ? _mainHeight : MainPageTotalHeight();
        _mainHeight = target;
        AnimatePageChange(gen, toSettings: false, target);
    }

    private void LoadSettingsUi()
    {
        _loadingSettings = true;
        AutoStartSwitch.IsChecked = _settings.Current.AutoStart;
        HideSystemSwitch.IsChecked = _settings.Current.HideSystemSounds;
        HideWallpaperSwitch.IsChecked = _settings.Current.HideWallpaper;
        VolumeOsdSwitch.IsChecked = _settings.Current.ShowVolumeOsd;
        DeviceToastSwitch.IsChecked = _settings.Current.DeviceSwitchToast;

        int step = Math.Clamp(_settings.Current.WheelStep, 1, 5);
        Step1.IsChecked = step == 1;
        Step2.IsChecked = step == 2;
        Step3.IsChecked = step == 3;
        Step4.IsChecked = step == 4;
        Step5.IsChecked = step == 5;

        var action = _settings.Current.TrayMiddleClick;
        MiddleMuteItem.IsChecked = action == TrayMiddleAction.ToggleMute;
        MiddleNextItem.IsChecked = action == TrayMiddleAction.NextOutput;
        MiddleNextInputItem.IsChecked = action == TrayMiddleAction.NextInput;
        _hotkeyCapture = 0;
        UpdateHotkeyTexts();

        // Every open starts on the 通用 tab (no animation; the pane area height is fixed anyway).
        GeneralNav.IsChecked = true;
        _loadingSettings = false;
        SnapSettingsTab(0);
    }

    /* ================= settings nav (horizontal icon tabs, fixed height) ================= */

    private void SettingsNav_Checked(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        if (sender is RadioButton rb && int.TryParse(rb.Tag?.ToString(), out int idx))
            SelectSettingsTab(idx, animate: true);
    }

    private void SnapSettingsTab(int idx)
    {
        _settingsTab = idx;
        var panes = new FrameworkElement[] { GeneralPane, TrayPane, NotifyPane, KeysPane };
        for (int i = 0; i < panes.Length; i++)
        {
            var p = panes[i];
            var tt = p.RenderTransform as TranslateTransform;
            p.BeginAnimation(OpacityProperty, null);
            tt?.BeginAnimation(TranslateTransform.XProperty, null);
            if (i == idx)
            {
                p.Visibility = Visibility.Visible;
                p.Opacity = 1;
                if (tt != null) tt.X = 0;
            }
            else
            {
                p.Visibility = Visibility.Collapsed;
                p.Opacity = 0;
                if (tt != null) tt.X = 0;
            }
        }
    }

    /// <summary>
    /// Switches the settings pane inside the fixed-height pane area: the card never changes height,
    /// the new pane just fades in with an 10 px slide (old pane collapses immediately, card colour
    /// behind it so there is no empty frame).
    /// </summary>
    private void SelectSettingsTab(int idx, bool animate)
    {
        if (idx < 0 || idx > 3) return;
        if (idx == _settingsTab)
        {
            if (!animate) SnapSettingsTab(idx);
            return;
        }
        if (_hotkeyCapture != 0)
        {
            _hotkeyCapture = 0;
            UpdateHotkeyTexts();
        }
        HideConfirm();
        _settingsTab = idx;

        var panes = new FrameworkElement[] { GeneralPane, TrayPane, NotifyPane, KeysPane };
        for (int i = 0; i < panes.Length; i++)
        {
            var p = panes[i];
            var tt = p.RenderTransform as TranslateTransform;
            p.BeginAnimation(OpacityProperty, null);
            tt?.BeginAnimation(TranslateTransform.XProperty, null);
            if (i == idx)
            {
                p.Visibility = Visibility.Visible;
                if (animate)
                {
                    p.Opacity = 0;
                    if (tt != null) tt.X = 10;
                    p.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
                    tt?.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(250))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
                }
                else
                {
                    p.Opacity = 1;
                    if (tt != null) tt.X = 0;
                }
            }
            else
            {
                p.Visibility = Visibility.Collapsed;
                p.Opacity = 0;
                if (tt != null) tt.X = 0;
            }
        }
    }

    /* ================= global hotkeys (5 slots) ================= */

    private (Button Box, TextBlock Text, Func<string?> Get, Action<string?> Set)[] HotkeySlots => new (Button, TextBlock, Func<string?>, Action<string?>)[]
    {
        (OutputHotkeyBox, OutputHotkeyText, () => _settings.Current.OutputHotkey, v => _settings.Current.OutputHotkey = v),
        (InputHotkeyBox, InputHotkeyText, () => _settings.Current.InputHotkey, v => _settings.Current.InputHotkey = v),
        (PanelHotkeyBox, PanelHotkeyText, () => _settings.Current.PanelHotkey, v => _settings.Current.PanelHotkey = v),
        (SpeakerMuteHotkeyBox, SpeakerMuteHotkeyText, () => _settings.Current.SpeakerMuteHotkey, v => _settings.Current.SpeakerMuteHotkey = v),
        (MicMuteHotkeyBox, MicMuteHotkeyText, () => _settings.Current.MicMuteHotkey, v => _settings.Current.MicMuteHotkey = v),
    };

    /// <summary>Right-click on a hotkey box resets it to 未设置 immediately (no confirmation).</summary>
    private void HotkeyBox_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (!_settingsShown) return;
        e.Handled = true;
        int which = Array.FindIndex(HotkeySlots, s => ReferenceEquals(sender, s.Box)) + 1;
        if (which <= 0) return;
        if (_hotkeyCapture == which)
        {
            _hotkeyCapture = 0;
            UpdateHotkeyTexts();
        }
        if (HotkeySlots[which - 1].Get() != null) SaveHotkey(which, null);
    }

    private void OutputHotkeyBox_Click(object sender, RoutedEventArgs e) => ToggleHotkeyCapture(1);
    private void InputHotkeyBox_Click(object sender, RoutedEventArgs e) => ToggleHotkeyCapture(2);
    private void PanelHotkeyBox_Click(object sender, RoutedEventArgs e) => ToggleHotkeyCapture(3);
    private void SpeakerMuteHotkeyBox_Click(object sender, RoutedEventArgs e) => ToggleHotkeyCapture(4);
    private void MicMuteHotkeyBox_Click(object sender, RoutedEventArgs e) => ToggleHotkeyCapture(5);

    private void ToggleHotkeyCapture(int which)
    {
        if (!_settingsShown) return;
        _hotkeyCapture = _hotkeyCapture == which ? 0 : which;
        UpdateHotkeyTexts();
    }

    private void UpdateHotkeyTexts()
    {
        if (PanelHotkeyText == null) return;
        for (int i = 0; i < HotkeySlots.Length; i++)
        {
            var slot = HotkeySlots[i];
            slot.Text.Text = _hotkeyCapture == i + 1 ? "请按下快捷键…" : HotkeySpec.Format(slot.Get());
            slot.Box.SetResourceReference(Border.BorderBrushProperty,
                _hotkeyCapture == i + 1 ? "AccentBrush" : "SetBorderBrush");
        }
    }

    /// <summary>Captures the next key combo while a hotkey box is armed. Returns true when consumed.</summary>
    private bool HandleHotkeyCapture(KeyEventArgs e)
    {
        if (_hotkeyCapture == 0) return false;
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.Apps or Key.None or Key.ImeProcessed or Key.DeadCharProcessed)
            return true;

        // Read physical modifier state directly: WPF's Keyboard.Modifiers can lag behind synthetic
        // or fast keyboard input and drop the first combo after a hotkey box is armed.
        uint mods = 0;
        if (IsDown(0x11) || IsDown(0xA2) || IsDown(0xA3)) mods |= HotkeySpec.ModCtrl;
        if (IsDown(0x12) || IsDown(0xA4) || IsDown(0xA5)) mods |= HotkeySpec.ModAlt;
        if (IsDown(0x10) || IsDown(0xA0) || IsDown(0xA1)) mods |= HotkeySpec.ModShift;
        if (IsDown(0x5B) || IsDown(0x5C)) mods |= HotkeySpec.ModWin;
        if (key == Key.Escape && mods == 0)
        {
            _hotkeyCapture = 0;
            UpdateHotkeyTexts();
            return true;
        }
        if ((key == Key.Back || key == Key.Delete) && mods == 0)
        {
            SaveHotkey(_hotkeyCapture, null);
            return true;
        }
        bool fnKey = key >= Key.F1 && key <= Key.F24;
        if (mods == 0 && !fnKey) return true; // a modifier (or a function key) is required

        uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return true;
        var spec = new HotkeySpec(mods, vk);
        if (!spec.IsValid) return true;
        SaveHotkey(_hotkeyCapture, spec);
        return true;
    }

    private void SaveHotkey(int which, HotkeySpec? spec)
    {
        if (which < 1 || which > HotkeySlots.Length) return;
        string? text = spec?.Serialize();
        // A combo can only belong to one action: clear any conflicting slot first.
        if (text != null)
            for (int i = 0; i < HotkeySlots.Length; i++)
                if (i != which - 1 && string.Equals(text, HotkeySlots[i].Get(), StringComparison.Ordinal))
                    HotkeySlots[i].Set(null);
        HotkeySlots[which - 1].Set(text);
        _settings.Save();
        _hotkeyCapture = 0;
        UpdateHotkeyTexts();
        HotkeysChanged?.Invoke();
    }

    private void AutoStartSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.Current.AutoStart = AutoStartSwitch.IsChecked == true;
        _settings.Save();
        _settings.ApplyAutoStart();
    }

    private void HideSystemSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.Current.HideSystemSounds = HideSystemSwitch.IsChecked == true;
        _settings.Save();
        Refresh(force: true);
    }

    private void HideWallpaperSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.Current.HideWallpaper = HideWallpaperSwitch.IsChecked == true;
        _settings.Save();
        Refresh(force: true);
    }

    private void VolumeOsdSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.Current.ShowVolumeOsd = VolumeOsdSwitch.IsChecked == true;
        _settings.Save();
        if (!_settings.Current.ShowVolumeOsd) _osd?.CloseNow();
    }

    private void DeviceToastSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.Current.DeviceSwitchToast = DeviceToastSwitch.IsChecked == true;
        _settings.Save();
        if (!_settings.Current.DeviceSwitchToast)
        {
            _pendingOutChange = _pendingInChange = false;
            _deviceToastTimer?.Stop();
            _deviceToast?.HideNow();
        }
    }

    private void WheelStep_Checked(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        if (sender is not RadioButton rb || !int.TryParse(rb.Tag?.ToString(), out int step)) return;
        step = Math.Clamp(step, 1, 5);
        if (_settings.Current.WheelStep == step) return;
        _settings.Current.WheelStep = step;
        _settings.Save();
    }

    private void TrayMiddle_Checked(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        if (sender is not RadioButton rb || !Enum.TryParse<TrayMiddleAction>(rb.Tag?.ToString(), out var action)) return;
        if (action == TrayMiddleAction.None) return;
        if (_settings.Current.TrayMiddleClick == action) return;
        _settings.Current.TrayMiddleClick = action;
        _settings.Save();
    }

    /* ================= reset confirmation (in-panel, replaces the native message box) ================= */

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (ConfirmLayer.Visibility == Visibility.Visible) return;
        ConfirmLayer.Opacity = 0;
        ConfirmLayer.Visibility = Visibility.Visible;
        ConfirmLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void CancelReset_Click(object sender, RoutedEventArgs e) => HideConfirm();

    private void HideConfirm()
    {
        if (ConfirmLayer.Visibility != Visibility.Visible) return;
        ConfirmLayer.BeginAnimation(OpacityProperty, null);
        ConfirmLayer.Opacity = 1;
        ConfirmLayer.Visibility = Visibility.Collapsed;
    }

    private void ConfirmReset_Click(object sender, RoutedEventArgs e)
    {
        HideConfirm();
        _settings.ResetToDefaults();
        _settings.ApplyAutoStart();
        LoadSettingsUi();
        _outputId = null;
        _inputId = null;
        _pendingOutChange = _pendingInChange = false;
        _deviceToastTimer?.Stop();
        _deviceToast?.HideNow();
        HotkeysChanged?.Invoke();
        Refresh(force: true);
    }
}
