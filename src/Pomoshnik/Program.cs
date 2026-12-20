using System.Runtime.InteropServices;
using System.Text;

namespace Pomoshnik;

/// <summary>
/// Entry point and command line (see ARCHITECTURE.md):
///   (none)                        tray app, single instance
///   --set-elevenlabs-key &lt;key&gt;    0 ok, 2 key rejected, 3 network error
///   --open-browser-profile        0
///   --text "&lt;command&gt;" [--answer "&lt;utterance&gt;"] [--then &lt;s&gt; "&lt;utterance&gt;"]   0
///   --check                       0 all ok, 1 otherwise
///   --edit-contacts / --edit-profile [--notepad]   open the WinForms editor (or Notepad with --notepad)   0
///   Hidden developer flags:
///   --test-stt &lt;wavfile&gt;          transcribe a WAV file with the stored key (batch)
///   --test-stt-realtime &lt;wavfile&gt; stream a WAV file to the realtime STT, then the batch request for comparison
///   --test-reader [posts]         the Facebook reader without the agent: prints what it would say (no speech)
///   --test-tool &lt;name&gt; [json]     call one in-app MCP tool over its real HTTP endpoint and print the result
///   --test-browser                background mode check: Chrome start, background tab, YouTube playback, focus
///   --test-weather [place] [day]  the weather tool against Open-Meteo
///   --test-narration              the narration phrase for sample tool calls
///   --test-browser-race           Chrome start serialization with a fake launcher (never starts Chrome)
///   --test-fast "&lt;utterance&gt;"     the fast command an utterance would run (nothing is executed)
///   --test-fast-suite             table-driven self-test of the fast command patterns
///   --test-safety-suite           self-test of safety/permission gates, utterances, reading queue and settings
///   --test-progress               progress narration (levels, rate limits, status answer) on a synthetic tool sequence
///   --test-find "&lt;query&gt;" [after] [before] [--cold]   find_documents per engine, with timings
///   --test-find-suite [--cold]    the find_documents test table: hit@1 / hit@3 per engine, cold and warm timing
/// </summary>
static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Logger.Error("Unhandled exception", e.ExceptionObject as Exception);
            AudioDucker.Current?.RestoreNow(); // never leave his music stuck quiet
        };
        AppPaths.RefreshPathFromRegistry();

        if (args.Length == 0) return RunTray();

        AttachToParentConsole();
        try
        {
            switch (args[0].ToLowerInvariant())
            {
                case "--set-elevenlabs-key":
                    return SetElevenLabsKey(args.Length > 1 ? args[1] : "");
                case "--open-browser-profile":
                    return BrowserProfileLauncher.Launch();
                case "--text":
                    return RunText(args.Skip(1).ToList());
                case "--check":
                    return DependencyCheck.Run();
                case "--test-stt":
                    return TestStt(args.Length > 1 ? args[1] : "");
                case "--test-stt-realtime":
                    return ElevenLabsRealtimeStt.TestFile(args.Length > 1 ? args[1] : "");
                case "--edit-contacts":
                    return args.Any(a => a.Equals("--notepad", StringComparison.OrdinalIgnoreCase))
                        ? UserFiles.Edit(AppPaths.ContactsFile, UserFiles.ContactsTemplate)
                        : ContactsForm.ShowDialogStandalone(0);
                case "--set-profile":
                    return ProfileSetter.Run(args.Skip(1).ToArray());
                case "--edit-profile":
                    return args.Any(a => a.Equals("--notepad", StringComparison.OrdinalIgnoreCase))
                        ? UserFiles.Edit(AppPaths.ProfileFile, UserFiles.ProfileTemplate)
                        : ContactsForm.ShowDialogStandalone(1);
                case "--test-reader":
                    return TestHooks.Reader(args.Length > 1 && int.TryParse(args[1], out var n) ? n : 5);
                case "--test-tool":
                    return TestHooks.Tool(args.Length > 1 ? args[1] : "", args.Length > 2 ? args[2] : "{}");
                case "--test-browser":
                    return TestHooks.Browser();
                case "--test-adguard":
                    return TestHooks.AdGuard(args.Length > 1 ? args[1] : "Тоше Проески", args.Length > 2 && int.TryParse(args[2], out var adSeconds) ? adSeconds : 45);
                case "--test-webfetch":
                    return TestHooks.WebFetch(args.Skip(1));
                case "--test-weather":
                    return TestHooks.WeatherTool(args.Length > 1 ? args[1] : "", args.Length > 2 ? args[2] : "");
                case "--test-narration":
                    return TestHooks.Narration();
                case "--test-browser-race":
                    return TestHooks.BrowserRace();
                case "--test-fast":
                    return TestHooks.Fast(string.Join(' ', args.Skip(1)));
                case "--test-context":
                    return TestHooks.Context(args.Skip(1).ToList());
                case "--test-fast-suite":
                    return TestHooks.FastSuite();
                case "--test-safety-suite":
                    return TestHooks.SafetySuite();
                case "--test-progress":
                    return TestHooks.Progress();
                case "--test-find":
                    return TestHooks.Find(args.Skip(1).ToList());
                case "--test-find-suite":
                    return TestHooks.FindSuite(args.Skip(1).ToList());
                case "--test-sentences":
                    return TestHooks.SentenceChunks(args.Length > 1 ? args[1] : "");
                default:
                    Console.WriteLine("Usage: Pomoshnik.exe [--set-elevenlabs-key <key> | --open-browser-profile | --text \"<command>\" [--answer \"<utterance>\"] [--then <seconds> \"<utterance>\"] [--no-wait] | --check | --edit-contacts | --edit-profile]");
                    return 1;
            }
        }
        finally
        {
            Console.Out.Flush();
        }
    }

    static int RunTray()
    {
        // A test copy with its own POMOSHNIK_DATA_DIR may run next to the installed one.
        var mutexName = AppPaths.DataDirOverride is { } dataDir ? @"Local\Pomoshnik-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(dataDir.ToLowerInvariant())))[..16] : @"Local\Pomoshnik";
        using var mutex = new Mutex(true, mutexName, out bool createdNew);
        if (!createdNew) return 0; // already running

        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.ThreadException += (_, e) => Logger.Error("UI thread exception", e.Exception);
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext()); // the keyboard hook posts to it
        Application.Run(new TrayApp(Settings.Load()));
        return 0;
    }

    static int SetElevenLabsKey(string key)
    {
        key = key.Trim();
        if (key.Length == 0)
        {
            Console.WriteLine("Usage: Pomoshnik.exe --set-elevenlabs-key <key>");
            return 2;
        }
        var result = ElevenLabsStt.ValidateKeyAsync(key).GetAwaiter().GetResult();
        switch (result)
        {
            case ElevenLabsStt.KeyCheck.Ok:
                var settings = Settings.Load();
                settings.SetElevenLabsKey(key);
                settings.Save();
                Logger.Info("ElevenLabs key saved");
                Console.WriteLine("ElevenLabs key accepted and saved.");
                return 0;
            case ElevenLabsStt.KeyCheck.Rejected:
                Console.WriteLine("ElevenLabs rejected the key.");
                return 2;
            default:
                Console.WriteLine("Could not reach ElevenLabs (network error).");
                return 3;
        }
    }

    /// <summary>
    /// Developer/test mode: send one command to the agent, print and speak every line, exit when the turn ends.
    /// Test hooks that stand in for the user's next utterances:
    ///   --answer "&lt;utterance&gt;"            said when the app asks to confirm a risky action (e.g. "не")
    ///   --then &lt;seconds&gt; "&lt;utterance&gt;"   said that many seconds after the start (e.g. "стоп", or a new request)
    ///   --no-wait                       send at once instead of waiting until the MCP servers are connected
    ///                                   (the tray app starts Claude at login, so normally they are)
    /// Prints a TIMING line per turn. Chrome is left running (as in the tray app).
    /// </summary>
    static int RunText(List<string> args)
    {
        string? answer = null;
        bool wait = true;
        var scheduled = new List<(int Seconds, string Text)>();
        var words = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == "--answer" && i + 1 < args.Count) answer = args[++i];
            else if (args[i] == "--no-wait") wait = false;
            else if (args[i] == "--then" && i + 2 < args.Count && int.TryParse(args[i + 1], out var seconds)) { scheduled.Add((seconds, args[i + 2])); i += 2; }
            else words.Add(args[i]);
        }
        var text = string.Join(' ', words);
        if (string.IsNullOrWhiteSpace(text))
        {
            Console.WriteLine("Usage: Pomoshnik.exe --text \"<command>\" [--answer \"<utterance>\"] [--then <seconds> \"<utterance>\"]");
            return 1;
        }
        using var speech = new Speech(echoToConsole: true);
        var browser = new BrowserHost();
        var settings = Settings.Load();
        using var assistant = new Assistant(settings, speech, browser);
        speech.WorkingProbe = () => assistant.IsWorking;
        // The NVDA bridge add-on tries to connect every 2 s; this mode answers faster than that, so wait for it.
        speech.WaitForBridge(TimeSpan.FromSeconds(4.5));
        Console.WriteLine($"BRIDGE {(speech.BridgeConnected ? "connected" : "not connected (nvdaControllerClient.dll / SAPI)")}");
        // A fast command does not need Claude's MCP servers: do not wait for them (Claude is still started, as in the
        // tray app, in case the command falls back to Claude).
        if (wait && scheduled.Count == 0 && settings.FastCommands && FastCommands.Parse(text) is { } fast)
        {
            Console.WriteLine($"FAST {FastCommands.Describe(fast)} (not waiting for the MCP servers)");
            wait = false;
        }
        using var done = new ManualResetEventSlim();
        int scheduledLeft = scheduled.Count;
        assistant.TimingLogged += line => Console.WriteLine(line);
        assistant.TurnEnded += () => { if (Volatile.Read(ref scheduledLeft) == 0 && !assistant.IsWorking) done.Set(); };
        if (answer != null)
            assistant.ConfirmationRequested += () => Task.Run(async () =>
            {
                await Task.Delay(1500);
                Console.WriteLine($"> (answer) {answer}");
                assistant.HandleUtterance(answer);
            });

        var started = DateTime.Now;
        if (!assistant.Start()) { speech.WaitUntilDone(TimeSpan.FromSeconds(10)); return 1; }
        if (wait)
        {
            bool ready = assistant.WaitUntilReady(TimeSpan.FromSeconds(95));
            Console.WriteLine($"WARM mcp_ready={(ready ? ((long)(DateTime.Now - started).TotalMilliseconds).ToString() : "timeout")} ms after start");
        }
        Console.WriteLine($"> {text}");
        assistant.HandleUtterance(text);
        foreach (var (seconds, utterance) in scheduled)
            Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds));
                Console.WriteLine($"> (after {seconds} s) {utterance}");
                assistant.HandleUtterance(utterance);
                Interlocked.Decrement(ref scheduledLeft);
                if (!assistant.IsWorking) done.Set();
            });

        if (!done.Wait(TimeSpan.FromMinutes(15)))
        {
            Logger.Warn("--text: turn did not finish within 15 minutes");
            assistant.Interrupt(sayStopped: false);
        }
        speech.WaitUntilDone(TimeSpan.FromMinutes(2));
        WindowFocus.LastFrontTask?.Wait(TimeSpan.FromSeconds(16)); // a launched program's window coming to the front
        Thread.Sleep(800); // let the final chime play
        return 0;
    }

    static int TestStt(string wavFile)
    {
        if (!File.Exists(wavFile)) { Console.WriteLine("Usage: Pomoshnik.exe --test-stt <wavfile>"); return 1; }
        var settings = Settings.Load();
        var key = settings.GetElevenLabsKey();
        if (key == null) { Console.WriteLine(ElevenLabsStt.NoKeyLine); return 1; }
        try
        {
            var text = ElevenLabsStt.TranscribeAsync(File.ReadAllBytes(wavFile), key, settings.SttModel,
                settings.SttLanguage, CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine(text.Length > 0 ? text : Assistant.NotHeardLine);
            return 0;
        }
        catch (ElevenLabsStt.SttException ex)
        {
            Logger.Error("--test-stt failed", ex);
            Console.WriteLine(ex.SpokenMessage);
            Console.WriteLine("(" + ex.Message + ")");
            return 1;
        }
    }

    /// <summary>
    /// This is a GUI-subsystem exe. When started from a console without redirection, attach to that console
    /// so Console.WriteLine is visible; when stdout is redirected (installer, scripts) it already works.
    /// </summary>
    static void AttachToParentConsole()
    {
        var handle = GetStdHandle(-11);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) AttachConsole(-1);
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
    }

    [DllImport("kernel32.dll")] static extern bool AttachConsole(int processId);
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int stdHandle);
}
