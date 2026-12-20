using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pomoshnik;

/// <summary>
/// The app owns the agent's Chrome: installed Chrome on the dedicated profile with a DevTools (CDP) port on
/// 127.0.0.1. Playwright MCP connects to it with --cdp-endpoint instead of launching its own browser, so
/// restarting Claude («нов разговор», a crash) leaves Chrome, its tabs and any music running.
///
/// The port is chosen once per app run: the port of a Chrome we already started on the profile (saved in
/// pomoshnik-devtools-port.txt in the profile folder), otherwise that saved port if free, otherwise a random free port. If Chrome is closed it is started again on the same
/// port the next time the agent needs it, and Playwright MCP reconnects by itself on its next tool call.
///
/// Risk: any local process can drive the logged-in browser through this port. It is bound to 127.0.0.1 only
/// (Chrome's default) and random, see ARCHITECTURE.md.
/// </summary>
sealed class BrowserHost
{
    public sealed record Tab(string Id, string Title, string Url, string WebSocketUrl);

    /// <summary>Thrown with a Macedonian sentence that can be spoken to the user.</summary>
    public sealed class BrowserException(string spokenMessage, string logDetail) : Exception(logDetail)
    {
        public string SpokenMessage { get; } = spokenMessage;
    }

    public static string NoChromeLine => "Не најдов Brave ни Google Chrome. " + Helper.ContactLine();
    public const string ChromeBlockedLine = "Прелистувачот на помошникот е веќе отворен на друг начин. Затворете го прелистувачот и обидете се повторно.";

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    /// <summary>
    /// What BrowserHost does to the outside world, replaceable for the --test-browser-race self-check (which must
    /// never start a real Chrome): find chrome.exe, launch it, check a DevTools port, list and kill the browser
    /// processes of our profile.
    /// </summary>
    internal sealed class Hooks
    {
        public Func<string?> FindChrome { get; init; } = AppPaths.FindBrowser;
        public Func<string, IReadOnlyList<string>, Process?> Launch { get; init; } = StartWithoutFocus;
        public Func<int, bool> IsAlive { get; init; } = BrowserHost.IsAlive;
        public Func<IReadOnlyList<int>> ProfileBrowserProcesses { get; init; } = FindProfileBrowserProcesses;
        public Action<int> Kill { get; init; } = KillProcessTree;
        public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(20);
        public bool RestoreFocus { get; init; } = true;
    }

    readonly object _gate = new();
    readonly Hooks _env;
    Process? _process;
    DateTime _lastPortOkUtc;

    public BrowserHost() : this(new Hooks()) { }

    internal BrowserHost(Hooks env)
    {
        _env = env;
        // Choose the port under the profile's cross-process lock and save it at once: the tray app (autostart) and
        // --open-browser-profile (installer) may start at the same moment, and two random ports on one profile made
        // both Chromes hand off to each other and exit (seen in a real log). Now the second process reads the port
        // the first one chose. A Chrome already answering on the saved port (or on DevToolsActivePort) is reused;
        // otherwise the saved port if free; otherwise a random free port.
        using var startLock = AcquireStartLock(TimeSpan.FromSeconds(10));
        var saved = ReadSavedPort();
        var active = ReadDevToolsActivePort();
        Port = active is int a && _env.IsAlive(a) ? a
             : saved is int alive && _env.IsAlive(alive) ? alive
             : saved is int free && IsFree(free) ? free
             : FindFreePort();
        if (Port != saved) SavePort(Port);
    }

    /// <summary>The port we started Chrome with, kept next to the profile (Chrome writes no DevToolsActivePort for a fixed port).</summary>
    static string PortFile => Path.Combine(AppPaths.ChromeProfileDir, "pomoshnik-devtools-port.txt");

    public int Port { get; }

    /// <summary>For Playwright MCP's --cdp-endpoint ({{CDP_ENDPOINT}} in mcp.template.json).</summary>
    public string Endpoint => $"http://127.0.0.1:{Port}";

    public bool IsRunning => _env.IsAlive(Port);

