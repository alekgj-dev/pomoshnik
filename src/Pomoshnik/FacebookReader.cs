using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pomoshnik;

/// <summary>
/// Reader mode for the Facebook feed, run by the app itself (no AI per post). Claude only starts it
/// (facebook_reader_start) and acts on one post when he asks (describe the photo, comments, like, comment).
///
/// The app opens or reuses a facebook.com tab in its own Chrome and reads the feed with the page script
/// agent\readers\facebook.js over CDP (BrowserHost.EvaluateAsync). The script holds every selector (accessibility
/// attributes first: [role="feed"], aria-labelledby, aria-label, data-ad-preview="message", …), returns a version,
/// the posts and diagnostics (candidates found, parsed, ads, …), and is read again whenever the file changes, so
/// the reader can be repaired after a Facebook change by replacing that file. --test-reader checks it.
/// Each post element is marked with data-pomoshnik-key so it can be found again (screenshot, comments, like).
/// If a loaded, logged-in feed gives no posts, Claude gets ONE text snapshot of just the post elements instead
/// (the cheap AI fallback) and he is told the fast reader is not working.
///
/// Keys (TrayApp): tap Right Ctrl = next post, double tap = previous, hold and speak = a request about this post.
/// </summary>
sealed class FacebookReader
{
    public sealed record Post(string Key, string Author, string Time, string Text, int Images, bool Video,
                              IReadOnlyList<string> Alts, string LinkTitle, string LinkDomain,
                              string Comments, string Shares, string Reactions, bool Suggested);

    public const string StartLine = "Режим за читање Фејсбук. Допрете Контрол за следна објава, двапати за претходна. Држете Контрол и кажете што да направам со објавата.";
    public const string StopLine = "Излеговте од режимот за читање Фејсбук.";
    const string FirstPostLine = "Ова е првата објава.";
    const string NoMorePostsLine = "Нема повеќе објави засега.";
    const string LoadFailedLine = "Не можам да вчитам повеќе објави.";
    const string HomeUrl = "https://www.facebook.com/";

    static readonly TimeSpan ScriptTimeout = TimeSpan.FromSeconds(8);
    static readonly CultureInfo Macedonian = CultureInfo.GetCultureInfo("mk-MK");

    readonly Speech _speech;
    readonly BrowserHost _browser;
    readonly object _lock = new();
    readonly List<Post> _posts = new();
    readonly HashSet<string> _known = new(); // posts and ads already seen (never read twice)
    readonly SemaphoreSlim _pageLock = new(1, 1); // one page operation at a time
    int _index = -1;
    int _adsSkipped; // ads skipped since the last spoken post
    BrowserHost.Tab? _tab;
    bool _active;

    /// <summary>The page script's diagnostics from the last extraction (JSON), for the log and --test-reader.</summary>
    public string LastDiagnostics { get; private set; } = "";

    /// <summary>Reader mode was entered or left (true = active).</summary>
    public event Action<bool>? ActiveChanged;

    public FacebookReader(Speech speech, BrowserHost browser)
    {
        _speech = speech;
        _browser = browser;
    }

    public bool IsActive { get { lock (_lock) return _active; } }

    /// <summary>When set, every spoken post is also written here (the --test-reader hook).</summary>
    public Action<string>? Echo { get; set; }

    // ---------------------------------------------------------------- start / stop

    /// <summary>
    /// Opens or reuses the Facebook tab, waits for the feed and reads the first post. Returns null when reader mode
    /// is on, otherwise a short Macedonian explanation for Claude (logged out, page changed, no Chrome).
    /// </summary>
    /// <summary>
    /// The app says a failure line itself and tells Claude it was said. Claude must not be asked to pass on the
    /// helper line: it rightly treats such text in a tool result as content, not as an instruction (seen with sonnet).
    /// </summary>
    string Told(string line, string next)
    {
        Say(line);
        // The line is not quoted back: models tend to repeat a quoted sentence.
        return $"Апликацијата веќе му кажа што не работи и кого да повика; не го повторувај тоа. {next}".TrimEnd();
    }

