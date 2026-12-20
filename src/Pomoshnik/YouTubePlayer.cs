using System.Globalization;
using System.Text.Json.Nodes;

namespace Pomoshnik;

/// <summary>
/// youtube_play and youtube_control: YouTube in one tool call instead of several agent steps (search page, pick,
/// open, press play: about 25 s of model round trips before). The app does it over CDP with the page script
/// agent\readers\youtube.js, in a background tab, without bringing Chrome to the front.
/// </summary>
sealed class YouTubePlayer
{
    static readonly TimeSpan ScriptTimeout = TimeSpan.FromSeconds(6);
    readonly BrowserHost _browser;
    readonly object _lock = new();
    string _lastQuery = "";
    List<JsonObject> _lastResults = new();

    public YouTubePlayer(BrowserHost browser) => _browser = browser;

    // ------------------------------------------------------------------ ad guard
    // The guard itself runs inside each YouTube page (guard() in agent\readers\youtube.js: mute, skip, jump to the
    // ad's end, restore his sound). This loop only (re)installs it after full page loads, writes its events to the
    // log and reports YouTube's "ad blockers are not allowed" dialog once. Every second while a YouTube tab is open
    // in the app's browser, every 3 s otherwise; it never starts the browser.
    public const string EnforcementLine =
        "YouTube прикажа порака дека не дозволува блокирање реклами, па видеата можеби нема да се пуштаат. Тоа не го поправам сам. ";
    CancellationTokenSource? _guardStop;
    Action<string>? _say;
    bool _enforcementSpoken;

