using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Pomoshnik;

/// <summary>
/// list_documents and read_document: his PDF, Word (.docx), OpenDocument (.odt), RTF and text (.txt, .md) files,
/// anywhere in DocumentScope (his profile and other data drives, without system, hidden and program folders; the same
/// scope as find_documents, see DocumentIndex). Text is returned in parts of about 2,500 characters so Claude can read
/// it to him a bit at a time. Nothing is ever written.
/// </summary>
static class Documents
{
    const int PartLength = 2500;
    const int MaxFilesScanned = 5000;
    const int MaxDepth = 4;
    const int MaxCacheEntries = 20;
    const int MaxPdfImageBytes = 4 * 1024 * 1024;
    static readonly CultureInfo Macedonian = CultureInfo.GetCultureInfo("mk-MK");

    /// <summary>Extracted text by path and modification time (re-reading a big PDF for every part would be slow), bounded LRU.</summary>
    static readonly Dictionary<string, (DateTime Modified, string Text, LinkedListNode<string> Node)> Cache = new(StringComparer.OrdinalIgnoreCase);
    static readonly LinkedList<string> CacheOrder = new();

    static Documents() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // Windows-1251 text files

    public static string List(string folder, string query)
    {
        var roots = DocumentScope.PickRoots(folder);
        if (roots.Count == 0) return "Нема таква папка.";
        var files = Candidates(roots)
            .Select(f => (File: f, Score: query.Trim().Length == 0 ? 0 : NameScore(query, f.Name)))
            .Where(f => query.Trim().Length == 0 || f.Score >= 0.6)
            .OrderByDescending(f => f.Score)
            .ThenByDescending(f => f.File.LastWriteTime)
            .Take(15)
            .Select(f => f.File)
            .ToList();
        var where = string.Join(", ", roots.Select(r => r.Name));
        if (files.Count == 0)
            return query.Trim().Length > 0
                ? $"Нема документ (PDF, Word или текст) со име слично на „{query}“ во {where}. За барање по содржина користи find_documents."
                : $"Нема документи (PDF, Word или текст) во {where}.";
        var lines = files.Select(f => $"- {f.Name} (во {DocumentScope.Place(f.FullName)}, {Age(f.LastWriteTime)}, {Size(f.Length)}) патека: {f.FullName}");
        return $"Документи, најнови прво ({files.Count}):\n{string.Join("\n", lines)}";
    }

    public static string Read(string pathOrName, int part) => ReadWithMedia(pathOrName, part).Text;

    public static (string Text, byte[]? ImageBytes, string? MimeType) ReadWithMedia(string pathOrName, int part)
    {
        var (file, problem) = Resolve(pathOrName);
        if (file == null) return (problem!, null, null);

        string text;
        try
        {
            text = ExtractCached(file);
        }
        catch (Exception ex)
        {
            Logger.Error($"read_document failed for {file.Extension}", ex);
            return ($"Не можам да го отворам документот „{file.Name}“. Можеби е заклучен со лозинка или оштетен.", null, null);
        }
        if (text == ScannedMarker)
        {
            if (TryExtractPdfPageImage(file.FullName, part) is { } img)
            {
                var nextHint = img.PageNum < img.TotalPages
                    ? $" и понуди да продолжиш со следната страница (part={img.PageNum + 1})"
                    : "";
                return ($"„{file.Name}“ е скениран PDF (страница {img.PageNum} од {img.TotalPages}). " +
                        "Еве ја сликата на страницата — прочитај му ги на македонски најважните информации од сликата " +
                        $"(наслов, износ, датум, клучна содржина) во 2–3 кратки реченици{nextHint}.",
                        img.Bytes, img.MimeType);
            }
            return ($"„{file.Name}“ е скениран PDF: страниците се слики, нема текст што можам да го прочитам. " +
                    "Кажи му го тоа; можеш да понудиш да ја опишеш првата страница ако ја отвори во прелистувачот.",
                    null, null);
        }
        if (text.Trim().Length == 0) return ($"Документот „{file.Name}“ е празен.", null, null);

        var parts = Split(text);
        part = Math.Clamp(part, 1, parts.Count);
        var footer = part < parts.Count
            ? $"[Дел {part} од {parts.Count}. За продолжение повикај read_document со part={part + 1}.]"
            : $"[Дел {part} од {parts.Count}. Ова е крајот на документот.]";
        return ($"„{file.Name}“ ({Age(file.LastWriteTime)})\n{parts[part - 1]}\n{footer}", null, null);
    }

