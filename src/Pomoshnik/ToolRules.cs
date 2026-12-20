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

        // Claude Code's own web tools, for information and research without Chrome. WebFetch is checked:
        // a URL that seems to carry data out (prompt injection) is denied, see PermissionGate.CheckWebFetch.
        new("WebSearch", Kind.Allow),
        new("WebFetch", Kind.Check),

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
        new("mcp__pomoshnik__open_app", Kind.Allow),
        new("mcp__pomoshnik__list_windows", Kind.Allow),
        new("mcp__pomoshnik__focus_window", Kind.Allow),
        new("mcp__pomoshnik__read_queue_start", Kind.Allow),
        new("mcp__pomoshnik__read_queue_stop", Kind.Allow),
        new("mcp__pomoshnik__get_status", Kind.Allow),
        new("mcp__pomoshnik__change_setting", Kind.Check),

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
        new("mcp__claude_ai_Gmail__*", "Ги проверувам пораките."),
        new("mcp__claude_ai_Google_Calendar__*", "Го проверувам календарот."),
        new("mcp__claude_ai_Google_Drive__*", "Ги барам датотеките."),
        new("mcp__browser__browser_navigate", "Ја отворам страницата."),
        new("mcp__browser__browser_tabs", "Ја отворам страницата.", RequiresInput: "url"),
        new("mcp__desktop__App", "Ја отворам програмата."),
        new("mcp__pomoshnik__open_app", "Ја отворам програмата."),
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
