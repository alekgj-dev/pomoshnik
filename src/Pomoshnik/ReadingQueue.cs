using System.Text.RegularExpressions;

namespace Pomoshnik;

/// <summary>
/// Universal tap-to-read queue for longer texts (documents, emails, web articles, clipboard).
/// Splits text into natural spoken chunks of ~260-380 characters along paragraph and sentence boundaries so
/// Right Ctrl tap advances to the next part, double tap goes back, and holding Right Ctrl lets the user ask
/// Claude about the current part without paying for AI tokens per chunk.
/// </summary>
sealed class ReadingQueue
{
    public const string StopLine = "Излеговте од режимот за читање.";
    const string StartOfTextLine = "Ова е почетокот.";
    const string EndOfTextLine = "Крај на текстот.";

    const int MinChunkLength = 260;
    const int MaxChunkLength = 380;

    readonly Speech _speech;
    readonly object _lock = new();
    readonly List<string> _chunks = new();
    string _title = "";
    string _sourceHint = "";
    int _index = -1;
    bool _active;

    /// <summary>Reading mode was entered or left (true = active).</summary>
    public event Action<bool>? ActiveChanged;

    /// <summary>When set, every spoken line is also echoed here (for tests).</summary>
    public Action<string>? Echo { get; set; }

    public ReadingQueue(Speech speech) => _speech = speech;

    public bool IsActive { get { lock (_lock) return _active; } }
    public string CurrentTitle { get { lock (_lock) return _active ? _title : ""; } }
    public int ChunkCount { get { lock (_lock) return _active ? _chunks.Count : 0; } }
    public int CurrentIndex { get { lock (_lock) return _active ? _index : -1; } }

    /// <summary>
    /// Splits <paramref name="fullText"/> into natural spoken chunks and starts reading. If the text fits in a
    /// single chunk, reads it immediately without entering multi-chunk reader mode.
    /// </summary>
    public void Start(string title, string fullText, string sourceHint = "")
    {
        var chunks = SplitIntoChunks(fullText);
        if (chunks.Count == 0)
        {
            Say("Текстот е празен.");
            return;
        }

        if (chunks.Count == 1)
        {
            Stop(announce: false);
            Say(chunks[0]);
            return;
        }

        var cleanTitle = Regex.Replace(title ?? "", @"\s+", " ").Trim();
        var cleanHint = Regex.Replace(sourceHint ?? "", @"\s+", " ").Trim();
        lock (_lock)
        {
            _title = cleanTitle;
            _sourceHint = cleanHint;
            _chunks.Clear();
            _chunks.AddRange(chunks);
            _index = 0;
            _active = true;
        }
        Logger.Info($"ReadingQueue started: «{cleanTitle}», {chunks.Count} chunks");
        ActiveChanged?.Invoke(true);

        var label = cleanTitle.Length > 0 ? $": {cleanTitle}" : "";
        var unit = chunks.Count == 1 ? "дел" : "дела";
        Say($"Режим за читање{label}. Има {chunks.Count} {unit}. Допрете Контрол за следен дел, двапати за претходен.");
        Say(chunks[0]);
    }

    /// <summary>Advances to the next chunk and speaks it; stops cleanly after the last chunk.</summary>
    public void Next()
    {
        string? chunk = null;
        bool reachedEnd = false;
        lock (_lock)
        {
            if (!_active) return;
            if (_index + 1 < _chunks.Count)
            {
                _index++;
                chunk = _chunks[_index];
            }
            else
            {
                reachedEnd = true;
            }
        }
        if (reachedEnd)
        {
            Say(EndOfTextLine);
            Stop(announce: false);
            return;
        }
        if (chunk != null) Say(chunk);
    }

    /// <summary>Moves back to the previous chunk and speaks it, or says we are at the start.</summary>
    public void Previous()
    {
        string? chunk = null;
        bool atStart = false;
        lock (_lock)
        {
            if (!_active) return;
            if (_index <= 0)
            {
                atStart = true;
            }
            else
            {
                _index--;
                chunk = _chunks[_index];
            }
        }
        if (atStart) { Say(StartOfTextLine); return; }
        if (chunk != null) Say(chunk);
    }

    /// <summary>Re-reads the current chunk.</summary>
    public void RepeatCurrent()
    {
        string? chunk;
        lock (_lock) chunk = _active && _index >= 0 && _index < _chunks.Count ? _chunks[_index] : null;
        if (chunk != null) Say(chunk);
    }