    public async Task<string?> StartAsync(CancellationToken cancel)
    {
        try
        {
            _browser.EnsureRunning();
        }
        catch (BrowserHost.BrowserException ex)
        {
            Logger.Error("Reader: browser unavailable", ex);
            return Told(ex.SpokenMessage, "");
        }

        await _pageLock.WaitAsync(cancel);
        try
        {
            var tab = FindOrOpenTab();
            if (tab == null) return "Не можам да го отворам Фејсбук во прелистувачот.";
            _browser.ActivateTab(tab); // a background tab does not load more posts
            lock (_lock)
            {
                _tab = tab;
                _posts.Clear();
                _known.Clear();
                _index = -1;
                _adsSkipped = 0;
            }

            // Wait for the feed (a fresh tab needs a few seconds).
            var deadline = DateTime.Now + TimeSpan.FromSeconds(20);
            string status = "no_feed";
            while (DateTime.Now < deadline)
            {
                cancel.ThrowIfCancellationRequested();
                var (s, added) = await ExtractAsync(tab, 3, cancel);
                status = s;
                if (s == "ok" && added > 0) break;
                if (s == "logged_out") break;
                await Task.Delay(800, cancel);
            }
            Logger.Info($"Reader start: status={status}, posts={_posts.Count}");

            if (status == "logged_out")
                return Told("Фејсбук не е најавен во прелистувачот на помошникот, па не можам да ги читам објавите. " + Helper.ContactLine(),
                            "Понуди му кратко да го отвориш Фејсбук за него (focus_browser_tab).");
            bool empty;
            lock (_lock) empty = _posts.Count == 0;
            if (empty)
            {
                // The fast reader found nothing on a page that is not a login page: Facebook probably changed.
                Logger.Warn($"Reader found no posts (status {status}); diagnostics: {LastDiagnostics}");
                var snapshot = await CallScriptAsync(tab, "snapshot", ScriptTimeout, 6000) as JsonObject;
                var text = snapshot?["text"]?.ToString() ?? "";
                if (text.Trim().Length < 40)
                    return Told("Не можам да го прочитам Фејсбук сега. " + Helper.ContactLine(),
                                "Страницата не се вчита или Фејсбук ја сменил. Понуди му кратко да го отвориш Фејсбук за него (focus_browser_tab), за да го чита сам со NVDA.");
                return Told("Брзиот читач за Фејсбук сега не работи, па ќе ви ги читам објавите на побавен начин. " + Helper.ContactLine(),
                            "Еве го текстот на објавите од страницата (одделени со ---). Читај му ги објавите една по една од овој текст " +
                            "(кој објавил, кога, текстот, дали има слика), по една во порака, и прашај дали да продолжиш. " +
                            "Не барај нова слика од страницата за секоја објава.\n" + text);
            }

            lock (_lock) _active = true;
            ActiveChanged?.Invoke(true);
            Say(StartLine);
            ShowPost(0);
            return null;
        }
        finally
        {
            _pageLock.Release();
        }
    }

    public void Stop(bool announce)
    {
        lock (_lock)
        {
            if (!_active) return;
            _active = false;
        }
        Logger.Info("Reader stopped");
        ActiveChanged?.Invoke(false);
        if (announce) Say(StopLine);
    }

    BrowserHost.Tab? FindOrOpenTab()
    {
        var tabs = _browser.ListTabs();
        var homeTabs = tabs.Where(t => IsFacebookHome(t.Url)).ToList();
        // Prefer a logged-in home tab over a stale "Facebook - log in or sign up" tab.
        var home = homeTabs.FirstOrDefault(t => !IsLoginTitle(t.Title)) ?? homeTabs.FirstOrDefault();
        if (home != null) return home;
        try
        {
            return _browser.OpenTab(HomeUrl); // never take over a Facebook tab he is using himself
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            Logger.Error("Reader: could not open the Facebook tab", ex);
            return null;
        }
    }

    static bool IsLoginTitle(string? title) =>
        !string.IsNullOrEmpty(title) &&
        (title.Contains("log in", StringComparison.OrdinalIgnoreCase) ||
         title.Contains("sign up", StringComparison.OrdinalIgnoreCase) ||
         title.Contains("најав", StringComparison.OrdinalIgnoreCase));

