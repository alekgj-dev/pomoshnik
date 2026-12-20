using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Pomoshnik;

/// <summary>
/// Hidden developer and helper self-checks that need no agent turn (no Claude usage):
///   --test-reader [posts]        the Facebook reader on the agent's Chrome: diagnostics and what it would say
///   --test-tool &lt;name&gt; [json]    one in-app MCP tool over its real HTTP endpoint
///   --test-browser               background mode: Chrome start and tabs without taking focus, YouTube playback
///                                in a background and in a minimized window, audio ducking of Chrome's sound
///   --test-safety-suite          offline safety checks: Utterances.IsYes, PermissionGate, ProfileSetter
/// Nothing is spoken aloud. Chrome is left running, as in the tray app.
/// </summary>
static class TestHooks
{
    public static int Reader(int posts)
    {
        using var speech = new Speech(echoToConsole: false, silent: true);
        var browser = new BrowserHost();
        var reader = new FacebookReader(speech, browser) { Echo = line => Console.WriteLine("SAY: " + line) };
        Console.WriteLine($"page script: {PageScripts.FilePath("facebook")}");
        var watch = Stopwatch.StartNew();
        var problem = reader.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine($"start: {watch.ElapsedMilliseconds} ms, diagnostics {reader.LastDiagnostics}");
        if (problem != null)
        {
            Console.WriteLine("START FAILED (this is what Claude would be told):");
            Console.WriteLine(problem.Length > 1500 ? problem[..1500] + "…" : problem);
            return 2;
        }
        for (int i = 1; i < posts; i++) Step(reader, +1, "next");
        Console.WriteLine("--- tap (next)");
        Step(reader, +1, "next");
        Console.WriteLine("--- double tap (previous)");
        Step(reader, -1, "previous");
        Console.WriteLine("--- context line Claude would get for this post:");
        Console.WriteLine(reader.CurrentPostContext());

        var image = reader.CaptureImageAsync(CancellationToken.None).GetAwaiter().GetResult();
        var imageBlock = image.Content.OfType<JsonObject>().FirstOrDefault(c => c["type"]?.ToString() == "image");
        Console.WriteLine($"--- facebook_post_image: {(imageBlock != null ? $"PNG {Convert.FromBase64String(imageBlock["data"]!.ToString()).Length} bytes" : "no image")}; " +
                          image.Content.OfType<JsonObject>().FirstOrDefault(c => c["type"]?.ToString() == "text")?["text"]);
        if (imageBlock != null && Environment.GetEnvironmentVariable("POMOSHNIK_TEST_IMAGE") is { Length: > 0 } file)
            File.WriteAllBytes(file, Convert.FromBase64String(imageBlock["data"]!.ToString()));
        reader.Stop(announce: true);
        return 0;
    }

    static void Step(FacebookReader reader, int step, string name)
    {
        var watch = Stopwatch.StartNew();
        var line = reader.MoveAsync(step).GetAwaiter().GetResult();
        Console.WriteLine($"({name}: {watch.ElapsedMilliseconds} ms{(line.Length == 0 ? ", nothing" : "")})");
    }

    public static int Tool(string name, string json)
    {
        if (name.Length == 0) { Console.WriteLine("Usage: Pomoshnik.exe --test-tool <name> [json arguments]"); return 1; }
        using var speech = new Speech(echoToConsole: true, silent: true);
        var browser = new BrowserHost();
        var reader = new FacebookReader(speech, browser);
        var readingQueue = new ReadingQueue(speech);
        var settingsController = new SettingsController(Settings.Load(), speech);
        using var server = new McpHttpServer(AppTools.Create(browser, reader, new YouTubePlayer(browser), readingQueue, settingsController, () => { }));
        server.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.Token);
        JsonNode? Post(JsonObject message)
        {
            using var content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = http.PostAsync(server.Url, content).GetAwaiter().GetResult();
            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            return body.Length > 0 ? JsonNode.Parse(body) : null;
        }

