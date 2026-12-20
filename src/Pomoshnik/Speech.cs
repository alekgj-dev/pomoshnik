using System.Runtime.InteropServices;
using System.Speech.Synthesis;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pomoshnik;

/// <summary>
/// Speaks through NVDA. First choice: the "Pomoshnik Bridge" NVDA add-on (NvdaBridge, a named pipe): lines are spoken
/// with a lower pitch, each reports when it is done, and during a turn ("busy", BeginTurn..EndTurn) NVDA's own speech is
/// held back so it cannot talk over the reply (ARCHITECTURE.md "NVDA bridge"). Without the add-on: nvdaControllerClient.dll
/// as before. When the DLL is missing or NVDA is not running, falls back to
/// Windows SAPI: with a Macedonian (or other Cyrillic) Windows voice it says once that NVDA is off and reads every
/// line; with only English voices (the usual case without RHVoice Suze) it says ONCE in English that NVDA is off and
/// drops the Macedonian lines (logged), because an English voice reads Cyrillic as silence or gibberish. While no
/// Cyrillic voice exists it looks again every 60 s, so a voice installed while the app runs is picked up.
/// Both NVDA and SAPI queue the lines themselves, so Say() returns immediately and lines are spoken in order.
/// </summary>
sealed class Speech : IDisposable
{
    const string NvdaOffLine = "NVDA не е вклучен. Ќе зборувам со гласот на Windows.";
    const string NvdaOffLineEnglish = "NVDA is off. Please start NVDA.";
    /// <summary>Languages a SAPI voice may have to read Macedonian text, best first.</summary>
    static readonly string[] CyrillicLanguages = { "mk", "sr", "bg", "ru", "uk" };
    static readonly TimeSpan VoiceRecheckEvery = TimeSpan.FromSeconds(60);
    static readonly Regex Cyrillic = new(@"\p{IsCyrillic}");
    static readonly TimeSpan HeartbeatEvery = TimeSpan.FromSeconds(1);
    static readonly TimeSpan IdleEndsBusyAfter = TimeSpan.FromSeconds(2.5); // nothing working, nothing to say
    static readonly TimeSpan MaxBusy = TimeSpan.FromSeconds(180);             // the add-on enforces it too

    readonly bool _echoToConsole;
    readonly bool _silent;
    readonly object _gate = new();
    SpeechSynthesizer? _sapi;
    bool _sapiCyrillic;             // the selected SAPI voice can read Macedonian
    string _voiceMode = "pitch";
    int _pitchOffset = -12;
    int _rateOffset;
    int _volumeOffset;
    DateTime _nextVoiceCheck = DateTime.MinValue;
    bool _announcedNvdaOff;
    bool _held;
    readonly List<string> _heldLines = new();
    DateTime _nvdaBusyUntil = DateTime.MinValue;

    // NVDA bridge (null when silent).
    readonly NvdaBridge? _bridge;
    readonly System.Threading.Timer? _heartbeat;
    readonly Dictionary<long, DateTime> _outstanding = new(); // line id sent to the add-on -> when to stop waiting for "done"
    long _nextLineId;
    bool _busy;                 // busy on was sent and not ended
    bool _endRequested;         // the turn ended: busy off as soon as everything is said
    DateTime _busySince;
    DateTime _idleSince = DateTime.MaxValue;
    long _fallbackEndGen;
    bool _disposed;

    /// <summary>Raised (outside _gate) when the turn's reply finishes speaking.</summary>
    public event Action? ReplyFinished;

    /// <param name="silent">Print only, never speak (test hooks that must not read his feed aloud).</param>
    public Speech(bool echoToConsole, bool silent = false)
    {
        _echoToConsole = echoToConsole;
        _silent = silent;
        if (silent) return;
        var initial = Settings.Load();
        _voiceMode = initial.AssistantVoice;
        _pitchOffset = initial.AssistantPitchOffset;
        _rateOffset = initial.AssistantRateOffset;
        _volumeOffset = initial.AssistantVolumeOffset;
        Earcons.VolumePercent = initial.EarconVolume;
        _bridge = NvdaBridge.Instance;
        _bridge.Done += OnBridgeDone;
        _bridge.Cancelled += OnBridgeCancelled;
        _bridge.UserKey += OnBridgeUserKey;
        _bridge.ConnectionChanged += OnBridgeConnectionChanged;
        if (_bridge.IsConnected) OnBridgeConnectionChanged(true);
        _heartbeat = new System.Threading.Timer(_ => OnHeartbeat(), null, HeartbeatEvery, HeartbeatEvery);
    }

