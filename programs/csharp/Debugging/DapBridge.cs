using System.Text.Json;
using System.Text.Json.Nodes;

namespace CSharp.Debugging;

/// <summary>
/// Sits between Coder (a Debug Adapter Protocol client) and netcoredbg. Everything passes through, except
/// <c>launch</c>: a launch without a <c>program</c> is prepared first (build the project, find its output and launch
/// profile, see <see cref="LaunchResolver"/>), with the build's output in Coder's Debug Console. Coder's messages that
/// arrive meanwhile (breakpoints, <c>configurationDone</c>) wait, so netcoredbg sees them after the launch, in order.
/// </summary>
public sealed class DapBridge(Func<string, Task> toCoder, Func<string, Task> toDebugger, Func<JsonNode?, Func<string, Task>, Task<(JsonNode? Arguments, string? Problem)>> prepare)
{
    private readonly SemaphoreSlim _order = new(1, 1);
    private readonly List<string> _held = [];
    private bool _holding;

    /// <summary>Raised when Coder ends the session (<c>disconnect</c>) or the launch failed.</summary>
    public event EventHandler? Finished;

    public async Task FromCoderAsync(string text)
    {
        JsonObject? message;
        try
        {
            message = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }

        await _order.WaitAsync();
        try
        {
            if (_holding)
            {
                _held.Add(text);
                return;
            }

            if (message?["type"]?.GetValue<string>() == "request" && message["command"]?.GetValue<string>() == "launch"
                && message["arguments"]?["program"] is null)
            {
                _holding = true;
                _ = LaunchAsync(message);
                return;
            }
        }
        finally
        {
            _order.Release();
        }

        await toDebugger(text);
    }

    public Task FromDebuggerAsync(string text) => toCoder(text);

    private async Task LaunchAsync(JsonObject request)
    {
        var (arguments, problem) = await prepare(request["arguments"], OutputAsync);
        await _order.WaitAsync();
        try
        {
            if (arguments is null)
            {
                await toCoder(new JsonObject
                {
                    ["seq"] = 0,
                    ["type"] = "response",
                    ["request_seq"] = request["seq"]?.DeepClone(),
                    ["command"] = "launch",
                    ["success"] = false,
                    ["message"] = problem ?? "Couldn't start debugging.",
                }.ToJsonString());
                await toCoder(new JsonObject { ["seq"] = 0, ["type"] = "event", ["event"] = "terminated" }.ToJsonString());
                _held.Clear();
                _holding = false;
                Finished?.Invoke(this, EventArgs.Empty);
                return;
            }

            request["arguments"] = arguments;
            await toDebugger(request.ToJsonString());
            foreach (var held in _held)
            {
                await toDebugger(held);
            }

            _held.Clear();
            _holding = false;
        }
        finally
        {
            _order.Release();
        }
    }

    /// <summary>A line in Coder's Debug Console (the build's output, the download's progress).</summary>
    public Task OutputAsync(string text) =>
        toCoder(new JsonObject
        {
            ["seq"] = 0,
            ["type"] = "event",
            ["event"] = "output",
            ["body"] = new JsonObject { ["category"] = "console", ["output"] = text },
        }.ToJsonString());
}
