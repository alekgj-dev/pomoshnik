using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pomoshnik;

/// <summary>
/// The conversation logic shared by the tray app and --text mode: sends utterances to Claude (with a context
/// line), speaks every text block, plays earcons, handles stop words, interruption, «нов разговор», repeat,
/// errors and rate limits, and asks the user to confirm risky actions (the app is the gatekeeper, see
/// PermissionGate).
/// </summary>
sealed class Assistant : IDisposable
{
    // Spoken lines from ARCHITECTURE.md (verbatim).
    public const string ReadyLine = "Помошникот е подготвен. Држете го десниот Контрол и зборувајте.";
    public const string NotHeardLine = "Не ве слушнав. Обидете се повторно.";
    public const string StoppedLine = "Запрено.";
    public const string NewConversationLine = "Започнав нов разговор.";
    public const string StillWorkingLine = "Сè уште работам.";
    public const string ConfirmQuestionLine = "Да го направам? Држете Контрол и кажете да или не.";
    public static string AuthLine => "Claude бара повторна најава. " + Helper.ContactLine();

    // Additional spoken lines (not in ARCHITECTURE.md).
    public const string ErrorLine = "Се појави грешка. Обидете се повторно.";
    public static string CannotStartLine => "Не можам да го вклучам Claude. " + Helper.ContactLine();
    public static string GmailMissingLine =>
        "Gmail не е поврзан со Claude, па мејловите ќе ги читам преку прелистувачот, што е побавно. " + Helper.ContactLine();
    public const string CrashedLine = "Помошникот запре неочекувано. Го вклучувам повторно.";
    public const string NothingToRepeatLine = "Сè уште немам ништо кажано.";
    public const string NoAnswerLine = "Немаше одговор, па не го направив тоа.";
    public const string NothingRunningLine = "Ништо не работам моментално.";
    public const string WaitingForAnswerLine = "Чекам ваш одговор.";
    /// <summary>In the context line while acknowledgeTasks is on (system-prompt.md "What the app adds").</summary>
    public const string AcknowledgeMarker = "Потврди ја задачата.";

    /// <summary>Reason passed to Claude when the user does not confirm.</summary>
    public const string UserDeclinedReason = "Корисникот одби.";

    static readonly TimeSpan PulseAfter = TimeSpan.FromSeconds(5);

    static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(60);
    static readonly CultureInfo Macedonian = CultureInfo.GetCultureInfo("mk-MK");

    sealed record PendingConfirmation(ClaudeSession.PermissionRequest Request, string Summary, DateTime Deadline);

    /// <summary>When he released the key and when the transcript came back (null in --text mode). WasSpeaking: the
    /// assistant was speaking (or had lines waiting) when he pressed the key.</summary>
    public sealed record UtteranceTiming(DateTime KeyReleasedAt, DateTime TranscriptAt, string Stt, bool WasSpeaking = false);

    /// <summary>One utterance's timeline, written as one TIMING line when its turn ends (see ARCHITECTURE.md).</summary>
    sealed class TurnMetrics
    {
        public DateTime Release, Transcript;
        public DateTime? Sent, FirstSpeech, FirstBlock, Narration;
        public int Tools;
        public string Stt = "text";

        public string Line(DateTime end, string outcome)
        {
            string Ms(DateTime? t) => t == null ? "-" : ((long)(t.Value - Release).TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
            return $"TIMING stt={Stt} transcript={Ms(Transcript)} sent={Ms(Sent)} first_speech={Ms(FirstSpeech)} " +
                   $"first_block={Ms(FirstBlock)} narration={Ms(Narration)} end={Ms(end)} tools={Tools} outcome={outcome}";
        }
    }

    readonly Settings _settings;
    readonly Speech _speech;
    readonly BrowserHost _browser;
    readonly YouTubePlayer _youtube;
    readonly List<string> _recap = new();     // the last few exchanges, carried into a new Claude session after a silent restart
    bool _recapPending;                       // the next turn starts a new session: send _recap with it
    readonly List<string> _fastNotes = new(); // «[Претходно: …]» lines for the next Claude turn (fast commands)
    readonly ClaudeSession _session;
    readonly PermissionGate _gate;
    readonly McpHttpServer _mcp;
    readonly System.Threading.Timer _timer;
    readonly object _lock = new();
    readonly List<string> _turnText = new();
    readonly List<DateTime> _crashes = new();
    string _lastAnswer = "";
    PendingConfirmation? _pending;
    ClaudeSession.RateLimit? _rateLimit;
    DateTimeOffset? _warnedForReset;
    bool _limitWarningDue;
    bool _browserErrorSaid;
    DateTime _turnStartedAt = DateTime.Now;
    DateTime _lastSoundAt = DateTime.Now;
    TurnMetrics? _metrics;
    bool _quietRestOfTurn;          // the reader started in this turn and is speaking: drop Claude's last words
    bool _handoffThisTurn;          // focus_browser_tab moved the foreground on purpose
    IntPtr _foregroundAtTurnStart;  // where his focus was (background mode gives it back if our Chrome took it)
    bool _spokeThisTurn;            // Claude's text or a confirmation was spoken in this turn
    bool _narrated;                 // the app already said its one narration phrase in this turn
    bool _mcpRestartDue;            // 3 consecutive MCP connection errors -> silently restart when idle
    bool _silentRestarting;         // a silent idle/MCP restart is already in progress
    long _sendGeneration;           // incremented on each SendToClaude / Interrupt / StartNewConversation
    (DateTime At, Task<string> Task)? _prefetchedContext;
    string? _restartAfterTurn;      // a voice change of model / effort / googleConnectors: restart Claude after this turn
    readonly ProgressTracker _progress = new(); // live progress of the running turn (Progress.cs; guarded by _lock)
    bool _tookOver;                 // he pressed a key during this turn (NVDA bridge): no automatic progress lines

