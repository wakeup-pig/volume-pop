using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using VolumePop.Services;

namespace VolumePop;

public partial class MainWindow : Window
{
    private const int WheelStep = 5;
    private const string RepoReleasesUrl = "https://github.com/wakeup-pig/volume-pop/releases";

    private readonly SettingsService _settings;
    private readonly AudioService _audio;
    private readonly DispatcherTimer _timer;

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
    private FrameworkElement? _menuAnchor;
    private string? _lastSpkName, _lastMicName, _lastSpkTip, _lastMicTip;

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
        public required string DisplayName { get; init; }
        public required Grid Root { get; init; }
        public required Button IconBtn { get; init; }
        public required Slider Slider { get; init; }
        public required TextBlock Pct { get; init; }
        public AudioSessionControl? Session { get; set; }
        public bool Dragging { get; set; }
        public bool Applied { get; set; }
        public bool IconLoaded { get; init; }
    }

    public MainWindow(SettingsService settings, AudioService audio)
    {
        _settings = settings;
        _audio = audio;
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
            if (DevicePopup.IsOpen) return;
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
            if (SettingsPanel.Visibility == Visibility.Visible) CloseSettings();
            else HidePanel();
        };

        SizeChanged += (_, _) =>
        {
            if (IsVisible) Reposition();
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

        SpkSlider.PreviewMouseLeftButtonDown += (_, _) => _spkDragging = true;
        SpkSlider.PreviewMouseLeftButtonUp += (_, _) => _spkDragging = false;
        SpkSlider.LostMouseCapture += (_, _) => _spkDragging = false;
        MicSlider.PreviewMouseLeftButtonDown += (_, _) => _micDragging = true;
        MicSlider.PreviewMouseLeftButtonUp += (_, _) => _micDragging = false;
        MicSlider.LostMouseCapture += (_, _) => _micDragging = false;
    }

    /* ================= show / hide ================= */

    public void AllowClose() => _allowClose = true;

    public void ShowNearTray(bool showSettings = false)
    {
        ThemeManager.Apply();
        if (showSettings) OpenSettings();
        else CloseSettings();

        if (!IsVisible)
        {
            Show();
        }
        UpdateLayout();
        Reposition();
        Activate();
        Topmost = true;

        _timer.Start();
        Refresh(force: true);
    }

    public void ToggleFromTray()
    {
        if (IsVisible) HidePanel();
        else ShowNearTray();
    }

    public void ToggleSpeakerMuteFromTray()
    {
        var dev = _audio.DefaultOutput();
        if (dev == null) return;
        _audio.SetMute(dev, !_audio.GetMute(dev));
        if (IsVisible) Refresh();
    }

    public void NudgeSpeakerVolumeFromTray(int deltaPercent)
    {
        var dev = _audio.DefaultOutput();
        if (dev == null) return;
        _audio.SetVolume(dev, _audio.GetVolume(dev) + deltaPercent);
        if (IsVisible) Refresh();
    }

    private void HidePanel()
    {
        DevicePopup.IsOpen = false;
        _timer.Stop();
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
                if (!_spkDragging)
                {
                    double v = _audio.GetVolume(outDev);
                    if (Math.Abs(SpkSlider.Value - v) > 0.05) SpkSlider.Value = v;
                    string pct = $"{(int)Math.Round(v)}%";
                    if (SpkPct.Text != pct) SpkPct.Text = pct;
                }
                SpkMuteBtn.Opacity = _audio.GetMute(outDev) ? 0.38 : 1.0;
            }
            else
            {
                SpkChipName.Text = "无设备";
                SpkSlider.IsEnabled = false;
            }

            // ---- microphone row / chip ----
            if (inDev != null)
            {
                string full = FriendlyOf(inDev);
                SetChipText(MicChipName, MicChip, ref _lastMicName, ShortName(full));
                SetToolTip(MicChip, ref _lastMicTip, "当前麦克风：" + full + " · 点击切换");
                if (!_micDragging)
                {
                    double v = _audio.GetVolume(inDev);
                    if (Math.Abs(MicSlider.Value - v) > 0.05) MicSlider.Value = v;
                    string pct = $"{(int)Math.Round(v)}%";
                    if (MicPct.Text != pct) MicPct.Text = pct;
                }
                MicMuteBtn.Opacity = _audio.GetMute(inDev) ? 0.38 : 1.0;
            }
            else
            {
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

    private void RefreshSessions(MMDevice outDev, string? outId, bool force)
    {
        var sessions = _audio.GetSessions(outDev, _settings.Current.ShowSystemSounds, Environment.ProcessId);
        var map = outId != null ? _settings.MapFor(outId) : null;
        bool changed = false;

        var alive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sessions)
        {
            string key = s.IsSystem ? "sys" : s.Pid.ToString();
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

            // apply remembered per-device configuration
            AppVolumeSetting? saved = null;
            if (map != null)
            {
                if (!map.TryGetValue(key, out saved))
                {
                    saved = new AppVolumeSetting
                    {
                        Volume = SafeGetVolume(s.Control),
                        Mute = SafeGetMute(s.Control)
                    };
                    map[key] = saved;
                    changed = true;
                }
                if (!row.Applied || force)
                {
                    SafeSetVolume(s.Control, saved.Volume);
                    SafeSetMute(s.Control, saved.Mute);
                    row.Applied = true;
                }
            }

            // reflect current values into the row
            bool muted = SafeGetMute(s.Control);
            row.IconBtn.Opacity = muted ? 0.38 : 1.0;
            if (!row.Dragging && !row.Slider.IsMouseCaptureWithin)
            {
                double v = SafeGetVolume(s.Control) * 100.0;
                if (Math.Abs(row.Slider.Value - v) > 0.05) row.Slider.Value = v;
                string pct = $"{(int)Math.Round(v)}%";
                if (row.Pct.Text != pct) row.Pct.Text = pct;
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

    /* ================= row construction ================= */

    private static readonly string[] TileColors =
    {
        "#2C63E8", "#1DB954", "#0F7B8A", "#8B5CF6", "#D9468F", "#E07B39", "#3B82F6", "#0E9F6E"
    };

    private AppRow CreateRow(SessionInfo s)
    {
        string key = s.IsSystem ? "sys" : s.Pid.ToString();

        var root = new Grid
        {
            Height = 50,
            Margin = new Thickness(20, 0, 14, 0),
            Background = Brushes.Transparent
        };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });

        // ---- icon button ----
        var iconBtn = new Button
        {
            Style = (Style)FindResource("IconButtonStyle"),
            ToolTip = $"{s.DisplayName} · 点击静音 / 滚轮调音量",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        bool iconLoaded = false;
        if (s.IsSystem)
        {
            iconBtn.Content = new TextBlock
            {
                Text = "\uE767",
                FontFamily = (FontFamily)FindResource("GlyphFont"),
                FontSize = 15,
                Foreground = (Brush)FindResource("InkBrush")
            };
        }
        else
        {
            var img = IconHelper.FromProcess(s.Pid);
            if (img != null)
            {
                iconBtn.Content = new Image
                {
                    Source = img,
                    Width = 24,
                    Height = 24,
                    Stretch = Stretch.Uniform
                };
                iconLoaded = true;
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
                        TileColors[Math.Abs(s.DisplayName.GetHashCode()) % TileColors.Length]))
                };
                tile.Child = new TextBlock
                {
                    Text = text,
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                iconBtn.Content = tile;
            }
        }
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
            FontSize = 13.5,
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
            Slider = slider,
            Pct = pct,
            Session = s.Control,
            IconLoaded = iconLoaded
        };

        // ---- events ----
        slider.ValueChanged += (_, e) =>
        {
            if (_loading) return;
            pct.Text = $"{(int)Math.Round(e.NewValue)}%";
            ApplyAppVolume(row);
        };
        slider.PreviewMouseLeftButtonDown += (_, _) => row.Dragging = true;
        slider.PreviewMouseLeftButtonUp += (_, _) => row.Dragging = false;
        slider.LostMouseCapture += (_, _) => row.Dragging = false;

        root.PreviewMouseWheel += (_, e) =>
        {
            e.Handled = true;
            double dir = e.Delta > 0 ? 1 : -1;
            slider.Value = Math.Clamp(slider.Value + dir * WheelStep, 0, 100);
        };

        iconBtn.Click += (_, _) =>
        {
            if (row.Session == null) return;
            bool newMute = !SafeGetMute(row.Session);
            SafeSetMute(row.Session, newMute);
            row.IconBtn.Opacity = newMute ? 0.38 : 1.0;
            SaveAppSetting(row, newMute, null);
        };

        return row;
    }

    private void ApplyAppVolume(AppRow row)
    {
        if (row.Session == null) return;
        double v = row.Slider.Value;
        SafeSetVolume(row.Session, v / 100.0);
        SaveAppSetting(row, SafeGetMute(row.Session), v / 100.0);
    }

    private void SaveAppSetting(AppRow row, bool mute, double? volume)
    {
        if (_outputId == null) return;
        try
        {
            var map = _settings.MapFor(_outputId);
            if (!map.TryGetValue(row.Key, out var entry))
            {
                entry = new AppVolumeSetting
                {
                    Volume = SafeGetVolume(row.Session),
                    Mute = mute
                };
                map[row.Key] = entry;
            }
            entry.Mute = mute;
            if (volume.HasValue) entry.Volume = volume.Value;
            _settings.SaveSoon();
        }
        catch { }
    }

    /* ================= NAudio safe wrappers ================= */

    private static double SafeGetVolume(AudioSessionControl? s)
    {
        try { return s?.SimpleAudioVolume.Volume ?? 0; } catch { return 0; }
    }

    private static bool SafeGetMute(AudioSessionControl? s)
    {
        try { return s?.SimpleAudioVolume.Mute ?? false; } catch { return false; }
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
        _audio.SetMute(dev, !_audio.GetMute(dev));
        Refresh();
    }

    private void MicMute_Click(object sender, RoutedEventArgs e)
    {
        var dev = _audio.DefaultInput();
        if (dev == null) return;
        _audio.SetMute(dev, !_audio.GetMute(dev));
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
            try { name = dev.FriendlyName; id = dev.ID; }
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
        DevicePopup.IsOpen = true;
        SetChevron(chevron, 180);
    }

    private void DevicePopup_Closed(object? sender, EventArgs e)
    {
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

    private void OpenSettings()
    {
        DevicePopup.IsOpen = false;
        LoadSettingsUi();
        MainPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Visible;
    }

    private void CloseSettings()
    {
        SettingsPanel.Visibility = Visibility.Collapsed;
        MainPanel.Visibility = Visibility.Visible;
    }

    private void LoadSettingsUi()
    {
        _loadingSettings = true;
        AutoStartSwitch.IsChecked = _settings.Current.AutoStart;
        ShowSystemSwitch.IsChecked = _settings.Current.ShowSystemSounds;
        _loadingSettings = false;
    }

    private void AutoStartSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.Current.AutoStart = AutoStartSwitch.IsChecked == true;
        _settings.Save();
        _settings.ApplyAutoStart();
    }

    private void ShowSystemSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        _settings.Current.ShowSystemSounds = ShowSystemSwitch.IsChecked == true;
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
        var result = MessageBox.Show(this,
            "确定恢复默认设置吗？\n会重置开关、以及为各输出设备记忆的应用音量配置。",
            "VolumePop", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        _settings.ResetToDefaults();
        _settings.ApplyAutoStart();
        LoadSettingsUi();
        _outputId = null;
        _inputId = null;
        Refresh(force: true);
    }
}
