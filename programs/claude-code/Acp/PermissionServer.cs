using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeCode.Acp;

/// <summary>
/// The MCP server Claude Code asks before a tool runs (<c>--permission-prompt-tool mcp__coder__approve</c>): MCP
/// over HTTP (JSON responses), on 127.0.0.1, at a path with a random token so only the Claude we start finds it.
/// One tool, <c>approve</c>; its answer is Claude's documented <c>{"behavior":"allow"|"deny", …}</c>.
/// </summary>
public sealed class PermissionServer : IAsyncDisposable
{
    public const string ServerName = "coder";
    public const string ToolName = "approve";

    /// <summary>What <c>--permission-prompt-tool</c> names.</summary>
    public const string QualifiedToolName = "mcp__" + ServerName + "__" + ToolName;

    private const int MaxBody = 16 * 1024 * 1024;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<JsonObject, CancellationToken, Task<JsonObject>> _approve;
    private readonly string _path = $"/mcp/{Guid.NewGuid():N}";

    /// <param name="approve">Decides one request (the tool's arguments); returns <c>{behavior, …}</c>.</param>
    public PermissionServer(Func<JsonObject, CancellationToken, Task<JsonObject>> approve)
    {
        _approve = approve;
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{_path}";

    /// <summary>The <c>--mcp-config</c> JSON that points Claude at this server.</summary>
    public string McpConfig => new JsonObject
    {
        ["mcpServers"] = new JsonObject { [ServerName] = new JsonObject { ["type"] = "http", ["url"] = Url } },
    }.ToJsonString();

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = ServeAsync(client);
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    /// <summary>Requests on one connection (kept alive), each answered before the next is read.</summary>
    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var reader = new HttpReader(stream);
                while (await reader.ReadRequestAsync(_stop.Token) is { } request)
                {
                    var (status, body) = await AnswerAsync(request);
                    var bytes = body is null ? [] : Encoding.UTF8.GetBytes(body);
                    var head = $"HTTP/1.1 {status}\r\nContent-Length: {bytes.Length}\r\n" + (body is null ? string.Empty : "Content-Type: application/json\r\n") + "\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _stop.Token);
                    await stream.WriteAsync(bytes, _stop.Token);
                }
            }
            catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException or FormatException)
            {
                // the connection ended
            }
        }
    }

    private async Task<(string Status, string? Body)> AnswerAsync(HttpRequest request)
    {
        if (request.Path != _path)
        {
            return ("404 Not Found", null);
        }

        if (request.Method != "POST")
        {
            return ("405 Method Not Allowed", null); // no server-sent stream: every answer comes with its request
        }

        JsonObject? message;
        try
        {
            message = JsonNode.Parse(request.Body) as JsonObject;
        }
        catch (JsonException)
        {
            return ("400 Bad Request", null);
        }

        if (message?["id"] is not { } id)
        {
            return ("202 Accepted", null); // a notification (notifications/initialized)
        }

        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
        try
        {
            response["result"] = await HandleAsync(message["method"]?.GetValue<string>(), message["params"] as JsonObject);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException)
        {
            response["error"] = new JsonObject { ["code"] = -32603, ["message"] = exception.Message };
        }

        return ("200 OK", response.ToJsonString());
    }

    private async Task<JsonNode?> HandleAsync(string? method, JsonObject? parameters)
    {
        switch (method)
        {
            case "initialize":
                return new JsonObject
                {
                    ["protocolVersion"] = parameters?["protocolVersion"]?.DeepClone() ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = "1.0.0" },
                };
            case "ping":
                return new JsonObject();
            case "tools/list":
                return new JsonObject
                {
                    ["tools"] = new JsonArray(new JsonObject
                    {
                        ["name"] = ToolName,
                        ["description"] = "Asks the user in Semi Coder whether a tool may run.",
                        ["inputSchema"] = JsonNode.Parse("""
                            {"type":"object","properties":{"tool_name":{"type":"string"},"input":{"type":"object"},"tool_use_id":{"type":"string"}},"required":["tool_name","input"]}
                            """),
                    }),
                };
            case "tools/call" when (parameters is null ? null : parameters["name"]?.GetValue<string>()) == ToolName:
                var decision = await _approve(parameters!["arguments"] as JsonObject ?? [], _stop.Token);
                return new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = decision.ToJsonString() }) };
            default:
                throw new InvalidOperationException($"Unknown method {method}");
        }
    }

    private sealed record HttpRequest(string Method, string Path, string Body);

    /// <summary>HTTP/1.1 requests with Content-Length bodies, one after another on a stream.</summary>
    private sealed class HttpReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[16 * 1024];
        private int _start;
        private int _end;

        public async Task<HttpRequest?> ReadRequestAsync(CancellationToken cancellationToken)
        {
            var requestLine = await ReadLineAsync(cancellationToken);
            if (string.IsNullOrEmpty(requestLine))
            {
                return null;
            }

            var parts = requestLine.Split(' ');
            if (parts.Length < 2)
            {
                throw new FormatException("Not an HTTP request.");
            }

            var length = 0;
            var chunked = false;
            while (await ReadLineAsync(cancellationToken) is { Length: > 0 } header)
            {
                var colon = header.IndexOf(':', StringComparison.Ordinal);
                if (colon <= 0)
                {
                    continue;
                }

                var name = header[..colon].Trim();
                var value = header[(colon + 1)..].Trim();
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    length = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                }
                else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    chunked = true;
                }
            }

            byte[]? body;
            if (chunked)
            {
                // Chunks: a hex size line, that many bytes, CRLF; a zero size ends it (then optional trailers).
                using var collected = new MemoryStream();
                while (true)
                {
                    var sizeLine = await ReadLineAsync(cancellationToken) ?? throw new FormatException("Chunked body ended early.");
                    var size = int.Parse(sizeLine.Split(';')[0].Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                    if (size == 0)
                    {
                        while (await ReadLineAsync(cancellationToken) is { Length: > 0 })
                        {
                        }

                        break;
                    }

                    if (collected.Length + size > MaxBody || await ReadBytesAsync(size, cancellationToken) is not { } chunk)
                    {
                        throw new FormatException("Chunked body too large or ended early.");
                    }

                    collected.Write(chunk);
                    await ReadLineAsync(cancellationToken); // the CRLF after the chunk
                }

                body = collected.ToArray();
            }
            else
            {
                if (length is < 0 or > MaxBody)
                {
                    throw new FormatException("Body too large.");
                }

                body = await ReadBytesAsync(length, cancellationToken);
                if (body is null)
                {
                    return null;
                }
            }

            var path = parts[1];
            var query = path.IndexOf('?', StringComparison.Ordinal);
            return new HttpRequest(parts[0], query < 0 ? path : path[..query], Encoding.UTF8.GetString(body));
        }

        private async Task<byte[]?> ReadBytesAsync(int length, CancellationToken cancellationToken)
        {
            var bytes = new byte[length];
            for (var copied = 0; copied < length;)
            {
                if (_start == _end && !await FillAsync(cancellationToken))
                {
                    return null;
                }

                var count = Math.Min(length - copied, _end - _start);
                Array.Copy(_buffer, _start, bytes, copied, count);
                _start += count;
                copied += count;
            }

            return bytes;
        }

        private async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            var line = new StringBuilder();
            while (true)
            {
                if (_start == _end && !await FillAsync(cancellationToken))
                {
                    return line.Length > 0 ? line.ToString() : null;
                }

                var b = _buffer[_start++];
                if (b == '\n')
                {
                    return line.ToString().TrimEnd('\r');
                }

                if (line.Length > 8192)
                {
                    throw new FormatException("Header line too long.");
                }

                line.Append((char)b);
            }
        }

        private async Task<bool> FillAsync(CancellationToken cancellationToken)
        {
            _start = 0;
            _end = await stream.ReadAsync(_buffer, cancellationToken);
            return _end > 0;
        }
    }
}