    /// <summary>Raised after every finished turn (also failed ones), unless a newer turn is already running.</summary>
    public event Action? TurnEnded;
    /// <summary>The app has asked the user to confirm a risky action (used by the --text test hook).</summary>
    public event Action? ConfirmationRequested;
    /// <summary>The assistant ended with a question or asked for confirmation (for optional hands-free auto-listen).</summary>
    public event Action? AutoListenPrompted;
    /// <summary>A TIMING line was logged (--text prints it).</summary>
    public event Action<string>? TimingLogged;

    /// <summary>The app's Facebook reader (TrayApp maps the keys to it while it is active).</summary>
    public FacebookReader Reader { get; }
    /// <summary>Universal tap-to-read queue for documents, long emails, web articles, and clipboard.</summary>
    public ReadingQueue Reading { get; }
    /// <summary>Safe voice control for Pomoshnik/NVDA settings, profile fields, and contacts.</summary>
    public SettingsController SettingsController { get; }

    public Assistant(Settings settings, Speech speech, BrowserHost browser)
    {
        _settings = settings;
        _speech = speech;
        _browser = browser;
        _youtube = new YouTubePlayer(browser);
        _youtube.StartAdGuard(_speech.Say); // no YouTube ad is heard: see YouTubePlayer / youtube.js guard()
        Reader = new FacebookReader(speech, browser);
        Reader.ActiveChanged += active =>
        {
            if (active && _session?.IsBusy == true) lock (_lock) _quietRestOfTurn = true;
        };
        Reading = new ReadingQueue(speech);
        Reading.ActiveChanged += active =>
        {
            if (active && _session?.IsBusy == true) lock (_lock) _quietRestOfTurn = true;
        };
        SettingsController = new SettingsController(settings, speech, FormatRateLimitStatus);
        // model / effort / googleConnectors are command-line options of the Claude process: restart it once this turn
        // (which confirmed the change) is over, so the next request uses the new value. Chrome and tabs stay.
        SettingsController.RestartNeeded += field => { lock (_lock) _restartAfterTurn = field; };
        _gate = new PermissionGate(browser, Reader);

        // The in-app MCP server (tools that need BrowserHost, the readers, settings and his files), on 127.0.0.1.
        _mcp = new McpHttpServer(AppTools.Create(browser, Reader, _youtube, Reading, SettingsController,
            onHandoff: () => { lock (_lock) _handoffThisTurn = true; }));
        _mcp.Start();
        McpConfig.Register(McpHttpServer.ServerName, _mcp.ClientConfig());

        _session = new ClaudeSession(settings, browser);
        _session.AssistantText += OnAssistantText;
        _session.SpeakableText += OnSpeakableText;
        _session.ToolUse += _ => OnToolUse();
        _session.ToolResult += OnToolResult;
        _session.PermissionRequested += request => Task.Run(() => OnPermissionRequested(request));
        _session.PermissionCancelled += OnPermissionCancelled;
        _session.RateLimitChanged += OnRateLimit;
        _session.TurnFinished += OnTurnFinished;
        _session.Crashed += OnCrashed;
        _session.GmailConnectorMissing += OnGmailConnectorMissing;
        _session.McpUnhealthy += () => { lock (_lock) _mcpRestartDue = true; };
        _speech.UserTookOver += () => { lock (_lock) if (_progress.Active) _tookOver = true; };
        _timer = new System.Threading.Timer(_ => OnTimer(), null, 1000, 1000);
        // Build the fast command tables and read the Start Menu now, so his first command does not pay for it (~150 ms).
        if (settings.FastCommands)
            Task.Run(() =>
            {
                try { FastCommands.Parse("колку е часот"); FastCommands.StartMenuShortcuts(); }
                catch (Exception ex) { Logger.Error("Fast command warm-up failed", ex); }
            });
    }

    public bool IsBusy => _session.IsBusy;

    int _fastRunning;               // fast commands (and the idle «доста» check) running off the UI thread

    /// <summary>A Claude turn or a fast command is running (Speech keeps NVDA's own speech back meanwhile).</summary>
    public bool IsWorking => _session.IsBusy || Volatile.Read(ref _fastRunning) > 0;

    /// <summary>The turn is over: Speech ends busy once the reply is spoken; then the TurnEnded event.</summary>
    void RaiseTurnEnded()
    {
        _speech.EndTurn();
        TurnEnded?.Invoke();
    }

    /// <summary>Waits until the Claude process has its MCP servers connected (pre-warm; --text uses it).</summary>
    public bool WaitUntilReady(TimeSpan timeout) => _session.WaitUntilMcpReady(timeout);
    public bool IsAwaitingConfirmation { get { lock (_lock) return _pending != null; } }

    /// <summary>Starts the Claude process early so the MCP servers are warm. Returns false (and says so) on failure.</summary>
    public bool Start()
    {
        try
        {
            _session.Start();
            return true;
        }
        catch (Exception ex)
        {
            Logger.Error("Could not start claude", ex);
            _speech.Say(CannotStartLine);
            return false;
        }
    }

