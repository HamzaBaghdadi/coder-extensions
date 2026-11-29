using System.Text.Json.Nodes;
using System.Threading.Channels;
using Coder.Extensions.AgentBridge;

namespace Coder.Extensions.AgentBridge.Tests;

/// <summary>
/// An agent program in memory: it records what the bridge writes to it, and answers each request with what
/// <see cref="Respond"/> returns (any lines: notifications first, then the answer). No process, no network.
/// </summary>
public sealed class FakeAgent : IAgentProcess
{
    private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
    private readonly List<JsonObject> _received = [];

    /// <summary>The lines the agent writes for a message it receives; by default, an empty result for each request.</summary>
    public Func<JsonObject, IEnumerable<JsonObject>> Respond { get; set; } = message =>
        message["id"] is { } id && message["method"] is not null ? [Result(id, new JsonObject())] : [];

    public string ErrorOutput { get; set; } = string.Empty;

    /// <summary>Everything the agent received, in order.</summary>
    public IReadOnlyList<JsonObject> Received
    {
        get
        {
            lock (_received)
            {
                return [.. _received];
            }
        }
    }

    public async Task WriteLineAsync(string line)
    {
        var message = (JsonObject)JsonNode.Parse(line)!;
        lock (_received)
        {
            _received.Add(message);
        }

        foreach (var reply in Respond(message))
        {
            await _output.Writer.WriteAsync(reply.ToJsonString());
        }
    }

    /// <summary>Writes a line of its own (a notification, or a request to the client).</summary>
    public ValueTask SendAsync(JsonObject message) => _output.Writer.WriteAsync(message.ToJsonString());

    /// <summary>The agent ends (crashes, or quits).</summary>
    public void Stop() => _output.Writer.TryComplete();

    public IAsyncEnumerable<string> ReadLinesAsync() => _output.Reader.ReadAllAsync();

    public ValueTask DisposeAsync()
    {
        Stop();
        return ValueTask.CompletedTask;
    }

    public static JsonObject Result(JsonNode id, JsonNode result) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };

    public static JsonObject Error(JsonNode id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    public static JsonObject Update(string sessionId, JsonObject update) =>
        new() { ["jsonrpc"] = "2.0", ["method"] = "session/update", ["params"] = new JsonObject { ["sessionId"] = sessionId, ["update"] = update } };
}

/// <summary>
/// Coder's side of a bridge: sends ACP lines the way Coder does and collects what comes back, with the bridge
/// pumping the agent's output on its own task as the program does.
/// </summary>
public sealed class FakeClient : IAsyncDisposable
{
    private readonly Channel<JsonObject> _incoming = Channel.CreateUnbounded<JsonObject>();
    private readonly List<JsonObject> _all = [];
    private readonly Task _pump;
    private int _nextId;

    public FakeClient(AgentCli cli, FakeAgent? agent)
    {
        Agent = agent;
        Bridge = new AcpBridge(cli, line =>
        {
            var message = (JsonObject)JsonNode.Parse(line)!;
            lock (_all)
            {
                _all.Add(message);
            }

            return _incoming.Writer.WriteAsync(message).AsTask();
        }, agent);
        _pump = Task.Run(Bridge.ForwardAgentOutputAsync);
    }

    public AcpBridge Bridge { get; }

    public FakeAgent? Agent { get; }

    /// <summary>Everything Coder received so far.</summary>
    public IReadOnlyList<JsonObject> All
    {
        get
        {
            lock (_all)
            {
                return [.. _all];
            }
        }
    }

    /// <summary>Sends a request and waits for its answer (notifications before it stay in <see cref="All"/>).</summary>
    public async Task<JsonObject> RequestAsync(string method, JsonObject? parameters = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        await Bridge.FromClientAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters ?? [] }.ToJsonString());
        return await NextAsync(m => m["method"] is null && m["id"]?.GetValue<int>() == id);
    }

    public Task NotifyAsync(string method, JsonObject parameters) =>
        Bridge.FromClientAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters }.ToJsonString());

    /// <summary>The next message Coder receives that matches (within a few seconds).</summary>
    public async Task<JsonObject> NextAsync(Func<JsonObject, bool> match)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            var message = await _incoming.Reader.ReadAsync(timeout.Token);
            if (match(message))
            {
                return message;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Agent?.Stop();
        await _pump;
    }
}
