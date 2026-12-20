using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pomoshnik;

/// <summary>
/// A minimal MCP server over Streamable HTTP, hosted inside the app so its tools can use BrowserHost, Speech and
/// the Facebook reader. Hand-written on a TcpListener (no http.sys URL reservation, no ASP.NET):
///
///   POST /mcp  one JSON-RPC message (or a batch) → 200 application/json with the response, 202 for notifications
///   GET  /mcp  405 (no server-initiated stream)
///
/// Bound to 127.0.0.1 on a random port. Every request must carry "Authorization: Bearer &lt;token&gt;" (a random
/// token per app run, written only into workspace\mcp.json), so other local programs cannot call the tools.
/// Methods: initialize, notifications/*, ping, tools/list, tools/call. Everything else: -32601.
/// </summary>
sealed class McpHttpServer : IDisposable
{
    public const string ServerName = "pomoshnik";
    static readonly string[] SupportedProtocolVersions = { "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05" };
    static readonly JsonSerializerOptions JsonOut = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly TimeSpan ToolTimeout = TimeSpan.FromMinutes(2);

    public sealed record ToolResult(JsonArray Content, bool IsError = false)
    {
        public static ToolResult Text(string text, bool isError = false) =>
            new(new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } }, isError);

        public static ToolResult TextAndImage(string text, byte[] imageBytes, string mimeType = "image/png") => new(new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = text },
            new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(imageBytes), ["mimeType"] = mimeType },
        });
    }

    /// <summary>One tool: name, description and JSON Schema for Claude, the handler, and whether it only reads.</summary>
    public sealed record Tool(string Name, string Description, JsonObject InputSchema,
                              Func<JsonObject, CancellationToken, Task<ToolResult>> Handler, bool ReadOnly);

    readonly Dictionary<string, Tool> _tools = new();
    readonly CancellationTokenSource _stop = new();
    TcpListener? _listener;

    public McpHttpServer(IEnumerable<Tool> tools)
    {
        foreach (var tool in tools) _tools[tool.Name] = tool;
        Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    }

    public string Token { get; }
    public int Port { get; private set; }
    public string Url => $"http://127.0.0.1:{Port}/mcp";

    /// <summary>The entry for mcp.json (McpConfig.Register).</summary>
    public JsonObject ClientConfig() => new()
    {
        ["type"] = "http",
        ["url"] = Url,
        ["headers"] = new JsonObject { ["Authorization"] = "Bearer " + Token },
    };

    public void Start()
    {
        if (_listener != null) return;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Logger.Info($"In-app MCP server listening on {Url} ({_tools.Count} tools)");
        _ = AcceptLoopAsync(_listener);
    }

    async Task AcceptLoopAsync(TcpListener listener)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(_stop.Token); }
            catch (Exception) when (_stop.IsCancellationRequested) { return; }
            catch (Exception ex) { Logger.Error("MCP accept failed", ex); await Task.Delay(200); continue; }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    // ---------------------------------------------------------------- HTTP/1.1 (just enough for one local client)

    async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var reader = new HttpReader(stream);
                while (!_stop.IsCancellationRequested)
                {
                    var request = await reader.ReadRequestAsync(_stop.Token);
                    if (request == null) return; // connection closed
                    var (status, body) = await RouteAsync(request);
                    await WriteResponseAsync(stream, status, body);
                    if (request.Headers.TryGetValue("connection", out var c) && c.Equals("close", StringComparison.OrdinalIgnoreCase)) return;
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // client went away
            }
            catch (Exception ex)
            {
                Logger.Error("MCP connection failed", ex);
            }
        }
    }

    async Task<(int Status, string? Body)> RouteAsync(HttpRequest request)
    {
        if (!request.Path.Split('?')[0].Equals("/mcp", StringComparison.OrdinalIgnoreCase)) return (404, null);
        var auth = request.Headers.TryGetValue("authorization", out var a) ? a : "";
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(auth), Encoding.UTF8.GetBytes("Bearer " + Token)))
        {
            Logger.Warn("MCP request with a wrong or missing token refused");
            return (403, null);
        }
        if (request.Method != "POST") return (405, null);

        JsonNode? message;
        try { message = JsonNode.Parse(request.Body); }
        catch (JsonException) { return (400, Error(null, -32700, "Parse error").ToJsonString(JsonOut)); }

        if (message is JsonArray batch)
        {
            var responses = new JsonArray();
            foreach (var item in batch)
                if (await HandleAsync(item) is { } response) responses.Add(response);
            return responses.Count == 0 ? (202, null) : (200, responses.ToJsonString(JsonOut));
        }
        var single = await HandleAsync(message);
        return single == null ? (202, null) : (200, single.ToJsonString(JsonOut));
    }

    static async Task WriteResponseAsync(NetworkStream stream, int status, string? body)
    {
        var reason = status switch { 200 => "OK", 202 => "Accepted", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", _ => "Error" };
        var bytes = body == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
        var head = new StringBuilder($"HTTP/1.1 {status} {reason}\r\n");
        if (body != null) head.Append("Content-Type: application/json; charset=utf-8\r\n");
        if (status == 405) head.Append("Allow: POST\r\n");
        head.Append($"Content-Length: {bytes.Length}\r\nConnection: keep-alive\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()));
        if (bytes.Length > 0) await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    sealed record HttpRequest(string Method, string Path, Dictionary<string, string> Headers, string Body);

    /// <summary>Reads HTTP/1.1 requests (Content-Length or chunked bodies) from a keep-alive connection.</summary>
    sealed class HttpReader(NetworkStream stream)
    {
        const int MaxHeader = 64 * 1024;
        const int MaxBody = 16 * 1024 * 1024;
        readonly byte[] _buffer = new byte[16 * 1024];
        int _start, _end;

        public async Task<HttpRequest?> ReadRequestAsync(CancellationToken cancel)
        {
            var headerLines = new List<string>();
            while (true)
            {
                var line = await ReadLineAsync(cancel);
                if (line == null) return null;
                if (line.Length == 0) { if (headerLines.Count == 0) continue; break; }
                headerLines.Add(line);
                if (headerLines.Sum(l => l.Length) > MaxHeader) throw new IOException("header too large");
            }
            var first = headerLines[0].Split(' ');
            if (first.Length < 2) throw new IOException("bad request line");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in headerLines.Skip(1))
            {
                var colon = h.IndexOf(':');
                if (colon > 0) headers[h[..colon].Trim().ToLowerInvariant()] = h[(colon + 1)..].Trim();
            }

            byte[] body;
            if (headers.TryGetValue("transfer-encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                using var all = new MemoryStream();
                while (true)
                {
                    var sizeLine = await ReadLineAsync(cancel) ?? throw new IOException("eof in chunk");
                    int size = Convert.ToInt32(sizeLine.Split(';')[0].Trim(), 16);
                    if (size == 0) { while (!string.IsNullOrEmpty(await ReadLineAsync(cancel))) { } break; }
                    if (all.Length + size > MaxBody) throw new IOException("body too large");
                    all.Write(await ReadBytesAsync(size, cancel));
                    await ReadLineAsync(cancel);
                }
                body = all.ToArray();
            }
            else
            {
                int length = headers.TryGetValue("content-length", out var cl) && int.TryParse(cl, out var n) ? n : 0;
                if (length > MaxBody) throw new IOException("body too large");
                body = await ReadBytesAsync(length, cancel);
            }
            return new HttpRequest(first[0].ToUpperInvariant(), first[1], headers, Encoding.UTF8.GetString(body));
        }

        async Task<bool> FillAsync(CancellationToken cancel)
        {
            if (_start > 0 && _start == _end) { _start = _end = 0; }
            if (_end == _buffer.Length)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start; _start = 0;
                if (_end == _buffer.Length) throw new IOException("line too long");
            }
            int read = await stream.ReadAsync(_buffer.AsMemory(_end), cancel);
            if (read == 0) return false;
            _end += read;
            return true;
        }

        async Task<string?> ReadLineAsync(CancellationToken cancel)
        {
            while (true)
            {
                int newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                if (newline >= 0)
                {
                    var line = Encoding.ASCII.GetString(_buffer, _start, newline - _start).TrimEnd('\r');
                    _start = newline + 1;
                    return line;
                }
                if (!await FillAsync(cancel)) return null;
            }
        }

        async Task<byte[]> ReadBytesAsync(int count, CancellationToken cancel)
        {
            var result = new byte[count];
            int done = 0;
            while (done < count)
            {
                if (_start == _end && !await FillAsync(cancel)) throw new IOException("eof in body");
                int take = Math.Min(count - done, _end - _start);
                Buffer.BlockCopy(_buffer, _start, result, done, take);
                _start += take; done += take;
            }
            return result;
        }
    }

    // ---------------------------------------------------------------- JSON-RPC / MCP

    /// <summary>Handles one JSON-RPC message; returns the response, or null for a notification. Public for tests.</summary>
    public async Task<JsonNode?> HandleAsync(JsonNode? message)
    {
        if (message is not JsonObject obj) return Error(null, -32600, "Invalid request");
        var id = obj["id"]?.DeepClone();
        var method = obj["method"]?.GetValue<string>() ?? "";
        if (id == null) return null; // notifications/initialized, notifications/cancelled, …

        try
        {
            switch (method)
            {
                case "initialize":
                {
                    var requested = obj["params"]?["protocolVersion"]?.GetValue<string>() ?? "";
                    var client = obj["params"]?["clientInfo"]?.ToJsonString() ?? "?";
                    Logger.Info($"MCP initialize from {client} (protocol {requested})");
                    return Result(id, new JsonObject
                    {
                        ["protocolVersion"] = SupportedProtocolVersions.Contains(requested) ? requested : SupportedProtocolVersions[1],
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                        ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = "1.0.0" },
                    });
                }
                case "ping":
                    return Result(id, new JsonObject());
                case "tools/list":
                    return Result(id, new JsonObject
                    {
                        ["tools"] = new JsonArray(_tools.Values.Select(t => (JsonNode)new JsonObject
                        {
                            ["name"] = t.Name,
                            ["description"] = t.Description,
                            ["inputSchema"] = t.InputSchema.DeepClone(),
                            ["annotations"] = new JsonObject { ["readOnlyHint"] = t.ReadOnly },
                        }).ToArray()),
                    });
                case "tools/call":
                {
                    var name = obj["params"]?["name"]?.GetValue<string>() ?? "";
                    var args = obj["params"]?["arguments"] as JsonObject ?? new JsonObject();
                    if (!_tools.TryGetValue(name, out var tool)) return Error(id, -32602, $"Unknown tool: {name}");
                    var started = DateTime.Now;
                    ToolResult result;
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                    {
                        timeout.CancelAfter(ToolTimeout);
                        try { result = await tool.Handler(args, timeout.Token); }
                        catch (OperationCanceledException) { result = ToolResult.Text("Алатката не одговори навреме.", isError: true); }
                        catch (Exception ex)
                        {
                            Logger.Error($"Tool {name} failed", ex);
                            result = ToolResult.Text("Алатката не успеа.", isError: true);
                        }
                    }
                    Logger.Info($"MCP tool {name} done in {(DateTime.Now - started).TotalMilliseconds:0} ms{(result.IsError ? " (error)" : "")}");
                    return Result(id, new JsonObject { ["content"] = result.Content.DeepClone(), ["isError"] = result.IsError });
                }
                default:
                    return Error(id, -32601, $"Method not found: {method}");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            return Error(id, -32602, "Invalid params");
        }
    }

    static JsonObject Result(JsonNode id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    /// <summary>Builds an inputSchema from (name, type, description, required) tuples.</summary>
    public static JsonObject Schema(params (string Name, string Type, string Description, bool Required)[] properties)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, type, description, isRequired) in properties)
        {
            props[name] = new JsonObject { ["type"] = type, ["description"] = description };
            if (isRequired) required.Add(name);
        }
        var schema = new JsonObject { ["type"] = "object", ["properties"] = props };
        if (required.Count > 0) schema["required"] = required;
        return schema;
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _listener?.Stop(); } catch { }
    }
}
