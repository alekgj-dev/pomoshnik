using System.Diagnostics;
using System.Text;
using System.Text.Json;
using NAudio.CoreAudioApi;

namespace Pomoshnik;

/// <summary>
/// Lowers every other program's sound while he speaks (so music does not end up in his command) and while the
/// assistant speaks (so he hears NVDA and the earcons), using Windows per-session volume on the default output
/// device. NVDA, Pomoshnik itself and the system sounds session are never touched.
///
/// Ducking: each session goes to its own volume × duckLevel/100 with a ~150 ms ramp. Restoring: once nothing is
/// recorded or spoken for ~1 s, each session ramps back over ~400 ms to exactly the volume it had. Sessions that
/// start while ducked are left alone (only what was lowered is restored, so nothing can be "restored" wrongly).
/// The original volumes are saved to duck-state.json while ducked; the next start restores them if the app died.
/// </summary>
sealed class AudioDucker : IDisposable
{
    static readonly TimeSpan DownRamp = TimeSpan.FromMilliseconds(150);
    static readonly TimeSpan UpRamp = TimeSpan.FromMilliseconds(400);
    static readonly TimeSpan QuietBeforeRestore = TimeSpan.FromSeconds(1);
    static readonly string[] NeverDuck = { "nvda", "nvda_slave", "nvda_noUIAccess", "Pomoshnik" };

    sealed record Ducked(string InstanceId, string Process, int Pid, float Original);

    readonly Func<bool> _isActive;
    volatile float _level;
    float _duckedAtLevel;
    readonly object _gate = new();
    readonly System.Threading.Timer _timer;
    List<Ducked>? _ducked;
    DateTime _lastActive = DateTime.MinValue;
    bool _busy; // a ramp is running
    bool _disposed;

    /// <summary>The running ducker, for the unhandled-exception handler.</summary>
    public static AudioDucker? Current { get; private set; }

    static string StateFile => Path.Combine(AppPaths.WorkspaceDir, "duck-state.json");

    /// <param name="isActive">True while he is recording or the assistant is speaking.</param>
    /// <param name="duckLevel">0–100: the share of their volume other programs keep (100 = ducking off).</param>
    public AudioDucker(Func<bool> isActive, int duckLevel)
    {
        _isActive = isActive;
        _level = Math.Clamp(duckLevel, 0, 100) / 100f;
        _duckedAtLevel = _level;
        _timer = new System.Threading.Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
        if (_level < 1f) _timer.Change(200, 200);
        Current = this;
    }

    public bool Enabled => _level < 1f;

    /// <summary>Adjusts ducking level live (0–100; 100 disables ducking and restores immediately).</summary>
    public void SetLevel(int duckLevel)
    {
        var clamped = Math.Clamp(duckLevel, 0, 100);
        var newLevel = clamped / 100f;
        bool restoreNow = false;
        bool restoreDeferred = false;

        lock (_gate)
        {
            if (_disposed) return;
            var wasEnabled = _level < 1f;
            _level = newLevel;
            var isEnabled = newLevel < 1f;

            if (!wasEnabled && isEnabled)
            {
                _timer.Change(200, 200);
            }
            else if (wasEnabled && !isEnabled)
            {
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
                if (_ducked != null)
                {
                    if (!_busy)
                    {
                        _busy = true;
                        restoreNow = true;
                    }
                    else
                    {
                        restoreDeferred = true;
                    }
                }
            }
        }

        Logger.Info($"Audio duck level set to {clamped}%");

        if (restoreNow)
        {
            try { Restore(TimeSpan.FromMilliseconds(80)); }
            catch (Exception ex) { Logger.Error("Restoring audio after disabling ducking failed", ex); }
            finally { lock (_gate) _busy = false; }
        }
        else if (restoreDeferred)
        {
            _ = Task.Run(() =>
            {
                for (int i = 0; i < 20; i++)
                {
                    bool acquired = false;
                    lock (_gate)
                    {
                        if (_disposed || Enabled || _ducked == null) return;
                        if (!_busy) { _busy = true; acquired = true; }
                    }
                    if (acquired)
                    {
                        try { Restore(TimeSpan.FromMilliseconds(80)); }
                        catch (Exception ex) { Logger.Error("Restoring audio after disabling ducking failed", ex); }
                        finally { lock (_gate) _busy = false; }
                        return;
                    }
                    Thread.Sleep(50);
                }
            });
        }
    }

