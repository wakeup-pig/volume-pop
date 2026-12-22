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
    public bool AutoStart { get; set; } = true;
    public bool ShowSystemSounds { get; set; } = true;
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
            if (Current.AutoStart)
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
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
