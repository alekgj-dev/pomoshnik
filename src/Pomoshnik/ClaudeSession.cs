using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pomoshnik;

/// <summary>
/// One long-lived headless Claude Code process in stream-json mode (multi-turn).
/// Events are raised on a background reader thread.
///
/// Permissions: claude runs with --permission-mode default and --permission-prompt-tool stdio, so every tool
/// call that is not hard-blocked arrives here as a control_request "can_use_tool" and must be answered with
/// <see cref="PermissionRequest.Allow"/> or <see cref="PermissionRequest.Deny"/> (see PermissionGate).
/// </summary>
sealed class ClaudeSession : IDisposable
{
    /// <summary>
    /// Tools removed on the command line, whatever the app decides: desktop (Windows-MCP 0.9.1) shell, registry and
    /// process killing (it could kill NVDA); (FileSystem is allowed, only in his folders: PermissionGate.CheckFileSystem); browser_run_code_unsafe (arbitrary code in the Playwright
    /// Node process) and browser_evaluate (arbitrary JavaScript in his logged-in pages).
    /// browser_file_upload stays: Playwright MCP limits it to the workspace folder, and the app confirms it.
    /// </summary>
    public static readonly string[] DisallowedTools =
    {
        "mcp__desktop__PowerShell",
        "mcp__desktop__Registry",
        "mcp__desktop__Process",
        "mcp__browser__browser_run_code_unsafe",
        "mcp__browser__browser_evaluate",
    };

    /// <summary>Environment variables a parent Claude Code session sets; they must not leak into our child.</summary>
    static readonly string[] InheritedSessionVariables =
    {
        "CLAUDECODE", "AI_AGENT", "CLAUDE_PID", "CLAUDE_EFFORT", "CLAUDE_AGENT_SDK_VERSION",
    };

    /// <param name="Interrupted">The turn was stopped by <see cref="Interrupt"/>; its text was not passed on.</param>
    /// <param name="ErrorKind">The "error" of an assistant message in this turn (e.g. rate_limit, authentication_failed), or "".</param>
    public sealed record TurnResult(bool IsError, string Subtype, string Text, int? ApiErrorStatus, bool Interrupted, string ErrorKind);

    /// <param name="Status">allowed, allowed_warning or rejected.</param>
    public sealed record RateLimit(string Status, DateTimeOffset? ResetsAt, string Type);

    /// <summary>One can_use_tool request. Answer it exactly once.</summary>
    public sealed class PermissionRequest
    {
        readonly ClaudeSession _session;
        int _answered;

        internal PermissionRequest(ClaudeSession session, string requestId, string toolName, JsonObject input)
        {
            _session = session;
            RequestId = requestId;
            ToolName = toolName;
            Input = input;
        }

        public string RequestId { get; }
        public string ToolName { get; }
        public JsonObject Input { get; }

        public void Allow() => Answer(new JsonObject { ["behavior"] = "allow", ["updatedInput"] = Input.DeepClone() });
        public void Deny(string message) => Answer(new JsonObject { ["behavior"] = "deny", ["message"] = message });

        void Answer(JsonObject decision)
        {
            if (Interlocked.Exchange(ref _answered, 1) == 1) return;
            Logger.Info($"permission {ToolName}: {decision["behavior"]}{(decision["message"] is { } m ? " (" + m + ")" : "")}");
            try
            {
                _session.Write(new JsonObject
                {
                    ["type"] = "control_response",
                    ["response"] = new JsonObject
                    {
                        ["subtype"] = "success",
                        ["request_id"] = RequestId,
                        ["response"] = decision,
                    },
                });
            }
            catch (Exception ex) { Logger.Error("Answering a permission request failed", ex); }
        }
    }