    /// <summary>Starts the background ad-guard loop (idempotent). say: speaks a line to him (the enforcement notice).</summary>
    public void StartAdGuard(Action<string> say)
    {
        lock (_lock)
        {
            if (_guardStop != null) return;
            _say = say;
            _guardStop = new CancellationTokenSource();
        }
        var stop = _guardStop.Token;
        _ = Task.Run(async () =>
        {
            Logger.Info("YouTube ad guard loop started");
            while (!stop.IsCancellationRequested)
            {
                int youTubeTabs = 0;
                try { youTubeTabs = await GuardTickAsync(stop); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { Logger.Warn("YouTube ad guard: " + ex.Message); }
                try { await Task.Delay(youTubeTabs > 0 ? 1000 : 3000, stop); } catch (OperationCanceledException) { break; }
            }
        });
    }

    public void StopAdGuard() { lock (_lock) { _guardStop?.Cancel(); _guardStop = null; } }

    /// <summary>
    /// One pass: installs the in-page guard in every YouTube tab of the app's browser (a no-op where it is installed)
    /// and logs its events. Returns the number of YouTube tabs. Public for the --test-adguard hook.
    /// </summary>
    public async Task<int> GuardTickAsync(CancellationToken cancel, Action<string>? echo = null)
    {
        if (!_browser.IsRunning) return 0;
        var tabs = _browser.ListTabs().Where(t => IsYouTube(t.Url) && !t.Url.Contains("/robots.txt")).ToList();
        foreach (var tab in tabs)
        {
            cancel.ThrowIfCancellationRequested();
            if (await PageScripts.CallAsync(_browser, tab, "youtube", "guard", TimeSpan.FromSeconds(3)) is not JsonObject report) continue;
            foreach (var e in (report["events"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var type = e["type"]?.ToString() ?? "";
                var counts = report["counts"]?.ToJsonString();
                var line = type switch
                {
                    "installed" => $"ad guard installed (youtube.js {report["version"]}{(e["replaced"] is JsonNode r ? ", replaced " + r : "")}) in {e["url"]}",
                    "ad_start" => $"ad started (his sound before: muted={e["muted"]}, volume {e["volume"]}); muting it. Totals {counts}",
                    "ad_skip_clicked" => "ad: clicked Skip",
                    "ad_jumped_to_end" => $"ad could not be skipped: jumped to its end ({e["duration"]} s)",
                    "ad_end" => $"ad ended after {e["seconds"]} s (skipped={e["skipped"]}, jumped={e["jumped"]}, muted by guard={e["mutedByGuard"]}); " +
                                $"restored muted={e["restoredMuted"]}, volume {e["restoredVolume"]}. Totals {counts}",
                    "overlay_closed" => "closed a banner ad over the video",
                    "enforcement" => $"YouTube shows its \"ad blockers are not allowed\" dialog: «{e["text"]}» ({e["url"]})",
                    _ => $"{type}: {e.ToJsonString()}",
                };
                if (type == "enforcement") Logger.Warn("YouTube ad guard: " + line); else Logger.Info("YouTube ad guard: " + line);
                echo?.Invoke(line);
                if (type == "enforcement" && !_enforcementSpoken)
                {
                    _enforcementSpoken = true; // once per app run
                    _say?.Invoke(EnforcementLine + Helper.ContactLine());
                }
            }
        }
        return tabs.Count;
    }

    public async Task<McpHttpServer.ToolResult> PlayAsync(string query, int pick, CancellationToken cancel)
    {
        query = query.Trim();
        if (query.Length == 0) return McpHttpServer.ToolResult.Text("Кажи што да пуштам.", true);
        pick = Math.Max(1, pick);
        try { _browser.EnsureRunning(); }
        catch (BrowserHost.BrowserException ex) { return McpHttpServer.ToolResult.Text(ex.SpokenMessage, true); }

        var started = DateTime.Now;
        var searchUrl = "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query);
        var tab = _browser.ListTabs().FirstOrDefault(t => IsYouTube(t.Url));

        List<JsonObject> items;
        lock (_lock) items = query.Equals(_lastQuery, StringComparison.OrdinalIgnoreCase) ? _lastResults : new List<JsonObject>();
        if (items.Count < pick)
        {
            // Fast path: read the results from the search page's data (no rendering). Needs a youtube.com page to
            // run in; robots.txt is the smallest one. Fallback: render the results page and read it.
            tab ??= _browser.OpenTab("https://www.youtube.com/robots.txt"); // a background tab
            items = await SearchFast(tab, query, cancel);
            if (items.Count == 0)
            {
                await Navigate(tab, searchUrl);
                items = await WaitForResults(tab, cancel);
            }
            if (items.Count == 0)
                return McpHttpServer.ToolResult.Text("Не најдов видеа на YouTube за тоа (или страницата не се вчита). Пробај со browser алатките.", true);
            lock (_lock) { _lastQuery = query; _lastResults = items; }
        }
        else if (tab == null)
        {
            tab = _browser.OpenTab("about:blank");
        }
        if (pick > items.Count) return McpHttpServer.ToolResult.Text($"Има само {items.Count} резултати.", true);

        var chosen = items[pick - 1];
        var id = chosen["id"]?.ToString() ?? "";
        var searched = DateTime.Now;
        _browser.MakeVisibleWithoutFocus(tab);
        await Navigate(tab, chosen["url"]?.ToString() ?? "");
        var (playing, ad, state) = await WaitUntilPlaying(tab, id, cancel);
        Logger.Info($"youtube_play «{query}» pick {pick}: {(playing ? "playing" : "NOT playing")}{(ad ? " (ad)" : "")} after {(DateTime.Now - started).TotalMilliseconds:0} ms " +
                    $"(search {(searched - started).TotalMilliseconds:0} ms)");

        var title = chosen["title"]?.ToString() ?? "";
        var line = $"Се пушта: „{title}“, {chosen["channel"]}{Duration(chosen["duration"]?.ToString())}.";
        if (!playing) line = $"Го отворив „{title}“, но не почна да свири. Можеш да пробаш youtube_control со play.";
        else if (ad) line += " Сега оди реклама без звук; ќе се прескокне, па песната почнува.";
        var others = items.Select((item, i) => (item, i)).Where(x => x.i != pick - 1).Take(3)
            .Select(x => $"{x.i + 1}. „{x.item["title"]}“, {x.item["channel"]}{Duration(x.item["duration"]?.ToString())}");
        return McpHttpServer.ToolResult.Text(line + "\nДруги резултати: " + string.Join("; ", others) +
            "\nКажи му кратко што се пушта (наслов и изведувач) и дека може да каже „друга“ ако не е тоа (тогаш youtube_play со истото барање и pick за следниот резултат).",
            isError: !playing);
    }

    public async Task<McpHttpServer.ToolResult> ControlAsync(string action, CancellationToken cancel)
    {
        var (state, error) = await ControlStateAsync(action, waitAfterNext: true, cancel);
        return state == null ? McpHttpServer.ToolResult.Text(error!, true) : McpHttpServer.ToolResult.Text(Describe(state));
    }

    /// <summary>
    /// One action on the playing YouTube tab: the player state afterwards, or null and a Macedonian error. waitAfterNext:
    /// after "next", wait 2.5 s and read the new video's state (the fast command does not wait).
    /// </summary>
    public async Task<(JsonObject? State, string? Error)> ControlStateAsync(string action, bool waitAfterNext, CancellationToken cancel)
    {
        action = action.Trim().ToLowerInvariant() switch
        {
            "pause" or "stop" => "pause",
            "play" or "resume" => "play",
            "next" => "next",
            "previous" or "prev" => "previous",
            "volume_up" or "louder" => "volume_up",
            "volume_down" or "quieter" => "volume_down",
            "mute" or "unmute" => "mute",
            "forward" or "seek_forward" => "forward",
            "back" or "seek_back" or "rewind" => "back",
            "status" or "now_playing" => "status",
            var other => other,
        };
        var tab = await FindPlayingTab();
        if (tab == null) return (null, "Ништо не е отворено на YouTube.");
        var result = await PageScripts.CallAsync(_browser, tab, "youtube", "control", ScriptTimeout, action) as JsonObject;
        var status = result?["status"]?.ToString();
        if (status is null or "no_video") return (null, "Не најдов видео на јазичето на YouTube.");
        if (status == "unknown_action") return (null, "Непозната акција.");
        if (action == "next" && waitAfterNext) { await Task.Delay(2500, cancel); result = await PageScripts.CallAsync(_browser, tab, "youtube", "state", ScriptTimeout) as JsonObject ?? result; }
        return (result, null);
    }

    /// <summary>Pauses a specific YouTube tab directly (avoids picking a different tab when multiple are open).</summary>
    public async Task<bool> PauseTabAsync(BrowserHost.Tab tab, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var result = await PageScripts.CallAsync(_browser, tab, "youtube", "control", ScriptTimeout, "pause") as JsonObject;
        return result?["status"]?.ToString() == "ok";
    }

    static string Describe(JsonObject state)
    {
        double time = Num(state, "time"), duration = Num(state, "duration");
        var where = duration > 0 ? $" Време {Clock(time)} од {Clock(duration)}." : "";
        var paused = state["paused"]?.GetValue<bool>() == true ? " Паузирано." : " Свири.";
        var muted = state["muted"]?.GetValue<bool>() == true ? " Звукот е исклучен." : $" Јачина {state["volume"]} од 100.";
        var ad = state["ad"]?.GetValue<bool>() == true ? " Сега оди реклама." : "";
        return $"„{state["title"]}“, {state["channel"]}.{where}{paused}{muted}{ad}";
    }

    async Task<BrowserHost.Tab?> FindPlayingTab()
    {
        var tabs = _browser.ListTabs().Where(t => IsYouTube(t.Url)).ToList();
        foreach (var t in tabs)
            if (await _browser.IsPlayingAudioAsync(t)) return t;
        return tabs.FirstOrDefault(t => t.Url.Contains("/watch")) ?? tabs.FirstOrDefault();
    }

    async Task Navigate(BrowserHost.Tab tab, string url) =>
        await _browser.CallAsync(tab, "Page.navigate", new JsonObject { ["url"] = url }, TimeSpan.FromSeconds(10));

    async Task<List<JsonObject>> SearchFast(BrowserHost.Tab tab, string query, CancellationToken cancel)
    {
        var deadline = DateTime.Now + TimeSpan.FromSeconds(8);
        while (DateTime.Now < deadline)
        {
            var value = await PageScripts.CallAsync(_browser, tab, "youtube", "search", TimeSpan.FromSeconds(8), query, 8) as JsonObject;
            if (value != null)
            {
                var items = (value["items"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(i => (JsonObject)i.DeepClone()).ToList();
                Logger.Info($"youtube search ({value["status"]}): {value["diagnostics"]?.ToJsonString()}");
                return items;
            }
            await Task.Delay(300, cancel); // the new tab is not on youtube.com yet
        }
        return new List<JsonObject>();
    }

    async Task<List<JsonObject>> WaitForResults(BrowserHost.Tab tab, CancellationToken cancel)
    {
        var deadline = DateTime.Now + TimeSpan.FromSeconds(20);
        while (DateTime.Now < deadline)
        {
            await Task.Delay(400, cancel);
            var value = await PageScripts.CallAsync(_browser, tab, "youtube", "results", ScriptTimeout, 8) as JsonObject;
            if (value == null || !(value["url"]?.ToString() ?? "").Contains("search_query"))
            {
                Logger.Info($"youtube results not ready: {(value == null ? "no answer" : value["url"]?.ToString())}");
                continue;
            }
            var items = (value["items"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(i => (JsonObject)i.DeepClone()).ToList();
            if (items.Count >= 3 || (items.Count > 0 && DateTime.Now > deadline - TimeSpan.FromSeconds(8)))
            {
                Logger.Info($"youtube results: {value["diagnostics"]?.ToJsonString()}");
                return items;
            }
        }
        return new List<JsonObject>();
    }

    /// <summary>Unmutes, presses play and skips ads until currentTime advances (at most about 15 s).</summary>
    async Task<(bool Playing, bool Ad, JsonObject? State)> WaitUntilPlaying(BrowserHost.Tab tab, string id, CancellationToken cancel)
    {
        var deadline = DateTime.Now + TimeSpan.FromSeconds(15);
        double? lastTime = null;
        JsonObject? state = null;
        while (DateTime.Now < deadline)
        {
            await Task.Delay(250, cancel);
            state = await PageScripts.CallAsync(_browser, tab, "youtube", "ensurePlaying", ScriptTimeout) as JsonObject;
            if (state == null || !(state["url"]?.ToString() ?? "").Contains(id) || state["hasVideo"]?.GetValue<bool>() != true) continue;
            var time = Num(state, "time");
            bool paused = state["paused"]?.GetValue<bool>() == true;
            bool ad = state["ad"]?.GetValue<bool>() == true;
            if (!paused && lastTime != null && time > lastTime.Value)
            {
                if (!ad) return (true, false, state);
                if (DateTime.Now > deadline - TimeSpan.FromSeconds(7)) return (true, true, state); // an ad that cannot be skipped yet
            }
            lastTime = time;
        }
        return (false, false, state);
    }

    public static bool IsYouTube(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Host == "youtube.com" || u.Host.EndsWith(".youtube.com"));

    static string Duration(string? d) => string.IsNullOrEmpty(d) ? "" : $", {d}";
    static double Num(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue(out double d) ? d : 0;

    static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }
}