    /// <summary>Duck right away (the key went down), without waiting for the next tick.</summary>
    public void DuckNow()
    {
        if (!Enabled) return;
        lock (_gate) _lastActive = DateTime.Now;
        _ = Task.Run(Tick);
    }

    void Tick()
    {
        bool doDuck;
        lock (_gate)
        {
            if (_busy || _disposed) return;
            bool active = false;
            try { active = _isActive(); } catch { }
            var now = DateTime.Now;
            if (active) _lastActive = now;
            bool want = Enabled && (active || now - _lastActive < QuietBeforeRestore);
            if (want == (_ducked != null)) return;
            doDuck = want;
            _busy = true;
        }
        try
        {
            if (doDuck) Duck(); else Restore(UpRamp);
        }
        catch (Exception ex)
        {
            Logger.Error("Audio ducking failed", ex);
        }
        finally
        {
            lock (_gate) _busy = false;
        }
    }

    void Duck()
    {
        var level = _level;
        var ducked = new List<Ducked>();
        using (var snap = CaptureSessions())
        {
            foreach (var (session, process, pid) in snap.Sessions)
            {
                var volume = session.SimpleAudioVolume.Volume;
                if (volume <= 0.001f) continue;
                ducked.Add(new Ducked(session.GetSessionInstanceIdentifier, process, pid, volume));
            }
        }
        _ducked = ducked;
        _duckedAtLevel = level;
        if (ducked.Count == 0) return;
        SaveState(ducked);
        Ramp(ducked, d => d.Original, d => d.Original * level, DownRamp);
        Logger.Info("Ducked: " + string.Join(", ", ducked.Select(d => $"{d.Process} {d.Original:0.00}→{d.Original * level:0.00}")));
    }

    void Restore(TimeSpan ramp)
    {
        var ducked = _ducked ?? new List<Ducked>();
        var fromLevel = _duckedAtLevel;
        _ducked = null;
        if (ducked.Count > 0)
        {
            Ramp(ducked, d => d.Original * fromLevel, d => d.Original, ramp);
            Logger.Info("Restored: " + string.Join(", ", ducked.Select(d => $"{d.Process} {d.Original:0.00}")));
        }
        try { File.Delete(StateFile); } catch { }
    }

    /// <summary>Moves each session's volume from → to in small steps (sessions that went away are skipped).</summary>
    static void Ramp(List<Ducked> ducked, Func<Ducked, float> from, Func<Ducked, float> to, TimeSpan duration)
    {
        const int steps = 8;
        using var snap = CaptureSessions();
        var byId = snap.ByInstanceId();
        for (int i = 1; i <= steps; i++)
        {
            foreach (var d in ducked)
            {
                if (!byId.TryGetValue(d.InstanceId, out var session)) continue;
                try { session.SimpleAudioVolume.Volume = Math.Clamp(from(d) + (to(d) - from(d)) * i / steps, 0f, 1f); }
                catch (Exception) { /* the program closed its audio */ }
            }
            if (i < steps) Thread.Sleep(duration / steps);
        }
    }

