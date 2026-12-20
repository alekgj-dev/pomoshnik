using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pomoshnik;

/// <summary>
/// Decides every tool call Claude asks permission for (can_use_tool), using the table in ToolRules.cs.
/// For a risky action it returns Ask with a concrete Macedonian summary built from the tool input, which the
/// app (not Claude) reads to the user before asking yes or no.
/// </summary>
sealed class PermissionGate
{
    public enum Verdict { Allow, Ask, Deny }

    public sealed record Decision(Verdict Verdict, string Summary = "", string Reason = "")
    {
        public static readonly Decision Allowed = new(Verdict.Allow);
        public static Decision Asking(string summary) => new(Verdict.Ask, Summary: summary);
        public static Decision Denied(string reason) => new(Verdict.Deny, Reason: reason);
    }

    readonly BrowserHost _browser;
    readonly FacebookReader? _reader;
    readonly object _gate = new();
    string _lastDesktopSnapshot = "";
    string _lastBrowserSnapshot = "";
    (string Element, string Text)? _lastTyped; // last browser_type, for a following Enter / Ctrl+Enter

    public PermissionGate(BrowserHost browser, FacebookReader? reader = null)
    {
        _browser = browser;
        _reader = reader;
    }

    /// <summary>A new user request: forget what was typed for the previous one.</summary>
    public void NewTurn()
    {
        lock (_gate) _lastTyped = null;
    }

    /// <summary>Keeps the last desktop and browser snapshots so labels/refs can be checked and named in summaries.</summary>
    public void RememberToolResult(string toolName, string text)
    {
        if (toolName == "mcp__desktop__Snapshot")
            lock (_gate) _lastDesktopSnapshot = text;
        else if (toolName is "mcp__browser__browser_snapshot" or "mcp__browser__browser_navigate" or "mcp__browser__browser_click"
                 && text.Contains("[ref=", StringComparison.Ordinal))
            lock (_gate) _lastBrowserSnapshot = text;
    }

    public Decision Decide(string toolName, JsonObject input)
    {
        var rule = ToolRules.Find(toolName);
        if (rule == null) return Decision.Denied(ToolRules.NotAllowedReason);
        return rule.Kind switch
        {
            ToolRules.Kind.Allow => Decision.Allowed,
            ToolRules.Kind.Deny => Decision.Denied(rule.DenyReason ?? ToolRules.NotAllowedReason),
            ToolRules.Kind.Confirm => Decision.Asking(DescribeAlwaysConfirmed(toolName, input)),
            ToolRules.Kind.Connector => CheckConnector(toolName, input),
            _ when toolName == "WebFetch" => CheckWebFetch(input),
            _ when toolName is "Read" or "Glob" or "Grep" or "Write" or "Edit" => CheckFiles(toolName, input),
            _ when toolName.StartsWith("mcp__pomoshnik__", StringComparison.Ordinal) =>
                CheckPomoshnik(toolName["mcp__pomoshnik__".Length..], input),
            _ when toolName.StartsWith("mcp__browser__", StringComparison.Ordinal) =>
                CheckBrowser(toolName["mcp__browser__".Length..], input),
            _ when toolName.StartsWith("mcp__desktop__", StringComparison.Ordinal) =>
                CheckDesktop(toolName["mcp__desktop__".Length..], input),
            _ => Decision.Denied(ToolRules.NotAllowedReason),
        };
    }

    // ---------------------------------------------------------------- Claude Code's file tools

