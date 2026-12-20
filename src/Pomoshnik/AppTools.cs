using System.Text.Json.Nodes;

namespace Pomoshnik;

/// <summary>
/// The tools of the in-app MCP server "pomoshnik" (tool names mcp__pomoshnik__*; rules in ToolRules.cs).
/// Includes read-only helpers, Facebook/universal reading modes, YouTube control, fast app/window management,
/// focus handoff, and safe voice-controlled settings.
/// Descriptions are in English for Claude; results are Macedonian text he can be told.
/// </summary>
static class AppTools
{
    public static IEnumerable<McpHttpServer.Tool> Create(
        BrowserHost browser,
        FacebookReader reader,
        YouTubePlayer youtube,
        ReadingQueue readingQueue,
        SettingsController settingsController,
        Action onHandoff)
    {
        static McpHttpServer.ToolResult Text(string text, bool error = false) => McpHttpServer.ToolResult.Text(text, error);
        static string Arg(JsonObject args, string name) => args[name] is JsonValue v && v.TryGetValue(out string? s) ? s.Trim() : "";
        static string ScalarArg(JsonObject args, string name) => args[name] switch
        {
            JsonValue v when v.TryGetValue(out string? s) => s.Trim(),
            JsonValue v => v.ToString().Trim(),
            _ => "",
        };

        yield return new("facebook_reader_start",
            "Start the app's Facebook reader mode: the app itself reads his Facebook feed aloud post by post (no AI per post) " +
            "and he moves with the Right Ctrl key. Use it when he wants Facebook read to him («прочитај ми го Фејсбук», «што има ново на Фејсбук»). " +
            "On success write nothing more and end your turn: the app is already speaking. On failure the result says why; tell him briefly.",
            McpHttpServer.Schema(),
            async (_, cancel) =>
            {
                var problem = await reader.StartAsync(cancel);
                return problem == null
                    ? Text("Режимот за читање е вклучен и апликацијата веќе ја чита првата објава. Не пишувај ништо повеќе; заврши.")
                    : Text(problem, error: true);
            }, ReadOnly: false);

        yield return new("facebook_reader_stop",
            "Leave Facebook reader mode. Call it first when, in reader mode, he asks for something unrelated to the current post.",
            McpHttpServer.Schema(),
            (_, _) =>
            {
                reader.Stop(announce: true);
                return Task.FromResult(Text("Режимот за читање Фејсбук е исклучен."));
            }, ReadOnly: false);

        yield return new("facebook_post_image",
            "In Facebook reader mode: a picture of the current post's photo or video frame, plus Facebook's own photo description. Use it for «опиши ја сликата».",
            McpHttpServer.Schema(),
            (_, cancel) => reader.CaptureImageAsync(cancel), ReadOnly: true);

        yield return new("facebook_post_comments",
            "In Facebook reader mode: the first comments of the current post (author, time, text).",
            McpHttpServer.Schema(),
            (_, cancel) => reader.ReadCommentsAsync(cancel), ReadOnly: true);

        yield return new("facebook_post_like",
            "In Facebook reader mode: press Like on the current post. Only when he asks («лајкни го», «стави ми се допаѓа»).",
            McpHttpServer.Schema(),
            (_, cancel) => reader.LikeAsync(cancel), ReadOnly: false);

        yield return new("facebook_post_comment",
            "In Facebook reader mode: write a comment under the current post and send it. The app reads it back to him and asks yes or no first; " +
            "do not ask him yourself. Pass exactly the words he wants to post.",
            McpHttpServer.Schema(("text", "string", "The comment text, in his words", true)),
            (args, cancel) => reader.CommentAsync(Arg(args, "text"), cancel), ReadOnly: false);

        yield return new("youtube_play",
            "Play music or a video on YouTube in one step: the app searches YouTube, opens result number pick (default 1, the first " +
            "real video, no ads or Shorts) in a background tab and makes sure it plays. Returns what is playing and the next results. " +
            "Use it first for «пушти …». For «друга» call it again with the same query and the next pick.",
            McpHttpServer.Schema(("query", "string", "What to search for, e.g. the artist and song", true),
                                 ("pick", "integer", "Which result to play, starting at 1", false)),
            (args, cancel) =>
            {
                int pick = args["pick"] is JsonValue p && p.TryGetValue(out int n) ? n
                         : args["pick"] is JsonValue ps && ps.TryGetValue(out string? s) && int.TryParse(s, out var m) ? m : 1;
                return youtube.PlayAsync(Arg(args, "query"), pick, cancel);
            }, ReadOnly: false);

        yield return new("youtube_control",
            "Control the YouTube video that is playing, without bringing Chrome to the front. action: pause, play, next, previous, " +
            "volume_up, volume_down, mute (toggles), forward (+10 s), back (-10 s), status (what is playing and the time).",
            McpHttpServer.Schema(("action", "string", "pause | play | next | previous | volume_up | volume_down | mute | forward | back | status", true)),
            (args, cancel) => youtube.ControlAsync(Arg(args, "action"), cancel), ReadOnly: false);

        yield return new("focus_browser_tab",
            "Hand a page over to him: bring the assistant's Chrome window to the front with the tab whose address or title matches, " +
            "so his screen reader lands on it (opens the address in a new tab if it is a URL and no tab matches). " +
            "Use it for «отвори Фејсбук» when he wants to use Facebook himself, and for «покажи ми» / «дај ми контрола». " +
            "This is the only way the assistant's Chrome comes to the front; never use it for pages he does not need to use himself.",
            McpHttpServer.Schema(("url_or_title", "string", "Part of the tab's address or title (e.g. facebook.com, YouTube), or a full URL", true)),
            (args, _) => Task.FromResult(FocusTab(browser, Arg(args, "url_or_title"), onHandoff)), ReadOnly: false);

        yield return new("weather",
            "Weather now and the forecast for the next 7 days (Open-Meteo), with the weather already in Macedonian words. " +
            "Use it first for any weather question («какво ќе биде времето утре», «дали ќе врне»), not WebSearch. " +
            "place: a town or city in Macedonian or Latin letters (empty = his city from his profile, else Skopje). " +
            "day: денес, утре, задутре, a weekday (сабота), викенд, or yyyy-MM-dd; empty for the next days.",
            McpHttpServer.Schema(("place", "string", "Town or city, e.g. Скопје, Битола, Охрид; empty for his own city", false),
                                 ("day", "string", "денес | утре | задутре | a weekday | викенд | yyyy-MM-dd; empty for all days", false)),
            (args, cancel) => Weather.GetAsync(Arg(args, "place"), Arg(args, "day"), cancel), ReadOnly: true);

        yield return new("find_contact",
            "Look up a person in his contact list by a spoken name or nickname (Cyrillic or Latin, misheard spellings are fine). " +
            "Use it for any person's name before emailing or messaging. If several candidates come back, ask him which one.",
            McpHttpServer.Schema(("name", "string", "The name as he said it", true)),
            (args, _) => Task.FromResult(Text(UserFiles.FindContact(Arg(args, "name")))), ReadOnly: true);

        yield return new("about_user",
            "What the helper wrote about him: name, city, favourite YouTube channels, radio/TV and sites, notes.",
            McpHttpServer.Schema(),
            (_, _) => Task.FromResult(Text(UserFiles.AboutUser())), ReadOnly: true);

        // The document search cache starts filling in the background as soon as the server exists (app start).
        DocumentIndex.StartBackground();

        yield return new("find_documents",
            "Find his documents by what they are about or by their name, anywhere in his folders (Documents, Desktop, Downloads, " +
            "OneDrive, Pictures and the rest of his user folder, other data drives; never system or program folders). " +
            "Use it for ANY request to find, look for or open a document or file («најди го договорот со Марко», «каде ми е фактурата за струја»); " +
            "never search with the desktop tools or File Explorer. It searches the text inside PDF, Word, OpenDocument, RTF and text files, " +
            "Cyrillic or Latin, any word form. Returns up to 5 results, best first: name, place, date, a short excerpt and the full path for read_document.",
            McpHttpServer.Schema(
                ("query", "string", "The words he said about the content or the name, as he said them (people, subject, company…); leave out words like документ, фајл, најди", true),
                ("modified_after", "string", "yyyy-MM-dd, only when he mentions a time («минатата недела», «во ноември»); compute it from the date in the context line", false),
                ("modified_before", "string", "yyyy-MM-dd, the end of that time; empty for up to today", false),
                ("kind", "string", "word | pdf | text | any (default any)", false)),
            (args, _) => Task.Run(() =>
            {
                static DateTime? Date(string s) =>
                    DateTime.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var d) ? d.Date : null;
                var after = Date(Arg(args, "modified_after"));
                var before = Date(Arg(args, "modified_before"));
                var result = DocumentIndex.Find(Arg(args, "query"), after, before, Arg(args, "kind"));
                Logger.Info($"find_documents: {result.Hits.Count} hits in {result.TotalMs} ms (cache {result.CacheMs} ms, index {result.IndexMs} ms {result.IndexStatus}, " +
                            $"read {result.Extracted}, {result.Documents} documents, {result.Pending} unread)");
                return Text(DocumentIndex.Format(result, after, before));
            }), ReadOnly: true);

