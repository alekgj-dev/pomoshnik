namespace Pomoshnik;

/// <summary>
/// Where the document tools (find_documents, list_documents, read_document) may look: one scope for all three.
///
///   - his whole user profile, recursively (Documents, Desktop, Downloads, OneDrive*, Pictures and the rest),
///   - known folders redirected outside the profile,
///   - every other fixed, non-system drive (D:\ …) from its root,
///
/// minus AppData, hidden and system folders, Windows, Program Files, ProgramData, $Recycle.Bin, node_modules, build
/// output and every folder whose name starts with "." or "$" (.git, .ssh, …). Junctions and symbolic links are never
/// followed (cloud placeholder folders such as OneDrive's are not links and are followed). A path is allowed only if
/// it lies under a root and no folder between the root and the file is excluded.
///
/// Test override (unchanged): with POMOSHNIK_DATA_DIR and a &lt;data&gt;\documents folder, that folder is the only root.
/// </summary>
static class DocumentScope
{
    public sealed record Root(string Path, string Name);

    public static readonly string[] Extensions = { ".pdf", ".docx", ".txt", ".md", ".rtf", ".odt" };

    /// <summary>Folder names never entered (case-insensitive), wherever they are.</summary>
    static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "AppData", "Application Data", "Local Settings", "Windows", "Program Files", "Program Files (x86)", "ProgramData",
        "System Volume Information", "Recovery", "PerfLogs", "Config.Msi", "MSOCache", "WindowsApps", "WpSystem",
        "SteamLibrary", "XboxGames", "OneDriveTemp",
        // Program and build output inside his folders (code projects, Python environments).
        "node_modules", "__pycache__", "site-packages", "bin", "obj", "packages",
    };

    static readonly object CacheLock = new();
    static (DateTime At, IReadOnlyList<Root> Roots, IReadOnlyList<(string Path, string Name)> Places)? _cache;

    /// <summary>The roots, the user profile first. Recomputed at most once a minute (drives come and go).</summary>
    public static IReadOnlyList<Root> Roots => Load().Roots;

    /// <summary>Folders with a spoken name (Документи, Преземања, …), longest path first.</summary>
    static IReadOnlyList<(string Path, string Name)> Places => Load().Places;

    public static bool IsTestOverride =>
        AppPaths.DataDirOverride is { } data && Directory.Exists(System.IO.Path.Combine(data, "documents"));

    static (DateTime At, IReadOnlyList<Root> Roots, IReadOnlyList<(string Path, string Name)> Places) Load()
    {
        lock (CacheLock)
        {
            if (_cache is { } c && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(1)) return c;
            var roots = new List<Root>();
            var places = new List<(string Path, string Name)>();
            if (IsTestOverride)
            {
                var docs = System.IO.Path.Combine(AppPaths.DataDirOverride!, "documents");
                roots.Add(new Root(docs, "Документи"));
                foreach (var (folder, name) in new[] { ("Downloads", "Преземања"), ("Documents", "Документи"), ("Desktop", "Работна површина") })
                    places.Add((System.IO.Path.Combine(docs, folder), name));
            }
            else
            {
                var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (profile.Length > 0 && Directory.Exists(profile)) roots.Add(new Root(profile, "Корисничка папка"));
                foreach (var (path, name) in KnownFolders())
                {
                    places.Add((path, name));
                    if (!roots.Any(r => IsUnder(path, r.Path) || SamePath(path, r.Path))) roots.Add(new Root(path, name));
                }
                if (profile.Length > 0)
                {
                    try
                    {
                        foreach (var dir in new DirectoryInfo(profile).EnumerateDirectories("OneDrive*"))
                            if (!places.Any(p => SamePath(p.Path, dir.FullName))) places.Add((dir.FullName, "OneDrive"));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                var systemDrive = System.IO.Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";
                try
                {
                    foreach (var drive in DriveInfo.GetDrives())
                    {
                        if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                        if (SamePath(drive.RootDirectory.FullName, systemDrive)) continue;
                        var letter = drive.Name.TrimEnd('\\', ':');
                        roots.Add(new Root(drive.RootDirectory.FullName, $"Диск {letter}"));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            var result = (DateTime.UtcNow, (IReadOnlyList<Root>)roots,
                          (IReadOnlyList<(string, string)>)places.OrderByDescending(p => p.Path.Length).ToList());
            _cache = result;
            return result;
        }
    }

    static IEnumerable<(string Path, string Name)> KnownFolders()
    {
        var list = new List<(string?, string)>
        {
            (AppPaths.KnownFolder(new Guid("374DE290-123F-4565-9164-39C4925E467B")), "Преземања"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Документи"),
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Работна површина"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Слики"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Музика"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Видеа"),
        };
        foreach (var (path, name) in list)
            if (path is { Length: > 0 } && Directory.Exists(path)) yield return (System.IO.Path.TrimEndingDirectorySeparator(path), name);
    }

    // ---------------------------------------------------------------- rules

    /// <summary>A folder name that is never entered.</summary>
    public static bool IsExcludedName(string name) =>
        name.StartsWith('.') || name.StartsWith('$') || ExcludedNames.Contains(name);

    /// <summary>Whether to enter this folder (below a root): not excluded by name, not hidden, not a link elsewhere.</summary>
    public static bool MayEnter(DirectoryInfo dir)
    {
        if (IsExcludedName(dir.Name)) return false;
        FileAttributes attributes;
        try { attributes = dir.Attributes; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        if ((int)attributes == -1) return false; // does not exist
        if (attributes.HasFlag(FileAttributes.Hidden)) return false;
        if (attributes.HasFlag(FileAttributes.System) && !Places.Any(p => SamePath(p.Path, dir.FullName))) return false;
        if (attributes.HasFlag(FileAttributes.ReparsePoint) && IsLink(dir)) return false;
        // The app's own data (the document cache) is never a document, wherever POMOSHNIK_DATA_DIR points.
        if (AppPaths.DataDirOverride is { } data && SamePath(dir.FullName, data) && !IsTestOverride) return false;
        return true;
    }

    /// <summary>A junction or symbolic link (could point anywhere). A cloud placeholder is a reparse point but no link.</summary>
    static bool IsLink(FileSystemInfo info)
    {
        try { return info.LinkTarget != null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    public static bool IsSupportedName(string fileName) =>
        Extensions.Contains(System.IO.Path.GetExtension(fileName).ToLowerInvariant()) && !fileName.StartsWith("~$");

    /// <summary>A supported document that is not hidden and not a link.</summary>
    public static bool IsSupportedFile(FileInfo file)
    {
        if (!IsSupportedName(file.Name)) return false;
        var attributes = file.Attributes;
        if (attributes.HasFlag(FileAttributes.Hidden) || attributes.HasFlag(FileAttributes.System)) return false;
        if (attributes.HasFlag(FileAttributes.ReparsePoint) && IsLink(file)) return false;
        return true;
    }

    /// <summary>A file only in the cloud (OneDrive "files on demand"): reading it would download it.</summary>
    public static bool IsCloudOnly(FileAttributes attributes) =>
        attributes.HasFlag(FileAttributes.Offline) || ((int)attributes & 0x400000) != 0; // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS

    /// <summary>
    /// The check read_document uses for a full path: under a root, every folder between them may be entered, and the
    /// file itself is a supported, visible, non-link document. Problem = a Macedonian sentence for Claude.
    /// </summary>
    public static (FileInfo? File, string? Problem) Check(string path)
    {
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch (Exception) { return (null, "Неважечка патека."); }
        var root = Roots.Where(r => IsUnder(full, r.Path)).OrderByDescending(r => r.Path.Length).FirstOrDefault();
        if (root == null) return (null, OutsideLine);
        var file = new FileInfo(full);
        if (!file.Exists) return (null, $"Не го најдов документот „{file.Name}“.");
        if (!IsSupportedName(file.Name)) return (null, "Можам да читам само PDF, Word (.docx), OpenDocument (.odt), RTF и текстуални (.txt, .md) документи.");
        for (var dir = file.Directory; dir != null && !SamePath(dir.FullName, root.Path); dir = dir.Parent)
            if (!MayEnter(dir)) return (null, OutsideLine);
        if (!IsSupportedFile(file)) return (null, "Овој документ е скриен или е врска кон друго место; не го читам.");
        return (file, null);
    }

    public const string OutsideLine =
        "Можам да читам само документи од неговите папки (Документи, Работна површина, Преземања и другите во корисничката папка), " +
        "без системските и скриените папки.";

    // ---------------------------------------------------------------- walking

    /// <summary>
    /// Supported files under the roots (breadth first, known folders first), without entering excluded folders or links.
    /// </summary>
    public static IEnumerable<FileInfo> Enumerate(IEnumerable<Root> roots, int maxDepth = int.MaxValue, CancellationToken cancel = default)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0, RecurseSubdirectories = false };
        var places = Places;
        foreach (var root in roots)
        {
            var queue = new Queue<(DirectoryInfo Dir, int Depth)>();
            var rootDir = new DirectoryInfo(root.Path);
            if (!rootDir.Exists) continue;
            queue.Enqueue((rootDir, 0));
            while (queue.Count > 0)
            {
                if (cancel.IsCancellationRequested) yield break;
                var (dir, depth) = queue.Dequeue();
                FileSystemInfo[] entries;
                try { entries = dir.EnumerateFileSystemInfos("*", options).ToArray(); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { continue; }
                var subdirs = new List<DirectoryInfo>();
                foreach (var entry in entries)
                {
                    if (entry is DirectoryInfo sub)
                    {
                        if (depth < maxDepth && MayEnter(sub)) subdirs.Add(sub);
                        continue;
                    }
                    if (entry is FileInfo file && IsSupportedName(file.Name) && IsSupportedFile(file)) yield return file;
                }
                // Known folders (Documents, Desktop, Downloads, …) before the rest of the profile.
                foreach (var sub in subdirs.OrderBy(s => places.Any(p => SamePath(p.Path, s.FullName)) ? 0 : 1))
                    queue.Enqueue((sub, depth + 1));
            }
        }
    }

    // ---------------------------------------------------------------- spoken places

    /// <summary>
    /// Where a file is, as he would say it: «Документи › Работа › 2025», «Работна површина», «Корисничка папка › Архива»,
    /// «Диск D › Слики».
    /// </summary>
    public static string Place(string filePath)
    {
        var dir = System.IO.Path.GetDirectoryName(filePath) ?? "";
        string baseName; string basePath;
        var place = Places.FirstOrDefault(p => SamePath(p.Path, dir) || IsUnder(dir, p.Path));
        if (place.Path != null) { baseName = place.Name; basePath = place.Path; }
        else
        {
            var root = Roots.Where(r => SamePath(r.Path, dir) || IsUnder(dir, r.Path)).OrderByDescending(r => r.Path.Length).FirstOrDefault();
            if (root == null) return dir;
            baseName = root.Name; basePath = root.Path;
        }
        var rest = dir.Length > basePath.Length ? dir[basePath.Length..].Trim('\\', '/') : "";
        var parts = new List<string> { baseName };
        parts.AddRange(rest.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries));
        return string.Join(" › ", parts);
    }

    /// <summary>
    /// list_documents' folder argument: a known folder by its Macedonian or English name, or any folder directly in
    /// the profile («Архива»); empty / unknown = every root.
    /// </summary>
    public static IReadOnlyList<Root> PickRoots(string folder)
    {
        var key = NameMatcher.Key(folder);
        if (key.Length == 0 || key is "site" or "all" or "se" or "sekade") return Roots;
        var aliases = new (string[] Keys, string Name)[]
        {
            (new[] { "prez", "down" }, "Преземања"), (new[] { "dokum", "docum" }, "Документи"),
            (new[] { "rabot", "povrs", "desk" }, "Работна површина"), (new[] { "slik", "pict", "foto" }, "Слики"),
            (new[] { "muzik", "music" }, "Музика"), (new[] { "vide" }, "Видеа"), (new[] { "onedr", "vandr" }, "OneDrive"),
        };
        foreach (var (keys, name) in aliases)
            if (keys.Any(key.Contains))
            {
                var hits = Places.Where(p => p.Name == name).Select(p => new Root(p.Path, p.Name)).ToList();
                if (hits.Count > 0) return hits;
            }
        foreach (var root in Roots)
        {
            try
            {
                var best = new DirectoryInfo(root.Path).EnumerateDirectories()
                    .Where(MayEnter)
                    .Select(d => (Dir: d, Score: NameMatcher.Score(folder, d.Name)))
                    .Where(x => x.Score >= 0.8).OrderByDescending(x => x.Score).FirstOrDefault();
                if (best.Dir != null) return new[] { new Root(best.Dir.FullName, best.Dir.Name) };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return Roots;
    }

    // ---------------------------------------------------------------- paths

    public static bool SamePath(string a, string b) =>
        System.IO.Path.TrimEndingDirectorySeparator(a).Equals(System.IO.Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>path is strictly inside folder.</summary>
    public static bool IsUnder(string path, string folder)
    {
        var f = System.IO.Path.TrimEndingDirectorySeparator(folder);
        if (!f.EndsWith('\\')) f += '\\'; // "C:\" stays "C:\"
        return path.Length > f.Length && path.StartsWith(f, StringComparison.OrdinalIgnoreCase);
    }
}
