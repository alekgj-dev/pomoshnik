using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Pomoshnik;

/// <summary>How much the app says while a Claude turn runs (settings.json progressDetail).</summary>
enum ProgressDetail { Quiet, Normal, Detailed }

/// <summary>
/// Live progress of one Claude turn, built by the app from the tool calls it allows (ToolRules.ProgressSteps), not by
/// extra AI work: the current step, a count per kind of step, the elapsed time. It decides what to say and when;
/// Assistant does the speaking and checks the conditions (not while he records, not while a confirmation waits, not
/// while something is being said). Pure logic with the time passed in, so --test-progress can drive it with a
/// synthetic sequence of tool calls.
///
///   quiet     the first narration phrase only (Assistant.Narrate), then the soft pulse; no «Сè уште работам»
///   normal    a step when the KIND of activity changes, at most one every 8 s, never the same line twice in a turn;
///             after 20 s without speech the current step: «Сè уште ја читам страницата на Gmail.»
///   detailed  every step, at most one line every 3 s; steps that come faster are merged into the next line
/// Nothing is said once Claude's text came after the last step (the answer may have started).
/// </summary>
sealed class ProgressTracker
{
    public static readonly TimeSpan NormalGap = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan DetailedGap = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan StillAfter = TimeSpan.FromSeconds(20);
    const int MaxMerged = 3;

    public sealed record Step(string Kind, string Phrase, string Normal, DateTime At);

    DateTime _start;
    Step? _current;
    readonly Dictionary<string, int> _counts = new();
    readonly List<ToolRules.ProgressStep> _kindsInOrder = new(); // first row of each counted kind (for «Досега …»)
    string _site = "";
    string? _lastSpokenKind;
    readonly HashSet<string> _spokenLines = new();
    DateTime _lastProgressAt = DateTime.MinValue;
    DateTime _lastTextAt = DateTime.MinValue;
    Step? _pendingNormal;
    readonly List<string> _pendingDetailed = new();
    public bool Active { get; private set; }

    public Step? Current => _current;

    /// <summary>A new turn starts (also after an interrupt: everything of the old turn is forgotten).</summary>
    public void Start(DateTime now)
    {
        _start = now;
        _current = null;
        _counts.Clear();
        _kindsInOrder.Clear();
        _site = "";
        _lastSpokenKind = null;
        _spokenLines.Clear();
        _lastProgressAt = DateTime.MinValue;
        _lastTextAt = DateTime.MinValue;
        _pendingNormal = null;
        _pendingDetailed.Clear();
        Active = true;
    }

    public void Stop()
    {
        Active = false;
        _pendingNormal = null;
        _pendingDetailed.Clear();
    }

    /// <summary>Claude's own text is being spoken: queued steps are old news, and the answer may have started.</summary>
    public void OnText(DateTime now)
    {
        _lastTextAt = now;
        _pendingNormal = null;
        _pendingDetailed.Clear();
    }

    /// <summary>
    /// An allowed tool call. <paramref name="narrated"/>: the app's first narration phrase was just said for it (that
    /// counts as this step's line). Returns the line to say now, or null (nothing, or later from <see cref="Tick"/>).
    /// </summary>
    public string? OnStep(string toolName, JsonObject? input, DateTime now, ProgressDetail level, bool canSpeak, bool narrated)
    {
        if (!Active) return null;
        if (UrlOf(toolName, input) is { } url && SiteName(url) is { Length: > 0 } site) _site = site;
        var row = ToolRules.ProgressStepFor(toolName, input);
        if (row == null) return null;

        // Claude already said what it will do before its first tool («Во ред, ќе ги барам …»): that is this step's line.
        if (_current == null && _lastTextAt != DateTime.MinValue) narrated = true;
        var phrase = Render(row.Phrase, input, row.Fallback);
        var normal = row.Normal == null ? phrase : row.Normal.Length == 0 ? "" : Render(row.Normal, input, null);
        var step = new Step(row.Kind, phrase, normal, now);
        _current = step;
        if (_counts.TryGetValue(row.Kind, out var n)) _counts[row.Kind] = n + 1;
        else { _counts[row.Kind] = 1; _kindsInOrder.Add(row); }

        if (narrated)
        {
            _lastSpokenKind = step.Kind;
            if (normal.Length > 0) _spokenLines.Add(normal);
            _lastProgressAt = now;
            return null;
        }
        switch (level)
        {
            case ProgressDetail.Normal:
                if (normal.Length == 0) return null; // detailed only: keep what is pending
                _pendingNormal = step.Kind == _lastSpokenKind || _spokenLines.Contains(normal) ? null : step;
                break;
            case ProgressDetail.Detailed:
                if (_pendingDetailed.Count == 0 || _pendingDetailed[^1] != phrase) _pendingDetailed.Add(phrase);
                break;
            default:
                return null;
        }
        return canSpeak ? TryEmit(now, level) : null;
    }

