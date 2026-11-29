using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coder.Extensions.AgentBridge;

/// <summary>A running agent program: JSON-RPC lines in and out.</summary>
public interface IAgentProcess : IAsyncDisposable
{
    Task WriteLineAsync(string line);

    /// <summary>Its output, line by line, until it ends.</summary>
    IAsyncEnumerable<string> ReadLinesAsync();

    /// <summary>The last of what it wrote to stderr.</summary>
    string ErrorOutput { get; }
}

/// <summary>
/// Sits between Coder and an agent that speaks ACP itself, passing every message through, and smoothing the
/// differences: an agent that offers its modes and models only as session config options (<c>configOptions</c>)
/// gets them as ACP <c>modes</c> and <c>models</c> too (which Coder's pickers show), and choosing one becomes
/// <c>session/set_config_option</c>; an error asking to sign in says how. Without the agent's program installed,
/// chats still open and say how to install it.
/// </summary>
public sealed class AcpBridge(AgentCli cli, Func<string, Task> toClient, IAgentProcess? agent)
{
    public const int AuthRequired = -32000;

    /// <summary>Client requests whose answers need a look: id → (method, session id when the request names one).</summary>
    private readonly ConcurrentDictionary<string, (string Method, string? SessionId)> _pending = new();

    /// <summary>Sessions whose modes or models come from config options: which option each is.</summary>
    private readonly ConcurrentDictionary<string, Options> _sessions = new();

    /// <summary>The model each session uses, as far as the bridge saw.</summary>
    private readonly ConcurrentDictionary<string, string?> _models = new();

    /// <summary>A message from Coder, on its way to the agent (or answered here without one).</summary>
    public async Task FromClientAsync(string line)
    {
        var message = Parse(line);
        var method = message?["method"]?.GetValue<string>();
        var id = message?["id"];
        if (agent is null)
        {
            if (method is not null && id is not null)
            {
                await AnswerWithoutAgentAsync(id, method, message!["params"]);
            }

            return;
        }

        if (message is not null && method is not null && id is not null)
        {
            var sessionId = message["params"]?["sessionId"]?.GetValue<string>();
            switch (method)
            {
                case "session/prompt" when cli.NeedsSignIn?.Invoke(sessionId is null ? null : _models.GetValueOrDefault(sessionId)) == true:
                    await toClient(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = AuthRequired, ["message"] = SignInHelp } }.ToJsonString());
                    return;
                case "session/new" or "session/load" or "session/prompt":
                    _pending[id.ToJsonString()] = (method, sessionId);
                    break;
                case "session/set_mode" when sessionId is not null && _sessions.TryGetValue(sessionId, out var options) && options.Mode is { } modeOption:
                    message["method"] = "session/set_config_option";
                    message["params"] = new JsonObject { ["sessionId"] = sessionId, ["configId"] = modeOption, ["value"] = message["params"]?["modeId"]?.DeepClone() };
                    break;
                case "session/set_model" when sessionId is not null && _sessions.TryGetValue(sessionId, out var options) && options.Model is { } modelOption:
                    message["method"] = "session/set_config_option";
                    message["params"] = new JsonObject { ["sessionId"] = sessionId, ["configId"] = modelOption, ["value"] = message["params"]?["modelId"]?.DeepClone() };
                    _models[sessionId] = message["params"]?["value"]?.GetValue<string>();
                    break;
                case "session/set_model" when sessionId is not null:
                    _models[sessionId] = message["params"]?["modelId"]?.GetValue<string>();
                    break;
            }

