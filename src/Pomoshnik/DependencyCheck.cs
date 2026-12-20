using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Pomoshnik;

/// <summary>--check: one status line per dependency. Exit code 0 if everything is OK, 1 otherwise.</summary>
static class DependencyCheck
{
    public static int Run()
    {
        bool allOk = true;
        void Line(bool ok, string name, string detail)
        {
            allOk &= ok;
            Console.WriteLine($"{(ok ? "OK  " : "FAIL")}  {name}: {detail}");
        }

        // Claude Code
        var claude = AppPaths.FindClaude();
        if (claude == null)
        {
            Line(false, "claude", "not found on PATH or in %USERPROFILE%\\.local\\bin");
            Line(false, "claude logged in", "claude not installed");
        }
        else
        {
            var (code, output) = RunCapture(claude, new[] { "--version" });
            Line(code == 0, "claude", code == 0 ? $"{output.Trim()} ({claude})" : $"'claude --version' failed ({claude})");
            Line(IsLoggedIn(claude, out var how), "claude logged in", how);
        }

        // Node.js >= 20 and npx
        var node = AppPaths.FindOnPath("node");
        var npx = AppPaths.FindOnPath("npx");
        if (node == null)
            Line(false, "node/npx", "node not found");
        else
        {
            var (_, version) = RunCapture(node, new[] { "--version" });
            version = version.Trim();
            bool recent = int.TryParse(version.TrimStart('v').Split('.')[0], out var major) && major >= 20;
            Line(recent && npx != null, "node/npx", $"node {version}{(recent ? "" : " (need 20 or newer)")}, npx {(npx != null ? "found" : "not found")}");
        }

        // uv / uvx
        var uvx = AppPaths.FindOnPath("uvx");
        if (uvx == null)
            Line(false, "uvx", "not found");
        else
        {
            var (code, output) = RunCapture(uvx, new[] { "--version" });
            Line(code == 0, "uvx", code == 0 ? output.Trim() : "'uvx --version' failed");
        }

        // Browser (Brave preferred, Google Chrome fallback)
        var brave = AppPaths.FindBrave();
        if (brave != null)
            Line(true, "browser", $"Brave ({brave})");
        else if (AppPaths.FindChrome() is { } chrome)
            Line(true, "browser", $"Google Chrome ({chrome}) [fallback — install Brave for built-in YouTube ad blocking]");
        else
            Line(false, "browser", "Neither Brave nor Google Chrome found");

        // NVDA
        if (!Speech.Nvda.DllFound)
            Line(false, "NVDA running", "nvdaControllerClient.dll not found next to Pomoshnik.exe");
        else
            Line(Speech.Nvda.IsRunning(), "NVDA running", Speech.Nvda.IsRunning() ? "yes" : "NVDA is not running");

        // NVDA bridge add-on: optional (without it the DLL path works as before), so it never fails the check.
        Console.WriteLine(BridgeLine());

        // Windows (SAPI) Macedonian voice: only used when NVDA is off, so it never fails the check.
        var (mkVoice, otherVoice) = Speech.DescribeWindowsVoices();
        Console.WriteLine(mkVoice != null
            ? $"OK    Windows Macedonian voice: present ({mkVoice})"
            : $"WARN  Windows Macedonian voice: missing{(otherVoice != null ? $" (uses {otherVoice} instead)" : " (with NVDA off the app can only say \"NVDA is off\"; setup installs RHVoice Suze)")}");

        // ElevenLabs key
        var settings = Settings.Load();
        Line(settings.GetElevenLabsKey() != null, "ElevenLabs key",
            settings.GetElevenLabsKey() != null ? "stored" : "missing (Pomoshnik.exe --set-elevenlabs-key <key>)");

        // Agent files
        var agentDir = AppPaths.AgentDir;
        Line(agentDir != null, "agent files", agentDir ?? "agent\\system-prompt.md and agent\\mcp.template.json not found");

        // Google connectors: informational only (without them Gmail works through the browser).
        Console.WriteLine($"INFO  Google connectors: {(settings.GoogleConnectors ? ConnectorSummary() : "turned off in settings.json (googleConnectors)")}");

        return allOk ? 0 : 1;
    }

