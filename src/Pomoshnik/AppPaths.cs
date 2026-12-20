using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Pomoshnik;

/// <summary>Every file-system location the app uses (see "Installed layout" in ARCHITECTURE.md).</summary>
static class AppPaths
{
    static readonly string DefaultLocalData =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pomoshnik");

    /// <summary>
    /// POMOSHNIK_DATA_DIR puts every data file (settings, workspace, logs, contacts, profile, default Chrome profile)
    /// under one root, so tests never touch an installed copy's %APPDATA%\Pomoshnik and %LOCALAPPDATA%\Pomoshnik.
    /// </summary>
    public static string? DataDirOverride =>
        Environment.GetEnvironmentVariable("POMOSHNIK_DATA_DIR") is { Length: > 0 } custom ? custom : null;

    public static string LocalData => DataDirOverride ?? DefaultLocalData;

    /// <summary>Roaming data: settings.json, contacts.json, profile.json.</summary>
    static string RoamingData => DataDirOverride ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pomoshnik");

    public static string SettingsFile => Path.Combine(RoamingData, "settings.json");
    /// <summary>People he writes to (name, nicknames, emails, phones), filled in by a helper (--edit-contacts).</summary>
    public static string ContactsFile => Path.Combine(RoamingData, "contacts.json");
    /// <summary>About him (name, city, favourite channels and sites), filled in by a helper (--edit-profile).</summary>
    public static string ProfileFile => Path.Combine(RoamingData, "profile.json");

    public static string WorkspaceDir => Path.Combine(LocalData, "workspace");
    public static string McpConfigFile => Path.Combine(WorkspaceDir, "mcp.json");
    public static string LogsDir => Path.Combine(LocalData, "logs");
    /// <summary>Which claude.ai connectors the last Claude start loaded (written by ClaudeSession, read by --check).</summary>
    public static string ConnectorStatusFile => Path.Combine(WorkspaceDir, "connectors.json");

    /// <summary>
    /// The document search cache (extracted text keyed by path, size and modification time; see DocumentIndex). Local,
    /// not roaming: it is large and can be rebuilt.
    /// </summary>
    public static string DocumentIndexDir => Path.Combine(LocalData, "docindex");

    /// <summary>A Windows known folder by its id (e.g. Downloads), or null.</summary>
    public static string? KnownFolder(Guid id)
    {
        try
        {
            if (SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var pointer) != 0) return null;
            try { return Marshal.PtrToStringUni(pointer); }
            finally { Marshal.FreeCoTaskMem(pointer); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    /// <summary>
    /// Browser profile used by the agent (separate folders for Brave and Chrome so they never share encryption/profile state).
    /// POMOSHNIK_BROWSER_PROFILE or POMOSHNIK_CHROME_PROFILE overrides it (tests use a throwaway profile).
    /// </summary>
    public static string ChromeProfileDir
    {
        get
        {
            if (Environment.GetEnvironmentVariable("POMOSHNIK_BROWSER_PROFILE") is { Length: > 0 } browserCustom)
                return browserCustom;
            if (Environment.GetEnvironmentVariable("POMOSHNIK_CHROME_PROFILE") is { Length: > 0 } chromeCustom)
                return chromeCustom;
            return Path.Combine(LocalData, FindBrave() != null ? "brave-profile" : "chrome-profile");
        }
    }

    /// <summary>Alias for ChromeProfileDir (Brave or Google Chrome profile used by the agent).</summary>
    public static string BrowserProfileDir => ChromeProfileDir;

    /// <summary>
    /// Folder holding system-prompt.md and mcp.template.json: "agent\" next to the exe when installed,
    /// otherwise the repo's agent/ folder found by walking up from the exe (development).
    /// POMOSHNIK_AGENT_DIR overrides both.
    /// </summary>
    public static string? AgentDir
    {
        get
        {
            if (Environment.GetEnvironmentVariable("POMOSHNIK_AGENT_DIR") is { Length: > 0 } custom)
                return Directory.Exists(custom) ? custom : null;

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "agent");
                if (File.Exists(Path.Combine(candidate, "mcp.template.json")) &&
                    File.Exists(Path.Combine(candidate, "system-prompt.md")))
                    return candidate;
                dir = dir.Parent;
            }
            return null;
        }
    }

