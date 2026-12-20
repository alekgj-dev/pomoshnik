using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;

namespace Pomoshnik;

/// <summary>
/// The tray application: push-to-talk on Right Ctrl, recording, speech-to-text, the app's Chrome and the assistant.
/// Hold the key at least 300 ms to record (holding only records; the running turn is not touched until the
/// transcript is back). A shorter tap stops a busy turn, repeats a pending confirmation, or repeats the last answer.
/// In Facebook reader or universal reading mode a tap reads the next item and a double tap the previous one.
/// </summary>
sealed class TrayApp : ApplicationContext
{
    const string NoMicrophoneLine = "Не најдов микрофон. Проверете дали е приклучен.";
    const string MutedMicrophoneLine = "Микрофонот не снима звук. Проверете дали е исклучен.";
    const string SttCancelledLine = "Откажано.";
    static readonly TimeSpan HoldThreshold = TimeSpan.FromMilliseconds(300);
    static readonly TimeSpan MinimumSpeech = TimeSpan.FromMilliseconds(150);
    static readonly TimeSpan MinimumConfirmSpeech = TimeSpan.FromMilliseconds(100);
    static readonly TimeSpan DoubleTapWindow = TimeSpan.FromMilliseconds(350);
    static readonly TimeSpan AutoListenDuration = TimeSpan.FromMilliseconds(4500);

    readonly Settings _settings;
    readonly SynchronizationContext? _ui;
    readonly Speech _speech = new(echoToConsole: false);
    readonly BrowserHost _browser = new();
    readonly Assistant _assistant;
    readonly KeyboardHook _hook;
    readonly Recorder _recorder = new();
    readonly System.Windows.Forms.Timer _holdTimer = new() { Interval = (int)HoldThreshold.TotalMilliseconds };
    readonly System.Windows.Forms.Timer _tapTimer = new() { Interval = (int)DoubleTapWindow.TotalMilliseconds };
    readonly System.Windows.Forms.Timer _autoListenTimer = new() { Interval = (int)AutoListenDuration.TotalMilliseconds };
    readonly NotifyIcon _trayIcon;
    readonly Icon? _appIcon;
    readonly AudioDucker _ducker;

    bool _keyDown;
    bool _usedAsModifier;
    bool _wasSpeakingAtKeyDown;
    volatile bool _autoListenPending;
    bool _autoListening;
    volatile bool _exiting;
    CancellationTokenSource? _stt;
    ElevenLabsRealtimeStt? _realtime; // streaming while he speaks (settings.sttRealtime)

