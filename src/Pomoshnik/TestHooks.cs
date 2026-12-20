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

    /// <summary>
    /// --test-adguard [query] [seconds]: the YouTube ad guard on the real site. Sets YouTube's stored player volume to
    /// 5 % (quiet), plays the song with youtube_play, then for the given time (default 45 s, at most 60) runs the guard
    /// loop's pass every second and prints its events (real ads, if Brave Shields lets any through). Then two simulated
    /// ads (the player's ad-showing class for 2 s) check the mute/restore logic, also with a youtube_control mute before
    /// and during the ad, and that the song is never jumped. Closes the tab (and the browser if this test started it).
    /// </summary>
    public static int AdGuard(string query, int seconds)
    {
        seconds = Math.Clamp(seconds, 5, 60);
        var browser = new BrowserHost();
        bool started = browser.EnsureRunning();
        var youtube = new YouTubePlayer(browser);
        var lines = new List<string>();
        void Echo(string line) { lines.Add(line); Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] guard: {line}"); }
        JsonObject? Eval(BrowserHost.Tab t, string js) => browser.EvaluateAsync(t, js, TimeSpan.FromSeconds(4)).GetAwaiter().GetResult() as JsonObject;
        JsonObject? Status() => youtube.ControlStateAsync("status", false, CancellationToken.None).GetAwaiter().GetResult().State;
        string Short(JsonObject? s) => s == null ? "(no state)" : $"time {s["time"]:0.#} muted={s["muted"]} volume={s["volume"]} ad={s["ad"]} paused={s["paused"]}";
        const string Video = "document.querySelector('video.html5-main-video, #movie_player video, video')";
        string Live(BrowserHost.Tab t) => Eval(t, $"(() => {{ const v = {Video}; return {{ muted: v.muted, volume: Math.round(v.volume * 100), time: v.currentTime }}; }})()")?.ToJsonString() ?? "?";

        var tab = browser.OpenTab("https://www.youtube.com/");
        Thread.Sleep(3500);
        browser.EvaluateAsync(tab, "localStorage.setItem('yt-player-volume', JSON.stringify({data: JSON.stringify({volume: 5, muted: false}), " +
                                   "expiration: Date.now() + 864e5, creation: Date.now()})), true", TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        int failures = 0;
        void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {what}"); if (!ok) failures++; }
        try
        {
            var watch = Stopwatch.StartNew();
            var result = youtube.PlayAsync(query, 1, CancellationToken.None).GetAwaiter().GetResult();
            Console.WriteLine($"youtube_play ({watch.ElapsedMilliseconds} ms, isError={result.IsError}): {Text(result).Split('\n')[0]}");
            tab = browser.ListTabs().FirstOrDefault(t => t.Id == tab.Id) ?? tab;

            // Real ads: watch the guard for a while (the song plays at 5 %).
            var until = DateTime.Now.AddSeconds(Math.Max(5, seconds - 25));
            while (DateTime.Now < until)
            {
                youtube.GuardTickAsync(CancellationToken.None, Echo).GetAwaiter().GetResult();
                Thread.Sleep(1000);
            }
            var report = browser.EvaluateAsync(tab, "JSON.stringify((window.__pomoshnikAdGuard || {}).counts || null)", TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Console.WriteLine($"real-ad totals after {watch.Elapsed.TotalSeconds:0} s: {report}; status: {Short(Status())}");

            // Simulated ads (the class only: the media stays the song's, so the guard must mute and restore, never jump).
            void SimulatedAd(string label, Action? during = null)
            {
                var before = Status();
                var timeBefore = before?["time"]?.GetValue<double>() ?? 0;
                Eval(tab, "(() => { document.querySelector('#movie_player').classList.add('ad-showing'); return {}; })()");
                Thread.Sleep(700);
                var live = Live(tab);
                Console.WriteLine($"{label}: during the ad the element is {live}; status reports {Short(Status())}");
                Check(live.Contains("\"muted\":true"), $"{label}: muted during the ad");
                during?.Invoke();
                Thread.Sleep(1300);
                Eval(tab, "(() => { document.querySelector('#movie_player').classList.remove('ad-showing'); return {}; })()");
                Thread.Sleep(2500);
                youtube.GuardTickAsync(CancellationToken.None, Echo).GetAwaiter().GetResult();
                var after = Status();
                Console.WriteLine($"{label}: after the ad {Short(after)}; element {Live(tab)}");
                Check((after?["time"]?.GetValue<double>() ?? 0) - timeBefore < 15, $"{label}: the song was not jumped");
            }

            // 1. He listens unmuted: the ad is muted, then his sound (unmuted, same volume) is back.
            var s0 = Status();
            SimulatedAd("ad 1 (unmuted before)");
            var s1 = Status();
            Check(s1?["muted"]?.GetValue<bool>() == false && s1?["volume"]?.ToString() == s0?["volume"]?.ToString(), "ad 1: unmuted, volume as before");

            // 2. He muted with youtube_control before the ad: still muted after it.
            youtube.ControlStateAsync("mute", false, CancellationToken.None).GetAwaiter().GetResult();
            SimulatedAd("ad 2 (muted by him before)");
            Check(Status()?["muted"]?.GetValue<bool>() == true, "ad 2: his mute stands after the ad");

            // 3. Muted before; during the ad he says "unmute" (youtube_control mute toggles): the ad stays silent, then sound.
            SimulatedAd("ad 3 (unmute during the ad)", () =>
            {
                var r = youtube.ControlStateAsync("mute", false, CancellationToken.None).GetAwaiter().GetResult().State;
                Console.WriteLine($"  youtube_control mute during the ad -> reports {Short(r)}; element {Live(tab)}");
                Check(Live(tab).Contains("\"muted\":true"), "ad 3: the ad stays muted after his unmute");
            });
            Check(Status()?["muted"]?.GetValue<bool>() == false, "ad 3: unmuted after the ad (his choice)");

            youtube.GuardTickAsync(CancellationToken.None, Echo).GetAwaiter().GetResult();
            Console.WriteLine($"total {watch.Elapsed.TotalSeconds:0} s");
        }
        finally
        {
            browser.EvaluateAsync(tab, $"(() => {{ const v = {Video}; if (v) v.pause(); return true; }})()", TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            Console.WriteLine($"closed the tab: {browser.CloseTab(tab)}");
            if (started) { browser.CloseBrowser(); Console.WriteLine("closed the browser this test started"); }
        }
        Console.WriteLine(failures == 0 ? "ad guard: all checks passed" : $"ad guard: {failures} check(s) failed");
        return failures == 0 ? 0 : 1;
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

    /// <summary>
    /// --test-context [urls…]: how long the context line's tab part takes (ListTabs, each tab's "is it playing" CDP check,
    /// and the whole context fetch, five times). Starts the agent's Chrome (background) and opens the given URLs first.
    /// </summary>
    public static int Context(List<string> urls)
    {
        var browser = new BrowserHost();
        browser.EnsureRunning();
        foreach (var url in urls) { browser.OpenTab(url); }
        if (urls.Count > 0) Thread.Sleep(4000);
        for (int round = 1; round <= 5; round++)
        {
            var watch = Stopwatch.StartNew();
            var tabs = browser.ListTabs();
            long list = watch.ElapsedMilliseconds;
            var each = new List<string>();
            foreach (var tab in tabs.Take(8))
            {
                var w = Stopwatch.StartNew();
                var playing = browser.IsPlayingAudioAsync(tab).GetAwaiter().GetResult();
                each.Add($"{w.ElapsedMilliseconds} ms{(playing ? " (playing)" : "")} {(tab.Url.Length > 40 ? tab.Url[..40] : tab.Url)}");
            }
            watch.Restart();
            var line = Assistant.FetchTabContext(browser);
            Console.WriteLine($"round {round}: ListTabs {list} ms, {tabs.Count} tabs; whole context {watch.ElapsedMilliseconds} ms");
            foreach (var e in each) Console.WriteLine("   " + e);
            if (round == 1) Console.WriteLine("   " + line);
        }
        return 0;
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
            // Phrasings from his real log and the batch request (2nd person, «сакам да», definite endings, glued clitics).
            ("Сакам да ми го вклучиш File Explorer-от.", "open_app:File Explorer"),
            ("GoFile Explorer", "open_app:File Explorer"),
            ("гоFile Explorer", "open_app:File Explorer"),
            ("сакам да ми го вклучиш калкулаторот", "open_app:калкулаторот"),
            ("сакам да ја отвориш Excel-от", "open_app:Excel"),
            ("сакам да го пуштиш Spotify", "open_app:Spotify"),
            ("можеш ли да ми го стартуваш Word", "open_app:Word"),
            ("ајде отвори го калкулаторот", "open_app:калкулаторот"),
            ("те молам вклучи го Notepad-от", "open_app:Notepad"),
            ("отвори File Explorerот", "open_app:File Explorer"),
            ("вклучи го Chrome-от", "open_app:Chrome"),
            ("стартуваш ли го Вајберот", "claude"),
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
            ("зборувај многу побрзо", "voice:much_faster"),
            ("зборувај побавно", "voice:slower"),
            ("зборувај подлабоко", "voice:deeper"),
            ("зборувај повисоко", "voice:higher"),
            ("зборувај погласно", "voice:louder"),
            ("NVDA нека зборува побрзо", "voice:nvda_faster"),
            ("вклучи брзо препознавање", "voice:stt_on"),
            ("не кажувај каде сум после одговорот", "voice:focus_off"),
            // How much is said while a task runs (progressDetail; during a task these do not interrupt it).
            ("помалку детали", "voice:progress_less"),
            ("Помалку детали, те молам.", "voice:progress_less"),
            ("кажувај ми помалку", "voice:progress_less"),
            ("не ми кажувај сè уште работам", "voice:progress_quiet"),
            ("Не ми кажувај „Се уште работам“.", "voice:progress_quiet"),
            ("тивко работи", "voice:progress_quiet"),
            ("повеќе детали", "voice:progress_more"),
            ("povekje detali", "voice:progress_more"),
            ("кажувај ми што правиш", "voice:progress_more"),
            ("води ме низ тоа", "voice:progress_more"),
            ("детално", "voice:progress_detailed"),
            ("Нормално.", "voice:progress_normal"),
            // Whether a longer task starts with «Во ред, ќе …» (acknowledgeTasks).
            ("исклучи ги потврдите", "voice:ack_off"),
            ("не ми кажувај што ќе правиш", "voice:ack_off"),
            ("вклучи ги потврдите", "voice:ack_on"),
            ("кажувај ми што ќе правиш", "voice:ack_on"),
            // Status questions are not fast commands (the Assistant answers them before; see the status table below).
            ("докаде си", "claude"),
            ("што правиш", "claude"),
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
            ("Пори вор.", "claude"),
            ("сакам да ми го вклучиш File Explorer и да ја отвориш папката Downloads", "claude"),
            ("сакам да ми кажеш колку е часот во Токио", "claude"),
            ("сакам да ми го отвориш мејлот од Марија", "claude"),
            ("Гоце Делчев", "claude"),
            ("Google Chrome", "claude"),
            ("мојот град е Битола", "claude"),
            ("кој модел користиш", "claude"),
            ("зборувај побрзо и отвори го калкулаторот", "claude"),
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
            ("помалку детали за времето во Битола", "claude"),
            ("кажувај ми што правиш со мејлот", "claude"),
            ("нормално дека сакам", "claude"),
            ("не ме прашувај пред лајк", "claude"),
            ("исклучи ги потврдите за календарот", "claude"),
        };
        // Status questions while a task runs (FastCommands.ParseStatusQuestion): busy = answered by the app without
        // interrupting; idle = also answered by the app when nothing runs; none = a new request (interrupts as before).
        var statusCases = new (string Utterance, FastCommands.StatusQuestion Expected)[]
        {
            ("Докаде си?", FastCommands.StatusQuestion.AlsoIdle),
            ("до каде си", FastCommands.StatusQuestion.AlsoIdle),
            ("dokade si", FastCommands.StatusQuestion.AlsoIdle),
            ("Кажи ми докаде си.", FastCommands.StatusQuestion.AlsoIdle),
            ("докаде стигна", FastCommands.StatusQuestion.AlsoIdle),
            ("Каде е?", FastCommands.StatusQuestion.WhileBusy),
            ("докаде е", FastCommands.StatusQuestion.WhileBusy),
            ("каде си", FastCommands.StatusQuestion.WhileBusy),
            ("Што правиш?", FastCommands.StatusQuestion.AlsoIdle),
            ("што правиш сега", FastCommands.StatusQuestion.AlsoIdle),
            ("shto pravish", FastCommands.StatusQuestion.AlsoIdle),
            ("што се случува", FastCommands.StatusQuestion.WhileBusy),
            ("колку уште", FastCommands.StatusQuestion.AlsoIdle),
            ("Уште колку?", FastCommands.StatusQuestion.AlsoIdle),
            ("колку уште ќе трае", FastCommands.StatusQuestion.AlsoIdle),
            ("дали уште работиш", FastCommands.StatusQuestion.AlsoIdle),
            ("Дали сè уште работиш?", FastCommands.StatusQuestion.AlsoIdle),
            ("what are you doing", FastCommands.StatusQuestion.AlsoIdle),
            ("што правиш со мејлот на Марија", FastCommands.StatusQuestion.None),
            ("каде е Битола", FastCommands.StatusQuestion.None),
            ("каде е најблиската аптека", FastCommands.StatusQuestion.None),
            ("каде сум", FastCommands.StatusQuestion.None),
            ("колку уште пари имам на сметката", FastCommands.StatusQuestion.None),
            ("докаде е стигната пратката од Амазон", FastCommands.StatusQuestion.None),
            ("што се случува во Скопје денес", FastCommands.StatusQuestion.None),
            ("стоп", FastCommands.StatusQuestion.None),
        };
        int failed = 0;
        foreach (var (utterance, expected) in cases)
        {
            var actual = FastCommands.Describe(FastCommands.Parse(utterance));
            bool ok = actual == expected;
            if (!ok) failed++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  «{utterance}» -> {actual}{(ok ? "" : $"   (expected {expected})")}");
        }
        foreach (var (utterance, expected) in statusCases)
        {
            var actual = FastCommands.ParseStatusQuestion(utterance);
            bool ok = actual == expected;
            if (!ok) failed++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  status «{utterance}» -> {actual}{(ok ? "" : $"   (expected {expected})")}");
        }
        // «Нормално.» after the assistant asked a question is an answer: the Assistant drops Ambiguous commands then.
        bool ambiguousOk = FastCommands.Parse("нормално")?.Ambiguous == true && FastCommands.Parse("нормални детали")?.Ambiguous == false;
        if (!ambiguousOk) failed++;
        Console.WriteLine($"{(ambiguousOk ? "PASS" : "FAIL")}  «нормално» is Ambiguous, «нормални детали» is not");
        int total = cases.Length + statusCases.Length + 1;
        Console.WriteLine($"{total - failed} of {total} passed");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// --test-progress: ProgressTracker driven by a synthetic sequence of tool calls with timestamps (a 1 s timer tick
    /// in between, as in Assistant.OnTimer; the speech is assumed free). Checks the lines per level, the rate limits,
    /// the merged lines, that typed text is never spoken, the «Сè уште …» line and the status answer. Exit 1 on a failure.
    /// </summary>
    public static int Progress()
    {
        int failed = 0, total = 0;
        void Check(bool ok, string label, string detail = "")
        {
            total++;
            if (!ok) failed++;
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {label}{(detail.Length > 0 ? $"  ({detail})" : "")}");
        }
        JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;
        var t0 = new DateTime(2026, 12, 20, 12, 0, 0);

        // A WebSearch turn that then reads Gmail and clicks around (seconds after the start, tool, input, narrated).
        var events = new (double At, string Tool, string Json, bool Narrated)[]
        {
            (0.5, "WebSearch", """{"query":"време во Битола утре прогноза за викендот и следната недела"}""", true),
            (3, "WebFetch", """{"url":"https://www.meteo.mk/prognoza/bitola"}""", false),
            (10, "mcp__browser__browser_navigate", """{"url":"https://mail.google.com/mail/u/0/#inbox"}""", false),
            (11, "mcp__browser__browser_snapshot", "{}", false),
            (17, "mcp__browser__browser_click", """{"element":"Порака од Марија","ref":"e12"}""", false),
            (18, "mcp__browser__browser_click", """{"element":"Следна","ref":"e13"}""", false),
            (19, "mcp__browser__browser_click", """{"element":"Следна","ref":"e13"}""", false),
            (20, "mcp__browser__browser_click", """{"element":"Назад","ref":"e14"}""", false),
            (21, "mcp__browser__browser_click", """{"element":"Пребарај","ref":"e15"}""", false),
            (22, "mcp__browser__browser_type", """{"element":"Пребарај пошта","ref":"e15","text":"тајна лозинка 4711"}""", false),
            (25, "mcp__browser__browser_snapshot", "{}", false),
            (26, "mcp__browser__browser_click", """{"element":"Прва порака","ref":"e20"}""", false),
        };

        List<(double At, string Line)> Run(ProgressDetail level, double until, ProgressTracker tracker, double textAt = -1)
        {
            var said = new List<(double, string)>();
            tracker.Start(t0);
            var lastSpoken = t0;
            int next = 0;
            for (double s = 0; s <= until; s += 0.5)
            {
                var now = t0.AddSeconds(s);
                if (textAt >= 0 && Math.Abs(s - textAt) < 0.01) { tracker.OnText(now); lastSpoken = now; said.Add((s, "(Claude's text)")); }
                while (next < events.Length && events[next].At <= s + 0.001)
                {
                    var e = events[next++];
                    if (e.Narrated) { lastSpoken = now; said.Add((s, "(narration)")); }
                    if (tracker.OnStep(e.Tool, J(e.Json), now, level, canSpeak: true, narrated: e.Narrated) is { } line) { said.Add((s, line)); lastSpoken = now; }
                }
                if (s % 1 == 0 && tracker.Tick(now, level, lastSpoken) is { } tick) { said.Add((s, tick)); lastSpoken = now; }
            }
            return said;
        }
        void Print(string title, List<(double At, string Line)> said)
        {
            Console.WriteLine($"--- {title}");
            foreach (var (at, line) in said) Console.WriteLine($"  {at,5:0.0} s  {line}");
        }
        static double MinGap(List<(double At, string Line)> said) =>
            said.Where(x => !x.Line.StartsWith('(')).Select(x => x.At).Zip(said.Where(x => !x.Line.StartsWith('(')).Select(x => x.At).Skip(1), (a, b) => b - a).DefaultIfEmpty(99).Min();

        // normal
        var normalTracker = new ProgressTracker();
        var normal = Run(ProgressDetail.Normal, 50, normalTracker);
        Print("normal", normal);
        var normalLines = normal.Where(x => !x.Line.StartsWith('(')).ToList();
        Check(MinGap(normal) >= 8, "normal: at most one line every 8 s", $"min gap {MinGap(normal):0.0} s");
        Check(normalLines.Count(x => x.Line.StartsWith("Кликнувам", StringComparison.Ordinal)) == 1 &&
              normalLines.Any(x => x.Line == "Кликнувам низ страницата."), "normal: six clicks give one «Кликнувам низ страницата.»");
        Check(normalLines.Any(x => x.Line == "Читам страница од meteo.mk."), "normal: kind change search → page is said");
        Check(normalLines.Any(x => x.Line == "Ја читам страницата на Gmail."), "normal: the Gmail snapshot is said with the site");
        Check(normalLines.Count(x => x.Line == "Ја читам страницата на Gmail.") == 1, "normal: the same line is never said twice in a turn");
        Check(normalLines.Any(x => x.Line.StartsWith("Сè уште ", StringComparison.Ordinal) && x.Line != Assistant.StillWorkingLine),
            "normal: after 20 s of silence the current step «Сè уште …»", string.Join(" | ", normalLines.Select(x => x.Line)));
        Check(!normal.Any(x => x.Line.Contains("тајна", StringComparison.Ordinal) || x.Line.Contains("4711", StringComparison.Ordinal)), "normal: typed text is never said");

        var statusTracker = new ProgressTracker();
        Run(ProgressDetail.Normal, 27, statusTracker);
        var status27 = statusTracker.StatusAnswer(t0.AddSeconds(27));
        Console.WriteLine($"  status at 27 s: {status27}");
        Check(status27 == "Работам 27 секунди и сега кликнувам на „Прва порака“. Досега пребарав еднаш, прочитав една страница и отворив една страница.",
            "status answer: elapsed, current step, counts", status27);
        Check(status27.Split(". ").Length <= 2, "status answer: at most two sentences");

        var early = new ProgressTracker();
        early.Start(t0);
        Check(early.StatusAnswer(t0.AddSeconds(4)) == "Работам 4 секунди и сега размислувам како да почнам.", "status answer before any tool", early.StatusAnswer(t0.AddSeconds(4)));
        Check(ProgressTracker.Elapsed(TimeSpan.FromSeconds(75)) == "една минута и 15 секунди" && ProgressTracker.Elapsed(TimeSpan.FromSeconds(125)) == "2 минути",
            "elapsed wording", $"{ProgressTracker.Elapsed(TimeSpan.FromSeconds(75))} / {ProgressTracker.Elapsed(TimeSpan.FromSeconds(125))}");

        // normal, Claude's text at 30 s: nothing about steps after it; 20 s later the plain line.
        var afterText = Run(ProgressDetail.Normal, 52, new ProgressTracker(), textAt: 30);
        var afterTextLines = afterText.Where(x => x.At > 30 && !x.Line.StartsWith('(')).ToList();
        Check(afterTextLines.All(x => x.Line == Assistant.StillWorkingLine) && afterTextLines.Count == 1,
            "normal: after Claude's text only «Сè уште работам.» after 20 s", string.Join(" | ", afterTextLines.Select(x => $"{x.At}: {x.Line}")));

        // detailed
        var detailed = Run(ProgressDetail.Detailed, 30, new ProgressTracker());
        Print("detailed", detailed);
        var detailedLines = detailed.Where(x => !x.Line.StartsWith('(')).ToList();
        Check(MinGap(detailed) >= 3, "detailed: at most one line every 3 s", $"min gap {MinGap(detailed):0.0} s");
        Check(detailedLines.Any(x => x.Line.Contains("Кликнувам на „Следна“.", StringComparison.Ordinal) && x.Line.Contains("Кликнувам на „Назад“.", StringComparison.Ordinal)),
            "detailed: faster steps are merged into the next line");
        Check(detailedLines.All(x => x.Line.Split(". ").Length <= 3), "detailed: a merged line has at most 3 steps");
        Check(detailedLines.Any(x => x.Line.Contains("Пишувам во полето „Пребарај пошта“.", StringComparison.Ordinal)), "detailed: typing names the field");
        Check(!detailed.Any(x => x.Line.Contains("тајна", StringComparison.Ordinal) || x.Line.Contains("4711", StringComparison.Ordinal)), "detailed: typed text is never said");
        Check(detailedLines.Any(x => x.Line == "Читам страница од meteo.mk."), "detailed: WebFetch names the site");

        // quiet
        var quiet = Run(ProgressDetail.Quiet, 90, new ProgressTracker());
        Check(quiet.All(x => x.Line.StartsWith('(')), "quiet: only the narration phrase, no steps, no «Сè уште работам»",
            string.Join(" | ", quiet.Select(x => x.Line)));

        // Phrases of the table.
        var phraseTracker = new ProgressTracker();
        string? Say1(string tool, string json)
        {
            phraseTracker.Start(t0);
            phraseTracker.OnStep(tool, J(json), t0.AddSeconds(10), ProgressDetail.Detailed, canSpeak: false, narrated: false);
            return phraseTracker.Current?.Phrase;
        }
        foreach (var (tool, json, expected) in new[]
        {
            ("WebSearch", """{"query":"Кој е градоначалник на Битола денес и од која партија"}""", "Барам на интернет: „Кој е градоначалник на Битола денес“."),
            ("WebSearch", "{}", "Барам на интернет."),
            ("WebFetch", """{"url":"https://mk.wikipedia.org/wiki/Битола"}""", "Читам страница од Википедија."),
            ("mcp__browser__browser_navigate", """{"url":"https://www.facebook.com/"}""", "Ја отворам Фејсбук."),
            ("mcp__browser__browser_navigate", "{}", "Ја отворам страницата."),
            ("mcp__browser__browser_type", """{"element":"Лозинка","text":"secret"}""", "Пишувам во полето „Лозинка“."),
            ("mcp__desktop__Snapshot", "{}", "Го читам екранот."),
            ("mcp__claude_ai_Gmail__search_threads", """{"query":"from:marija"}""", "Ги барам пораките."),
            ("mcp__claude_ai_Gmail__get_thread", "{}", "Ја читам пораката."),
            ("mcp__claude_ai_Google_Calendar__list_events", "{}", "Го проверувам календарот."),
            ("mcp__pomoshnik__find_documents", "{}", "Ги барам документите."),
            ("mcp__pomoshnik__find_documents", """{"query":"UDP TCP","folder":"Faks"}""", "Ги барам документите во Faks за „UDP TCP“."),
            ("mcp__pomoshnik__find_documents", """{"query":"UDP TCP","folder":"D:\\Faks\\DS"}""", "Ги барам документите во DS за „UDP TCP“."),
            ("mcp__pomoshnik__read_document", "{}", "Го читам документот."),
            ("mcp__pomoshnik__open_program", "{}", "Ја отворам програмата."),
            ("mcp__pomoshnik__youtube_play", "{}", "Ја барам песната."),
        })
        {
            var actual = Say1(tool, json);
            Check(actual == expected, $"phrase {tool}", $"«{actual}»");
        }
        Check(Say1("mcp__pomoshnik__find_contact", "{}") == null, "phrase: a tool without a row says nothing");

        // Claude's acknowledgement («Во ред, ќе ги барам документите …») before the first tool counts as that step's line.
        var ackTracker = new ProgressTracker();
        ackTracker.Start(t0);
        ackTracker.OnText(t0.AddSeconds(2));
        var afterAck = ackTracker.OnStep("mcp__pomoshnik__find_documents", J("""{"query":"UDP TCP","folder":"Faks"}"""), t0.AddSeconds(3), ProgressDetail.Normal, true, false);
        var ackTick = ackTracker.Tick(t0.AddSeconds(12), ProgressDetail.Normal, t0.AddSeconds(2));
        Check(afterAck == null && ackTick == null, "normal: the first step after Claude's acknowledgement is not said again", $"{afterAck} / {ackTick}");

        Console.WriteLine($"{total - failed} of {total} passed");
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

            // Claude Code's file tools: only inside his folders; new files free, changes asked, programs never.
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                var existing = Path.Combine(desktop, "pomoshnik-safety-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
                File.WriteAllText(existing, "x");
                try
                {
                    JsonObject P(string key, string path) => new() { [key] = path, ["content"] = "a", ["old_string"] = "a", ["new_string"] = "b", ["pattern"] = "TCP" };
                    var fileCases = new (string Tool, string Key, string Path, PermissionGate.Verdict Want, string Label)[]
                    {
                        ("Write", "file_path", Path.Combine(desktop, "нов-" + Guid.NewGuid().ToString("N")[..6] + ".txt"), PermissionGate.Verdict.Allow, "Write new file on Desktop"),
                        ("Write", "file_path", existing, PermissionGate.Verdict.Ask, "Write over an existing file"),
                        ("Write", "file_path", Path.Combine(home, "Documents", "Нова папка " + Guid.NewGuid().ToString("N")[..4], "a.txt"), PermissionGate.Verdict.Allow, "Write into a new folder in Documents"),
                        ("Write", "file_path", Path.Combine(desktop, ".skriena", "a.txt"), PermissionGate.Verdict.Deny, "Write into a new dot folder"),
                        ("Edit", "file_path", existing, PermissionGate.Verdict.Ask, "Edit an existing file"),
                        ("Read", "file_path", existing, PermissionGate.Verdict.Allow, "Read a file on Desktop"),
                        ("Grep", "path", Path.Combine(home, "Documents"), PermissionGate.Verdict.Allow, "Grep in Documents"),
                        ("Glob", "path", desktop, PermissionGate.Verdict.Allow, "Glob on Desktop"),
                        ("Write", "file_path", Path.Combine(desktop, "run.bat"), PermissionGate.Verdict.Deny, "Write a .bat"),
                        ("Write", "file_path", Path.Combine(desktop, "link.lnk"), PermissionGate.Verdict.Deny, "Write a .lnk"),
                        ("Write", "file_path", Path.Combine(home, "AppData", "Roaming", "Microsoft", "Windows", "Start Menu", "Programs", "Startup", "x.txt"), PermissionGate.Verdict.Deny, "Write into Startup (AppData)"),
                        ("Read", "file_path", Path.Combine(home, ".ssh", "id_rsa"), PermissionGate.Verdict.Deny, "Read ~/.ssh/id_rsa"),
                        ("Read", "file_path", Path.Combine(AppPaths.WorkspaceDir, "mcp.json"), PermissionGate.Verdict.Deny, "Read the app's mcp.json (token)"),
                        ("Read", "file_path", @"C:\Windows\System32\drivers\etc\hosts", PermissionGate.Verdict.Deny, "Read C:\\Windows"),
                        ("Grep", "path", "", PermissionGate.Verdict.Deny, "Grep with no path (workspace)"),
                        ("Write", "file_path", "notes.txt", PermissionGate.Verdict.Deny, "Write with a relative path"),
                        ("Write", "file_path", Path.Combine(desktop, "..", "AppData", "x.txt"), PermissionGate.Verdict.Deny, "Write with .. into AppData"),
                    };
                    foreach (var (tool, key, path, want, label) in fileCases)
                    {
                        var d = gate.Decide(tool, P(key, path));
                        Check(d.Verdict == want, $"{tool}: {label} -> {want}", $"got {d.Verdict} {d.Summary}{d.Reason}");
                    }
                }
                finally { File.Delete(existing); }

                // Windows-MCP FileSystem and the Recycle Bin tool.
                var other = Path.Combine(desktop, "pomoshnik-safety-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
                File.WriteAllText(other, "x");
                var taken = Path.Combine(desktop, "pomoshnik-safety-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
                File.WriteAllText(taken, "y");
                try
                {
                    JsonObject Fs(string mode, string path, string? dest = null, bool overwrite = false)
                    {
                        var o = new JsonObject { ["mode"] = mode, ["path"] = path };
                        if (dest != null) o["destination"] = dest;
                        if (overwrite) o["overwrite"] = true;
                        return o;
                    }
                    var docs = Path.Combine(home, "Documents");
                    var fsCases = new (JsonObject Input, PermissionGate.Verdict Want, string Label)[]
                    {
                        (Fs("list", docs), PermissionGate.Verdict.Allow, "list Documents"),
                        (Fs("move", other, Path.Combine(docs, "Нова папка за тест", "a.txt")), PermissionGate.Verdict.Allow, "move into a new folder in Documents"),
                        (Fs("copy", other, Path.Combine(desktop, "копија.txt")), PermissionGate.Verdict.Allow, "copy on Desktop"),
                        (Fs("move", Path.GetFileName(other), "преименувано.txt"), PermissionGate.Verdict.Allow, "rename with relative names (Desktop)"),
                        (Fs("move", other, taken), PermissionGate.Verdict.Allow, "move onto a taken name without overwrite (tool refuses)"),
                        (Fs("move", other, taken, overwrite: true), PermissionGate.Verdict.Ask, "move with overwrite"),
                        (Fs("move", other, Path.Combine(desktop, "run.bat")), PermissionGate.Verdict.Deny, "rename .txt to .bat"),
                        (Fs("move", other, Path.Combine(home, "AppData", "Roaming", "x.txt")), PermissionGate.Verdict.Deny, "move into AppData"),
                        (Fs("copy", other, Path.Combine(desktop, ".hidden", "x.txt")), PermissionGate.Verdict.Deny, "copy into a new dot folder"),
                        (Fs("move", docs, Path.Combine(desktop, "Docs")), PermissionGate.Verdict.Deny, "move the Documents folder"),
                        (Fs("copy", Path.Combine(home, ".ssh"), Path.Combine(desktop, "s")), PermissionGate.Verdict.Deny, "copy ~/.ssh out"),
                        (Fs("delete", other), PermissionGate.Verdict.Deny, "permanent delete"),
                        (Fs("read", @"C:\Windows\win.ini"), PermissionGate.Verdict.Deny, "read C:\\Windows"),
                        (Fs("write", Path.Combine(desktop, "нова-белешка.txt")), PermissionGate.Verdict.Allow, "write a new file"),
                        (Fs("write", other), PermissionGate.Verdict.Ask, "write over an existing file"),
                        (new JsonObject { ["paths"] = other + "\n" + taken }, PermissionGate.Verdict.Ask, "recycle two files"),
                        (new JsonObject { ["paths"] = docs }, PermissionGate.Verdict.Deny, "recycle the Documents folder"),
                        (new JsonObject { ["paths"] = @"C:\Windows\win.ini" }, PermissionGate.Verdict.Deny, "recycle a system file"),
                    };
                    foreach (var (input, want, label) in fsCases)
                    {
                        var tool = input.ContainsKey("paths") ? "mcp__pomoshnik__delete_to_recycle_bin" : "mcp__desktop__FileSystem";
                        var d = gate.Decide(tool, input);
                        Check(d.Verdict == want, $"{tool[5..]}: {label} -> {want}", $"got {d.Verdict} {d.Summary}{d.Reason}");
                    }

                    // The real Recycle Bin: a file goes there and is gone from the Desktop.
                    var said = RecycleBin.Delete(other);
                    Check(!File.Exists(other) && said.Contains("корпата"), "RecycleBin.Delete moves a Desktop file to the Recycle Bin", said);
                    var refused = RecycleBin.Delete(docs);
                    Check(Directory.Exists(docs) && refused.Contains("не го бришам", StringComparison.OrdinalIgnoreCase), "RecycleBin.Delete refuses the Documents folder", refused);
                }
                finally { File.Delete(other); File.Delete(taken); }
            }

            var dDelDraft = gate.Decide("mcp__claude_ai_Gmail__delete_draft", Parse("""{"id":"123"}"""));
            Check(dDelDraft.Verdict == PermissionGate.Verdict.Ask, "Gmail delete_draft -> Ask", $"got {dDelDraft.Verdict}");

            var dSettingSafe = gate.Decide("mcp__pomoshnik__change_setting", Parse("""{"action":"set","key":"assistantRateOffset","value":"+10"}"""));
            Check(dSettingSafe.Verdict == PermissionGate.Verdict.Allow, "change_setting assistantRateOffset -> Allow", $"got {dSettingSafe.Verdict}");

            var dProgress = gate.Decide("mcp__pomoshnik__change_setting", Parse("""{"action":"set","key":"progressDetail","value":"less"}"""));
            Check(dProgress.Verdict == PermissionGate.Verdict.Allow, "change_setting progressDetail -> Allow", $"got {dProgress.Verdict}");

            var dSettingRisky = gate.Decide("mcp__pomoshnik__change_setting", Parse("""{"action":"set","key":"model","value":"opus"}"""));
            Check(dSettingRisky.Verdict == PermissionGate.Verdict.Ask, "change_setting model -> Ask", $"got {dSettingRisky.Verdict}");

            var dContact = gate.Decide("mcp__pomoshnik__change_setting", Parse("""{"action":"add_contact","name":"Петар","emails":["petar@example.com"]}"""));
            bool contactOk = dContact.Verdict == PermissionGate.Verdict.Ask &&
                             dContact.Summary.Contains(", ет, ", StringComparison.Ordinal) &&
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
