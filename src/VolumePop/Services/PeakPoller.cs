using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace VolumePop.Services;

/// <summary>
/// Reads live output levels on a dedicated MTA thread so the UI thread never touches COM /
/// audio-session objects while the meter ticks (dragging a slider stays smooth). It keeps its
/// own device + session enumeration (re-enumerating the default endpoint and refreshing the
/// session list every few hundred milliseconds) so a recreated session — e.g. 网易云音乐 after a
/// track / mode change — is picked up instead of freezing on a stale AudioSessionControl.
/// Results are published as an immutable per-app-key snapshot; the UI thread only reads it.
/// </summary>
public sealed class PeakPoller : IDisposable
{
    private static readonly Dictionary<string, float> Empty = new(StringComparer.OrdinalIgnoreCase);

    private Thread? _thread;
    private readonly ManualResetEventSlim _wake = new(false);
    private volatile bool _active;
    private volatile Dictionary<int, string> _pidMap = new();
    private volatile Dictionary<string, float> _levels = Empty;

    private void EnsureThread()
    {
        if (_thread != null) return;
        var t = new Thread(Loop)
        {
            IsBackground = true,
            Name = "VolumePop.PeakPoller"
        };
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
        _thread = t;
    }

    /// <summary>PID → row key map (a grouped app may own several PIDs). Replaced atomically.</summary>
    public void SetPidMap(Dictionary<int, string> map) => _pidMap = map;

    public void Start()
    {
        EnsureThread();
        _active = true;
        _wake.Set();
    }

    public void Stop()
    {
        // Only flag it: the MTA thread notices within one tick and releases the COM objects
        // itself (releasing an MTA apartment's objects from the UI thread is a cross-apartment call).
        _active = false;
        // Reset the wake signal so the idle branch parks on _wake.Wait() instead of spinning on
        // an already-set event (the previous Start() set it and nothing consumed it).
        _wake.Reset();
    }

    public float PeakFor(string key) => _levels.TryGetValue(key, out var v) ? v : 0f;

    private void Loop()
    {
        MMDeviceEnumerator? enumerator = null;
        MMDevice? device = null;
        string deviceId = "";
        var sessions = new List<AudioSessionControl>();
        int tick = 0;
        bool refresh = true;

        while (true)
        {
            if (!_active)
            {
                if (_levels.Count > 0) _levels = Empty;
                if (sessions.Count > 0) sessions.Clear();
                device = null;
                deviceId = "";
                refresh = true;
                // Idle: block until the flyout opens again (no polling and no CPU while hidden).
                // Start() sets _wake; Stop() resets it. Loop briefly in case a stale Set remains.
                _wake.Wait();
                // Consume the signal Only if we are still idle; if Start() raced in just after
                // Wait() returned, leave it set so the next tick runs immediately.
                if (!_active) _wake.Reset();
                continue;
            }

            try
            {
                enumerator ??= new MMDeviceEnumerator();

                // The default output can change underneath us: re-check it a couple of times per second.
                if (device == null || tick % 15 == 0)
                {
                    var cur = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    string id = cur.ID;
                    if (!string.Equals(id, deviceId, StringComparison.Ordinal))
                    {
                        device = cur;
                        deviceId = id;
                        refresh = true;
                    }
                }

                // Refresh the session collection periodically: apps like 网易云 recreate their audio
                // session when tracks change; staying on the old wrapper made the band freeze.
                if (refresh || tick % 12 == 0)
                {
                    refresh = false;
                    var manager = device!.AudioSessionManager;
                    sessions.Clear();
                    if (manager != null)
                    {
                        try
                        {
                            manager.RefreshSessions();
                            var col = manager.Sessions;
                            if (col != null)
                            {
                                for (int i = 0; i < col.Count; i++)
                                {
                                    try { var s = col[i]; if (s != null) sessions.Add(s); } catch { }
                                }
                            }
                        }
                        catch { }
                    }
                }
                tick++;

                var map = _pidMap;
                var next = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < sessions.Count; i++)
                {
                    try
                    {
                        var s = sessions[i];
                        if (s.State == AudioSessionState.AudioSessionStateExpired) continue;

                        string? key = null;
                        bool isSystem;
                        try { isSystem = s.IsSystemSoundsSession; } catch { isSystem = false; }
                        if (isSystem)
                        {
                            key = "sys";
                        }
                        else
                        {
                            int pid;
                            try { pid = (int)s.GetProcessID; } catch { continue; }
                            if (pid == 0) key = "sys";
                            else if (!map.TryGetValue(pid, out key)) continue;
                        }

                        float peak;
                        try { peak = s.AudioMeterInformation.MasterPeakValue; }
                        catch { continue; }
                        if (!float.IsFinite(peak) || peak <= 0.0008f) continue;
                        peak = Math.Clamp(peak, 0f, 1f);
                        if (!next.TryGetValue(key!, out var cur) || peak > cur) next[key!] = peak;
                    }
                    catch { }
                }

                _levels = next;
            }
            catch
            {
                // device removed / COM hiccup: re-open the endpoint on the next tick
                device = null;
                deviceId = "";
                refresh = true;
            }

            Thread.Sleep(30);
        }
    }

    public void Dispose()
    {
        _active = false;
        try { _thread?.Join(120); } catch { }
    }
}
