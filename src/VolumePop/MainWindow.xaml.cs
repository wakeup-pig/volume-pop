using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using VolumePop.Services;

namespace VolumePop;

public partial class MainWindow : Window
{
    private const int WheelStep = 5;
    private const double SlideDistance = 36;   // px the flyout travels during the open / close animation
    // Native-feeling motion: long, soft landing (sine ease-out) and a gentle start when leaving.
    private static readonly TimeSpan OpenDuration = TimeSpan.FromMilliseconds(290);
    private static readonly TimeSpan CloseDuration = TimeSpan.FromMilliseconds(230);
    private static readonly TimeSpan PageHeightDuration = TimeSpan.FromMilliseconds(260);
    private const string RepoReleasesUrl = "https://github.com/wakeup-pig/volume-pop/releases";

    private readonly SettingsService _settings;
    private readonly AudioService _audio;
    private readonly Action<MMDevice?, bool?, double?>? _outputSync;
    private readonly DispatcherTimer _timer;

    private readonly Dictionary<string, AppRow> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = new();

    private string? _outputId;
    private string? _inputId;

    private bool _loading;
    private bool _refreshing;
    private bool _loadingSettings;
    private bool _allowClose;
    private bool _spkDragging;    private bool _micDragging;
    private bool _resetDialogOpen;
    private FrameworkElement? _menuAnchor;
    private string? _lastSpkName, _lastMicName, _lastSpkTip, _lastMicTip;
    private bool? _lastSpkMuted, _lastMicMuted;

    // flyout open/close state + animation generation (so stale Completed callbacks are ignored)
    private bool _isOpen;
    private bool _closing;
    private int _animGen;
    private long _lastAutoHideTick = long.MinValue / 2;