            line = message.ToJsonString();
        }

        await agent.WriteLineAsync(line);
    }

    /// <summary>A message from the agent, on its way to Coder.</summary>
    public async Task FromAgentAsync(string line)
    {
        var message = Parse(line);
        if (message is null)
        {
            await toClient(line);
            return;
        }

        string? extra = null;
        if (message["method"] is null && message["id"] is { } id && _pending.TryRemove(id.ToJsonString(), out var request))
        {
            if (message["result"] is JsonObject result && request.Method is "session/new" or "session/load"
                && (result["sessionId"]?.GetValue<string>() ?? request.SessionId) is { } sessionId)
            {
                Adapt(sessionId, result);
            }
            else if (message["error"] is JsonObject error && IsSignInError(error))
            {
                error["code"] = AuthRequired;
                error["message"] = $"{error["message"]?.GetValue<string>()?.TrimEnd('.')}. {SignInHelp}".TrimStart('.', ' ');
            }
        }
        else if (message["method"]?.GetValue<string>() == "session/update"
                 && message["params"]?["update"] is JsonObject update && update["sessionUpdate"]?.GetValue<string>() == "config_option_update"
                 && message["params"]?["sessionId"]?.GetValue<string>() is { } updated
                 && _sessions.TryGetValue(updated, out var options) && options.Mode is { } modeOption
                 && (update["configOptions"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(o => o["id"]?.GetValue<string>() == modeOption)?["currentValue"]?.GetValue<string>() is { } mode)
        {
            // The mode changed on the agent's side (a plan was approved…): Coder's mode button follows.
            extra = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/update",
                ["params"] = new JsonObject { ["sessionId"] = updated, ["update"] = new JsonObject { ["sessionUpdate"] = "current_mode_update", ["currentModeId"] = mode } },
            }.ToJsonString();
        }

        await toClient(message.ToJsonString());
        if (extra is not null)
        {
            await toClient(extra);
        }
    }

    /// <summary>Passes everything the agent writes on to Coder until it ends, then fails what Coder still waits for.</summary>
    public async Task ForwardAgentOutputAsync()
    {
        if (agent is null)
        {
            return;
        }

        try
        {
            await foreach (var line in agent.ReadLinesAsync())
            {
                if (line.Trim().Length > 0)
                {
                    await FromAgentAsync(line);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            Console.Error.WriteLine($"{cli.Name}'s output broke: {exception.Message}");
        }

        await AgentStoppedAsync();
    }

    /// <summary>The agent stopped: what Coder still waits for fails with what it said.</summary>
    public async Task AgentStoppedAsync()
    {
        var errors = agent?.ErrorOutput.Trim() ?? string.Empty;
        var text = errors.Length > 0 ? $"{cli.Name} stopped: {(errors.Length > 600 ? "…" + errors[^600..] : errors)}" : $"{cli.Name} stopped.";
        foreach (var id in _pending.Keys)
        {
            if (_pending.TryRemove(id, out _))
            {
                await toClient(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id), ["error"] = new JsonObject { ["code"] = -32603, ["message"] = text } }.ToJsonString());
            }
        }
    }

    public string SignInHelp => $"Sign in to {cli.Name} first: {cli.SignIn} Then send your message again.";

    public string InstallHelp =>
        $"{cli.Name} isn't installed. Run \"{cli.Name}: Open in Terminal\" from the command palette (Ctrl+Shift+P) and choose Install, or run \"{cli.InstallCommand}\" in a terminal (it needs Node.js); then send your message again.";

    private static bool IsSignInError(JsonObject error)
    {
        var text = error["message"]?.GetValue<string>() ?? string.Empty;
        return error["code"]?.GetValue<int>() == AuthRequired
               || text.Contains("auth", StringComparison.OrdinalIgnoreCase) && (text.Contains("required", StringComparison.OrdinalIgnoreCase) || text.Contains("not", StringComparison.OrdinalIgnoreCase))
               || text.Contains("log in", StringComparison.OrdinalIgnoreCase) || text.Contains("login", StringComparison.OrdinalIgnoreCase)
               || text.Contains("sign in", StringComparison.OrdinalIgnoreCase) || text.Contains("401", StringComparison.Ordinal);
    }

    /// <summary>Gives a session's answer <c>modes</c> and <c>models</c> from its config options, when it has none of its own.</summary>
    internal void Adapt(string sessionId, JsonObject result)
    {
        // An agent may list one choice twice (Copilot lists "auto" twice): Coder's pickers show each once.
        Distinct(result["models"]?["availableModels"] as JsonArray, "modelId");
        Distinct(result["modes"]?["availableModes"] as JsonArray, "id");
        if (result["models"]?["currentModelId"]?.GetValue<string>() is { } current)
        {
            _models[sessionId] = current;
        }

        var configOptions = (result["configOptions"] as JsonArray ?? []).OfType<JsonObject>().Where(o => o["type"]?.GetValue<string>() is null or "select").ToList();
        JsonObject? Find(string category) => configOptions.FirstOrDefault(o => o["category"]?.GetValue<string>() == category)
                                             ?? configOptions.FirstOrDefault(o => o["id"]?.GetValue<string>() == category);
        string? mode = null, model = null;
        if (result["modes"] is null && Find("mode") is { } modeOption && Choices(modeOption) is { Count: > 0 } modes)
        {
            mode = modeOption["id"]!.GetValue<string>();
            result["modes"] = new JsonObject
            {
                ["currentModeId"] = modeOption["currentValue"]?.DeepClone() ?? modes[0].Value,
                ["availableModes"] = new JsonArray([.. modes.Select(m => (JsonNode)new JsonObject { ["id"] = m.Value, ["name"] = m.Name, ["description"] = m.Description })]),
            };
        }

        if (result["models"] is null && Find("model") is { } modelOption && Choices(modelOption) is { Count: > 0 } models)
        {
            model = modelOption["id"]!.GetValue<string>();
            result["models"] = new JsonObject
            {
                ["currentModelId"] = modelOption["currentValue"]?.DeepClone() ?? models[0].Value,
                ["availableModels"] = new JsonArray([.. models.Select(m => (JsonNode)new JsonObject { ["modelId"] = m.Value, ["name"] = m.Name, ["description"] = m.Description })]),
            };
        }

        if (result["models"]?["currentModelId"]?.GetValue<string>() is { } chosen)
        {
            _models[sessionId] = chosen;
        }

        if (mode is not null || model is not null)
        {
            _sessions[sessionId] = new Options(mode, model);
        }
    }

    /// <summary>Removes the later entries of a list whose <paramref name="key"/> came before.</summary>
    private static void Distinct(JsonArray? list, string key)
    {
        if (list is null)
        {
            return;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < list.Count; index++)
        {
            if ((list[index] as JsonObject)?[key] is JsonValue value && value.TryGetValue<string>(out var id) && !seen.Add(id))
            {
                list.RemoveAt(index--);
            }
        }
    }

    /// <summary>A select option's choices, groups flattened.</summary>
    private static List<(string Value, string Name, string? Description)> Choices(JsonObject option)
    {
        var choices = new List<(string, string, string?)>();
        void Add(JsonArray? list)
        {
            foreach (var choice in (list ?? []).OfType<JsonObject>())
            {
                if (choice["options"] is JsonArray group)
                {
                    Add(group);
                }
                else if (choice["value"]?.GetValue<string>() is { } value && choices.All(c => c.Item1 != value))
                {
                    choices.Add((value, choice["name"]?.GetValue<string>() ?? value, choice["description"]?.GetValue<string>()));
                }
            }
        }

        Add(option["options"] as JsonArray);
        return choices;
    }

    /// <summary>Without the agent's program: chats open, and sending says how to install it.</summary>
    private async Task AnswerWithoutAgentAsync(JsonNode id, string method, JsonNode? parameters)
    {
        JsonNode? result = null;
        JsonObject? error = null;
        switch (method)
        {
            case "initialize":
                result = new JsonObject
                {
                    ["protocolVersion"] = 1,
                    ["agentCapabilities"] = new JsonObject { ["loadSession"] = true, ["promptCapabilities"] = new JsonObject { ["image"] = true, ["embeddedContext"] = true } },
                    ["agentInfo"] = new JsonObject { ["name"] = cli.Command, ["title"] = cli.Name, ["version"] = "0" },
                    ["authMethods"] = new JsonArray(),
                };
                break;
            case "session/new":
                result = new JsonObject { ["sessionId"] = Guid.NewGuid().ToString() };
                break;
            case "session/load" or "session/set_mode" or "session/set_model" or "session/set_config_option":
                result = new JsonObject();
                break;
            default:
                error = new JsonObject { ["code"] = -32603, ["message"] = InstallHelp };
                break;
        }

        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
        if (error is not null)
        {
            response["error"] = error;
        }
        else
        {
            response["result"] = result;
        }

        await toClient(response.ToJsonString());
    }

    private static JsonObject? Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Options(string? Mode, string? Model);
}