    /// <summary>
    /// Every second while the turn runs and nothing is being said. <paramref name="lastSpokenAt"/>: when anything was
    /// last said (or the turn started). Returns a pending step, the «Сè уште …» line, or null.
    /// </summary>
    public string? Tick(DateTime now, ProgressDetail level, DateTime lastSpokenAt)
    {
        if (!Active || level == ProgressDetail.Quiet) return null;
        if (TryEmit(now, level) is { } line) return line;
        if (now - lastSpokenAt < StillAfter) return null;
        _lastProgressAt = now;
        if (_current is { } cur && cur.At > _lastTextAt && StillBody(cur) is { Length: > 0 } body) return "Сè уште " + body + ".";
        return Assistant.StillWorkingLine;
    }

    string? TryEmit(DateTime now, ProgressDetail level)
    {
        var gapFrom = _lastProgressAt > _lastTextAt ? _lastProgressAt : _lastTextAt;
        if (level == ProgressDetail.Normal)
        {
            if (_pendingNormal == null || now - gapFrom < NormalGap) return null;
            var step = _pendingNormal;
            _pendingNormal = null;
            _lastSpokenKind = step.Kind;
            _spokenLines.Add(step.Normal);
            _lastProgressAt = now;
            return step.Normal;
        }
        if (level == ProgressDetail.Detailed)
        {
            if (_pendingDetailed.Count == 0 || now - gapFrom < DetailedGap) return null;
            var line = string.Join(" ", _pendingDetailed.Skip(Math.Max(0, _pendingDetailed.Count - MaxMerged)));
            _pendingDetailed.Clear();
            _lastSpokenKind = _current?.Kind;
            _lastProgressAt = now;
            return line;
        }
        return null;
    }

    /// <summary>
    /// The answer to «докаде си» while the turn runs, 1–2 sentences: «Работам 25 секунди и сега ја читам страницата на
    /// Gmail. Досега пребарав еднаш и отворив две страници.»
    /// </summary>
    public string StatusAnswer(DateTime now)
    {
        var elapsed = Elapsed(now - _start);
        string doing = _current is { } cur && cur.At > _lastTextAt
            ? LowerFirst(cur.Phrase.TrimEnd('.'))
            : _current == null ? "размислувам како да почнам" : "размислувам за следниот чекор";
        var first = $"Работам {elapsed} и сега {doing}.";
        var done = _kindsInOrder.Where(r => r.DoneOne != null && r.DoneMany != null)
            .Select(r => (Row: r, N: _counts[r.Kind]))
            .Take(3)
            .Select(x => x.N == 1 ? x.Row.DoneOne! : x.Row.DoneMany!.Replace("{n}", NumberWord(x.N, x.Row.Feminine)))
            .ToList();
        if (done.Count == 0) return first;
        var list = done.Count == 1 ? done[0] : string.Join(", ", done.Take(done.Count - 1)) + " и " + done[^1];
        return $"{first} Досега {list}.";
    }

    // ------------------------------------------------------------------------------------------------ helpers