    /// <summary>
    /// True while the app is working on something for him (recording, STT, a Claude turn, a fast command). Busy ends
    /// by itself when this has been false for a while and nothing is left to say, even if EndTurn() was missed.
    /// </summary>
    public Func<bool>? WorkingProbe { get; set; }

    /// <summary>The NVDA bridge add-on is connected (lines go through it).</summary>
    public bool BridgeConnected => _bridge?.IsConnected == true;

    /// <summary>Waits briefly for the bridge add-on to connect, if NVDA runs and the add-on is installed.</summary>
    public void WaitForBridge(TimeSpan max)
    {
        if (_bridge == null || _bridge.IsConnected || !Nvda.IsRunning()) return;
        if (NvdaBridge.InstalledAddonVersion(out var disabled) == null || disabled) return;
        if (!_bridge.WaitForConnection(max)) Logger.Info($"NVDA bridge: not connected after {max.TotalSeconds:0} s; speaking through the DLL for now");
    }

    /// <summary>When something was last spoken (or a turn started); used for the «Сè уште работам.» line.</summary>
    public DateTime LastSpokenAt { get; private set; } = DateTime.Now;

    /// <summary>Restarts the silence clock (called when a turn starts).</summary>
    public void MarkActivity() => LastSpokenAt = DateTime.Now;

    /// <summary>While the user is recording, lines are kept back (so they do not end up in the microphone).</summary>
    public bool IsHeld { get { lock (_gate) return _held; } }

    /// <summary>Lines are waiting while he records (the assistant was about to say something).</summary>
    public bool HasHeldLines { get { lock (_gate) return _heldLines.Count > 0; } }

    public void Hold()
    {
        lock (_gate) _held = true;
    }

    /// <summary>Ends Hold(). speakHeld: say the kept-back lines now, or drop them (e.g. the turn was interrupted).</summary>
    public void Release(bool speakHeld)
    {
        List<string> lines;
        lock (_gate)
        {
            _held = false;
            lines = new List<string>(_heldLines);
            _heldLines.Clear();
        }
        if (!speakHeld && lines.Count > 0) Logger.Info($"Dropped {lines.Count} held line(s)");
        if (speakHeld) foreach (var line in lines) Say(line);
    }

    public void Say(string text)
    {
        text = CleanForSpeech(text);
        if (text.Length == 0) return;

        lock (_gate)
        {
            LastSpokenAt = DateTime.Now;
            if (_held) { _heldLines.Add(text); return; }
            if (_silent) { if (_echoToConsole) Console.WriteLine(text); return; }

            if (_bridge is { IsConnected: true } bridge)
            {
                long id = ++_nextLineId;
                // "done" normally comes when NVDA reaches the end of the line; this deadline only matters when it never comes
                // (a synth that reports no index, speech mode off). Generous: NVDA may say a line again after a window
                // change cancelled it, and his rate may be slower than the estimate.
                _outstanding[id] = DateTime.Now + TimeSpan.FromMilliseconds((400 + text.Length * 65) * 2.5) + TimeSpan.FromSeconds(5);
                if (bridge.Send(new { t = "speak", id, text, interrupt = false }))
                {
                    if (_echoToConsole) Console.WriteLine(text);
                    _announcedNvdaOff = false;
                    return;
                }
                _outstanding.Remove(id);
            }

            if (Nvda.IsRunning() && Nvda.Speak(text))
            {
                if (_echoToConsole) Console.WriteLine(text);
                _announcedNvdaOff = false;
                // NVDA has no "is speaking" query, so estimate roughly how long this line takes.
                var start = _nvdaBusyUntil > DateTime.Now ? _nvdaBusyUntil : DateTime.Now;
                _nvdaBusyUntil = start + TimeSpan.FromMilliseconds(400 + text.Length * 65);
                return;
            }

            var sapi = GetSapi();
            if (!_announcedNvdaOff)
            {
                _announcedNvdaOff = true;
                Logger.Warn(sapi == null ? "NVDA not available and SAPI unavailable: nothing can be spoken"
                    : $"NVDA not available, using SAPI voice {sapi.Voice.Name} ({sapi.Voice.Culture.Name}){(_sapiCyrillic ? "" : ": no Macedonian/Cyrillic Windows voice, Macedonian lines are not spoken")}");
                var offLine = _sapiCyrillic ? NvdaOffLine : NvdaOffLineEnglish;
                if (_echoToConsole) Console.WriteLine(offLine);
                if (sapi != null) SpeakWithSapi(sapi, offLine);
            }
            if (_echoToConsole) Console.WriteLine(text);
            if (sapi == null) return;
            if (_sapiCyrillic || !Cyrillic.IsMatch(text)) SpeakWithSapi(sapi, text);
            else Logger.Warn($"Not spoken (NVDA off, no Macedonian Windows voice): {(text.Length > 120 ? text[..120] + "…" : text)}");
        }
    }

