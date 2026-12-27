using System.Diagnostics;
using System.Globalization;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace VolumePop.Services;

public class SessionInfo
{
    public required AudioSessionControl Control { get; init; }
    /// <summary>
    /// Every live session grouped under this application (an app such as Edge can spread audio
    /// over several helper processes / sessions; peak metering has to watch all of them).
    /// </summary>
    public IReadOnlyList<AudioSessionControl> Controls { get; init; } = Array.Empty<AudioSessionControl>();
    /// <summary>Every process id that contributed a session to this grouped app (for background peak polling).</summary>
    public IReadOnlyList<int> Pids { get; init; } = Array.Empty<int>();
    public required int Pid { get; init; }
    /// <summary>Grouping / settings key: exe path, "pid:N" or "sys".</summary>
    public required string Key { get; init; }
    /// <summary>Pre-1.1 settings were keyed by PID; used once to migrate saved volumes.</summary>
    public required string LegacyKey { get; init; }
    public required bool IsSystem { get; init; }
    public required string DisplayName { get; init; }
    public string? IconPath { get; init; }
    public IntPtr IconHwnd { get; init; }
}

public class AudioService
{
    private readonly MMDeviceEnumerator _enumerator = new();

    // Activating the AudioEndpointVolume COM interface costs ~50 ms on some machines; keep one
    // wrapper per endpoint instead of re-activating it on every poll tick.
    private readonly Dictionary<string, AudioEndpointVolume> _endpointVolumes = new();

    // Session PID -> resolved app identity (exe path / name / icon). Cleared when the PID is gone.
    private readonly Dictionary<int, AppIdentity> _identities = new();
    private AppResolver.ProcessSnapshot? _processSnapshot;
    private EndpointNotify? _notify;

    /// <summary>Raised (on a COM thread) when the default playback (Render) or recording (Capture) device changes.</summary>
    public event Action<DataFlow>? DefaultDeviceChanged;

    /// <summary>Exe / app names to exclude from the volume rows (e.g. Logitech's idle LightingService).</summary>
    public Func<IReadOnlyList<string>>? HiddenApps { get; set; }

    private bool IsHidden(AppIdentity id)
    {
        var list = HiddenApps?.Invoke();
        if (list == null || list.Count == 0) return false;
        string exe = System.IO.Path.GetFileName(id.Key);
        foreach (var raw in list)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string needle = raw.Trim();
            if (string.Equals(needle, exe, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(needle, id.Name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(needle, id.Key, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public AudioService()
    {
        try
        {
            _notify = new EndpointNotify(flow => DefaultDeviceChanged?.Invoke(flow));
            _enumerator.RegisterEndpointNotificationCallback(_notify);
        }
        catch { _notify = null; }
    }

    private sealed class EndpointNotify : IMMNotificationClient
    {
        private readonly Action<DataFlow> _onDefaultDevice;
        public EndpointNotify(Action<DataFlow> onDefaultDevice) => _onDefaultDevice = onDefaultDevice;

        public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
        public void OnDeviceAdded(string pwstrDeviceId) { }
        public void OnDeviceRemoved(string deviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            if (role != Role.Multimedia) return;
            if (flow != DataFlow.Render && flow != DataFlow.Capture) return;
            try { _onDefaultDevice(flow); } catch { }
        }
    }

    public AudioEndpointVolume? VolumeFor(MMDevice? device)
    {
        if (device == null) return null;
        string id;
        try { id = device.ID; } catch { return null; }
        if (_endpointVolumes.TryGetValue(id, out var cached)) return cached;
        try
        {
            var vol = device.AudioEndpointVolume;
            _endpointVolumes[id] = vol;
            return vol;
        }
        catch { return null; }
    }

    public MMDevice? DefaultOutput()
    {
        try { return _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); }
        catch { return null; }
    }

    public MMDevice? DefaultInput()
    {
        try { return _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia); }
        catch { return null; }
    }

    public List<MMDevice> Devices(DataFlow flow)
    {
        try
        {
            return _enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active).ToList();
        }
        catch
        {
            return new List<MMDevice>();
        }
    }

    public static string? DeviceId(MMDevice? d)
    {
        try { return d?.ID; }
        catch { return null; }
    }

    public static bool SetDefault(MMDevice device, bool capture)
    {
        try { return PolicyConfig.SetDefaultEndpoint(device.ID, capture); }
        catch { return false; }
    }

    // The endpoint can be unplugged or re-enumerated underneath us; drop the stale wrapper and
    // re-activate once so a transient COM failure never surfaces as a fake "0 %" volume.
    private void Forget(MMDevice? device)
    {
        try { if (device != null) _endpointVolumes.Remove(device.ID); } catch { }
    }

    private static double? SafeVolume(AudioEndpointVolume? vol)
    {
        if (vol == null) return null;
        try { return Math.Clamp(vol.MasterVolumeLevelScalar * 100.0, 0.0, 100.0); }
        catch { return null; }
    }

    private static bool? SafeMute(AudioEndpointVolume? vol)
    {
        if (vol == null) return null;
        try { return vol.Mute; }
        catch { return null; }
    }

    /// <summary>Returns null (not 0) when the endpoint could not be read so the UI keeps its last value.</summary>
    public double? TryGetVolume(MMDevice? d)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            double? v = SafeVolume(VolumeFor(d));
            if (v.HasValue) return v;
            Forget(d);
        }
        return null;
    }

