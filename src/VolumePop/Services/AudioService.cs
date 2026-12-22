using System.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace VolumePop.Services;

public class SessionInfo
{
    public required AudioSessionControl Control { get; init; }
    public required int Pid { get; init; }
    public required bool IsSystem { get; init; }
    public required string DisplayName { get; init; }
}

public class AudioService
{
    private readonly MMDeviceEnumerator _enumerator = new();

    // Activating the AudioEndpointVolume COM interface costs ~50 ms on some machines; keep one
    // wrapper per endpoint instead of re-activating it on every poll tick.
    private readonly Dictionary<string, AudioEndpointVolume> _endpointVolumes = new();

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

    // The endpoint can be unplugged or re-enumerated underneath us; drop the stale wrapper so the
    // next call re-activates a fresh one.
    private void Forget(MMDevice? device)
    {
        try { if (device != null) _endpointVolumes.Remove(device.ID); } catch { }
    }

    public double GetVolume(MMDevice? d)
    {
        try { return VolumeFor(d)?.MasterVolumeLevelScalar * 100.0 ?? 0; }
        catch { Forget(d); return 0; }
    }

    public void SetVolume(MMDevice? d, double percent)
    {
        try
        {
            var vol = VolumeFor(d);
            if (vol != null) vol.MasterVolumeLevelScalar = (float)Math.Clamp(percent / 100.0, 0.0, 1.0);
        }
        catch { Forget(d); }
    }

    public bool GetMute(MMDevice? d)
    {
        try { return VolumeFor(d)?.Mute ?? false; }
        catch { Forget(d); return false; }
    }

    public void SetMute(MMDevice? d, bool mute)
    {
        try
        {
            var vol = VolumeFor(d);
            if (vol != null) vol.Mute = mute;
        }
        catch { Forget(d); }
    }

    /// <summary>
    /// Enumerates the audio sessions living on the given output device, grouped by process.
    /// </summary>
    public List<SessionInfo> GetSessions(MMDevice device, bool includeSystem, int selfPid)
    {
        var found = new Dictionary<string, (AudioSessionControl control, bool active)>(StringComparer.OrdinalIgnoreCase);
        var list = new List<SessionInfo>();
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
                if (isSystem && !includeSystem) continue;
                if (!isSystem && pid == selfPid) continue;

                SimpleAudioVolume? vol;
                try { vol = session.SimpleAudioVolume; }
                catch { continue; }
                if (vol == null) continue;

                string key = isSystem ? "sys" : pid.ToString();
                bool active = state == AudioSessionState.AudioSessionStateActive;
                if (!found.TryGetValue(key, out var prev) || (active && !prev.active))
                    found[key] = (session, active);
            }
        }
        catch
        {
            // device removed / endpoint unavailable
        }

        foreach (var kv in found)
        {
            var session = kv.Value.control;
            int pid = 0;
            try { pid = (int)session.GetProcessID; } catch { }
            bool isSystem = pid == 0 || IsSystemSession(session);
            string name = isSystem ? "系统声音" : ResolveProcessName(pid, session);
            list.Add(new SessionInfo
            {
                Control = session,
                Pid = pid,
                IsSystem = isSystem,
                DisplayName = name
            });
        }

        // System sounds first, then by first appearance is preserved by caller.
        list.Sort((a, b) =>
        {
            if (a.IsSystem != b.IsSystem) return a.IsSystem ? -1 : 1;
            return string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCultureIgnoreCase);
        });
        return list;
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
            string? desc = null;
            try { desc = p.MainModule?.FileVersionInfo?.FileDescription; } catch { }
            if (!string.IsNullOrWhiteSpace(desc)) return desc!.Trim();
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