    // ---------------------------------------------------------------- finding the file

    static (FileInfo? File, string? Problem) Resolve(string pathOrName)
    {
        pathOrName = pathOrName.Trim().Trim('"');
        if (pathOrName.Length == 0) return (null, "Кажи кој документ (име или патека).");

        if (pathOrName.Contains('\\') || pathOrName.Contains('/') || Path.IsPathRooted(pathOrName))
        {
            var (info, problem) = DocumentScope.Check(pathOrName);
            if (info == null) return (null, problem);
            if (DocumentScope.IsCloudOnly(info.Attributes))
                return (null, $"„{info.Name}“ е само во облакот (OneDrive) и не е преземен на компјутерот, па не можам да го прочитам сега.");
            return (info, null);
        }

        var matches = Candidates(DocumentScope.Roots)
            .Select(f => (File: f, Score: NameScore(pathOrName, f.Name)))
            .Where(m => m.Score >= 0.6)
            .OrderByDescending(m => m.Score).ThenByDescending(m => m.File.LastWriteTime)
            .Take(6)
            .ToList();
        if (matches.Count == 0)
            return (null, $"Не најдов документ со име слично на „{pathOrName}“. Пребарај по содржина со find_documents.");
        if (matches.Count > 1 && matches[0].Score - matches[1].Score < 0.1)
            return (null, "Повеќе документи одговараат. Прашај го кој (кажи ги имињата), па повикај read_document со патеката:\n" +
                          string.Join("\n", matches.Select(m => $"- {m.File.Name} (во {DocumentScope.Place(m.File.FullName)}, {Age(m.File.LastWriteTime)}) патека: {m.File.FullName}")));
        return (matches[0].File, null);
    }

    /// <summary>
    /// Supported files under the roots: from the document index's catalog when it has walked the whole scope (fast),
    /// otherwise a bounded walk (depth 4, 5,000 files) of those roots.
    /// </summary>
    static IEnumerable<FileInfo> Candidates(IReadOnlyList<DocumentScope.Root> roots)
    {
        if (DocumentIndex.CatalogPaths() is { } paths)
        {
            return paths.Where(p => roots.Any(r => DocumentScope.IsUnder(p, r.Path)))
                        .Select(p => new FileInfo(p)).Where(f => f.Exists);
        }
        return DocumentScope.Enumerate(roots, MaxDepth).Take(MaxFilesScanned);
    }

    /// <summary>File name similarity: the spoken words against the name without extension, dashes or underscores.</summary>
    static double NameScore(string query, string fileName)
    {
        var name = Regex.Replace(Path.GetFileNameWithoutExtension(fileName), @"[_\-.]+", " ");
        var q = NameMatcher.Key(query);
        var n = NameMatcher.Key(name);
        if (q.Length == 0) return 0;
        if (n.Contains(q)) return 1;
        return NameMatcher.Score(query, name);
    }

    // ---------------------------------------------------------------- text extraction

    public const string ScannedMarker = "\u0000scanned";