    public TrayApp(Settings settings)
    {
        _settings = settings;
        _ui = SynchronizationContext.Current;
        Earcons.VolumePercent = settings.EarconVolume;
        _speech.ApplySettings(settings);
        _assistant = new Assistant(settings, _speech, _browser);
        _assistant.AutoListenPrompted += OnAutoListenPrompted;
        _speech.ReplyFinished += OnSpeechReplyFinished;
        // NVDA bridge: busy (NVDA's own speech held back) lasts while any of this runs and the reply is being said.
        _speech.WorkingProbe = () => _recorder.IsRecording || _stt != null || _assistant.IsWorking;
        AudioDucker.RestoreAfterCrash();
        _ducker = new AudioDucker(() => _recorder.IsRecording || _speech.IsProbablySpeaking, settings.DuckLevel);

        var key = Enum.TryParse<Keys>(settings.PushToTalkKey, ignoreCase: true, out var k) ? k : Keys.RControlKey;
        _hook = new KeyboardHook(key);
        _hook.KeyDown += OnKeyDown;
        _hook.KeyUp += OnKeyUp;
        _hook.OtherKeyWhileDown += OnOtherKey;
        _holdTimer.Tick += (_, _) => OnHoldThresholdReached();
        _tapTimer.Tick += (_, _) => { _tapTimer.Stop(); AdvanceActiveReader(); }; // a single tap in reader / reading mode
        _autoListenTimer.Tick += (_, _) => OnAutoListenTimeout();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        var menu = new ContextMenuStrip();
        menu.Items.Add("Контакти и податоци…", null, (_, _) => ContactsForm.ShowModeless(0));
        menu.Items.Add("Нов разговор", null, (_, _) => _assistant.HandleUtterance("нов разговор"));
        menu.Items.Add("Отвори ги записите", null, (_, _) => OpenLogs());
        // Realtime STT (settings.sttRealtime): toggled live and saved, synced on menu open.
        var realtimeItem = new ToolStripMenuItem("Брзо препознавање на говор (бета)") { CheckOnClick = true, Checked = settings.SttRealtime };
        realtimeItem.Click += (_, _) =>
        {
            try { _settings.SaveField("sttRealtime", realtimeItem.Checked); }
            catch (Exception ex) { Logger.Error("Could not save settings.json", ex); }
            Logger.Info($"sttRealtime set to {realtimeItem.Checked} from the tray menu");
            _speech.Say(realtimeItem.Checked ? "Брзото препознавање на говор е вклучено." : "Брзото препознавање на говор е исклучено.");
        };
        menu.Items.Add(realtimeItem);
        var autoListenItem = new ToolStripMenuItem("Автоматско слушање по прашање") { CheckOnClick = true, Checked = settings.AutoListenAfterQuestion };
        autoListenItem.Click += (_, _) =>
        {
            try { _settings.SaveField("autoListenAfterQuestion", autoListenItem.Checked); }
            catch (Exception ex) { Logger.Error("Could not save settings.json", ex); }
            Logger.Info($"autoListenAfterQuestion set to {autoListenItem.Checked} from the tray menu");
            _speech.Say(autoListenItem.Checked ? "Автоматското слушање по прашање е вклучено." : "Автоматското слушање по прашање е исклучено.");
        };
        menu.Items.Add(autoListenItem);
        // acknowledgeTasks and progressDetail go through SettingsController, as by voice (spoken back, undoable).
        var ackItem = new ToolStripMenuItem("Кажувај што ќе правам на почетокот") { CheckOnClick = true, Checked = settings.AcknowledgeTasks };
        ackItem.Click += (_, _) => ChangeSetting("acknowledgeTasks", ackItem.Checked ? "on" : "off");
        menu.Items.Add(ackItem);
        var detailMenu = new ToolStripMenuItem("Детали додека работам");
        var detailItems = new[] { ("quiet", "Тивко"), ("normal", "Нормално"), ("detailed", "Детално") }
            .Select(d => { var item = new ToolStripMenuItem(d.Item2) { Tag = d.Item1 }; item.Click += (_, _) => ChangeSetting("progressDetail", d.Item1); return item; })
            .ToArray();
        detailMenu.DropDownItems.AddRange(detailItems);
        menu.Items.Add(detailMenu);
        menu.Opening += (_, _) =>
        {
            realtimeItem.Checked = _settings.SttRealtime;
            autoListenItem.Checked = _settings.AutoListenAfterQuestion;
            ackItem.Checked = _settings.AcknowledgeTasks;
            var level = _settings.ProgressDetail.ToString().ToLowerInvariant();
            foreach (var item in detailItems) item.Checked = (string)item.Tag! == level;
        };
        menu.Items.Add("Излез", null, (_, _) => ExitThread());
        _appIcon = LoadAppIcon();
        _trayIcon = new NotifyIcon
        {
            Icon = _appIcon ?? SystemIcons.Application,
            Text = "Помошник",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _trayIcon.MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            // Open the exact same menu on left-click as right-click, using NotifyIcon's native taskbar anchoring/focus.
            var showMenu = typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);
            if (showMenu != null) showMenu.Invoke(_trayIcon, null);
            else menu.Show(Cursor.Position);
        };

