using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RimCoop.Agent;

public sealed class AgentToolDefinition
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required JsonObject InputSchema { get; init; }
    public required bool ReadOnly { get; init; }
    public required bool RequiresTestMode { get; init; }
    public required Func<JsonObject, JsonObject> Handler { get; init; }
}

/// <summary>
/// Zero-dependency localhost-only dual-protocol server:
/// - REST HTTP+JSON: GET /health, GET /tools, GET|POST /api/&lt;tool&gt;
/// - MCP Streamable HTTP (JSON-RPC 2.0): POST /mcp (initialize, ping, tools/list, tools/call)
/// Dispatches all tool invocations through a bounded main-thread pump queue so RimWorld state
/// is only ever touched on the game's main thread.
/// </summary>
public sealed class AgentHttpMcpServer : IDisposable
{
    public const int MaxRequestBytes = 256 * 1024;
    public const int MaxHeaderBytes = 16 * 1024;
    public const int MaxPendingMainThreadOps = 32;
    public const int DefaultMainThreadTimeoutMs = 15_000;
    public const string McpProtocolVersion = "2025-03-26";

    private sealed class PendingOp
    {
        public required Func<JsonObject> Work;
        public required TaskCompletionSource<JsonObject> Completion;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, AgentToolDefinition> _tools = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _toolOrder = new();
    private readonly ConcurrentQueue<PendingOp> _mainThreadQueue = new();
    private readonly Func<bool> _isTestMode;

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private string _authToken = string.Empty;
    private int _pendingCount;
    private bool _directExecutionForTests;

    public AgentHttpMcpServer(Func<bool>? isTestMode = null)
    {
        _isTestMode = isTestMode ?? (static () => false);
    }

    public bool IsRunning => _listener != null;
    public int BoundPort { get; private set; }
    public int MainThreadTimeoutMs { get; set; } = DefaultMainThreadTimeoutMs;

    internal bool DirectExecutionForTests
    {
        get => _directExecutionForTests;
        set => _directExecutionForTests = value;
    }

    public void RegisterTool(AgentToolDefinition tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        lock (_gate)
        {
            if (!_tools.ContainsKey(tool.Name))
                _toolOrder.Add(tool.Name);
            _tools[tool.Name] = tool;
        }
    }

    public IReadOnlyList<AgentToolDefinition> GetVisibleTools()
    {
        bool testMode = _isTestMode();
        lock (_gate)
        {
            var list = new List<AgentToolDefinition>(_toolOrder.Count);
            for (int i = 0; i < _toolOrder.Count; i++)
            {
                var t = _tools[_toolOrder[i]];
                if (!t.RequiresTestMode || testMode)
                    list.Add(t);
            }
            return list;
        }
    }

    public void Start(int port, string? bearerToken = null)
    {
        if (port < 0 || port > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 0 and 65535.");

        lock (_gate)
        {
            StopLocked();
            _authToken = (bearerToken ?? string.Empty).Trim();
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Start();
            BoundPort = ((IPEndPoint)listener.LocalEndpoint).Port;
            _listener = listener;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, token), token);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopLocked();
        }
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Drains queued tool calls on the game's main thread. Safe to call every frame from Root.Update.
    /// </summary>
    public int PumpMainThread(int maxOpsPerFrame = 8)
    {
        int executed = 0;
        while (executed < maxOpsPerFrame && _mainThreadQueue.TryDequeue(out var op))
        {
            Interlocked.Decrement(ref _pendingCount);
            try
            {
                var result = op.Work();
                op.Completion.TrySetResult(result);
            }
            catch (Exception ex)
            {
                op.Completion.TrySetResult(ErrorJson($"Unhandled tool error: {ex.Message}"));
            }
            executed++;
        }
        return executed;
    }

    private void StopLocked()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
        _acceptLoop = null;
        BoundPort = 0;

