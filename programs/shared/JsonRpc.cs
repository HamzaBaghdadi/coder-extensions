using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coder.Extensions.Rpc;

/// <summary>An error the other side should see as a JSON-RPC error.</summary>
public sealed class RpcException(int code, string message) : Exception(message)
{
    public const int InvalidParams = -32602;
    public const int MethodNotFound = -32601;
    public const int InternalError = -32603;
    public const int ToolError = -32000;

    public int Code { get; } = code;
}

/// <summary>
/// JSON-RPC 2.0 over any message transport: requests both ways (async handlers, so one that waits for
/// the user doesn't block the rest), notifications, and responses matched by id.
/// </summary>
public sealed class JsonRpcPeer
{
    private readonly Func<string, Task> _send;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly Dictionary<string, Func<JsonNode?, CancellationToken, Task<JsonNode?>>> _requests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action<JsonNode?>> _notifications = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();
    private long _nextId;

    /// <param name="send">Writes one message (a JSON text) to the other side.</param>
    public JsonRpcPeer(Func<string, Task> send) => _send = send;

    public void OnRequest(string method, Func<JsonNode?, CancellationToken, Task<JsonNode?>> handler) => _requests[method] = handler;

    public void OnNotification(string method, Action<JsonNode?> handler) => _notifications[method] = handler;

    /// <summary>Called for requests no handler matched (MCP's tools/call dispatch lives elsewhere); null answers "method not found".</summary>
    public Func<string, JsonNode?, CancellationToken, Task<JsonNode?>>? Fallback { get; set; }

    public async Task<JsonNode?> RequestAsync(string method, JsonNode? parameters, CancellationToken cancellationToken = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null)
        {
            message["params"] = parameters;
        }

        await _send(message.ToJsonString());
        await using var registration = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(id, out var cancelled))
            {
                _ = Notify("$/cancelRequest", new JsonObject { ["id"] = id });
                cancelled.TrySetCanceled(cancellationToken);
            }
        });
        return await completion.Task;
    }

    public Task Notify(string method, JsonNode? parameters)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null)
        {
            message["params"] = parameters;
        }

        return _send(message.ToJsonString());
    }

    /// <summary>Handles one incoming message. Requests run in the background; their answers are sent when ready.</summary>
    public void Receive(string text)
    {
        JsonNode? message;
        try
        {
            message = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return;
        }

        if (message is not JsonObject obj)
        {
            return;
        }

        var method = obj["method"]?.GetValue<string>();
        var hasId = obj.TryGetPropertyValue("id", out var id) && id is not null;
        var parameters = obj["params"]?.DeepClone();
        if (method is not null && hasId)
        {
            _ = AnswerAsync(id!.DeepClone(), method, parameters);
        }
        else if (method == "$/cancelRequest")
        {
            if (parameters?["id"] is { } cancelled && _running.TryGetValue(cancelled.ToJsonString(), out var running))
            {
                running.Cancel();
            }
        }
        else if (method is not null)
        {
            if (_notifications.TryGetValue(method, out var handler))
            {
                handler(parameters);
            }
        }
        else if (hasId && id is JsonValue value && value.TryGetValue<long>(out var number) && _pending.TryRemove(number, out var completion))
        {
            if (obj["error"] is JsonObject error)
            {
                completion.TrySetException(new RpcException(error["code"]?.GetValue<int>() ?? 0, error["message"]?.GetValue<string>() ?? "Error"));
            }
            else
            {
                completion.TrySetResult(obj["result"]?.DeepClone());
            }
        }
    }

    /// <summary>The other side went away: everything waiting on it fails, everything it asked for stops.</summary>
    public void Close()
    {
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out var completion))
            {
                completion.TrySetException(new IOException("The connection closed."));
            }
        }

        foreach (var running in _running.Values)
        {
            running.Cancel();
        }
    }

    private async Task AnswerAsync(JsonNode id, string method, JsonNode? parameters)
    {
        var key = id.ToJsonString();
        using var cancellation = new CancellationTokenSource();
        _running[key] = cancellation;
        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
        try
        {
            JsonNode? result;
            if (_requests.TryGetValue(method, out var handler))
            {
                result = await handler(parameters, cancellation.Token);
            }
            else if (Fallback is { } fallback)
            {
                result = await fallback(method, parameters, cancellation.Token);
            }
            else
            {
                throw new RpcException(RpcException.MethodNotFound, $"Method not found: {method}");
            }

            response["result"] = result;
        }
        catch (RpcException exception)
        {
            response["error"] = new JsonObject { ["code"] = exception.Code, ["message"] = exception.Message };
        }
        catch (OperationCanceledException)
        {
            response["error"] = new JsonObject { ["code"] = -32800, ["message"] = "Cancelled" };
        }
        catch (Exception exception)
        {
            response["error"] = new JsonObject { ["code"] = RpcException.InternalError, ["message"] = exception.Message };
        }
        finally
        {
            _running.TryRemove(key, out _);
        }

        try
        {
            await _send(response.ToJsonString());
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or System.Net.WebSockets.WebSocketException)
        {
            // the other side is gone
        }
    }
}

/// <summary>Messages framed with <c>Content-Length</c> headers (LSP-style), as Coder speaks on stdio.</summary>
public sealed class ContentLengthStream(Stream input, Stream output)
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task WriteAsync(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n");
        await _writeLock.WaitAsync();
        try
        {
            await output.WriteAsync(header);
            await output.WriteAsync(body);
            await output.FlushAsync();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>The next message, or null at the end of the stream.</summary>
    public async Task<string?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var length = -1;
        while (true)
        {
            var line = await ReadLineAsync(cancellationToken);
            if (line is null)
            {
                return null;
            }

            if (line.Length == 0)
            {
                break;
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                length = int.Parse(line[(colon + 1)..].Trim(), CultureInfo.InvariantCulture);
            }
        }

        if (length < 0)
        {
            throw new InvalidDataException("A message without Content-Length.");
        }

        var body = new byte[length];
        await input.ReadExactlyAsync(body, cancellationToken);
        return Encoding.UTF8.GetString(body);
    }

    private async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            if (await input.ReadAsync(one, cancellationToken) == 0)
            {
                return line.Length == 0 ? null : line.ToString();
            }

            if (one[0] == '\n')
            {
                return line.ToString().TrimEnd('\r');
            }

            line.Append((char)one[0]);
        }
    }
}