    /// <summary>"NVDA bridge add-on: installed / connected / missing".</summary>
    static string BridgeLine()
    {
        const string name = "NVDA bridge add-on";
        var version = NvdaBridge.InstalledAddonVersion(out var disabled);
        if (version == null)
            return $"WARN  {name}: missing (no {Path.Combine(NvdaBridge.NvdaConfigDir(), "addons", "pomoshnikBridge")}; NVDA talks over the replies; run setup again)";
        if (disabled) return $"WARN  {name}: installed ({version}) but disabled in NVDA's add-on store";
        if (!Speech.Nvda.IsRunning()) return $"OK    {name}: installed ({version}); NVDA is not running, so not connected";
        // Host the pipe for a moment (the add-on retries every 2 s); if the tray app owns it, ask its status file.
        var bridge = NvdaBridge.Instance;
        var deadline = DateTime.Now + TimeSpan.FromSeconds(3.5);
        while (DateTime.Now < deadline && !bridge.IsConnected && !bridge.PipeInUseElsewhere) Thread.Sleep(100);
        if (bridge.IsConnected)
            return $"OK    {name}: connected (NVDA {bridge.NvdaVersion}, add-on {bridge.AddonVersion})";
        if (bridge.PipeInUseElsewhere && NvdaBridge.ReadStatusOfOtherProcess() is { } other)
            return other.Connected
                ? $"OK    {name}: connected to the running Pomoshnik (NVDA {other.Nvda}, add-on {other.Addon})"
                : $"WARN  {name}: installed ({version}), the running Pomoshnik is not connected (restart NVDA to load the add-on)";
        return $"WARN  {name}: installed ({version}), not connected (restart NVDA to load the add-on)";
    }

    /// <summary>What the last Claude start loaded (saved by ClaudeSession; reading it costs no tokens).</summary>
    static string ConnectorSummary()
    {
        try
        {
            if (!File.Exists(AppPaths.ConnectorStatusFile)) return "unknown until Pomoshnik has run once";
            using var doc = JsonDocument.Parse(File.ReadAllText(AppPaths.ConnectorStatusFile));
            var seen = doc.RootElement.GetProperty("seenAt").GetString();
            var list = doc.RootElement.GetProperty("connectors").EnumerateArray()
                .Select(c => $"{c.GetProperty("name").GetString()} ({c.GetProperty("status").GetString()})").ToList();
            var names = list.Count > 0 ? string.Join(", ", list) : "none (Gmail through the browser; connect Gmail, Google Calendar, Google Drive on claude.ai)";
            return $"{names} [seen {seen}]";
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return "unknown";
        }
    }

    static bool IsLoggedIn(string claude, out string detail)
    {
        var (code, output) = RunCapture(claude, new[] { "auth", "status", "--json" });
        try
        {
            using var doc = JsonDocument.Parse(output);
            var root = doc.RootElement;
            bool loggedIn = root.TryGetProperty("loggedIn", out var v) && v.ValueKind == JsonValueKind.True;
            var plan = root.TryGetProperty("subscriptionType", out var s) ? s.GetString() : null;
            detail = loggedIn ? $"yes{(plan != null ? $" ({plan})" : "")}" : "not logged in (run: claude auth login)";
            return loggedIn;
        }
        catch (JsonException)
        {
            detail = code == 0 ? "yes" : "not logged in (run: claude auth login)";
            return code == 0;
        }
    }

    /// <summary>Runs a program and returns its exit code and standard output (-1 on failure or timeout).</summary>
    public static (int ExitCode, string Output) RunCapture(string file, IEnumerable<string> args, int timeoutMs = 20000)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            // Same Claude account as the tray app (settings.json "claudeConfigDir"), so "claude logged in" checks the right one.
            if (Settings.Load().ClaudeConfigDir is { Length: > 0 } configDir) psi.Environment["CLAUDE_CONFIG_DIR"] = configDir;
            using var process = Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                process.Kill(entireProcessTree: true);
                return (-1, "");
            }
            return (process.ExitCode, output.Result);
        }
        catch (Exception ex)
        {
            Logger.Error($"Running {file} failed", ex);
            return (-1, "");
        }
    }
}
