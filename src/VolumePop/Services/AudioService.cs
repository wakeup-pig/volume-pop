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

    public static double GetVolume(MMDevice? d)
    {
        try { return d?.AudioEndpointVolume.MasterVolumeLevelScalar * 100.0 ?? 0; }
        catch { return 0; }
    }

    public static void SetVolume(MMDevice? d, double percent)
    {
        try
        {
            if (d == null) return;
            d.AudioEndpointVolume.MasterVolumeLevelScalar = (float)Math.Clamp(percent / 100.0, 0.0, 1.0);
        }
        catch { }
    }

    public static bool GetMute(MMDevice? d)
    {
        try { return d?.AudioEndpointVolume.Mute ?? false; }
        catch { return false; }
    }

    public static void SetMute(MMDevice? d, bool mute)
    {
        try
        {
            if (d == null) return;
            d.AudioEndpointVolume.Mute = mute;
        }
        catch { }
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
        catch (Exception ex)
        {
            // device removed / endpoint unavailable
            Diag("sessions:EX " + ex.GetType().Name + ": " + ex.Message);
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

    private static readonly bool DiagOn = Environment.GetEnvironmentVariable("VOLUMEPOP_DIAG") == "1";
    private static void Diag(string message)
    {
        if (!DiagOn) return;
        try
        {
            System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "volumepop-diag.log"),
                DateTime.Now.ToString("HH:mm:ss.fff ") + message + Environment.NewLine);
        }
        catch { }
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
