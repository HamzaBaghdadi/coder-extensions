using System.Text.Json.Nodes;

namespace Codex.Acp;

/// <summary>
/// Codex as an Agent Client Protocol agent (<c>coder-codex --acp</c>), for Coder's Codex chat tab and any other ACP
/// client. It runs one <c>codex app-server</c> (the JSON-RPC interface OpenAI's own editor extensions use): each ACP
/// session is a Codex thread, each prompt a turn. What Codex does streams back as ACP updates, and Codex's approval
/// requests become the client's permission cards. Stop interrupts the turn.
/// </summary>
public sealed class CodexAgent(JsonRpcPeer client, Func<string?> findCodex, Func<CodexLaunch, Action<JsonRpcPeer>, ICodexServer>? start = null) : IAsyncDisposable
{
    public const int AuthRequired = -32000;
    private static readonly string Version = typeof(CodexAgent).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    /// <summary>The notifications that belong to the running turn of a thread.</summary>
    private static readonly string[] TurnNotifications =
    [
        "item/agentMessage/delta", "item/reasoning/summaryTextDelta", "item/reasoning/textDelta", "item/reasoning/summaryPartAdded",
        "item/started", "item/completed", "turn/plan/updated", "error",
    ];

    private readonly Func<CodexLaunch, Action<JsonRpcPeer>, ICodexServer> _start = start ?? CodexProcess.Start;
    private readonly SemaphoreSlim _starting = new(1, 1);
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private ICodexServer? _server;
    private List<(string Id, string Name, string Description)>? _models;

