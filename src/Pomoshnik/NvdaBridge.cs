using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pomoshnik;

/// <summary>
/// The app side of the NVDA bridge (ARCHITECTURE.md "NVDA bridge"): a per-user named pipe server
/// <c>\\.\pipe\pomoshnik-nvda-&lt;username&gt;</c> (ACL: this user only, no network logons) that the "Pomoshnik Bridge"
/// NVDA add-on connects to. JSON lines both ways. One client at a time; it must be nvda.exe. Connected = the add-on
/// said hello. Only one process can own the pipe (FirstPipeInstance): a second app instance keeps using the DLL.
/// </summary>
sealed class NvdaBridge : IDisposable
{
    static readonly Lazy<NvdaBridge> Shared = new(() => { var b = new NvdaBridge(); b.Start(); return b; });

    /// <summary>The one bridge of this process (started on first use).</summary>
    public static NvdaBridge Instance => Shared.Value;

    public static string PipeName => "pomoshnik-nvda-" + Environment.UserName.Replace('\\', '_').Replace('/', '_');

    readonly CancellationTokenSource _stop = new();
    readonly object _writeLock = new();
    readonly ManualResetEventSlim _connectedEvent = new(false);
    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject?>> _pendingRequests = new();
    NamedPipeServerStream? _pipe;
    volatile bool _connected;
    volatile bool _pipeBusyLogged;
    volatile bool _serving;

    /// <summary>A line finished (the add-on's CallbackCommand at its end was reached).</summary>
    public event Action<long>? Done;
    /// <summary>NVDA dropped our queued lines (he pressed Ctrl, or NVDA cancelled outside busy).</summary>
    public event Action? Cancelled;
    /// <summary>He pressed a key other than Ctrl during busy: he is taking over (busy already ended in NVDA).</summary>
    public event Action? UserKey;
    /// <summary>Connected (hello received) or disconnected.</summary>
    public event Action<bool>? ConnectionChanged;

    public bool IsConnected => _connected;
    /// <summary>The pipe could not be created: another Pomoshnik process (the tray app) owns it.</summary>
    public bool PipeInUseElsewhere => _pipeBusyLogged;
    /// <summary>This process owns the pipe and waits for (or talks to) the add-on.</summary>
    public bool Serving => _serving;

    static string StatusFile => Path.Combine(AppPaths.WorkspaceDir, "nvda-bridge.json");
    public string? NvdaVersion { get; private set; }
    public string? AddonVersion { get; private set; }

    void Start() => _ = Task.Run(ServeLoopAsync);

    /// <summary>Blocks until the add-on has said hello, or the timeout passed.</summary>
    public bool WaitForConnection(TimeSpan timeout) => _connectedEvent.Wait(timeout);