    static bool IsFacebookHome(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.EndsWith("facebook.com", StringComparison.OrdinalIgnoreCase) &&
        (u.AbsolutePath is "/" or "/home.php" || u.Query.Contains("sk=h_chr"));

    // ---------------------------------------------------------------- moving

    /// <summary>Tap: the next post (loads more by scrolling when needed).</summary>
    public void Next() => _ = Task.Run(() => MoveAsync(+1));

    /// <summary>Double tap: the previous post (from memory, no page access).</summary>
    public void Previous() => _ = Task.Run(() => MoveAsync(-1));

    /// <summary>Moves and speaks; returns the spoken line (for --test-reader).</summary>
    public async Task<string> MoveAsync(int step)
    {
        if (!IsActive) return "";
        if (step < 0)
        {
            int target;
            lock (_lock) target = _index - 1;
            if (target < 0) { Say(FirstPostLine); return FirstPostLine; }
            return ShowPost(target);
        }

        lock (_lock)
            if (_index + 1 < _posts.Count) return ShowPost(_index + 1);

        if (!await _pageLock.WaitAsync(0)) return ""; // already loading: ignore the extra tap
        try
        {
            BrowserHost.Tab? tab;
            lock (_lock) tab = _tab;
            if (tab == null) return "";
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (attempt > 0 || !await HasMoreLoadedAsync(tab))
                {
                    if (attempt > 0) Earcons.Pulse(); // still loading
                    await CallScriptAsync(tab, "loadMore", ScriptTimeout);
                    await Task.Delay(1500);
                }
                var (status, added) = await ExtractAsync(tab, 3, CancellationToken.None);
                if (status != "ok")
                {
                    Logger.Warn($"Reader: extraction status {status}");
                    Say(LoadFailedLine);
                    return LoadFailedLine;
                }
                if (added > 0) lock (_lock) return ShowPost(_index + 1);
            }
            Say(NoMorePostsLine);
            return NoMorePostsLine;
        }
        finally
        {
            _pageLock.Release();
        }
    }

    /// <summary>Whether the page already has posts below the last one we know (then no scrolling is needed).</summary>
    async Task<bool> HasMoreLoadedAsync(BrowserHost.Tab tab)
    {
        var value = await CallScriptAsync(tab, "hasMore", ScriptTimeout);
        return value is JsonValue v && v.TryGetValue(out bool more) && more;
    }

    string ShowPost(int index)
    {
        Post post;
        int ads;
        lock (_lock)
        {
            if (index < 0 || index >= _posts.Count) return "";
            _index = index;
            post = _posts[index];
            ads = _adsSkipped;
            _adsSkipped = 0;
        }
        var line = (ads > 0 ? (ads == 1 ? "Прескокнав една реклама. " : $"Прескокнав {ads} реклами. ") : "") + Describe(post);
        Say(line);
        _ = ScrollToAsync(post.Key); // keeps the page near the post, so more posts load and its photo can be captured
        return line;
    }

    async Task ScrollToAsync(string key)
    {
        BrowserHost.Tab? tab;
        lock (_lock) tab = _tab;
        if (tab == null) return;
        await CallScriptAsync(tab, "scrollTo", ScriptTimeout, key);
    }

    void Say(string text)
    {
        Echo?.Invoke(text);
        _speech.Say(text);
    }

    // ---------------------------------------------------------------- what is said

