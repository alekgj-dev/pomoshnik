using System.Runtime.InteropServices;

namespace Pomoshnik;

/// <summary>
/// delete_to_recycle_bin: his files and folders go to the Recycle Bin (never deleted permanently), so a wrong «да» can
/// be undone from the Recycle Bin. The PermissionGate reads the list back and asks first (CheckRecycle); this checks the
/// scope again (it is the last step) and refuses what the Recycle Bin would not keep: items on a drive without one
/// (USB, network) and more than 2 GB at once, which Windows would delete permanently without asking.
/// </summary>
static class RecycleBin
{
    const long MaxBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>One full path per line (also ; or |), quotes trimmed, duplicates dropped.</summary>
    public static List<string> ParsePaths(string text) =>
        text.Split(new[] { '\n', '\r', ';', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Trim('"', '«', '»', '„', '“'))
            .Where(p => p.Length > 0 && Path.IsPathFullyQualified(p))
            .Select(p => { try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)); } catch (Exception) { return ""; } })
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>What the app reads back before asking: the names (up to three) and where they are.</summary>
    public static string Describe(IReadOnlyList<string> paths)
    {
        static string Name(string p) => Directory.Exists(p) ? $"папката „{Path.GetFileName(p)}“" : $"„{Path.GetFileName(p)}“";
        var places = paths.Select(p => DocumentScope.Place(p)).Distinct().ToList();
        var where = places.Count == 1 ? $", од {places[0]}" : "";
        var names = paths.Count <= 3
            ? string.Join(", ", paths.Select(Name))
            : $"{string.Join(", ", paths.Take(3).Select(Name))} и уште {paths.Count - 3}";
        var count = paths.Count == 1 ? "" : $"{paths.Count} ставки: ";
        return $"Ќе ги фрлам во корпата {count}{names}{where}. Можат да се вратат од корпата.";
    }

    public static string Delete(string pathsText)
    {
        var paths = ParsePaths(pathsText);
        if (paths.Count == 0) return "Нема патеки. Дај цела патека, по една во ред.";
        long total = 0;
        foreach (var p in paths)
        {
            if (!DocumentScope.ExistingInScope(p) || DocumentScope.IsRootOrKnownFolder(p))
                return $"„{Path.GetFileName(p)}“ не го бришам: е надвор од неговите папки или е главна папка.";
            var root = Path.GetPathRoot(p);
            if (root == null || new DriveInfo(root).DriveType != DriveType.Fixed)
                return $"„{Path.GetFileName(p)}“ е на диск без корпа (USB или мрежа), па би се избришал трајно. Не го бришам; нека го избрише човек.";
            total += Size(p);
            if (total > MaxBytes)
                return "Ова е повеќе од 2 GB одеднаш; Windows би го избришал трајно наместо во корпата. Не го бришам; подели го на помали делови.";
        }

        int result = -1;
        bool aborted = false;
        // The shell file operation wants a single-threaded apartment.
        var thread = new Thread(() =>
        {
            var op = new SHFILEOPSTRUCT
            {
                wFunc = FO_DELETE,
                pFrom = string.Join("\0", paths) + "\0\0",
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT,
            };
            result = SHFileOperation(ref op);
            aborted = op.fAnyOperationsAborted;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(60));

        var left = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
        Logger.Info($"delete_to_recycle_bin: {paths.Count} items, result {result}, aborted {aborted}, left {left.Count}: {string.Join(" | ", paths)}");
        if (left.Count == 0)
            return paths.Count == 1
                ? $"„{Path.GetFileName(paths[0])}“ е во корпата. Може да се врати од корпата."
                : $"{paths.Count} ставки се во корпата. Можат да се вратат од корпата.";
        return $"Не успеав да фрлам во корпата: {string.Join(", ", left.Select(Path.GetFileName))}. " +
               "Можеби се отворени во друга програма; нека се затворат, па пробај пак.";
    }

    static long Size(string path)
    {
        if (File.Exists(path)) return new FileInfo(path).Length;
        try
        {
            return new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    const uint FO_DELETE = 3;
    const ushort FOF_SILENT = 0x0004, FOF_NOCONFIRMATION = 0x0010, FOF_ALLOWUNDO = 0x0040, FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);
}