    /// <summary>Stops current speech and drops anything queued.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            _fallbackEndGen++;
            // The add-on cancels NVDA's speech itself (the same as the DLL did); only one of the two is needed.
            bool viaBridge = _bridge is { IsConnected: true } bridge && bridge.Send(new { t = "cancel" });
            if (!viaBridge) Nvda.Cancel();
            _outstanding.Clear();
            _nvdaBusyUntil = DateTime.MinValue;
            try { _sapi?.SpeakAsyncCancelAll(); } catch (Exception ex) { Logger.Error("SAPI cancel failed", ex); }
        }
    }

    public bool IsProbablySpeaking
    {
        get
        {
            lock (_gate)
            {
                if (OutstandingLines() > 0) return true;
                if (DateTime.Now < _nvdaBusyUntil) return true;
                try { return _sapi != null && _sapi.State == SynthesizerState.Speaking; } catch { return false; }
            }
        }
    }

    /// <summary>Blocks until queued speech has finished (used before exiting in --text mode).</summary>
    public void WaitUntilDone(TimeSpan max)
    {
        var deadline = DateTime.Now + max;
        Thread.Sleep(200);
        while ((IsProbablySpeaking || IsBusy) && DateTime.Now < deadline) Thread.Sleep(100);
    }

    /// <summary>Removes markdown symbols the screen reader would read out loud.</summary>
    static string CleanForSpeech(string text)
    {
        text = Regex.Replace(text, @"[*#`|>]+", "");
        text = Regex.Replace(text, @"^\s*[-•]\s+", "", RegexOptions.Multiline);
        return text.Trim();
    }

    /// <summary>
    /// The SAPI synthesizer, with the best Cyrillic-capable voice. While it has none, the installed voices are looked
    /// at again every 60 s (a fresh SpeechSynthesizer: an existing one keeps the voice list it started with).
    /// </summary>
    SpeechSynthesizer? GetSapi()
    {
        if (_sapi != null && (_sapiCyrillic || DateTime.Now < _nextVoiceCheck)) return _sapi;
        _nextVoiceCheck = DateTime.Now + VoiceRecheckEvery;
        SpeechSynthesizer? fresh = null;
        try
        {
            fresh = new SpeechSynthesizer();
            var voices = fresh.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo).ToList();
            var cyrillic = BestCyrillicVoice(voices);
            if (_sapi != null && cyrillic == null) { fresh.Dispose(); return _sapi; } // still only English voices
            Logger.Info("SAPI voices: " + string.Join(", ", voices.Select(v => $"{v.Name} ({v.Culture.Name})")));
            fresh.SetOutputToDefaultAudioDevice();
            if (cyrillic != null) fresh.SelectVoice(cyrillic.Name);
            fresh.Rate = SapiRate(_rateOffset);
            fresh.Volume = 100 + _volumeOffset;
            try { _sapi?.Dispose(); } catch { }
            _sapi = fresh;
            if (cyrillic != null && !_sapiCyrillic) _announcedNvdaOff = false; // say the Macedonian NVDA-off line once with it
            _sapiCyrillic = cyrillic != null;
            Logger.Info($"SAPI voice selected: {_sapi.Voice.Name} ({_sapi.Voice.Culture.Name}){(_sapiCyrillic ? "" : ", cannot read Macedonian; looking again every 60 s")}");
        }
        catch (Exception ex)
        {
            Logger.Error("SAPI unavailable", ex);
            if (!ReferenceEquals(fresh, _sapi)) try { fresh?.Dispose(); } catch { }
        }
        return _sapi;
    }

    static VoiceInfo? BestCyrillicVoice(IReadOnlyList<VoiceInfo> voices)
    {
        foreach (var lang in CyrillicLanguages)
            if (voices.FirstOrDefault(v => v.Culture.TwoLetterISOLanguageName == lang) is { } match) return match;
        return null;
    }

    /// <summary>
    /// For --check: the Windows (SAPI) voice that reads Macedonian, as "Name (culture)", or null. Also reports a
    /// Cyrillic voice of another language, which the app would use instead.
    /// </summary>
    public static (string? Macedonian, string? OtherCyrillic) DescribeWindowsVoices()
    {
        try
        {
            using var synth = new SpeechSynthesizer();
            var voices = synth.GetInstalledVoices().Where(v => v.Enabled).Select(v => v.VoiceInfo).ToList();
            var mk = voices.FirstOrDefault(v => v.Culture.TwoLetterISOLanguageName == "mk");
            var other = BestCyrillicVoice(voices);
            return (mk == null ? null : $"{mk.Name} ({mk.Culture.Name})", other == null ? null : $"{other.Name} ({other.Culture.Name})");
        }
        catch (Exception ex)
        {
            Logger.Error("SAPI voice list failed", ex);
            return (null, null);
        }
    }

    // ------------------------------------------------------------------------------------- busy (NVDA bridge only)

    /// <summary>Busy is on in the add-on: NVDA's own speech is held back.</summary>
    public bool IsBusy { get { lock (_gate) return _busy; } }

    /// <summary>
    /// A turn starts (he released the push-to-talk key, or an utterance arrives): NVDA's own speech is held back until
    /// the reply has been spoken. Called again while busy, it only restarts the clocks. No-op without the add-on.
    /// </summary>
    public void BeginTurn()
    {
        lock (_gate)
        {
            _fallbackEndGen++;
            _endRequested = false;
            _idleSince = DateTime.MaxValue;
            if (_bridge is not { IsConnected: true } bridge) return;
            if (!bridge.Send(new { t = "busy", on = true })) return;
            if (!_busy) Logger.Info("NVDA bridge: busy on");
            _busy = true;
            _busySince = DateTime.Now;
        }
    }

    /// <summary>The turn is over: busy ends as soon as every line has been spoken (and nothing else is running).</summary>
    public void EndTurn()
    {
        bool replyFinished = false;
        long? fallbackGen = null;
        lock (_gate)
        {
            _endRequested = true;
            if (_busy)
                replyFinished = TryEndBusy();
            else if (!_silent && _bridge is not { IsConnected: true })
                fallbackGen = ++_fallbackEndGen;
        }
        if (replyFinished) RaiseReplyFinished();
        else if (fallbackGen is long gen) _ = WaitForFallbackSpeechAsync(gen);
    }

    /// <summary>Under _gate. Ends busy when everything is said and the turn is over (or idle for a while).
    /// Returns true if busy ended because the reply finished speaking.</summary>
    bool TryEndBusy()
    {
        if (!_busy) return false;
        var now = DateTime.Now;
        if (now - _busySince > MaxBusy) { EndBusy("180 s"); return false; }
        if (OutstandingLines() > 0 || _heldLines.Count > 0 || _held) { _idleSince = DateTime.MaxValue; return false; }
        bool working;
        try { working = WorkingProbe?.Invoke() ?? false; }
        catch (Exception ex) { Logger.Error("WorkingProbe failed", ex); working = false; }
        if (working) { _idleSince = DateTime.MaxValue; return false; }
        if (_endRequested) { EndBusy("the reply was spoken"); return true; }
        if (_idleSince == DateTime.MaxValue) _idleSince = now;
        else if (now - _idleSince >= IdleEndsBusyAfter) EndBusy("idle");
        return false;
    }

    /// <summary>Under _gate.</summary>
    void EndBusy(string reason)
    {
        _busy = false;
        _endRequested = false;
        _idleSince = DateTime.MaxValue;
        _bridge?.Send(new { t = "busy", on = false });
        Logger.Info($"NVDA bridge: busy off ({reason})");
    }

    void RaiseReplyFinished()
    {
        var handler = ReplyFinished;
        if (handler == null) return;
        _ = Task.Run(() =>
        {
            try { handler(); }
            catch (Exception ex) { Logger.Error("ReplyFinished handler failed", ex); }
        });
    }

    async Task WaitForFallbackSpeechAsync(long gen)
    {
        var deadline = DateTime.Now + MaxBusy;
        while (DateTime.Now < deadline)
        {
            bool stillActive;
            bool speaking;
            lock (_gate)
            {
                if (_disposed || _fallbackEndGen != gen) return;
                stillActive = _held || _heldLines.Count > 0;
            }
            if (!stillActive)
            {
                bool working;
                try { working = WorkingProbe?.Invoke() ?? false; }
                catch (Exception ex) { Logger.Error("WorkingProbe failed", ex); working = false; }
                speaking = working || IsProbablySpeaking;
            }
            else
            {
                speaking = true;
            }
            if (!speaking)
            {
                lock (_gate)
                {
                    if (_disposed || _fallbackEndGen != gen) return;
                }
                RaiseReplyFinished();
                return;
            }
            await Task.Delay(150);
        }
    }

    /// <summary>Under _gate. Lines sent to the add-on and not reported done; a line whose "done" never came (a synth
    /// that reports no index, speech turned off in NVDA) is given up after about 2.5 times its estimated length + 5 s.</summary>
    int OutstandingLines()
    {
        if (_outstanding.Count == 0) return 0;
        var now = DateTime.Now;
        foreach (var id in _outstanding.Where(p => p.Value < now).Select(p => p.Key).ToList())
        {
            _outstanding.Remove(id);
            Logger.Warn($"NVDA bridge: no \"done\" for line {id}; assuming it was spoken");
        }
        return _outstanding.Count;
    }

    void OnHeartbeat()
    {
        bool replyFinished = false;
        lock (_gate)
        {
            if (!_busy) return;
            if (_bridge is { IsConnected: true } bridge) bridge.Send(new { t = "hb" });
            replyFinished = TryEndBusy();
        }
        if (replyFinished) RaiseReplyFinished();
    }

    void OnBridgeDone(long id)
    {
        bool replyFinished = false;
        lock (_gate)
        {
            _outstanding.Remove(id);
            replyFinished = TryEndBusy();
        }
        if (replyFinished) RaiseReplyFinished();
    }

    void OnBridgeCancelled()
    {
        bool replyFinished = false;
        lock (_gate)
        {
            _outstanding.Clear(); // NVDA dropped our queued lines (he pressed Ctrl)
            replyFinished = TryEndBusy();
        }
        if (replyFinished) RaiseReplyFinished();
    }

    /// <summary>He pressed a key during busy: he is working himself. Busy already ended in NVDA; the lines queued for
    /// this turn are dropped (the add-on stopped them). The agent is NOT interrupted.</summary>
    void OnBridgeUserKey()
    {
        lock (_gate)
        {
            if (_outstanding.Count > 0) Logger.Info($"Dropped {_outstanding.Count} queued line(s): he took over");
            _outstanding.Clear();
            _busy = false;
            _endRequested = false;
            _idleSince = DateTime.MaxValue;
        }
        UserTookOver?.Invoke();
    }

    /// <summary>He pressed a key during busy (NVDA bridge): Assistant stops the automatic progress lines for this turn.</summary>
    public event Action? UserTookOver;

    /// <summary>Maps Pomoshnik's -40..+40 assistant rate offset to SAPI's -10..+10 Rate scale.</summary>
    internal static int SapiRate(int rateOffset) =>
        Math.Clamp((int)Math.Round(rateOffset / 4.0, MidpointRounding.AwayFromZero), -10, 10);

    /// <summary>
    /// Maps Pomoshnik's assistant voice mode and pitch offset to a W3C SSML named pitch level.
    /// Named levels (x-low/low/high/x-high) are honored by SAPI 5 / RHVoice Suze, whereas percentage values are ignored.
    /// </summary>
    internal static string? SapiPitchAttribute(string voiceMode, int pitchOffset)
    {
        if (!string.Equals(voiceMode, "pitch", StringComparison.OrdinalIgnoreCase) || pitchOffset == 0)
            return null;
        return pitchOffset switch
        {
            <= -18 => "x-low",
            < 0 => "low",
            >= 18 => "x-high",
            _ => "high",
        };
    }

    /// <summary>Under _gate. Speaks through Windows SAPI with the assistant's configured rate and pitch.</summary>
    void SpeakWithSapi(SpeechSynthesizer sapi, string text)
    {
        sapi.Rate = SapiRate(_rateOffset);
        var pitch = SapiPitchAttribute(_voiceMode, _pitchOffset);
        if (pitch == null)
        {
            sapi.SpeakAsync(text);
            return;
        }
        var lang = string.IsNullOrWhiteSpace(sapi.Voice?.Culture?.Name) ? "mk-MK" : sapi.Voice.Culture.Name;
        var escaped = text
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&apos;");
        var ssml = $"<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xml:lang=\"{lang}\"><prosody pitch=\"{pitch}\">{escaped}</prosody></speak>";
        try
        {
            sapi.SpeakSsmlAsync(ssml);
        }
        catch (Exception ex)
        {
            Logger.Warn($"SAPI SSML failed, falling back to plain speech: {ex.Message}");
            sapi.SpeakAsync(text);
        }
    }

    /// <summary>Applies earcon volume and pushes updated voice/pitch/rate/focus config to SAPI and the NVDA bridge live.</summary>
    public void ApplySettings(Settings settings)
    {
        Earcons.VolumePercent = settings.EarconVolume;
        lock (_gate)
        {
            _voiceMode = settings.AssistantVoice;
            _pitchOffset = settings.AssistantPitchOffset;
            _rateOffset = settings.AssistantRateOffset;
            _volumeOffset = settings.AssistantVolumeOffset;
            if (_sapi != null)
            {
                try { _sapi.Rate = SapiRate(_rateOffset); _sapi.Volume = 100 + _volumeOffset; }
                catch (Exception ex) { Logger.Warn($"SAPI rate update failed: {ex.Message}"); }
            }
            if (_bridge is not { IsConnected: true } bridge) return;
            bridge.Send(new
            {
                t = "config",
                voice = settings.AssistantVoice,
                pitchOffset = settings.AssistantPitchOffset,
                rateOffset = settings.AssistantRateOffset,
                volumeOffset = settings.AssistantVolumeOffset,
                announceFocus = settings.AnnounceFocusAfterTurn,
                // Self-tests only: SendInput keys count as his (they are always "injected").
                countInjectedKeys = Environment.GetEnvironmentVariable("POMOSHNIK_BRIDGE_TEST_INJECTED_KEYS") == "1",
            });
        }
    }

    /// <summary>NVDA's own speech settings for the current synth (null = the synth does not have that setting).</summary>
    public sealed record NvdaSpeechState(int? Rate, int? Volume, int? Pitch, bool? RateBoost, string Synth, string Voice);

    /// <summary>
    /// Reads (nvdaGet) or changes (nvdaSet) NVDA's own speech rate, volume, pitch and rate boost through the bridge add-on,
    /// live and in NVDA's configuration. Absolute values or steps; the add-on enforces the bounds (rate never below 10,
    /// volume never below 20, at most 40 points per request). Null when the add-on is not connected or did not answer.
    /// </summary>
    public async Task<NvdaSpeechState?> NvdaSpeechAsync(
        int? rate = null, int? rateDelta = null, int? volume = null, int? volumeDelta = null,
        int? pitch = null, int? pitchDelta = null, bool? rateBoost = null, TimeSpan? timeout = null)
    {
        if (_bridge is not { IsConnected: true } bridge) return null;
        var reqId = Guid.NewGuid().ToString("N");
        bool set = rate != null || rateDelta != null || volume != null || volumeDelta != null || pitch != null || pitchDelta != null || rateBoost != null;
        var reply = await bridge.RequestAsync(new
        {
            t = set ? "nvdaSet" : "nvdaGet",
            reqId,
            rate, rateDelta, volume, volumeDelta, pitch, pitchDelta, rateBoost,
        }, reqId, timeout ?? TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        if (reply == null) return null;
        static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue(out int i) ? i : null;
        static bool? Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue(out bool b) ? b : null;
        static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s ?? "" : "";
        return new NvdaSpeechState(Int(reply["rate"]), Int(reply["volume"]), Int(reply["pitch"]), Bool(reply["rateBoost"]),
                                   Str(reply["synth"]), Str(reply["voice"]));
    }

    /// <summary>Queries NVDA's current foreground window and focused control via the bridge add-on.</summary>
    public async Task<(string Window, string Name, string Role)?> QueryFocusAsync(TimeSpan timeout)
    {
        if (_bridge is not { IsConnected: true } bridge) return null;
        var reqId = Guid.NewGuid().ToString("N");
        var reply = await bridge.RequestAsync(new
        {
            t = "getFocus",
            reqId,
        }, reqId, timeout);
        if (reply == null) return null;
        string window = reply["window"] is JsonValue wv && wv.TryGetValue(out string? w) ? w : "";
        string name = reply["name"] is JsonValue nv && nv.TryGetValue(out string? n) ? n : "";
        string role = reply["role"] is JsonValue rov && rov.TryGetValue(out string? ro) ? ro : "";
        return (window, name, role);
    }

    void OnBridgeConnectionChanged(bool connected)
    {
        lock (_gate)
        {
            _outstanding.Clear();
            _busy = false; // NVDA ends busy by itself when the pipe closes, and an NVDA restart starts without it
            _fallbackEndGen++;
            if (!connected || _bridge == null) return;
        }
        ApplySettings(Settings.Load());
    }

    public void Dispose()
    {
        _heartbeat?.Dispose();
        lock (_gate)
        {
            _disposed = true;
            _fallbackEndGen++;
            if (_busy) EndBusy("the app is exiting");
        }
        if (_bridge != null)
        {
            _bridge.Done -= OnBridgeDone;
            _bridge.Cancelled -= OnBridgeCancelled;
            _bridge.UserKey -= OnBridgeUserKey;
            _bridge.ConnectionChanged -= OnBridgeConnectionChanged;
            NvdaBridge.Shutdown();
        }
        try { _sapi?.Dispose(); } catch { }
    }

    /// <summary>P/Invoke wrapper for nvdaControllerClient.dll (x64). Degrades to "not running" when the DLL is missing.</summary>
    public static class Nvda
    {
        const string Dll = "nvdaControllerClient.dll";
        static bool _dllBroken;

        static Nvda()
        {
            // Load the DLL from next to the exe (or the repo's vendor/nvda during development).
            NativeLibrary.SetDllImportResolver(typeof(Nvda).Assembly, (name, _, _) =>
            {
                if (name != Dll) return IntPtr.Zero;
                var path = AppPaths.NvdaDll;
                return path != null && NativeLibrary.TryLoad(path, out var handle) ? handle : IntPtr.Zero;
            });
        }

        [DllImport(Dll, CharSet = CharSet.Unicode)] static extern int nvdaController_testIfRunning();
        [DllImport(Dll, CharSet = CharSet.Unicode)] static extern int nvdaController_speakText(string text);
        [DllImport(Dll, CharSet = CharSet.Unicode)] static extern int nvdaController_cancelSpeech();

        public static bool DllFound => AppPaths.NvdaDll != null;

        public static bool IsRunning() => Call(() => nvdaController_testIfRunning() == 0);
        public static bool Speak(string text) => Call(() => nvdaController_speakText(text) == 0);
        public static void Cancel() => Call(() => nvdaController_cancelSpeech() == 0);

        static bool Call(Func<bool> action)
        {
            if (_dllBroken) return false;
            try
            {
                return action();
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                _dllBroken = true;
                Logger.Warn($"nvdaControllerClient.dll not usable: {ex.GetType().Name}");
                return false;
            }
        }
    }
}
