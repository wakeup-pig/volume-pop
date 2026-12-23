using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VolumePop.Services;

public class AppVolumeSetting
{
    public double Volume { get; set; } = 1.0;
    public bool Mute { get; set; }
}

public class AppSettings
{
    /// <summary>2 = defaults changed to "hide system sounds + hide wallpaper + auto start" all on.</summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public const int CurrentSchemaVersion = 2;

    public bool AutoStart { get; set; } = true;
    public bool HideSystemSounds { get; set; } = true;
    /// <summary>Hide Wallpaper Engine (wallpaper32.exe) rows; it rarely plays audio.</summary>
    public bool HideWallpaper { get; set; } = true;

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
                if (fileSchema < AppSettings.CurrentSchemaVersion)
                {
                    Current.SchemaVersion = AppSettings.CurrentSchemaVersion;
                    Current.AutoStart = true;
                    Current.HideSystemSounds = true;
                    Current.HideWallpaper = true;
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