    /// <summary>
    /// Handles one recognised utterance (or --text command). A pending confirmation takes the utterance first.
    /// While a turn runs, a stop word interrupts it; anything else interrupts it and is sent as the new request.
    /// </summary>
    public void HandleUtterance(string text, UtteranceTiming? timing = null)
    {
        Logger.Transcript("USER", text);
        AddRecap("Корисникот: " + text);
        // NVDA bridge: from here until the reply has been spoken, NVDA's own speech (new windows, focus changes the
        // agent causes) is held back so it cannot talk over the reply. Ends in Speech (EndTurn, his key, safety rules).
        _speech.BeginTurn();
        if (TryAnswerConfirmation(text)) return;

        if (Utterances.IsNewConversation(text))
        {
            StartNewConversation();
            return;
        }

        // Reader / reading mode: «излези» / «доста со Фејсбук» / «доста со читањето» (or a stop word while nothing runs) leaves it in the app.
        if ((Reader.IsActive || Reading.IsActive) && !_session.IsBusy && (Utterances.IsReaderExit(text) || Utterances.IsStop(text)))
        {
            _speech.Release(speakHeld: false);
            _speech.Cancel();
            if (Reader.IsActive) Reader.Stop(announce: true);
            if (Reading.IsActive) Reading.Stop(announce: true);
            RaiseTurnEnded();
            return;
        }

        // Fast commands (FastCommands.cs): whole utterances the app handles itself, without Claude.
        FastCommands.Command? fast = null;
        if (_settings.FastCommands)
        {
            try { fast = FastCommands.Parse(text); }
            catch (Exception ex) { Logger.Error("Fast command parse failed", ex); }
        }
        if (fast?.Ambiguous == true)
        {
            // «Нормално.» right after the assistant asked something is an answer, not the progressDetail command.
            string lastLine;
            lock (_lock) lastLine = _turnText.LastOrDefault() ?? _lastAnswer;
            if (lastLine.TrimEnd().EndsWith('?')) fast = null;
        }
        if (fast?.Intent == FastCommands.Intent.Silence)
        {
            Silence(text, timing);
            return;
        }

        // «Докаде си?» / «што правиш» as the whole utterance: the app answers from what it has seen, nothing is interrupted.
        var status = FastCommands.ParseStatusQuestion(text);
        if (_session.IsBusy && status != FastCommands.StatusQuestion.None)
        {
            AnswerStatus();
            return;
        }
        if (!IsWorking && status == FastCommands.StatusQuestion.AlsoIdle && _settings.FastCommands && !Reader.IsActive && !Reading.IsActive)
        {
            var metrics = FastMetrics(timing);
            _speech.Release(speakHeld: true);
            Logger.Transcript("STATUS", NothingRunningLine);
            _speech.Say(NothingRunningLine);
            metrics.FirstSpeech = DateTime.Now;
            LogFast(metrics, "status_idle");
            RaiseTurnEnded();
            return;
        }

        string note = "";
        if (_session.IsBusy)
        {
            if (Utterances.IsStop(text))
            {
                Interrupt(sayStopped: true);
                return;
            }
            if (FastCommands.IsProgressAction(fast))
            {
                // «помалку детали» during a task changes how much is said about THIS task too: do not interrupt it.
                _speech.Release(speakHeld: true);
                RunFast(fast!, text, timing, "");
                return;
            }
            string lastSaid;
            lock (_lock) lastSaid = _turnText.LastOrDefault() ?? "";
            Interrupt(sayStopped: false);
            note = lastSaid.Length > 0
                ? $"[Претходната задача е прекината. Последно кажа: „{Shorten(lastSaid, 150)}“]\n"
                : "[Претходната задача е прекината пред да кажеш нешто.]\n";
        }
        else
        {
            _speech.Release(speakHeld: true);
        }

        if (fast != null) RunFast(fast, text, timing, note);
        else SendToClaude(text, timing, note);
    }

    /// <summary>Starts fetching open Chrome tab context on the ThreadPool (called on push-to-talk KeyDown).</summary>
    public void PrefetchContext()
    {
        lock (_lock)
        {
            if (_prefetchedContext is { } existing && DateTime.Now - existing.At < TimeSpan.FromSeconds(4) && !existing.Task.IsFaulted)
                return;
            _prefetchedContext = (DateTime.Now, Task.Run(FetchContextParts));
        }
    }

    /// <summary>Sends the utterance to Claude as a new turn (context line, notes from fast commands, then his words).</summary>
    void SendToClaude(string text, UtteranceTiming? timing, string note)
    {
        var now = DateTime.Now;
        long gen;
        lock (_lock)
        {
            gen = ++_sendGeneration;
            _turnText.Clear();
            _turnStartedAt = _lastSoundAt = now;
            _browserErrorSaid = false;
            _quietRestOfTurn = false;
            _handoffThisTurn = false;
            _spokeThisTurn = false;
            _narrated = false;
            _tookOver = false;
            _progress.Start(now);
            _foregroundAtTurnStart = WindowFocus.Foreground();
            _metrics = new TurnMetrics
            {
                Release = timing?.KeyReleasedAt ?? now,
                Transcript = timing?.TranscriptAt ?? now,
                Stt = timing?.Stt ?? "text",
            };
        }
        _gate.NewTurn();
        _speech.MarkActivity();

        if (!_session.IsMcpReady)
        {
            bool narrateConnect = false;
            lock (_lock)
            {
                if (!_spokeThisTurn && !_narrated)
                {
                    _spokeThisTurn = true;
                    _narrated = true;
                    narrateConnect = true;
                    var t = DateTime.Now;
                    if (_metrics != null) { _metrics.Narration = t; _metrics.FirstSpeech ??= t; }
                }
            }
            if (narrateConnect)
            {
                Logger.Transcript("NARRATION", "Се поврзувам, уште момент. (mcp_connecting)");
                _speech.Say("Се поврзувам, уште момент.");
            }
        }

        RunCounted(async () =>
        {
            try
            {
                var context = await BuildContextLineAsync().ConfigureAwait(false);
                if (Reader.CurrentPostContext() is { } postContext) context += "\n" + postContext;
                if (Reading.CurrentChunkContext() is { } chunkContext) context += "\n" + chunkContext;
                lock (_lock)
                {
                    if (gen != _sendGeneration) return false;
                    // What the app did by itself since the last Claude turn, so follow-ups («затвори го») work.
                    if (_recapPending && _recap.Count > 1)
                        context += "\n[Разговорот продолжува во нова сесија. Претходно (скратено): " +
                                   string.Join(" / ", _recap.Take(_recap.Count - 1)) + "]";
                    _recapPending = false;
                    foreach (var fastNote in _fastNotes) context += "\n" + fastNote;
                    _fastNotes.Clear();
                }
                Logger.Info("context: " + context);
                _session.Send(context + "\n" + note + text);
                lock (_lock) if (_metrics != null && gen == _sendGeneration) _metrics.Sent = DateTime.Now;
                return false; // Claude turn is now active; OnTurnFinished calls RaiseTurnEnded().
            }
            catch (Exception ex)
            {
                Logger.Error("Could not send to claude", ex);
                Earcons.Error();
                _speech.Say(CannotStartLine);
                return true;
            }
        });
    }

    // ---------------------------------------------------------------- fast commands (no Claude)

