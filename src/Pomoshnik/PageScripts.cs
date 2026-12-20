using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pomoshnik;

/// <summary>
/// The repairable page scripts in agent\readers\ (facebook.js, youtube.js). Each file is one JavaScript expression
/// that returns an object of functions; the app evaluates "(&lt;file&gt;).function(args…)" in a tab over CDP.
/// A file is read again whenever it changes, so a reader broken by a site change is fixed by replacing that file
/// (no rebuild, no restart).
/// </summary>
static class PageScripts
{
    static readonly Dictionary<string, (DateTime Modified, string Text)> Cache = new();

    public static string? FilePath(string name) =>
        AppPaths.AgentDir is { } dir ? Path.Combine(dir, "readers", name + ".js") : null;

    public static string? Load(string name)
    {
        var file = FilePath(name);
        if (file == null || !File.Exists(file))
        {
            Logger.Error($"Page script agent\\readers\\{name}.js not found");
            return null;
        }
        var modified = File.GetLastWriteTimeUtc(file);
        lock (Cache)
        {
            if (!Cache.TryGetValue(name, out var cached) || cached.Modified != modified)
            {
                cached = (modified, File.ReadAllText(file).Trim().TrimEnd(';'));
                Cache[name] = cached;
            }
            return cached.Text;
        }
    }

    /// <summary>Calls one function of a page script in a tab; null if the script is missing or fails.</summary>
    public static Task<JsonNode?> CallAsync(BrowserHost browser, BrowserHost.Tab tab, string script, string function,
                                            TimeSpan timeout, params object[] args)
    {
        var text = Load(script);
        if (text == null) return Task.FromResult<JsonNode?>(null);
        var arguments = string.Join(", ", args.Select(a => JsonSerializer.Serialize(a)));
        return browser.EvaluateAsync(tab, $"({text}).{function}({arguments})", timeout);
    }
}