    public void Register(TaskCompletionSource exit)
    {
        client.OnRequest("initialize", (_, _) => Task.FromResult<JsonNode?>(new JsonObject
        {
            ["protocolVersion"] = 1,
            ["agentCapabilities"] = new JsonObject
            {
                ["loadSession"] = true,
                ["promptCapabilities"] = new JsonObject { ["image"] = true, ["audio"] = false, ["embeddedContext"] = true },
            },
            ["agentInfo"] = new JsonObject { ["name"] = "codex", ["title"] = "Codex", ["version"] = Version },
            ["authMethods"] = new JsonArray(),
        }));
        client.OnRequest("session/new", async (p, token) => await NewSessionAsync(Cwd(p, "session/new"), token));
        client.OnRequest("session/load", async (p, token) =>
        {
            var id = p?["sessionId"]?.GetValue<string>() is { Length: > 0 } given ? given : throw new RpcException(RpcException.InvalidParams, "session/load needs a session id.");
            var cwd = Cwd(p, "session/load");
            var session = TryFind(id);
            if (session is null)
            {
                // The thread is resumed when its next turn starts, so loading a chat doesn't start Codex.
                session = new Session(id, cwd) { ThreadId = id };
                Add(session);
            }

            AnnounceCommands(session);
            return new JsonObject
            {
                ["modes"] = CodexOptions.ModesJson(session.Mode),
                ["models"] = CodexOptions.ModelsJson(session.Model, await ModelsIfRunningAsync(token)),
            };
        });
        client.OnRequest("session/set_mode", (p, _) =>
        {
            var session = Find(p);
            var mode = p?["modeId"]?.GetValue<string>();
            session.Mode = CodexOptions.Modes.Any(m => m.Id == mode) ? mode! : throw new RpcException(RpcException.InvalidParams, $"Unknown mode {mode}.");
            return Task.FromResult<JsonNode?>(new JsonObject());
        });
        client.OnRequest("session/set_model", (p, _) =>
        {
            var session = Find(p);
            var model = p?["modelId"]?.GetValue<string>();
            var known = model == CodexOptions.Default || model is { Length: > 0 } && (_models is null || _models.Any(m => m.Id == model));
            session.Model = known ? model! : throw new RpcException(RpcException.InvalidParams, $"Unknown model {model}.");
            return Task.FromResult<JsonNode?>(new JsonObject());
        });
        client.OnRequest("session/prompt", async (p, token) => await PromptAsync(Find(p), p?["prompt"] as JsonArray ?? [], token));
        client.OnNotification("session/cancel", p =>
        {
            if (p?["sessionId"]?.GetValue<string>() is { } id && TryFind(id) is { } session)
            {
                Cancel(session);
            }
        });
        client.OnNotification("exit", _ => exit.TrySetResult());
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is { } server)
        {
            _server = null;
            await server.DisposeAsync();
        }
    }

    // Sessions ------------------------------------------------------------------------------------------

    /// <summary>
    /// A new chat is a new Codex thread, and the ACP session id is the thread's id, so the client can load the chat
    /// again later. Without Codex (not installed yet) the chat still opens; its thread starts with its first turn.
    /// </summary>
    private async Task<JsonNode?> NewSessionAsync(string cwd, CancellationToken cancellationToken)
    {
        Session session;
        ICodexServer? server = null;
        try
        {
            server = await ServerAsync(cancellationToken);
        }
        catch (RpcException exception)
        {
            Log.Write($"Codex isn't available yet: {exception.Message}");
        }

        if (server is not null)
        {
            var mode = CodexOptions.FindMode(CodexOptions.AgentMode);
            var started = await server.Rpc.RequestAsync("thread/start", ThreadOptions(cwd, mode), cancellationToken);
            var threadId = started?["thread"]?["id"]?.GetValue<string>() ?? throw new RpcException(RpcException.InternalError, "Codex didn't start a thread.");
            session = new Session(threadId, cwd) { ThreadId = threadId, Server = server };
        }
        else
        {
            session = new Session(Guid.NewGuid().ToString(), cwd);
        }

        Add(session);
        AnnounceCommands(session);
        return new JsonObject
        {
            ["sessionId"] = session.Id,
            ["modes"] = CodexOptions.ModesJson(session.Mode),
            ["models"] = CodexOptions.ModelsJson(session.Model, server is null ? [] : await ModelsAsync(server, cancellationToken)),
        };
    }

    private static JsonObject ThreadOptions(string cwd, CodexOptions.Mode mode) => new()
    {
        ["cwd"] = cwd,
        ["approvalPolicy"] = mode.Approval,
        ["sandbox"] = mode.Sandbox,
    };

    /// <summary>Makes sure the session's thread is open on the running server: started, or resumed after a restart or a load.</summary>
    private async Task AttachAsync(Session session, ICodexServer server, CancellationToken cancellationToken)
    {
        if (session.Server == server && session.ThreadId is not null)
        {
            return;
        }

        var mode = CodexOptions.FindMode(session.Mode);
        if (session.ThreadId is { } threadId)
        {
            try
            {
                var resume = ThreadOptions(session.WorkingDirectory, mode);
                resume["threadId"] = threadId;
                resume["excludeTurns"] = true;
                await server.Rpc.RequestAsync("thread/resume", resume, cancellationToken);
                session.Server = server;
                return;
            }
            catch (RpcException exception)
            {
                Log.Write($"Couldn't resume thread {threadId}: {exception.Message}");
                await Notify(session, TurnTranslator.Chunk("agent_message_chunk", "_Codex no longer has this chat's history, so this continues in a new Codex session._\n\n"));
            }
        }

        var started = await server.Rpc.RequestAsync("thread/start", ThreadOptions(session.WorkingDirectory, mode), cancellationToken);
        var newThread = started?["thread"]?["id"]?.GetValue<string>() ?? throw new RpcException(RpcException.InternalError, "Codex didn't start a thread.");
        lock (_sessions)
        {
            if (session.ThreadId is { } old && old != session.Id)
            {
                _sessions.Remove(old);
            }

            session.ThreadId = newThread;
            _sessions[newThread] = session; // Codex's notifications name the thread
        }

        session.Server = server;
    }

    // The app server ----------------------------------------------------------------------------------------

    /// <summary>The running app server, started (and initialized) the first time it's needed, and again if it stopped.</summary>
    private async Task<ICodexServer> ServerAsync(CancellationToken cancellationToken)
    {
        await _starting.WaitAsync(cancellationToken);
        try
        {
            if (_server is { } running && !running.Exited.IsCompleted)
            {
                return running;
            }

            if (_server is { } stopped)
            {
                _server = null;
                await stopped.DisposeAsync();
            }

            var codex = findCodex() ?? throw new RpcException(RpcException.InternalError,
                $"Codex isn't installed. Run \"Codex: Open in Terminal\" from the command palette (Ctrl+Shift+P) and choose Install, or run \"{CodexCli.InstallCommand}\" in a terminal; then send your message again.");
            var (program, prefix) = CodexCli.Launch(codex);
            ICodexServer server;
            try
            {
                server = _start(new CodexLaunch(program, [.. prefix, "app-server"]), Configure);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                throw new RpcException(RpcException.InternalError, $"Codex didn't start: {exception.Message}");
            }

            try
            {
                await server.Rpc.RequestAsync("initialize", new JsonObject
                {
                    ["clientInfo"] = new JsonObject { ["name"] = "coder", ["title"] = "Semi Coder", ["version"] = Version },
                    ["capabilities"] = null,
                }, cancellationToken).WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
                await server.Rpc.Notify("initialized", null);
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or RpcException)
            {
                var errors = server.ErrorOutput.Trim();
                await server.DisposeAsync();
                throw new RpcException(RpcException.InternalError, $"Codex didn't start: {(errors.Length > 0 ? errors : exception.Message)}");
            }

            _server = server;
            _models = null;
            _ = server.Exited.ContinueWith(_ => Stopped(server), TaskScheduler.Default);
            return server;
        }
        finally
        {
            _starting.Release();
        }
    }

    /// <summary>The server stopped: running turns fail with what it said, and threads are resumed on the next one.</summary>
    private void Stopped(ICodexServer server)
    {
        var errors = server.ErrorOutput.Trim();
        var message = errors.Length > 0 ? $"Codex stopped: {Last(errors, 600)}" : "Codex stopped.";
        foreach (var session in Sessions().Where(s => s.Server == server))
        {
            session.Server = null;
            session.Turn?.Completion.TrySetException(Failure(message));
        }
    }

    private async Task<List<(string Id, string Name, string Description)>> ModelsAsync(ICodexServer server, CancellationToken cancellationToken)
    {
        if (_models is { } known)
        {
            return known;
        }

        try
        {
            return _models = CodexOptions.ParseModels(await server.Rpc.RequestAsync("model/list", new JsonObject(), cancellationToken));
        }
        catch (RpcException exception)
        {
            Log.Write($"Couldn't list Codex's models: {exception.Message}");
            return [];
        }
    }

    private async Task<List<(string Id, string Name, string Description)>> ModelsIfRunningAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await ModelsAsync(await ServerAsync(cancellationToken), cancellationToken);
        }
        catch (RpcException)
        {
            return [];
        }
    }

    /// <summary>What Codex says and asks, routed to the session whose thread it's about.</summary>
    private void Configure(JsonRpcPeer rpc)
    {
        foreach (var method in TurnNotifications)
        {
            rpc.OnNotification(method, p =>
            {
                if (p is JsonObject parameters && ForThread(p)?.Turn is { } turn)
                {
                    turn.Translator.Handle(method, parameters);
                }
            });
        }

        rpc.OnNotification("turn/started", p =>
        {
            if (ForThread(p) is { Turn: { } turn } session && p?["turn"]?["id"]?.GetValue<string>() is { } id)
            {
                if (turn.SetId(id))
                {
                    _ = InterruptAsync(session, turn); // Stop came before Codex said which turn it was
                }
            }
        });
        rpc.OnNotification("turn/completed", p =>
        {
            if (ForThread(p)?.Turn is { } turn && p?["turn"] is JsonObject finished)
            {
                turn.Completion.TrySetResult((JsonObject)finished.DeepClone());
            }
        });
        rpc.OnNotification("thread/compacted", p =>
        {
            if (ForThread(p)?.Turn is { IsCompaction: true } turn)
            {
                turn.Completion.TrySetResult(new JsonObject { ["status"] = "completed" });
            }
        });
        rpc.OnNotification("thread/tokenUsage/updated", p =>
        {
            if (ForThread(p) is { } session && Usage(p?["tokenUsage"]) is var (used, size))
            {
                _ = Notify(session, new JsonObject { ["sessionUpdate"] = "usage_update", ["used"] = used, ["size"] = size });
            }
        });

        rpc.OnRequest("item/commandExecution/requestApproval", (p, token) => ApproveAsync(p, fileChange: false, token));
        rpc.OnRequest("item/fileChange/requestApproval", (p, token) => ApproveAsync(p, fileChange: true, token));
        rpc.OnRequest("item/permissions/requestApproval", ApprovePermissionsAsync);
        rpc.OnRequest("item/tool/requestUserInput", (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["answers"] = new JsonObject() }));
        rpc.OnRequest("mcpServer/elicitation/request", (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["action"] = "decline", ["content"] = null, ["_meta"] = null }));
        rpc.OnRequest("execCommandApproval", (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["decision"] = "denied" }));
        rpc.OnRequest("applyPatchApproval", (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["decision"] = "denied" }));
    }

    /// <summary>How full the context is: the last request's tokens of the model's window.</summary>
    internal static (long Used, long Size)? Usage(JsonNode? usage)
    {
        static long Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;
        var used = Number(usage?["last"]?["totalTokens"]);
        var size = Number(usage?["modelContextWindow"]);
        return used > 0 && size > 0 ? (used, size) : null;
    }

    // Turns -------------------------------------------------------------------------------------------------

    /// <summary>One turn: Codex works on the prompt and reports what it does; answers with why it stopped.</summary>
    private async Task<JsonNode?> PromptAsync(Session session, JsonArray prompt, CancellationToken cancellationToken)
    {
        var server = await ServerAsync(cancellationToken);
        await EnsureSignedInAsync(server, cancellationToken);
        await AttachAsync(session, server, cancellationToken);
        var (method, parameters) = Request(session, prompt);

        var turn = new Turn(new TurnTranslator(update => _ = Notify(session, update), session.WorkingDirectory), method == "thread/compact/start");
        session.Turn = turn;
        try
        {
            JsonNode? answer;
            try
            {
                answer = await server.Rpc.RequestAsync(method, parameters, cancellationToken);
            }
            catch (RpcException exception)
            {
                throw Failure(exception.Message);
            }
            catch (IOException)
            {
                throw Failure(server.ErrorOutput.Trim() is { Length: > 0 } errors ? $"Codex stopped: {Last(errors, 600)}" : "Codex stopped.");
            }

            if (answer?["turn"]?["id"]?.GetValue<string>() is { } id && turn.SetId(id))
            {
                _ = InterruptAsync(session, turn);
            }

            await using var stop = cancellationToken.Register(() => Cancel(session));
            var finished = await turn.Completion.Task;
            return new JsonObject { ["stopReason"] = StopReason(finished, turn) };
        }
        finally
        {
            session.Turn = null;
            turn.Dispose();
        }
    }

    /// <summary>The ACP stop reason for how a turn ended; a failed turn is an error with Codex's own words.</summary>
    private static string StopReason(JsonObject finished, Turn turn)
    {
        switch (finished["status"]?.GetValue<string>())
        {
            case "interrupted":
                return "cancelled";
            case "failed":
                var message = finished["error"]?["message"]?.GetValue<string>() ?? turn.Translator.Error ?? "Codex couldn't finish this turn.";
                throw Failure(message);
            default:
                return turn.CancelRequested ? "cancelled" : "end_turn";
        }
    }

    /// <summary>Codex needs an account (ChatGPT or an API key) before it can answer; says how to sign in if there's none.</summary>
    private static async Task EnsureSignedInAsync(ICodexServer server, CancellationToken cancellationToken)
    {
        JsonNode? account;
        try
        {
            account = await server.Rpc.RequestAsync("account/read", new JsonObject(), cancellationToken);
        }
        catch (RpcException exception)
        {
            Log.Write($"Couldn't read the Codex account: {exception.Message}");
            return; // let the turn say what's wrong
        }

        if (account?["account"] is null && account?["requiresOpenaiAuth"]?.GetValue<bool>() == true)
        {
            throw new RpcException(AuthRequired, SignInHelp);
        }
    }

    private const string SignInHelp =
        "Sign in to Codex first: run \"Codex: Open in Terminal\" from the command palette (or \"codex login\" in any terminal) and sign in with ChatGPT or an API key, then send your message again.";

    /// <summary>
    /// The app-server request for a prompt: a turn with its text, images and files; or one of Codex's own commands
    /// (<c>/compact</c>, <c>/review</c>, <c>/init</c>), or a skill (<c>/name</c>).
    /// </summary>
    internal (string Method, JsonObject Parameters) Request(Session session, JsonArray prompt)
    {
        var threadId = session.ThreadId!;
        var input = Input(prompt);
        if (FirstText(prompt) is { } first && first.TrimStart() is ['/', ..] typed)
        {
            var space = typed.IndexOfAny([' ', '\n', '\t']);
            var name = space < 0 ? typed[1..] : typed[1..space];
            var rest = space < 0 ? string.Empty : typed[(space + 1)..].Trim();
            switch (name)
            {
                case "compact":
                    return ("thread/compact/start", new JsonObject { ["threadId"] = threadId });
                case "review":
                    return ("review/start", new JsonObject
                    {
                        ["threadId"] = threadId,
                        ["target"] = rest.Length == 0 ? new JsonObject { ["type"] = "uncommittedChanges" } : new JsonObject { ["type"] = "custom", ["instructions"] = rest },
                        ["delivery"] = "inline",
                    });
                case "init":
                    ReplaceFirstText(input, rest.Length == 0 ? CodexOptions.InitPrompt : $"{CodexOptions.InitPrompt}\n\n{rest}");
                    break;
                default:
                    if (session.Skills.FirstOrDefault(s => s.Name == name) is { Name.Length: > 0 } skill)
                    {
                        ReplaceFirstText(input, rest.Length == 0 ? $"Use the {skill.Name} skill." : rest);
                        input.Insert(0, new JsonObject { ["type"] = "skill", ["name"] = skill.Name, ["path"] = skill.Path });
                    }

                    break;
            }
        }

        var mode = CodexOptions.FindMode(session.Mode);
        var parameters = new JsonObject
        {
            ["threadId"] = threadId,
            ["input"] = input,
            ["approvalPolicy"] = mode.Approval,
            ["sandboxPolicy"] = CodexOptions.SandboxPolicy(mode.Sandbox),
        };
        if (session.Model != CodexOptions.Default)
        {
            parameters["model"] = session.Model;
        }

        return ("turn/start", parameters);
    }

    private static string? FirstText(JsonArray prompt) =>
        prompt.OfType<JsonObject>().FirstOrDefault(b => b["type"]?.GetValue<string>() == "text")?["text"]?.GetValue<string>();

    private static void ReplaceFirstText(JsonArray input, string text)
    {
        if (input.OfType<JsonObject>().FirstOrDefault(b => b["type"]?.GetValue<string>() == "text") is { } block)
        {
            block["text"] = text;
        }
    }

    /// <summary>The prompt as Codex's turn input: text; images as data URLs; files and embedded files as text.</summary>
    internal static JsonArray Input(JsonArray prompt)
    {
        static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text, ["text_elements"] = new JsonArray() };
        var input = new JsonArray();
        foreach (var block in prompt.OfType<JsonObject>())
        {
            switch (block["type"]?.GetValue<string>())
            {
                case "text" when block["text"]?.GetValue<string>() is { } text:
                    input.Add((JsonNode)Text(text));
                    break;
                case "image" when block["data"]?.GetValue<string>() is { } data && block["mimeType"]?.GetValue<string>() is { } mimeType:
                    input.Add((JsonNode)new JsonObject { ["type"] = "image", ["url"] = $"data:{mimeType};base64,{data}" });
                    break;
                case "resource_link" when block["uri"]?.GetValue<string>() is { } uri:
                    input.Add((JsonNode)Text($"@{PathOf(uri)}"));
                    break;
                case "resource" when block["resource"] is JsonObject resource && resource["uri"]?.GetValue<string>() is { } uri:
                    var contents = resource["text"]?.GetValue<string>();
                    input.Add((JsonNode)Text(contents is null ? $"@{PathOf(uri)}" : $"@{PathOf(uri)}:\n```\n{contents}\n```"));
                    break;
            }
        }

        return input;
    }

    private static string PathOf(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile ? parsed.LocalPath : uri;

    private void Cancel(Session session)
    {
        if (session.Turn is { } turn && turn.RequestCancel())
        {
            _ = InterruptAsync(session, turn);
        }
    }

    private async Task InterruptAsync(Session session, Turn turn)
    {
        if (session.Server is not { } server || turn.Id is not { } id || session.ThreadId is not { } threadId)
        {
            return;
        }

        try
        {
            await server.Rpc.RequestAsync("turn/interrupt", new JsonObject { ["threadId"] = threadId, ["turnId"] = id });
        }
        catch (Exception exception) when (exception is RpcException or IOException)
        {
            Log.Write($"Couldn't stop the turn: {exception.Message}");
            turn.Completion.TrySetResult(new JsonObject { ["status"] = "interrupted" });
        }
    }

    // Approvals ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Codex asks before it runs a command or changes files: forwarded to the client as a permission request on that
    /// tool call (with the change as a diff). "Always allow" lets Codex do the same for the rest of the session.
    /// </summary>
    private async Task<JsonNode?> ApproveAsync(JsonNode? parameters, bool fileChange, CancellationToken cancellationToken)
    {
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        JsonObject Decision(string decision) => new() { ["decision"] = decision };
        if (ForThread(parameters) is not { Turn: { } turn } session)
        {
            return Decision("decline");
        }

        var itemId = Text(parameters?["itemId"]) ?? $"approval-{Guid.NewGuid():N}";
        var item = turn.Translator.Item(itemId);
        if (item is null)
        {
            // Not reported yet: show the call now (the item that follows updates it).
            item = fileChange
                ? new JsonObject { ["type"] = "fileChange", ["id"] = itemId, ["changes"] = new JsonArray() }
                : new JsonObject { ["type"] = "commandExecution", ["id"] = itemId, ["command"] = Text(parameters?["command"]) ?? "command", ["cwd"] = Text(parameters?["cwd"]), ["commandActions"] = parameters?["commandActions"]?.DeepClone() };
            turn.Translator.Handle("item/started", new JsonObject { ["item"] = item });
        }

        var call = TurnTranslator.ToolCall(item, session.WorkingDirectory) ?? new JsonObject { ["toolCallId"] = itemId, ["title"] = fileChange ? "Edit files" : "Run a command" };
        call.Remove("sessionUpdate");
        call["status"] = "pending";
        if (Text(parameters?["reason"]) is { Length: > 0 } reason)
        {
            var content = call["content"] as JsonArray ?? [];
            content.Add((JsonNode)TurnTranslator.TextContent(reason));
            call["content"] = content;
        }

        var what = fileChange ? "these edits" : "this command";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, turn.Stop.Token);
        JsonNode? answer;
        try
        {
            answer = await client.RequestAsync("session/request_permission", new JsonObject
            {
                ["sessionId"] = session.Id,
                ["toolCall"] = call,
                ["options"] = new JsonArray(
                    new JsonObject { ["optionId"] = "allow", ["name"] = "Allow", ["kind"] = "allow_once" },
                    new JsonObject { ["optionId"] = "always", ["name"] = fileChange ? "Always allow edits" : "Always allow this command", ["kind"] = "allow_always" },
                    new JsonObject { ["optionId"] = "reject", ["name"] = "Reject", ["kind"] = "reject_once" }),
            }, linked.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or RpcException or IOException)
        {
            Log.Write($"No answer about {what}: {exception.Message}");
            return Decision("cancel");
        }

        if (Text(answer?["outcome"]?["outcome"]) != "selected")
        {
            return Decision("cancel");
        }

        return Decision(Text(answer?["outcome"]?["optionId"]) switch
        {
            "allow" => "accept",
            "always" => "acceptForSession",
            _ => "decline",
        });
    }

    /// <summary>Codex asks for more access (network, folders outside the sandbox) for this turn or the session.</summary>
    private async Task<JsonNode?> ApprovePermissionsAsync(JsonNode? parameters, CancellationToken cancellationToken)
    {
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var none = new JsonObject { ["permissions"] = new JsonObject(), ["scope"] = "turn" };
        if (ForThread(parameters) is not { Turn: { } turn } session)
        {
            return none;
        }

        var requested = new JsonObject();
        foreach (var key in new[] { "network", "fileSystem" })
        {
            if (parameters?["permissions"]?[key] is JsonObject value)
            {
                requested[key] = value.DeepClone();
            }
        }

        var reason = Text(parameters?["reason"]);
        var call = new JsonObject
        {
            ["toolCallId"] = Text(parameters?["itemId"]) ?? $"permissions-{Guid.NewGuid():N}",
            ["title"] = "Allow more access",
            ["kind"] = "other",
            ["status"] = "pending",
            ["rawInput"] = requested.DeepClone(),
            ["content"] = new JsonArray(TurnTranslator.TextContent(reason is { Length: > 0 } ? reason : $"Codex asks for more access: {requested.ToJsonString()}")),
        };
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, turn.Stop.Token);
        try
        {
            var answer = await client.RequestAsync("session/request_permission", new JsonObject
            {
                ["sessionId"] = session.Id,
                ["toolCall"] = call,
                ["options"] = new JsonArray(
                    new JsonObject { ["optionId"] = "allow", ["name"] = "Allow", ["kind"] = "allow_once" },
                    new JsonObject { ["optionId"] = "always", ["name"] = "Allow for this chat", ["kind"] = "allow_always" },
                    new JsonObject { ["optionId"] = "reject", ["name"] = "Reject", ["kind"] = "reject_once" }),
            }, linked.Token);
            return Text(answer?["outcome"]?["optionId"]) switch
            {
                "allow" when Text(answer?["outcome"]?["outcome"]) == "selected" => new JsonObject { ["permissions"] = requested, ["scope"] = "turn" },
                "always" when Text(answer?["outcome"]?["outcome"]) == "selected" => new JsonObject { ["permissions"] = requested, ["scope"] = "session" },
                _ => none,
            };
        }
        catch (Exception exception) when (exception is OperationCanceledException or RpcException or IOException)
        {
            return none;
        }
    }

    // Plumbing ----------------------------------------------------------------------------------------------

    /// <summary>Tells the client the commands it can offer, a moment after the session opens: Codex's own and the skills.</summary>
    private void AnnounceCommands(Session session) => _ = Task.Run(async () =>
    {
        await Task.Delay(50);
        try
        {
            if (_server is { Exited.IsCompleted: false } server)
            {
                var skills = await server.Rpc.RequestAsync("skills/list", new JsonObject { ["cwds"] = new JsonArray(session.WorkingDirectory) });
                session.Skills = CodexOptions.ParseSkills(skills);
            }
        }
        catch (Exception exception) when (exception is RpcException or IOException)
        {
            Log.Write($"Couldn't list Codex's skills: {exception.Message}");
        }

        await Notify(session, new JsonObject { ["sessionUpdate"] = "available_commands_update", ["availableCommands"] = CodexOptions.Commands(session.Skills) });
    });

    private async Task Notify(Session session, JsonObject update)
    {
        try
        {
            await client.Notify("session/update", new JsonObject { ["sessionId"] = session.Id, ["update"] = update });
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            Log.Write($"Couldn't send an update: {exception.Message}");
        }
    }

    private static RpcException Failure(string message)
    {
        var signIn = message.Contains("401", StringComparison.Ordinal) || message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
                     || message.Contains("log in", StringComparison.OrdinalIgnoreCase) || message.Contains("login", StringComparison.OrdinalIgnoreCase)
                     || message.Contains("sign in", StringComparison.OrdinalIgnoreCase);
        return signIn ? new RpcException(AuthRequired, $"{message} {SignInHelp}") : new RpcException(RpcException.InternalError, message);
    }

    private static string Last(string text, int length) => text.Length <= length ? text : "…" + text[^length..];

    private static string Cwd(JsonNode? parameters, string method) =>
        parameters?["cwd"]?.GetValue<string>() is { Length: > 0 } folder && Path.IsPathRooted(folder)
            ? folder
            : throw new RpcException(RpcException.InvalidParams, $"{method} needs an absolute \"cwd\".");

    private void Add(Session session)
    {
        lock (_sessions)
        {
            _sessions[session.Id] = session;
            if (session.ThreadId is { } threadId)
            {
                _sessions[threadId] = session;
            }
        }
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

    private Session? ForThread(JsonNode? parameters) =>
        parameters?["threadId"] is JsonValue value && value.TryGetValue<string>(out var threadId) ? TryFind(threadId) : null;

    private List<Session> Sessions()
    {
        lock (_sessions)
        {
            return [.. _sessions.Values.Distinct()];
        }
    }

    /// <summary>One ACP session: its Codex thread, the server it's open on, its mode and model, and the running turn.</summary>
    internal sealed class Session(string id, string workingDirectory)
    {
        public string Id { get; } = id;

        public string WorkingDirectory { get; } = workingDirectory;

        /// <summary>The Codex thread (the session id, unless the chat started before Codex was installed).</summary>
        public string? ThreadId { get; set; }

        public ICodexServer? Server { get; set; }

        public string Mode { get; set; } = CodexOptions.AgentMode;

        public string Model { get; set; } = CodexOptions.Default;

        public List<(string Name, string Description, string Path)> Skills { get; set; } = [];

        public Turn? Turn { get; set; }
    }

    /// <summary>A running turn: its id (once Codex says it), how it ended, and whether Stop was pressed.</summary>
    internal sealed class Turn(TurnTranslator translator, bool isCompaction) : IDisposable
    {
        private readonly object _gate = new();

        public TurnTranslator Translator { get; } = translator;

        public bool IsCompaction { get; } = isCompaction;

        public TaskCompletionSource<JsonObject> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Cancelled by Stop: ends the permission questions still open.</summary>
        public CancellationTokenSource Stop { get; } = new();

        public string? Id { get; private set; }

        public bool CancelRequested { get; private set; }

        /// <summary>Records the turn's id; true when Stop came first, so the turn should be interrupted now.</summary>
        public bool SetId(string id)
        {
            lock (_gate)
            {
                var first = Id is null;
                Id ??= id;
                return first && CancelRequested;
            }
        }

        /// <summary>Stop: true when the turn's id is known, so it can be interrupted now.</summary>
        public bool RequestCancel()
        {
            lock (_gate)
            {
                if (CancelRequested)
                {
                    return false;
                }

                CancelRequested = true;
                try
                {
                    Stop.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // the turn just ended
                }

                return Id is not null;
            }
        }

        public void Dispose() => Stop.Dispose();
    }
}