/// <summary>A real agent process, its stdio redirected (UTF-8).</summary>
public sealed class AgentProcess : IAgentProcess
{
    private readonly Process _process;
    private readonly StringBuilder _errors = new();
    private readonly SemaphoreSlim _writing = new(1, 1);

    private AgentProcess(Process process)
    {
        _process = process;
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            lock (_errors)
            {
                _errors.AppendLine(e.Data);
                if (_errors.Length > 8000)
                {
                    _errors.Remove(0, _errors.Length - 8000);
                }
            }
        };
        process.BeginErrorReadLine();
    }

    public string ErrorOutput
    {
        get
        {
            lock (_errors)
            {
                return _errors.ToString();
            }
        }
    }

    public static IAgentProcess Start(string program, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return new AgentProcess(Process.Start(info) ?? throw new InvalidOperationException($"{program} didn't start."));
    }

    public async Task WriteLineAsync(string line)
    {
        await _writing.WaitAsync();
        try
        {
            await _process.StandardInput.WriteLineAsync(line);
            await _process.StandardInput.FlushAsync();
        }
        finally
        {
            _writing.Release();
        }
    }

    public async IAsyncEnumerable<string> ReadLinesAsync()
    {
        while (await _process.StandardOutput.ReadLineAsync() is { } line)
        {
            yield return line;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _process.StandardInput.Close();
            if (!_process.WaitForExit(2000))
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            // already gone
        }

        await Task.CompletedTask;
        _process.Dispose();
    }
}
