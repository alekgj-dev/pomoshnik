using System.Text.RegularExpressions;

namespace Pomoshnik;

/// <summary>
/// Which tools the agent may use, and which actions the app (not Claude) must confirm with the user.
/// This file is only the table and the word patterns; PermissionGate.cs applies them.
///
///   Allow    the app allows it at once (read-only and navigation tools)
///   Check    the app looks at the input (element, typed text, key, current page or window) and asks the user
///            only when it matches the risky patterns below
///   Confirm  the app always asks the user first
///   Connector a Google connector tool: read-only names are allowed, sending/changing ones are confirmed
///   Deny     never allowed; the reason is passed back to Claude
///
/// A tool that matches no row is denied. Hard-blocked tools (shell, file system, page JavaScript) are also
/// removed on the command line, see ClaudeSession.DisallowedTools.
/// </summary>
static class ToolRules
{
    public enum Kind { Allow, Check, Confirm, Connector, Deny }

    public sealed record Rule(string Tool, Kind Kind, string? DenyReason = null);

    /// <summary>Rows are matched in order; a trailing * matches any rest of the name.</summary>
    public static readonly Rule[] Table =
    {
        // Browser (Playwright MCP): reading and moving around.
        new("mcp__browser__browser_snapshot", Kind.Allow),
        new("mcp__browser__browser_navigate", Kind.Allow),
        new("mcp__browser__browser_navigate_back", Kind.Allow),
        new("mcp__browser__browser_tabs", Kind.Allow),
        new("mcp__browser__browser_take_screenshot", Kind.Allow),
        new("mcp__browser__browser_wait_for", Kind.Allow),
        new("mcp__browser__browser_hover", Kind.Allow),
        new("mcp__browser__browser_find", Kind.Allow),
        new("mcp__browser__browser_resize", Kind.Allow),
        new("mcp__browser__browser_console_messages", Kind.Allow),
        new("mcp__browser__browser_network_request*", Kind.Allow),
        new("mcp__browser__browser_handle_dialog", Kind.Allow),
        new("mcp__browser__browser_emulate_media", Kind.Allow),
        new("mcp__browser__browser_close", Kind.Allow),
        new("mcp__browser__browser_drag", Kind.Allow),
        new("mcp__browser__browser_drop", Kind.Allow),
        // Browser: acting on the page.
        new("mcp__browser__browser_click", Kind.Check),
        new("mcp__browser__browser_type", Kind.Check),
        new("mcp__browser__browser_press_key", Kind.Check),
        new("mcp__browser__browser_fill_form", Kind.Check),
        new("mcp__browser__browser_select_option", Kind.Check),
        new("mcp__browser__browser_file_upload", Kind.Confirm),

        // Desktop (Windows-MCP): reading and moving around.
        new("mcp__desktop__Snapshot", Kind.Allow),
        new("mcp__desktop__Screenshot", Kind.Allow),
        new("mcp__desktop__Scrape", Kind.Allow),
        new("mcp__desktop__Scroll", Kind.Allow),
        new("mcp__desktop__Move", Kind.Allow),
        new("mcp__desktop__Wait", Kind.Allow),
        new("mcp__desktop__WaitFor", Kind.Allow),
        new("mcp__desktop__ControlStatus", Kind.Allow),
        new("mcp__desktop__DisplayInventory", Kind.Allow),
        new("mcp__desktop__Notification", Kind.Allow),
        new("mcp__desktop__Clipboard", Kind.Allow),
        // Desktop: acting (shell escapes are denied inside the Check, see ShellProgram/TerminalWindow).
        new("mcp__desktop__App", Kind.Check),
        new("mcp__desktop__Shortcut", Kind.Check),
        new("mcp__desktop__Type", Kind.Check),
        new("mcp__desktop__Click", Kind.Check),
        new("mcp__desktop__MultiEdit", Kind.Check),
        new("mcp__desktop__MultiSelect", Kind.Check),
        new("mcp__desktop__FileSystem", Kind.Check),  // only in his folders; replacing asked, delete refused (PermissionGate.CheckFileSystem)

        // Claude Code's own web tools, for information and research without Chrome. WebFetch is checked:
        // a URL that seems to carry data out (prompt injection) is denied, see PermissionGate.CheckWebFetch.
        new("WebSearch", Kind.Allow),
        new("WebFetch", Kind.Check),

        // Claude Code's own file tools, only inside his folders (DocumentScope: never AppData, hidden, system or program
        // folders), see PermissionGate.CheckFiles: reading and searching are free, a NEW file is free, changing or
        // replacing one of his files is read back and confirmed, programs and scripts are never written.
        new("Read", Kind.Check),
        new("Glob", Kind.Check),
        new("Grep", Kind.Check),
        new("Write", Kind.Check),
        new("Edit", Kind.Check),

        // The app's own server (McpHttpServer + AppTools): read-only tools, the reader and the focus handoff.
        new("mcp__pomoshnik__find_contact", Kind.Allow),
        new("mcp__pomoshnik__about_user", Kind.Allow),
        new("mcp__pomoshnik__find_documents", Kind.Allow),
        new("mcp__pomoshnik__list_documents", Kind.Allow),
        new("mcp__pomoshnik__read_document", Kind.Allow),
        new("mcp__pomoshnik__focus_browser_tab", Kind.Allow),
        new("mcp__pomoshnik__youtube_play", Kind.Allow),
        new("mcp__pomoshnik__youtube_control", Kind.Allow),
        new("mcp__pomoshnik__facebook_reader_start", Kind.Allow),
        new("mcp__pomoshnik__facebook_reader_stop", Kind.Allow),
        new("mcp__pomoshnik__facebook_post_image", Kind.Allow),
        new("mcp__pomoshnik__facebook_post_comments", Kind.Allow),
        new("mcp__pomoshnik__facebook_post_like", Kind.Allow),       // reversible, he asked for it
        new("mcp__pomoshnik__facebook_post_comment", Kind.Confirm),  // posts in his name: the app reads it back
        new("mcp__pomoshnik__weather", Kind.Allow),                  // Open-Meteo forecast, read-only
        new("mcp__pomoshnik__open_program", Kind.Allow),       // FastCommands resolver: shells and uninstallers are never started
        new("mcp__pomoshnik__list_windows", Kind.Allow),
        new("mcp__pomoshnik__focus_window", Kind.Allow),
        new("mcp__pomoshnik__read_queue_start", Kind.Allow),
        new("mcp__pomoshnik__read_queue_stop", Kind.Allow),
        new("mcp__pomoshnik__get_status", Kind.Allow),
        new("mcp__pomoshnik__change_setting", Kind.Check),
        new("mcp__pomoshnik__create_document", Kind.Allow),     // a NEW file in his folders, never overwrites
        new("mcp__pomoshnik__append_to_document", Kind.Allow),  // adds at the end of his document, removes nothing
        new("mcp__pomoshnik__delete_to_recycle_bin", Kind.Check), // read back and confirmed, to the Recycle Bin only

        // claude.ai Google connectors (Gmail, Google Calendar, Google Drive). Every other connector is denied.
        new("mcp__claude_ai_Gmail__*", Kind.Connector),
        new("mcp__claude_ai_Google_Calendar__*", Kind.Connector),
        new("mcp__claude_ai_Google_Drive__*", Kind.Connector),
    };

