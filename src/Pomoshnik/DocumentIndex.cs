using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Pomoshnik;

/// <summary>
/// find_documents: his documents by content or name, anywhere in DocumentScope, in about a second.
///
/// Two engines, merged:
///   1. The app's own text cache (always works). Every supported file in the scope is in a catalog (path, size,
///      modification time); its extracted text (first 200,000 characters, files up to 50 MB, Documents.ExtractText)
///      is stored in &lt;local data&gt;\docindex\texts\&lt;hash&gt;.cache and its distinct words, as NameMatcher keys
///      (Cyrillic and Latin spellings are the same key), in memory and in catalog.bin. A background thread loads the
///      catalog at start, walks the scope (known folders first), extracts new and changed files (newest first) and
///      then follows FileSystemWatcher events (plus a full walk every 30 minutes). A query first extracts files the
///      watcher marked as changed; on a cold cache it extracts the files whose names match and then the newest
///      ones until about 4.5 s and says that more is still being read.
///   2. The Windows Search index (WindowsSearch.cs): one CONTAINS query per term, at most 2 s, never blocking.
///      Its hits that the cache has not read yet are extracted on the spot when there is time.
///
/// Matching: query words become keys, stop-words are dropped, and each key is stemmed by stripping a Macedonian
/// ending (договорот → договор, Марковиот → Марко, станот → стан). A stem of 5+ letters matches every word that
/// starts with it (minus its last 2 letters, at least 5); a shorter stem must equal the word's own stem.
/// Ranking: distinct terms matched (content, name or folder), a bonus for terms in the name and for all terms
/// matched, then for repeated and close-together terms in the text, and recency as the tie-breaker.
/// </summary>
static class DocumentIndex
{
    const long MaxFileBytes = 50L * 1024 * 1024;
    const int MaxChars = 200_000;
    const int FormatVersion = 1;
    static readonly TimeSpan RescanEvery = TimeSpan.FromMinutes(30);
    static readonly TimeSpan ColdBudget = TimeSpan.FromMilliseconds(3800);
    static readonly TimeSpan WarmBudget = TimeSpan.FromMilliseconds(1100);
    static readonly CultureInfo Macedonian = CultureInfo.GetCultureInfo("mk-MK");

    public enum Engines { Cache = 1, Index = 2, Both = 3 }

    enum Status : byte { Pending, Text, Empty, Scanned, TooBig, CloudOnly, Failed }

    sealed record Entry(string Path, long Size, long Ticks, Status Status, int[] Words)
    {
        public DateTime Modified => new DateTime(Ticks, DateTimeKind.Utc).ToLocalTime();
    }

    static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
    static readonly object VocabLock = new();
    static readonly List<string> Vocab = new();
    static readonly List<string> VocabStems = new();
    static readonly Dictionary<string, int> VocabIds = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, string> KeyCache = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, byte> Dirty = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, byte> Extracting = new(StringComparer.OrdinalIgnoreCase);
    static readonly AutoResetEvent Wake = new(false);
    static readonly ManualResetEventSlim CatalogDone = new(false);
    static readonly object StartLock = new();
    static readonly object SaveLock = new();
    static readonly List<FileSystemWatcher> Watchers = new();
    static Thread? _worker;
    static volatile bool _loaded, _loadedFromDisk, _catalogComplete, _rescanSoon;
    static int _changesSinceSave;
    static string? _dir;

    static readonly Regex WordPattern = new(@"[\p{L}\p{M}\p{N}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // ================================================================ background indexing

    /// <summary>Start the background indexer (idempotent). Called when the in-app MCP server is created.</summary>
    public static void StartBackground()
    {
        lock (StartLock)
        {
            if (_worker != null) return;
            _worker = new Thread(Worker) { IsBackground = true, Name = "DocumentIndex", Priority = ThreadPriority.BelowNormal };
            _worker.Start();
        }
    }

    /// <summary>Paths of every document in the scope once the catalog is usable (loaded or walked), else null.</summary>
    public static IReadOnlyList<string>? CatalogPaths()
    {
        if (!(_catalogComplete || _loadedFromDisk)) return null;
        return Entries.Keys.ToList();
    }

    /// <summary>(documents in the catalog, still to read, whether the walk of the scope has finished).</summary>
    public static (int Total, int Pending, bool CatalogComplete) Stats()
    {
        int total = 0, pending = 0;
        foreach (var e in Entries.Values) { total++; if (e.Status == Status.Pending) pending++; }
        return (total, pending, _catalogComplete);
    }

    /// <summary>Tests: wait until the walk is done and nothing is left to read.</summary>
    public static bool WaitUntilIdle(TimeSpan timeout)
    {
        StartBackground();
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            var (_, pending, complete) = Stats();
            if (complete && pending == 0 && Dirty.IsEmpty && Extracting.IsEmpty) { Save(); return true; }
            Thread.Sleep(200);
        }
        return false;
    }