        yield return new("list_documents",
            "List his documents (PDF, Word, OpenDocument, RTF, text) in one folder, newest first, optionally filtered by file name. " +
            "To find a document by what it is about, use find_documents instead.",
            McpHttpServer.Schema(
                ("folder", "string", "Downloads, Documents, Desktop, Pictures, OneDrive, another folder in his user folder, or empty for all", false),
                ("query", "string", "Words from the file name, or empty", false)),
            (args, _) => Task.FromResult(Text(Documents.List(Arg(args, "folder"), Arg(args, "query")))), ReadOnly: true);

        yield return new("read_document",
            "Read one of his documents (PDF, .docx, .odt, .rtf, .txt, .md) in parts of about 2500 characters. " +
            "For scanned PDFs without text, returns the scanned page image so you can read it aloud. " +
            "Give the full path from find_documents or list_documents, or words from the file name. Read him a little at a time.",
            McpHttpServer.Schema(
                ("path_or_name", "string", "Full path, or words from the file name", true),
                ("part", "integer", "Which part (or page for scanned PDFs), starting at 1", false)),
            (args, _) => Task.Run(() =>
            {
                int part = args["part"] is JsonValue p && p.TryGetValue(out int n) ? n
                         : args["part"] is JsonValue ps && ps.TryGetValue(out string? s) && int.TryParse(s, out var m) ? m : 1;
                var (text, imageBytes, mimeType) = Documents.ReadWithMedia(Arg(args, "path_or_name"), part);
                return imageBytes is { Length: > 0 }
                    ? McpHttpServer.ToolResult.TextAndImage(text, imageBytes, mimeType ?? "image/png")
                    : Text(text);
            }), ReadOnly: true);