    static string ExtractCached(FileInfo file)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(file.FullName, out var cached) && cached.Modified == file.LastWriteTimeUtc)
            {
                CacheOrder.Remove(cached.Node);
                CacheOrder.AddLast(cached.Node);
                return cached.Text;
            }
        }
        var text = ExtractText(file);
        lock (Cache)
        {
            if (Cache.TryGetValue(file.FullName, out var existing))
            {
                CacheOrder.Remove(existing.Node);
                CacheOrder.AddLast(existing.Node);
                Cache[file.FullName] = (file.LastWriteTimeUtc, text, existing.Node);
            }
            else
            {
                var node = CacheOrder.AddLast(file.FullName);
                Cache[file.FullName] = (file.LastWriteTimeUtc, text, node);
                while (Cache.Count > MaxCacheEntries && CacheOrder.First is { } oldest)
                {
                    CacheOrder.RemoveFirst();
                    Cache.Remove(oldest.Value);
                }
            }
        }
        return text;
    }

    /// <summary>
    /// The plain text of a supported document (PDF, .docx, .odt, .rtf, .txt, .md), at most about maxChars characters
    /// (the document index stores only the beginning of very long files). ScannedMarker for a PDF without a text layer.
    /// Throws on a broken or password-protected file.
    /// </summary>
    /// fast: for the search index, PDF words in content order without layout analysis (several times faster; the
    /// reading order of columns may be worse, which does not matter for word matching).
    public static string ExtractText(FileInfo file, int maxChars = int.MaxValue, bool fast = false)
    {
        var text = file.Extension.ToLowerInvariant() switch
        {
            ".pdf" => ExtractPdf(file.FullName, maxChars, fast),
            ".docx" => ExtractDocx(file.FullName, maxChars),
            ".odt" => ExtractOdt(file.FullName, maxChars),
            ".rtf" => Tidy(RtfToText(ReadTextFile(file.FullName, raw: true, maxChars: maxChars), maxChars)),
            _ => ReadTextFile(file.FullName, maxChars: maxChars),
        };
        return text.Length > maxChars && text != ScannedMarker ? text[..maxChars] : text;
    }

    static string ExtractPdf(string path, int maxChars = int.MaxValue, bool fast = false)
    {
        using var pdf = PdfDocument.Open(path);
        var text = new StringBuilder();
        int pages = 0;
        foreach (var page in pdf.GetPages())
        {
            pages++;
            var pageText = fast
                ? string.Join(" ", page.GetWords().Select(w => w.Text))
                : UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor.ContentOrderTextExtractor.GetText(page);
            if (pageText.Trim().Length > 0) text.AppendLine(pageText.Trim()).AppendLine();
            if (text.Length >= maxChars) break;
        }
        // A scanned document has (almost) no text layer.
        return pages > 0 && text.ToString().Count(char.IsLetter) < 20 * pages / 4 + 10 ? ScannedMarker : Tidy(text.ToString());
    }

    static (byte[] Bytes, string MimeType, int PageNum, int TotalPages)? TryExtractPdfPageImage(string path, int pageNumber)
    {
        try
        {
            using var pdf = PdfDocument.Open(path);
            if (pdf.NumberOfPages <= 0) return null;
            int pageNum = Math.Clamp(pageNumber, 1, pdf.NumberOfPages);
            var page = pdf.GetPage(pageNum);
            foreach (var img in page.GetImages().OrderByDescending(i => (long)i.WidthInSamples * i.HeightInSamples))
            {
                try
                {
                    if (img.TryGetPng(out var png) && png is { Length: > 0 and <= MaxPdfImageBytes })
                        return (png, "image/png", pageNum, pdf.NumberOfPages);
                }
                catch (Exception) { }

                var raw = img.RawBytes;
                if (raw.Length >= 2 && raw.Length <= MaxPdfImageBytes && raw[0] == 0xFF && raw[1] == 0xD8)
                    return (raw.ToArray(), "image/jpeg", pageNum, pdf.NumberOfPages);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"Could not extract image from scanned PDF: {ex.Message}");
        }
        return null;
    }

    static string ExtractDocx(string path, int maxChars = int.MaxValue)
    {
        // A file that was just written (create_document) is often held a moment by Windows Search or the antivirus.
        for (int attempt = 1; ; attempt++)
        {
            try { return ExtractDocxOnce(path, maxChars); }
            catch (IOException ex) when (attempt < 4 && ex.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase))
            {
                Thread.Sleep(400);
            }
        }
    }

    static string ExtractDocxOnce(string path, int maxChars)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        var main = doc.MainDocumentPart;
        if (main == null) return "";
        var text = new StringBuilder();
        var seenHeaderFooter = new HashSet<string>(StringComparer.Ordinal);
        foreach (var header in main.HeaderParts)
        {
            AppendDocxParagraphs(header.Header, text, maxChars, seenHeaderFooter);
            if (text.Length >= maxChars) break;
        }
        if (text.Length < maxChars)
            AppendDocxParagraphs(main.Document?.Body, text, maxChars, dedupe: null);
        if (text.Length < maxChars)
        {
            foreach (var footer in main.FooterParts)
            {
                AppendDocxParagraphs(footer.Footer, text, maxChars, seenHeaderFooter);
                if (text.Length >= maxChars) break;
            }
        }
        return Tidy(text.ToString());
    }

    static void AppendDocxParagraphs(DocumentFormat.OpenXml.OpenXmlElement? root, StringBuilder text, int maxChars, HashSet<string>? dedupe)
    {
        if (root == null) return;
        foreach (var paragraph in root.Descendants<W.Paragraph>())
        {
            var line = string.Concat(paragraph.Descendants().Select(e => e switch
            {
                W.Text t => t.Text,
                W.TabChar => " ",
                W.Break => " ",
                _ => "",
            })).Trim();
            if (line.Length > 0 && (dedupe == null || dedupe.Add(line))) text.AppendLine(line);
            if (text.Length >= maxChars) break;
        }
    }

    /// <summary>OpenDocument text: content.xml in the zip; text:p and text:h are lines, text:s / tab / line-break spaces.</summary>
    static string ExtractOdt(string path, int maxChars = int.MaxValue)
    {
        using var zip = System.IO.Compression.ZipFile.OpenRead(path);
        var entry = zip.GetEntry("content.xml");
        if (entry == null) return "";
        using var stream = entry.Open();
        using var xml = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
        const string TextNs = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
        var text = new StringBuilder();
        bool inBody = false;
        while (xml.Read() && text.Length < maxChars)
        {
            if (xml.NodeType == System.Xml.XmlNodeType.Element && xml.LocalName == "body") inBody = true;
            if (!inBody) continue;
            switch (xml.NodeType)
            {
                case System.Xml.XmlNodeType.Text or System.Xml.XmlNodeType.SignificantWhitespace or System.Xml.XmlNodeType.Whitespace:
                    text.Append(xml.Value);
                    break;
                case System.Xml.XmlNodeType.Element when xml.NamespaceURI == TextNs && xml.LocalName is "s" or "tab" or "line-break":
                    text.Append(' ');
                    break;
                case System.Xml.XmlNodeType.EndElement when xml.NamespaceURI == TextNs && xml.LocalName is "p" or "h":
                    text.Append('\n');
                    break;
            }
        }
        return Tidy(text.ToString());
    }

    /// <summary>
    /// Plain text of an RTF file, no dependency: skips destination groups (font and colour tables, pictures, \*…),
    /// decodes \'hh in the document's code page (\ansicpgN, default 1252) and \uN with its fallback characters.
    /// </summary>
    static string RtfToText(string rtf, int maxChars = int.MaxValue)
    {
        var text = new StringBuilder();
        var skipStack = new Stack<(bool Skip, int Uc)>();
        bool skip = false;
        int uc = 1, pendingSkip = 0;
        Encoding codePage = Encoding.GetEncoding(1252);
        var bytes = new List<byte>();
        void FlushBytes() { if (bytes.Count > 0) { if (!skip) text.Append(codePage.GetString(bytes.ToArray())); bytes.Clear(); } }
        string[] destinations = { "fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "header", "footer", "headerl", "headerr",
                                  "footerl", "footerr", "listtable", "listoverridetable", "rsidtbl", "generator", "xmlnstbl", "themedata",
                                  "colorschememapping", "latentstyles", "datastore", "fldinst", "bkmkstart", "bkmkend" };
        int i = 0;
        while (i < rtf.Length && text.Length < maxChars)
        {
            char c = rtf[i];
            if (c == '{') { FlushBytes(); skipStack.Push((skip, uc)); i++; continue; }
            if (c == '}') { FlushBytes(); if (skipStack.Count > 0) (skip, uc) = skipStack.Pop(); i++; continue; }
            if (c == '\\')
            {
                if (i + 1 >= rtf.Length) break;
                char n = rtf[i + 1];
                if (n == '\'' && i + 3 < rtf.Length)
                {
                    if (pendingSkip > 0) { pendingSkip--; i += 4; continue; }
                    if (byte.TryParse(rtf.AsSpan(i + 2, 2), System.Globalization.NumberStyles.HexNumber, null, out var b)) bytes.Add(b);
                    i += 4; continue;
                }
                FlushBytes();
                if (n is '\\' or '{' or '}') { if (!skip) text.Append(n); i += 2; continue; }
                if (n == '*') { skip = true; i += 2; continue; }
                if (n is '~') { if (!skip) text.Append(' '); i += 2; continue; }
                if (n is '-' or '_') { i += 2; continue; }
                if (n is '\n' or '\r') { if (!skip) text.Append('\n'); i += 2; continue; }
                if (!char.IsAsciiLetter(n)) { i += 2; continue; }
                int start = i + 1, j = start;
                while (j < rtf.Length && char.IsAsciiLetter(rtf[j])) j++;
                var word = rtf[start..j];
                int numStart = j;
                if (j < rtf.Length && rtf[j] == '-') j++;
                while (j < rtf.Length && char.IsAsciiDigit(rtf[j])) j++;
                int? number = j > numStart && int.TryParse(rtf.AsSpan(numStart, j - numStart), out var num) ? num : null;
                if (j < rtf.Length && rtf[j] == ' ') j++;
                i = j;
                switch (word)
                {
                    case "par" or "line" or "sect" or "row": if (!skip) text.Append('\n'); break;
                    case "tab" or "cell": if (!skip) text.Append(' '); break;
                    case "uc": uc = number ?? 1; break;
                    case "u" when number is { } code:
                        if (!skip) text.Append((char)(code < 0 ? code + 65536 : code));
                        pendingSkip = uc;
                        break;
                    case "ansicpg" when number is { } cp:
                        try { codePage = Encoding.GetEncoding(cp); } catch (Exception) { }
                        break;
                    default:
                        if (destinations.Contains(word)) skip = true;
                        break;
                }
                continue;
            }
            if (c is '\r' or '\n') { i++; continue; }
            if (pendingSkip > 0) { pendingSkip--; i++; continue; }
            FlushBytes();
            if (!skip) text.Append(c);
            i++;
        }
        FlushBytes();
        return text.ToString();
    }

    static string ReadTextFile(string path, bool raw = false, int maxChars = int.MaxValue)
    {
        byte[] bytes;
        int length;
        bool truncated = false;
        if (maxChars < int.MaxValue)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long cap = (long)maxChars * 4 + 4096;
            long toRead = Math.Min(fs.Length, Math.Min(cap, Array.MaxLength));
            truncated = toRead < fs.Length;
            bytes = new byte[(int)toRead];
            length = 0;
            while (length < bytes.Length)
            {
                int n = fs.Read(bytes, length, bytes.Length - length);
                if (n == 0) break;
                length += n;
            }
        }
        else
        {
            bytes = File.ReadAllBytes(path);
            length = bytes.Length;
        }

        string text;
        if (length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            int end = truncated ? TrimIncompleteUtf8(bytes, 3, length) : length;
            text = Encoding.UTF8.GetString(bytes, 3, end - 3);
        }
        else if (length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            int byteCount = length - 2;
            if (truncated && (byteCount & 1) != 0) byteCount--;
            text = Encoding.Unicode.GetString(bytes, 2, byteCount);
        }
        else
        {
            int utf8End = truncated ? TrimIncompleteUtf8(bytes, 0, length) : length;
            try
            {
                text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, 0, utf8End);
            }
            catch (DecoderFallbackException)
            {
                text = Encoding.GetEncoding(1251).GetString(bytes, 0, length); // older Cyrillic text files
            }
        }
        return raw ? text : Tidy(text);
    }

    /// <summary>When a file was capped mid-stream, drop a trailing incomplete UTF-8 multi-byte sequence.</summary>
    static int TrimIncompleteUtf8(byte[] bytes, int start, int length)
    {
        if (length <= start) return length;
        int i = length - 1;
        int min = Math.Max(start, length - 4);
        while (i > min && (bytes[i] & 0xC0) == 0x80) i--;
        byte lead = bytes[i];
        int expected = (lead & 0x80) == 0 ? 1
            : (lead & 0xE0) == 0xC0 ? 2
            : (lead & 0xF0) == 0xE0 ? 3
            : (lead & 0xF8) == 0xF0 ? 4
            : 1;
        return length - i < expected ? i : length;
    }

    static string Tidy(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        text = Regex.Replace(text, @"[ \t ]+", " ");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }

    /// <summary>Parts of about PartLength characters, cut at a paragraph or sentence end.</summary>
    static List<string> Split(string text)
    {
        var parts = new List<string>();
        int start = 0;
        while (start < text.Length)
        {
            int end = Math.Min(text.Length, start + PartLength);
            if (end < text.Length)
            {
                int cut = text.LastIndexOf("\n", end, end - start, StringComparison.Ordinal);
                if (cut < start + PartLength / 2) cut = LastSentenceEnd(text, start, end);
                if (cut > start + PartLength / 2) end = cut + 1;
            }
            parts.Add(text[start..end].Trim());
            start = end;
        }
        return parts.Where(p => p.Length > 0).DefaultIfEmpty("").ToList();
    }

    static int LastSentenceEnd(string text, int start, int end)
    {
        for (int i = end - 1; i > start; i--)
            if (text[i] is '.' or '!' or '?' && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1])) return i;
        return -1;
    }

    public static string Age(DateTime modified)
    {
        var days = (DateTime.Today - modified.Date).Days;
        return days switch
        {
            0 => "денес",
            1 => "вчера",
            < 7 => $"пред {days} дена",
            _ => modified.ToString("d MMMM yyyy", Macedonian),
        };
    }

    static string Size(long bytes) => bytes < 1024 * 1024 ? $"{Math.Max(1, bytes / 1024)} KB" : $"{bytes / (1024.0 * 1024):0.#} MB";
}
