using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VolumePop.Services;

public class AppVolumeSetting
{
    public double Volume { get; set; } = 1.0;
    public bool Mute { get; set; }
}

/// <summary>What a middle click on the tray icon does.</summary>
public enum TrayMiddleAction
{
    None = 0,
    ToggleMute = 1,
    NextOutput = 2,
    NextInput = 3
}

public class AppSettings
{
    /// <summary>9 = adds HiddenApps (per-app exclusion list) to hide background audio clutter.</summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public const int CurrentSchemaVersion = 9;

    public bool AutoStart { get; set; } = true;
    public bool HideSystemSounds { get; set; } = true;
    /// <summary>Hide Wallpaper Engine (wallpaper32.exe) rows; it rarely plays audio.</summary>
    public bool HideWallpaper { get; set; } = true;

    /// <summary>Mouse wheel step in percent (1–5, factory default 3).</summary>
    public int WheelStep { get; set; } = 3;
    /// <summary>Action for a middle click on the tray icon (factory default: toggle mute).</summary>
    public TrayMiddleAction TrayMiddleClick { get; set; } = TrayMiddleAction.ToggleMute;
    /// <summary>Show the floating volume bar when the tray wheel / middle click changes the volume.</summary>
    public bool ShowVolumeOsd { get; set; } = true;
    /// <summary>Show a bottom-right notification when the default speaker / microphone changes.</summary>
    public bool DeviceSwitchToast { get; set; } = true;

    /// <summary>Global hotkey ("mods:vk") that switches to the next output device; null = unset.</summary>
    public string? OutputHotkey { get; set; }
    /// <summary>Global hotkey ("mods:vk") that switches to the next input device; null = unset.</summary>
    public string? InputHotkey { get; set; }
    /// <summary>Global hotkey that shows / toggles the volume flyout; null = unset.</summary>
    public string? PanelHotkey { get; set; }
    /// <summary>Global hotkey that toggles speaker mute; null = unset.</summary>
    public string? SpeakerMuteHotkey { get; set; }
    /// <summary>Global hotkey that toggles microphone mute; null = unset.</summary>
    public string? MicMuteHotkey { get; set; }

    /// <summary>Exe / app names that must never appear as an application volume row.</summary>
    public List<string> HiddenApps { get; set; } = new() { "lightingservice.exe" };

    /// <summary>Desktop / Start-menu shortcuts were created for <see cref="ShortcutExe"/>.</summary>
    public bool ShortcutsCreated { get; set; }
    public string? ShortcutExe { get; set; }

    public Dictionary<string, Dictionary<string, AppVolumeSetting>> DeviceAppVolumes { get; set; } = new();
}

public class SettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public string FilePath { get; }
    public AppSettings Current { get; private set; } = new();

    private System.Threading.Timer? _saveTimer;

    public SettingsService()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VolumePop");
        Directory.CreateDirectory(dir);
        FilePath = Path.Combine(dir, "settings.json");
        Load();
    }

    private void Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    Current = loaded;
                    Current.DeviceAppVolumes ??= new();
                }
                // Migration from <= 1.0.0 which stored the inverted "ShowSystemSounds" switch.
                if (!json.Contains("\"HideSystemSounds\"", StringComparison.Ordinal))
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("ShowSystemSounds", out var show) && show.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        Current.HideSystemSounds = !show.GetBoolean();
                }
                // Schema v2: the three switches default to ON (hide system sounds, hide Wallpaper, auto start).
                // Read the version from the raw JSON: a missing field means a legacy file (the CLR
                // initializer always sits at the current version).
                int fileSchema = 0;
                using (var doc = JsonDocument.Parse(json))
                {
                    if (doc.RootElement.TryGetProperty("SchemaVersion", out var sv) && sv.TryGetInt32(out var ver))
                        fileSchema = ver;
                }
                if (fileSchema < 2)
                {
                    // v2: the three switches default to ON (hide system sounds, hide Wallpaper, auto start).
                    Current.AutoStart = true;
                    Current.HideSystemSounds = true;
                    Current.HideWallpaper = true;
                }
                if (fileSchema < AppSettings.CurrentSchemaVersion)
                {
                    Current.SchemaVersion = AppSettings.CurrentSchemaVersion;
                    if (Current.WheelStep < 1 || Current.WheelStep > 5) Current.WheelStep = 3;
                    // v5: middle click always does something; the retired "do nothing" option becomes mute.
                    if (Current.TrayMiddleClick == TrayMiddleAction.None || !Enum.IsDefined(Current.TrayMiddleClick))
                        Current.TrayMiddleClick = TrayMiddleAction.ToggleMute;
                    Save();
                }
            }
        }
        catch
        {
            Current = new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(Current, JsonOptions);
            File.WriteAllText(FilePath, json);
        }
        catch
        {
            // never crash the mixer because settings could not be written
        }
    }

    /// <summary>Debounced save for high-frequency changes such as slider dragging.</summary>
    public void SaveSoon()
    {
        _saveTimer?.Dispose();
        _saveTimer = new System.Threading.Timer(_ => Save(), null, 700, System.Threading.Timeout.Infinite);
    }

    public Dictionary<string, AppVolumeSetting> MapFor(string deviceId)
    {
        if (!Current.DeviceAppVolumes.TryGetValue(deviceId, out var map))
        {
            map = new Dictionary<string, AppVolumeSetting>(StringComparer.OrdinalIgnoreCase);
            Current.DeviceAppVolumes[deviceId] = map;
        }
        return map;
    }

    public void ResetToDefaults()
    {
        Current = new AppSettings();
        Save();
    }

    /// <summary>Registers / unregisters the HKCU Run entry.</summary>
    public void ApplyAutoStart()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (key == null) return;
            // Dev runs hosted by dotnet.exe must never register a bare "dotnet.exe" startup entry.
            var exe = ShortcutService.StandaloneExe();
            if (exe == null) return;
            if (Current.AutoStart)
            {
                key.SetValue("VolumePop", $"\"{exe}\"");
            }
            else
            {
                key.DeleteValue("VolumePop", false);
            }
        }
        catch
        {
            // ignore registry failures
        }
    }
}
