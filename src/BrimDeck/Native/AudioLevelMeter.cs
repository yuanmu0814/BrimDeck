using System.Diagnostics;
using BrimDeck.Core;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace BrimDeck.Native;

// Audio is a visualization input, never a discoverable media source. Every COM
// object is created, read, and released on this single worker thread.
// The level bars prefer the player's captured audio; when process capture is not
// available they fall back to the session peak meter. Bars shown at all times read the
// whole system's sound (every process but BrimDeck) and fall back to the devices' peak meters. While such bars are
// chosen, the system's sound also stands in for a playing player whose own sound is not found.
internal sealed class AudioLevelMeter : IDisposable
{
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _gate = new();
    private readonly List<AudioSessionControl> _sessions = [];
    // The player's sessions held, for the checks (AudioMeterChecks).
    internal List<AudioSessionControl> Sessions => _sessions;
    private readonly List<MMDevice> _devices = [];
    private Thread? _thread;
    private MediaAppOwner? _requested;
    // The whole system's sound may stand in for the requested player's while that is not found.
    private bool _standIn;
    private int _revision;
    private bool _disposed;
    private float _peak;
    private volatile ProcessLoopbackCapture? _capture;
    private volatile bool _idle = true;
    // The target that stands for the whole system; no application has this id or process name.
    private static readonly MediaAppOwner Everything = new(null, "\0", "\0");
    public float Peak => Volatile.Read(ref _peak);
    // True while no audio is arriving (so always-on collapsed equalizers can pause 30 Hz UI ticks until sound resumes).
    public bool IsIdle => _idle;
    // Raised on the meter's thread when sound resumes after an idle stretch.
    public event Action? SoundResumed;
    public static double Now => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    // How long (ms) the capture hears nothing before the meter looks where the player's sound is, and how often it looks again.
    private const int CheckDelay = 1500;
    // How long a capture keeps running after nothing asks for it (MemoryPlan.MediaLinger): a song paused and played again, or bars
    // hidden and shown again, within it find the capture running instead of starting it again, which waits up to two seconds for
    // the system and shows flat bars meanwhile.
    public TimeSpan Linger { get; set; }
    private Timer? _release;
    // standIn: bars shown at all times are chosen, so they move with the system's sound while the player's own is not found.
    public void SetSource(MediaAppOwner? owner, bool enabled, bool system = false, bool standIn = false)
    {
        var target = enabled ? owner : system ? Everything : null;
        standIn &= enabled && owner is not null;
        lock (_gate)
        {
            if (_disposed) return;
            if (target is not null || Linger <= TimeSpan.Zero) { _release?.Dispose(); _release = null; }
            else if (_requested is not null)
            {
                _release ??= new Timer(_ => Release(), null, Linger, Timeout.InfiniteTimeSpan);
                return;
            }
            if (_requested == target && _standIn == standIn) return;
            _requested = target; _standIn = standIn; _revision++;
            if (_thread is null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "BrimDeck audio level" };
                _thread.SetApartmentState(ApartmentState.MTA); _thread.Start();
            }
            _wake.Set();
        }
    }
    // The linger ran out with nothing asking again: the capture stops.
    private void Release()
    {
        lock (_gate)
        {
            if (_disposed || _release is null) return;
            _release.Dispose(); _release = null;
            if (_requested is null) return;
            _requested = null; _revision++; _wake.Set();
        }
    }
    // Fills the bars' levels from the captured audio, in the given way: flowing along the bars, or one band of pitch for each of
    // the levels.Length bars. A capture that has heard nothing yet leaves the bars to the session peaks, so trying a process
    // shows no still bars.
    public bool TryFill(Span<double> levels, EqualizerMode mode)
    {
        if (_capture is not { Heard: true } capture) return false;
        capture.Signal.Fill(levels, Now, mode);
        return true;
    }
    private void Run()
    {
        int revision = -1;
        MediaAppOwner? target = null;
        // allowed: the system's sound may stand in for the player's; standsIn: it does, the player's not being found.
        // systemIdle: whole-system loopback was paused during extended silence and watches MasterPeakValue at low rate.
        bool retried = false, allowed = false, standsIn = false, systemIdle = false;
        double nextPeak = 0, nextSearch = 0, nextCheck = 0, nextRelist = 0;
        // A player may create its audio session after it reports playback; look again with growing pauses. While the capture hears
        // nothing, the player's sessions are listed again with the same kind of pauses.
        int searchDelay = 1000, relistDelay = CheckDelay;
        // The player's processes whose own session sounded while their capture heard nothing, or whose capture did not start:
        // they are not captured again for this player.
        var unreadable = new HashSet<uint>();
        WaitHandle[]? waits = null;
        void Look()
        {
            Clear(); standsIn = false;
            if (target is null) return;
            Enumerate(target);
            if (allowed && target != Everything && _sessions.Count == 0) { Clear(); EnumerateEverything(); standsIn = true; }
        }
        try
        {
            while (true)
            {
                bool changed;
                lock (_gate)
                {
                    if (_disposed) break;
                    changed = revision != _revision;
                    if (changed) { revision = _revision; target = _requested; allowed = _standIn; }
                }
                try
                {
                    // Starting a capture waits for the system; do it outside the lock SetSource takes on the UI thread.
                    if (changed)
                    {
                        systemIdle = false; Look(); retried = false; searchDelay = 1000; nextSearch = Now + 1;
                        unreadable.Clear(); relistDelay = CheckDelay; nextCheck = nextRelist = Now + CheckDelay / 1000d;
                        _idle = target is null;
                    }
                    double now = Now;
                    // While the system's sound stands in, the player is looked for with the same growing pauses; the capture
                    // that runs is left alone until the player's sessions are there.
                    if (standsIn && now >= nextSearch)
                    {
                        if (Sounds(target!)) { systemIdle = false; Look(); }
                        searchDelay = Math.Min(searchDelay * 2, 30_000); nextSearch = now + searchDelay / 1000d;
                    }
                    var capture = _capture;
                    if (capture is not null && !capture.Drain(now)) { StopCapture(); capture = null; }
                    // For whole-system always-on bars (no song playing), pause WASAPI loopback after sustained silence
                    // (respecting MediaLinger, minimum 2 s) and poll device peak meters at 200 ms until sound returns.
                    if (target == Everything && capture is not null && now - Math.Max(capture.StartedAt, capture.LastSound) >= Math.Max(2.0, Linger.TotalSeconds))
                    {
                        StopCapture(); capture = null; systemIdle = true; nextPeak = now;
                    }
                    // While the capture hears the player, its sessions are left alone. Once it has heard nothing for a check's
                    // pause, or none runs while the player has sessions, the meter looks where the player's sound is.
                    if (capture is not null && now - Math.Max(capture.StartedAt, capture.LastSound) < CheckDelay / 1000d) { relistDelay = CheckDelay; nextRelist = 0; }
                    else if (target is not null && target != Everything && !standsIn && (capture is not null || _sessions.Count > 0) && now >= nextCheck)
                    {
                        nextCheck = now + CheckDelay / 1000d;
                        bool relist = now >= nextRelist;
                        if (relist) { relistDelay = Math.Min(relistDelay * 2, 30_000); nextRelist = now + relistDelay / 1000d; }
                        capture = Recover(target, capture, relist, unreadable);
                    }
                    // Captured audio drives the bars once the capture has heard sound; until then, and without a capture, the
                    // session peaks do.
                    if ((capture is null || !capture.Heard) && now >= nextPeak)
                    {
                        nextPeak = now + (systemIdle ? .20 : .033);
                        float peak = 0;
                        try
                        {
                            if (target == Everything || standsIn) foreach (var device in _devices) peak = Math.Max(peak, device.AudioMeterInformation.MasterPeakValue);
                            else foreach (var session in _sessions) peak = Math.Max(peak, session.AudioMeterInformation.MasterPeakValue);
                        }
                        catch
                        {
                            if (!retried && target is not null) { systemIdle = false; Look(); retried = true; } else { Clear(); standsIn = false; systemIdle = false; }
                        }
                        Volatile.Write(ref _peak, peak);
                        if (systemIdle && peak > 0.0005f)
                        {
                            systemIdle = false;
                            _idle = false;
                            SoundResumed?.Invoke();
                            capture = _capture = ProcessLoopbackCapture.TryStart((uint)Environment.ProcessId, exclude: true);
                        }
                    }
                    bool idleNow = target is null || systemIdle
                        || (capture is not null ? capture.IsSilent(now) && (!capture.Heard ? Volatile.Read(ref _peak) <= 0.0005f : true) : Volatile.Read(ref _peak) <= 0.0005f);
                    if (_idle && !idleNow) { _idle = false; SoundResumed?.Invoke(); }
                    else _idle = idleNow;
                    if (capture is not null)
                    {
                        if (waits?[1] != capture.Ready) waits = [_wake, capture.Ready];
                        WaitHandle.WaitAny(waits, idleNow ? 100 : 20);
                    }
                    else if (systemIdle && _devices.Count > 0) _wake.WaitOne(200);
                    else if (_sessions.Count > 0 || (target == Everything || standsIn) && _devices.Count > 0) _wake.WaitOne(33);
                    else if (target is null) _wake.WaitOne();
                    else if (!_wake.WaitOne(searchDelay))
                    {
                        searchDelay = Math.Min(searchDelay * 2, 30_000);
                        Look();
                    }
                }
                // Whatever else an audio device that has just gone throws: nothing may leave this thread, where it would end the
                // process. The meter lets go of everything; holding nothing, it waits the growing pause and looks again.
                catch { Clear(); standsIn = false; }
            }
        }
        finally { Clear(); Volatile.Write(ref _peak, 0); _wake.Dispose(); }
    }
    // Internal for the checks (AudioMeterChecks); called on the meter's thread only.
    internal void Enumerate(MediaAppOwner target)
    {
        if (target == Everything) { EnumerateEverything(); return; }
        if (!List(target)) return;
        // Capture the process the player's sound comes from (MediaRouting.PickAudioSession); its child processes are included. A
        // session asked after its device has gone throws; the meter lets go of the sessions, so the system's sound may stand in
        // while the player is looked for again.
        try
        {
            if (MediaRouting.PickAudioSession(Candidates(), target.ProcessName) is { } chosen)
                _capture = ProcessLoopbackCapture.TryStart(chosen);
        }
        catch { Clear(); }
    }
    // The player's sessions on every render device, added to those held; false when the devices cannot be listed, and then none
    // are held.
    private bool List(MediaAppOwner target)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            for (int d = 0; d < devices.Count; d++)
            {
                var device = devices[d]; _devices.Add(device);
                var sessions = device.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i]; bool keep = false;
                    try
                    {
                        if (AppIdentity.Plays(target, (int)session.GetProcessID)) { _sessions.Add(session); keep = true; }
                    }
                    catch { }
                    finally { if (!keep) session.Dispose(); }
                }
            }
            return true;
        }
        catch { ReleaseSessions(); return false; }
    }
    // The sessions held as the choice of the captured process reads them. Throws when a session's device has gone.
    private List<MediaRouting.AudioSessionCandidate> Candidates()
    {
        var candidates = new List<MediaRouting.AudioSessionCandidate>(_sessions.Count);
        foreach (var s in _sessions)
        {
            // The state first: a session whose device has gone answers it with an error (AudioMeterChecks).
            bool active = s.State == AudioSessionState.AudioSessionStateActive;
            uint pid = s.GetProcessID;
            candidates.Add(new(pid, AppIdentity.Describe((int)pid).ProcessName, active, s.AudioMeterInformation.MasterPeakValue));
        }
        return candidates;
    }
    // The capture hears nothing, or none runs while the player has sessions (MediaRouting.EvaluateSilentCapture): the sessions are
    // listed again when relist is due, leaving the capture running (a player may open the session its sound comes from after
    // another), and the capture moves to a process that sounds, or stops so that the session peaks drive the bars. Returns the
    // capture that runs afterwards.
    private ProcessLoopbackCapture? Recover(MediaAppOwner target, ProcessLoopbackCapture? capture, bool relist, HashSet<uint> unreadable)
    {
        List<MediaRouting.AudioSessionCandidate> sessions;
        try
        {
            if (relist) { ReleaseSessions(); List(target); }
            sessions = Candidates();
        }
        // A session whose device has gone: reading the session peaks finds it and looks again.
        catch { return capture; }
        var decision = MediaRouting.EvaluateSilentCapture(sessions, capture?.ProcessId, unreadable, target.ProcessName);
        if (decision.Unreadable && capture is not null) unreadable.Add(capture.ProcessId);
        if (decision.Action == MediaRouting.AudioCaptureAction.Keep) return capture;
        StopCapture();
        if (decision is { Action: MediaRouting.AudioCaptureAction.Switch, ProcessId: { } next })
        {
            _capture = ProcessLoopbackCapture.TryStart(next);
            if (_capture is null) unreadable.Add(next);
        }
        return _capture;
    }
    // Every render device, for their peak meters, and a capture of every process but this one.
    private void EnumerateEverything()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            for (int d = 0; d < devices.Count; d++) _devices.Add(devices[d]);
        }
        catch { Clear(); return; }
        _capture = ProcessLoopbackCapture.TryStart((uint)Environment.ProcessId, exclude: true);
    }
    // Whether the player has an audio session on one of the devices held (those of the system's sound standing in for it).
    private bool Sounds(MediaAppOwner target)
    {
        bool found = false;
        try
        {
            foreach (var device in _devices)
            {
                var manager = device.AudioSessionManager; manager.RefreshSessions();
                var sessions = manager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    var session = sessions[i];
                    try { found = found || AppIdentity.Plays(target, (int)session.GetProcessID); }
                    catch { }
                    finally { session.Dispose(); }
                }
            }
        }
        catch { }
        return found;
    }
    private void StopCapture()
    {
        var capture = _capture; _capture = null;
        // Clear runs in the thread's own catch, so stopping a capture of a device that has gone must not throw.
        try { capture?.Dispose(); } catch { }
    }
    private void Clear()
    {
        StopCapture();
        ReleaseSessions();
    }
    private void ReleaseSessions()
    {
        foreach (var session in _sessions) { try { session.Dispose(); } catch { } }
        _sessions.Clear();
        foreach (var device in _devices) { try { device.AudioSessionManager.Dispose(); device.Dispose(); } catch { } }
        _devices.Clear();
    }
    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; _release?.Dispose(); _release = null; if (_thread is null) _wake.Dispose(); else _wake.Set(); }
    }
}