    /// <summary>«Марија Петровска, пред 2 часа: …. Има слика. Споделена врска: …. 12 коментари.»</summary>
    public static string Describe(Post post)
    {
        var head = post.Author.Length > 0 ? post.Author : "Непознат автор";
        if (post.Suggested) head = "Предлог од Фејсбук: " + head;
        var time = SpokenTime(post.Time);
        if (time.Length > 0) head += ", " + time;

        var parts = new List<string>();
        var text = post.Text.Trim();
        parts.Add(text.Length > 0 ? $"{head}: {EndSentence(text)}" : EndSentence(head));
        if (post.Video) parts.Add("Има видео.");
        if (post.Images == 1) parts.Add("Има слика.");
        else if (post.Images > 1) parts.Add($"Има {post.Images} слики.");
        if (post.LinkTitle.Length > 0)
            parts.Add(EndSentence($"Споделена врска: {post.LinkTitle}{(post.LinkDomain.Length > 0 ? ", од " + post.LinkDomain : "")}"));
        var counts = new List<string>();
        if (post.Reactions.Length > 0) counts.Add(Count(post.Reactions, "реакција", "реакции"));
        if (post.Comments.Length > 0) counts.Add(Count(post.Comments, "коментар", "коментари"));
        if (post.Shares.Length > 0) counts.Add(Count(post.Shares, "споделување", "споделувања"));
        if (counts.Count > 0) parts.Add(EndSentence(string.Join(", ", counts)));
        return string.Join(" ", parts);
    }

    static string EndSentence(string text)
    {
        text = Regex.Replace(text, @"\s*\n+\s*", ". ").Trim();
        text = Regex.Replace(text, @"\.\s*\.", ".");
        return text.Length == 0 || ".!?…".Contains(text[^1]) ? text : text + ".";
    }

    /// <summary>"12" → «12 коментари», "1" → «1 коментар», "1.2K" → «1,2 илјади коментари».</summary>
    static string Count(string raw, string one, string many)
    {
        raw = raw.Trim();
        var thousands = Regex.Match(raw, @"^(\d+)[.,]?(\d*)\s*[KkКк]$");
        if (thousands.Success)
            return $"{thousands.Groups[1].Value}{(thousands.Groups[2].Value.Length > 0 ? "," + thousands.Groups[2].Value : "")} илјади {many}";
        var millions = Regex.Match(raw, @"^(\d+)[.,]?(\d*)\s*[MМ]$");
        if (millions.Success)
            return $"{millions.Groups[1].Value}{(millions.Groups[2].Value.Length > 0 ? "," + millions.Groups[2].Value : "")} милиони {many}";
        return raw == "1" ? $"1 {one}" : $"{raw} {many}";
    }

    static readonly (string Pattern, string One, string Many)[] TimeUnits =
    {
        (@"s|sec|secs|seconds?|сек", "секунда", "секунди"),
        (@"m|min|mins|minutes?|мин", "минута", "минути"),
        (@"h|hr|hrs|hours?|ч", "час", "часа"),
        (@"d|days?|д", "ден", "дена"),
        (@"w|wk|wks|weeks?|н|нед", "недела", "недели"),
        (@"y|yr|yrs|years?|г|год", "година", "години"),
    };

    static readonly string[] EnglishMonths =
        { "january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december" };