    public const string NotAllowedReason = "Овој алат не е дозволен за помошникот. Кажи му на корисникот дека ова не можеш да го направиш.";
    public const string ShellReason = "Командни прозорци, PowerShell, уредувачот на регистарот и слични програми се забранети. Кажи му на корисникот дека ова не е дозволено.";

    /// <summary>Clicking or choosing this sends, publishes, deletes or pays (Macedonian and English).</summary>
    public static readonly Regex RiskyAction = new(
        @"испрат|прати|објав|избриш|бриш|купи|купува|плати|плаќ|нарача|потврди нарачка|" +
        @"потврди|отстрани|одјави|блокирај|пријави|донирај|префрли|претплати|одобри|сподели|" +
        @"\bsend\b|\bpost\b|publish|delete|\btrash\b|\bbuy\b|purchase|\bpay\b|payment|checkout|check out|place order|\border\b|submit|" +
        @"unsubscribe|\blog ?out\b|\bsign ?out\b|transfer|donate|approve|\bremove\b|\bshare\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A text box where Enter (or "submit") posts what was typed: replies, comments, messages, posts.</summary>
    public static readonly Regex SubmitContext = new(
        @"одговор|одговори|коментар|коментирај|порака|објава|напиши|разговор|" +
        @"reply|comment|message|\bchat\b|\bpost\b|tweet|compose|write something|what's on your mind|" +
        @"messenger\.com|facebook\.com/messages|mail\.google\.com.*compose|web\.whatsapp\.com|viber",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Keys that submit in most mail and chat sites (Gmail's Ctrl+Enter).</summary>
    public static readonly Regex SubmitShortcut = new(
        @"^(control|ctrl|meta|controlormeta|cmd)\s*\+\s*enter$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Programs that would let the agent run commands; launching them is always denied.</summary>
    public static readonly Regex ShellProgram = new(
        @"^(cmd|command prompt|командна линија|powershell|windows powershell|pwsh|wt|windows terminal|terminal|" +
        @"regedit|registry editor|mshta|wscript|cscript|rundll32|bash|wsl)(\.exe)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    static readonly Regex ShellWord = new(
        @"^cmd\.exe$|^powershell(\.exe)?$|^pwsh(\.exe)?$|^regedit(\.exe)?$|^mshta(\.exe)?$|^wscript(\.exe)?$|^cscript(\.exe)?$|^rundll32(\.exe)?$|^wsl(\.exe)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// True when <paramref name="text"/> invokes or names a shell/command interpreter, including quoted paths
    /// like <c>"C:\Windows\System32\cmd.exe" /c ...</c> or unquoted commands like <c>cmd /c ...</c>.
    /// </summary>
    public static bool ContainsShellCommand(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (ShellProgram.IsMatch(trimmed.Trim('"', '\''))) return true;

        string firstToken;
        if (trimmed[0] is '"' or '\'')
        {
            char quote = trimmed[0];
            int close = trimmed.IndexOf(quote, 1);
            firstToken = close > 0
                ? trimmed[1..close]
                : trimmed.TrimStart('"', '\'').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        }
        else
        {
            firstToken = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
        }

        var firstName = Path.GetFileName(firstToken.Trim('"', '\''));
        if (firstName.Length > 0 && ShellProgram.IsMatch(firstName)) return true;

        foreach (var raw in Regex.Split(trimmed, @"[\s;&|]+"))
        {
            var token = raw.Trim('"', '\'');
            if (token.Length == 0) continue;
            if (ShellWord.IsMatch(token)) return true;
            var fileName = Path.GetFileName(token);
            if (fileName.Length > 0 && ShellWord.IsMatch(fileName)) return true;
        }
        return false;
    }

    /// <summary>Window titles of terminals; typing into them is always denied.</summary>
    public static readonly Regex TerminalWindow = new(
        @"command prompt|командна линија|powershell|pwsh|windows terminal|\bcmd\.exe|\bterminal\b|\bbash\b|\bwsl\b|registry editor|уредувач на регистар",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Desktop shortcuts that open a run box or a shell menu (Win+R, Win+X); always denied.</summary>
    public static readonly Regex ShellShortcut = new(
        @"^(win|windows|super)\+(r|x)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Words in a connector tool name that mean it only reads.</summary>
    public static readonly HashSet<string> ConnectorReadWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "search", "list", "get", "read", "fetch", "find", "query", "view", "show", "download", "lookup", "profile", "suggest",
    };

    /// <summary>Words in a connector tool name that mean it sends, deletes, creates or changes something.</summary>
    public static readonly HashSet<string> ConnectorWriteWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "send", "reply", "forward", "delete", "trash", "remove", "create", "update", "modify", "edit", "patch", "insert",
        "move", "copy", "share", "upload", "respond", "rsvp", "archive", "cancel", "add", "write", "rename",
    };

    public const string WebFetchDataReason =
        "Овој URL изгледа како да носи податоци (долг параметар, е-пошта или кодиран текст), па не е дозволен: " +
        "текст од страници или пораки може да е обид да се изнесат негови податоци. Користи WebSearch, или отвори ја страницата во прелистувачот ако тој тоа го побара.";

    /// <summary>An email address in a URL (also percent-encoded @).</summary>
    public static readonly Regex UrlEmail = new(@"[A-Za-z0-9._%+\-]+(@|%40)[A-Za-z0-9\-]+\.[A-Za-z0-9.\-]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Encoded data rather than words: a token (split at anything but letters, digits, + and =) of at least 32
    /// characters mixing upper case, lower case and digits (base64), or at least 40 hex digits. Hyphenated article
    /// slugs and long Wikipedia titles do not match.
    /// </summary>
    public static bool LooksEncoded(string text) =>
        Regex.Split(text, @"[^A-Za-z0-9+=]+").Any(t =>
            (t.Length >= 32 && t.Any(char.IsDigit) && t.Any(char.IsUpper) && t.Any(char.IsLower)) ||
            (t.Length >= 40 && t.All(Uri.IsHexDigit)));

    /// <summary>Longest decoded query string WebFetch may send (search terms fit easily).</summary>
    public const int MaxWebFetchQuery = 80;

    // ------------------------------------------------------------------------------------------------ narration

    /// <summary>One narration row: a tool (trailing * = any rest of the name), the phrase (null = say nothing),
    /// and optionally an input field that must be present (browser_tabs narrates only when it opens a URL).</summary>
    public sealed record Narration(string Tool, string? Phrase, string? RequiresInput = null);

    /// <summary>
    /// What the app says at once when a tool call is allowed and nothing has been spoken yet in this turn (the model
    /// usually writes no text before its first tool call, so without this he hears silence until the answer).
    /// At most one phrase per turn; never for a tool the app asks him to confirm (the confirmation speaks instead).
    /// Rows are matched in order; the last row is the default for every other allowed tool. Edit freely.
    /// </summary>
    public static readonly Narration[] Narrations =
    {
        new("mcp__pomoshnik__weather", "Ја проверувам временската прогноза."),
        new("WebSearch", "Барам на интернет."),
        new("WebFetch", "Барам на интернет."),
        new("mcp__pomoshnik__youtube_play", "Ја барам на YouTube."),
        new("mcp__pomoshnik__facebook_reader_start", "Го отворам Фејсбук."),
        new("mcp__pomoshnik__find_documents", "Ги барам документите."),
        new("mcp__pomoshnik__list_documents", "Ги барам документите."),
        new("mcp__pomoshnik__read_document", "Го отворам документот."),
        new("mcp__pomoshnik__create_document", "Го пишувам документот."),
        new("mcp__pomoshnik__append_to_document", "Го дополнувам документот."),
        new("Write", "Го пишувам документот."),
        new("Edit", "Го менувам документот."),
        new("Grep", "Ги барам датотеките."),
        new("Glob", "Ги барам датотеките."),
        new("mcp__claude_ai_Gmail__*", "Ги проверувам пораките."),
        new("mcp__claude_ai_Google_Calendar__*", "Го проверувам календарот."),
        new("mcp__claude_ai_Google_Drive__*", "Ги барам датотеките."),
        new("mcp__browser__browser_navigate", "Ја отворам страницата."),
        new("mcp__browser__browser_tabs", "Ја отворам страницата.", RequiresInput: "url"),
        new("mcp__desktop__App", "Ја отворам програмата."),
        new("mcp__pomoshnik__open_program", "Ја отворам програмата."),
        // Fast tools, or tools whose result the app or Claude announces at once: nothing.
        new("mcp__pomoshnik__find_contact", null),
        new("mcp__pomoshnik__about_user", null),
        new("mcp__pomoshnik__youtube_control", null),
        new("mcp__pomoshnik__focus_browser_tab", null),
        new("mcp__pomoshnik__facebook_reader_stop", null),
        new("mcp__pomoshnik__facebook_post_*", null),
        new("mcp__pomoshnik__list_windows", null),
        new("mcp__pomoshnik__focus_window", null),
        new("mcp__pomoshnik__read_queue_start", null),
        new("mcp__pomoshnik__read_queue_stop", null),
        new("mcp__pomoshnik__get_status", null),
        new("mcp__pomoshnik__change_setting", null),
        new("mcp__browser__browser_tabs", null),
        // Default for every other allowed tool.
        new("*", "Работам на тоа."),
    };

    /// <summary>The narration phrase for an allowed tool call, or null.</summary>
    public static string? NarrationFor(string toolName, System.Text.Json.Nodes.JsonObject? input)
    {
        foreach (var row in Narrations)
        {
            bool nameMatches = row.Tool.EndsWith('*')
                ? toolName.StartsWith(row.Tool[..^1], StringComparison.Ordinal)
                : toolName == row.Tool;
            if (!nameMatches) continue;
            if (row.RequiresInput != null && input?[row.RequiresInput] is null) continue;
            return row.Phrase;
        }
        return null;
    }

    // ------------------------------------------------------------------------------------------------ progress steps

    /// <summary>
    /// One progress row (see Progress.cs and ARCHITECTURE.md "Progress"). Tool: a name, * matches any part.
    /// Kind: steps of the same kind are one activity (normal mode speaks only when the kind changes).
    /// Phrase: the step as said in detailed mode, in «Сега …» of the status answer; placeholders {query} (first 6 words
    /// of the search), {domain} (the site of input.url), {element} (input.element, the field or button NAME, never the
    /// typed text), {key}, {name}, {site} (the last site opened in this turn); a part in [ ] is left out when its
    /// placeholder is empty; a phrase with an empty placeholder outside [ ] falls back to Fallback.
    /// Normal: the shorter form used in normal mode and in «Сè уште …» (default: Phrase); "" = detailed mode only.
    /// DoneOne / DoneMany: the past form for «Досега …» in the status answer ({n} = the count; Feminine for две/два).
    /// A tool that matches no row says nothing and is not counted. Edit freely.
    /// </summary>
    public sealed record ProgressStep(string Tool, string Kind, string Phrase, string? Fallback = null, string? Normal = null,
        string? DoneOne = null, string? DoneMany = null, bool Feminine = false, string? RequiresInput = null);

    public static readonly ProgressStep[] ProgressSteps =
    {
        new("WebSearch", "search", "Барам на интернет[: „{query}“].", DoneOne: "пребарав еднаш", DoneMany: "пребарав {n} пати"),
        new("WebFetch", "fetch", "Читам страница[ од {domain}].", DoneOne: "прочитав една страница", DoneMany: "прочитав {n} страници", Feminine: true),
        new("mcp__browser__browser_navigate", "open", "Ја отворам {domain}.", Fallback: "Ја отворам страницата.",
            DoneOne: "отворив една страница", DoneMany: "отворив {n} страници", Feminine: true),
        new("mcp__browser__browser_tabs", "open", "Ја отворам {domain}.", Fallback: "Ја отворам страницата.",
            DoneOne: "отворив една страница", DoneMany: "отворив {n} страници", Feminine: true, RequiresInput: "url"),
        new("mcp__browser__browser_navigate_back", "open", "Се враќам на претходната страница."),
        new("mcp__browser__browser_snapshot", "read", "Ја читам страницата[ на {site}]."),
        new("mcp__browser__browser_take_screenshot", "read", "Ја читам страницата[ на {site}]."),
        new("mcp__browser__browser_click", "click", "Кликнувам на „{element}“.", Fallback: "Кликнувам на страницата.",
            Normal: "Кликнувам низ страницата.", DoneOne: "кликнав еднаш", DoneMany: "кликнав {n} пати"),
        new("mcp__browser__browser_select_option", "click", "Избирам во „{element}“.", Fallback: "Избирам од листа.",
            Normal: "Кликнувам низ страницата."),
        new("mcp__browser__browser_press_key", "click", "Притискам {key}.", Fallback: "Притискам копче.", Normal: "Кликнувам низ страницата."),
        new("mcp__browser__browser_type", "type", "Пишувам во полето „{element}“.", Fallback: "Пишувам во едно поле.",
            DoneOne: "пополнив едно поле", DoneMany: "пополнив {n} полиња"),
        new("mcp__browser__browser_fill_form", "type", "Пополнувам формулар.", DoneOne: "пополнив еден формулар", DoneMany: "пополнив {n} формулари"),
        new("mcp__browser__browser_wait_for", "wait", "Чекам страницата да се вчита.", Normal: ""),
        new("mcp__desktop__Snapshot", "screen", "Го читам екранот."),
        new("mcp__desktop__Screenshot", "screen", "Го читам екранот."),
        new("mcp__desktop__Scrape", "fetch", "Читам страница[ од {domain}].", DoneOne: "прочитав една страница", DoneMany: "прочитав {n} страници", Feminine: true),
        new("mcp__desktop__Click", "desktop", "Кликнувам во програмата."),
        new("mcp__desktop__Type", "desktop", "Пишувам во програмата."),
        new("mcp__desktop__Shortcut", "desktop", "Притискам кратенка.", Normal: ""),
        new("mcp__desktop__App", "app", "Ја отворам програмата[ {name}].", DoneOne: "отворив една програма", DoneMany: "отворив {n} програми", Feminine: true),
        new("mcp__pomoshnik__open_program", "app", "Ја отворам програмата.", DoneOne: "отворив една програма", DoneMany: "отворив {n} програми", Feminine: true),
        new("mcp__claude_ai_Gmail__*search*", "mail_search", "Ги барам пораките.", DoneOne: "ги пребарав пораките еднаш", DoneMany: "ги пребарав пораките {n} пати"),
        new("mcp__claude_ai_Gmail__*list*", "mail_search", "Ги барам пораките.", DoneOne: "ги пребарав пораките еднаш", DoneMany: "ги пребарав пораките {n} пати"),
        new("mcp__claude_ai_Gmail__get_message", "mail_read", "Ја читам пораката.", DoneOne: "прочитав една порака", DoneMany: "прочитав {n} пораки", Feminine: true),
        new("mcp__claude_ai_Gmail__get_thread", "mail_read", "Ја читам пораката.", DoneOne: "прочитав една порака", DoneMany: "прочитав {n} пораки", Feminine: true),
        new("mcp__claude_ai_Gmail__*", "mail", "Работам во Gmail."),
        new("mcp__claude_ai_Google_Calendar__*", "calendar", "Го проверувам календарот."),
        new("mcp__claude_ai_Google_Drive__*", "drive", "Ги барам датотеките."),
        new("mcp__pomoshnik__find_documents", "docs_find", "Ги барам документите[ во {folder}][ за „{query}“].", Normal: "Ги барам документите[ во {folder}].", DoneOne: "ги пребарав документите еднаш", DoneMany: "ги пребарав документите {n} пати"),
        new("mcp__pomoshnik__list_documents", "docs_find", "Ги барам документите[ во {folder}].", DoneOne: "ги пребарав документите еднаш", DoneMany: "ги пребарав документите {n} пати"),
        new("mcp__pomoshnik__read_document", "doc_read", "Го читам документот.", DoneOne: "прочитав еден документ", DoneMany: "прочитав {n} документи"),
        new("mcp__pomoshnik__create_document", "doc_write", "Го пишувам документот[ „{name}“].", DoneOne: "напишав еден документ", DoneMany: "напишав {n} документи"),
        new("mcp__pomoshnik__append_to_document", "doc_write", "Го дополнувам документот.", DoneOne: "дополнив еден документ", DoneMany: "дополнив {n} документи"),
        new("mcp__desktop__FileSystem", "files_move", "Ги преместувам датотеките.", RequiresInput: "destination",
            DoneOne: "преместив или копирав една датотека", DoneMany: "преместив или копирав {n} датотеки"),
        new("mcp__desktop__FileSystem", "files_find", "Ги барам датотеките."),
        new("mcp__pomoshnik__delete_to_recycle_bin", "files_delete", "Ги фрлам во корпата.", DoneOne: "фрлив една ставка во корпата", DoneMany: "фрлив {n} пати во корпата"),
        new("Write", "doc_write", "Ја зачувувам датотеката.", DoneOne: "зачував една датотека", DoneMany: "зачував {n} датотеки", Feminine: true),
        new("Edit", "doc_write", "Ја менувам датотеката.", DoneOne: "изменив една датотека", DoneMany: "изменив {n} датотеки", Feminine: true),
        new("Read", "doc_read", "Ја читам датотеката.", DoneOne: "прочитав една датотека", DoneMany: "прочитав {n} датотеки", Feminine: true),
        new("Grep", "files_find", "Барам во датотеките.", DoneOne: "пребарав датотеки еднаш", DoneMany: "пребарав датотеки {n} пати"),
        new("Glob", "files_find", "Ги барам датотеките.", DoneOne: "пребарав датотеки еднаш", DoneMany: "пребарав датотеки {n} пати"),
        new("mcp__pomoshnik__youtube_play", "music", "Ја барам песната."),
        new("mcp__pomoshnik__weather", "weather", "Ја проверувам временската прогноза."),
        new("mcp__pomoshnik__facebook_reader_start", "facebook", "Го отворам Фејсбук."),
    };

    /// <summary>Glob match: * matches any run of characters (also in the middle: «mcp__claude_ai_Gmail__*search*»).</summary>
    public static bool ToolMatches(string pattern, string toolName)
    {
        if (!pattern.Contains('*')) return pattern == toolName;
        var regex = "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$";
        return Regex.IsMatch(toolName, regex, RegexOptions.CultureInvariant);
    }

    public static ProgressStep? ProgressStepFor(string toolName, System.Text.Json.Nodes.JsonObject? input)
    {
        foreach (var row in ProgressSteps)
        {
            if (!ToolMatches(row.Tool, toolName)) continue;
            if (row.RequiresInput != null && input?[row.RequiresInput] is null) continue;
            return row;
        }
        return null;
    }

    public static Rule? Find(string toolName)
    {
        foreach (var rule in Table)
        {
            if (rule.Tool.EndsWith('*')
                    ? toolName.StartsWith(rule.Tool[..^1], StringComparison.Ordinal)
                    : toolName == rule.Tool)
                return rule;
        }
        return null;
    }
}