        yield return new("open_app",
            "Open a Windows program in one fast step (Calculator, Word, Excel, PowerPoint, File Explorer, Notepad, Chrome, Viber, " +
            "WhatsApp, Skype, Teams, Spotify, Settings, Control Panel, or any installed Start Menu app) and bring its window to the front " +
            "for NVDA. Use this first instead of mcp__desktop__App; fall back to mcp__desktop__App only if this tool reports it was not found.",
            McpHttpServer.Schema(("name", "string", "Program name in Macedonian or English, e.g. Word, калкулатор, Viber", true)),
            (args, _) =>
            {
                var name = Arg(args, "name");
                if (name.Length == 0) return Task.FromResult(Text("Кажи која програма да ја отворам.", error: true));
                var outcome = FastCommands.LaunchByName(name);
                if (outcome == null)
                    return Task.FromResult(Text($"Не најдов инсталирана програма „{name}“ преку брзото отворање. Обиди се со mcp__desktop__App или кажи му дека не е инсталирана.", error: true));
                onHandoff();
                return Task.FromResult(Text(outcome.Spoken));
            }, ReadOnly: false);

        yield return new("list_windows",
            "Instantly list visible open top-level windows with their titles and process names (takes ~5 ms). " +
            "Use this instead of a slow desktop Snapshot whenever you only need to see which programs/windows are open.",
            McpHttpServer.Schema(),
            (_, _) =>
            {
                var windows = WindowFocus.ListWindows();
                if (windows.Count == 0) return Task.FromResult(Text("Нема отворени прозорци."));
                var fg = WindowFocus.Foreground();
                var lines = windows.Select(w => $"- {w.Title} ({w.ProcessName}){(w.Handle == fg ? " [активен]" : "")}");
                return Task.FromResult(Text("Отворени прозорци:\n" + string.Join("\n", lines)));
            }, ReadOnly: true);