    public void SetVolume(MMDevice? d, double percent)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var vol = VolumeFor(d);
                if (vol == null) { Forget(d); continue; }
                vol.MasterVolumeLevelScalar = (float)Math.Clamp(percent / 100.0, 0.0, 1.0);
                return;
            }
            catch { Forget(d); }
        }
    }

    /// <summary>Returns null when the endpoint could not be read.</summary>
    public bool? TryGetMute(MMDevice? d)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool? m = SafeMute(VolumeFor(d));
            if (m.HasValue) return m;
            Forget(d);
        }
        return null;
    }

    public void SetMute(MMDevice? d, bool mute)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var vol = VolumeFor(d);
                if (vol == null) { Forget(d); continue; }
                vol.Mute = mute;
                return;
            }
            catch { Forget(d); }
        }
    }

    private AppIdentity? IdentityFor(int pid)
    {
        if (_identities.TryGetValue(pid, out var cached)) return cached;
        try
        {
            _processSnapshot ??= AppResolver.Capture();
            var id = _processSnapshot.Resolve(pid);
            _identities[pid] = id;
            return id;
        }
        catch { return null; }
    }

    private static readonly CompareInfo ZhCompare = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;

    private static bool StartsWithCjk(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        char c = s.TrimStart()[0];
        return (c >= 0x3400 && c <= 0x9FFF) || (c >= 0xF900 && c <= 0xFAFF) || (c >= 0x20000 && c <= 0x2FA1F);
    }

    /// <summary>
    /// Fixed order for applications and devices: Latin / digit names first (A–Z, case-insensitive),
    /// then Chinese names sorted by pinyin (zh-CN collation, built into Windows / ICU).
    /// </summary>
    public static int CompareDisplayNames(string? a, string? b)
    {
        a ??= "";
        b ??= "";
        bool ca = StartsWithCjk(a), cb = StartsWithCjk(b);
        if (ca != cb) return ca ? 1 : -1;
        if (!ca)
        {
            int c = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
        }
        else
        {
            int z = 0;
            try { z = ZhCompare.Compare(a, b, CompareOptions.None); } catch { }
            if (z != 0) return z;
        }
        return string.CompareOrdinal(a, b);
    }

    /// <summary>
    /// Enumerates the audio sessions living on the given output device, grouped by application.
    /// Idle background helpers without any window (e.g. a lighting service holding a silent session)
    /// are skipped, and a session whose process has exited is dropped even if Windows still reports
    /// it for a moment. System sounds come first, then Latin names A–Z, then Chinese names by pinyin.
    /// </summary>
    public List<SessionInfo> GetSessions(MMDevice device, bool includeSystem, bool hideWallpaper, int selfPid)
    {
        var groups = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
        var list = new List<SessionInfo>();
        var seenPids = new HashSet<int>();
        _processSnapshot = null; // rebuild once per refresh so recycled PIDs / new windows are seen

        try
        {
            var manager = device.AudioSessionManager;
            if (manager == null) return list;
            manager.RefreshSessions();
            var collection = manager.Sessions;
            if (collection == null) return list;

            for (int i = 0; i < collection.Count; i++)
            {
                AudioSessionControl session;
                AudioSessionState state;
                int pid;
                try
                {
                    session = collection[i];
                    if (session == null) continue;
                    state = session.State;
                    pid = (int)session.GetProcessID;
                }
                catch { continue; }

                if (state == AudioSessionState.AudioSessionStateExpired) continue;

                bool isSystem = pid == 0 || IsSystemSession(session);
                string key;
                AppIdentity? identity = null;
                bool active = state == AudioSessionState.AudioSessionStateActive;

                if (isSystem)
                {
                    if (!includeSystem) continue;
                    key = "sys";
                }
                else
                {
                    if (pid == selfPid) continue;

                    // Guard against entries whose process has already exited (Windows can keep an
                    // inactive session visible briefly, which left stale rows in the flyout).
                    var snap = _processSnapshot ??= AppResolver.Capture();
                    if (!snap.HasProcess(pid)) continue;

                    // Always read SimpleAudioVolume once: sessions that fail here are broken.
                    SimpleAudioVolume? vol;
                    try { vol = session.SimpleAudioVolume; }
                    catch { continue; }
                    if (vol == null) continue;

                    identity = IdentityFor(pid);
                    if (identity == null) continue;
                    if (identity.Key == "pid:" + selfPid) continue;
                    if (identity.IsWallpaper && hideWallpaper) continue;
                    if (IsHidden(identity)) continue;

                    // Idle background helper (service / hidden helper) without any window: the native
                    // mixer does not list those, and they only add clutter.
                    if (!active && !identity.HasWindow) continue;

                    key = identity.Key;
                }

                if (!groups.TryGetValue(key, out var g))
                {
                    g = new Group();
                    groups[key] = g;
                }
                g.Controls.Add(session);
                if (!isSystem)
                {
                    seenPids.Add(pid);
                    if (!g.Pids.Contains(pid)) g.Pids.Add(pid);
                }

                // Prefer an active session as the primary one (volume / mute / icon / name source).
                if (g.Primary == null || (active && !g.Active))
                {
                    g.Primary = session;
                    g.Active = active;
                    g.Pid = pid;
                    g.IsSystem = isSystem;
                    g.Identity = identity;
                }
            }
        }
        catch
        {
            // device removed / endpoint unavailable
        }

        foreach (var kv in groups)
        {
            var g = kv.Value;
            if (g.Primary == null) continue;
            list.Add(new SessionInfo
            {
                Control = g.Primary,
                Controls = g.Controls,
                Pids = g.Pids,
                Pid = g.IsSystem ? 0 : g.Pid,
                Key = g.IsSystem ? "sys" : kv.Key,
                LegacyKey = g.IsSystem ? "sys" : g.Pid.ToString(),
                IsSystem = g.IsSystem,
                DisplayName = g.IsSystem ? "系统声音" : (g.Identity?.Name ?? ResolveProcessName(g.Pid, g.Primary)),
                IconPath = g.Identity?.IconPath,
                IconHwnd = g.Identity?.IconHwnd ?? IntPtr.Zero
            });
        }

        // Drop cached identities of processes that no longer own a session.
        if (_identities.Count > 0)
        {
            foreach (var key in _identities.Keys.Where(p => !seenPids.Contains(p)).ToList())
                _identities.Remove(key);
        }

        // System sounds first, then Latin names A–Z, then Chinese names by pinyin.
        list.Sort((a, b) =>
        {
            if (a.IsSystem != b.IsSystem) return a.IsSystem ? -1 : 1;
            return CompareDisplayNames(a.DisplayName, b.DisplayName);
        });
        return list;
    }

    private sealed class Group
    {
        public AudioSessionControl? Primary;
        public bool Active;
        public int Pid;
        public bool IsSystem;
        public AppIdentity? Identity;
        public readonly List<AudioSessionControl> Controls = new();
        public readonly List<int> Pids = new();
    }

    /// <summary>Live peak level (0..1) of one audio session; null when it cannot be read.</summary>
    public static float? TryGetPeak(AudioSessionControl? session)
    {
        try
        {
            if (session == null) return null;
            float peak = session.AudioMeterInformation.MasterPeakValue;
            return float.IsFinite(peak) ? Math.Clamp(peak, 0f, 1f) : null;
        }
        catch { return null; }
    }

    private static bool IsSystemSession(AudioSessionControl session)
    {
        try { return session.IsSystemSoundsSession; } catch { return false; }
    }

    private static string ResolveProcessName(int pid, AudioSessionControl session)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!string.IsNullOrWhiteSpace(p.ProcessName)) return p.ProcessName;
        }
        catch { }

        try
        {
            var dn = session.DisplayName;
            if (!string.IsNullOrWhiteSpace(dn) && !dn.StartsWith("@"))
                return dn;
        }
        catch { }
        return "应用 " + pid;
    }
}
