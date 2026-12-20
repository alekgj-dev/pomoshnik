using System.Diagnostics;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace Pomoshnik;

/// <summary>
/// create_document: writes a new Word (.docx) or text (.txt / .md) document in his folders without any window, so a
/// request like «направи ми документ на Desktop со сите европски главни градови» runs in the background while he keeps
/// working. Claude writes the content; this only stores it.
///
///   - Where: a folder he named (Desktop by default), resolved like find_documents' folder (DocumentScope), so only his
///     own folders, never AppData, system or program folders.
///   - Never overwrites: «Главни градови.docx» exists → «Главни градови (2).docx». append_to adds to one of his
///     existing .docx / .txt / .md documents (at the end, nothing is removed).
///   - Word structure NVDA can navigate: «# » lines are Heading 1, «## » Heading 2, «- » / «* » bullets, a «| a | b |»
///     block a real table; the first «# » heading is also the document title.
///   - open=true opens it in Word (or the default program) in front, when he asks to see it.
/// </summary>
static class DocumentWriter
{
    const int MaxChars = 200_000;

    public static string Create(string name, string folder, string format, string content, bool open)
    {
        content = (content ?? "").Replace("\r\n", "\n").Trim();
        if (content.Length == 0) return "Нема содржина за документот. Напиши ја содржината во content.";
        if (content.Length > MaxChars) return $"Содржината е предолга (над {MaxChars} знаци). Подели ја на повеќе документи.";

        var dir = PickFolder(folder, out var problem);
        if (dir == null) return problem!;
        var ext = format.Trim().ToLowerInvariant() switch
        {
            "txt" or "text" or "текст" => ".txt",
            "md" or "markdown" => ".md",
            _ => ".docx",
        };
        var baseName = CleanName(name.Length > 0 ? name : FirstHeading(content) ?? "Нов документ");
        if (baseName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) baseName = baseName[..^ext.Length];
        var path = Path.Combine(dir, baseName + ext);
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(dir, $"{baseName} ({i}){ext}");

        try
        {
            if (ext == ".docx") WriteDocx(path, content);
            else File.WriteAllText(path, content + "\n", new System.Text.UTF8Encoding(true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Error($"create_document {path} failed", ex);
            return $"Не можев да го зачувам документот: {ex.Message}";
        }
        Logger.Info($"create_document: {path} ({content.Length} chars)");
        if (open) Open(path);
        return $"Документот е зачуван: „{Path.GetFileName(path)}“, во {DocumentScope.Place(path)}{(open ? ", и го отворив" : "")}. Патека: {path}";
    }

    public static string Append(string pathOrName, string content, bool open)
    {
        content = (content ?? "").Replace("\r\n", "\n").Trim();
        if (content.Length == 0) return "Нема содржина за додавање.";
        var (file, problem) = DocumentScope.Check(pathOrName);
        if (file == null) return problem ?? "Не го најдов документот.";
        var ext = file.Extension.ToLowerInvariant();
        try
        {
            if (ext == ".docx")
            {
                // Retried: a file just written is often held a moment by Windows Search or the antivirus.
                WordprocessingDocument OpenForEdit()
                {
                    for (int attempt = 1; ; attempt++)
                    {
                        try { return WordprocessingDocument.Open(file.FullName, true); }
                        catch (IOException) when (attempt < 4) { Thread.Sleep(400); }
                    }
                }
                using var doc = OpenForEdit();
                var body = doc.MainDocumentPart?.Document?.Body ?? throw new IOException("Документот нема содржина.");
                EnsureStyles(doc.MainDocumentPart!);
                var sectPr = body.Elements<SectionProperties>().LastOrDefault();
                foreach (var block in Blocks(content))
                {
                    if (sectPr != null) body.InsertBefore(block, sectPr);
                    else body.Append(block);
                }
                doc.MainDocumentPart!.Document.Save();
            }
            else if (ext is ".txt" or ".md")
                File.AppendAllText(file.FullName, "\n" + content + "\n");
            else
                return "Можам да додавам само во Word (.docx) и текстуални (.txt, .md) документи.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OpenXmlPackageException)
        {
            Logger.Error($"append to {file.FullName} failed", ex);
            return ex is IOException && ex.Message.Contains("used by another process", StringComparison.OrdinalIgnoreCase)
                ? "Документот е отворен во друга програма (на пример Word), па не можам да додадам. Нека го затвори, па пробај пак."
                : $"Не можев да додадам во документот: {ex.Message}";
        }
        Logger.Info($"append_to_document: {file.FullName} (+{content.Length} chars)");
        if (open) Open(file.FullName);
        return $"Додадов во „{file.Name}“, во {DocumentScope.Place(file.FullName)}.";
    }

    static string? PickFolder(string folder, out string? problem)
    {
        problem = null;
        if (folder.Trim().Length == 0 || DocumentScope.MeansEverywhere(folder)) folder = "Desktop";
        var picked = DocumentScope.TryPickFolder(folder);
        var dir = picked?.Select(r => r.Path).FirstOrDefault(DocumentScope.FolderInScope);
        if (dir == null)
        {
            problem = $"Не најдов папка „{folder}“ во неговите папки. Прашај го каде да го зачувам (на пример Desktop или Документи).";
            return null;
        }
        return dir;
    }

    static string CleanName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => bad.Contains(c) ? ' ' : c).ToArray()).Trim().TrimEnd('.');
        clean = string.Join(' ', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length > 80) clean = clean[..80].Trim();
        return clean.Length > 0 ? clean : "Нов документ";
    }