        yield return new("focus_window",
            "Bring an already-open window to the front and hand keyboard/NVDA focus over to it, matching by window title or program name.",
            McpHttpServer.Schema(("query", "string", "Part of the window title or program name, e.g. Word, Chrome, Viber, Бележник", true)),
            (args, _) =>
            {
                var query = Arg(args, "query");
                if (query.Length == 0) return Task.FromResult(Text("Кажи на кој прозорец да се префрлам.", error: true));
                bool focused = WindowFocus.FocusWindowByQuery(query);
                if (!focused)
                    return Task.FromResult(Text($"Не најдов отворен прозорец „{query}“ или Windows не дозволи префрлање.", error: true));
                onHandoff();
                return Task.FromResult(Text($"Прозорецот „{query}“ е напред и фокусот е на него."));
            }, ReadOnly: false);

        yield return new("read_queue_start",
            "Start the app's universal tap-to-read mode for any long email, web article, or document excerpt: the app splits the text " +
            "into natural chunks and reads the first part immediately; he taps Right Ctrl for the next part and double-taps for the previous part " +
            "with zero AI latency. On success write nothing more and end your turn: the app is already reading.",
            McpHttpServer.Schema(
                ("title", "string", "Short Macedonian title of what is being read (email subject, article title, document name)", true),
                ("text", "string", "Full plain text to read aloud chunk by chunk (no markdown)", true)),
            (args, _) =>
            {
                var title = Arg(args, "title");
                var text = Arg(args, "text");
                if (text.Length == 0) return Task.FromResult(Text("Нема текст за читање.", error: true));
                readingQueue.Start(title, text);
                return Task.FromResult(readingQueue.IsActive
                    ? Text($"Режимот за читање е вклучен ({readingQueue.ChunkCount} дела) и апликацијата веќе го чита првиот дел. Не пишувај ништо повеќе; заврши.")
                    : Text("Текстот беше краток и апликацијата веќе го прочита одеднаш. Не пишувај ништо повеќе; заврши."));
            }, ReadOnly: false);

        yield return new("read_queue_stop",
            "Leave the universal tap-to-read mode. Call it first when he is in reading mode and asks for something unrelated.",
            McpHttpServer.Schema(),
            (_, _) =>
            {
                readingQueue.Stop(announce: true);
                return Task.FromResult(Text("Режимот за читање е исклучен."));
            }, ReadOnly: false);

        yield return new("get_status",
            "Get a concise Macedonian summary of Pomoshnik's current status: NVDA bridge connection, assistant voice pitch/rate, " +
            "fast speech recognition, auto-listen, audio ducking, model/effort, profile city/helper, and quota/rate-limit info.",
            McpHttpServer.Schema(),
            (_, _) => Task.FromResult(Text(settingsController.GetStatusSummary())), ReadOnly: true);