        _hook.Install();
        Logger.Info("Tray app started");
        // The app owns the agent's Chrome. Start it in the background; it keeps running when Claude restarts
        // and when the app exits (his tabs and music stay).
        Task.Run(() =>
        {
            try { _browser.EnsureRunning(); }
            catch (BrowserHost.BrowserException ex) { Logger.Error("Chrome did not start", ex); }
        });
        if (_assistant.Start())
        {
            bool noKey = settings.GetElevenLabsKey() == null;
            Task.Run(() =>
            {
                // The NVDA bridge add-on tries to connect every 2 s; wait for it so the first line already has the
                // assistant's own voice (without the add-on, or NVDA off, this returns at once).
                _speech.WaitForBridge(TimeSpan.FromSeconds(4.5));
                _speech.Say(Assistant.ReadyLine);
                if (noKey) _speech.Say(ElevenLabsStt.NoKeyLine);
            });
        }
    }

    void OnKeyDown()
    {
        CancelAutoListen();
        _keyDown = true;
        _usedAsModifier = false;
        _wasSpeakingAtKeyDown = _speech.IsProbablySpeaking;
        _speech.Cancel(); // the user is about to talk (NVDA also stops on Ctrl)
        _recorder.BeginPreBuffer();
        _assistant.PrefetchContext();
        _holdTimer.Start();
    }

    void OnOtherKey()
    {
        // Right Ctrl is part of a shortcut (e.g. Ctrl+C): not push-to-talk.
        _usedAsModifier = true;
        _holdTimer.Stop();
        _recorder.CancelPreBuffer();
        if (_recorder.IsRecording)
        {
            _ = _recorder.StopAsync();
            DiscardRealtime();
            _speech.Release(speakHeld: true);
            Logger.Info("Recording discarded: key used as modifier");
        }
    }

    void OnHoldThresholdReached()
    {
        _holdTimer.Stop();
        if (!_keyDown || _usedAsModifier) return;

        CancelStt();
        if (_tapTimer.Enabled) { _tapTimer.Stop(); AdvanceActiveReader(); }
        try
        {
            _ducker.DuckNow(); // other programs' sound must not end up in his command
            StartRealtime(); // subscribe before PromoteToRecording so pre-buffered PCM streams to realtime STT too
            _recorder.PromoteToRecording();
            _speech.Hold(); // the assistant's new lines wait until we know what the user said
            Earcons.Rising();
        }
        catch (Exception ex)
        {
            DiscardRealtime();
            Logger.Error("Could not start recording", ex);
            _speech.Say(NoMicrophoneLine);
        }
    }

    void OnKeyUp()
    {
        _keyDown = false;
        _holdTimer.Stop();

        if (_usedAsModifier)
        {
            _recorder.CancelPreBuffer();
            return;
        }

        if (_recorder.IsRecording)
        {
            // His request is complete: from now until the reply has been spoken, NVDA does not talk over it.
            _speech.BeginTurn();
            _ = StopAndTranscribeAsync();
            return;
        }
        _recorder.CancelPreBuffer();

        // Short tap.
        if (_stt != null) { CancelStt(); _speech.Release(speakHeld: true); _speech.Say(SttCancelledLine); _speech.EndTurn(); }
        else if (_assistant.IsAwaitingConfirmation) _assistant.RepeatConfirmation();
        else if (_assistant.IsBusy) _assistant.Interrupt(sayStopped: true);
        else if (_assistant.Reader.IsActive || _assistant.Reading.IsActive)
        {
            // Reader / reading mode: wait briefly for a second tap (previous); otherwise the timer reads the next one.
            if (_tapTimer.Enabled) { _tapTimer.Stop(); PreviousActiveReader(); }
            else _tapTimer.Start();
        }
        else if (!_wasSpeakingAtKeyDown) _assistant.RepeatLastAnswer();
        // else: the tap only silenced the current speech.
    }

    void AdvanceActiveReader()
    {
        if (_assistant.Reading.IsActive) _assistant.Reading.Next();
        else if (_assistant.Reader.IsActive) _assistant.Reader.Next();
    }

    void PreviousActiveReader()
    {
        if (_assistant.Reading.IsActive) _assistant.Reading.Previous();
        else if (_assistant.Reader.IsActive) _assistant.Reader.Previous();
    }

    async Task StopAndTranscribeAsync(bool autoListen = false)
    {
        var releasedAt = DateTime.Now;
        var realtime = _realtime;
        _realtime = null;
        try
        {
            Earcons.Falling();
            var (wav, duration) = await _recorder.StopAsync();
            if (realtime != null) _recorder.PcmAvailable -= realtime.AddAudio;
            Logger.Info($"Recorded {duration.TotalSeconds:0.0} s (peak {_recorder.LastPeakLevel:0.0000})");
            var minSpeech = _assistant.IsAwaitingConfirmation ? MinimumConfirmSpeech : MinimumSpeech;
            if (duration < minSpeech)
            {
                if (realtime != null) await realtime.DisposeAsync();
                if (autoListen) { _speech.Release(speakHeld: true); _speech.EndTurn(); }
                else NothingHeard();
                return;
            }
            if (_recorder.LastPeakLevel < 0.002)
            {
                if (realtime != null) await realtime.DisposeAsync();
                _speech.Release(speakHeld: true);
                if (autoListen)
                {
                    Logger.Info("Auto-listen: silence only, skipping STT");
                }
                else
                {
                    Logger.Warn($"Recording peak {_recorder.LastPeakLevel:0.0000} below threshold; microphone appears muted");
                    _speech.Say(MutedMicrophoneLine);
                }
                _speech.EndTurn();
                return;
            }

            var key = _settings.GetElevenLabsKey();
            if (key == null) { _speech.Release(speakHeld: true); _speech.Say(ElevenLabsStt.NoKeyLine); _speech.EndTurn(); return; }

            var cts = new CancellationTokenSource();
            _stt = cts;
            string? text = null;
            string sttKind = "batch";
            try
            {
                // Realtime first (the transcript is nearly ready at release); any problem → the batch request.
                if (realtime != null)
                {
                    text = await realtime.FinishAsync(cts.Token);
                    await realtime.DisposeAsync();
                    if (text != null) sttKind = "realtime";
                    else Logger.Warn($"Realtime STT failed ({realtime.Error}); using the batch request");
                }
                text ??= await ElevenLabsStt.TranscribeAsync(wav, key, _settings.SttModel, _settings.SttLanguage, cts.Token);
            }
            finally
            {
                if (_stt == cts) _stt = null;
            }
            if (cts.IsCancellationRequested) return;

            // Empty transcript: leave the running turn alone (and say what it said meanwhile).
            if (text.Length == 0)
            {
                if (autoListen) { _speech.Release(speakHeld: true); _speech.EndTurn(); }
                else NothingHeard();
                return;
            }
            // Releases or drops the held lines.
            _assistant.HandleUtterance(text, new Assistant.UtteranceTiming(releasedAt, DateTime.Now, sttKind,
                WasSpeaking: _wasSpeakingAtKeyDown || _speech.HasHeldLines));
        }
        catch (ElevenLabsStt.SttException ex)
        {
            Logger.Error("Speech-to-text failed", ex);
            _speech.Release(speakHeld: true);
            Earcons.Error();
            _speech.Say(ex.SpokenMessage);
            _speech.EndTurn();
        }
        catch (OperationCanceledException)
        {
            Logger.Info("Speech-to-text cancelled");
        }
        catch (Exception ex)
        {
            Logger.Error("Handling the recording failed", ex);
            _speech.Release(speakHeld: true);
            Earcons.Error();
            _speech.Say(ElevenLabsStt.NetworkErrorLine);
            _speech.EndTurn();
        }
    }

    // ---------------------------------------------------------------- optional hands-free auto-listen & sleep resume

    void OnAutoListenPrompted()
    {
        if (_exiting || !_settings.AutoListenAfterQuestion) return;
        _autoListenPending = true;
        if (_assistant.IsAwaitingConfirmation)
        {
            // Confirmations keep the Claude turn open (EndTurn has not run yet), so wait for the prompt speech to end.
            _ = Task.Run(async () =>
            {
                await Task.Delay(350);
                var deadline = DateTime.Now + TimeSpan.FromSeconds(20);
                while (!_exiting && _autoListenPending && _assistant.IsAwaitingConfirmation && _speech.IsProbablySpeaking && DateTime.Now < deadline)
                    await Task.Delay(150);
                if (!_exiting && _autoListenPending && _assistant.IsAwaitingConfirmation)
                    PostToUi(TryStartAutoListen);
            });
        }
    }

    void OnSpeechReplyFinished()
    {
        if (_exiting || !_autoListenPending) return;
        PostToUi(TryStartAutoListen);
    }

    void TryStartAutoListen()
    {
        if (_exiting || !_autoListenPending) return;
        _autoListenPending = false;
        if (!_settings.AutoListenAfterQuestion) return;
        if (_keyDown || _recorder.IsRecording || _stt != null) return;
        if (_assistant.IsWorking && !_assistant.IsAwaitingConfirmation) return;

        try
        {
            _ducker.DuckNow();
            _recorder.Start();
            _speech.Hold();
            _autoListening = true;
            Earcons.ReadyToListen();
            StartRealtime();
            _autoListenTimer.Stop();
            _autoListenTimer.Start();
            Logger.Info("Auto-listen started");
        }
        catch (Exception ex)
        {
            _autoListening = false;
            DiscardRealtime();
            Logger.Error("Auto-listen could not start recording", ex);
        }
    }

    void OnAutoListenTimeout()
    {
        _autoListenTimer.Stop();
        if (!_autoListening) return;
        _autoListening = false;
        if (_recorder.IsRecording)
        {
            _speech.BeginTurn();
            _ = StopAndTranscribeAsync(autoListen: true);
        }
    }

    void CancelAutoListen()
    {
        _autoListenPending = false;
        _autoListenTimer.Stop();
        if (!_autoListening) return;
        _autoListening = false;
        if (_recorder.IsRecording)
        {
            DiscardRealtime();
            _ = _recorder.StopAsync();
            _speech.Release(speakHeld: true);
            Logger.Info("Auto-listen cancelled by push-to-talk");
        }
    }

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume || _exiting) return;
        Logger.Info("System resumed from sleep; reinstalling keyboard hook");
        PostToUi(() =>
        {
            if (_exiting) return;
            try
            {
                _keyDown = false;
                _usedAsModifier = false;
                _holdTimer.Stop();
                _tapTimer.Stop();
                CancelAutoListen();
                _hook.Reinstall();
                _hook.ResetKeyState();
            }
            catch (Exception ex)
            {
                Logger.Error("Reinstalling keyboard hook after resume failed", ex);
            }
        });
    }

    void PostToUi(Action action)
    {
        if (_exiting) return;
        if (_ui != null) _ui.Post(_ => { if (!_exiting) action(); }, null);
        else action();
    }

    /// <summary>Starts streaming the recording to ElevenLabs realtime STT (only when settings.sttRealtime is true).</summary>
    void StartRealtime()
    {
        DiscardRealtime();
        if (!_settings.SttRealtime || _settings.GetElevenLabsKey() is not { } key) return;
        try
        {
            var realtime = ElevenLabsRealtimeStt.Start(key, _settings.SttRealtimeModel, _settings.SttLanguage);
            _recorder.PcmAvailable += realtime.AddAudio;
            _realtime = realtime;
        }
        catch (Exception ex)
        {
            Logger.Error("Realtime STT could not start", ex);
        }
    }

    void DiscardRealtime()
    {
        var realtime = _realtime;
        _realtime = null;
        if (realtime != null)
        {
            _recorder.PcmAvailable -= realtime.AddAudio;
            _ = realtime.DisposeAsync().AsTask();
        }
    }

    void NothingHeard()
    {
        _speech.Release(speakHeld: true);
        _speech.Say(Assistant.NotHeardLine);
        _speech.EndTurn();
    }

    void CancelStt()
    {
        _stt?.Cancel();
        _stt = null;
    }

    /// <summary>A tray-menu setting change, applied like a voice change (SettingsController) and spoken back.</summary>
    void ChangeSetting(string key, string value) => Task.Run(async () =>
    {
        try
        {
            var (_, spoken, _) = await _assistant.SettingsController.ExecuteAsync("set", key, value);
            Logger.Info($"{key} set to {value} from the tray menu");
            _speech.Say(spoken);
        }
        catch (Exception ex) { Logger.Error($"Tray menu: {key} failed", ex); }
    });

    static void OpenLogs()
    {
        Directory.CreateDirectory(AppPaths.LogsDir);
        Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.LogsDir) { UseShellExecute = true });
    }

    /// <summary>Loads the embedded multi-resolution Pomoshnik icon (falls back to the executable's icon).</summary>
    internal static Icon? LoadAppIcon()
    {
        try
        {
            using var stream = typeof(TrayApp).Assembly.GetManifestResourceStream("Pomoshnik.pomoshnik.ico");
            if (stream != null) return new Icon(stream);
        }
        catch (Exception ex) { Logger.Warn($"Could not load embedded app icon: {ex.Message}"); }
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe)) return Icon.ExtractAssociatedIcon(exe);
        }
        catch { }
        return null;
    }

    protected override void ExitThreadCore()
    {
        Logger.Info("Tray app exiting");
        _exiting = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _assistant.AutoListenPrompted -= OnAutoListenPrompted;
        _speech.ReplyFinished -= OnSpeechReplyFinished;
        _autoListenTimer.Dispose();
        _hook.Dispose();
        _holdTimer.Dispose();
        _tapTimer.Dispose();
        _ducker.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _appIcon?.Dispose();
        _assistant.Dispose();
        _speech.Dispose();
        base.ExitThreadCore();
    }
}