    /// <summary>Owns the MMDevice and every enumerated AudioSessionControl so COM references are never leaked.</summary>
    sealed class SessionSnapshot(
        MMDevice? device,
        List<AudioSessionControl> allSessions,
        List<(AudioSessionControl Session, string Process, int Pid)> filtered) : IDisposable
    {
        public List<(AudioSessionControl Session, string Process, int Pid)> Sessions { get; } = filtered;

        public Dictionary<string, AudioSessionControl> ByInstanceId()
        {
            var byId = new Dictionary<string, AudioSessionControl>(StringComparer.Ordinal);
            foreach (var (session, _, _) in Sessions)
            {
                var id = session.GetSessionInstanceIdentifier;
                if (string.IsNullOrEmpty(id)) continue;
                byId[id] = session; // overwrite duplicates safely instead of throwing in ToDictionary
            }
            return byId;
        }

        public void Dispose()
        {
            foreach (var s in allSessions)
            {
                try { s.Dispose(); } catch { }
            }
            try { device?.Dispose(); } catch { }
        }
    }

    /// <summary>Audio sessions on the default output device, except NVDA, Pomoshnik and system sounds.</summary>
    static SessionSnapshot CaptureSessions()
    {
        var all = new List<AudioSessionControl>();
        var filtered = new List<(AudioSessionControl, string, int)>();
        MMDevice? device = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = device.AudioSessionManager.Sessions;
            var self = Environment.ProcessId;
            for (int i = 0; i < sessions.Count; i++)
            {
                var session = sessions[i];
                all.Add(session);
                if (session.IsSystemSoundsSession || session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired) continue;
                int pid = (int)session.GetProcessID;
                if (pid == self || pid == 0) continue;
                string name;
                try { using var p = Process.GetProcessById(pid); name = p.ProcessName; }
                catch (ArgumentException) { continue; }
                if (NeverDuck.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
                filtered.Add((session, name, pid));
            }
            return new SessionSnapshot(device, all, filtered);
        }
        catch
        {
            foreach (var s in all) { try { s.Dispose(); } catch { } }
            try { device?.Dispose(); } catch { }
            throw;
        }
    }

    /// <summary>"chrome 1.00, spotify 0.80" (for the log and --test-browser).</summary>
    public static string DescribeSessions()
    {
        try
        {
            using var snap = CaptureSessions();
            return string.Join(", ", snap.Sessions.Select(s => $"{s.Process}({s.Pid}) {s.Session.SimpleAudioVolume.Volume:0.00}"));
        }
        catch (Exception ex) { return "unavailable: " + ex.Message; }
    }

    static void SaveState(List<Ducked> ducked)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.WorkspaceDir);
            File.WriteAllText(StateFile, JsonSerializer.Serialize(ducked), new UTF8Encoding(false));
        }
        catch (Exception ex) { Logger.Error("Could not save the duck state", ex); }
    }

    /// <summary>At start-up: if the app died while ducked, put those sessions back to their saved volumes.</summary>
    public static void RestoreAfterCrash()
    {
        try
        {
            if (!File.Exists(StateFile)) return;
            var saved = JsonSerializer.Deserialize<List<Ducked>>(File.ReadAllText(StateFile)) ?? new List<Ducked>();
            using (var snap = CaptureSessions())
            {
                var byId = snap.ByInstanceId();
                foreach (var d in saved)
                    if (byId.TryGetValue(d.InstanceId, out var session))
                        session.SimpleAudioVolume.Volume = Math.Clamp(d.Original, 0f, 1f);
            }
            File.Delete(StateFile);
            Logger.Warn($"Restored {saved.Count} audio session(s) left ducked by an earlier run");
        }
        catch (Exception ex)
        {
            Logger.Error("Restoring ducked audio after a crash failed", ex);
        }
    }

    /// <summary>Restores at once (app exit, unhandled exception).</summary>
    public void RestoreNow()
    {
        lock (_gate)
        {
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            try { if (_ducked != null) Restore(TimeSpan.FromMilliseconds(80)); }
            catch (Exception ex) { Logger.Error("Restoring audio failed", ex); }
        }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        RestoreNow();
        _timer.Dispose();
    }
}