    TurnMetrics FastMetrics(UtteranceTiming? timing)
    {
        var now = DateTime.Now;
        return new TurnMetrics
        {
            Release = timing?.KeyReleasedAt ?? now,
            Transcript = timing?.TranscriptAt ?? now,
            Stt = timing?.Stt ?? "text",
        };
    }

    void LogFast(TurnMetrics metrics, string intent)
    {
        var line = metrics.Line(DateTime.Now, "fast") + " intent=" + intent;
        Logger.Info(line);
        TimingLogged?.Invoke(line);
    }

    void AddFastNote(string text, string done)
    {
        lock (_lock)
        {
            _fastNotes.Add($"[Претходно: корисникот рече „{Shorten(text, 80)}“; апликацијата {done}.]");
            while (_fastNotes.Count > 3) _fastNotes.RemoveAt(0);
        }
    }

    /// <summary>
    /// Runs a fast command off the UI thread and speaks its one line. If it cannot be done (program not found, no
    /// YouTube tab, weather unavailable), the utterance goes to Claude instead, as if there were no fast commands.
    /// </summary>
    void RunFast(FastCommands.Command command, string text, UtteranceTiming? timing, string interruptedNote)
    {
        var metrics = FastMetrics(timing);
        _speech.MarkActivity();
        RunCounted(async () =>
        {
            FastCommands.Outcome? outcome = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                outcome = await FastCommands.ExecuteAsync(command, _browser, _youtube, _speech, SettingsController, Reading, Reader, cts.Token);
            }
            catch (Exception ex)
            {
                Logger.Error($"Fast command {command.Name} failed", ex);
            }
            if (outcome == null)
            {
                Logger.Info($"fast {FastCommands.Describe(command)}: not done, sending to Claude");
                SendToClaude(text, timing, interruptedNote);
                return false;
            }
            metrics.FirstSpeech = DateTime.Now;
            if (outcome.Spoken.Length > 0)
            {
                _speech.Say(outcome.Spoken);
                Logger.Transcript("ASSISTANT (fast)", outcome.Spoken);
                lock (_lock)
                {
                    _lastAnswer = outcome.Spoken;
                    if (interruptedNote.Length > 0) _fastNotes.Add(interruptedNote.TrimEnd());
                }
            }
            else if (interruptedNote.Length > 0)
            {
                lock (_lock) _fastNotes.Add(interruptedNote.TrimEnd());
            }
            AddFastNote(text, outcome.Done);
            LogFast(metrics, command.Name);
            return true;
        });
    }

    /// <summary>
    /// Runs app work off the UI thread, counted in IsWorking (so NVDA stays quiet until it has spoken).
    /// When <paramref name="work"/> returns true, <see cref="RaiseTurnEnded"/> runs AFTER decrementing
    /// <c>_fastRunning</c> so <see cref="Speech.WorkingProbe"/> sees it as idle.
    /// </summary>
    void RunCounted(Func<Task<bool>> work)
    {
        Interlocked.Increment(ref _fastRunning);
        Task.Run(async () =>
        {
            bool endTurn = true;
            try { endTurn = await work(); }
            catch (Exception ex) { Logger.Error("Background task failed", ex); }
            finally { Interlocked.Decrement(ref _fastRunning); }
            if (endTurn && !_session.IsBusy) RaiseTurnEnded();
        });
    }

