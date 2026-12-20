using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pomoshnik;

/// <summary>
/// Builds workspace\mcp.json and the matching server allowlist.
///
/// Servers come from agent\mcp.template.json (browser, desktop) plus any registered in code with
/// <see cref="Register"/> (for example an in-app server: command = Pomoshnik.exe with a server flag).
/// Every server name in the generated file is put on the allowedMcpServers list; add the server's tool rules
/// to ToolRules.cs at the same time, otherwise the permission gate denies its tools.
/// </summary>
static class McpConfig
{
    /// <summary>
    /// claude.ai connectors the assistant may load (matched by the connector's own URL; name matching does not
    /// work for connectors in claude 2.1.335). Google Drive's URL was confirmed on a real account
    /// (drivemcp.googleapis.com); Gmail and Calendar are Google's sibling hosts. The mcp.claude.com entries cover the
    /// older Anthropic-hosted Gmail/Calendar connectors. ToolRules additionally only accepts tools whose names
    /// start with the Gmail / Google Calendar / Google Drive prefixes, so any other connector stays unusable.
    /// </summary>
    public static readonly string[] ConnectorUrlPatterns =
    {
        "https://*.googleapis.com/*",
        "https://gmail.mcp.claude.com/*",
        "https://gcal.mcp.claude.com/*",
    };

    static readonly Dictionary<string, JsonObject> Extra = new();

    /// <summary>Adds a server that is not in the template. Call before ClaudeSession.Start.</summary>
    public static void Register(string name, JsonObject config)
    {
        lock (Extra) Extra[name] = config;
    }

    /// <summary>Writes workspace\mcp.json and returns the server names in it.</summary>
    public static IReadOnlyList<string> Write(string agentDir, string cdpEndpoint)
    {
        Directory.CreateDirectory(AppPaths.WorkspaceDir);
        Directory.CreateDirectory(AppPaths.ChromeProfileDir);
        var template = File.ReadAllText(Path.Combine(agentDir, "mcp.template.json"));
        var json = template
            .Replace("{{CDP_ENDPOINT}}", Escape(cdpEndpoint))
            .Replace("{{CHROME_PROFILE}}", Escape(AppPaths.ChromeProfileDir)); // older templates

        var root = JsonNode.Parse(json)!.AsObject(); // fails early if the result is not valid JSON
        var servers = root["mcpServers"]!.AsObject();
        lock (Extra)
            foreach (var (name, config) in Extra)
                servers[name] = config.DeepClone();

        File.WriteAllText(AppPaths.McpConfigFile,
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
            new UTF8Encoding(false));
        return servers.Select(s => s.Key).ToList();
    }

    /// <summary>
    /// The --settings JSON: only our own servers (by name) and the Google connectors (by URL) may load. This keeps
    /// out the account's other claude.ai connectors; --setting-sources "" already keeps out the machine's
    /// user-level servers.
    /// </summary>
    public static string AllowlistSettings(IEnumerable<string> serverNames, bool withConnectors)
    {
        var allowed = new JsonArray();
        foreach (var name in serverNames) allowed.Add(new JsonObject { ["serverName"] = name });
        // An HTTP server (the in-app server) must also be listed by URL: as soon as the list has any serverUrl entry
        // (the connectors below), claude 2.1.335 matches HTTP servers by URL only and blocks them by name
        // ("MCP server blocked by enterprise policy"). Verified with an mcp_status probe.
        lock (Extra)
            foreach (var config in Extra.Values)
                if (Uri.TryCreate(config["url"]?.ToString(), UriKind.Absolute, out var url))
                    allowed.Add(new JsonObject { ["serverUrl"] = $"{url.Scheme}://{url.Authority}/*" });
        if (withConnectors)
            foreach (var url in ConnectorUrlPatterns) allowed.Add(new JsonObject { ["serverUrl"] = url });
        return new JsonObject { ["allowedMcpServers"] = allowed }.ToJsonString();
    }

    static string Escape(string value) =>
        JsonSerializer.Serialize(value, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }).Trim('"');
}