    /// <summary>nvdaControllerClient.dll: next to the exe, or the repo's vendor/nvda/ during development.</summary>
    public static string? NvdaDll
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            if (File.Exists(Path.Combine(dir.FullName, "nvdaControllerClient.dll")))
                return Path.Combine(dir.FullName, "nvdaControllerClient.dll");
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "vendor", "nvda", "nvdaControllerClient.dll");
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
            return null;
        }
    }

    /// <summary>claude.exe from PATH, else %USERPROFILE%\.local\bin\claude.exe.</summary>
    public static string? FindClaude()
    {
        var onPath = FindOnPath("claude");
        if (onPath != null) return onPath;
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
        return File.Exists(local) ? local : null;
    }

    /// <summary>Finds a command on PATH, trying the PATHEXT extensions (.exe, .cmd, ...).</summary>
    public static string? FindOnPath(string command)
    {
        var extensions = (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT")
            .Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in extensions)
            {
                try
                {
                    var full = Path.Combine(folder.Trim().Trim('"'), command + ext.ToLowerInvariant());
                    if (File.Exists(full)) return full;
                }
                catch (ArgumentException) { /* bad PATH entry */ }
            }
        }
        return null;
    }

    /// <summary>
    /// When the installer starts us right after installing Node/uv/Claude, our inherited PATH is stale.
    /// Rebuild it from the registry (machine + user) and keep anything extra we inherited.
    /// </summary>
    public static void RefreshPathFromRegistry()
    {
        try
        {
            var machine = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment")
                ?.GetValue("Path") as string ?? "";
            var user = Registry.CurrentUser.OpenSubKey("Environment")?.GetValue("Path") as string ?? "";
            var localBin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");

            var parts = new List<string>();
            foreach (var p in $"{machine};{user};{localBin};{Environment.GetEnvironmentVariable("PATH")}".Split(';'))
            {
                var expanded = Environment.ExpandEnvironmentVariables(p.Trim());
                if (expanded.Length > 0 && !parts.Contains(expanded, StringComparer.OrdinalIgnoreCase))
                    parts.Add(expanded);
            }
            Environment.SetEnvironmentVariable("PATH", string.Join(';', parts));
        }
        catch (Exception ex)
        {
            Logger.Error("Could not refresh PATH", ex);
        }
    }

    /// <summary>Installed Brave browser: App Paths registry first, then the standard install folders.</summary>
    public static string? FindBrave()
    {
        const string appPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\brave.exe";
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = root.OpenSubKey(appPaths);
            if (key?.GetValue("") is string path && File.Exists(path.Trim('"')))
                return path.Trim('"');
        }
        var candidates = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        };
        foreach (var baseDir in candidates)
        {
            if (string.IsNullOrEmpty(baseDir)) continue;
            var path = Path.Combine(baseDir, "BraveSoftware", "Brave-Browser", "Application", "brave.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>Installed Google Chrome: App Paths registry first, then the standard install folders.</summary>
    public static string? FindChrome()
    {
        const string appPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe";
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = root.OpenSubKey(appPaths);
            if (key?.GetValue("") is string path && File.Exists(path.Trim('"')))
                return path.Trim('"');
        }
        var candidates = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        };
        foreach (var baseDir in candidates)
        {
            if (string.IsNullOrEmpty(baseDir)) continue;
            var path = Path.Combine(baseDir, "Google", "Chrome", "Application", "chrome.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>Preferred managed browser: Brave if installed, otherwise Google Chrome.</summary>
    public static string? FindBrowser() => FindBrave() ?? FindChrome();

    /// <summary>Display name of the active managed browser ("Brave" or "Google Chrome").</summary>
    public static string BrowserDisplayName => FindBrave() != null ? "Brave" : "Google Chrome";
}