    /// <summary>
    /// «доста», «тишина», «замолчи», «стоп» alone: stop speaking and interrupt a running turn. When nothing was
    /// running or being said, a bare stop word used to go to Claude to pause the music; the app now pauses a playing
    /// YouTube tab itself.
    /// </summary>
    void Silence(string text, UtteranceTiming? timing)
    {
        var metrics = FastMetrics(timing);
        if (_session.IsBusy)
        {
            Interrupt(sayStopped: true); // «Запрено.»
            metrics.FirstSpeech = DateTime.Now;
            LogFast(metrics, "silence");
            return;
        }
        bool wasSpeaking = (timing?.WasSpeaking ?? false) || _speech.IsProbablySpeaking;
        _speech.Release(speakHeld: false);
        _speech.Cancel();
        if (wasSpeaking)
        {
            LogFast(metrics, "silence");
            RaiseTurnEnded();
            return;
        }
        RunCounted(async () =>
        {
            bool paused = false;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                paused = await FastCommands.PauseIfPlayingAsync(_browser, _youtube, cts.Token);
            }
            catch (Exception ex)
            {
                Logger.Error("Pausing YouTube failed", ex);
            }
            if (paused)
            {
                metrics.FirstSpeech = DateTime.Now;
                _speech.Say("Паузирано.");
                AddFastNote(text, "ја паузира музиката на YouTube");
            }
            LogFast(metrics, paused ? "silence_pause" : "silence");
            return true;
        });
    }

    /// <summary>Stops the running turn (a pending confirmation counts as declined).</summary>
    public void Interrupt(bool sayStopped)
    {
        PendingConfirmation? pending;
        lock (_lock) { _sendGeneration++; pending = _pending; _pending = null; _progress.Stop(); }
        pending?.Request.Deny(UserDeclinedReason);

        if (_session.IsBusy)
        {
            LogTiming("interrupted");
            try { _session.Interrupt(); } catch (Exception ex) { Logger.Error("Interrupt failed", ex); }
        }
        _speech.Release(speakHeld: false);
        _speech.Cancel();
        if (sayStopped) _speech.Say(StoppedLine);
    }

    public void RepeatLastAnswer()
    {
        string last;
        lock (_lock) last = _lastAnswer;
        _speech.Say(last.Length > 0 ? last : NothingToRepeatLine);
    }

    /// <summary>Says the pending confirmation again (short tap while the app waits for yes or no).</summary>
    public void RepeatConfirmation()
    {
        PendingConfirmation? pending;
        lock (_lock) pending = _pending;
        if (pending == null) return;
        Earcons.Confirm();
        _speech.Say(pending.Summary);
        _speech.Say(ConfirmQuestionLine);
    }

    void StartNewConversation()
    {
        Logger.Info("New conversation requested");
        Reader.Stop(announce: false);
        Reading.Stop(announce: false);
        PendingConfirmation? pending;
        lock (_lock) { _sendGeneration++; _mcpRestartDue = false; pending = _pending; _pending = null; _fastNotes.Clear(); }
        pending?.Request.Deny(UserDeclinedReason);
        _speech.Release(speakHeld: false);
        _speech.Cancel();
        // Off the UI thread: stopping the old process can take a few seconds. Chrome and its tabs stay open.
        Task.Run(() =>
        {
            try
            {
                _session.Restart();
                _speech.Say(NewConversationLine);
            }
            catch (Exception ex)
            {
                Logger.Error("Restart failed", ex);
                _speech.Say(CannotStartLine);
            }
            RaiseTurnEnded();
        });
    }

    /// <summary>
    /// Fetches open Chrome tabs and playing audio state over CDP (without starting Chrome).
    /// </summary>
    string FetchContextParts() => FetchTabContext(_browser);

    /// <summary>«Отворени јазичиња: YouTube – … (се пушта звук), Gmail» from the app's Chrome over CDP (static for --test-context).</summary>
    public static string FetchTabContext(BrowserHost browser)
    {
        try
        {
            var tabs = browser.ListTabs();
            if (tabs.Count == 0) return "Нема отворени јазичиња.";

            var shown = tabs.Take(8).ToList();
            var playing = shown.Select(t => browser.IsPlayingAudioAsync(t)).ToArray();
            Task.WaitAll(playing, TimeSpan.FromSeconds(1.5));
            var names = shown.Select((t, i) =>
            {
                var name = t.Title.Length > 0 ? t.Title : Uri.TryCreate(t.Url, UriKind.Absolute, out var u) ? u.Host : t.Url;
                name = Shorten(name, 45);
                return playing[i].IsCompletedSuccessfully && playing[i].Result ? name + " (се пушта звук)" : name;
            }).ToList();
            if (tabs.Count > shown.Count) names.Add($"и уште {tabs.Count - shown.Count}");
            return $"Отворени јазичиња: {string.Join(", ", names)}";
        }
        catch (Exception ex)
        {
            Logger.Warn($"Fetching tab context failed: {ex.Message}");
            return "Нема отворени јазичиња.";
        }
    }

    /// <summary>
    /// «[Сега: петок, 19 декември 2026, 20:15. Отворени јазичиња: YouTube – … (се пушта звук), Gmail]»
    /// Reuses a fresh pre-fetched tab snapshot (&lt; 4 s old) when available.
    /// </summary>
    async Task<string> BuildContextLineAsync()
    {
        Task<string>? prefetched = null;
        lock (_lock)
        {
            if (_prefetchedContext is { } p && DateTime.Now - p.At < TimeSpan.FromSeconds(4) && !p.Task.IsFaulted)
                prefetched = p.Task;
            _prefetchedContext = null;
        }
        var tabsPart = prefetched != null ? await prefetched.ConfigureAwait(false) : FetchContextParts();
        var now = DateTime.Now.ToString("dddd, d MMMM yyyy, HH:mm", Macedonian);
        // acknowledgeTasks: system-prompt.md tells Claude to start a longer task with one sentence of what it will do.
        var ack = _settings.AcknowledgeTasks ? (tabsPart.EndsWith('.') ? " " : ". ") + AcknowledgeMarker : "";
        return $"[Сега: {now}. {tabsPart}{ack}]";
    }

    // ---------------------------------------------------------------- confirmation of risky actions

    void OnPermissionRequested(ClaudeSession.PermissionRequest request)
    {
        try
        {
            // A tool the table always allows: narrate before anything slow (a Chrome restart) happens.
            bool narrated = false;
            if (ToolRules.Find(request.ToolName)?.Kind == ToolRules.Kind.Allow) narrated = Narrate(request);
            if (request.ToolName.StartsWith("mcp__browser__", StringComparison.Ordinal))
            {
                try
                {
                    _browser.EnsureRunning(); // Chrome was closed: start it again on the same port
                }
                catch (BrowserHost.BrowserException ex)
                {
                    Logger.Error("Browser unavailable", ex);
                    bool say;
                    lock (_lock) { say = !_browserErrorSaid; _browserErrorSaid = true; }
                    if (say) _speech.Say(ex.SpokenMessage);
                    request.Deny("Прелистувачот не може да се отвори. Корисникот е известен; не обидувај се повторно со прелистувачот во оваа задача.");
                    return;
                }
            }

            var decision = _gate.Decide(request.ToolName, request.Input);
            switch (decision.Verdict)
            {
                case PermissionGate.Verdict.Allow:
                    narrated |= Narrate(request); // never for Ask (the confirmation speaks) or Deny
                    BeforeDesktopApp(request);
                    request.Allow();
                    ProgressStep(request, narrated);
                    break;
                case PermissionGate.Verdict.Deny:
                    request.Deny(decision.Reason);
                    break;
                default:
                    AskUser(request, decision.Summary);
                    break;
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"Permission check for {request.ToolName} failed", ex);
            request.Deny("Проверката на дозволата не успеа.");
        }
    }

    void AskUser(ClaudeSession.PermissionRequest request, string summary)
    {
        lock (_lock)
        {
            if (_pending != null)
            {
                request.Deny("Се чека одговор за друго дејство. Направи го ова по тој одговор, ако сè уште треба.");
                return;
            }
            _pending = new PendingConfirmation(request, summary, DateTime.Now + ConfirmTimeout);
            _spokeThisTurn = true;
        }
        Logger.Transcript("CONFIRM", summary);
        Earcons.Confirm();
        _speech.Say(summary);
        _speech.Say(ConfirmQuestionLine);
        AutoListenPrompted?.Invoke();
        ConfirmationRequested?.Invoke();
    }

    void AddRecap(string line) { lock (_lock) AddRecapLocked(line); }

    void AddRecapLocked(string line)
    {
        _recap.Add(Shorten(line, 400));
        while (_recap.Count > 8) _recap.RemoveAt(0);
    }

    public const string ConfirmUnclearLine = "Не ве разбрав добро. Кажете да или не.";

    /// <summary>The next utterance after a confirmation question goes to the app, not to Claude.</summary>
    bool TryAnswerConfirmation(string text)
    {
        PendingConfirmation? pending;
        lock (_lock) { pending = _pending; _pending = null; }
        if (pending == null) return false;
        _speech.Release(speakHeld: true);

        if (Utterances.IsYes(text))
        {
            Logger.Info("Confirmed by user");
            pending.Request.Allow();
            ProgressStep(pending.Request, narrated: true); // counted for «докаде си»; the confirmation already said it
            return true;
        }
        if (FastCommands.ParseStatusQuestion(text) != FastCommands.StatusQuestion.None)
        {
            // «Докаде си?» while the app waits for yes or no: it is waiting for him. Ask again; nothing is declined.
            lock (_lock) _pending = pending with { Deadline = DateTime.Now + ConfirmTimeout };
            Logger.Transcript("STATUS", WaitingForAnswerLine + " " + pending.Summary);
            Earcons.Confirm();
            _speech.Say(WaitingForAnswerLine + " " + pending.Summary);
            _speech.Say(ConfirmQuestionLine);
            AutoListenPrompted?.Invoke();
            return true;
        }
        if (Utterances.IsStop(text))
        {
            pending.Request.Deny(UserDeclinedReason);
            Interrupt(sayStopped: true);
            return true;
        }
        if (Utterances.IsNewConversation(text))
        {
            pending.Request.Deny(UserDeclinedReason);
            return false; // handled as «нов разговор» by the caller
        }
        var words = Utterances.Normalize(text);
        // A garbled one- or two-letter answer («А», «Д»: a short «да» clipped by speech recognition) is not a "no":
        // ask again instead of cancelling what he wanted.
        if (words.Replace(" ", "").Length <= 2 && words is not ("не" or "no" or "ne"))
        {
            Logger.Info($"Unclear confirmation answer «{text}»: asking again");
            lock (_lock) _pending = pending with { Deadline = DateTime.Now.AddSeconds(60) };
            Earcons.Confirm();
            _speech.Say(ConfirmUnclearLine);
            AutoListenPrompted?.Invoke();
            return true;
        }
        // A plain "no", or something else (maybe a correction): pass his words on so Claude can relay or adjust.
        pending.Request.Deny(words is "не" or "не не" or "немој" or "нема" ? UserDeclinedReason : $"{UserDeclinedReason} Тој рече: „{text}“");
        return true;
    }

    /// <summary>
    /// App-side narration (ToolRules.Narrations): the first allowed tool call of a turn with a phrase, while nothing
    /// has been spoken in the turn, gets one short Macedonian phrase at once. Interrupted turns never get here
    /// (ClaudeSession denies their permission requests while it discards until the result), and a phrase still
    /// queued when he interrupts is cancelled with the rest of the speech.
    /// </summary>
    /// <summary>
    /// The agent opening or switching to a program (desktop App tool) moves the foreground on purpose: never give it
    /// back at the end of the turn (that pushed the browser he asked for behind again), and for a launch, put the new
    /// window in front once it appears (Windows tends to open it behind, because the request comes from the background).
    /// </summary>
    void BeforeDesktopApp(ClaudeSession.PermissionRequest request)
    {
        if (request.ToolName != "mcp__desktop__App") return;
        var mode = request.Input["mode"] is JsonValue mv && mv.TryGetValue(out string? m) && !string.IsNullOrWhiteSpace(m)
            ? m
            : "launch";
        if (mode is not ("launch" or "launch_executable" or "switch")) return;
        lock (_lock) _handoffThisTurn = true;
        if (mode != "switch")
        {
            var rawHint = request.Input["executable"] is JsonValue ev && ev.TryGetValue(out string? exe) && !string.IsNullOrWhiteSpace(exe)
                ? exe
                : request.Input["name"] is JsonValue nv && nv.TryGetValue(out string? name) && !string.IsNullOrWhiteSpace(name)
                    ? name
                    : null;
            string? processHint = null;
            if (rawHint != null)
            {
                try { processHint = Path.GetFileNameWithoutExtension(rawHint.Trim()); }
                catch (ArgumentException) { processHint = rawHint.Trim(); }
                if (string.IsNullOrWhiteSpace(processHint)) processHint = null;
            }
            var before = WindowFocus.TopWindows();
            WindowFocus.AllowNextForeground();
            WindowFocus.FrontNewWindowSoon(before, $"agent App {mode}", processHint);
        }
    }

    /// <summary>Says the turn's one narration phrase if this call gets it; true if it was said now.</summary>
    bool Narrate(ClaudeSession.PermissionRequest request)
    {
        string? phrase;
        lock (_lock)
        {
            if (_narrated || _spokeThisTurn || _quietRestOfTurn || _pending != null || _metrics == null || !_session.IsBusy) return false;
            phrase = ToolRules.NarrationFor(request.ToolName, request.Input);
            if (phrase == null) return false;
            _narrated = true;
            var now = DateTime.Now;
            _metrics.Narration = now;
            _metrics.FirstSpeech ??= now;
        }
        Logger.Transcript("NARRATION", $"{phrase} ({request.ToolName})");
        _speech.Say(phrase);
        return true;
    }

    /// <summary>How much is said during this turn: the setting, or quiet once he took over with a key.</summary>
    ProgressDetail ProgressLevel() => _tookOver ? ProgressDetail.Quiet : _settings.ProgressDetail;

    /// <summary>
    /// An allowed tool call: the progress tracker records the step (for «докаде си») and, by progressDetail, may say
    /// it now. Never while he records, a confirmation waits, the reader reads, or anything is being said (then it waits
    /// for OnTimer). Interrupted turns never get here (their permission requests are denied while discarding).
    /// </summary>
    void ProgressStep(ClaudeSession.PermissionRequest request, bool narrated)
    {
        bool speechFree = !_speech.IsHeld && !_speech.IsProbablySpeaking;
        string? line;
        lock (_lock)
        {
            bool canSpeak = speechFree && _pending == null && !_quietRestOfTurn && _metrics != null && _session.IsBusy;
            line = _progress.OnStep(request.ToolName, request.Input, DateTime.Now, ProgressLevel(), canSpeak, narrated);
            if (line != null) _lastSoundAt = DateTime.Now;
        }
        if (line == null) return;
        Logger.Transcript("PROGRESS", $"{line} ({request.ToolName})");
        _speech.Say(line);
    }

    /// <summary>«Докаде си?» while a turn runs: answered from the tracker; the turn goes on.</summary>
    void AnswerStatus()
    {
        string answer;
        lock (_lock) answer = _progress.Active ? _progress.StatusAnswer(DateTime.Now) : NothingRunningLine;
        _speech.Release(speakHeld: true);
        Logger.Transcript("STATUS", answer);
        Logger.Info("status question answered; the turn continues");
        _speech.Say(answer);
    }

    void OnPermissionCancelled(string requestId)
    {
        lock (_lock)
            if (_pending?.Request.RequestId == requestId) _pending = null;
    }

    // ---------------------------------------------------------------- session events

    /// <summary>A finished text block: kept for «repeat» and the question earcon (it was already spoken in sentences).</summary>
    void OnAssistantText(string text)
    {
        bool quiet;
        lock (_lock)
        {
            quiet = _quietRestOfTurn;
            if (!quiet) _turnText.Add(text);
            if (_metrics != null && _metrics.FirstBlock == null) _metrics.FirstBlock = DateTime.Now;
        }
        Logger.Transcript(quiet ? "ASSISTANT (not spoken, reader is reading)" : "ASSISTANT", text);
    }

    /// <summary>Whole sentences as they stream in: spoken at once.</summary>
    void OnSpeakableText(string text)
    {
        lock (_lock)
        {
            if (_quietRestOfTurn) return;
            _spokeThisTurn = true;
            _progress.OnText(DateTime.Now);
            if (_metrics != null && _metrics.FirstSpeech == null) _metrics.FirstSpeech = DateTime.Now;
        }
        _speech.Say(text);
    }

    void OnToolUse()
    {
        lock (_lock)
        {
            _lastSoundAt = DateTime.Now;
            if (_metrics != null) _metrics.Tools++;
        }
        if (!_speech.IsHeld) Earcons.Tick();
    }

    void OnToolResult(string toolName, string text)
    {
        _gate.RememberToolResult(toolName, text);
        if (toolName.StartsWith("mcp__browser__", StringComparison.Ordinal)) KeepHisFocus();
    }

    /// <summary>
    /// Background mode: if the agent's Chrome took the foreground during this turn (Playwright opening a tab can
    /// do that), give it back to the window he was in, unless this turn handed a page over to him on purpose.
    /// </summary>
    void KeepHisFocus()
    {
        IntPtr previous;
        lock (_lock)
        {
            if (_handoffThisTurn) return;
            previous = _foregroundAtTurnStart;
        }
        try { WindowFocus.RestoreIfAgentChromeTook(previous, _browser.BrowserProcessId()); }
        catch (Exception ex) { Logger.Error("Restoring the foreground failed", ex); }
    }

    void LogTiming(string outcome)
    {
        string line;
        lock (_lock)
        {
            if (_metrics == null) return;
            line = _metrics.Line(DateTime.Now, outcome);
            _metrics = null;
        }
        Logger.Info(line);
        TimingLogged?.Invoke(line);
    }

    void OnRateLimit(ClaudeSession.RateLimit limit)
    {
        lock (_lock)
        {
            _rateLimit = limit;
            if (limit.Status == "allowed_warning" && limit.ResetsAt != _warnedForReset)
            {
                _warnedForReset = limit.ResetsAt;
                _limitWarningDue = true;
            }
        }
    }

    void OnTurnFinished(ClaudeSession.TurnResult result)
    {
        string lastText;
        bool warn;
        string? restart;
        lock (_lock) { restart = _restartAfterTurn; _restartAfterTurn = null; if (restart != null) _recapPending = true; }
        if (restart != null)
            Task.Run(() =>
            {
                try { Logger.Info($"Restarting Claude after the turn: {restart} changed by voice"); _session.Restart(); }
                catch (Exception ex) { Logger.Error("Restart after a settings change failed", ex); }
            });
        lock (_lock)
        {
            if (_turnText.Count > 0) _lastAnswer = string.Join(" ", _turnText);
            if (_turnText.Count > 0) AddRecapLocked("Ти: " + string.Join(" ", _turnText));
            lastText = _turnText.LastOrDefault() ?? "";
            _pending = null;
            warn = _limitWarningDue && !result.Interrupted;
            if (warn) _limitWarningDue = false;
        }

        if (result.Interrupted)
        {
            // We asked for it: «Запрено.» (if any) was already said, and a newer turn may be running.
            if (!_session.IsBusy) RaiseTurnEnded();
            return;
        }
        lock (_lock) _progress.Stop();
        LogTiming(result.IsError ? "error" : "ok");
        KeepHisFocus();
        bool readerJustStarted;
        lock (_lock) { readerJustStarted = _quietRestOfTurn; _quietRestOfTurn = false; }

        bool askedQuestion = !result.IsError && !readerJustStarted && lastText.TrimEnd().EndsWith('?');
        if (result.IsError)
        {
            Earcons.Error();
            _speech.Say(ErrorLineFor(result));
        }
        else if (!_speech.IsHeld && !readerJustStarted)
        {
            if (askedQuestion) Earcons.Question();
            else Earcons.Chime();
        }
        if (warn) _speech.Say($"Наскоро ќе се потроши лимитот на Claude. Се обновува {FormatReset(_rateLimit?.ResetsAt)}.");
        if (askedQuestion) AutoListenPrompted?.Invoke();
        RaiseTurnEnded();
    }

    string FormatRateLimitStatus()
    {
        ClaudeSession.RateLimit? limit;
        lock (_lock) limit = _rateLimit;
        if (limit == null) return "";
        return limit.Status switch
        {
            "allowed" => "Лимитот на Claude е во ред.",
            "allowed_warning" => limit.ResetsAt is { } reset
                ? $"Лимитот на Claude е при крај, се обновува {FormatReset(reset)}."
                : "Лимитот на Claude е при крај.",
            "rejected" => limit.ResetsAt is { } reset
                ? $"Лимитот на Claude е потрошен, се обновува {FormatReset(reset)}."
                : "Лимитот на Claude е потрошен.",
            _ => $"Статус на лимитот на Claude: {limit.Status}.",
        };
    }

    static readonly Regex AuthError = new(@"authenticat|/login|\blog ?in\b|oauth|token.*expired|invalid api key|unauthori[sz]ed",
        RegexOptions.IgnoreCase);

    string ErrorLineFor(ClaudeSession.TurnResult result)
    {
        ClaudeSession.RateLimit? limit;
        lock (_lock) limit = _rateLimit;
        if (result.ErrorKind == "rate_limit" || limit?.Status == "rejected" || result.ApiErrorStatus == 429)
            return limit?.ResetsAt is { } reset
                ? $"Потрошен е лимитот на Claude. Ќе може повторно {FormatReset(reset)}."
                : "Потрошен е лимитот на Claude. Обидете се подоцна.";
        if (result.ErrorKind == "authentication_failed" || result.ApiErrorStatus is 401 or 403 || AuthError.IsMatch(result.Text))
            return AuthLine;
        return ErrorLine;
    }

    /// <summary>«во 17:30», «утре во 9:00», «во сабота во 17:30».</summary>
    static string FormatReset(DateTimeOffset? resetsAt)
    {
        if (resetsAt == null) return "подоцна";
        var local = resetsAt.Value.LocalDateTime;
        var time = local.ToString("H:mm", Macedonian);
        var days = (local.Date - DateTime.Today).Days;
        return days switch
        {
            <= 0 => $"во {time}",
            1 => $"утре во {time}",
            < 7 => $"во {local.ToString("dddd", Macedonian)} во {time}",
            _ => $"на {local.ToString("d MMMM", Macedonian)} во {time}",
        };
    }

    static bool _gmailMissingSaid;

    /// <summary>Said once per app run: without the connector, Gmail goes through the slow website, and only a helper can fix it.</summary>
    void OnGmailConnectorMissing()
    {
        Logger.Warn("No connected Gmail connector on this Claude account (claude.ai > Settings > Connectors)");
        if (_gmailMissingSaid) return;
        _gmailMissingSaid = true;
        _speech.Say(GmailMissingLine);
    }

    void OnCrashed()
    {
        bool tooMany;
        lock (_lock)
        {
            _pending = null;
            _progress.Stop();
            _crashes.Add(DateTime.Now);
            _crashes.RemoveAll(t => DateTime.Now - t > TimeSpan.FromMinutes(2));
            tooMany = _crashes.Count > 3;
        }
        Earcons.Error();
        _speech.Say(CrashedLine);
        RaiseTurnEnded();
        // Restart right away unless it keeps crashing; otherwise the next utterance starts it again.
        if (!tooMany) Start();
    }

    /// <summary>
    /// Every second: confirmation timeout; while a turn runs and nothing is said, a waiting progress step or, after 20 s
    /// of silence, «Сè уште …» (ProgressTracker, by progressDetail), else a soft pulse after 5 s of silence.
    /// </summary>
    void OnTimer()
    {
        PendingConfirmation? expired = null;
        lock (_lock)
        {
            if (_pending != null && DateTime.Now > _pending.Deadline) { expired = _pending; _pending = null; }
        }
        if (expired != null)
        {
            expired.Request.Deny(UserDeclinedReason + " Немаше одговор.");
            _speech.Say(NoAnswerLine);
            return;
        }

        if (!_session.IsBusy)
        {
            if (!IsAwaitingConfirmation && !Reader.IsActive && !Reading.IsActive &&
                Volatile.Read(ref _fastRunning) == 0 && !_speech.IsProbablySpeaking)
            {
                string? restartReason = null;
                lock (_lock)
                {
                    if (!_silentRestarting)
                    {
                        if (_mcpRestartDue)
                        {
                            _mcpRestartDue = false;
                            _silentRestarting = true;
                            restartReason = "MCP unhealthy";
                        }
                        else if (_session.ShouldAutoReset(_settings.IdleResetMinutes))
                        {
                            _silentRestarting = true;
                            restartReason = $"idle reset (turns={_session.TurnCount}, inputTokens={_session.LastInputTokens}, idle={(DateTime.Now - _session.LastActivityAt).TotalMinutes:0.0} min)";
                        }
                    }
                }
                if (restartReason != null)
                {
                    lock (_lock) _recapPending = true;
                    Logger.Info($"Silent session restart: {restartReason}");
                    Task.Run(() =>
                    {
                        try { _session.Restart(); }
                        catch (Exception ex) { Logger.Error("Silent session restart failed", ex); }
                        finally { lock (_lock) _silentRestarting = false; }
                    });
                }
            }
            return;
        }

        if (IsAwaitingConfirmation || _speech.IsHeld || _speech.IsProbablySpeaking) return;
        var now = DateTime.Now;
        bool pulse = false;
        string? line = null;
        lock (_lock)
        {
            var lastSpeech = _speech.LastSpokenAt > _turnStartedAt ? _speech.LastSpokenAt : _turnStartedAt;
            if (!_quietRestOfTurn && _metrics != null) line = _progress.Tick(now, ProgressLevel(), lastSpeech);
            if (line != null) _lastSoundAt = now;
            else if (now - (lastSpeech > _lastSoundAt ? lastSpeech : _lastSoundAt) >= PulseAfter) { pulse = true; _lastSoundAt = now; }
        }
        if (line != null)
        {
            Logger.Transcript("PROGRESS", line);
            _speech.Say(line); // Say() restarts the 20 s clock
        }
        else if (pulse) Earcons.Pulse();
    }

    static string Shorten(string text, int max)
    {
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";
    }

    public void Dispose()
    {
        _timer.Dispose();
        _session.Dispose();
        _mcp.Dispose();
    }
}