    private bool _settingsShown;
    private int _pageGen;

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
        public required int Pid { get; init; }
        public required bool IsSystem { get; init; }
        public required string DisplayName { get; set; }
        public required Grid Root { get; init; }
        public required Button IconBtn { get; init; }
        public required FrameworkElement IconVisual { get; init; }
        public required FrameworkElement IconBadge { get; init; }
        public required Slider Slider { get; init; }
        public required TextBlock Pct { get; init; }
        public AudioSessionControl? Session { get; set; }
        public bool Dragging { get; set; }
        public bool Applied { get; set; }
        public bool? MutedVisual { get; set; }
    }

    public MainWindow(SettingsService settings, AudioService audio, Action<MMDevice?, bool?, double?>? outputSync = null)
    {
        _settings = settings;
        _audio = audio;
        _outputSync = outputSync;
        InitializeComponent();

        try
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            VersionRun.Text = " v" + (v != null ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.0.0");
        }
        catch { }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _timer.Tick += (_, _) => Refresh();

        Loaded += (_, _) =>
        {
            LoadSettingsUi();
            Refresh(force: true);
        };

        Deactivated += (_, _) =>
        {
            if (DevicePopup.IsOpen || _resetDialogOpen) return;
            HidePanel();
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
            if (e.Key != Key.Escape) return;
            if (DevicePopup.IsOpen)
            {
                DevicePopup.IsOpen = false;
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
            if (SpkSlider.IsEnabled)
                SpkSlider.Value = Math.Clamp(SpkSlider.Value + (e.Delta > 0 ? WheelStep : -WheelStep), 0, 100);
        };
        MicRow.PreviewMouseWheel += (_, e) =>
        {
            e.Handled = true;
            if (MicSlider.IsEnabled)
                MicSlider.Value = Math.Clamp(MicSlider.Value + (e.Delta > 0 ? WheelStep : -WheelStep), 0, 100);
        };

        WireSliderDrag(SpkSlider, dragging => _spkDragging = dragging);
        WireSliderDrag(MicSlider, dragging => _micDragging = dragging);
    }

    /// <summary>
    /// Native-like slider dragging: pressing anywhere on the track moves the thumb to the pointer and
    /// keeps following it smoothly until release (WPF's built-in track click only jumps once and then
    /// ignores the drag, which made the volume change in steps).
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

        slider.PreviewMouseLeftButtonDown += (_, e) =>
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
        };
        slider.PreviewMouseMove += (_, e) =>
        {
            if (!dragging) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                End(true);
                return;
            }
            slider.Value = Math.Round(ValueAt(e.GetPosition(slider).X - grabOffset));
            e.Handled = true;
        };
        slider.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!dragging) return;
            End(true);
            e.Handled = true;
        };
        slider.LostMouseCapture += (_, _) => End(false);
        slider.IsEnabledChanged += (_, _) => End(true);
    }

    /* ================= show / hide ================= */

    public void AllowClose() => _allowClose = true;

    public void ShowNearTray(bool showSettings = false)
    {
        ThemeManager.Apply();
        SnapPage(showSettings);

        _animGen++;
        int gen = _animGen;
        _closing = false;
        _isOpen = true;

        // Read live volumes before the first frame is rendered, so opening never flashes 0 %.
        Refresh(force: true);

        bool wasVisible = IsVisible;
        double currentY = CardSlide.Y; // animated value, if a close was still in flight
        CardSlide.BeginAnimation(TranslateTransform.YProperty, null);

        if (!wasVisible)
        {
            // The window always sits at its final spot (bottom edge on the taskbar's top edge).
            // The card starts translated below that edge and rises while the window clips it.
            CardSlide.Y = SlideDistance;
            Opacity = 1;
            Left = SystemParameters.WorkArea.Right - (ActualWidth > 0 ? ActualWidth : Width);
            Show();
            UpdateLayout();
        }
        else
        {
            CardSlide.Y = currentY;
        }
        Reposition();

        Activate();
        Topmost = true;

        double from = wasVisible ? currentY : SlideDistance;
        var slide = new DoubleAnimation(from, 0, OpenDuration)
        {
            // fast lift-off then a soft landing, like the native taskbar flyouts
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        slide.Completed += (_, _) =>
        {
            if (gen != _animGen) return;
            CardSlide.BeginAnimation(TranslateTransform.YProperty, null);
            CardSlide.Y = 0;
        };
        CardSlide.BeginAnimation(TranslateTransform.YProperty, slide);

        _timer.Start();
    }

    public void ToggleFromTray()
    {
        if (_isOpen)
        {
            HidePanel();
            return;
        }
        // Clicking the tray icon deactivates the flyout right before this event arrives
        // (which already started the close); treat that click as "close", not "open again".
        if (Environment.TickCount64 - _lastAutoHideTick < 280) return;
        ShowNearTray();
    }

    /// <summary>
    /// Called by the endpoint notification callback the moment the default output volume / mute
    /// changes from anywhere (system slider, media keys, other mixers), so the open flyout follows
    /// smoothly instead of stepping once per second.
    /// </summary>
    public void OnDefaultOutputVolumeChanged(bool muted, double volumePercent)
    {
        if (!IsVisible || _closing) return;
        try
        {
            SetDeviceMute(SpkGlyph, SpkMuteBtn, ref _lastSpkMuted, muted, "\uE767", "\uE74F");
            if (_spkDragging) return; // our own slider already tracks the pointer
            _loading = true;
            try
            {
                double v = Math.Clamp(volumePercent, 0.0, 100.0);
                if (Math.Abs(SpkSlider.Value - v) > 0.01) SpkSlider.Value = v;
                string pct = $"{(int)Math.Round(v)}%";
                if (SpkPct.Text != pct) SpkPct.Text = pct;
            }
            finally { _loading = false; }
        }
        catch { }
    }

    /// <summary>Re-read the device state right away (e.g. after the default output device changed).</summary>
    public void RefreshNow()
    {
        if (IsVisible && !_closing) Refresh(force: true);
    }

    public void ToggleSpeakerMuteFromTray()
    {
        var dev = _audio.DefaultOutput();
        if (dev == null) return;
        bool? m = _audio.TryGetMute(dev);
        if (!m.HasValue) return;
        _audio.SetMute(dev, !m.Value);
        if (IsVisible) Refresh();
    }

    public void NudgeSpeakerVolumeFromTray(int deltaPercent)
    {
        var dev = _audio.DefaultOutput();
        if (dev == null) return;
        double? v = _audio.TryGetVolume(dev);
        if (!v.HasValue) return;
        _audio.SetVolume(dev, v.Value + deltaPercent);
        if (IsVisible) Refresh();
    }

    private void HidePanel()
    {
        if (!_isOpen && !_closing)
        {
            // already hidden / hiding, just make sure the timer is idle
            _timer.Stop();
            return;
        }

        _isOpen = false;
        _lastAutoHideTick = Environment.TickCount64;
        DevicePopup.IsOpen = false;
        _timer.Stop();

        if (!IsVisible || _closing)
            return;

        _closing = true;
        int gen = ++_animGen;

        // Slide down behind the taskbar's top edge; the window clips the card as it leaves.
        CardSlide.BeginAnimation(TranslateTransform.YProperty, null);
        double from = CardSlide.Y;
        var slide = new DoubleAnimation(from, SlideDistance, CloseDuration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        slide.Completed += (_, _) =>
        {
            if (gen != _animGen) return;
            FinishHide();
        };
        CardSlide.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void FinishHide()
    {
        _closing = false;
        _animGen++;
        CardSlide.BeginAnimation(TranslateTransform.YProperty, null);
        CardSlide.Y = 0;
        Hide();

        // give the memory back to Windows while living quietly in the tray
        try
        {
            GC.Collect();
            NativeMethods.EmptyWorkingSet(NativeMethods.GetCurrentProcess());
        }
        catch { }
    }

    private static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        public static extern IntPtr GetCurrentProcess();

        [System.Runtime.InteropServices.DllImport("psapi.dll")]
        public static extern bool EmptyWorkingSet(IntPtr hProcess);
    }

    private void Reposition()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - ActualWidth;
        Top = wa.Bottom - ActualHeight;
    }

    /* ================= refresh loop ================= */

    private void Refresh(bool force = false)
    {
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
                        string pct = $"{(int)Math.Round(v.Value)}%";
                        if (SpkPct.Text != pct) SpkPct.Text = pct;
                    }
                }
                bool? spkMute = _audio.TryGetMute(outDev);
                SetDeviceMute(SpkGlyph, SpkMuteBtn, ref _lastSpkMuted, spkMute, "\uE767", "\uE74F");
                _outputSync?.Invoke(outDev, spkMute, spkVol);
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
                        string pct = $"{(int)Math.Round(v.Value)}%";
                        if (MicPct.Text != pct) MicPct.Text = pct;
                    }
                }
                SetDeviceMute(MicGlyph, MicMuteBtn, ref _lastMicMuted, _audio.TryGetMute(inDev), "\uE720", "\uEC54");
            }
            else
            {
                _lastMicName = null;
                MicChipName.Text = "无设备";
                MicSlider.IsEnabled = false;
            }

            // ---- application sessions on the default output ----
            if (outDev != null)
                RefreshSessions(outDev, outId, force);
            else
                ClearRows();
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

    private static void SetDeviceMute(TextBlock glyph, Button btn, ref bool? last, bool? muted, string normalGlyph, string mutedGlyph)
    {
        if (!muted.HasValue) return; // read failure: keep the previous visual
        bool m = muted.Value;
        if (last == m) return;
        last = m;
        glyph.Text = m ? mutedGlyph : normalGlyph;
        btn.Opacity = m ? 0.6 : 1.0;
    }

    private void RefreshSessions(MMDevice outDev, string? outId, bool force)
    {
        var sessions = _audio.GetSessions(outDev, !_settings.Current.HideSystemSounds, _settings.Current.HideWallpaper, Environment.ProcessId);
        var map = outId != null ? _settings.MapFor(outId) : null;
        bool changed = false;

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
            }
            row.Session = s.Control;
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
                    string pct = $"{(int)Math.Round(v)}%";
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

        // keep row order stable
        int index = 0;
        foreach (var k in _order.ToList())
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
    }

    private void ClearRows()
    {
        AppList.Children.Clear();
        _rows.Clear();
        _order.Clear();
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
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });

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
            visual = new TextBlock
            {
                Text = "\uE767",
                FontFamily = (FontFamily)FindResource("GlyphFont"),
                FontSize = 15,
                Foreground = (Brush)FindResource("InkBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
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

        var badge = new Border
        {
            Width = 13,
            Height = 13,
            CornerRadius = new CornerRadius(6.5),
            Background = (Brush)FindResource("CardBrush"),
            BorderBrush = (Brush)FindResource("SetBorderBrush"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -4, -3),
            Visibility = Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = "\uE74F",
                FontFamily = (FontFamily)FindResource("GlyphFont"),
                FontSize = 7.5,
                Foreground = (Brush)FindResource("InkBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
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
            Margin = new Thickness(14, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(slider, 1);
        root.Children.Add(slider);

        // ---- percentage ----
        var pct = new TextBlock
        {
            FontSize = 12.5,
            Foreground = (Brush)FindResource("PctBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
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
            Session = s.Control
        };

        // ---- events ----
        slider.ValueChanged += (_, e) =>
        {
            if (_loading) return;
            pct.Text = $"{(int)Math.Round(e.NewValue)}%";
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
        SpkPct.Text = $"{(int)Math.Round(e.NewValue)}%";
        var dev = _audio.DefaultOutput();
        _audio.SetVolume(dev, e.NewValue);
    }

    private void MicSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || MicPct is null) return;
        MicPct.Text = $"{(int)Math.Round(e.NewValue)}%";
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
    private void OpenDeviceMenu(bool capture, Button anchor, TextBlock chevron)
    {
        if (DevicePopup.IsOpen)
        {
            DevicePopup.IsOpen = false;
            if (ReferenceEquals(_menuAnchor, anchor)) return;
        }

        var devices = _audio.Devices(capture ? DataFlow.Capture : DataFlow.Render);
        string? defaultId = null;
        try
        {
            defaultId = capture ? _audio.DefaultInput()?.ID : _audio.DefaultOutput()?.ID;
        }
        catch { }

        MenuPanel.Children.Clear();
        int width = capture ? 214 : 224;
        MenuBorder.Width = width;

        foreach (var dev in devices)
        {
            string name;
            string id;
            try { name = FriendlyOf(dev); id = dev.ID; }
            catch { continue; }

            var btn = new Button
            {
                Style = (Style)FindResource("MenuItemButtonStyle"),
                ToolTip = name
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = (Brush)FindResource("LiveBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 9, 0),
                Visibility = string.Equals(id, defaultId, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Hidden
            };
            Grid.SetColumn(dot, 0);
            grid.Children.Add(dot);

            var tb = new TextBlock
            {
                Text = name,
                FontSize = 13.5,
                Foreground = (Brush)FindResource("InkBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(tb, 1);
            grid.Children.Add(tb);

            btn.Content = grid;
            btn.Click += (_, _) =>
            {
                bool ok = AudioService.SetDefault(dev, capture);
                DevicePopup.IsOpen = false;
                if (ok)
                {
                    if (capture) _inputId = null; else _outputId = null;
                    Refresh(force: true);
                }
            };
            MenuPanel.Children.Add(btn);
        }

        if (MenuPanel.Children.Count == 0)
            MenuPanel.Children.Add(new TextBlock
            {
                Text = "未找到可用设备",
                Margin = new Thickness(14, 8, 14, 8),
                Foreground = (Brush)FindResource("SubTextBrush"),
                FontSize = 12.5
            });

        _menuAnchor = anchor;
        DevicePopup.PlacementTarget = anchor;
        DevicePopup.HorizontalOffset = (anchor.ActualWidth - (width + 20)) / 2.0;

        // Slide up + fade in, like the native flyout.
        MenuSlide.BeginAnimation(TranslateTransform.YProperty, null);
        MenuBorder.BeginAnimation(OpacityProperty, null);
        MenuSlide.Y = 10;
        MenuBorder.Opacity = 0;
        DevicePopup.IsOpen = true;

        var slide = new DoubleAnimation(0, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
        };
        var fade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseOut }
        };
        MenuSlide.BeginAnimation(TranslateTransform.YProperty, slide);
        MenuBorder.BeginAnimation(OpacityProperty, fade);

        SetChevron(chevron, 180);
    }

    private void DevicePopup_Closed(object? sender, EventArgs e)
    {
        MenuSlide.BeginAnimation(TranslateTransform.YProperty, null);
        MenuBorder.BeginAnimation(OpacityProperty, null);
        MenuSlide.Y = 0;
        MenuBorder.Opacity = 0;
        SetChevron(MicChev, 0);
        SetChevron(SpkChev, 0);
        _menuAnchor = null;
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
        _settingsShown = settings;
        if (settings) LoadSettingsUi();

        BeginAnimation(HeightProperty, null);
        if (SizeToContent != SizeToContent.Height) SizeToContent = SizeToContent.Height;

        MainPanel.BeginAnimation(OpacityProperty, null);
        MainSlide.BeginAnimation(TranslateTransform.XProperty, null);
        SettingsPanel.BeginAnimation(OpacityProperty, null);
        SettingsSlide.BeginAnimation(TranslateTransform.XProperty, null);

        MainPanel.Opacity = 1;
        MainSlide.X = 0;
        SettingsPanel.Opacity = settings ? 1 : 0;
        SettingsSlide.X = 0;

        MainPanel.Visibility = settings ? Visibility.Collapsed : Visibility.Visible;
        SettingsPanel.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Vertical window chrome around the page content (card margins + bottom padding).</summary>
    private double PageChrome() =>
        Card.Margin.Top + Card.Margin.Bottom + Card.Padding.Bottom + Card.BorderThickness.Top + Card.BorderThickness.Bottom;

    /// <summary>
    /// Horizontal page change: the outgoing page slides out and fades while the incoming page slides
    /// in on top of it; the window height glides between the two page heights instead of snapping,
    /// so nothing flashes blank or jumps.
    /// </summary>
    private void AnimatePageChange(int gen, bool toSettings, double h0, double targetHeight)
    {
        var outgoing = toSettings ? MainPanel : SettingsPanel;
        var outgoingSlide = toSettings ? MainSlide : SettingsSlide;
        var incoming = toSettings ? SettingsPanel : MainPanel;
        var incomingSlide = toSettings ? SettingsSlide : MainSlide;
        double outX = toSettings ? -20 : 20;
        double inX = toSettings ? 26 : -20;

        // outgoing: fade + slide away, then collapse
        var outSlideAnim = new DoubleAnimation(outX, TimeSpan.FromMilliseconds(170))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        var outFade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        outFade.Completed += (_, _) =>
        {
            if (gen != _pageGen) return;
            outgoing.BeginAnimation(OpacityProperty, null);
            outgoingSlide.BeginAnimation(TranslateTransform.XProperty, null);
            outgoing.Opacity = 1;
            outgoingSlide.X = 0;
            outgoing.Visibility = Visibility.Collapsed;
        };
        outgoing.BeginAnimation(OpacityProperty, outFade);
        outgoingSlide.BeginAnimation(TranslateTransform.XProperty, outSlideAnim);

        // incoming: rises in on top of the fading page
        incoming.Opacity = 0;
        incomingSlide.X = inX;
        var inFade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(220))
        {
            BeginTime = TimeSpan.FromMilliseconds(30),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var inSlide = new DoubleAnimation(0, TimeSpan.FromMilliseconds(260))
        {
            BeginTime = TimeSpan.FromMilliseconds(20),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        inSlide.Completed += (_, _) =>
        {
            if (gen != _pageGen) return;
            incoming.BeginAnimation(OpacityProperty, null);
            incomingSlide.BeginAnimation(TranslateTransform.XProperty, null);
            incoming.Opacity = 1;
            incomingSlide.X = 0;
        };
        incoming.BeginAnimation(OpacityProperty, inFade);
        incomingSlide.BeginAnimation(TranslateTransform.XProperty, inSlide);

        // window height: animate in manual mode (bottom edge stays on the taskbar), then hand back to auto
        var heightAnim = new DoubleAnimation(h0, targetHeight, PageHeightDuration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        heightAnim.Completed += (_, _) =>
        {
            if (gen != _pageGen) return;
            BeginAnimation(HeightProperty, null);
            Height = targetHeight;
            SizeToContent = SizeToContent.Height;
        };
        BeginAnimation(HeightProperty, heightAnim);
    }

    private void OpenSettings()
    {
        if (_settingsShown || !IsVisible) return;
        DevicePopup.IsOpen = false;
        _settingsShown = true;
        LoadSettingsUi();
        int gen = ++_pageGen;

        double h0 = ActualHeight;
        double chrome = PageChrome();

        MainPanel.BeginAnimation(OpacityProperty, null);
        MainSlide.BeginAnimation(TranslateTransform.XProperty, null);
        MainPanel.Opacity = 1;
        MainSlide.X = 0;

        // Measure the incoming page behind the still-visible main page, with a fixed window height.
        SizeToContent = SizeToContent.Manual;
        Height = h0;
        SettingsPanel.BeginAnimation(OpacityProperty, null);
        SettingsSlide.BeginAnimation(TranslateTransform.XProperty, null);
        SettingsPanel.Opacity = 0;
        SettingsSlide.X = 26;
        SettingsPanel.Visibility = Visibility.Visible;
        UpdateLayout();
        double target = chrome + SettingsPanel.DesiredSize.Height;

        AnimatePageChange(gen, toSettings: true, h0, target);
    }

    private void CloseSettings()
    {
        if (!_settingsShown || !IsVisible) return;
        _settingsShown = false;
        int gen = ++_pageGen;

        double h0 = ActualHeight;
        double chrome = PageChrome();

        SettingsPanel.BeginAnimation(OpacityProperty, null);
        SettingsSlide.BeginAnimation(TranslateTransform.XProperty, null);
        SettingsPanel.Opacity = 1;
        SettingsSlide.X = 0;

        // Bring the main page back (transparent) so its desired height can be measured without a jump.
        SizeToContent = SizeToContent.Manual;
        Height = h0;
        MainPanel.BeginAnimation(OpacityProperty, null);
        MainSlide.BeginAnimation(TranslateTransform.XProperty, null);
        MainPanel.Opacity = 0;
        MainSlide.X = -20;
        MainPanel.Visibility = Visibility.Visible;
        UpdateLayout();
        double target = chrome + MainPanel.DesiredSize.Height;

        AnimatePageChange(gen, toSettings: false, h0, target);
    }

    private void LoadSettingsUi()
    {
        _loadingSettings = true;
        AutoStartSwitch.IsChecked = _settings.Current.AutoStart;
        HideSystemSwitch.IsChecked = _settings.Current.HideSystemSounds;
        HideWallpaperSwitch.IsChecked = _settings.Current.HideWallpaper;
        _loadingSettings = false;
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

    private void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(RepoReleasesUrl)
            {
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _resetDialogOpen = true;
        MessageBoxResult result;
        try
        {
            result = MessageBox.Show(this,
                "确定恢复默认设置吗？\n会重置开关、以及为各输出设备记忆的应用音量配置。",
                "VolumePop", MessageBoxButton.YesNo, MessageBoxImage.Question);
        }
        finally
        {
            _resetDialogOpen = false;
        }
        if (result != MessageBoxResult.Yes) return;

        _settings.ResetToDefaults();
        _settings.ApplyAutoStart();
        LoadSettingsUi();
        _outputId = null;
        _inputId = null;
        Refresh(force: true);
    }
}