        while (_mainThreadQueue.TryDequeue(out var op))
        {
            Interlocked.Decrement(ref _pendingCount);
            op.Completion.TrySetResult(ErrorJson("Agent server stopped."));
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                await Task.Delay(50, ct).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.ReceiveTimeout = 10_000;
            client.SendTimeout = 10_000;
            using NetworkStream stream = client.GetStream();

            try
            {
                var req = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
                if (req == null)
                    return;

                if (string.Equals(req.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(stream, 204, "No Content", null, ct).ConfigureAwait(false);
                    return;
                }

                if (!IsAuthorized(req.Headers))
                {
                    await WriteJsonAsync(stream, 401, "Unauthorized", ErrorJson("Missing or invalid Bearer token."), ct).ConfigureAwait(false);
                    return;
                }

                await RouteRequestAsync(stream, req, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("too large", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(stream, 413, "Payload Too Large", ErrorJson(ex.Message), ct).ConfigureAwait(false);
            }
            catch
            {
                // Ignore client disconnect/malformed socket errors cleanly.
            }
        }
    }

    private bool IsAuthorized(Dictionary<string, string> headers)
    {
        string expected = _authToken;
        if (string.IsNullOrEmpty(expected))
            return true;
        if (!headers.TryGetValue("authorization", out string? auth) || string.IsNullOrWhiteSpace(auth))
            return false;
        const string prefix = "Bearer ";
        if (!auth.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        string actual = auth[prefix.Length..].Trim();
        return string.Equals(actual, expected, StringComparison.Ordinal);
    }

    private async Task RouteRequestAsync(NetworkStream stream, HttpRequest req, CancellationToken ct)
    {
        string path = req.Path;
        if (string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase))
        {
            var health = new JsonObject
            {
                ["ok"] = true,
                ["service"] = "RimCoop.Agent",
                ["protocols"] = new JsonArray("http-json", "mcp-streamable-http"),
                ["port"] = BoundPort,
                ["testMode"] = _isTestMode(),
                ["toolCount"] = GetVisibleTools().Count
            };
            await WriteJsonAsync(stream, 200, "OK", health, ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(path, "/tools", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            var arr = new JsonArray();
            foreach (var t in GetVisibleTools())
            {
                arr.Add(new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["readOnly"] = t.ReadOnly,
                    ["inputSchema"] = t.InputSchema.DeepClone()
                });
            }
            await WriteJsonAsync(stream, 200, "OK", new JsonObject { ["ok"] = true, ["tools"] = arr }, ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(path, "/mcp", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(stream, 405, "Method Not Allowed", ErrorJson("Use POST /mcp with JSON-RPC 2.0 payload."), ct).ConfigureAwait(false);
                return;
            }
            await HandleMcpAsync(stream, req.Body, ct).ConfigureAwait(false);
            return;
        }

        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            string toolName = Uri.UnescapeDataString(path["/api/".Length..]).Trim('/');
            if (!TryGetVisibleTool(toolName, out var tool))
            {
                await WriteJsonAsync(stream, 404, "Not Found", ErrorJson($"Unknown tool '{toolName}'."), ct).ConfigureAwait(false);
                return;
            }

            JsonObject args;
            if (string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
            {
                if (!tool.ReadOnly)
                {
                    await WriteJsonAsync(stream, 405, "Method Not Allowed", ErrorJson($"Tool '{tool.Name}' requires POST."), ct).ConfigureAwait(false);
                    return;
                }
                args = ParseQueryToJson(req.Query);
            }
            else if (string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseBodyObject(req.Body, out args, out string parseErr))
                {
                    await WriteJsonAsync(stream, 400, "Bad Request", ErrorJson(parseErr), ct).ConfigureAwait(false);
                    return;
                }
            }
            else
            {
                await WriteJsonAsync(stream, 405, "Method Not Allowed", ErrorJson("Use GET (read-only) or POST."), ct).ConfigureAwait(false);
                return;
            }

            var result = await ExecuteToolAsync(tool, args, ct).ConfigureAwait(false);
            int status = result.TryGetPropertyValue("ok", out var okNode) && okNode?.AsValue().TryGetValue<bool>(out bool ok) == true && !ok
                ? 400 : 200;
            await WriteJsonAsync(stream, status, status == 200 ? "OK" : "Bad Request", result, ct).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(stream, 404, "Not Found", ErrorJson($"Unknown route '{path}'. Try GET /health, GET /tools, POST /api/<tool>, or POST /mcp."), ct).ConfigureAwait(false);
    }

    private async Task HandleMcpAsync(NetworkStream stream, string body, CancellationToken ct)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(stream, 200, "OK", JsonRpcError(null, -32700, $"Parse error: {ex.Message}"), ct).ConfigureAwait(false);
            return;
        }

        if (root is not JsonObject rpc)
        {
            await WriteJsonAsync(stream, 200, "OK", JsonRpcError(null, -32600, "Invalid Request: expected JSON object."), ct).ConfigureAwait(false);
            return;
        }

        JsonNode? id = rpc.TryGetPropertyValue("id", out var idNode) ? idNode?.DeepClone() : null;
        string method = rpc["method"]?.GetValue<string>() ?? string.Empty;

        if (method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            await WriteResponseAsync(stream, 202, "Accepted", null, ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(method, "initialize", StringComparison.Ordinal))
        {
            var result = new JsonObject
            {
                ["protocolVersion"] = McpProtocolVersion,
                ["capabilities"] = new JsonObject
                {
                    ["tools"] = new JsonObject { ["listChanged"] = false }
                },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = "RimCoop",
                    ["version"] = "1.0.0"
                }
            };
            await WriteJsonAsync(stream, 200, "OK", JsonRpcResult(id, result), ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(method, "ping", StringComparison.Ordinal))
        {
            await WriteJsonAsync(stream, 200, "OK", JsonRpcResult(id, new JsonObject()), ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(method, "tools/list", StringComparison.Ordinal))
        {
            var toolsArr = new JsonArray();
            foreach (var t in GetVisibleTools())
            {
                toolsArr.Add(new JsonObject
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["inputSchema"] = t.InputSchema.DeepClone()
                });
            }
            await WriteJsonAsync(stream, 200, "OK", JsonRpcResult(id, new JsonObject { ["tools"] = toolsArr }), ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(method, "tools/call", StringComparison.Ordinal))
        {
            if (rpc["params"] is not JsonObject p || p["name"]?.GetValue<string>() is not { Length: > 0 } toolName)
            {
                await WriteJsonAsync(stream, 200, "OK", JsonRpcError(id, -32602, "Invalid params: missing tool name."), ct).ConfigureAwait(false);
                return;
            }

            if (!TryGetVisibleTool(toolName, out var tool))
            {
                await WriteJsonAsync(stream, 200, "OK", JsonRpcError(id, -32602, $"Unknown tool '{toolName}'."), ct).ConfigureAwait(false);
                return;
            }

            JsonObject args = p["arguments"] as JsonObject ?? new JsonObject();
            var toolResult = await ExecuteToolAsync(tool, args, ct).ConfigureAwait(false);
            bool isError = toolResult.TryGetPropertyValue("ok", out var okNode) &&
                           okNode?.AsValue().TryGetValue<bool>(out bool ok) == true && !ok;

            var mcpResult = new JsonObject
            {
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = toolResult.ToJsonString()
                    }
                },
                ["isError"] = isError
            };
            await WriteJsonAsync(stream, 200, "OK", JsonRpcResult(id, mcpResult), ct).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(stream, 200, "OK", JsonRpcError(id, -32601, $"Method not found: '{method}'."), ct).ConfigureAwait(false);
    }

    private bool TryGetVisibleTool(string name, out AgentToolDefinition tool)
    {
        bool testMode = _isTestMode();
        lock (_gate)
        {
            if (_tools.TryGetValue(name, out var found) && (!found.RequiresTestMode || testMode))
            {
                tool = found;
                return true;
            }
        }
        tool = null!;
        return false;
    }

    private async Task<JsonObject> ExecuteToolAsync(AgentToolDefinition tool, JsonObject args, CancellationToken ct)
    {
        if (_directExecutionForTests)
        {
            try { return tool.Handler(args); }
            catch (Exception ex) { return ErrorJson($"Tool error: {ex.Message}"); }
        }

        if (Interlocked.Increment(ref _pendingCount) > MaxPendingMainThreadOps)
        {
            Interlocked.Decrement(ref _pendingCount);
            return ErrorJson("Agent server busy: too many pending main-thread requests.");
        }

        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mainThreadQueue.Enqueue(new PendingOp
        {
            Work = () => tool.Handler(args),
            Completion = tcs
        });

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(MainThreadTimeoutMs);
        try
        {
            return await tcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ErrorJson("Timed out waiting for RimWorld main thread to execute tool.");
        }
    }

    private sealed record HttpRequest(string Method, string Path, string Query, Dictionary<string, string> Headers, string Body);

    private static async Task<HttpRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        int headerEnd = -1;

        while (headerEnd < 0)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (n <= 0) return null;
            ms.Write(buffer, 0, n);
            if (ms.Length > MaxHeaderBytes + MaxRequestBytes)
                throw new InvalidOperationException("Request too large.");

            headerEnd = FindHeaderEnd(ms.GetBuffer(), (int)ms.Length);
            if (headerEnd < 0 && ms.Length > MaxHeaderBytes)
                throw new InvalidOperationException("HTTP headers too large.");
        }

        string headerText = Encoding.UTF8.GetString(ms.GetBuffer(), 0, headerEnd);
        string[] lines = headerText.Split("\r\n");
        if (lines.Length == 0) return null;
        string[] reqLine = lines[0].Split(' ');
        if (reqLine.Length < 2) return null;

        string method = reqLine[0].Trim();
        string rawTarget = reqLine[1].Trim();
        string path = rawTarget;
        string query = string.Empty;
        int qIdx = rawTarget.IndexOf('?');
        if (qIdx >= 0)
        {
            path = rawTarget[..qIdx];
            query = rawTarget[(qIdx + 1)..];
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            string k = lines[i][..colon].Trim();
            string v = lines[i][(colon + 1)..].Trim();
            headers[k] = v;
        }

        int contentLength = 0;
        if (headers.TryGetValue("content-length", out string? clStr) && int.TryParse(clStr, out int cl))
        {
            if (cl < 0 || cl > MaxRequestBytes)
                throw new InvalidOperationException("Request body too large.");
            contentLength = cl;
        }

        int bodyStart = headerEnd + 4;
        int totalNeeded = bodyStart + contentLength;
        while (ms.Length < totalNeeded)
        {
            int toRead = Math.Min(buffer.Length, totalNeeded - (int)ms.Length);
            int n = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n <= 0) break;
            ms.Write(buffer, 0, n);
        }

        string body = contentLength > 0 && ms.Length >= totalNeeded
            ? Encoding.UTF8.GetString(ms.GetBuffer(), bodyStart, contentLength)
            : string.Empty;

        return new HttpRequest(method, path, query, headers, body);
    }