    /// <summary>Leaves reading mode.</summary>
    public void Stop(bool announce)
    {
        lock (_lock)
        {
            if (!_active) return;
            _active = false;
            _chunks.Clear();
            _index = -1;
            _title = "";
            _sourceHint = "";
        }
        Logger.Info("ReadingQueue stopped");
        ActiveChanged?.Invoke(false);
        if (announce) Say(StopLine);
    }

    /// <summary>Context line about the current chunk for Claude, or null when reading mode is inactive.</summary>
    public string? CurrentChunkContext()
    {
        lock (_lock)
        {
            if (!_active || _index < 0 || _index >= _chunks.Count) return null;
            var chunk = Regex.Replace(_chunks[_index], @"\s+", " ").Trim();
            var hint = _sourceHint.Length > 0 ? $", {_sourceHint}" : "";
            return $"[Режим за читање: „{_title}“ ({_index + 1} од {_chunks.Count}){hint}: „{chunk}“. " +
                   "Корисникот може да праша за овој дел или да каже „прескокни на…“. " +
                   "Ако барањето не е за ова, прво повикај read_queue_stop.]";
        }
    }

    void Say(string text)
    {
        Echo?.Invoke(text);
        _speech.Say(text);
    }

    /// <summary>
    /// Splits text into natural chunks of ~260-380 characters, preferring paragraph breaks and complete sentence
    /// boundaries (<see cref="Sentences.LastCompleteEnd"/>), then clause/word boundaries so words are never cut.
    /// </summary>
    internal static List<string> SplitIntoChunks(string fullText)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(fullText)) return result;

        var normalized = fullText.Replace("\r\n", "\n").Replace('\r', '\n');
        normalized = Regex.Replace(normalized, @"[ \t]+", " ");
        normalized = Regex.Replace(normalized, @"\n[ \t]+", "\n");
        normalized = Regex.Replace(normalized, @"\n{3,}", "\n\n").Trim();
        if (normalized.Length == 0) return result;

        int pos = 0;
        while (pos < normalized.Length)
        {
            while (pos < normalized.Length && char.IsWhiteSpace(normalized[pos])) pos++;
            if (pos >= normalized.Length) break;

            int remaining = normalized.Length - pos;
            if (remaining <= MaxChunkLength)
            {
                AddChunk(result, normalized[pos..]);
                break;
            }

            int cut = ChooseBreak(normalized, pos);
            if (cut <= pos) cut = Math.Min(normalized.Length, pos + MaxChunkLength);
            AddChunk(result, normalized[pos..cut]);
            pos = cut;
        }
        return result;
    }

    static int ChooseBreak(string text, int pos)
    {
        int maxEnd = Math.Min(text.Length, pos + MaxChunkLength);

        // 1. Prefer a paragraph break in the sweet spot [MinChunkLength..MaxChunkLength].
        int paraEnd = text.LastIndexOf("\n\n", maxEnd - 1, Math.Max(0, maxEnd - pos), StringComparison.Ordinal);
        if (paraEnd >= pos + MinChunkLength) return paraEnd + 2;

        // 2. Use Sentences.LastCompleteEnd with a small lookahead so a sentence ending near MaxChunkLength is seen.
        int probeLen = Math.Min(text.Length - pos, MaxChunkLength + 4);
        string window = text.Substring(pos, probeLen);
        int sentEnd = Sentences.LastCompleteEnd(window, 0);
        if (sentEnd > 0)
        {
            // If the lookahead included a sentence ending slightly past MaxChunkLength, stay within MaxChunkLength when possible.
            if (sentEnd > MaxChunkLength)
            {
                int shorter = Sentences.LastCompleteEnd(text.Substring(pos, MaxChunkLength), 0);
                if (shorter >= MinChunkLength / 2) sentEnd = shorter;
            }
            return pos + sentEnd;
        }

        // 3. No sentence boundary inside MaxChunkLength: prefer a clause boundary (comma, semicolon, colon, dash).
        for (int i = maxEnd - 1; i >= pos + MinChunkLength; i--)
        {
            if (text[i] is ',' or ';' or ':' or '—' or '–' && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1]))
                return i + 1;
        }

        // 4. Otherwise break on the last whitespace before MaxChunkLength (never mid-word).
        for (int i = maxEnd; i > pos; i--)
        {
            if (i < text.Length && char.IsWhiteSpace(text[i])) return i;
        }

        // 5. Fallback for a single uninterrupted token longer than MaxChunkLength (e.g. a very long URL).
        return maxEnd;
    }

    static void AddChunk(List<string> chunks, string raw)
    {
        var clean = Regex.Replace(raw, @"\s*\n+\s*", " ").Trim();
        clean = Regex.Replace(clean, @"\s{2,}", " ");
        if (clean.Length > 0) chunks.Add(clean);
    }
}
