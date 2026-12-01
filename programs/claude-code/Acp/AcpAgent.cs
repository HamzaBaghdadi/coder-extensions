using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace ClaudeCode.Acp;

/// <summary>How to start Claude Code for one turn.</summary>
public sealed record ClaudeLaunch(string Program, IReadOnlyList<string> Arguments, string WorkingDirectory);

/// <summary>A running <c>claude</c>: one user message in, stream-json lines out.</summary>
public interface IClaudeProcess : IAsyncDisposable
{
    Task WriteLineAsync(string line);

    /// <summary>No more input: Claude finishes the turn and exits.</summary>
    void CloseInput();

    IAsyncEnumerable<string> ReadLinesAsync(CancellationToken cancellationToken);

    Task WaitForExitAsync();

    /// <summary>The last of what it wrote to stderr (for error messages).</summary>
    string ErrorOutput { get; }

    void Kill();
}

/// <summary>
/// Claude Code as an Agent Client Protocol agent (<c>claude-code --acp</c>), for Coder Agent and any other ACP
/// client. Each prompt runs <c>claude -p</c> with stream-json in and out (the conversation continues with
/// <c>--resume</c>), turns its output into ACP updates, and asks the client before tools run (Claude's
/// <c>--permission-prompt-tool</c>, served by <see cref="PermissionServer"/>). Stop ends that run.
/// </summary>
public sealed class AcpAgent(JsonRpcPeer client, Func<string?> findClaude, Func<ClaudeLaunch, IClaudeProcess>? launch = null) : IAsyncDisposable
{
    public const int AuthRequired = -32000;
    private static readonly string Version = typeof(AcpAgent).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private readonly Func<ClaudeLaunch, IClaudeProcess> _launch = launch ?? ClaudeProcess.Start;
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    public void Register(TaskCompletionSource exit)
    {
        client.OnRequest("initialize", (_, _) => Task.FromResult<JsonNode?>(new JsonObject
        {
            ["protocolVersion"] = 1,
            ["agentCapabilities"] = new JsonObject
            {
                ["loadSession"] = true,
                ["promptCapabilities"] = new JsonObject { ["image"] = true, ["audio"] = false, ["embeddedContext"] = false },
            },
            ["agentInfo"] = new JsonObject { ["name"] = "claude-code", ["title"] = "Claude Code", ["version"] = Version },
            ["authMethods"] = new JsonArray(),
        }));
        client.OnRequest("session/new", (p, _) =>
        {
            var cwd = p?["cwd"]?.GetValue<string>() is { Length: > 0 } folder && Path.IsPathRooted(folder)
                ? folder
                : throw new RpcException(RpcException.InvalidParams, "session/new needs an absolute \"cwd\".");
            // The ACP session id is Claude's own session id (its first turn runs with --session-id), so a client
            // can continue it later with session/load, even after Coder restarts.
            var session = new Session(Guid.NewGuid().ToString(), cwd);
            lock (_sessions)
            {
                _sessions[session.Id] = session;
            }

            AnnounceCommands(session);
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["sessionId"] = session.Id,
                ["modes"] = ClaudeOptions.ModesJson(session.Mode),
                ["models"] = ClaudeOptions.ModelsJson(session.Model),
            });
        });
        client.OnRequest("session/load", (p, token) =>
        {
            var id = p?["sessionId"]?.GetValue<string>() is { } given && Guid.TryParse(given, out _)
                ? given
                : throw new RpcException(RpcException.InvalidParams, "session/load needs a session id from session/new.");
            var cwd = p?["cwd"]?.GetValue<string>() is { Length: > 0 } folder && Path.IsPathRooted(folder)
                ? folder
                : throw new RpcException(RpcException.InvalidParams, "session/load needs an absolute \"cwd\".");
            Session session;
            lock (_sessions)
            {
                if (!_sessions.TryGetValue(id, out session!))
                {
                    session = new Session(id, cwd) { ClaudeSessionId = id }; // the next turn resumes it
                    _sessions[id] = session;
                }
            }

            // No replay: Claude keeps the transcript, and Coder shows the chat it saved.
            AnnounceCommands(session);
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["modes"] = ClaudeOptions.ModesJson(session.Mode),
                ["models"] = ClaudeOptions.ModelsJson(session.Model),
            });
        });
        client.OnRequest("session/set_mode", (p, token) =>
        {
            var session = Find(p);
            var mode = p?["modeId"]?.GetValue<string>();
            session.Mode = ClaudeOptions.Modes.Any(m => m.Id == mode) ? mode! : throw new RpcException(RpcException.InvalidParams, $"Unknown mode {mode}.");
            return Task.FromResult<JsonNode?>(new JsonObject());
        });
        client.OnRequest("session/set_model", (p, token) =>
        {
            var session = Find(p);
            var model = p?["modelId"]?.GetValue<string>();
            session.Model = ClaudeOptions.Models.Any(m => m.Id == model) ? model! : throw new RpcException(RpcException.InvalidParams, $"Unknown model {model}.");
            return Task.FromResult<JsonNode?>(new JsonObject());
        });
        client.OnRequest("session/prompt", async (p, token) => await PromptAsync(Find(p), p?["prompt"] as JsonArray ?? [], token));
        client.OnNotification("session/cancel", p =>
        {
            if (p?["sessionId"]?.GetValue<string>() is { } id && TryFind(id) is { } session)
            {
                session.Cancel();
            }
        });
        client.OnNotification("exit", _ => exit.TrySetResult());
    }

    public async ValueTask DisposeAsync()
    {
        List<Session> sessions;
        lock (_sessions)
        {
            sessions = [.. _sessions.Values];
            _sessions.Clear();
        }

        foreach (var session in sessions)
        {
            await session.DisposeAsync();
        }
    }

    /// <summary>One turn: runs Claude on the prompt and reports what it does; answers with why it stopped.</summary>
    private async Task<JsonNode?> PromptAsync(Session session, JsonArray prompt, CancellationToken cancellationToken)
    {
        var claude = findClaude() ?? throw new RpcException(RpcException.InternalError,
            "Claude Code isn't installed. Run \"Claude Code: Open in Terminal\" from the command palette (Ctrl+Shift+P) and choose Install, then send your message again.");
        session.Permissions ??= new PermissionServer((arguments, token) => ApproveAsync(session, arguments, token));
        var (program, prefix) = ClaudeCli.Launch(claude);
        List<string> arguments =
        [
            .. prefix,
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
            "--mcp-config", session.McpConfigFile(), "--permission-prompt-tool", PermissionServer.QualifiedToolName,
        ];
        if (session.ClaudeSessionId is { } resume)
        {
            arguments.AddRange(["--resume", resume]);
        }
        else if (Guid.TryParse(session.Id, out _))
        {
            arguments.AddRange(["--session-id", session.Id]); // Claude's session takes the ACP session's id
        }

        if (session.Model != ClaudeOptions.Default)
        {
            arguments.AddRange(["--model", session.Model]);
        }

        if (session.Mode != ClaudeOptions.Default)
        {
            arguments.AddRange(["--permission-mode", session.Mode]);
        }

        var translator = new StreamTranslator(update => _ = client.Notify("session/update", new JsonObject { ["sessionId"] = session.Id, ["update"] = update }), session.WorkingDirectory);
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var process = _launch(new ClaudeLaunch(program, arguments, session.WorkingDirectory));
        session.Begin(process, turn, translator);
        try
        {
            await process.WriteLineAsync(UserMessage(prompt).ToJsonString());
            process.CloseInput();
            try
            {
                await foreach (var line in process.ReadLinesAsync(turn.Token))
                {
                    translator.Handle(line);
                }
            }
            catch (OperationCanceledException) when (session.IsCancelled)
            {
                // Stop: the process was ended
            }

            await process.WaitForExitAsync();
        }
        finally
        {
            session.ClaudeSessionId = translator.SessionId ?? session.ClaudeSessionId; // the next turn resumes it, even after Stop
            session.End();
            await ReportAfterTurnAsync(session, translator);
        }

        if (session.TakeCancelled())
        {
            return new JsonObject { ["stopReason"] = "cancelled" };
        }

        return new JsonObject { ["stopReason"] = StopReason(translator.Result, process.ErrorOutput) };
    }

    private IReadOnlyCollection<string>? _listedCommands;
    private IReadOnlyCollection<string>? _terminalCommands;

    /// <summary>
    /// Tells the client the commands it can offer, a moment after the session opens (after its answer): those
    /// Claude listed in its last turn, or before any turn a few that always work and the command and skill files.
    /// </summary>
    private void AnnounceCommands(Session session) => _ = Task.Run(async () =>
    {
        await Task.Delay(50);
        await NotifyCommandsAsync(session);
    });

    private Task NotifyCommandsAsync(Session session) =>
        client.Notify("session/update", new JsonObject
        {
            ["sessionId"] = session.Id,
            ["update"] = new JsonObject
            {
                ["sessionUpdate"] = "available_commands_update",
                ["availableCommands"] = ClaudeOptions.Commands(_listedCommands, _terminalCommands, session.WorkingDirectory),
            },
        });

    /// <summary>After a turn: Claude's commands when they changed, how full the context is and the cost so far, and the mode after a plan.</summary>
    private async Task ReportAfterTurnAsync(Session session, StreamTranslator translator)
    {
        static List<string>? Names(JsonNode? list) => list is JsonArray array
            ? [.. array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>()]
            : null;

        try
        {
            if (Names(translator.Init?["slash_commands"]) is { Count: > 0 } listed && (_listedCommands is null || !listed.SequenceEqual(_listedCommands)))
            {
                _listedCommands = listed;
                _terminalCommands = Names(translator.Init?["terminal_slash_commands"]);
                await NotifyCommandsAsync(session);
            }

            if (translator.Result?["total_cost_usd"] is JsonValue cost && cost.TryGetValue<decimal>(out var amount))
            {
                session.Cost += amount;
            }

            if (ClaudeOptions.Usage(translator.LastUsage, translator.LastModel, translator.Result) is var (used, size))
            {
                await client.Notify("session/update", new JsonObject
                {
                    ["sessionId"] = session.Id,
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "usage_update",
                        ["used"] = used,
                        ["size"] = size,
                        ["cost"] = new JsonObject { ["amount"] = session.Cost, ["currency"] = "USD" },
                    },
                });
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Log.Write($"Couldn't report after the turn: {exception.Message}");
        }
    }

    /// <summary>The plan was approved: the session leaves plan mode, so Claude can carry it out.</summary>
    private async Task LeavePlanModeAsync(Session session)
    {
        if (session.Mode != "plan")
        {
            return;
        }

        session.Mode = ClaudeOptions.Default;
        await client.Notify("session/update", new JsonObject
        {
            ["sessionId"] = session.Id,
            ["update"] = new JsonObject { ["sessionUpdate"] = "current_mode_update", ["currentModeId"] = session.Mode },
        });
    }

    /// <summary>The ACP stop reason for Claude's result; a failed run is an error with Claude's own words.</summary>
    internal static string StopReason(JsonObject? result, string errorOutput)
    {
        if (result is null)
        {
            var output = errorOutput.Trim();
            throw Failure(output.Length > 0 ? output : "Claude Code ended without an answer.");
        }

        var subtype = result["subtype"]?.GetValue<string>();
        if (result["is_error"]?.GetValue<bool>() != true && subtype is null or "success")
        {
            return "end_turn";
        }

        if (subtype == "error_max_turns")
        {
            return "max_turn_requests";
        }

        var message = result["result"]?.GetValue<string>()
                      ?? string.Join("; ", (result["errors"] as JsonArray ?? []).Select(e => e is JsonValue v && v.TryGetValue<string>(out var s) ? s : e?.ToJsonString()))
                      ?? string.Empty;
        throw Failure(message.Length > 0 ? message : $"Claude Code stopped ({subtype}).");
    }

    private static RpcException Failure(string message)
    {
        var signIn = message.Contains("log in", StringComparison.OrdinalIgnoreCase) || message.Contains("logged in", StringComparison.OrdinalIgnoreCase)
                     || message.Contains("/login", StringComparison.OrdinalIgnoreCase) || message.Contains("authenticate", StringComparison.OrdinalIgnoreCase);
        return signIn
            ? new RpcException(AuthRequired, $"{message} Run \"Claude Code: Open in Terminal\" (or \"claude\" in any terminal) once to sign in.")
            : new RpcException(RpcException.InternalError, message);
    }

    /// <summary>
    /// Claude asks before a tool runs: forwarded to the client as a permission request on that tool call (with the
    /// file change for an edit). "Always allow" covers that tool for the rest of the session.
    /// </summary>
    private async Task<JsonObject> ApproveAsync(Session session, JsonObject arguments, CancellationToken cancellationToken)
    {
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var name = Text(arguments["tool_name"]) ?? Text(arguments["toolName"]) ?? Text(arguments["name"]) ?? "tool";
        var input = (arguments["input"] ?? arguments["arguments"] ?? new JsonObject()).DeepClone();
        var allow = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = input.DeepClone() };
        if (session.AlwaysAllowed.Contains(name))
        {
            return allow;
        }

        if (session.Turn is not { } running)
        {
            return Deny("No turn is running.");
        }

        var (_, turn, translator) = running;

        // The tool call it's about: by id when Claude says, else the latest one with this name and input.
        var id = Text(arguments["tool_use_id"]) ?? Text(arguments["toolUseId"])
                 ?? translator.Tools.LastOrDefault(t => t.Value.Name == name && JsonNode.DeepEquals(t.Value.Input, input)).Key;
        var call = StreamTranslator.ToolCall(id ?? $"permission-{Guid.NewGuid():N}", name, input, session.WorkingDirectory);
        if (id is null || !translator.Tools.ContainsKey(id))
        {
            await client.Notify("session/update", new JsonObject { ["sessionId"] = session.Id, ["update"] = call.DeepClone() });
        }

        call.Remove("sessionUpdate");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, turn.Token);
        JsonNode? answer;
        try
        {
            answer = await client.RequestAsync("session/request_permission", new JsonObject
            {
                ["sessionId"] = session.Id,
                ["toolCall"] = call,
                ["options"] = new JsonArray(
                    new JsonObject { ["optionId"] = "allow", ["name"] = "Allow", ["kind"] = "allow_once" },
                    new JsonObject { ["optionId"] = "always", ["name"] = $"Always allow {name}", ["kind"] = "allow_always" },
                    new JsonObject { ["optionId"] = "reject", ["name"] = "Reject", ["kind"] = "reject_once" }),
            }, linked.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or RpcException)
        {
            return Deny("The turn was stopped.");
        }

        var outcome = answer?["outcome"];
        if (Text(outcome?["outcome"]) != "selected")
        {
            return Deny("The turn was stopped.");
        }

        switch (Text(outcome?["optionId"]))
        {
            case "always":
                session.AlwaysAllowed.Add(name);
                await LeaveAfterPlanAsync(name, session);
                return allow;
            case "allow":
                await LeaveAfterPlanAsync(name, session);
                return allow;
            default:
                return Deny("The user rejected this in Semi Coder.");
        }
    }

    private static JsonObject Deny(string message) => new() { ["behavior"] = "deny", ["message"] = message };

    /// <summary>An approved plan (<c>ExitPlanMode</c>) ends plan mode.</summary>
    private Task LeaveAfterPlanAsync(string tool, Session session) => tool == "ExitPlanMode" ? LeavePlanModeAsync(session) : Task.CompletedTask;

    /// <summary>The prompt as Claude's stream-json user message: text, and images as base64 blocks.</summary>
    internal static JsonObject UserMessage(JsonArray prompt)
    {
        var content = new JsonArray();
        foreach (var block in prompt.OfType<JsonObject>())
        {
            switch (block["type"]?.GetValue<string>())
            {
                case "text" when block["text"]?.GetValue<string>() is { } text:
                    content.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = text });
                    break;
                case "image" when block["data"]?.GetValue<string>() is { } data && block["mimeType"]?.GetValue<string>() is { } mediaType:
                    content.Add((JsonNode)new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = mediaType, ["data"] = data } });
                    break;
                case "resource_link" when block["uri"]?.GetValue<string>() is { } uri:
                    content.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = $"@{uri}" });
                    break;
            }
        }

        return new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = content },
            ["parent_tool_use_id"] = null,
        };
    }

    private Session Find(JsonNode? parameters) =>
        parameters?["sessionId"]?.GetValue<string>() is { } id && TryFind(id) is { } session
            ? session
            : throw new RpcException(RpcException.InvalidParams, "Unknown session.");

    private Session? TryFind(string id)
    {
        lock (_sessions)
        {
            return _sessions.GetValueOrDefault(id);
        }
    }

    /// <summary>One ACP session: Claude's own session id (for --resume), the running turn, tools always allowed.</summary>
    private sealed class Session(string id, string workingDirectory) : IAsyncDisposable
    {
        private readonly object _gate = new();
        private bool _cancelled;
        private string? _configFile;

        public string Id { get; } = id;

        public string WorkingDirectory { get; } = workingDirectory;

        public string? ClaudeSessionId { get; set; }

        /// <summary>The permission mode and model each turn runs with (<see cref="ClaudeOptions"/>).</summary>
        public string Mode { get; set; } = ClaudeOptions.Default;

        public string Model { get; set; } = ClaudeOptions.Default;

        /// <summary>What the session's turns cost so far, in US dollars.</summary>
        public decimal Cost { get; set; }

        public HashSet<string> AlwaysAllowed { get; } = new(StringComparer.Ordinal);

        public PermissionServer? Permissions { get; set; }

        public (IClaudeProcess Process, CancellationTokenSource Cancellation, StreamTranslator Translator)? Turn { get; private set; }

        public bool IsCancelled
        {
            get
            {
                lock (_gate)
                {
                    return _cancelled;
                }
            }
        }

        public void Begin(IClaudeProcess process, CancellationTokenSource cancellation, StreamTranslator translator)
        {
            lock (_gate)
            {
                _cancelled = false;
                Turn = (process, cancellation, translator);
            }
        }

        public void End()
        {
            lock (_gate)
            {
                Turn = null;
            }
        }

        /// <summary>Stop: ends the running Claude (the conversation resumes next turn).</summary>
        public void Cancel()
        {
            lock (_gate)
            {
                if (Turn is not { } running)
                {
                    return;
                }

                _cancelled = true;
                running.Cancellation.Cancel();
                running.Process.Kill();
            }
        }

        public bool TakeCancelled()
        {
            lock (_gate)
            {
                var cancelled = _cancelled;
                _cancelled = false;
                return cancelled;
            }
        }

        /// <summary>The <c>--mcp-config</c> file (a file, not a JSON argument: quoting through cmd.exe would break it).</summary>
        public string McpConfigFile()
        {
            if (_configFile is null)
            {
                _configFile = Path.Combine(Path.GetTempPath(), $"coder-claude-mcp-{Guid.NewGuid():N}.json");
                File.WriteAllText(_configFile, Permissions!.McpConfig);
            }

            return _configFile;
        }

        public async ValueTask DisposeAsync()
        {
            Cancel();
            if (Permissions is { } permissions)
            {
                await permissions.DisposeAsync();
            }

            if (_configFile is not null)
            {
                try
                {
                    File.Delete(_configFile);
                }
                catch (IOException)
                {
                    // gone already, or in use: the temp folder is cleaned eventually
                }
            }
        }
    }
}

/// <summary>A real <c>claude</c> process, its stdio redirected (UTF-8).</summary>
public sealed class ClaudeProcess : IClaudeProcess
{
    private readonly Process _process;
    private readonly StringBuilder _errors = new();

    private ClaudeProcess(Process process)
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

    public static IClaudeProcess Start(ClaudeLaunch launch)
    {
        var info = new ProcessStartInfo(launch.Program)
        {
            WorkingDirectory = launch.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in launch.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment.Remove("CLAUDE_CODE_SSE_PORT"); // this Claude talks to Coder through ACP, not the IDE integration
        return new ClaudeProcess(Process.Start(info) ?? throw new InvalidOperationException($"{launch.Program} didn't start."));
    }

    public Task WriteLineAsync(string line) => _process.StandardInput.WriteLineAsync(line);

    public void CloseInput() => _process.StandardInput.Close();

    public async IAsyncEnumerable<string> ReadLinesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (await _process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            yield return line;
        }
    }

    public Task WaitForExitAsync() => _process.WaitForExitAsync();

    public void Kill()
    {
        try
        {
            _process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // already gone
        }
    }

    public ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            Kill();
        }

        _process.Dispose();
        return ValueTask.CompletedTask;
    }
}