    static string? StillBody(Step step)
    {
        var text = step.Normal.Length > 0 ? step.Normal : step.Phrase;
        return LowerFirst(text.TrimEnd('.'));
    }

    static string LowerFirst(string s) =>
        s.Length > 1 && char.IsUpper(s[0]) && !char.IsUpper(s[1]) ? char.ToLowerInvariant(s[0]) + s[1..] : s;

    /// <summary>«25 секунди», «една минута», «2 минути и 10 секунди».</summary>
    public static string Elapsed(TimeSpan t)
    {
        int total = Math.Max(1, (int)Math.Round(t.TotalSeconds));
        if (total < 60) return total == 1 ? "една секунда" : $"{total} секунди";
        int m = total / 60, s = total % 60;
        var minutes = m == 1 ? "една минута" : $"{m} минути";
        return s >= 10 ? $"{minutes} и {s} секунди" : minutes;
    }

    /// <summary>2–10 as words (два/две), else digits.</summary>
    public static string NumberWord(int n, bool feminine) => n switch
    {
        2 => feminine ? "две" : "два",
        3 => "три", 4 => "четири", 5 => "пет", 6 => "шест", 7 => "седум", 8 => "осум", 9 => "девет", 10 => "десет",
        _ => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    static string? UrlOf(string toolName, JsonObject? input) =>
        input?["url"] is JsonValue v && v.TryGetValue(out string? u) && u.Length > 0 ? u : null;

    /// <summary>A spoken name for the site of a URL: Gmail, Фејсбук, YouTube, Google, Википедија, else the host without www.</summary>
    public static string SiteName(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Host.Length == 0) return "";
        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        if (host == "mail.google.com") return "Gmail";
        if (host == "calendar.google.com") return "Google Calendar";
        if (host is "drive.google.com" or "docs.google.com") return "Google Drive";
        if (host == "facebook.com" || host.EndsWith(".facebook.com", StringComparison.Ordinal)) return "Фејсбук";
        if (host is "youtube.com" or "m.youtube.com" or "music.youtube.com" or "youtu.be") return "YouTube";
        if (Regex.IsMatch(host, @"^google\.[a-z.]+$")) return "Google";
        if (host.EndsWith("wikipedia.org", StringComparison.Ordinal)) return "Википедија";
        return host;
    }

    static readonly Regex Optional = new(@"\[([^\[\]]*)\]");
    static readonly Regex Placeholder = new(@"\{(\w+)\}");

    /// <summary>Fills the placeholders; a [part] with an empty one is dropped; an empty one outside [ ] → fallback.</summary>
    string Render(string template, JsonObject? input, string? fallback)
    {
        string Value(string name) => name switch
        {
            "query" => Words(Str(input, "query"), 6),
            "element" => Words(Str(input, "element").Replace("\"", "").Replace("„", "").Replace("“", ""), 6),
            "domain" => SiteName(Str(input, "url")),
            "site" => _site,
            "key" => Words(Str(input, "key"), 3),
            "name" => Words(Str(input, "name"), 4),
            "folder" => Words(Str(input, "folder").Replace('\\', '/').TrimEnd('/').Split('/').LastOrDefault() ?? "", 4),
            _ => "",
        };
        var text = Optional.Replace(template, m =>
        {
            bool empty = false;
            var inner = Placeholder.Replace(m.Groups[1].Value, p => { var v = Value(p.Groups[1].Value); if (v.Length == 0) empty = true; return v; });
            return empty ? "" : inner;
        });
        bool missing = false;
        text = Placeholder.Replace(text, p => { var v = Value(p.Groups[1].Value); if (v.Length == 0) missing = true; return v; });
        if (missing) return fallback ?? Regex.Replace(Placeholder.Replace(template, ""), @"\[[^\]]*\]", "");
        return text;
    }

    static string Str(JsonObject? input, string name) =>
        input?[name] is JsonValue v && v.TryGetValue(out string? s) ? s.Trim() : "";

    static string Words(string text, int max)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', words.Take(max)).Trim(' ', ',', '.', ':', ';');
    }
}