    private static int FindHeaderEnd(byte[] buf, int len)
    {
        for (int i = 0; i <= len - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    private static bool TryParseBodyObject(string body, out JsonObject obj, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(body))
        {
            obj = new JsonObject();
            return true;
        }

        try
        {
            var node = JsonNode.Parse(body);
            if (node is JsonObject jo)
            {
                obj = jo;
                return true;
            }
            obj = new JsonObject();
            error = "Request body must be a JSON object.";
            return false;
        }
        catch (Exception ex)
        {
            obj = new JsonObject();
            error = $"Invalid JSON body: {ex.Message}";
            return false;
        }
    }

    private static JsonObject ParseQueryToJson(string query)
    {
        var obj = new JsonObject();
        if (string.IsNullOrWhiteSpace(query)) return obj;
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            string k = Uri.UnescapeDataString(eq >= 0 ? part[..eq] : part).Trim();
            string v = Uri.UnescapeDataString(eq >= 0 ? part[(eq + 1)..] : string.Empty);
            if (string.IsNullOrEmpty(k)) continue;
            if (bool.TryParse(v, out bool bv)) obj[k] = bv;
            else if (long.TryParse(v, out long lv)) obj[k] = lv;
            else if (double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dv)) obj[k] = dv;
            else obj[k] = v;
        }
        return obj;
    }

    private static Task WriteJsonAsync(NetworkStream stream, int code, string reason, JsonNode node, CancellationToken ct) =>
        WriteResponseAsync(stream, code, reason, node.ToJsonString(), ct);

    private static async Task WriteResponseAsync(NetworkStream stream, int code, string reason, string? jsonBody, CancellationToken ct)
    {
        byte[] bodyBytes = string.IsNullOrEmpty(jsonBody) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(jsonBody);
        string header =
            $"HTTP/1.1 {code} {reason}\r\n" +
            $"Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            $"Access-Control-Allow-Origin: *\r\n" +
            $"Access-Control-Allow-Headers: Content-Type, Authorization\r\n" +
            $"Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
            $"Connection: close\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
            await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static JsonObject JsonRpcResult(JsonNode? id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    };

    private static JsonObject JsonRpcError(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };

    public static JsonObject ErrorJson(string message) => new()
    {
        ["ok"] = false,
        ["error"] = message
    };
}