    static string? FirstHeading(string content) =>
        content.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("# "))?[2..].Trim();

    static void Open(string path)
    {
        try
        {
            var before = WindowFocus.TopWindows();
            WindowFocus.AllowNextForeground();
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            WindowFocus.FrontNewWindowSoon(before, "create_document open");
        }
        catch (Exception ex) { Logger.Error($"Opening {path} failed", ex); }
    }

    // ---------------------------------------------------------------- Word

    static void WriteDocx(string path, string content)
    {
        using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        main.Document = new Document(new Body());
        EnsureStyles(main);
        var body = main.Document.Body!;
        foreach (var block in Blocks(content)) body.Append(block);
        body.Append(new SectionProperties(
            new PageSize { Width = 11906, Height = 16838 }, // A4
            new PageMargin { Top = 1134, Bottom = 1134, Left = 1134, Right = 1134 }));
        if (FirstHeading(content) is { } title)
        {
            doc.PackageProperties.Title = title;
        }
        main.Document.Save();
    }

    /// <summary>Paragraphs, headings, bullets and tables from the simple markdown Claude writes.</summary>
    static IEnumerable<OpenXmlElement> Blocks(string content)
    {
        var lines = content.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            var t = line.Trim();
            if (t.Length == 0) continue;
            if (t.StartsWith('|'))
            {
                var rows = new List<string[]>();
                for (; i < lines.Length && lines[i].Trim().StartsWith('|'); i++)
                {
                    var cells = lines[i].Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
                    if (cells.All(c => c.Length > 0 && c.All(ch => ch is '-' or ':' or ' '))) continue; // |---|---|
                    rows.Add(cells);
                }
                i--;
                if (rows.Count > 0) yield return Table(rows);
                continue;
            }
            if (t.StartsWith("### ")) yield return Para(t[4..], "Heading3");
            else if (t.StartsWith("## ")) yield return Para(t[3..], "Heading2");
            else if (t.StartsWith("# ")) yield return Para(t[2..], "Heading1");
            else if (t.StartsWith("- ") || t.StartsWith("* ") || t.StartsWith("• ")) yield return Para("• " + t[2..].Trim(), "ListParagraph");
            else yield return Para(t, null);
        }
    }

    static Paragraph Para(string text, string? style)
    {
        var p = new Paragraph();
        if (style != null) p.Append(new ParagraphProperties(new ParagraphStyleId { Val = style }));
        // **bold** spans
        var parts = text.Split("**");
        for (int k = 0; k < parts.Length; k++)
        {
            if (parts[k].Length == 0) continue;
            var run = new Run();
            if (k % 2 == 1) run.Append(new RunProperties(new Bold()));
            run.Append(new Text(parts[k]) { Space = SpaceProcessingModeValues.Preserve });
            p.Append(run);
        }
        return p;
    }

    static Table Table(List<string[]> rows)
    {
        var table = new Table(new TableProperties(
            new TableStyle { Val = "TableGrid" },
            new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct },
            new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = 4 }, new BottomBorder { Val = BorderValues.Single, Size = 4 },
                new LeftBorder { Val = BorderValues.Single, Size = 4 }, new RightBorder { Val = BorderValues.Single, Size = 4 },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4 }, new InsideVerticalBorder { Val = BorderValues.Single, Size = 4 })));
        int columns = rows.Max(r => r.Length);
        for (int r = 0; r < rows.Count; r++)
        {
            var row = new TableRow();
            // The first row is a header row: NVDA reads it as column titles.
            if (r == 0) row.Append(new TableRowProperties(new TableHeader()));
            for (int c = 0; c < columns; c++)
            {
                var text = c < rows[r].Length ? rows[r][c].Replace("**", "") : "";
                var run = new Run(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
                if (r == 0) run.PrependChild(new RunProperties(new Bold()));
                row.Append(new TableCell(new Paragraph(run)));
            }
            table.Append(row);
        }
        return table;
    }

    /// <summary>Real heading styles (Word's own ids), so NVDA's H key and Word's navigation pane find them.</summary>
    static void EnsureStyles(MainDocumentPart main)
    {
        var part = main.StyleDefinitionsPart ?? main.AddNewPart<StyleDefinitionsPart>();
        part.Styles ??= new Styles();
        var styles = part.Styles;
        bool Has(string id) => styles.Elements<Style>().Any(s => s.StyleId?.Value == id);
        if (!Has("Normal"))
            styles.Append(new Style(new StyleName { Val = "Normal" }, new PrimaryStyle(),
                new StyleRunProperties(new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri", ComplexScript = "Calibri" }, new FontSize { Val = "24" }))
            { Type = StyleValues.Paragraph, StyleId = "Normal", Default = true });
        void Heading(string id, string name, int level, string size)
        {
            if (Has(id)) return;
            styles.Append(new Style(
                new StyleName { Val = name }, new BasedOn { Val = "Normal" }, new NextParagraphStyle { Val = "Normal" }, new PrimaryStyle(),
                new StyleParagraphProperties(new KeepNext(), new SpacingBetweenLines { Before = "240", After = "120" }, new OutlineLevel { Val = level }),
                new StyleRunProperties(new Bold(), new FontSize { Val = size }))
            { Type = StyleValues.Paragraph, StyleId = id });
        }
        Heading("Heading1", "heading 1", 0, "36");
        Heading("Heading2", "heading 2", 1, "30");
        Heading("Heading3", "heading 3", 2, "26");
        if (!Has("ListParagraph"))
            styles.Append(new Style(new StyleName { Val = "List Paragraph" }, new BasedOn { Val = "Normal" },
                new StyleParagraphProperties(new Indentation { Left = "720" }))
            { Type = StyleValues.Paragraph, StyleId = "ListParagraph" });
        part.Styles.Save();
    }
}