        var init = Post(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "initialize",
            ["params"] = new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" } },
        });
        Console.WriteLine($"initialize: {init?["result"]?["serverInfo"]?.ToJsonString()} protocol {init?["result"]?["protocolVersion"]}");
        Post(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
        var list = Post(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/list" });
        Console.WriteLine("tools: " + string.Join(", ", (list?["result"]?["tools"] as JsonArray ?? new JsonArray()).Select(t => t?["name"]?.ToString())));

        var watch = Stopwatch.StartNew();
        var call = Post(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 3, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = name, ["arguments"] = JsonNode.Parse(json) },
        });
        Console.WriteLine($"{name} ({watch.ElapsedMilliseconds} ms, isError={call?["result"]?["isError"]}):");
        foreach (var block in call?["result"]?["content"] as JsonArray ?? new JsonArray())
            Console.WriteLine(block?["type"]?.ToString() == "text" ? block["text"] : $"[{block?["type"]} {block?["data"]?.ToString().Length} base64 chars]");
        if (call?["error"] != null) Console.WriteLine("error: " + call["error"]!.ToJsonString());
        return 0;
    }

    public static int Browser()
    {
        var browser = new BrowserHost();
        var before = WindowFocus.Foreground();
        Console.WriteLine($"foreground before: «{WindowFocus.Title(before)}»; agent Chrome running: {browser.IsRunning}");
        browser.EnsureRunning();
        Thread.Sleep(2500);
        var pid = browser.BrowserProcessId();
        Console.WriteLine($"after Chrome start: foreground «{WindowFocus.Title(WindowFocus.Foreground())}» " +
                          $"(changed: {WindowFocus.Foreground() != before}); agent Chrome browser pid {pid}");
        Console.WriteLine("chrome browser processes (one per user-data-dir): " + string.Join(" | ", ChromeInstances()));

        // Quiet test: YouTube's own stored player volume at 5 % (Chrome's audio session stays at 100 %, so ducking
        // is still measured on the real session).
        var prep = browser.OpenTab("https://www.youtube.com/");
        Thread.Sleep(4000);
        browser.EvaluateAsync(prep, "localStorage.setItem('yt-player-volume', JSON.stringify({data: JSON.stringify({volume: 5, muted: false}), " +
                                    "expiration: Date.now() + 864e5, creation: Date.now()})), true", TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Console.WriteLine($"foreground after a background tab: «{WindowFocus.Title(WindowFocus.Foreground())}» (changed: {WindowFocus.Foreground() != before})");

        var youtube = new YouTubePlayer(browser);
        var watch = Stopwatch.StartNew();
        var result = youtube.PlayAsync("Тоше Проески", 1, CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine($"youtube_play ({watch.ElapsedMilliseconds} ms, isError={result.IsError}): {Text(result)}");
        Console.WriteLine($"foreground after youtube_play: «{WindowFocus.Title(WindowFocus.Foreground())}» (changed: {WindowFocus.Foreground() != before})");

        Thread.Sleep(8000);
        Console.WriteLine("after 8 s in the background: " + Text(youtube.ControlAsync("status", CancellationToken.None).GetAwaiter().GetResult()));

        var window = WindowFocus.FindAgentChromeWindow(pid, "");
        WindowFocus.MinimizeWithoutFocus(window);
        Thread.Sleep(8000);
        Console.WriteLine("after 8 s minimized: " + Text(youtube.ControlAsync("status", CancellationToken.None).GetAwaiter().GetResult()));

        // Starting a new video while the window is minimized ("друга": the cached second result).
        watch.Restart();
        result = youtube.PlayAsync("Тоше Проески", 2, CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine($"youtube_play pick 2 while minimized ({watch.ElapsedMilliseconds} ms, isError={result.IsError}): {Text(result).Split('\n')[0]}");
        Console.WriteLine($"foreground after that: «{WindowFocus.Title(WindowFocus.Foreground())}» (changed: {WindowFocus.Foreground() != before})");

        bool active = false;
        using (var ducker = new AudioDucker(() => active, 15))
        {
            Console.WriteLine("sessions: " + AudioDucker.DescribeSessions());
            active = true;
            ducker.DuckNow();
            Thread.Sleep(1200);
            Console.WriteLine("recording (ducked): " + AudioDucker.DescribeSessions());
            active = false;
            Thread.Sleep(2500);
            Console.WriteLine("1 s after recording/speech ended (restored): " + AudioDucker.DescribeSessions());
        }
        Console.WriteLine($"foreground at the end: «{WindowFocus.Title(WindowFocus.Foreground())}» (changed: {WindowFocus.Foreground() != before})");
        youtube.ControlAsync("pause", CancellationToken.None).GetAwaiter().GetResult();
        return 0;
    }

    /// <summary>
    /// --test-browser-race: Chrome start serialization, offline. A fake launcher stands in for chrome.exe (Chrome is
    /// never started) and a throwaway profile folder in %TEMP% for the real one. Two BrowserHost objects stand for
    /// the tray app and --open-browser-profile starting together (the named mutex is per thread, so threads in one
    /// process contend exactly like two processes). Exit 0 if every scenario passes.
    /// </summary>
    public static int BrowserRace()
    {
        var profile = Path.Combine(Path.GetTempPath(), "pomoshnik-race-" + Guid.NewGuid().ToString("N")[..8]);
        Environment.SetEnvironmentVariable("POMOSHNIK_CHROME_PROFILE", profile);
        bool allOk = true;
        void Check(bool ok, string what) { allOk &= ok; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); }
        try
        {
            // 1. Four concurrent callers in two "processes": one launch, both agree on the port.
            int launches = 0;
            DateTime? upAt = null;
            var hooks = new BrowserHost.Hooks
            {
                FindChrome = () => "fake-chrome.exe",
                Launch = (_, args) => { Interlocked.Increment(ref launches); upAt = DateTime.Now.AddMilliseconds(700); Console.WriteLine("  fake launch: " + string.Join(' ', args.Take(2))); return null; },
                IsAlive = _ => upAt is { } t && DateTime.Now >= t,
                ProfileBrowserProcesses = () => Array.Empty<int>(),
                Kill = _ => throw new InvalidOperationException("nothing to kill"),
                StartTimeout = TimeSpan.FromSeconds(3),
                RestoreFocus = false,
            };
            var tray = new BrowserHost(hooks);
            var helper = new BrowserHost(hooks);
            Check(tray.Port == helper.Port, $"both processes chose the same port ({tray.Port} / {helper.Port})");
            var calls = new[]
            {
                Task.Run(() => tray.EnsureRunning()), Task.Run(() => tray.EnsureRunning()),
                Task.Run(() => helper.EnsureRunning(new[] { "https://mail.google.com/" })), Task.Run(() => helper.EnsureRunning()),
            };
            Task.WaitAll(calls);
            Check(launches == 1, $"4 concurrent EnsureRunning calls -> {launches} launch(es)");
            Check(calls.Count(c => c.Result) == 1, $"exactly one caller reports that it started Chrome ({calls.Count(c => c.Result)})");

            // 2. The first launch never opens the port (handed off, stuck): one retry, then up.
            launches = 0; upAt = null;
            var retry = new BrowserHost(new BrowserHost.Hooks
            {
                FindChrome = hooks.FindChrome, ProfileBrowserProcesses = hooks.ProfileBrowserProcesses, Kill = hooks.Kill,
                Launch = (_, _) => { if (Interlocked.Increment(ref launches) == 2) upAt = DateTime.Now.AddMilliseconds(300); return null; },
                IsAlive = hooks.IsAlive, StartTimeout = TimeSpan.FromSeconds(1.5), RestoreFocus = false,
            });
            bool started = retry.EnsureRunning();
            Check(started && launches == 2, $"failed first launch is retried once ({launches} launches, started={started})");

            // 3. Never opens the port: BrowserException after exactly two launches.
            launches = 0; upAt = null;
            var dead = new BrowserHost(new BrowserHost.Hooks
            {
                FindChrome = hooks.FindChrome, ProfileBrowserProcesses = hooks.ProfileBrowserProcesses, Kill = hooks.Kill,
                Launch = (_, _) => { Interlocked.Increment(ref launches); return null; },
                IsAlive = _ => false, StartTimeout = TimeSpan.FromSeconds(1), RestoreFocus = false,
            });
            try { dead.EnsureRunning(); Check(false, "no exception when Chrome never starts"); }
            catch (BrowserHost.BrowserException ex) { Check(launches == 2, $"gives up after {launches} launches: {ex.Message}"); }

            // 4. A stray Chrome on the profile without our port is stopped before the launch.
            launches = 0; upAt = null;
            var killed = new List<int>();
            var strays = new List<int> { 4242 };
            var stray = new BrowserHost(new BrowserHost.Hooks
            {
                FindChrome = hooks.FindChrome, ProfileBrowserProcesses = () => strays.ToArray(),
                Kill = pid => { killed.Add(pid); strays.Remove(pid); },
                Launch = (_, _) => { Interlocked.Increment(ref launches); upAt = DateTime.Now.AddMilliseconds(200); return null; },
                IsAlive = hooks.IsAlive, StartTimeout = TimeSpan.FromSeconds(2), RestoreFocus = false,
            });
            stray.EnsureRunning();
            Check(killed.SequenceEqual(new[] { 4242 }) && launches == 1, $"stray profile Chrome stopped first (killed {string.Join(",", killed)}, {launches} launch)");
        }
        finally
        {
            try { Directory.Delete(profile, recursive: true); } catch { }
        }
        return allOk ? 0 : 1;
    }

    /// <summary>--test-weather [place] [day]: the weather tool's HTTP part against Open-Meteo (no agent, no speech).</summary>
    public static int WeatherTool(string place, string day)
    {
        var watch = Stopwatch.StartNew();
        var result = Weather.GetAsync(place, day, CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine($"weather({place}, {day}) {watch.ElapsedMilliseconds} ms, isError={result.IsError}");
        Console.WriteLine(Text(result));
        return result.IsError ? 2 : 0;
    }

    /// <summary>--test-narration: the narration phrase for sample tool calls (ToolRules.Narrations).</summary>
    public static int Narration()
    {
        foreach (var (tool, json) in new[]
        {
            ("WebSearch", "{}"), ("WebFetch", "{}"), ("mcp__pomoshnik__weather", "{}"), ("mcp__pomoshnik__youtube_play", "{}"),
            ("mcp__pomoshnik__facebook_reader_start", "{}"), ("mcp__claude_ai_Gmail__search_threads", "{}"),
            ("mcp__claude_ai_Google_Calendar__list_events", "{}"), ("mcp__browser__browser_navigate", "{}"),
            ("mcp__browser__browser_tabs", "{\"action\":\"new\",\"url\":\"https://x\"}"), ("mcp__browser__browser_tabs", "{\"action\":\"list\"}"),
            ("mcp__desktop__App", "{}"), ("mcp__desktop__Shortcut", "{}"), ("mcp__pomoshnik__find_contact", "{}"),
        })
            Console.WriteLine($"{tool} {json} -> {ToolRules.NarrationFor(tool, JsonNode.Parse(json) as JsonObject) ?? "(nothing)"}");
        return 0;
    }

    /// <summary>--test-fast "&lt;utterance&gt;": the parsed fast command and what it would do. Nothing is executed.</summary>
    public static int Fast(string utterance)
    {
        if (utterance.Trim().Length == 0) { Console.WriteLine("Usage: Pomoshnik.exe --test-fast \"<utterance>\""); return 1; }
        var watch = Stopwatch.StartNew();
        var command = FastCommands.Parse(utterance);
        Console.WriteLine($"normalized: «{FastCommands.Normalize(utterance)}»");
        Console.WriteLine($"intent:     {FastCommands.Describe(command)} ({watch.ElapsedMilliseconds} ms)");
        if (command != null) Console.WriteLine($"plan:       {FastCommands.Plan(command)} (not executed)");
        if (!Settings.Load().FastCommands) Console.WriteLine("note: fastCommands is false in settings.json, so everything goes to Claude");
        return 0;
    }

    /// <summary>
    /// --test-fast-suite: table-driven check of the fast command patterns (exit 1 on a failure). Expected values are
    /// FastCommands.Describe strings; "claude" = not a fast command. Open-program cases use the alias table only, so
    /// the result does not depend on what is installed (except the Start Menu negatives, which must never match).
    /// </summary>
    public static int FastSuite()
    {
        var cases = new (string Utterance, string Expected)[]
        {
            // Open a program (alias table; Cyrillic, Latin-transliterated and English; clitics and politeness words).
            ("отвори File Explorer", "open_app:File Explorer"),
            ("Open file explorer.", "open_app:File Explorer"),
            ("Отвори го истражувачот", "open_app:File Explorer"),
            ("отвори ги папките", "open_app:File Explorer"),
            ("Отвори го калкулаторот.", "open_app:калкулаторот"),
            ("otvori go kalkulatorot", "open_app:калкулаторот"),
            ("вклучи го дигитронот", "open_app:калкулаторот"),
            ("open notepad", "open_app:Notepad"),
            ("отвори бележник", "open_app:Notepad"),
            ("отвори Word", "open_app:Word"),
            ("Отвори го Вордот, те молам.", "open_app:Word"),
            ("start excel", "open_app:Excel"),
            ("отвори Пауерпоинт", "open_app:PowerPoint"),
            ("отвори Гугл Хром", "open_app:Chrome"),
            ("open Google Chrome", "open_app:Chrome"),
            ("отвори Вајбер", "open_app:Viber"),
            ("отвори ми Скајп", "open_app:Skype"),
            ("вклучи Тимс", "open_app:Teams"),
            ("отвори WhatsApp", "open_app:WhatsApp"),
            ("пушти Spotify", "open_app:Spotify"),
            ("отвори ги поставките", "open_app:поставките"),
            ("open settings", "open_app:поставките"),
            ("отвори Control Panel", "open_app:Control Panel"),
            ("можеш ли да го отвориш калкулаторот", "open_app:калкулаторот"),
            ("сакам да ми го вклучиш File Explorer-от", "open_app:File Explorer"),
            ("отвори GoFile Explorer", "open_app:File Explorer"),
            ("отвори го Word-от", "open_app:Word"),
            // Time and date.
            ("Колку е часот?", "time"),
            ("kolku e chasot", "time"),
            ("Кажи ми колку е часот.", "time"),
            ("What time is it?", "time"),
            ("Кој ден е денес?", "date"),
            ("кој датум е", "date"),
            ("What's the date today?", "date"),
            // Weather (bare forms; place after во/за, else his city).
            ("Какво е времето?", "weather:place=-|day=today"),
            ("Какво ќе биде времето утре?", "weather:place=-|day=утре"),
            ("Времето во Битола.", "weather:place=Битола|day=today"),
            ("временска прогноза", "weather:place=-|day=today"),
            ("Дали ќе врне утре?", "weather:place=-|day=утре|rain"),
            ("какво ќе биде времето во сабота", "weather:place=-|day=сабота"),
            ("временска прогноза за Охрид за утре", "weather:place=Охрид|day=утре"),
            ("какво ќе биде времето утре во Струмица", "weather:place=Струмица|day=утре"),
            ("What's the weather tomorrow?", "weather:place=-|day=утре"),
            ("what's the weather in London", "weather:place=London|day=today"),
            ("kakvo e vremeto", "weather:place=-|day=today"),
            // Media (executed only when a YouTube tab exists).
            ("пауза", "media:pause"),
            ("Паузирај ја музиката.", "media:pause"),
            ("стоп музика", "media:pause"),
            ("пушти", "media:play"),
            ("следната песна", "media:next"),
            ("погласно", "media:volume_up"),
            ("малку потивко", "media:volume_down"),
            ("што свири", "media:status"),
            ("премотај напред", "media:forward"),
            // Orientation, help, clipboard and voice settings.
            ("каде сум", "where_am_i"),
            ("помош", "help"),
            ("што ми е копирано", "read_clipboard"),
            ("зборувај побрзо", "voice:faster"),
            ("Зборови по брзо", "voice:faster"),
            ("зборувај поспоро", "voice:slower"),
            ("подлабок глас", "voice:deeper"),
            ("врати како што беше", "voice:undo"),
            ("нека NVDA зборува побрзо", "voice:nvda_faster"),
            ("врати го стандардниот глас", "voice:reset_voice"),
            // Silence.
            ("доста", "silence"),
            ("Тишина!", "silence"),
            ("замолчи", "silence"),
            ("Стоп.", "silence"),
            ("stop", "silence"),
            // Must go to Claude: extra content, compound requests, ambiguous words, websites, shells.
            ("отвори го последниот мејл", "claude"),
            ("отвори го мејлот од Марија", "claude"),
            ("пушти ја песната Мајко од Тоше", "claude"),
            ("пушти Тоше Проески", "claude"),
            ("какво е времето во Њујорк и дали да земам чадор", "claude"),
            ("отвори нов документ во Word и напиши писмо до Марија", "claude"),
            ("отвори File Explorer и оди во Downloads", "claude"),
            ("Кој е градоначалник на Битола?", "claude"),
            ("колку е часот во Њујорк", "claude"),
            ("следна", "claude"),
            ("продолжи", "claude"),
            ("отвори Фејсбук", "claude"),
            ("отвори YouTube", "claude"),
            ("отвори command prompt", "claude"),
            ("отвори PowerShell", "claude"),
            ("open registry editor", "claude"),
            ("вклучи го радиото", "claude"),
            ("какво ќе биде времето за недела", "claude"),
            ("какво ќе биде времето утре и задутре", "claude"),
            ("прочитај ми ги пораките", "claude"),
            ("отвори", "claude"),
        };
        int failed = 0;
        foreach (var (utterance, expected) in cases)
        {
            var actual = FastCommands.Describe(FastCommands.Parse(utterance));
            bool ok = actual == expected;
            if (!ok) failed++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  «{utterance}» -> {actual}{(ok ? "" : $"   (expected {expected})")}");
        }
        Console.WriteLine($"{cases.Length - failed} of {cases.Length} passed");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// --test-find "&lt;query&gt;" [after] [before] [--cold]: find_documents with each engine (combined, own cache, Windows
    /// index), the timing of each, and the text Claude would get. --cold deletes the document cache first.
    /// </summary>
    public static int Find(List<string> args)
    {
        bool cold = args.Remove("--cold");
        if (args.Count == 0 || args[0].Trim().Length == 0) { Console.WriteLine("Usage: Pomoshnik.exe --test-find \"<query>\" [yyyy-MM-dd after] [yyyy-MM-dd before] [--cold]"); return 1; }
        var after = args.Count > 1 && DateTime.TryParse(args[1], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var a) ? a : (DateTime?)null;
        var before = args.Count > 2 && DateTime.TryParse(args[2], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var b) ? b : (DateTime?)null;
        if (cold) DocumentIndex.ResetForTest();
        Console.WriteLine($"scope: {string.Join(" | ", DocumentScope.Roots.Select(r => $"{r.Name} = {r.Path}"))}");
        DocumentIndex.FindResult? combined = null;
        foreach (var engine in new[] { DocumentIndex.Engines.Both, DocumentIndex.Engines.Cache, DocumentIndex.Engines.Index })
        {
            var r = DocumentIndex.Find(args[0], after, before, "any", engine);
            combined ??= r;
            PrintFind(engine, r);
        }
        Console.WriteLine("--- find_documents result for Claude:");
        Console.WriteLine(DocumentIndex.Format(combined!, after, before));
        return 0;
    }

    static void PrintFind(DocumentIndex.Engines engine, DocumentIndex.FindResult r)
    {
        Console.WriteLine($"=== {engine}: {r.TotalMs} ms total (cache phase {r.CacheMs} ms, index {r.IndexMs} ms: {r.IndexStatus}, {r.IndexHits} index hits), " +
                          $"cold={r.Cold}, read now {r.Extracted}, {r.Documents} documents, {r.Pending} unread{(r.Note != null ? " | " + r.Note : "")}");
        Console.WriteLine($"    terms: {r.Terms}; phases: {r.Phases}");
        foreach (var h in r.Hits)
            Console.WriteLine($"  {h.Score,6:0.00} [{h.Engines}] {h.Name} | {h.Place} | {h.Modified:yyyy-MM-dd} | {h.Snippet}");
    }

    /// <summary>
    /// --test-find-suite [--cold]: the find_documents test table (queries for the test documents spread over this
    /// computer, see the manifest in the scratchpad). Per engine: hit@1 and hit@3 and the time of each query; also the
    /// cold first query (with --cold: the cache deleted first) and the time until everything is read. Exit 1 if the
    /// combined engine misses a top-3 hit or returns the excluded document.
    /// </summary>
    public static int FindSuite(List<string> args)
    {
        var today = DateTime.Today;
        var cases = new (string Query, DateTime? After, DateTime? Before, string? Expected)[]
        {
            ("договорот со Марко за станот", null, null, "Документ1.docx"),
            ("фактурата за струја", null, null, "Faktura_0423.pdf"),
            ("осигурување од минатата недела", today.AddDays(-10), today, "Полиса за осигурување на возило.docx"),
            ("рецепт за ајвар", null, null, "Рецепт за ајвар.docx"),
            ("my CV", null, null, "CV Aleksandar.docx"),
            ("наодот од докторот", null, null, "Наод од лекар.pdf"),
            ("dogovor marko", null, null, "Документ1.docx"),
            ("тајната шифра за сефот", null, null, null),
            ("понудата за изолација на фасадата", null, null, "Понуда за изолација.pdf"),
            ("договорот за работа", null, null, "Договор за работа.docx"),
            ("записникот од состанокот", null, null, "Записник од состанок.docx"),
            ("листата за пазар", null, null, "Листа за пазар.md"),
            ("белешката за Телеком и интернетот", null, null, "Да не заборавам.txt"),
            ("собранието на станарите", null, null, "pokana_stanari.docx"),
            ("билетот за Виена", null, null, "Booking confirmation.pdf"),
            ("осигурување на домот", null, null, "Осигурување на дом.pdf"),
            ("писмото до банката", null, null, "Барање до Комерцијална банка.rtf"),
            ("рецепт за пита со праз", null, null, "Пита со праз.odt"),
            ("сметката од ЕВН", null, null, "Faktura_0423.pdf"),
            ("contract Marko Petrovski", null, null, "Документ1.docx"),
        };
        const string Excluded = "тајно.docx";

        if (args.Contains("--cold"))
        {
            DocumentIndex.ResetForTest();
            Console.WriteLine("cold: document cache deleted");
        }
        var first = DocumentIndex.Find(cases[0].Query, cases[0].After, cases[0].Before, "any");
        Console.WriteLine($"FIRST QUERY (cold={first.Cold}) «{cases[0].Query}»: {first.TotalMs} ms, top: {first.Hits.FirstOrDefault()?.Name ?? "-"}" +
                          $"{(first.Note != null ? " | " + first.Note : "")}");
        var idle = Stopwatch.StartNew();
        bool finished = DocumentIndex.WaitUntilIdle(TimeSpan.FromMinutes(20));
        var stats = DocumentIndex.Stats();
        Console.WriteLine($"background indexing {(finished ? "finished" : "NOT finished")} {idle.ElapsedMilliseconds} ms later: {stats.Total} documents, {stats.Pending} unread");

        bool ok = true;
        var summary = new List<string>();
        foreach (var engine in new[] { DocumentIndex.Engines.Both, DocumentIndex.Engines.Cache, DocumentIndex.Engines.Index })
        {
            int hit1 = 0, hit3 = 0;
            var times = new List<long>();
            Console.WriteLine($"=== engine {engine}");
            foreach (var (query, after, before, expected) in cases)
            {
                var r = DocumentIndex.Find(query, after, before, "any", engine);
                times.Add(r.TotalMs);
                var names = r.Hits.Select(h => h.Name).ToList();
                bool leaked = names.Any(n => n.Equals(Excluded, StringComparison.OrdinalIgnoreCase));
                bool at1, at3;
                if (expected == null) { at1 = at3 = !leaked; }
                else
                {
                    at1 = names.Count > 0 && names[0].Equals(expected, StringComparison.OrdinalIgnoreCase);
                    at3 = names.Take(3).Any(n => n.Equals(expected, StringComparison.OrdinalIgnoreCase));
                }
                if (at1) hit1++;
                if (at3) hit3++;
                if (engine == DocumentIndex.Engines.Both && (!at3 || leaked)) ok = false;
                Console.WriteLine($"{(at1 ? "HIT1" : at3 ? "HIT3" : "MISS")} {r.TotalMs,5} ms «{query}»{(after != null ? $" [{after:MM-dd}..{before:MM-dd}]" : "")} -> " +
                                  $"{string.Join(" ; ", r.Hits.Take(3).Select(h => $"{h.Name} ({h.Score:0.0}, {h.Engines})"))}" +
                                  $"{(expected == null ? "   (expected: nothing from the excluded folder)" : at1 ? "" : $"   (expected {expected})")}" +
                                  $"{(engine != DocumentIndex.Engines.Cache ? $"   [index: {r.IndexStatus}, {r.IndexMs} ms, {r.IndexHits} hits]" : "")}");
            }
            times.Sort();
            summary.Add($"{engine,-6} hit@1 {hit1}/{cases.Length}  hit@3 {hit3}/{cases.Length}  median {times[times.Count / 2]} ms  max {times[^1]} ms");
        }
        Console.WriteLine("=== summary");
        summary.ForEach(Console.WriteLine);
        return ok ? 0 : 1;
    }

    /// <summary>--test-webfetch &lt;url&gt;…: the app's WebFetch decision for each URL.</summary>
    public static int WebFetch(IEnumerable<string> urls)
    {
        foreach (var url in urls)
        {
            var d = PermissionGate.CheckWebFetch(new JsonObject { ["url"] = url, ["prompt"] = "test" });
            Console.WriteLine($"{d.Verdict,-5} {url}");
        }
        return 0;
    }

    /// <summary>--test-sentences "&lt;text&gt;": feeds the text in small pieces, as streaming does, and prints each spoken chunk.</summary>
    public static int SentenceChunks(string text)
    {
        var buffer = new StringBuilder();
        int spoken = 0;
        for (int i = 0; i < text.Length; i += 3)
        {
            buffer.Append(text.AsSpan(i, Math.Min(3, text.Length - i)));
            int end = Sentences.LastCompleteEnd(buffer.ToString(), spoken);
            if (end > spoken) { Console.WriteLine($"[stream] {buffer.ToString(spoken, end - spoken).Trim()}"); spoken = end; }
        }
        if (spoken < buffer.Length) Console.WriteLine($"[block end] {buffer.ToString(spoken, buffer.Length - spoken).Trim()}");
        return 0;
    }

    /// <summary>
    /// --test-safety-suite: offline checks of Utterances.IsYes (including Macedonian subjunctive negatives),
    /// PermissionGate rules (array shortcuts, shell escapes, draft deletion, voice settings, browser snapshot refs),
    /// and ProfileSetter comment preservation. Never launches Chrome. Exit 0 if all pass, 1 otherwise.
    /// </summary>
    public static int SafetySuite()
    {
        int failed = 0;
        int total = 0;
        void Check(bool ok, string label, string detail = "")
        {
            total++;
            if (!ok) failed++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {label}{(detail.Length > 0 ? $"  ({detail})" : "")}");
        }

        // 1. Utterances.IsYes positives.
        foreach (var phrase in new[] { "да", "да, може", "во ред, испрати", "да те молам", "океј", "yes" })
            Check(Utterances.IsYes(phrase), $"IsYes positive: «{phrase}»");

        // 2. Utterances.IsYes Macedonian subjunctive negatives (must NEVER confirm).
        foreach (var phrase in new[]
        {
            "смени го времето да биде 6",
            "треба да додадеш поздрав",
            "сакам да сменам наслов",
            "почекај да проверам",
            "промени го, може во 6",
            "не, смени да биде 5",
        })
            Check(!Utterances.IsYes(phrase), $"IsYes negative: «{phrase}»");

        // 3. PermissionGate.Decide checks (throwaway temp profile + offline hooks so Chrome is never launched or touched).
        var previousProfile = Environment.GetEnvironmentVariable("POMOSHNIK_CHROME_PROFILE");
        var tempProfile = Path.Combine(Path.GetTempPath(), "pomoshnik-safety-" + Guid.NewGuid().ToString("N")[..8]);
        Environment.SetEnvironmentVariable("POMOSHNIK_CHROME_PROFILE", tempProfile);
        try
        {
            var browser = new BrowserHost(new BrowserHost.Hooks
            {
                FindChrome = () => null,
                IsAlive = _ => false,
                ProfileBrowserProcesses = () => Array.Empty<int>(),
                RestoreFocus = false,
            });
            var gate = new PermissionGate(browser);

            JsonObject Parse(string json) => (JsonObject)JsonNode.Parse(json)!;

            var dWinR = gate.Decide("mcp__desktop__Shortcut", Parse("""{"shortcut":["win","r"]}"""));
            Check(dWinR.Verdict == PermissionGate.Verdict.Deny, "Shortcut [win,r] -> Deny", $"got {dWinR.Verdict}");

            var dCtrlEnter = gate.Decide("mcp__desktop__Shortcut", Parse("""{"shortcut":["ctrl","enter"]}"""));
            Check(dCtrlEnter.Verdict == PermissionGate.Verdict.Ask, "Shortcut [ctrl,enter] -> Ask", $"got {dCtrlEnter.Verdict}");

            var dTypeCmd = gate.Decide("mcp__desktop__Type", Parse("""{"text":"cmd /c whoami","press_enter":true}"""));
            Check(dTypeCmd.Verdict == PermissionGate.Verdict.Deny, "Type cmd /c whoami + Enter -> Deny", $"got {dTypeCmd.Verdict}");

            var dAppCmd = gate.Decide("mcp__desktop__App", Parse("""{"name":"C:\\Windows\\System32\\cmd.exe","mode":"launch"}"""));
            Check(dAppCmd.Verdict == PermissionGate.Verdict.Deny, "App C:\\Windows\\System32\\cmd.exe -> Deny", $"got {dAppCmd.Verdict}");

            var dDelDraft = gate.Decide("mcp__claude_ai_Gmail__delete_draft", Parse("""{"id":"123"}"""));
            Check(dDelDraft.Verdict == PermissionGate.Verdict.Ask, "Gmail delete_draft -> Ask", $"got {dDelDraft.Verdict}");

            var dSettingSafe = gate.Decide("mcp__pomoshnik__change_setting", Parse("""{"action":"set","key":"assistantRateOffset","value":"+10"}"""));
            Check(dSettingSafe.Verdict == PermissionGate.Verdict.Allow, "change_setting assistantRateOffset -> Allow", $"got {dSettingSafe.Verdict}");

            var dSettingRisky = gate.Decide("mcp__pomoshnik__change_setting", Parse("""{"action":"set","key":"model","value":"opus"}"""));
            Check(dSettingRisky.Verdict == PermissionGate.Verdict.Ask, "change_setting model -> Ask", $"got {dSettingRisky.Verdict}");

            var dContact = gate.Decide("mcp__pomoshnik__change_setting", Parse("""{"action":"add_contact","name":"Петар","emails":["petar@example.com"]}"""));
            bool contactOk = dContact.Verdict == PermissionGate.Verdict.Ask &&
                             dContact.Summary.Contains(" ет ", StringComparison.Ordinal) &&
                             dContact.Summary.Contains(" точка ", StringComparison.Ordinal);
            Check(contactOk, "change_setting add_contact -> Ask with spoken email", $"verdict={dContact.Verdict}, summary=«{dContact.Summary}»");

            var dSettingForbidden = gate.Decide("mcp__pomoshnik__change_setting", Parse("""{"action":"set","key":"elevenLabsKey","value":"sk_123"}"""));
            Check(dSettingForbidden.Verdict == PermissionGate.Verdict.Deny, "change_setting elevenLabsKey -> Deny", $"got {dSettingForbidden.Verdict}");

            gate.RememberToolResult("mcp__browser__browser_snapshot", "- button \"Испрати порака\" [ref=e42]");
            var dClickRef = gate.Decide("mcp__browser__browser_click", Parse("""{"element":"копчето","ref":"e42"}"""));
            bool clickOk = dClickRef.Verdict == PermissionGate.Verdict.Ask &&
                           dClickRef.Summary.Contains("Испрати порака", StringComparison.Ordinal);
            Check(clickOk, "browser_click vague element + risky snapshot ref -> Ask", $"verdict={dClickRef.Verdict}, summary=«{dClickRef.Summary}»");
        }
        finally
        {
            Environment.SetEnvironmentVariable("POMOSHNIK_CHROME_PROFILE", previousProfile);
            try { if (Directory.Exists(tempProfile)) Directory.Delete(tempProfile, recursive: true); } catch { }
        }

        // 4. ProfileSetter.SetField comment preservation.
        const string sampleProfile = "// \"helperName\": \"Старо\"\n{\n  \"helperName\": \"\"\n}";
        var updatedProfile = ProfileSetter.SetField(sampleProfile, "helperName", "Петар");
        var lines = updatedProfile.Split('\n');
        bool commentUntouched = lines.Length >= 3 && lines[0] == "// \"helperName\": \"Старо\"";
        bool fieldUpdated = updatedProfile.Contains("  \"helperName\": \"Петар\"", StringComparison.Ordinal);
        Check(commentUntouched && fieldUpdated, "ProfileSetter.SetField preserves // comment and updates JSON field",
            updatedProfile.Replace("\n", "\\n"));

        Console.WriteLine($"{total - failed} of {total} passed");
        return failed == 0 ? 0 : 1;
    }

    static string Text(McpHttpServer.ToolResult result) =>
        string.Join(" ", result.Content.OfType<JsonObject>().Where(c => c["type"]?.ToString() == "text").Select(c => c["text"]?.ToString()));

    static IEnumerable<string> ChromeInstances()
    {
        using var searcher = new System.Management.ManagementObjectSearcher(
            "SELECT Name, ProcessId, CommandLine FROM Win32_Process WHERE Name = 'brave.exe' OR Name = 'chrome.exe'");
        foreach (var p in searcher.Get())
        {
            var cmd = p["CommandLine"] as string ?? "";
            if (cmd.Contains("--type=")) continue;
            var dir = System.Text.RegularExpressions.Regex.Match(cmd, "--user-data-dir=\"?([^\"]+?)\"?( --|$)").Groups[1].Value;
            yield return $"{p["Name"]} pid {p["ProcessId"]} profile {(dir.Length > 0 ? dir : "(his default profile)")}";
        }
    }
}