    /// <summary>«2h» / «10 hours ago» / «2 ч» → «пред 10 часа»; «Yesterday at 6:30 PM» → «вчера во 18:30»; «December 3 at 10:00 AM» → «3 декември во 10:00».</summary>
    public static string SpokenTime(string raw)
    {
        raw = raw.Replace('\u00a0', ' ').Replace('\u202f', ' ').Trim().TrimEnd('.', '·').Trim();
        if (raw.Length == 0) return "";
        var lower = raw.ToLowerInvariant();
        if (lower is "just now" or "now" or "сега" or "штотуку") return "сега";

        var compact = Regex.Match(lower, @"^(\d+)\s*([a-zа-ш]+)(?:\.|\s+ago)?$");
        if (compact.Success)
        {
            var n = int.Parse(compact.Groups[1].Value);
            foreach (var (pattern, one, many) in TimeUnits)
                if (Regex.IsMatch(compact.Groups[2].Value, $"^({pattern})$"))
                    return $"пред {n} {(n == 1 ? one : many)}";
        }

        var text = Regex.Replace(raw, @"\b(\d{1,2}):(\d{2})\s*([AaPp][Mm])\b", m =>
        {
            int hour = int.Parse(m.Groups[1].Value) % 12 + (m.Groups[3].Value.ToLowerInvariant() == "pm" ? 12 : 0);
            return $"{hour}:{m.Groups[2].Value}";
        });
        text = Regex.Replace(text, @"^yesterday\b", "вчера", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\bat\b", "во", RegexOptions.IgnoreCase);
        for (int i = 0; i < EnglishMonths.Length; i++)
        {
            var month = Macedonian.DateTimeFormat.MonthGenitiveNames[i].Length > 0 ? Macedonian.DateTimeFormat.MonthGenitiveNames[i] : Macedonian.DateTimeFormat.MonthNames[i];
            // "December 3" → "3 декември"
            text = Regex.Replace(text, $@"\b{EnglishMonths[i]}\s+(\d{{1,2}})\b", m => $"{m.Groups[1].Value} {month}", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, $@"\b{EnglishMonths[i]}\b", month, RegexOptions.IgnoreCase);
        }
        return char.ToLower(text[0], Macedonian) + text[1..];
    }

    // ---------------------------------------------------------------- the current post (for Claude)

    /// <summary>One line about the current post for Claude's context, or null outside reader mode.</summary>
    public string? CurrentPostContext()
    {
        lock (_lock)
        {
            if (!_active || _index < 0 || _index >= _posts.Count) return null;
            var p = _posts[_index];
            var text = Regex.Replace(p.Text, @"\s+", " ").Trim();
            if (text.Length > 300) text = text[..299] + "…";
            var media = p.Video ? " Има видео." : p.Images > 0 ? $" Има {(p.Images == 1 ? "слика" : $"{p.Images} слики")}." : "";
            if (p.Alts.Count > 0) media += $" Опис од Фејсбук: {string.Join(" / ", p.Alts.Take(3))}.";
            return $"[Режим за читање Фејсбук. Тековна објава ({_index + 1}. по ред): {p.Author}, {SpokenTime(p.Time)}: „{text}“.{media} " +
                   "Барањето е за оваа објава: користи facebook_post_image, facebook_post_comments, facebook_post_like или facebook_post_comment. " +
                   "Ако барањето не е за објавата, прво повикај facebook_reader_stop.]";
        }
    }

    public string CurrentAuthor { get { lock (_lock) return _active && _index >= 0 && _index < _posts.Count ? _posts[_index].Author : ""; } }

    (BrowserHost.Tab Tab, Post Post)? Current()
    {
        lock (_lock)
            return _active && _tab != null && _index >= 0 && _index < _posts.Count ? (_tab, _posts[_index]) : null;
    }

    const string NotActiveText = "Режимот за читање Фејсбук не е вклучен. Ако тој сака да чита Фејсбук, повикај facebook_reader_start.";
    const string PostGoneText = "Објавата повеќе не е на страницата (Фејсбук ја отстранил при лизгање). Кажи му дека не можеш да ја најдеш.";

    /// <summary>facebook_post_image: a screenshot of the current post's photo (or video frame) plus Facebook's own photo description.</summary>
    public async Task<McpHttpServer.ToolResult> CaptureImageAsync(CancellationToken cancel)
    {
        if (Current() is not var (tab, post)) return McpHttpServer.ToolResult.Text(NotActiveText, true);
        await _pageLock.WaitAsync(cancel);
        try
        {
            var area = await CallScriptAsync(tab, "imageArea", ScriptTimeout, post.Key) as JsonObject;
            if (area == null) return McpHttpServer.ToolResult.Text(PostGoneText, true);
            if (area["status"]?.ToString() == "no_media") return McpHttpServer.ToolResult.Text("Оваа објава нема слика ни видео.");
            await Task.Delay(700, cancel); // let lazy images load after scrolling
            area = await CallScriptAsync(tab, "imageArea", ScriptTimeout, post.Key) as JsonObject ?? area;

            double x = Num(area, "x"), y = Num(area, "y"), w = Num(area, "width"), h = Num(area, "height");
            double scale = Math.Min(1.0, 1100 / Math.Max(1, Math.Max(w, h)));
            var shot = await _browser.CallAsync(tab, "Page.captureScreenshot", new JsonObject
            {
                ["format"] = "png",
                ["clip"] = new JsonObject { ["x"] = x, ["y"] = y, ["width"] = w, ["height"] = h, ["scale"] = scale },
            }, TimeSpan.FromSeconds(10));
            var alts = (area["alts"] as JsonArray ?? new JsonArray()).Select(a => a?.ToString() ?? "").Where(a => a.Length > 0).ToList();
            var altText = alts.Count > 0 ? $" Фејсбук ја опишува вака (на англиски или македонски): {string.Join(" / ", alts)}." : "";
            if (shot?["data"]?.ToString() is not { Length: > 0 } data)
                return McpHttpServer.ToolResult.Text($"Не успеав да ја сликам сликата.{altText}", alts.Count == 0);
            return McpHttpServer.ToolResult.TextAndImage(
                $"Слика од објавата на {post.Author}.{altText} Опиши ја кратко на македонски: прво што е најважно.", Convert.FromBase64String(data));
        }
        finally
        {
            _pageLock.Release();
        }
    }

    /// <summary>facebook_post_comments: opens the comments of the current post and returns the first ones as text.</summary>
    public async Task<McpHttpServer.ToolResult> ReadCommentsAsync(CancellationToken cancel)
    {
        if (Current() is not var (tab, post)) return McpHttpServer.ToolResult.Text(NotActiveText, true);
        await _pageLock.WaitAsync(cancel);
        try
        {
            var result = await CallScriptAsync(tab, "comments", TimeSpan.FromSeconds(15), post.Key) as JsonObject;
            if (result == null) return McpHttpServer.ToolResult.Text(PostGoneText, true);
            var comments = (result["comments"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            if (comments.Count == 0) return McpHttpServer.ToolResult.Text("Оваа објава нема коментари (или не можам да ги најдам).");
            var lines = comments.Select(c => $"- {c["author"]}{(c["time"]?.ToString() is { Length: > 0 } t ? $" ({SpokenTime(t)})" : "")}: {c["text"]}");
            return McpHttpServer.ToolResult.Text($"Коментари на објавата од {post.Author} (првите {comments.Count}):\n{string.Join("\n", lines)}\n" +
                                                 "Читај му ги по два-три, па прашај дали да продолжиш.");
        }
        finally
        {
            _pageLock.Release();
        }
    }

    /// <summary>facebook_post_like: presses Like on the current post (does nothing if it is already liked).</summary>
    public async Task<McpHttpServer.ToolResult> LikeAsync(CancellationToken cancel)
    {
        if (Current() is not var (tab, post)) return McpHttpServer.ToolResult.Text(NotActiveText, true);
        await _pageLock.WaitAsync(cancel);
        try
        {
            var result = await CallScriptAsync(tab, "like", ScriptTimeout, post.Key) as JsonObject;
            return result?["status"]?.ToString() switch
            {
                "liked" => McpHttpServer.ToolResult.Text($"Ставено е „Ми се допаѓа“ на објавата од {post.Author}."),
                "already" => McpHttpServer.ToolResult.Text("Оваа објава веќе ја имате лајкнато."),
                "no_button" => McpHttpServer.ToolResult.Text("Не го најдов копчето „Ми се допаѓа“ на оваа објава.", true),
                _ => McpHttpServer.ToolResult.Text(PostGoneText, true),
            };
        }
        finally
        {
            _pageLock.Release();
        }
    }

    /// <summary>
    /// facebook_post_comment: writes a comment under the current post and sends it. The app's PermissionGate has
    /// already read it back to him and he said yes. Text is typed with CDP Input.insertText (works with
    /// Facebook's editor), then Enter.
    /// </summary>
    public async Task<McpHttpServer.ToolResult> CommentAsync(string text, CancellationToken cancel)
    {
        if (Current() is not var (tab, post)) return McpHttpServer.ToolResult.Text(NotActiveText, true);
        if (text.Trim().Length == 0) return McpHttpServer.ToolResult.Text("Нема текст за коментарот.", true);
        await _pageLock.WaitAsync(cancel);
        try
        {
            var box = await CallScriptAsync(tab, "focusCommentBox", TimeSpan.FromSeconds(10), post.Key) as JsonObject;
            if (box?["status"]?.ToString() != "focused")
                return McpHttpServer.ToolResult.Text("Не го најдов полето за коментар на оваа објава. Коментарот не е испратен.", true);
            await _browser.CallAsync(tab, "Input.insertText", new JsonObject { ["text"] = text.Trim() }, ScriptTimeout);
            await Task.Delay(400, cancel);
            var typed = await CallScriptAsync(tab, "activeBoxText", ScriptTimeout);
            if (typed?.ToString() is not { Length: > 0 } inBox || !inBox.Contains(text.Trim()[..Math.Min(20, text.Trim().Length)]))
                return McpHttpServer.ToolResult.Text("Текстот не се внесе во полето за коментар. Коментарот не е испратен.", true);
            foreach (var type in new[] { "keyDown", "keyUp" })
                await _browser.CallAsync(tab, "Input.dispatchKeyEvent", new JsonObject
                {
                    ["type"] = type, ["key"] = "Enter", ["code"] = "Enter", ["windowsVirtualKeyCode"] = 13, ["nativeVirtualKeyCode"] = 13,
                    ["text"] = type == "keyDown" ? "\r" : null,
                }, ScriptTimeout);
            await Task.Delay(1500, cancel);
            var after = await CallScriptAsync(tab, "activeBoxText", ScriptTimeout);
            bool sent = after?.ToString() is not { Length: > 0 } left || !left.Contains(text.Trim()[..Math.Min(20, text.Trim().Length)]);
            return sent
                ? McpHttpServer.ToolResult.Text($"Коментарот е испратен на објавата од {post.Author}.")
                : McpHttpServer.ToolResult.Text("Коментарот е внесен, но не знам дали е испратен. Кажи му го тоа.", true);
        }
        finally
        {
            _pageLock.Release();
        }
    }

    // ---------------------------------------------------------------- extraction

    /// <summary>Reads up to maxNew new posts from the page into _posts. Returns the page status and how many were added.</summary>
    async Task<(string Status, int Added)> ExtractAsync(BrowserHost.Tab tab, int maxNew, CancellationToken cancel)
    {
        string[] known;
        lock (_lock) known = _known.ToArray();
        var value = await CallScriptAsync(tab, "extract", TimeSpan.FromSeconds(15), known, maxNew) as JsonObject;
        cancel.ThrowIfCancellationRequested();
        if (value == null) return ("script_failed", 0);
        var status = value["status"]?.ToString() ?? "script_failed";
        LastDiagnostics = value["diagnostics"]?.ToJsonString() ?? "";
        Logger.Info($"Reader extract: status={status} diagnostics={LastDiagnostics}");
        if (status != "ok") return (status, 0);

        int added = 0;
        lock (_lock)
        {
            foreach (var item in (value["posts"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                var key = item["key"]?.ToString() ?? "";
                if (key.Length == 0 || !_known.Add(key)) continue;
                if (item["ad"]?.GetValue<bool>() == true) { _adsSkipped++; Logger.Info("Reader: skipped an ad"); continue; }
                _posts.Add(new Post(
                    key,
                    Str(item, "author"), Str(item, "time"), Str(item, "text"),
                    item["images"]?.GetValue<int>() ?? 0, item["video"]?.GetValue<bool>() ?? false,
                    (item["alts"] as JsonArray ?? new JsonArray()).Select(a => a?.ToString() ?? "").Where(a => a.Length > 0).ToList(),
                    Str(item, "linkTitle"), Str(item, "linkDomain"),
                    Str(item, "comments"), Str(item, "shares"), Str(item, "reactions"),
                    item["suggested"]?.GetValue<bool>() ?? false));
                added++;
            }
        }
        return (status, added);
    }

    static string Str(JsonObject o, string name) => o[name]?.ToString().Trim() ?? "";
    static double Num(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue(out double d) ? d : 0;

    // ---------------------------------------------------------------- the page script (agent/readers/facebook.js)

    /// <summary>Calls one function of agent/readers/facebook.js in the tab (see PageScripts).</summary>
    Task<JsonNode?> CallScriptAsync(BrowserHost.Tab tab, string function, TimeSpan timeout, params object[] args) =>
        PageScripts.CallAsync(_browser, tab, "facebook", function, timeout, args);
}