        var changeSettingSchema = McpHttpServer.Schema(
            ("action", "string", "set | undo | reset_voice | add_contact | update_contact | delete_contact", true),
            ("key", "string", "For action=set: assistantRateOffset | assistantPitchOffset | assistantVoice | nvdaRate | nvdaVolume | duckLevel | earconVolume | sttRealtime | announceFocusAfterTurn | autoListenAfterQuestion | idleResetMinutes | city | helperName | helperPhone | model | effort", false),
            ("value", "string", "For action=set: new value (e.g. faster, slower, higher, deeper, louder, quieter, +10, -10, pitch, same, true, false, or number/text)", false),
            ("name", "string", "For contact actions: full name of the contact", false),
            ("note", "string", "For add_contact / update_contact: short note about the person", false));
        var csProps = (JsonObject)changeSettingSchema["properties"]!;
        csProps["nicknames"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "For contact actions: list of nicknames" };
        csProps["emails"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "For contact actions: list of email addresses" };
        csProps["phones"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "For contact actions: list of phone numbers" };

        yield return new("change_setting",
            "Change a Pomoshnik or NVDA setting, revert the last setting change (action=undo), reset the assistant voice (action=reset_voice), " +
            "or add/update/delete a contact in contacts.json. Risky changes (contacts, helper info, model, effort) are automatically confirmed with the user by the app.",
            changeSettingSchema,
            async (args, _) =>
            {
                var (ok, spoken, _) = await settingsController.ExecuteAsync(
                    Arg(args, "action"),
                    Arg(args, "key"),
                    ScalarArg(args, "value"),
                    args);
                return Text(spoken, error: !ok);
            }, ReadOnly: false);
    }

    static McpHttpServer.ToolResult FocusTab(BrowserHost browser, string query, Action onHandoff)
    {
        if (query.Length == 0) return McpHttpServer.ToolResult.Text("Кажи кое јазиче.", true);
        try
        {
            browser.EnsureRunning();
        }
        catch (BrowserHost.BrowserException ex)
        {
            return McpHttpServer.ToolResult.Text(ex.SpokenMessage, true);
        }

        var tabs = browser.ListTabs();
        var needle = query.ToLowerInvariant();
        bool isUrl = Uri.TryCreate(query, UriKind.Absolute, out var asUri) && asUri.Scheme.StartsWith("http");
        var host = isUrl ? asUri!.Host.Replace("www.", "") : needle.Replace("www.", "");
        var tab = tabs.FirstOrDefault(t => isUrl && t.Url.TrimEnd('/').Equals(query.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
               ?? tabs.FirstOrDefault(t => Uri.TryCreate(t.Url, UriKind.Absolute, out var u) && u.Host.Replace("www.", "").Contains(host))
               ?? tabs.FirstOrDefault(t => t.Title.Contains(query, StringComparison.OrdinalIgnoreCase));
        if (tab == null)
        {
            if (!isUrl && !query.Contains('.')) return McpHttpServer.ToolResult.Text($"Нема отворено јазиче „{query}“.", true);
            try { tab = browser.OpenTab(isUrl ? query : "https://" + query); }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
            {
                return McpHttpServer.ToolResult.Text("Не можам да ја отворам страницата.", true);
            }
            Thread.Sleep(1500); // let the page start loading before NVDA lands on it
        }
        onHandoff(); // this turn moved the foreground on purpose: do not give it back at the end
        bool focused = browser.FocusTab(tab);
        Logger.Info($"focus_browser_tab {tab.Url}: {(focused ? "in front" : "could not take the foreground")}");
        return focused
            ? McpHttpServer.ToolResult.Text("Јазичето е напред и NVDA е на него. Кажи му само кратко дека е отворено и дека е негово (на пример «Фејсбук е отворен, ваш е.»), и не прави ништо повеќе.")
            : McpHttpServer.ToolResult.Text($"Јазичето е избрано, но Windows не дозволи прозорецот да дојде напред. Кажи му да притисне Alt+Tab до прозорецот на {AppPaths.BrowserDisplayName}.", true);
    }
}