    /// <summary>Programs, scripts and shortcuts: never written or changed (a page or an email could ask for one).</summary>
    static readonly HashSet<string> NeverWrite = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".com", ".scr", ".msi", ".msp", ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".hta", ".lnk", ".url", ".reg", ".inf", ".cpl", ".jar", ".py", ".pyw", ".sys", ".drv", ".ocx", ".appref-ms",
    };

    const string OutsideFilesReason =
        "Таа патека е надвор од неговите папки (системски, програмски или скриени папки, AppData). Работи само во неговите папки: " +
        "Desktop, Документи, Преземања и другите во корисничката папка. Дај цела патека, на пример C:\\Users\\<име>\\Desktop.";

    /// <summary>
    /// Read, Glob, Grep: allowed inside his folders. Write: a new file is allowed, replacing an existing one is read back
    /// and confirmed. Edit: read back and confirmed. Never outside DocumentScope, never programs or scripts.
    /// </summary>
    static Decision CheckFiles(string tool, JsonObject input)
    {
        var path = Str(input, tool is "Glob" or "Grep" ? "path" : "file_path").Trim();
        if (path.Length == 0 || !Path.IsPathFullyQualified(path)) return Decision.Denied(OutsideFilesReason);
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception) { return Decision.Denied(OutsideFilesReason); }
        var name = Path.GetFileName(full);
        bool isDir = tool is "Glob" or "Grep" && Directory.Exists(full);
        var dir = isDir ? full : Path.GetDirectoryName(full) ?? "";
        // Write may create new folders on the way (a new folder in Documents), but only in his folders.
        bool inScope = tool == "Write" && !File.Exists(full)
            ? DocumentScope.MayCreate(full)
            : DocumentScope.FolderInScope(dir) && (isDir || !name.StartsWith('.'));
        if (!inScope) return Decision.Denied(OutsideFilesReason);
        if (tool is "Read" or "Glob" or "Grep") return Decision.Allowed;

        if (NeverWrite.Contains(Path.GetExtension(name)))
            return Decision.Denied(NeverWriteReason);
        var place = DocumentScope.Place(full);
        if (tool == "Write")
            return File.Exists(full)
                ? Decision.Asking($"Ќе ја заменам целата содржина на датотеката „{name}“, во {place}.")
                : Decision.Allowed;
        return Decision.Asking($"Ќе ја изменам датотеката „{name}“, во {place}.");
    }

    /// <summary>Windows-MCP resolves a relative path from the Desktop; so does the check, to judge the real target.</summary>
    static string? ResolveDesktopPath(string path)
    {
        path = path.Trim().Trim('"');
        if (path.Length == 0) return null;
        try
        {
            if (path == "~" || path.StartsWith("~/") || path.StartsWith("~\\"))
                path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..];
            if (!Path.IsPathRooted(path))
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), path);
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception) { return null; }
    }

    static bool Flag(JsonObject input, string name) =>
        Bool(input, name) || ScalarStr(input, name).Trim().ToLowerInvariant() is "1" or "yes" or "да";

    /// <summary>
    /// Windows-MCP FileSystem, only inside his folders: read, list, search and info free; write as Write (a new file
    /// free, changing one asked); copy and move free unless they replace something (asked); his profile, Desktop,
    /// Documents and the other known folders are never moved; a program or script name is never made by a rename;
    /// delete is refused here (permanent) in favour of delete_to_recycle_bin.
    /// </summary>
    static Decision CheckFileSystem(JsonObject input)
    {
        var mode = Str(input, "mode").Trim().ToLowerInvariant();
        var src = ResolveDesktopPath(Str(input, "path"));
        if (src == null) return Decision.Denied(OutsideFilesReason);
        switch (mode)
        {
            case "read":
            case "info":
                return DocumentScope.ExistingInScope(src) ? Decision.Allowed : Decision.Denied(OutsideFilesReason);
            case "list":
            case "search":
                return DocumentScope.FolderInScope(src) ? Decision.Allowed : Decision.Denied(OutsideFilesReason);
            case "write":
            {
                if (!DocumentScope.MayCreate(src) && !DocumentScope.ExistingInScope(src)) return Decision.Denied(OutsideFilesReason);
                if (NeverWrite.Contains(Path.GetExtension(src))) return Decision.Denied(NeverWriteReason);
                if (!File.Exists(src)) return Decision.Allowed;
                return Decision.Asking(Flag(input, "append")
                    ? $"Ќе додадам текст на крајот од датотеката „{Path.GetFileName(src)}“, во {DocumentScope.Place(src)}."
                    : $"Ќе ја заменам целата содржина на датотеката „{Path.GetFileName(src)}“, во {DocumentScope.Place(src)}.");
            }
            case "copy":
            case "move":
            {
                if (!DocumentScope.ExistingInScope(src)) return Decision.Denied(OutsideFilesReason);
                var dst = ResolveDesktopPath(Str(input, "destination"));
                if (dst == null) return Decision.Denied("Недостасува целната патека (destination): цела патека со новото име.");
                bool dstExists = File.Exists(dst) || Directory.Exists(dst);
                if (!(dstExists ? DocumentScope.ExistingInScope(dst) : DocumentScope.MayCreate(dst))) return Decision.Denied(OutsideFilesReason);
                if (mode == "move" && DocumentScope.IsRootOrKnownFolder(src))
                    return Decision.Denied("Неговите главни папки (Desktop, Документи, Преземања…) не ги преместувам. Премести ги датотеките во нив, една по една.");
                if (File.Exists(src) && NeverWrite.Contains(Path.GetExtension(dst)) &&
                    !Path.GetExtension(dst).Equals(Path.GetExtension(src), StringComparison.OrdinalIgnoreCase))
                    return Decision.Denied(NeverWriteReason);
                if (!dstExists) return Decision.Allowed;
                if (!Flag(input, "overwrite")) return Decision.Allowed; // the tool refuses by itself; nothing is lost
                var what = Directory.Exists(dst) ? "папката" : "датотеката";
                var verb = mode == "move" ? "преместам" : "копирам";
                return Decision.Asking($"Ќе ја {verb} „{Path.GetFileName(src)}“ и ќе ја заменам постоечката {what} „{Path.GetFileName(dst)}“, во {DocumentScope.Place(dst)}. Старата ќе се изгуби.");
            }
            case "delete":
                return Decision.Denied("Не бришам трајно. Користи delete_to_recycle_bin (pomoshnik): оди во корпата и може да се врати.");
            default:
                return Decision.Denied(ToolRules.NotAllowedReason);
        }
    }

    const string NeverWriteReason = "Програми, скрипти и кратенки не пишувам. Кажи му го тоа кратко.";

    /// <summary>delete_to_recycle_bin: his files or folders (never a main folder), read back and confirmed.</summary>
    static Decision CheckRecycle(JsonObject input)
    {
        var paths = RecycleBin.ParsePaths(Str(input, "paths"));
        if (paths.Count == 0) return Decision.Denied("Недостасуваат патеките (paths): цела патека, по една во ред.");
        foreach (var p in paths)
        {
            if (!DocumentScope.ExistingInScope(p)) return Decision.Denied(OutsideFilesReason + $" ({p})");
            if (DocumentScope.IsRootOrKnownFolder(p)) return Decision.Denied("Неговите главни папки (Desktop, Документи, Преземања…) не ги бришам.");
        }
        return Decision.Asking(RecycleBin.Describe(paths));
    }

    // ---------------------------------------------------------------- browser

    Decision CheckBrowser(string tool, JsonObject input)
    {
        var element = Str(input, "element");
        switch (tool)
        {
            case "browser_click":
            {
                bool elementRisky = ToolRules.RiskyAction.IsMatch(element);
                var snapshotLine = BrowserSnapshotLine(Str(input, "ref"));
                bool snapshotRisky = snapshotLine.Length > 0 && ToolRules.RiskyAction.IsMatch(snapshotLine);
                if (!elementRisky && !snapshotRisky) return Decision.Allowed;

                var label = element;
                if (snapshotRisky && !elementRisky)
                {
                    var realLabel = CleanBrowserSnapshotLabel(snapshotLine);
                    if (realLabel.Length > 0) label = realLabel;
                }
                if (string.IsNullOrWhiteSpace(label)) label = "копчето";
                return Decision.Asking($"Ќе кликнам на „{label}“{OnSite()}.{DescribePendingText()}");
            }

            case "browser_type":
            {
                var text = Str(input, "text");
                lock (_gate) _lastTyped = (element, text);
                if (!Bool(input, "submit")) return Decision.Allowed;
                if (!ToolRules.RiskyAction.IsMatch(element) && !ToolRules.SubmitContext.IsMatch(element) &&
                    !ToolRules.SubmitContext.IsMatch(ActiveTab()?.Url ?? ""))
                    return Decision.Allowed;
                return Decision.Asking($"Ќе напишам „{text}“ во „{element}“{OnSite()} и ќе го испратам.");
            }

            case "browser_press_key":
            {
                var key = Str(input, "key").Replace(" ", "");
                (string Element, string Text)? typed;
                lock (_gate) typed = _lastTyped;
                bool submitShortcut = ToolRules.SubmitShortcut.IsMatch(key);
                bool enterInTextBox = key.Equals("Enter", StringComparison.OrdinalIgnoreCase) && typed is { } t &&
                    (ToolRules.SubmitContext.IsMatch(t.Element) || ToolRules.RiskyAction.IsMatch(t.Element) ||
                     ToolRules.SubmitContext.IsMatch(ActiveTab()?.Url ?? ""));
                if (!submitShortcut && !enterInTextBox) return Decision.Allowed;
                return Decision.Asking($"Ќе притиснам {SpokenKey(key)}{OnSite()}, со што ќе се испрати внесеното.{DescribePendingText()}");
            }

            case "browser_fill_form":
            {
                var fields = input["fields"] as JsonArray ?? new JsonArray();
                bool risky = fields.Any(f => ToolRules.RiskyAction.IsMatch(Str(f as JsonObject, "element") + " " + Str(f as JsonObject, "name")));
                if (!risky) return Decision.Allowed;
                var list = string.Join(" ", fields.Select(f => $"„{Str(f as JsonObject, "name")}“: {Str(f as JsonObject, "value")}."));
                return Decision.Asking($"Ќе го пополнам формуларот{OnSite()}. {list}");
            }

            case "browser_select_option":
                if (!ToolRules.RiskyAction.IsMatch(element)) return Decision.Allowed;
                return Decision.Asking($"Ќе изберам „{string.Join(", ", (input["values"] as JsonArray ?? new JsonArray()).Select(v => v?.ToString()))}“ во „{element}“{OnSite()}.");

            default:
                return Decision.Allowed;
        }
    }

    // ---------------------------------------------------------------- WebFetch

    /// <summary>
    /// WebFetch is allowed unless the URL looks like it carries data out (a prompt injection in an email or page
    /// could make the agent fetch https://evil/?d=&lt;his mail&gt;): a decoded query longer than 80 characters, an
    /// email address anywhere in the URL, or a base64/hex-looking token in the path or query (ToolRules.LooksEncoded).
    /// </summary>
    public static Decision CheckWebFetch(JsonObject input)
    {
        var url = Str(input, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
            return Decision.Denied("Неважечки URL.");
        var query = Uri.UnescapeDataString(uri.Query.TrimStart('?'));
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        bool carriesData =
            query.Length > ToolRules.MaxWebFetchQuery ||
            ToolRules.UrlEmail.IsMatch(uri.Query + uri.AbsolutePath + uri.Fragment) || ToolRules.UrlEmail.IsMatch(query + path) ||
            ToolRules.LooksEncoded(query) || ToolRules.LooksEncoded(path) ||
            !string.IsNullOrEmpty(uri.UserInfo);
        if (!carriesData) return Decision.Allowed;
        Logger.Warn($"WebFetch denied (looks like it carries data): {uri.Host} query={uri.Query.Length} chars");
        return Decision.Denied(ToolRules.WebFetchDataReason);
    }

    string DescribeAlwaysConfirmed(string toolName, JsonObject input) => toolName switch
    {
        "mcp__pomoshnik__facebook_post_comment" =>
            $"Ќе напишам коментар на Фејсбук, на објавата од {(_reader?.CurrentAuthor is { Length: > 0 } a ? a : "оваа личност")}: „{Str(input, "text")}“.",
        "mcp__browser__browser_file_upload" =>
            $"Ќе прикачам датотека{OnSite()}: {string.Join(", ", (input["paths"] as JsonArray ?? new JsonArray()).Select(p => Path.GetFileName(p?.ToString() ?? "")))}.",
        _ => $"Ќе го користам алатот {toolName}.",
    };

    /// <summary>For a click or key that sends: what is about to be sent (Gmail compose fields, else the last typed text).</summary>
    string DescribePendingText()
    {
        var tab = ActiveTab();
        if (tab != null && tab.Url.Contains("mail.google.com", StringComparison.OrdinalIgnoreCase))
        {
            var compose = ReadGmailCompose(tab);
            if (compose != null) return " " + compose;
        }
        (string Element, string Text)? typed;
        lock (_gate) { typed = _lastTyped; _lastTyped = null; } // read back once, never for a later action
        return typed is { Text.Length: > 0 } t ? $" Внесен текст: „{t.Text}“." : "";
    }

    /// <summary>Reads recipient, subject and body of the open Gmail compose window through CDP (no AI tokens).</summary>
    string? ReadGmailCompose(BrowserHost.Tab tab)
    {
        const string script = """
            (() => {
              const boxes = [...document.querySelectorAll('div[contenteditable="true"][role="textbox"]')];
              const body = boxes.sort((a, b) => b.innerText.length - a.innerText.length)[0];
              if (!body) return null;
              const root = body.closest('div[role="dialog"], table, form') || document;
              const emails = [...root.querySelectorAll('[email], [data-hovercard-id]')]
                .map(e => e.getAttribute('email') || e.getAttribute('data-hovercard-id')).filter(e => e && e.includes('@'));
              const typed = [...root.querySelectorAll('input[aria-label], input[name="to"]')]
                .map(i => i.value).filter(v => v && v.includes('@'));
              const subject = (root.querySelector('input[name="subjectbox"]') || {}).value || '';
              return { to: [...new Set([...emails, ...typed])].join(', '), subject, body: body.innerText.trim() };
            })()
            """;
        var value = _browser.EvaluateAsync(tab, script, TimeSpan.FromSeconds(2)).GetAwaiter().GetResult() as JsonObject;
        if (value == null) return null;
        var parts = new List<string>();
        if (Str(value, "to") is { Length: > 0 } to) parts.Add($"До: {SpokenValue("до", to)}.");
        if (Str(value, "subject") is { Length: > 0 } subject) parts.Add($"Наслов: {SpokenValue("наслов", subject)}.");
        if (Str(value, "body") is { Length: > 0 } body) parts.Add($"Текст: {SpokenValue("текст", body)}");
        return parts.Count > 0 ? string.Join(" ", parts) : null;
    }

    /// <summary>The line of the last browser snapshot containing [ref=&lt;refId&gt;], or "".</summary>
    string BrowserSnapshotLine(string refId)
    {
        if (string.IsNullOrWhiteSpace(refId)) return "";
        string snapshot;
        lock (_gate) snapshot = _lastBrowserSnapshot;
        if (snapshot.Length == 0) return "";
        var marker = $"[ref={refId.Trim()}]";
        return snapshot.Replace("\\n", "\n").Split('\n')
            .FirstOrDefault(l => l.Contains(marker, StringComparison.Ordinal))?.Trim() ?? "";
    }

    /// <summary>Extracts a readable label from a browser snapshot line like <c>- button "Send" [ref=e42]</c>.</summary>
    static string CleanBrowserSnapshotLabel(string line)
    {
        var quoted = Regex.Match(line, "\"([^\"]+)\"");
        if (quoted.Success && quoted.Groups[1].Value.Trim().Length > 0)
            return quoted.Groups[1].Value.Trim();
        var cleaned = Regex.Replace(line, @"\[[^\]]*\]", "");
        cleaned = Regex.Replace(cleaned, @"^[\s\-]+", "");
        cleaned = Regex.Replace(cleaned, @":\s*$", "");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        return cleaned.Length > 120 ? cleaned[..120] : cleaned;
    }

    BrowserHost.Tab? ActiveTab() => _browser.ListTabs().FirstOrDefault();

    string OnSite()
    {
        var tab = ActiveTab();
        if (tab == null || !Uri.TryCreate(tab.Url, UriKind.Absolute, out var uri)) return "";
        var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        return host.Length > 0 ? $" на {host}" : "";
    }

    static string SpokenKey(string key) => ToolRules.SubmitShortcut.IsMatch(key) ? "Контрол и Ентер" : key == "Enter" ? "Ентер" : key;

    // ---------------------------------------------------------------- desktop

    Decision CheckDesktop(string tool, JsonObject input)
    {
        if (tool == "FileSystem") return CheckFileSystem(input);
        var window = ForegroundWindowTitle();
        switch (tool)
        {
            case "App":
            {
                var name = Str(input, "name").Trim();
                var executable = Str(input, "executable").Trim();
                var exe = Path.GetFileNameWithoutExtension(executable);
                bool shell = ToolRules.ShellProgram.IsMatch(name) || ToolRules.ShellProgram.IsMatch(exe) ||
                             ToolRules.ContainsShellCommand(name) || ToolRules.ContainsShellCommand(executable) ||
                             ToolRules.TerminalWindow.IsMatch(name);
                return shell ? Decision.Denied(ToolRules.ShellReason) : Decision.Allowed;
            }

            case "Shortcut":
            {
                var keys = ExtractShortcutKeys(input);
                if (ToolRules.ShellShortcut.IsMatch(keys)) return Decision.Denied(ToolRules.ShellReason);
                if (!ToolRules.SubmitShortcut.IsMatch(keys)) return Decision.Allowed;
                return Decision.Asking($"Ќе притиснам Контрол и Ентер во прозорецот „{window}“, со што обично се испраќа.");
            }

            case "Type":
            {
                var text = Str(input, "text");
                var element = LabelledElement(input);
                if (ToolRules.TerminalWindow.IsMatch(window) || ToolRules.TerminalWindow.IsMatch(element))
                    return Decision.Denied(ToolRules.ShellReason);
                bool enter = Bool(input, "press_enter");
                if (enter && (ToolRules.ShellProgram.IsMatch(text.Trim()) || ToolRules.ContainsShellCommand(text)))
                    return Decision.Denied(ToolRules.ShellReason);
                if (!enter) return Decision.Allowed;
                var where = window + " " + element;
                if (!ToolRules.SubmitContext.IsMatch(where) && !ToolRules.RiskyAction.IsMatch(where)) return Decision.Allowed;
                return Decision.Asking($"Ќе напишам „{text}“ во прозорецот „{window}“ и ќе притиснам Ентер.");
            }

            case "Click":
            {
                var element = LabelledElement(input);
                if (!ToolRules.RiskyAction.IsMatch(element)) return Decision.Allowed;
                return Decision.Asking($"Ќе кликнам на „{element}“ во прозорецот „{window}“.");
            }

            case "MultiEdit":
            case "MultiSelect":
                return ToolRules.TerminalWindow.IsMatch(window) ? Decision.Denied(ToolRules.ShellReason) : Decision.Allowed;

            default:
                return Decision.Allowed;
        }
    }

    /// <summary>The line of the last desktop Snapshot that describes the element behind input.label, cleaned for speech.</summary>
    string LabelledElement(JsonObject input)
    {
        if (input["label"] is not JsonValue v || !v.TryGetValue(out int label)) return "";
        string snapshot;
        lock (_gate) snapshot = _lastDesktopSnapshot;
        var line = snapshot.Replace("\\n", "\n").Split('\n')
            .FirstOrDefault(l => Regex.IsMatch(l, $@"^\s*{label}\s*[|\t ]"));
        if (line == null) return "";
        line = Regex.Replace(line, @"\(\s*\d+\s*,\s*\d+\s*\)", "");
        line = Regex.Replace(line.Replace('|', ' '), @"\s+", " ").Trim();
        return line.Length > 150 ? line[..150] : line;
    }

    static string ForegroundWindowTitle()
    {
        var handle = GetForegroundWindow();
        var buffer = new StringBuilder(512);
        return handle != IntPtr.Zero && GetWindowText(handle, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "";
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    /// <summary>Normalizes a shortcut from either a string ("win+r") or an array (["win", "r"]) into "win+r" / "ctrl+enter".</summary>
    static string ExtractShortcutKeys(JsonObject input)
    {
        IEnumerable<string> rawParts = input["shortcut"] switch
        {
            JsonArray arr => arr.SelectMany(n => (n is JsonValue v && v.TryGetValue(out string? s) ? s ?? "" : n?.ToString() ?? "").Split('+')),
            _ => Str(input, "shortcut").Split('+'),
        };

        var parts = rawParts
            .Select(p => p.Trim().ToLowerInvariant())
            .Where(p => p.Length > 0)
            .Select(p => p switch
            {
                "control" or "lcontrol" or "rcontrol" or "lctrl" or "rctrl" => "ctrl",
                "lwin" or "rwin" or "winleft" or "winright" or "windows" or "super" => "win",
                "return" => "enter",
                _ => p,
            });
        return string.Join('+', parts);
    }

    // ---------------------------------------------------------------- in-app tools (mcp__pomoshnik__*)

    /// <summary>change_setting keys that are harmless and reversible (bounded in SettingsController): allowed at once.</summary>
    static readonly HashSet<string> SafeSettingKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "assistantPitchOffset", "assistantRateOffset", "assistantVolumeOffset", "assistantVoice", "nvdaRate", "nvdaVolume",
        "nvdaPitch", "nvdaRateBoost", "duckLevel", "sttRealtime", "announceFocusAfterTurn", "fastCommands",
        "autoListenAfterQuestion", "earconVolume", "city", "name", "idleResetMinutes", "progressDetail", "acknowledgeTasks",
        "askAgain", // tightening: he is asked again before something
    };

    /// <summary>change_setting keys the app reads back and confirms first (the label is how the setting is named aloud).</summary>
    static readonly Dictionary<string, string> RiskySettingLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["model"] = "модел на Claude",
        ["effort"] = "напор на размислување",
        ["helperName"] = "име на тој што ви помага",
        ["helperPhone"] = "телефон на тој што ви помага",
        ["googleConnectors"] = "Google конектори",
    };

    /// <summary>
    /// Confirmations he may switch off by voice («не прашувај ме пред лајк»), key → how it is named aloud. Only actions
    /// that send nothing to anyone, delete nothing and cost nothing. Sending, replying, forwarding, commenting, posting,
    /// sharing, deleting, paying, buying and ordering can never be switched off (IsNeverOptOut).
    /// </summary>
    public static readonly Dictionary<string, string> OptOutCategories = new()
    {
        ["calendar"] = "нов или променет настан во календарот без гости, и одговор на покана",
        ["gmail_organize"] = "средување на пораките во Gmail: ознаки, архивирање, означи како прочитано",
        ["drive_organize"] = "нова папка или датотека, преименување, преместување и копирање во Google Drive",
        ["facebook_like"] = "лајк на Фејсбук",
    };

    public const string NeverOptOutLine =
        "Пред испраќање, одговарање, препраќање, коментар, објава, споделување, бришење, плаќање и купување секогаш ќе ве прашам; тоа не може да се исклучи.";
    public static string OptOutChoicesLine =>
        "Можам да престанам да прашувам само пред: " + string.Join("; ", OptOutCategories.Values) + ".";

    static readonly Regex NeverOptOutWords = new(
        @"испрат|прати|праќ|одгово|препрат|коментар|објав|сподел|бриш|отстран|плат|плаќ|купи|купув|нарач|" +
        @"send|reply|forward|comment|post|share|delet|trash|remov|pay|buy|purchas|order|checkout|everything|сè|се\b|сите|секогаш|ништо",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsNeverOptOut(string value) => NeverOptOutWords.IsMatch(value);

    /// <summary>The opt-out category he means («лајк», «календар», "calendar"…), or null (also for anything never allowed).</summary>
    public static string? ResolveOptOutCategory(string value)
    {
        var v = value.Trim().ToLowerInvariant();
        if (OptOutCategories.ContainsKey(v)) return v;
        if (IsNeverOptOut(v)) return null;
        if (Regex.IsMatch(v, @"лајк|like|допаѓа")) return "facebook_like";
        if (Regex.IsMatch(v, @"календар|calendar|настан|event|покан|invit")) return "calendar";
        if (Regex.IsMatch(v, @"драјв|drive|датотек|папк|folder|file")) return "drive_organize";
        if (Regex.IsMatch(v, @"ознак|label|архив|archiv|прочитан|read|сред|organi")) return "gmail_organize";
        return null;
    }

    static bool OptedOut(string category)
    {
        try { return Settings.Load().ConfirmOptOuts.Contains(category); }
        catch (Exception ex) { Logger.Error("Reading confirmOptOuts failed", ex); return false; }
    }

    static Decision CheckPomoshnik(string tool, JsonObject input) => tool switch
    {
        "change_setting" => CheckChangeSetting(input),
        "delete_to_recycle_bin" => CheckRecycle(input),
        _ => Decision.Denied(ToolRules.NotAllowedReason),
    };

    /// <summary>
    /// change_setting: harmless keys and undo are allowed; contacts, the helper, model, effort, Google connectors and
    /// switching off a confirmation are read back from the tool input (never from Claude's text) and confirmed; the
    /// ElevenLabs key and switching off confirmations for sending, posting, deleting, paying or buying are refused with
    /// the reason to tell him.
    /// </summary>
    static Decision CheckChangeSetting(JsonObject input)
    {
        const string DeniedReason = "Оваа поставка не може да се менува со глас. Кажи му го тоа кратко.";
        var action = Str(input, "action").Trim().ToLowerInvariant();
        var key = Str(input, "key").Trim();
        var value = ScalarStr(input, "value").Trim();

        switch (action)
        {
            case "undo":
            case "reset_voice":
            case "get":
                return Decision.Allowed;

            case "set":
                if (SettingsController.IsSecretKey(key))
                    return Decision.Denied($"Одбиено. Кажи му точно ова: «{SettingsController.ElevenLabsRefusal}»");
                if (SafeSettingKeys.Contains(key)) return Decision.Allowed;
                if (key.Equals("stopAsking", StringComparison.OrdinalIgnoreCase))
                {
                    var category = ResolveOptOutCategory(value);
                    if (category == null)
                        return Decision.Denied($"Одбиено. Кажи му: «{(IsNeverOptOut(value) ? NeverOptOutLine : OptOutChoicesLine)}»");
                    return Decision.Asking($"Повеќе нема да ве прашувам пред: {OptOutCategories[category]}.");
                }
                if (RiskySettingLabels.TryGetValue(key, out var label))
                {
                    var spoken = key.ToLowerInvariant() switch
                    {
                        "helperphone" => Helper.SpokenPhone(value),
                        "googleconnectors" => value.ToLowerInvariant() is "true" or "on" or "да" or "вклучи" or "вклучено" ? "вклучени" : "исклучени",
                        _ => value,
                    };
                    var restart = key.ToLowerInvariant() is "model" or "effort" or "googleconnectors" ? " Разговорот ќе почне одново." : "";
                    return spoken.Length > 0
                        ? Decision.Asking($"Ќе ја сменам поставката {label} во „{spoken}“.{restart}")
                        : Decision.Asking($"Ќе ја испразнам поставката {label}.");
                }
                return Decision.Denied(DeniedReason);

            case "add_contact":
            case "update_contact":
            {
                var src = input["contact"] as JsonObject ?? input;
                var name = Str(src, "name").Trim();
                if (name.Length == 0) name = Str(input, "name").Trim();
                if (name.Length == 0) name = key;
                var emails = StringList(src, "emails", "email");
                var phones = StringList(src, "phones", "phone");
                var nicknames = StringList(src, "nicknames", "nickname");
                var note = Str(src, "note").Trim();
                if (note.Length == 0) note = Str(input, "note").Trim();

                var parts = new List<string>
                {
                    action == "update_contact"
                        ? $"Ќе го променам контактот „{(name.Length > 0 ? name : "непознат")}“."
                        : $"Ќе го запишам контактот „{(name.Length > 0 ? name : "непознат")}“.",
                };
                if (nicknames.Count > 0) parts.Add($"Прекари: {string.Join(", ", nicknames)}.");
                if (emails.Count > 0) parts.Add($"Е-пошта: {string.Join("; и ", emails.Select(SpellEmail))}.");
                if (phones.Count > 0) parts.Add($"Телефон: {string.Join(" и ", phones.Select(Helper.SpokenPhone))}.");
                if (note.Length > 0) parts.Add($"Забелешка: {note}.");
                return Decision.Asking(string.Join(" ", parts));
            }

            case "delete_contact":
            {
                var src = input["contact"] as JsonObject ?? input;
                var name = Str(src, "name").Trim();
                if (name.Length == 0) name = Str(input, "name").Trim();
                if (name.Length == 0) name = key;
                if (name.Length == 0) name = value;
                return Decision.Asking($"Ќе го избришам контактот „{(name.Length > 0 ? name : "непознат")}“ од вашите контакти.");
            }

            default:
                return Decision.Denied(DeniedReason);
        }
    }

    /// <summary>
    /// An email address for the read-back: the part before @ letter by letter (NVDA reads single letters as letters),
    /// then «ет» and the domain with «точка»: "jovan.test@example.com" → "j o v a n точка t e s t, ет, example точка com".
    /// </summary>
    public static string SpellEmail(string email)
    {
        email = email.Trim();
        int at = email.IndexOf('@');
        if (at <= 0) return email;
        static string Sym(char c) => c switch { '.' => "точка", '-' => "цртичка", '_' => "долна цртичка", '+' => "плус", _ => c.ToString() };
        var local = string.Join(" ", email[..at].Select(Sym));
        var domain = email[(at + 1)..].Replace(".", " точка ").Replace("-", " цртичка ");
        return Regex.Replace($"{local}, ет, {domain}", @"\s+", " ").Trim();
    }

    // ---------------------------------------------------------------- Google connectors

    static Decision CheckConnector(string toolName, JsonObject input)
    {
        var (service, action) = SplitConnectorName(toolName);
        var words = Regex.Split(action, @"[_\-\s]+|(?<=[a-z])(?=[A-Z])").Select(w => w.ToLowerInvariant()).ToList();

        if (words.Contains("draft") && !words.Any(w => w is "send" or "delete" or "trash" or "remove")) return Decision.Allowed; // a draft sends nothing, deleting one still asks
        if (words.Any(ToolRules.ConnectorWriteWords.Contains))
        {
            if (OptOutCovers(service, words, input) is { } category && OptedOut(category))
            {
                Logger.Info($"{toolName}: allowed without asking (he switched off the confirmation for {category})");
                return Decision.Allowed;
            }
            return Decision.Asking(DescribeConnectorCall(service, words, input));
        }
        if (words.Any(ToolRules.ConnectorReadWords.Contains)) return Decision.Allowed;
        return Decision.Asking(DescribeConnectorCall(service, words, input)); // unknown: ask rather than guess
    }

    /// <summary>
    /// The opt-out category a connector call falls under, or null when it sends, deletes, shares or invites anyone
    /// (those are always confirmed). Calendar: create / update / respond, without attendees. Gmail: labels, archive,
    /// mark read. Drive: create, rename, move, copy.
    /// </summary>
    static string? OptOutCovers(string service, List<string> words, JsonObject input)
    {
        bool Any(params string[] w) => w.Any(words.Contains);
        if (Any("send", "reply", "forward", "delete", "trash", "share", "spam", "upload", "permission", "permissions", "cancel")) return null;
        if (service.Contains("Calendar"))
        {
            if (Any("remove")) return null;
            bool guests = input.Any(p => p.Key.ToLowerInvariant() is "attendees" or "guests" && p.Value is JsonArray { Count: > 0 });
            return !guests && Any("create", "insert", "update", "modify", "edit", "patch", "respond", "rsvp", "add") ? "calendar" : null;
        }
        if (service.Contains("Gmail"))
            return Any("label", "labels", "unlabel", "archive", "mark", "read", "unread", "star", "unstar", "untrash") ? "gmail_organize" : null;
        if (service.Contains("Drive"))
            return !Any("update", "modify", "edit", "patch", "remove") && Any("create", "insert", "rename", "move", "copy") ? "drive_organize" : null;
        return null;
    }

    /// <summary>"mcp__claude_ai_Google_Calendar__create_event" → ("Google Calendar", "create_event").</summary>
    static (string Service, string Action) SplitConnectorName(string toolName)
    {
        var rest = toolName["mcp__claude_ai_".Length..];
        var split = rest.IndexOf("__", StringComparison.Ordinal);
        return split < 0 ? (rest, "") : (rest[..split].Replace('_', ' '), rest[(split + 2)..]);
    }

    static string DescribeConnectorCall(string service, List<string> words, JsonObject input)
    {
        bool Has(params string[] w) => w.Any(words.Contains);
        bool calendar = service.Contains("Calendar"), drive = service.Contains("Drive");
        // "го ... настанот" (masculine) or "ја ... пораката / датотеката" (feminine)
        var (it, what) = calendar ? ("го", "настанот") : drive ? ("ја", "датотеката") : ("ја", "пораката");
        string verb =
            Has("send") ? "Ќе испратам е-пошта" :
            Has("reply") ? "Ќе одговорам на пораката" :
            Has("forward") ? "Ќе ја препратам пораката" :
            Has("delete", "trash", "remove") ? $"Ќе {it} избришам {what}" :
            Has("respond", "rsvp") ? "Ќе одговорам на поканата" :
            Has("create", "insert") || (Has("add") && Has("event", "file", "folder")) ?
                (calendar ? "Ќе направам нов настан во календарот" : drive ? "Ќе направам нова датотека" : "Ќе направам нова порака") :
            Has("update", "modify", "edit", "patch", "rename", "add") ? $"Ќе {it} променам {what}" :
            Has("share") ? "Ќе ја споделам датотеката" :
            Has("move") ? $"Ќе {it} преместам {what}" :
            Has("copy") ? "Ќе направам копија" :
            Has("upload") ? "Ќе прикачам датотека" :
            Has("archive") ? "Ќе ја архивирам пораката" :
            Has("cancel") ? $"Ќе {it} откажам {what}" :
            "Ќе направам промена";

        var fields = new List<(string Label, string Value)>();
        CollectFields(input, null, fields);
        var details = fields.GroupBy(f => f.Label)
            .Select(g => $"{char.ToUpper(g.Key[0])}{g.Key[1..]}: {string.Join(", ", g.Select(f => SpokenValue(g.Key, f.Value)).Distinct())}.");
        return $"{verb} преку {service}. {string.Join(" ", details)}".Trim();
    }

    static readonly Regex EmailAddress = new(
        @"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)+",
        RegexOptions.CultureInvariant);

    /// <summary>Formats email addresses for Macedonian TTS («@» → « ет », dots inside addresses → « точка »).</summary>
    static string SpokenValue(string label, string value)
    {
        bool isEmailField = label is "до" or "копија до" or "скриена копија до" or "е-пошта" or "гости";
        if (!isEmailField && !value.Contains('@')) return value;
        var result = EmailAddress.Replace(value, m => m.Value.Replace(".", " точка ").Replace("@", " ет "));
        result = result.Replace("@", " ет ");
        return Regex.Replace(result, @"\s+", " ").Trim();
    }

    /// <summary>Input field names (lower case, no _ or -) and how they are named when read aloud.</summary>
    static readonly Dictionary<string, string> FieldLabels = new()
    {
        ["to"] = "до", ["recipient"] = "до", ["recipients"] = "до", ["toaddresses"] = "до",
        ["cc"] = "копија до", ["bcc"] = "скриена копија до",
        ["subject"] = "наслов", ["summary"] = "наслов", ["title"] = "наслов", ["name"] = "име",
        ["body"] = "текст", ["text"] = "текст", ["content"] = "текст", ["message"] = "текст",
        ["plaintextbody"] = "текст", ["htmlbody"] = "текст", ["bodytext"] = "текст", ["textbody"] = "текст",
        ["start"] = "почеток", ["starttime"] = "почеток", ["startdatetime"] = "почеток",
        ["end"] = "крај", ["endtime"] = "крај", ["enddatetime"] = "крај",
        ["attendees"] = "гости", ["guests"] = "гости", ["location"] = "место", ["description"] = "опис",
        ["emailaddress"] = "е-пошта", ["role"] = "дозвола",
        ["attachments"] = "прилози", ["attachment"] = "прилози",
    };

    static readonly HashSet<string> SkippedFields = new() { "timezone", "mimetype", "colorid", "etag" };

    static void CollectFields(JsonNode? node, string? parentLabel, List<(string Label, string Value)> fields)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, child) in obj)
                {
                    var normalized = key.Replace("_", "").Replace("-", "").ToLowerInvariant();
                    if (SkippedFields.Contains(normalized) || normalized.EndsWith("id") || normalized.EndsWith("ids")) continue;
                    var label = FieldLabels.TryGetValue(normalized, out var l) ? l : parentLabel; // unknown keys inherit, e.g. start.dateTime
                    if (label != null) CollectFields(child, label, fields);
                }
                break;
            case JsonArray array:
                foreach (var item in array) CollectFields(item, parentLabel, fields);
                break;
            case JsonValue value when parentLabel != null:
                var text = value.ToString();
                if (text.Contains('<') && text.Contains('>')) text = WebUtility.HtmlDecode(Regex.Replace(text, "<[^>]+>", " "));
                text = Regex.Replace(text, @"\s+", " ").Trim();
                if (text.Length > 0) fields.Add((parentLabel, text));
                break;
        }
    }

    // ---------------------------------------------------------------- helpers

    static string Str(JsonObject? obj, string name) =>
        obj?[name] is JsonValue v && v.TryGetValue(out string? s) ? s ?? "" : "";

    static string ScalarStr(JsonObject? obj, string name) => obj?[name] switch
    {
        JsonValue v when v.TryGetValue(out string? s) => s ?? "",
        JsonValue v => v.ToString(),
        _ => "",
    };

    static List<string> StringList(JsonObject obj, params string[] keys)
    {
        var list = new List<string>();
        foreach (var key in keys)
        {
            switch (obj[key])
            {
                case JsonArray arr:
                    foreach (var item in arr)
                    {
                        var s = (item is JsonValue v && v.TryGetValue(out string? str) ? str : item?.ToString())?.Trim();
                        if (!string.IsNullOrEmpty(s)) list.Add(s);
                    }
                    break;
                case JsonValue v when v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s):
                    list.Add(s.Trim());
                    break;
            }
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Windows-MCP accepts booleans as true/false or "true"/"false".</summary>
    static bool Bool(JsonObject obj, string name) => obj[name] is JsonValue v &&
        ((v.TryGetValue(out bool b) && b) || (v.TryGetValue(out string? s) && s.Equals("true", StringComparison.OrdinalIgnoreCase)));
}