    /// <summary>A finished text block (for the transcript and «repeat»). Speech comes from <see cref="SpeakableText"/>.</summary>
    public event Action<string>? AssistantText;
    /// <summary>
    /// Text to speak now: whole sentences as they stream in (--include-partial-messages), then the rest of the block
    /// when the block is complete. Never half a sentence. Together these chunks are exactly the text blocks.
    /// </summary>
    public event Action<string>? SpeakableText;
    /// <summary>All MCP servers from mcp.json have connected (or failed) after a start; the argument is the time it took.</summary>
    public event Action<TimeSpan>? McpReady;
    public event Action<string>? ToolUse;
    /// <summary>Text of a tool's result (tool name, text). Used by the gate to remember the last desktop Snapshot.</summary>
    public event Action<string, string>? ToolResult;
    public event Action<PermissionRequest>? PermissionRequested;
    /// <summary>Claude Code withdrew a pending permission request (request id), e.g. after an interrupt.</summary>
    public event Action<string>? PermissionCancelled;
    public event Action<RateLimit>? RateLimitChanged;
    public event Action<TurnResult>? TurnFinished;
    /// <summary>The process exited without being asked to (crash).</summary>
    public event Action? Crashed;
    /// <summary>Google connectors are on in settings, but the account has no working Gmail connector (raised once per process start).</summary>
    public event Action? GmailConnectorMissing;
    /// <summary>Three consecutive MCP tool results failed with a connection error.</summary>
    public event Action? McpUnhealthy;

    readonly Settings _settings;
    readonly BrowserHost _browser;
    readonly object _gate = new();
    readonly object _streamLock = new();
    readonly Dictionary<string, string> _toolNames = new(); // tool_use_id → tool name, for ToolResult
    Process? _process;
    bool _stopping;
    bool _loggedInit;
    int _requestCounter;
    int _pendingTurns; // user messages sent whose "result" has not arrived yet
    int _discardCount; // interrupted turns whose text and tool calls are dropped until their "result" arrives
    int _consecutiveMcpErrors;
    string _turnErrorKind = "";
    readonly StringBuilder _stream = new(); // the text block being streamed (guarded by _streamLock)
    int _streamSpoken;                      // how much of it was already passed to SpeakableText (_streamLock)
    bool _streamActive;                     // (_streamLock)
    IReadOnlyList<string> _serverNames = Array.Empty<string>();
    DateTime _startedAt;
    TaskCompletionSource _mcpReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ClaudeSession(Settings settings, BrowserHost browser)
    {
        _settings = settings;
        _browser = browser;
    }

    /// <summary>A turn is running (or queued).</summary>
    public bool IsBusy => Volatile.Read(ref _pendingTurns) > 0;
    public bool IsRunning => _process is { HasExited: false };
    public DateTime LastActivityAt { get; private set; } = DateTime.Now;
    public int TurnCount { get; private set; }
    public long LastInputTokens { get; private set; }
    public bool IsMcpReady => _mcpReady.Task.IsCompletedSuccessfully;

    /// <summary>True when the idle session should be recycled to keep context small and MCP healthy.</summary>
    public bool ShouldAutoReset(int idleMinutes) =>
        IsRunning && !IsBusy && TurnCount > 0 &&
        ((idleMinutes > 0 && DateTime.Now - LastActivityAt >= TimeSpan.FromMinutes(idleMinutes)) || LastContextTokens >= ContextResetTokens);

    /// <summary>Context of one model request (the turn's input summed over its API calls, divided by their number).
    /// The baseline (prompt + tools) is about 70k; only a long conversation reaches the reset size.</summary>
    public long LastContextTokens { get; private set; }
    const long ContextResetTokens = 160_000;

    bool IsDiscarding => Volatile.Read(ref _discardCount) > 0;