    /// <summary>
    /// Starts Chrome if it is not running (no-op otherwise). When it has to start Chrome, initialUrls become
    /// its first tabs. Returns true if this call started Chrome (false: it was already running, maybe started by
    /// another Pomoshnik process a moment ago). Throws BrowserException when Chrome is missing or does not open its
    /// DevTools port after two attempts.
    ///
    /// Serialized twice: in this process (lock) and across processes (a named mutex per profile), so concurrent
    /// callers share one launch. A Chrome left on our profile that does not answer on our port (stuck, or started
    /// some other way) would swallow the launch, so it is stopped first (only processes with our --user-data-dir).
    /// </summary>
    public bool EnsureRunning(IReadOnlyList<string>? initialUrls = null, bool foreground = false)
    {
        lock (_gate)
        {
            if (_env.IsAlive(Port))
            {
                _lastPortOkUtc = DateTime.UtcNow;
                if (foreground) BringChromeToFront();
                return false;
            }
            using var startLock = AcquireStartLock(_env.StartTimeout * 2 + TimeSpan.FromSeconds(15))
                ?? throw new BrowserException(ChromeBlockedLine, $"another Pomoshnik process is still starting {AppPaths.BrowserDisplayName}");
            if (_env.IsAlive(Port))
            {
                _lastPortOkUtc = DateTime.UtcNow;
                Logger.Info($"{AppPaths.BrowserDisplayName} was started by another Pomoshnik process");
                if (foreground) BringChromeToFront();
                return false;
            }

            var chrome = _env.FindChrome() ?? throw new BrowserException(NoChromeLine, "Neither Brave nor Google Chrome found");
            var browserExe = Path.GetFileName(chrome);
            Directory.CreateDirectory(AppPaths.ChromeProfileDir);
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                if (StopStrayChrome())
                {
                    _lastPortOkUtc = DateTime.UtcNow;
                    if (foreground) BringChromeToFront();
                    return false; // it came up on our port after all
                }
                if (TryLaunch(chrome, initialUrls, restoreFocus: !foreground))
                {
                    _lastPortOkUtc = DateTime.UtcNow;
                    if (foreground) BringChromeToFront();
                    return true;
                }
                Logger.Warn($"{browserExe} start attempt {attempt} failed (port {Port})");
            }
            // Browser was already running on this profile without our port and could not be stopped, or does not start.
            throw new BrowserException(ChromeBlockedLine, $"{browserExe} did not open port {Port} within {_env.StartTimeout.TotalSeconds} s (2 attempts)");
        }
    }

    /// <summary>
    /// A browser process on our profile that does not answer on our port: wait 3 s (it may just be starting), then
    /// kill it (only processes whose command line has our --user-data-dir). Returns true if the port came up.
    /// </summary>
    bool StopStrayChrome()
    {
        var stray = _env.ProfileBrowserProcesses();
        if (stray.Count == 0) return false;
        for (int i = 0; i < 12; i++) { if (_env.IsAlive(Port)) return true; Thread.Sleep(250); }
        Logger.Warn($"{AppPaths.BrowserDisplayName} is running on the profile without answering on port {Port} (pid {string.Join(", ", stray)}); stopping it");
        foreach (var pid in stray) _env.Kill(pid);
        for (int i = 0; i < 20 && _env.ProfileBrowserProcesses().Count > 0; i++) Thread.Sleep(250);
        return false;
    }

    bool TryLaunch(string chrome, IReadOnlyList<string>? initialUrls, bool restoreFocus = true)
    {
        var previous = restoreFocus ? WindowFocus.Foreground() : IntPtr.Zero;
        if (!restoreFocus) WindowFocus.AllowNextForeground();
        var args = new List<string>
        {
            $"--user-data-dir={AppPaths.ChromeProfileDir}",
            $"--remote-debugging-port={Port}",
            "--no-first-run",
            "--no-default-browser-check",
            // No "restore pages?" bubble after the browser was stopped (the app stops a stuck one; NVDA would read it).
            "--hide-crash-restore-bubble",
            // Background mode: the agent works in this window while he uses another program, so it must keep
            // rendering, running timers and playing media when it is covered or not focused (the reader takes
            // element screenshots; YouTube must not pause), and autoplay must not need a click.
            "--disable-backgrounding-occluded-windows",
            "--disable-renderer-backgrounding",
            "--disable-background-timer-throttling",
            "--autoplay-policy=no-user-gesture-required",
        };
        args.AddRange(initialUrls ?? Array.Empty<string>());

        SavePort(Port);
        var browserExe = Path.GetFileName(chrome);
        Logger.Info($"Starting {browserExe} on 127.0.0.1:{Port} with profile {AppPaths.ChromeProfileDir}");
        _process?.Dispose();
        _process = _env.Launch(chrome, args);
        DateTime? exitedAt = null;
        if (_process != null)
        {
            _process.EnableRaisingEvents = true;
            var pid = _process.Id;
            _process.Exited += (_, _) => Logger.Info($"{browserExe} process {pid} exited");
        }

        var deadline = DateTime.Now + _env.StartTimeout;
        while (DateTime.Now < deadline)
        {
            Thread.Sleep(250);
            if (_env.IsAlive(Port))
            {
                Logger.Info($"{browserExe} DevTools endpoint is up");
                if (restoreFocus && _env.RestoreFocus) GiveFocusBackAfterStart(previous);
                return true;
            }
            // The launched browser process exited without opening the port: it handed its arguments to another
            // Chrome on the profile (which will not open our port). Give up this attempt after a short grace.
            bool exited;
            try { exited = _process?.HasExited == true; } catch (InvalidOperationException) { exited = false; }
            if (exited)
            {
                exitedAt ??= DateTime.Now;
                if (DateTime.Now - exitedAt > TimeSpan.FromSeconds(2)) return false;
            }
        }
        return false;
    }

    void BringChromeToFront()
    {
        for (int i = 0; i < 10; i++)
        {
            var window = WindowFocus.FindAgentChromeWindow(BrowserProcessId(), "");
            if (window != IntPtr.Zero)
            {
                WindowFocus.BringToFront(window);
                return;
            }
            Thread.Sleep(150);
        }
    }

    /// <summary>The profile's cross-process start lock (null if not acquired within the timeout).</summary>
    static IDisposable? AcquireStartLock(TimeSpan timeout)
    {
        var name = @"Local\Pomoshnik-Chrome-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(AppPaths.ChromeProfileDir).ToLowerInvariant())))[..16];
        var mutex = new Mutex(false, name);
        try
        {
            if (mutex.WaitOne(timeout)) return new MutexRelease(mutex);
        }
        catch (AbandonedMutexException)
        {
            return new MutexRelease(mutex); // a process died while starting Chrome: the lock is ours now
        }
        Logger.Warn($"{AppPaths.BrowserDisplayName} start lock not acquired within {timeout.TotalSeconds} s");
        mutex.Dispose();
        return null;
    }

    sealed class MutexRelease(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
            mutex.Dispose();
        }
    }

    static void SavePort(int port)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ChromeProfileDir);
            File.WriteAllText(PortFile, port.ToString());
        }
        catch (IOException ex) { Logger.Error($"Could not save the {AppPaths.BrowserDisplayName} port", ex); }
    }

    /// <summary>The port in the profile's DevToolsActivePort file (written by Chrome for --remote-debugging-port=0).</summary>
    static int? ReadDevToolsActivePort()
    {
        try
        {
            var file = Path.Combine(AppPaths.ChromeProfileDir, "DevToolsActivePort");
            if (!File.Exists(file)) return null;
            var first = File.ReadLines(file).FirstOrDefault()?.Trim();
            return int.TryParse(first, out var port) && port is > 1024 and < 65536 ? port : null;
        }
        catch (IOException) { return null; }
    }

    static void KillProcessTree(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
            Logger.Info($"Stopped {AppPaths.BrowserDisplayName} process {pid} (our profile)");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Logger.Warn($"Could not stop {AppPaths.BrowserDisplayName} process {pid}: {ex.Message}");
        }
    }

    /// <summary>
    /// Chrome activates its new window even when started with SW_SHOWNOACTIVATE. For the first 3 seconds after the
    /// start, whenever the agent's Chrome has taken the foreground, give it back to the window he was in. Runs in the
    /// background so the first browser action is not delayed.
    /// </summary>
    void GiveFocusBackAfterStart(IntPtr previous)
    {
        if (previous == IntPtr.Zero) return;
        Task.Run(() =>
        {
            for (int i = 0; i < 15; i++)
            {
                WindowFocus.RestoreIfAgentChromeTook(previous, BrowserProcessId());
                Thread.Sleep(200);
            }
        });
    }

    /// <summary>Normal web page tabs (most recently used first, as Chrome lists them). Empty if Chrome is not running.</summary>
    public IReadOnlyList<Tab> ListTabs()
    {
        var now = DateTime.UtcNow;
        if (now - _lastPortOkUtc > TimeSpan.FromSeconds(3))
        {
            if (!PortAnswers(Port)) return Array.Empty<Tab>();
            _lastPortOkUtc = now;
        }
        try
        {
            var json = Http.GetStringAsync($"{Endpoint}/json/list").GetAwaiter().GetResult();
            _lastPortOkUtc = DateTime.UtcNow;
            var tabs = new List<Tab>();
            foreach (var t in JsonNode.Parse(json)!.AsArray())
            {
                if (t?["type"]?.GetValue<string>() != "page") continue;
                var url = t["url"]?.GetValue<string>() ?? "";
                if (url.StartsWith("devtools://", StringComparison.OrdinalIgnoreCase)) continue;
                tabs.Add(new Tab(t["id"]?.GetValue<string>() ?? "", t["title"]?.GetValue<string>() ?? "", url,
                                 t["webSocketDebuggerUrl"]?.GetValue<string>() ?? ""));
            }
            return tabs;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _lastPortOkUtc = DateTime.MinValue;
            return Array.Empty<Tab>();
        }
    }

    /// <summary>
    /// Opens a new tab in the running Chrome without bringing it (or the window) to the front by default: CDP
    /// Target.createTarget with background=!foreground on the browser connection. Falls back to /json/new.
    /// </summary>
    public Tab OpenTab(string url, bool foreground = false)
    {
        var previous = foreground ? IntPtr.Zero : WindowFocus.Foreground();
        try
        {
            var created = BrowserCallAsync("Target.createTarget",
                new JsonObject { ["url"] = url, ["background"] = !foreground }, TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (created?["targetId"]?.ToString() is { Length: > 0 } id)
            {
                for (int i = 0; i < 20; i++)
                {
                    if (ListTabs().FirstOrDefault(t => t.Id == id) is { } tab) return tab;
                    Thread.Sleep(100);
                }
            }
            using var request = new HttpRequestMessage(HttpMethod.Put, $"{Endpoint}/json/new?{Uri.EscapeDataString(url)}");
            using var response = Http.Send(request);
            response.EnsureSuccessStatusCode();
            var t = JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
            return new Tab(t["id"]?.GetValue<string>() ?? "", t["title"]?.GetValue<string>() ?? "", t["url"]?.GetValue<string>() ?? url,
                           t["webSocketDebuggerUrl"]?.GetValue<string>() ?? "");
        }
        finally
        {
            if (!foreground) WindowFocus.RestoreIfAgentChromeTook(previous, BrowserProcessId());
        }
    }

    /// <summary>Closes one tab (CDP Target.closeTarget). Used by test hooks to clean up what they opened.</summary>
    public bool CloseTab(Tab tab) =>
        BrowserCallAsync("Target.closeTarget", new JsonObject { ["targetId"] = tab.Id }, TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() != null;

    /// <summary>Closes the whole browser (CDP Browser.close). Used by test hooks that started it.</summary>
    public void CloseBrowser() =>
        BrowserCallAsync("Browser.close", new JsonObject(), TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

    /// <summary>
    /// Makes a tab the active one in its Chrome window (CDP /json/activate) so it renders and loads (the reader
    /// needs that). Background mode: if that pulled the window to the front, focus goes back to where he was.
    /// </summary>
    public bool ActivateTab(Tab tab)
    {
        var previous = WindowFocus.Foreground();
        try
        {
            using var response = Http.GetAsync($"{Endpoint}/json/activate/{tab.Id}").GetAwaiter().GetResult();
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
        finally
        {
            Thread.Sleep(150);
            WindowFocus.RestoreIfAgentChromeTook(previous, BrowserProcessId());
        }
    }

    /// <summary>
    /// Makes a tab able to start media without taking his focus: Chrome does not load video in a tab that has never
    /// been visible (a background tab, or any tab of a minimized window). Activates the tab inside its window and
    /// un-minimizes the window without activating it.
    /// </summary>
    public void MakeVisibleWithoutFocus(Tab tab)
    {
        ActivateTab(tab);
        var window = WindowFocus.FindAgentChromeWindow(BrowserProcessId(), tab.Title);
        if (WindowFocus.UnminimizeWithoutFocus(window)) Logger.Info($"Agent {AppPaths.BrowserDisplayName} was minimized; shown again without focus so media can start");
    }

    /// <summary>
    /// The handoff (focus_browser_tab): activates the tab and brings its Chrome window to the foreground, so NVDA
    /// lands on the page. The only place the agent's Chrome is meant to take his focus.
    /// </summary>
    public bool FocusTab(Tab tab)
    {
        try
        {
            using var response = Http.GetAsync($"{Endpoint}/json/activate/{tab.Id}").GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return false; }
        Thread.Sleep(300); // the window title follows the active tab
        return WindowFocus.BringToFront(WindowFocus.FindAgentChromeWindow(BrowserProcessId(), tab.Title));
    }

    int _browserPid;

    /// <summary>
    /// The agent Chrome's browser process (it owns the windows): the chrome.exe whose command line has our
    /// --user-data-dir and no --type=. 0 if Chrome is not running. His own Chrome has a different user-data-dir.
    /// </summary>
    public int BrowserProcessId()
    {
        if (_browserPid != 0 && IsProcessAlive(_browserPid)) return _browserPid;
        _browserPid = _env.ProfileBrowserProcesses().FirstOrDefault();
        return _browserPid;
    }

    /// <summary>Every brave.exe or chrome.exe browser process (no --type=) whose command line has our --user-data-dir.</summary>
    static IReadOnlyList<int> FindProfileBrowserProcesses()
    {
        var found = new List<int>();
        try
        {
            var profile = Path.TrimEndingDirectorySeparator(AppPaths.ChromeProfileDir);
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'brave.exe' OR Name = 'chrome.exe'");
            foreach (var process in searcher.Get())
            {
                var commandLine = process["CommandLine"] as string ?? "";
                if (commandLine.Contains("--type=", StringComparison.Ordinal)) continue;
                if (commandLine.Contains($"--user-data-dir={profile}", StringComparison.OrdinalIgnoreCase) ||
                    commandLine.Contains($"--user-data-dir=\"{profile}\"", StringComparison.OrdinalIgnoreCase))
                    found.Add(Convert.ToInt32(process["ProcessId"]));
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"Could not find the agent {AppPaths.BrowserDisplayName} process", ex);
        }
        return found;
    }

    static bool IsProcessAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Sends one command on the browser-level CDP connection (/json/version webSocketDebuggerUrl).</summary>
    async Task<JsonObject?> BrowserCallAsync(string method, JsonObject parameters, TimeSpan timeout)
    {
        try
        {
            var version = JsonNode.Parse(await Http.GetStringAsync($"{Endpoint}/json/version").ConfigureAwait(false));
            var url = version?["webSocketDebuggerUrl"]?.ToString() ?? "";
            return url.Length == 0 ? null : await CallAsync(new Tab("browser", "", "", url), method, parameters, timeout).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Starts Chrome with CreateProcess: no inherited handles (it outlives us, and a caller that pipes our output
    /// must not wait for Chrome), and STARTUPINFO SW_SHOWNOACTIVATE so its window appears without taking the
    /// foreground from the program he is using. A separate --user-data-dir is a separate Chrome instance, so
    /// this never opens tabs in his own Chrome.
    /// </summary>
    static Process? StartWithoutFocus(string exe, IEnumerable<string> args)
    {
        var commandLine = new StringBuilder(Quote(exe));
        foreach (var arg in args) commandLine.Append(' ').Append(Quote(arg));
        var startup = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), dwFlags = STARTF_USESHOWWINDOW, wShowWindow = SW_SHOWNOACTIVATE };
        if (!CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref startup, out var info))
        {
            Logger.Warn($"CreateProcess for {Path.GetFileName(exe)} failed ({Marshal.GetLastWin32Error()}), using ShellExecute");
            var psi = new ProcessStartInfo(exe) { UseShellExecute = true };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            return Process.Start(psi);
        }
        CloseHandle(info.hThread);
        CloseHandle(info.hProcess);
        try { return Process.GetProcessById(info.dwProcessId); } catch (ArgumentException) { return null; }
    }

    /// <summary>Windows command-line quoting (CommandLineToArgvW rules).</summary>
    static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
        var sb = new StringBuilder("\"");
        int backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') sb.Append('\\', backslashes * 2 + 1).Append('"');
            else sb.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        return sb.Append('\\', backslashes * 2).Append('"').ToString();
    }

    const int STARTF_USESHOWWINDOW = 0x1;
    const short SW_SHOWNOACTIVATE = 4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcess(string? application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory, ref STARTUPINFO startup, out PROCESS_INFORMATION info);

    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// Evaluates a JavaScript expression in a tab through its own CDP connection (Runtime.evaluate, returnByValue)
    /// and returns the result as JSON, or null on failure/timeout. Uses no AI tokens; meant for the app's own
    /// page reading (the Facebook reader, the Gmail read-back), not for the agent.
    /// </summary>
    public async Task<JsonNode?> EvaluateAsync(Tab tab, string expression, TimeSpan timeout)
    {
        var result = await CallAsync(tab, "Runtime.evaluate",
            new JsonObject { ["expression"] = expression, ["returnByValue"] = true, ["awaitPromise"] = true, ["userGesture"] = true }, timeout).ConfigureAwait(false);
        if (result?["exceptionDetails"] is JsonNode error)
        {
            Logger.Warn("Page script failed: " + Shorten(error["exception"]?["description"]?.ToString() ?? error.ToJsonString()));
            return null;
        }
        return result?["result"]?["value"]?.DeepClone();
    }

    /// <summary>
    /// Sends one CDP command to a tab over its own WebSocket and returns the "result" object, or null on
    /// failure/timeout/CDP error. (Chrome allows several clients per tab, so this works next to Playwright MCP.)
    /// </summary>
    public async Task<JsonObject?> CallAsync(Tab tab, string method, JsonObject? parameters, TimeSpan timeout)
    {
        if (tab.WebSocketUrl.Length == 0) return null;
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(new Uri(tab.WebSocketUrl), cts.Token).ConfigureAwait(false);
            var request = new JsonObject { ["id"] = 1, ["method"] = method, ["params"] = parameters ?? new JsonObject() };
            await socket.SendAsync(Encoding.UTF8.GetBytes(request.ToJsonString()), WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);

            var buffer = new byte[64 * 1024];
            while (true)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer, cts.Token).ConfigureAwait(false);
                    if (part.MessageType == WebSocketMessageType.Close) return null;
                    message.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);

                var reply = JsonNode.Parse(message.ToArray());
                if (reply?["id"]?.GetValue<int>() != 1) continue; // an event, not our answer
                try
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", closeCts.Token).ConfigureAwait(false);
                }
                catch { }
                if (reply["error"] is JsonNode cdpError)
                {
                    Logger.Warn($"CDP {method} failed: {Shorten(cdpError.ToJsonString())}");
                    return null;
                }
                return reply["result"]?.DeepClone() as JsonObject;
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    static string Shorten(string s) => s.Length > 300 ? s[..300] + "…" : s;

    /// <summary>Whether a tab is playing sound right now (a media element that is playing and not muted).</summary>
    public async Task<bool> IsPlayingAudioAsync(Tab tab)
    {
        if (!tab.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return false;
        const string script = "[...document.querySelectorAll('video,audio')].some(m => !m.paused && !m.muted && m.volume > 0 && m.readyState > 2)";
        var value = await EvaluateAsync(tab, script, TimeSpan.FromMilliseconds(800)).ConfigureAwait(false);
        return value is JsonValue v && v.TryGetValue(out bool playing) && playing;
    }

    static int? ReadSavedPort()
    {
        try
        {
            return File.Exists(PortFile) && int.TryParse(File.ReadAllText(PortFile).Trim(), out var port) && port is > 1024 and < 65536 ? port : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    static bool IsFree(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>
    /// Fast check that something listens on the port. On Windows a connection to a closed localhost port is only
    /// refused after about 2 s (SYN retries), which every utterance would pay in the context line while Chrome is
    /// closed; a running Chrome accepts within a few milliseconds.
    /// </summary>
    static bool PortAnswers(int port)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), cts.Token).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    static bool IsAlive(int port)
    {
        if (!PortAnswers(port)) return false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            using var response = Http.GetAsync($"http://127.0.0.1:{port}/json/version", cts.Token).GetAwaiter().GetResult();
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    static int FindFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