    /// <summary>Tests (--cold): forget everything and delete the cache folder. Call before anything else.</summary>
    public static void ResetForTest()
    {
        var dir = AppPaths.DocumentIndexDir;
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Warn($"Could not delete {dir}: {ex.Message}"); }
    }

    static string Dir => _dir ??= AppPaths.DocumentIndexDir;
    static string CatalogFile => Path.Combine(Dir, "catalog.bin");
    static string TextFile(string path) =>
        Path.Combine(Dir, "texts", Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..24] + ".cache");

    static void Worker()
    {
        try
        {
            EnsureLoaded();
            // Warm the name and folder words of every known file, so the first query does not pay for them.
            foreach (var path in Entries.Keys) { NameKeys(path); PlaceKeys(path); }
            while (true)
            {
                var walk = Stopwatch.StartNew();
                Rescan();
                Logger.Info($"Document index: walked the scope in {walk.ElapsedMilliseconds} ms, {Entries.Count} documents, {Stats().Pending} to read");
                StartWatchers();
                var due = DateTime.UtcNow + RescanEvery;
                ExtractPending(() => _rescanSoon);
                Save();
                while (DateTime.UtcNow < due && !_rescanSoon)
                {
                    Wake.WaitOne(due - DateTime.UtcNow);
                    if (_rescanSoon) break;
                    Thread.Sleep(2000); // let a saving program finish writing
                    ProcessDirty(TimeSpan.FromSeconds(30));
                    ExtractPending(() => _rescanSoon);
                    Save();
                }
                _rescanSoon = false;
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Document index worker stopped", ex);
        }
    }

    static void EnsureLoaded()
    {
        lock (StartLock)
        {
            if (_loaded) return;
            _loaded = true;
            var watch = Stopwatch.StartNew();
            try
            {
                if (!File.Exists(CatalogFile)) return;
                using var reader = new BinaryReader(File.OpenRead(CatalogFile), Encoding.UTF8);
                if (new string(reader.ReadChars(4)) != "PDIX" || reader.ReadInt32() != FormatVersion) return;
                int vocabCount = reader.ReadInt32();
                var ids = new int[vocabCount];
                lock (VocabLock)
                    for (int i = 0; i < vocabCount; i++) ids[i] = VocabIdLocked(reader.ReadString());
                int count = reader.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    var path = reader.ReadString();
                    long size = reader.ReadInt64(), ticks = reader.ReadInt64();
                    var status = (Status)reader.ReadByte();
                    int n = reader.Read7BitEncodedInt();
                    var words = new int[n];
                    for (int j = 0; j < n; j++) words[j] = ids[reader.Read7BitEncodedInt()];
                    Entries[path] = new Entry(path, size, ticks, status, words);
                }
                _loadedFromDisk = true;
                Logger.Info($"Document index: loaded {count} documents, {vocabCount} words in {watch.ElapsedMilliseconds} ms");
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException)
            {
                Logger.Warn($"Document index: catalog not loaded ({ex.Message}); starting fresh");
                Entries.Clear();
            }
        }
    }

    static void Save()
    {
        if (Interlocked.Exchange(ref _changesSinceSave, 0) == 0 && File.Exists(CatalogFile)) return;
        lock (SaveLock)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var entries = Entries.Values.ToArray();
                var used = new Dictionary<int, int>();
                foreach (var e in entries) foreach (var w in e.Words) if (!used.ContainsKey(w)) used[w] = used.Count;
                string[] words;
                lock (VocabLock) words = used.OrderBy(u => u.Value).Select(u => Vocab[u.Key]).ToArray();
                var temp = CatalogFile + "." + Environment.ProcessId + ".tmp";
                using (var writer = new BinaryWriter(File.Create(temp), Encoding.UTF8))
                {
                    writer.Write("PDIX".ToCharArray());
                    writer.Write(FormatVersion);
                    writer.Write(words.Length);
                    foreach (var w in words) writer.Write(w);
                    writer.Write(entries.Length);
                    foreach (var e in entries)
                    {
                        writer.Write(e.Path); writer.Write(e.Size); writer.Write(e.Ticks); writer.Write((byte)e.Status);
                        writer.Write7BitEncodedInt(e.Words.Length);
                        foreach (var w in e.Words) writer.Write7BitEncodedInt(used[w]);
                    }
                }
                File.Move(temp, CatalogFile, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Logger.Warn($"Document index: could not save the catalog: {ex.Message}");
            }
        }
    }

    /// <summary>Walk the whole scope: new and changed files become Pending, files that are gone are dropped.</summary>
    static void Rescan()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in DocumentScope.Enumerate(DocumentScope.Roots))
        {
            try
            {
                seen.Add(file.FullName);
                long size = file.Length, ticks = file.LastWriteTimeUtc.Ticks;
                if (Entries.TryGetValue(file.FullName, out var e) && e.Size == size && e.Ticks == ticks) continue;
                Entries[file.FullName] = new Entry(file.FullName, size, ticks, Status.Pending, Array.Empty<int>());
                Interlocked.Increment(ref _changesSinceSave);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        foreach (var path in Entries.Keys)
            if (!seen.Contains(path)) Remove(path);
        _catalogComplete = true;
        CatalogDone.Set();
    }

    static void Remove(string path)
    {
        if (Entries.TryRemove(path, out _)) Interlocked.Increment(ref _changesSinceSave);
        try { File.Delete(TextFile(path)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Read the pending files, newest first, until none are left or stop() says so.</summary>
    static void ExtractPending(Func<bool> stop)
    {
        var lastSave = Stopwatch.StartNew();
        var pending = Entries.Values.Where(e => e.Status == Status.Pending).OrderByDescending(e => e.Ticks).ToList();
        foreach (var item in pending)
        {
            if (stop()) return;
            if (!Dirty.IsEmpty) ProcessDirty(TimeSpan.FromSeconds(5));
            if (Entries.TryGetValue(item.Path, out var current) && current.Status == Status.Pending) Extract(current);
            if (lastSave.Elapsed > TimeSpan.FromSeconds(30)) { Save(); lastSave.Restart(); }
        }
    }

    /// <summary>Read one file now. Returns the new entry, or null when it is gone or another thread is reading it.</summary>
    static Entry? Extract(Entry e)
    {
        if (!Extracting.TryAdd(e.Path, 0)) return null;
        try
        {
            var file = new FileInfo(e.Path);
            if (!file.Exists) { Remove(e.Path); return null; }
            long size = file.Length, ticks = file.LastWriteTimeUtc.Ticks;
            Status status;
            string text = "";
            if (DocumentScope.IsCloudOnly(file.Attributes)) status = Status.CloudOnly;
            else if (size > MaxFileBytes) status = Status.TooBig;
            else
            {
                var timer = Stopwatch.StartNew();
                try
                {
                    text = Documents.ExtractText(file, MaxChars, fast: true);
                    if (timer.ElapsedMilliseconds > 3000)
                        Logger.Info($"Document index: slow {file.Extension} ({size / 1024} KB) took {timer.ElapsedMilliseconds} ms");
                    status = text == Documents.ScannedMarker ? Status.Scanned : text.Trim().Length == 0 ? Status.Empty : Status.Text;
                }
                catch (Exception ex)
                {
                    status = Status.Failed;
                    Logger.Info($"Document index: could not read {file.Extension} ({ex.GetType().Name}: {ex.Message.Split('\n')[0]})");
                }
            }
            var words = status == Status.Text ? WordIds(text) : Array.Empty<int>();
            try
            {
                if (status == Status.Text)
                {
                    Directory.CreateDirectory(Path.Combine(Dir, "texts"));
                    File.WriteAllText(TextFile(e.Path), text, new UTF8Encoding(false));
                }
                else File.Delete(TextFile(e.Path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Logger.Warn($"Document index: could not store text: {ex.Message}"); }
            var entry = new Entry(e.Path, size, ticks, status, words);
            Entries[e.Path] = entry;
            Interlocked.Increment(ref _changesSinceSave);
            return entry;
        }
        finally
        {
            Extracting.TryRemove(e.Path, out _);
        }
    }

    static void StartWatchers()
    {
        lock (Watchers)
        {
            if (Watchers.Count > 0) return;
            foreach (var root in DocumentScope.Roots)
            {
                try
                {
                    var watcher = new FileSystemWatcher(root.Path)
                    {
                        IncludeSubdirectories = true,
                        InternalBufferSize = 64 * 1024,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.DirectoryName,
                    };
                    var rootPath = root.Path;
                    watcher.Created += (_, e) => Touched(rootPath, e.FullPath);
                    watcher.Changed += (_, e) => Touched(rootPath, e.FullPath);
                    watcher.Deleted += (_, e) => Touched(rootPath, e.FullPath);
                    watcher.Renamed += (_, e) =>
                    {
                        if (!DocumentScope.IsSupportedName(Path.GetFileName(e.FullPath)) &&
                            !DocumentScope.IsSupportedName(Path.GetFileName(e.OldFullPath)))
                        {
                            if (Directory.Exists(e.FullPath) && !HasExcludedFolder(rootPath, e.FullPath, includeLast: true))
                            {
                                _rescanSoon = true;
                                Wake.Set();
                            }
                            return;
                        }
                        Touched(rootPath, e.OldFullPath);
                        Touched(rootPath, e.FullPath);
                    };
                    watcher.Error += (_, e) => { _rescanSoon = true; Wake.Set(); };
                    watcher.EnableRaisingEvents = true;
                    Watchers.Add(watcher);
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    Logger.Warn($"Document index: cannot watch {root.Name}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>A watcher event: cheap filters first (extension, excluded folder names), the rest when it is processed.</summary>
    static void Touched(string root, string path)
    {
        if (!DocumentScope.IsSupportedName(Path.GetFileName(path))) return;
        if (HasExcludedFolder(root, path, includeLast: false)) return;
        Dirty[path] = 0;
        Wake.Set();
    }

    static bool HasExcludedFolder(string root, string path, bool includeLast)
    {
        var relative = path.Length > root.Length ? path[root.Length..] : "";
        var folders = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        int limit = includeLast ? folders.Length : folders.Length - 1;
        for (int i = 0; i < limit; i++)
            if (DocumentScope.IsExcludedName(folders[i])) return true;
        return false;
    }

    /// <summary>Changed paths from the watcher: gone → dropped; new or changed and in scope → Pending.</summary>
    static void ProcessDirty(TimeSpan budget)
    {
        var watch = Stopwatch.StartNew();
        foreach (var path in Dirty.Keys)
        {
            if (watch.Elapsed > budget) return;
            Dirty.TryRemove(path, out _);
            var (file, _) = DocumentScope.Check(path);
            if (file == null) { if (Entries.ContainsKey(path)) Remove(path); continue; }
            long size = file.Length, ticks = file.LastWriteTimeUtc.Ticks;
            if (Entries.TryGetValue(path, out var e) && e.Size == size && e.Ticks == ticks) continue;
            Entries[path] = new Entry(path, size, ticks, Status.Pending, e?.Words ?? Array.Empty<int>());
            Interlocked.Increment(ref _changesSinceSave);
        }
    }

    // ================================================================ words

    /// <summary>The NameMatcher key of one word (Cyrillic and Latin spellings give the same key).</summary>
    static string WordKey(string raw)
    {
        var lower = raw.ToLowerInvariant();
        if (KeyCache.TryGetValue(lower, out var key)) return key;
        key = NameMatcher.Key(lower).Replace(" ", "");
        // ConcurrentDictionary.Count takes every internal lock (about a thousand once the cache is big): with many
        // search threads that made one query take minutes in the long-running app. Count with a counter instead.
        if (KeyCache.TryAdd(lower, key) && Interlocked.Increment(ref _keyCacheCount) > 400_000)
        {
            KeyCache.Clear();
            Interlocked.Exchange(ref _keyCacheCount, 0);
        }
        return key;
    }

    static readonly ConcurrentDictionary<string, char> FirstLetterCache = new(StringComparer.Ordinal);
    static int _firstLetterCount, _keyCacheCount;

    /// <summary>The first letter of a word's key, from its first three characters only («Ч…» → c, "sh…" → s, "tch…" → c).</summary>
    static char FirstKeyLetter(ReadOnlySpan<char> word)
    {
        var head = word[..Math.Min(3, word.Length)].ToString().ToLowerInvariant();
        if (FirstLetterCache.TryGetValue(head, out var c)) return c;
        var key = NameMatcher.Key(head);
        c = key.Length > 0 ? key[0] : ' ';
        if (Volatile.Read(ref _firstLetterCount) < 100_000 && FirstLetterCache.TryAdd(head, c)) Interlocked.Increment(ref _firstLetterCount);
        return c;
    }

    static int[] WordIds(string text)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in WordPattern.Matches(text))
        {
            if (m.Length < 2 || m.Length > 40) continue;
            var key = WordKey(m.Value);
            if (key.Length >= 2) keys.Add(key);
        }
        var ids = new int[keys.Count];
        int i = 0;
        lock (VocabLock) foreach (var key in keys) ids[i++] = VocabIdLocked(key);
        Array.Sort(ids);
        return ids;
    }

    static int VocabIdLocked(string key)
    {
        if (VocabIds.TryGetValue(key, out var id)) return id;
        id = Vocab.Count;
        Vocab.Add(key);
        VocabStems.Add(Stem(key));
        VocabIds[key] = id;
        return id;
    }

    /// <summary>Macedonian endings on keys (ј is "i" in keys; doubled letters are collapsed): longest first.</summary>
    static readonly string[] Suffixes =
    {
        "ovite", "evite", "oviot", "eviot", "iata", "iot", "ite", "ata", "ovi", "evi", "ot", "ov", "ev", "ta", "to", "te",
        "i", "a", "e", "o", "u",
    };

    /// <summary>
    /// Strip up to two endings (писмото → писмо → писм), keeping at least 3 letters; words with digits stay. The
    /// articles -та, -то, -те only follow a vowel (жена+та, писмо+то), so «листа» loses only its -а, like «листата».
    /// </summary>
    public static string Stem(string key) => key.Any(char.IsDigit) ? key : StripEndings(key, Suffixes);

    /// <summary>Words that say nothing about which document (NameMatcher keys).</summary>
    static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        // Macedonian function words and pronouns
        "za", "od", "na", "so", "vo", "do", "i", "e", "se", "si", "mi", "mu", "go", "ga", "gi", "ia", "da", "ne", "li", "ili", "kai",
        "kade", "kako", "sto", "toa", "taa", "toi", "tie", "ova", "ovoi", "ovaa", "ovie", "nas", "vas", "me", "te", "moi", "moiot",
        "moeto", "moiata", "moite", "nekoi", "nekoe", "nekoia", "edno", "eden", "edna", "pa", "a", "no", "deka", "bese", "e", "su",
        // document / file / search words
        "fail", "faila", "failot", "failovi", "failovite", "faiol", "naidi", "pronaidi", "barai", "baram", "otvori", "procitai",
        "pokazi", "kazi", "imam", "ima", "imase", "koi", "koia", "koe", "zbor", "pisuva", "pisuvase",
        // time words (dates are passed as modified_after / modified_before)
        "minata", "minatata", "minatiot", "minatoto", "prethodna", "prethodnata", "nedela", "nedelata", "mesec", "mesecot",
        "godina", "godinata", "vcera", "denes", "skoro", "neodamna", "ovaa", "lani",
        // English
        "the", "an", "of", "for", "my", "about", "from", "with", "to", "in", "on", "at", "find", "search", "open", "file", "files",
        "doc", "docs", "last", "week", "month", "year", "recent", "that", "this", "where", "is", "it", "me", "please",
    };

    static bool IsStopWord(string key) =>
        StopWords.Contains(key) || key.StartsWith("dokument", StringComparison.Ordinal) || key.StartsWith("document", StringComparison.Ordinal) ||
        key.StartsWith("datotek", StringComparison.Ordinal);

    /// <summary>One search term: its key, stem and (for stems of 5+ letters) the prefix that matches.</summary>
    sealed record Term(int Index, string Raw, string Key, string Stem, string? Prefix)
    {
        public bool Matches(string key, string keyStem) =>
            Prefix != null ? key.StartsWith(Prefix, StringComparison.Ordinal) : keyStem == Stem || key == Key;
    }

    static List<Term> ParseTerms(string query)
    {
        var terms = new List<Term>();
        foreach (Match m in WordPattern.Matches(query))
        {
            var key = WordKey(m.Value);
            if (key.Length == 0 || IsStopWord(key)) continue;
            var stem = Stem(key);
            if (terms.Any(t => t.Stem == stem)) continue;
            string? prefix = stem.Length >= 5 ? stem[..Math.Max(5, stem.Length - 2)] : null;
            terms.Add(new Term(terms.Count, m.Value.ToLowerInvariant(), key, stem, prefix));
            if (terms.Count == 8) break;
        }
        return terms;
    }

    // ================================================================ search

    public sealed record Hit(string Path, string Name, string Place, DateTime Modified, string Snippet, double Score, string Engines);

    public sealed class FindResult
    {
        public List<Hit> Hits { get; } = new();
        public string Query { get; init; } = "";
        public int TermCount { get; set; }
        public string? Note { get; set; }
        public long TotalMs { get; set; }
        public long CacheMs { get; set; }
        public long IndexMs { get; set; }
        public string IndexStatus { get; set; } = "not used";
        public int IndexHits { get; set; }
        public int Extracted { get; set; }
        public bool Cold { get; set; }
        /// <summary>The folders searched, when he named one («во Faks»); null = everywhere.</summary>
        public IReadOnlyList<string>? Folders { get; set; }
        /// <summary>Documents that hold every word (UDP and TCP), of all that hold at least one.</summary>
        public int AllTerms { get; set; }
        public int AnyTerm { get; set; }
        public int Documents { get; set; }
        public int Pending { get; set; }
        /// <summary>Where the time went (tests).</summary>
        public string Phases { get; set; } = "";
        /// <summary>The parsed terms: prefix* or =stem (tests).</summary>
        public string Terms { get; set; } = "";
    }

    static readonly Dictionary<string, string[]> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["word"] = new[] { ".docx", ".odt", ".rtf" },
        ["pdf"] = new[] { ".pdf" },
        ["text"] = new[] { ".txt", ".md" },
    };

    /// <summary>The search. Never throws for bad input; the Windows index is bounded at 2 s, the whole call at about 1.2 s
    /// on a warm cache and 4–5 s on a cold one.</summary>
    public static FindResult Find(string query, DateTime? after, DateTime? before, string kind, Engines engines = Engines.Both, int max = 5,
                                  IReadOnlyList<string>? folders = null)
    {
        var watch = Stopwatch.StartNew();
        var terms = ParseTerms(query);
        var result = new FindResult { Query = query, TermCount = terms.Count, Folders = folders,
                                      Terms = string.Join(" ", terms.Select(t => t.Prefix != null ? t.Prefix + "*" : "=" + t.Stem)) };
        var extensions = Kinds.TryGetValue(kind.Trim(), out var k) ? k : DocumentScope.Extensions;
        var from = after?.Date;
        var to = before?.Date.AddDays(1).AddTicks(-1);
        bool InFilter(string path, DateTime modified) =>
            extensions.Contains(Path.GetExtension(path).ToLowerInvariant()) && (from == null || modified >= from) && (to == null || modified <= to) &&
            (folders == null || folders.Any(f => DocumentScope.IsUnder(path, f)));

        bool useCache = engines.HasFlag(Engines.Cache), useIndex = engines.HasFlag(Engines.Index);
        if (useCache) { EnsureLoaded(); StartBackground(); }
        // Cold: no catalog yet, or the background reader still has many files to go. A few files the watcher saw
        // change are read within the warm budget.
        result.Cold = useCache && (!(_catalogComplete || _loadedFromDisk) || Stats().Pending > 20);
        var budget = result.Cold ? ColdBudget : WarmBudget;

        // Engine 2 in parallel: the Windows Search index.
        Task<WindowsSearch.Result>? index = null;
        if (useIndex && terms.Count > 0)
        {
            bool skipIndex = false;
            var indexBudget = TimeSpan.FromSeconds(2);
            if (useCache && !result.Cold)
            {
                var (_, pendingNow, catalogDone) = Stats();
                if (catalogDone && pendingNow == 0 && Dirty.IsEmpty && !_rescanSoon)
                {
                    skipIndex = true;
                    result.IndexStatus = "skipped (warm cache complete)";
                }
                else
                {
                    // Warm with a few dirty/pending files: cap the index so it does not stall the query.
                    indexBudget = TimeSpan.FromMilliseconds(400);
                }
            }
            if (!skipIndex)
            {
                var indexTerms = terms.Select(t => new WindowsSearch.Term(t.Index, IndexPrefixes(t))).ToList();
                var scopes = folders?.ToList() ?? DocumentScope.Roots.Select(r => r.Path).ToList();
                index = Task.Run(() => WindowsSearch.Query(indexTerms, scopes, extensions, from, to, indexBudget));
            }
        }

        // Engine 1: bring the cache up to date as far as the budget allows.
        if (useCache)
        {
            // Cold: the index's hits are the best guesses, so read them first, as soon as the index answers and while
            // the walk of the folders goes on (most terms, then Word and text before PDF, then small files: letters and
            // contracts before books).
            var first = new List<Entry>();
            if (result.Cold && index != null)
            {
                var early = index.GetAwaiter().GetResult().Hits();
                foreach (var (path, hitTerms) in early.OrderByDescending(h => h.Value.Count))
                {
                    if (!DocumentScope.IsSupportedName(Path.GetFileName(path))) continue;
                    var e = Entries.TryGetValue(path, out var known) ? known : DocumentScope.Check(path).File != null ? NewEntry(path) : null;
                    if (e != null && e.Status == Status.Pending && InFilter(e.Path, e.Modified)) first.Add(e);
                    if (first.Count == 60) break;
                }
                first = first.OrderByDescending(e => early[e.Path].Count)
                             .ThenBy(e => e.Path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? 1 : 0) // PDFs are slow to read
                             .ThenBy(e => e.Size).ToList();
                result.Extracted += ExtractUntil(first, watch, TimeSpan.FromMilliseconds(2500));
            }
            if (!(_catalogComplete || _loadedFromDisk)) CatalogDone.Wait(TimeSpan.FromMilliseconds(Math.Max(0, 2500 - watch.ElapsedMilliseconds)));
            if (!Dirty.IsEmpty) ProcessDirty(TimeSpan.FromMilliseconds(300));
            // Then files whose names match, then the newest.
            var pending = first.Where(e => !Entries.TryGetValue(e.Path, out var now) || now.Status == Status.Pending)
                .Concat(Entries.Values.Where(e => e.Status == Status.Pending && InFilter(e.Path, e.Modified))
                    .OrderByDescending(e => terms.Any(t => NameKeys(e.Path).Any(n => t.Matches(n.Key, n.Stem))) ? 1 : 0)
                    .ThenByDescending(e => e.Ticks))
                .DistinctBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            result.Extracted += ExtractUntil(pending, watch, budget - TimeSpan.FromMilliseconds(250));
            result.CacheMs = watch.ElapsedMilliseconds;
        }

        // Score the cache's documents while the index query may still be running.
        long tScoreStart = watch.ElapsedMilliseconds;
        var scored = new Dictionary<string, Scored>(StringComparer.OrdinalIgnoreCase);
        int[] masks = useCache ? TermMasks(terms) : Array.Empty<int>();
        long tMasks = watch.ElapsedMilliseconds;
        if (useCache)
            foreach (var e in Entries.Values)
                if (InFilter(e.Path, e.Modified) && Score(e, terms, masks, null, true) is { } sc) scored[e.Path] = sc;
        long tScored = watch.ElapsedMilliseconds;

        // Wait for the index (bounded by its own budget); read its hits that the cache does not have yet.
        if (index != null)
        {
            var r = index.GetAwaiter().GetResult();
            result.IndexMs = r.Milliseconds;
            result.IndexStatus = r.Status;
            var indexHits = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, hitTerms) in r.Hits())
            {
                if (!DocumentScope.IsSupportedName(Path.GetFileName(path))) continue;
                if (useCache && Entries.TryGetValue(path, out var known) && known.Status != Status.Pending) { indexHits[path] = hitTerms; continue; }
                if (DocumentScope.Check(path).File == null) continue; // outside the scope (AppData, hidden, …)
                indexHits[path] = hitTerms;
            }
            result.IndexHits = indexHits.Count;
            if (useCache)
            {
                var unread = indexHits.Where(h => !Entries.TryGetValue(h.Key, out var e) || e.Status == Status.Pending)
                    .OrderByDescending(h => h.Value.Count).Take(result.Cold ? 24 : 8)
                    .Select(h => Entries.TryGetValue(h.Key, out var e) ? e : NewEntry(h.Key)).Where(e => e != null).Cast<Entry>().ToList();
                result.Extracted += ExtractUntil(unread, watch, budget);
                if (unread.Count > 0) masks = TermMasks(terms); // new words
            }
            foreach (var (path, hitTerms) in indexHits)
            {
                if (scored.TryGetValue(path, out var known) && known.InCache) { known.IndexTerms = hitTerms; continue; }
                // Not read by the cache (yet, or it could not be read): the index's word matches count.
                var e = useCache && Entries.TryGetValue(path, out var entry) ? entry : NewEntry(path);
                if (e != null && InFilter(e.Path, e.Modified) && Score(e, terms, masks, hitTerms, useCache) is { } sc) scored[path] = sc;
            }
        }
        result.Documents = useCache ? Entries.Count : result.IndexHits;
        result.Pending = useCache ? Stats().Pending : 0;

        // Rare terms weigh more (a secondary signal: never more than a whole matched term).
        var weights = new double[terms.Count];
        double n = Math.Max(1, result.Documents);
        for (int t = 0; t < terms.Count; t++)
        {
            int df = scored.Values.Count(x => (x.Matched & (1 << t)) != 0);
            weights[t] = Math.Clamp(2 * Math.Log((n + 1) / (df + 1)) / Math.Log(n + 1), 0.5, 1.5);
        }
        foreach (var x in scored.Values)
            for (int t = 0; t < terms.Count; t++)
                if ((x.Matched & (1 << t)) != 0) x.Score += 4 * weights[t];

        int all = terms.Count is > 0 and < 31 ? (1 << terms.Count) - 1 : 0;
        result.AnyTerm = scored.Count;
        result.AllTerms = all == 0 ? 0 : scored.Values.Count(x => (x.Matched & all) == all);
        long tWeighted = watch.ElapsedMilliseconds;
        // Details (repeated and close-together terms, the snippet) for the best ones, then the final order.
        var top = scored.Values.OrderByDescending(s => s.Score).ThenByDescending(s => s.Entry.Ticks).Take(Math.Max(25, max + 5)).ToList();
        // Bounded: a slow disk or a huge text must not hold the answer (Claude gives up on a tool after 90 s, in silence).
        using (var detailCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Max(800, 8000 - watch.ElapsedMilliseconds))))
        {
            try
            {
                Parallel.ForEach(top, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 6), CancellationToken = detailCts.Token },
                                 s => Detail(s, terms, useCache));
            }
            catch (OperationCanceledException) { Logger.Info($"find_documents: details cut off after {watch.ElapsedMilliseconds} ms"); }
        }
        foreach (var s in top.OrderByDescending(s => s.Score).ThenByDescending(s => s.Entry.Ticks))
        {
            if (result.Hits.Count == max) break;
            // Refreshed on query: a result that changed or disappeared since it was read.
            var file = new FileInfo(s.Entry.Path);
            if (!file.Exists) { if (useCache) Remove(s.Entry.Path); continue; }
            var engine = useCache && s.InCache ? (s.IndexTerms != null ? "cache+index" : "cache") : "index";
            result.Hits.Add(new Hit(file.FullName, file.Name, DocumentScope.Place(file.FullName), file.LastWriteTime, s.Snippet, Math.Round(s.Score, 2), engine));
        }

        result.Phases = $"cache phase {tScoreStart}, term masks {tMasks - tScoreStart} (vocabulary {Vocab.Count}), " +
                        $"scoring {tScored - tMasks} ({scored.Count} matched), index wait+merge {tWeighted - tScored}, details+check {watch.ElapsedMilliseconds - tWeighted}";
        if (useCache && (result.Pending > 0 || !_catalogComplete && !_loadedFromDisk))
        {
            var (total, pending, complete) = Stats();
            result.Note = complete
                ? $"Сè уште ги читам документите на компјутерот (прочитани {total - pending} од {total}), па можеби има уште."
                : $"Сè уште ги прегледувам папките на компјутерот (досега {total} документи), па можеби има уште.";
        }
        result.TotalMs = watch.ElapsedMilliseconds;
        return result;
    }

    static Entry? NewEntry(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? new Entry(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks, Status.Pending, Array.Empty<int>()) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>Read files in parallel until the deadline (a slow file keeps going in the background; the query does not wait).</summary>
    static int ExtractUntil(List<Entry> items, Stopwatch watch, TimeSpan deadline)
    {
        if (items.Count == 0 || watch.Elapsed >= deadline) return 0;
        int next = -1, done = 0;
        var workers = Enumerable.Range(0, Math.Clamp(Environment.ProcessorCount / 2, 2, 6)).Select(_ => Task.Run(() =>
        {
            while (watch.Elapsed < deadline)
            {
                int i = Interlocked.Increment(ref next);
                if (i >= items.Count) return;
                if (Extract(items[i]) != null) Interlocked.Increment(ref done);
            }
        })).ToArray();
        var left = deadline - watch.Elapsed;
        if (left > TimeSpan.Zero) Task.WaitAll(workers, left);
        return Volatile.Read(ref done);
    }

    /// <summary>For each vocabulary word, a bit per term it matches.</summary>
    static int[] TermMasks(List<Term> terms)
    {
        lock (VocabLock)
        {
            var masks = new int[Vocab.Count];
            for (int i = 0; i < Vocab.Count; i++)
                for (int t = 0; t < terms.Count; t++)
                    if (terms[t].Matches(Vocab[i], VocabStems[i])) masks[i] |= 1 << t;
            return masks;
        }
    }

    static IEnumerable<(string Key, string Stem)> Keys(string text)
    {
        foreach (Match m in WordPattern.Matches(text))
        {
            var key = WordKey(m.Value);
            if (key.Length > 0) yield return (key, Stem(key));
        }
    }

    static readonly ConcurrentDictionary<string, (string Key, string Stem)[]> NameKeyCache = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, (string Key, string Stem)[]> PlaceKeyCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The words of the file name (cached).</summary>
    static (string Key, string Stem)[] NameKeys(string path)
    {
        if (NameKeyCache.TryGetValue(path, out var keys)) return keys;
        keys = Keys(Path.GetFileNameWithoutExtension(path).Replace('_', ' ')).ToArray();
        AddBounded(NameKeyCache, ref _nameKeyCount, 200_000, path, keys);
        return keys;
    }

    /// <summary>The words of the spoken place of the file's folder (cached per folder).</summary>
    static (string Key, string Stem)[] PlaceKeys(string path)
    {
        var dir = Path.GetDirectoryName(path) ?? "";
        if (PlaceKeyCache.TryGetValue(dir, out var keys)) return keys;
        keys = Keys(DocumentScope.Place(path)).ToArray();
        AddBounded(PlaceKeyCache, ref _placeKeyCount, 100_000, dir, keys);
        return keys;
    }

    static int _nameKeyCount, _placeKeyCount;

    /// <summary>Add to a cache that is emptied when it grows past limit (counted without ConcurrentDictionary.Count, which locks everything).</summary>
    static void AddBounded<T>(ConcurrentDictionary<string, T> cache, ref int count, int limit, string key, T value)
    {
        if (!cache.TryAdd(key, value) || Interlocked.Increment(ref count) <= limit) return;
        cache.Clear();
        Interlocked.Exchange(ref count, 0);
    }

    sealed class Scored
    {
        public required Entry Entry;
        public double Score;
        public bool[] InContent = Array.Empty<bool>();
        public bool InCache;
        public HashSet<int>? IndexTerms;
        public int Matched; // bit per term matched in the content, the name or the folder
        public string Snippet = "";
    }

    static Scored? Score(Entry e, List<Term> terms, int[] masks, HashSet<int>? indexTerms, bool useCache)
    {
        double age = (DateTime.Now - e.Modified).TotalDays;
        double recency = 1.5 * Math.Exp(-Math.Max(0, age) / 60);
        var s = new Scored { Entry = e, InCache = useCache && e.Status == Status.Text, IndexTerms = indexTerms };
        if (terms.Count == 0) { s.Score = recency; return s; }

        var nameKeys = NameKeys(e.Path);
        var placeKeys = PlaceKeys(e.Path);

        int content = 0;
        if (useCache)
            foreach (var id in e.Words)
                if (id < masks.Length) content |= masks[id];
        s.InContent = new bool[terms.Count];
        for (int t = 0; t < terms.Count; t++) s.InContent[t] = (content & (1 << t)) != 0;

        int matched = 0, inName = 0, placeOnly = 0;
        for (int t = 0; t < terms.Count; t++)
        {
            bool name = nameKeys.Any(n => terms[t].Matches(n.Key, n.Stem));
            bool inContent = s.InContent[t] || indexTerms?.Contains(t) == true;
            bool place = !name && !inContent && placeKeys.Any(n => terms[t].Matches(n.Key, n.Stem));
            if (name || inContent || place) matched++;
            if (name) inName++;
            if (place) placeOnly++;
        }
        if (matched == 0) return null;
        for (int t = 0; t < terms.Count; t++)
            if (s.InContent[t] || indexTerms?.Contains(t) == true || nameKeys.Any(k => terms[t].Matches(k.Key, k.Stem)) ||
                placeKeys.Any(k => terms[t].Matches(k.Key, k.Stem)))
                s.Matched |= 1 << t;
        s.Score = 10 * matched + 3 * inName + 1 * placeOnly + (terms.Count > 1 && matched == terms.Count ? 3 : 0) + recency;
        return s;
    }

    /// <summary>Bonus for repeated and close-together terms in the text, and the snippet around the best spot.</summary>
    static void Detail(Scored s, List<Term> terms, bool useCache)
    {
        string text = "";
        if (useCache && s.InCache)
        {
            try { text = File.ReadAllText(TextFile(s.Entry.Path)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (text.Length == 0)
        {
            s.Snippet = s.Entry.Status switch
            {
                Status.Scanned => "(скениран PDF, без текст)",
                Status.CloudOnly => "(само во OneDrive, не е преземен)",
                Status.TooBig => "(многу голем документ)",
                _ => "",
            };
            return;
        }
        if (terms.Count == 0) { s.Snippet = Excerpt(text, 0, 0); return; }

        // Every token that matches a term: (term, char start, char end, token number). Memoised per spelling, looked up
        // by span (no string per token): a 200,000-character PDF is about 30,000 words.
        var hits = new List<(int Term, int Start, int End, int Token)>();
        var tf = new int[terms.Count];
        var memo = new Dictionary<string, int>(StringComparer.Ordinal);
        var lookup = memo.GetAlternateLookup<ReadOnlySpan<char>>();
        var firstLetters = new HashSet<char>(terms.Select(t => t.Key[0]));
        int token = 0;
        foreach (var m in WordPattern.EnumerateMatches(text))
        {
            token++;
            if (m.Length < 2 || m.Length > 40) continue;
            var span = text.AsSpan(m.Index, m.Length);
            if (!lookup.TryGetValue(span, out var mask))
            {
                var word = span.ToString();
                mask = 0;
                // Most words cannot match: their key starts with another letter (checked without the full key).
                if (firstLetters.Contains(FirstKeyLetter(span)))
                {
                    var key = WordKey(word);
                    var stem = Stem(key);
                    for (int t = 0; t < terms.Count; t++) if (terms[t].Matches(key, stem)) mask |= 1 << t;
                }
                memo[word] = mask;
            }
            if (mask == 0) continue;
            for (int t = 0; t < terms.Count; t++)
                if ((mask & (1 << t)) != 0) { hits.Add((t, m.Index, m.Index + m.Length, token)); tf[t]++; }
        }
        // Repeated terms, relative to the length (BM25-like: a short contract naming Марко four times beats a long book).
        for (int t = 0; t < terms.Count; t++)
            if (tf[t] > 0) s.Score += 0.8 * tf[t] * 2.2 / (tf[t] + 1.2 * (0.25 + 0.75 * token / 3000.0));
        if (hits.Count == 0) { s.Snippet = Excerpt(text, 0, 0); return; }

        // Smallest window (in words) that holds every term found in the text.
        int distinct = tf.Count(x => x > 0);
        int bestStart = 0, bestEnd = 0, bestSpan = int.MaxValue;
        var count = new int[terms.Count];
        int have = 0, left = 0;
        for (int right = 0; right < hits.Count; right++)
        {
            if (count[hits[right].Term]++ == 0) have++;
            while (have == distinct)
            {
                int span = hits[right].Token - hits[left].Token;
                if (span < bestSpan) { bestSpan = span; bestStart = left; bestEnd = right; }
                if (--count[hits[left].Term] == 0) have--;
                left++;
            }
        }
        if (distinct >= 2) s.Score += bestSpan <= 12 ? 4 : bestSpan <= 40 ? 2.5 : bestSpan <= 120 ? 1 : 0;
        s.Snippet = Excerpt(text, hits[bestStart].Start, hits[bestEnd].End);
    }

    /// <summary>About 150 characters around [start, end), cut at word boundaries, on one line.</summary>
    static string Excerpt(string text, int start, int end)
    {
        const int Length = 150;
        int middle = (start + end) / 2;
        int from = Math.Max(0, Math.Min(middle - Length / 2, text.Length - Length));
        int to = Math.Min(text.Length, from + Length);
        while (from > 0 && from < text.Length && !char.IsWhiteSpace(text[from - 1]) && middle - from < Length) from--;
        while (to < text.Length && !char.IsWhiteSpace(text[to]) && to - from < Length + 25) to++;
        var excerpt = Regex.Replace(text[from..to], @"\s+", " ").Trim();
        return (from > 0 ? "…" : "") + excerpt + (to < text.Length ? "…" : "");
    }

    /// <summary>
    /// Word forms of a term for Windows Search CONTAINS, in the spelling he used and in the other script (Cyrillic ↔
    /// Latin): a stem of 5+ letters as a prefix («догов*»); a shorter stem as its inflected forms («стан», «станот»,
    /// «станови», …), because «стан*» would also match стандард and «марк*» маркетинг.
    /// </summary>
    static IReadOnlyList<string> IndexPrefixes(Term term)
    {
        var raw = term.Raw;
        bool cyrillic = raw.Any(c => c is >= 'Ѐ' and <= 'ӿ');
        var forms = new List<string>();
        void Add(string word, bool isCyrillic)
        {
            var stem = isCyrillic ? StemCyrillic(word) : StemLatin(word);
            if (stem.Length < 2) return;
            if (stem.Length >= 5 || word.Any(char.IsDigit))
            {
                var prefix = (stem.Length >= 5 ? stem[..Math.Max(5, stem.Length - 2)] : stem) + "*";
                if (!forms.Contains(prefix)) forms.Add(prefix);
                return;
            }
            foreach (var ending in isCyrillic ? CyrillicEndings : LatinEndings)
                if (!forms.Contains(stem + ending)) forms.Add(stem + ending);
            if (!forms.Contains(word)) forms.Add(word);
        }
        Add(raw, cyrillic);
        if (!raw.Any(char.IsDigit)) Add(cyrillic ? ToLatin(raw) : ToCyrillic(raw), !cyrillic);
        return forms;
    }

    static readonly string[] CyrillicEndings = { "", "а", "о", "е", "и", "у", "от", "та", "то", "те", "ата", "ото", "ите", "ов", "ови", "овите", "иот", "ијата" };
    static readonly string[] LatinEndings = { "", "a", "o", "e", "i", "u", "ot", "ta", "to", "te", "ata", "oto", "ite", "ov", "ovi", "ovite", "iot", "ijata" };

    static readonly string[] CyrillicSuffixes = { "овите", "евите", "овиот", "евиот", "ијата", "иот", "ите", "ата", "ови", "еви", "от", "ов", "ев", "та", "то", "те", "и", "а", "е", "о", "у" };
    static readonly string[] LatinSuffixes = { "ovite", "evite", "oviot", "eviot", "ijata", "iot", "ite", "ata", "ovi", "evi", "ot", "ov", "ev", "ta", "to", "te", "i", "a", "e", "o", "u" };

    static string StemCyrillic(string word) => StripEndings(word, CyrillicSuffixes);
    static string StemLatin(string word) => StripEndings(word, LatinSuffixes);

    static string StripEndings(string word, string[] suffixes)
    {
        for (int round = 0; round < 2; round++)
        {
            var before = word;
            foreach (var suffix in suffixes)
            {
                if (word.Length - suffix.Length < 3 || !word.EndsWith(suffix, StringComparison.Ordinal)) continue;
                if (suffix.Length == 2 && suffix[0] is 't' or 'т' && !IsVowel(word[^3])) continue; // -та/-то/-те need a vowel before
                word = word[..^suffix.Length];
                break;
            }
            if (word == before) break;
        }
        return word;
    }

    static bool IsVowel(char c) => "aeiouаеиоу".Contains(c);

    static readonly (string Cyr, string Lat)[] Letters =
    {
        ("џ", "dž"), ("ѓ", "gj"), ("ќ", "kj"), ("љ", "lj"), ("њ", "nj"), ("ж", "zh"), ("ч", "ch"), ("ш", "sh"), ("ѕ", "dz"),
        ("а", "a"), ("б", "b"), ("в", "v"), ("г", "g"), ("д", "d"), ("е", "e"), ("з", "z"), ("и", "i"), ("ј", "j"), ("к", "k"),
        ("л", "l"), ("м", "m"), ("н", "n"), ("о", "o"), ("п", "p"), ("р", "r"), ("с", "s"), ("т", "t"), ("у", "u"), ("ф", "f"),
        ("х", "h"), ("ц", "c"),
    };

    static string ToLatin(string word)
    {
        var sb = new StringBuilder();
        foreach (var c in word)
        {
            var m = Letters.FirstOrDefault(l => l.Cyr[0] == c);
            sb.Append(m.Lat ?? c.ToString());
        }
        return sb.ToString();
    }

    static string ToCyrillic(string word)
    {
        var s = word.Replace("dzh", "џ").Replace("dž", "џ").Replace("ž", "ж").Replace("č", "ч").Replace("š", "ш").Replace("ć", "ќ").Replace("đ", "ѓ");
        foreach (var (cyr, lat) in Letters.Where(l => l.Lat.Length == 2)) s = s.Replace(lat, cyr);
        foreach (var (cyr, lat) in Letters.Where(l => l.Lat.Length == 1)) s = s.Replace(lat, cyr);
        return s.Replace('y', 'ј').Replace('w', 'в').Replace('x', 'к').Replace('q', 'к');
    }

    // ================================================================ the tool's text

    /// <summary>find_documents' answer for Claude (Macedonian, his words, the full paths for read_document).</summary>
    public static string Format(FindResult r, DateTime? after, DateTime? before)
    {
        var range = after != null || before != null
            ? " (изменети" + (after is { } a ? " од " + a.ToString("d MMMM yyyy", Macedonian) : "") +
              (before is { } b ? " до " + b.ToString("d MMMM yyyy", Macedonian) : "") + ")"
            : "";
        if (r.Folders is { Count: > 0 } fs) range += " во " + string.Join(", ", fs.Select(f => DocumentScope.Place(Path.Combine(f, "x"))));
        var sb = new StringBuilder();
        if (r.Hits.Count == 0)
        {
            sb.Append(r.TermCount == 0 && after == null && before == null
                ? "Кажи што да барам: зборови од содржината или од името на документот."
                : $"Не најдов документ за „{r.Query}“{range}. Пребарав {r.Documents} документи во неговите папки.");
            if (r.Note != null) sb.Append(' ').Append(r.Note);
            if (r.TermCount > 0) sb.Append(" Прашај го за други зборови од документот или за името.");
            return sb.ToString();
        }
        sb.Append($"Најдени документи за „{r.Query}“{range}, најдобриот прв");
        if (r.TermCount > 1) sb.Append($" ({r.AllTerms} документи ги содржат сите зборови, {r.AnyTerm} барем еден; прикажани {r.Hits.Count})");
        sb.Append(":\n");
        int i = 0;
        foreach (var h in r.Hits)
        {
            i++;
            sb.Append($"{i}. „{h.Name}“, во {h.Place}, изменет {When(h.Modified)}.\n");
            if (h.Snippet.Length > 0) sb.Append($"   Извадок: {h.Snippet}\n");
            sb.Append($"   Патека: {h.Path}\n");
        }
        if (r.Note != null) sb.Append(r.Note).Append('\n');
        sb.Append(r.Hits.Count > 5
            ? "[Кажи му колку има, па прочитај му ги имињата кратко (без патеки, без извадоци) и прашај кој да го отвори или прочита.]"
            : "[Кажи му го најдобриот во една реченица (име, каде е, датум) и понуди да го прочиташ: read_document со патеката. " +
              "Ако и вториот одговара подеднакво, спомни го и него.]");
        return sb.ToString();
    }

    static string When(DateTime modified)
    {
        var days = (DateTime.Today - modified.Date).Days;
        var date = modified.ToString("d MMMM yyyy", Macedonian);
        return days switch { 0 => "денес", 1 => "вчера", > 1 and < 7 => $"пред {days} дена ({date})", _ => "на " + date };
    }
}