    bool DecrementDiscardIfPositive()
    {
        while (true)
        {
            int current = Volatile.Read(ref _discardCount);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref _discardCount, current - 1, current) == current) return true;
        }
    }

    /// <summary>Writes workspace\mcp.json and starts claude. Throws with a log-friendly message on failure.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (IsRunning) return;
            var claude = AppPaths.FindClaude() ?? throw new InvalidOperationException("claude.exe not found");
            var agentDir = AppPaths.AgentDir ?? throw new InvalidOperationException("agent folder (system-prompt.md, mcp.template.json) not found");
            var servers = McpConfig.Write(agentDir, _browser.Endpoint);
            _serverNames = servers;

            var psi = new ProcessStartInfo(claude)
            {
                WorkingDirectory = AppPaths.WorkspaceDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var arg in BuildArguments(Path.Combine(agentDir, "system-prompt.md"), servers)) psi.ArgumentList.Add(arg);
            foreach (var name in psi.Environment.Keys.ToList())
            {
                if (InheritedSessionVariables.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                    name.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase))
                    psi.Environment.Remove(name);
            }
            if (_settings.ClaudeConfigDir.Length > 0) psi.Environment["CLAUDE_CONFIG_DIR"] = _settings.ClaudeConfigDir;
            // A silent Claude Code self-update could change the stream-json protocol under us; the installer
            // updates Claude Code deliberately instead.
            psi.Environment["DISABLE_AUTOUPDATER"] = "1";
            // MCP server start-up timeout (default 30 s). npx/uvx can need longer on a slow or busy PC (measured
            // 19 s and 27 s for --help alone), and a server that misses the timeout stays failed for the session.
            psi.Environment["MCP_TIMEOUT"] = "90000";
            if (!_settings.GoogleConnectors) psi.Environment["ENABLE_CLAUDEAI_MCP_SERVERS"] = "false";

            Logger.Info($"Starting claude: {claude} {string.Join(' ', psi.ArgumentList.Select(a => a.Length == 0 ? "\"\"" : a))}");
            var process = Process.Start(psi) ?? throw new InvalidOperationException("claude did not start");
            _process = process;
            _stopping = false;
            _loggedInit = false;
            _pendingTurns = 0;
            Interlocked.Exchange(ref _discardCount, 0);
            _consecutiveMcpErrors = 0;
            TurnCount = 0;
            LastInputTokens = 0;
            LastContextTokens = 0;
            LastActivityAt = DateTime.Now;
            ResetStream();
            _startedAt = DateTime.Now;
            _mcpReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            new Thread(() => ReadOutput(process)) { IsBackground = true, Name = "claude-stdout" }.Start();
            new Thread(() => ReadErrors(process)) { IsBackground = true, Name = "claude-stderr" }.Start();
            // Pre-warm: claude 2.1.335 connects every MCP server right after it starts, before any user message
            // (verified). Ask for their status (control request mcp_status, no tokens) until all are up, to know
            // when a command will not have to wait for them.
            _ = Task.Run(() => WatchMcpStartupAsync(process));
        }
    }

    public IEnumerable<string> BuildArguments(string systemPromptFile, IReadOnlyList<string> serverNames)
    {
        var args = new List<string>
        {
            "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--verbose",
            "--model", _settings.Model,
            "--effort", _settings.Effort,
            "--mcp-config", AppPaths.McpConfigFile,
            // Only our own servers and the Google connectors may load (see McpConfig.AllowlistSettings).
            "--settings", McpConfig.AllowlistSettings(serverNames, _settings.GoogleConnectors),
            // Built-in tools: the web tools, for research without Chrome (WebFetch URLs are checked by the app, see
            // PermissionGate.CheckWebFetch), and the file tools, only inside his folders (PermissionGate.CheckFiles).
            // No Bash or ToolSearch: a page or an email must never be able to run a program.
            "--tools", "WebSearch,WebFetch,Read,Glob,Grep,Write,Edit",
            // Stream text as it is written, so the first sentence is spoken before the whole block is done.
            "--include-partial-messages",
            "--disallowedTools",
        };
        args.AddRange(DisallowedTools);
        if (!_settings.GoogleConnectors) args.Add("--strict-mcp-config");
        args.AddRange(new[]
        {
            // Every other tool call is asked to the app over stdin (control_request can_use_tool).
            "--permission-mode", "default",
            "--permission-prompt-tool", "stdio",
            // Ignore the user's own Claude Code settings files (hooks, permissions, CLAUDE.md, MCP servers); login still works.
            "--setting-sources", "",
            "--disable-slash-commands",
            "--no-session-persistence",
            "--system-prompt-file", systemPromptFile,
        });
        return args;
    }

    /// <summary>Sends one user turn. Starts the process first if it is not running.</summary>
    public void Send(string text)
    {
        if (!IsRunning) Start();
        LastActivityAt = DateTime.Now;
        Interlocked.Increment(ref _pendingTurns);
        TurnCount++;
        try
        {
            Write(new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject { ["role"] = "user", ["content"] = text },
            });
        }
        catch
        {
            Interlocked.Decrement(ref _pendingTurns);
            if (TurnCount > 0) TurnCount--;
            throw;
        }
    }

    /// <summary>
    /// Asks Claude Code to stop the running turn. Everything the old turn still says or does is dropped until its
    /// "result" arrives, so stale text is never spoken.
    /// </summary>
    public void Interrupt()
    {
        int pending = Volatile.Read(ref _pendingTurns);
        if (!IsRunning || pending <= 0) return;
        while (true)
        {
            int current = Volatile.Read(ref _discardCount);
            if (current >= pending) break;
            if (Interlocked.CompareExchange(ref _discardCount, current + 1, current) == current) break;
        }
        ResetStream();
        Write(new JsonObject
        {
            ["type"] = "control_request",
            ["request_id"] = $"interrupt-{Interlocked.Increment(ref _requestCounter)}",
            ["request"] = new JsonObject { ["subtype"] = "interrupt" },
        });
    }

    /// <summary>Stops the process (closes stdin, then kills the whole tree if it does not exit). Chrome is not touched.</summary>
    public void Stop()
    {
        Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
            _stopping = true;
            _pendingTurns = 0;
            Interlocked.Exchange(ref _discardCount, 0);
            _consecutiveMcpErrors = 0;
        }
        ResetStream();
        if (process != null) StopProcess(process);
    }

    static void StopProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                try { process.StandardInput.Close(); } catch { }
                if (!process.WaitForExit(4000)) process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Stopping claude failed", ex);
        }
        finally
        {
            process.Dispose();
        }
    }

    /// <summary>
    /// «нов разговор»: a fresh process starts at once (its MCP servers warm up while he is still listening to
    /// «Започнав нов разговор.»), and the old one is stopped in the background.
    /// </summary>
    public void Restart()
    {
        Process? old;
        lock (_gate)
        {
            old = _process;
            _process = null;
            _pendingTurns = 0;
            Interlocked.Exchange(ref _discardCount, 0);
            _consecutiveMcpErrors = 0;
            TurnCount = 0;
            LastInputTokens = 0;
            LastContextTokens = 0;
        }
        Start();
        if (old != null) _ = Task.Run(() => StopProcess(old));
    }

    /// <summary>True when the MCP servers of the current process are ready (waits at most timeout).</summary>
    public bool WaitUntilMcpReady(TimeSpan timeout) => _mcpReady.Task.Wait(timeout);

    async Task WatchMcpStartupAsync(Process process)
    {
        var deadline = DateTime.Now + TimeSpan.FromSeconds(100);
        while (DateTime.Now < deadline && ReferenceEquals(process, _process) && !_mcpReady.Task.IsCompleted)
        {
            try
            {
                Write(new JsonObject
                {
                    ["type"] = "control_request",
                    ["request_id"] = $"mcp-status-{Interlocked.Increment(ref _requestCounter)}",
                    ["request"] = new JsonObject { ["subtype"] = "mcp_status" },
                });
            }
            catch (Exception) { return; }
            await Task.Delay(400);
        }
    }

    void HandleMcpStatus(JsonElement response)
    {
        if (_mcpReady.Task.IsCompleted || !response.TryGetProperty("mcpServers", out var servers)) return;
        var ours = servers.EnumerateArray().Where(sv => _serverNames.Contains(Str(sv, "name"))).ToList();
        if (ours.Count < _serverNames.Count || ours.Any(sv => Str(sv, "status") == "pending")) return;
        var took = DateTime.Now - _startedAt;
        Logger.Info($"MCP servers ready {took.TotalMilliseconds:0} ms after start: " +
                    string.Join(", ", ours.Select(sv => $"{Str(sv, "name")}={Str(sv, "status")}")));
        _mcpReady.TrySetResult();
        McpReady?.Invoke(took);
    }

    void Write(JsonNode message)
    {
        var line = message.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        lock (_gate)
        {
            var process = _process ?? throw new InvalidOperationException("claude is not running");
            process.StandardInput.WriteLine(line);
            process.StandardInput.Flush();
        }
    }

    void ReadOutput(Process process)
    {
        try
        {
            string? line;
            while ((line = process.StandardOutput.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                if (!ReferenceEquals(process, _process)) continue; // an old process after «нов разговор»
                try { HandleLine(line); }
                catch (Exception ex) { Logger.Error("Bad line from claude: " + Truncate(line), ex); }
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Reading claude output failed", ex);
        }

        bool unexpected;
        lock (_gate)
        {
            unexpected = !_stopping && ReferenceEquals(_process, process);
            if (unexpected)
            {
                _process = null;
                _pendingTurns = 0;
                Interlocked.Exchange(ref _discardCount, 0);
            }
        }
        int? code = null;
        try { process.WaitForExit(2000); code = process.ExitCode; } catch { }
        Logger.Info($"claude exited (code {code?.ToString() ?? "?"}){(unexpected ? " unexpectedly" : "")}");
        if (unexpected) Crashed?.Invoke();
    }

    void ReadErrors(Process process)
    {
        try
        {
            string? line;
            while ((line = process.StandardError.ReadLine()) != null)
                if (line.Length > 0) Logger.Warn("claude stderr: " + Truncate(line));
        }
        catch { }
    }

    void HandleLine(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
        switch (type)
        {
            case "system" when Str(root, "subtype") == "init":
                if (!_loggedInit)
                {
                    _loggedInit = true;
                    var mcp = root.GetProperty("mcp_servers");
                    Logger.Info($"claude init: model={Str(root, "model")} permissionMode={Str(root, "permissionMode")} " +
                                $"mcp={mcp.GetRawText()} tools={root.GetProperty("tools").GetRawText()}");
                    SaveConnectorStatus(mcp);
                    if (_settings.GoogleConnectors && !HasConnectedGmail(mcp)) GmailConnectorMissing?.Invoke();
                }
                break;

            case "assistant":
                if (root.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind == JsonValueKind.String)
                    break; // a subagent's message, not meant for the user
                if (Str(root, "error") is { Length: > 0 } error)
                {
                    // An API error reported as an assistant message (English text): never speak it.
                    _turnErrorKind = error;
                    Logger.Warn($"assistant error {error}: {Truncate(root.GetProperty("message").GetRawText())}");
                    break;
                }
                foreach (var block in root.GetProperty("message").GetProperty("content").EnumerateArray())
                {
                    switch (Str(block, "type"))
                    {
                        case "text":
                            var text = Str(block, "text");
                            if (IsDiscarding) { Logger.Info("discarded (interrupted turn): " + Truncate(text)); ResetStream(); break; }
                            FinishStreamedBlock(text);
                            if (!string.IsNullOrWhiteSpace(text)) AssistantText?.Invoke(text);
                            break;
                        case "tool_use":
                            var name = Str(block, "name");
                            lock (_toolNames) _toolNames[Str(block, "id")] = name;
                            Logger.Info($"tool_use {name} {Truncate(block.GetProperty("input").GetRawText())}");
                            if (!IsDiscarding) ToolUse?.Invoke(name);
                            break;
                    }
                }
                break;

            case "stream_event":
                if (IsDiscarding) break;
                if (root.TryGetProperty("parent_tool_use_id", out var streamParent) && streamParent.ValueKind == JsonValueKind.String) break;
                HandleStreamEvent(root.GetProperty("event"));
                break;

            case "user":
                // Tool results: log errors only (results can be huge and contain private data).
                if (root.GetProperty("message").TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    foreach (var block in content.EnumerateArray())
                    {
                        if (Str(block, "type") != "tool_result") continue;
                        bool hasContent = block.TryGetProperty("content", out var resultContent);
                        string resultText = hasContent ? ResultText(resultContent) : "";
                        bool isToolError = block.TryGetProperty("is_error", out var isErr) && isErr.ValueKind == JsonValueKind.True;
                        if (isToolError)
                        {
                            var rawError = hasContent ? resultContent.GetRawText() : "";
                            Logger.Warn("tool_result error: " + Truncate(rawError));
                            if (IsMcpConnectionError(resultText.Length > 0 ? resultText : rawError))
                            {
                                _consecutiveMcpErrors++;
                                if (_consecutiveMcpErrors >= 3)
                                {
                                    Logger.Warn($"MCP appears unhealthy ({_consecutiveMcpErrors} consecutive connection errors)");
                                    _consecutiveMcpErrors = 0;
                                    McpUnhealthy?.Invoke();
                                }
                            }
                            else
                            {
                                _consecutiveMcpErrors = 0;
                            }
                        }
                        else
                        {
                            _consecutiveMcpErrors = 0;
                        }
                        string? toolName;
                        lock (_toolNames) _toolNames.Remove(Str(block, "tool_use_id"), out toolName);
                        if (toolName != null && hasContent)
                            ToolResult?.Invoke(toolName, resultText);
                    }
                break;

            case "result":
                if (Interlocked.Decrement(ref _pendingTurns) < 0) Interlocked.Exchange(ref _pendingTurns, 0);
                bool interrupted = DecrementDiscardIfPositive();
                ResetStream();
                LastActivityAt = DateTime.Now;
                bool hasUsage = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object;
                if (hasUsage)
                {
                    long totalInput = Long(u, "input_tokens") + Long(u, "cache_creation_input_tokens") + Long(u, "cache_read_input_tokens");
                    if (totalInput > 0) LastInputTokens = totalInput;
                    int calls = root.TryGetProperty("num_turns", out var nt) && nt.ValueKind == JsonValueKind.Number ? Math.Max(1, nt.GetInt32()) : 1;
                    if (totalInput > 0) LastContextTokens = totalInput / calls;
                }
                int? status = root.TryGetProperty("api_error_status", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : null;
                var result = new TurnResult(
                    root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True,
                    Str(root, "subtype"),
                    Str(root, "result"),
                    status,
                    interrupted,
                    _turnErrorKind);
                _turnErrorKind = "";
                Logger.Info($"result {result.Subtype} is_error={result.IsError} interrupted={interrupted} " +
                            $"turns={(root.TryGetProperty("num_turns", out var n) ? n.ToString() : "?")} " +
                            $"duration_ms={(root.TryGetProperty("duration_ms", out var d) ? d.ToString() : "?")} " +
                            $"usage={(hasUsage ? Truncate(UsageSummary(u)) : "?")}" +
                            (result.IsError ? " text=" + Truncate(result.Text) : ""));
                TurnFinished?.Invoke(result);
                break;

            case "control_request":
                var request = root.GetProperty("request");
                if (Str(request, "subtype") != "can_use_tool")
                {
                    Logger.Warn("Unhandled control_request: " + Truncate(line));
                    break;
                }
                var input = JsonNode.Parse(request.GetProperty("input").GetRawText()) as JsonObject ?? new JsonObject();
                var permission = new PermissionRequest(this, Str(root, "request_id"), Str(request, "tool_name"), input);
                if (IsDiscarding) { permission.Deny("Задачата беше прекината."); break; }
                Logger.Info($"can_use_tool {permission.ToolName} {Truncate(input.ToJsonString())}");
                if (PermissionRequested == null) permission.Deny("No permission handler.");
                else PermissionRequested.Invoke(permission);
                break;

            case "control_cancel_request":
                Logger.Info("control_cancel_request " + Truncate(line));
                PermissionCancelled?.Invoke(Str(root, "request_id"));
                break;

            case "control_response":
                var controlResponse = root.GetProperty("response");
                if (Str(controlResponse, "request_id").StartsWith("mcp-status-", StringComparison.Ordinal))
                {
                    if (controlResponse.TryGetProperty("response", out var statusBody)) HandleMcpStatus(statusBody);
                    break;
                }
                Logger.Info("control_response " + Truncate(line));
                break;

            case "rate_limit_event":
                var info = root.GetProperty("rate_limit_info");
                var limitStatus = Str(info, "status");
                DateTimeOffset? resetsAt = info.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.Number
                    ? DateTimeOffset.FromUnixTimeSeconds(r.GetInt64()) : null;
                if (limitStatus != "allowed") Logger.Warn("rate limit: " + Truncate(info.GetRawText()));
                RateLimitChanged?.Invoke(new RateLimit(limitStatus, resetsAt, Str(info, "rateLimitType")));
                break;
        }
    }

    // ---------------------------------------------------------------- early speech (partial messages)

    void HandleStreamEvent(JsonElement ev)
    {
        string? toSpeak = null;
        switch (Str(ev, "type"))
        {
            case "content_block_start":
                bool isText = ev.TryGetProperty("content_block", out var cb) && Str(cb, "type") == "text";
                lock (_streamLock)
                {
                    _stream.Clear();
                    _streamSpoken = 0;
                    _streamActive = isText;
                }
                break;
            case "content_block_delta":
                if (!ev.TryGetProperty("delta", out var delta) || Str(delta, "type") != "text_delta") break;
                var deltaText = Str(delta, "text");
                lock (_streamLock)
                {
                    if (!_streamActive) break;
                    _stream.Append(deltaText);
                    var text = _stream.ToString();
                    int end = Sentences.LastCompleteEnd(text, _streamSpoken);
                    if (end > _streamSpoken)
                    {
                        var chunk = text[_streamSpoken..end];
                        _streamSpoken = end;
                        if (!string.IsNullOrWhiteSpace(chunk)) toSpeak = chunk.Trim();
                    }
                }
                break;
        }
        if (toSpeak != null && !IsDiscarding) SpeakableText?.Invoke(toSpeak);
    }

    /// <summary>The complete block arrived (it comes before content_block_stop): speak what was not spoken yet.</summary>
    void FinishStreamedBlock(string fullText)
    {
        string rest;
        lock (_streamLock)
        {
            if (_streamActive && _streamSpoken > 0)
            {
                var spoken = _stream.ToString(0, Math.Min(_streamSpoken, _stream.Length));
                rest = fullText.StartsWith(spoken, StringComparison.Ordinal) ? fullText[spoken.Length..]
                     : fullText.Length > spoken.Length ? fullText[spoken.Length..] : "";
            }
            else
            {
                rest = fullText;
            }
            _stream.Clear();
            _streamSpoken = 0;
            _streamActive = false;
        }
        if (!string.IsNullOrWhiteSpace(rest) && !IsDiscarding) SpeakableText?.Invoke(rest.Trim());
    }

    void ResetStream()
    {
        lock (_streamLock)
        {
            _stream.Clear();
            _streamSpoken = 0;
            _streamActive = false;
        }
    }

    static bool IsMcpConnectionError(string text) =>
        text.Contains("Not connected", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("MCP", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("closed", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("EPIPE", StringComparison.OrdinalIgnoreCase);

    /// <summary>Remembers which claude.ai connectors loaded (for --check), without spending tokens on a probe.</summary>
    static bool HasConnectedGmail(JsonElement mcpServers) =>
        mcpServers.EnumerateArray().Any(s => Str(s, "source") == "claudeai"
            && Str(s, "name").Contains("Gmail", StringComparison.OrdinalIgnoreCase) && Str(s, "status") == "connected");

    static void SaveConnectorStatus(JsonElement mcpServers)
    {
        try
        {
            var connectors = new JsonArray();
            foreach (var server in mcpServers.EnumerateArray())
                if (Str(server, "source") == "claudeai")
                    connectors.Add(new JsonObject { ["name"] = Str(server, "name"), ["status"] = Str(server, "status") });
            var json = new JsonObject { ["seenAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), ["connectors"] = connectors };
            File.WriteAllText(AppPaths.ConnectorStatusFile, json.ToJsonString(), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Logger.Error("Could not save connector status", ex);
        }
    }

    static string ResultText(JsonElement content) => content.ValueKind switch
    {
        JsonValueKind.String => content.GetString() ?? "",
        JsonValueKind.Array => string.Join("\n", content.EnumerateArray().Where(b => Str(b, "type") == "text").Select(b => Str(b, "text"))),
        _ => "",
    };

    static string UsageSummary(JsonElement usage) =>
        $"in={Num(usage, "input_tokens")} cache_write={Num(usage, "cache_creation_input_tokens")} " +
        $"cache_read={Num(usage, "cache_read_input_tokens")} out={Num(usage, "output_tokens")}";

    static string Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ToString() : "?";

    static long Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static string Truncate(string s) => s.Length > 500 ? s[..500] + "…" : s;

    public void Dispose() => Stop();
}