    /// <summary>Sends one JSON line. False if not connected or the write failed (the caller falls back).</summary>
    public bool Send(object message)
    {
        var pipe = _pipe;
        if (!_connected || pipe == null) return false;
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n");
        try
        {
            lock (_writeLock)
            {
                pipe.Write(bytes, 0, bytes.Length);
                pipe.Flush();
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Logger.Warn($"NVDA bridge: write failed ({ex.GetType().Name})");
            return false;
        }
    }

    /// <summary>Sends a message with <paramref name="reqId"/> and awaits the matching reply, or null on timeout / disconnect.</summary>
    public async Task<JsonObject?> RequestAsync(object messageWithReqId, string reqId, TimeSpan timeout)
    {
        if (!_connected || string.IsNullOrEmpty(reqId)) return null;
        var tcs = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pendingRequests.TryAdd(reqId, tcs)) return null;
        try
        {
            if (!Send(messageWithReqId) || !_connected)
            {
                _pendingRequests.TryRemove(reqId, out _);
                return null;
            }
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                return await tcs.Task.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
        finally
        {
            _pendingRequests.TryRemove(reqId, out _);
        }
    }

    async Task ServeLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, PipeAcl());
                _pipeBusyLogged = false;
                _serving = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another Pomoshnik process owns the pipe: this one speaks through the DLL.
                if (!_pipeBusyLogged) Logger.Info($"NVDA bridge: pipe {PipeName} is used by another process ({ex.GetType().Name}); retrying");
                _pipeBusyLogged = true;
                if (await Delay(TimeSpan.FromSeconds(5))) return;
                continue;
            }

            try
            {
                await pipe.WaitForConnectionAsync(_stop.Token);
                if (!ClientIsNvda(pipe, out var client))
                {
                    Logger.Warn($"NVDA bridge: refused a client that is not NVDA ({client})");
                    continue;
                }
                _pipe = pipe;
                await ReadLoopAsync(pipe);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Logger.Error("NVDA bridge: pipe failed", ex);
            }
            finally
            {
                _pipe = null;
                SetConnected(false);
                lock (_writeLock) pipe.Dispose();
            }
        }
    }

    async Task ReadLoopAsync(NamedPipeServerStream pipe)
    {
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        while (!_stop.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(_stop.Token);
            if (line == null) return; // the add-on (NVDA) went away
            if (line.Length == 0) continue;
            try
            {
                Handle(JsonNode.Parse(line) as JsonObject);
            }
            catch (JsonException)
            {
                Logger.Warn("NVDA bridge: unreadable line from the add-on");
            }
        }
    }

    void Handle(JsonObject? message)
    {
        switch (message?["t"]?.GetValue<string>())
        {
            case "hello":
                NvdaVersion = message["nvda"]?.GetValue<string>();
                AddonVersion = message["addon"]?.GetValue<string>();
                Logger.Info($"NVDA bridge: connected (NVDA {NvdaVersion}, add-on {AddonVersion})");
                SetConnected(true);
                break;
            case "done":
                Done?.Invoke(message["id"]?.GetValue<long>() ?? 0);
                break;
            case "cancelled":
                Logger.Info("NVDA bridge: NVDA cancelled our speech");
                Cancelled?.Invoke();
                break;
            case "userKey":
                Logger.Info("NVDA bridge: he pressed a key during busy (taking over)");
                UserKey?.Invoke();
                break;
            case "nvdaSpeechState":
            case "focus":
                if (message["reqId"] is JsonValue rv && rv.TryGetValue(out string? reqId) &&
                    !string.IsNullOrEmpty(reqId) && _pendingRequests.TryRemove(reqId, out var tcs))
                    tcs.TrySetResult(message);
                break;
        }
    }

    void SetConnected(bool connected)
    {
        if (_connected == connected) return;
        _connected = connected;
        if (connected) _connectedEvent.Set();
        else
        {
            _connectedEvent.Reset();
            FailPendingRequests();
            Logger.Info("NVDA bridge: disconnected");
        }
        WriteStatus(connected);
        try { ConnectionChanged?.Invoke(connected); }
        catch (Exception ex) { Logger.Error("NVDA bridge: connection handler failed", ex); }
    }

    void FailPendingRequests()
    {
        foreach (var key in _pendingRequests.Keys.ToList())
            if (_pendingRequests.TryRemove(key, out var tcs))
                tcs.TrySetResult(null);
    }

    /// <summary>For --check while the tray app owns the pipe: whether it is connected right now.</summary>
    void WriteStatus(bool connected)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.WorkspaceDir);
            File.WriteAllText(StatusFile, JsonSerializer.Serialize(new
            {
                connected,
                nvda = NvdaVersion,
                addon = AddonVersion,
                pid = Environment.ProcessId,
                at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The status the pipe-owning Pomoshnik process wrote, if that process is still running.</summary>
    public static (bool Connected, string? Nvda, string? Addon)? ReadStatusOfOtherProcess()
    {
        try
        {
            if (!File.Exists(StatusFile) || JsonNode.Parse(File.ReadAllText(StatusFile)) is not JsonObject json) return null;
            var pid = json["pid"]?.GetValue<int>() ?? 0;
            using var process = Process.GetProcessById(pid);
            if (!process.ProcessName.Equals("Pomoshnik", StringComparison.OrdinalIgnoreCase)) return null;
            return (json["connected"]?.GetValue<bool>() == true, json["nvda"]?.GetValue<string>(), json["addon"]?.GetValue<string>());
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    /// <summary>Only this user (full control); network logons explicitly denied.</summary>
    static PipeSecurity PipeAcl()
    {
        var security = new PipeSecurity();
        var me = WindowsIdentity.GetCurrent().User!;
        security.AddAccessRule(new PipeAccessRule(me, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.SetOwner(me);
        return security;
    }

    static bool ClientIsNvda(NamedPipeServerStream pipe, out string client)
    {
        client = "?";
        try
        {
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle.DangerousGetHandle(), out var pid)) return false;
            using var process = Process.GetProcessById((int)pid);
            client = process.ProcessName;
            return client.StartsWith("nvda", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <returns>True if the bridge is being disposed.</returns>
    async Task<bool> Delay(TimeSpan time)
    {
        try { await Task.Delay(time, _stop.Token); return false; }
        catch (OperationCanceledException) { return true; }
    }

    public void Dispose()
    {
        _stop.Cancel();
        FailPendingRequests();
        try { lock (_writeLock) _pipe?.Dispose(); } catch { }
    }

    /// <summary>Disposes the shared bridge if it was ever started (app exit: the add-on ends busy on disconnect).</summary>
    public static void Shutdown()
    {
        if (Shared.IsValueCreated) Shared.Value.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    // ------------------------------------------------------------------------------------------------- for --check

    /// <summary>The NVDA user configuration folder (where add-ons live): %APPDATA%\nvda, or %LOCALAPPDATA%\nvda when
    /// NVDA was installed with configInLocalAppData.</summary>
    public static string NvdaConfigDir()
    {
        // Tests: an NVDA started with --config-path=<dir> (POMOSHNIK_NVDA_CONFIG_DIR=<dir>).
        if (Environment.GetEnvironmentVariable("POMOSHNIK_NVDA_CONFIG_DIR") is { Length: > 0 } custom) return custom;
        foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
        {
            try
            {
                using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view);
                using var key = hklm.OpenSubKey(@"SOFTWARE\NVDA");
                if (key?.GetValue("configInLocalAppData") is int v && v != 0)
                    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "nvda");
            }
            catch { }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "nvda");
    }

    /// <summary>The installed add-on's version (from its manifest.ini), or null if it is not installed.</summary>
    public static string? InstalledAddonVersion(out bool disabled)
    {
        disabled = false;
        var dir = Path.Combine(NvdaConfigDir(), "addons", "pomoshnikBridge");
        var manifest = Path.Combine(dir, "manifest.ini");
        if (!File.Exists(manifest)) return null;
        try
        {
            var state = Path.Combine(NvdaConfigDir(), "addonsState.json");
            if (File.Exists(state) && JsonNode.Parse(File.ReadAllText(state)) is JsonObject json)
                disabled = new[] { "disabledAddons", "pendingDisableSet", "pendingRemovesSet" }
                    .Any(k => json[k] is JsonArray a && a.Any(n => n?.GetValue<string>() == "pomoshnikBridge"));
        }
        catch { }
        foreach (var line in File.ReadAllLines(manifest))
        {
            var parts = line.Split('=', 2);
            if (parts.Length == 2 && parts[0].Trim() == "version") return parts[1].Trim().Trim('"');
        }
        return "?";
    }
}
