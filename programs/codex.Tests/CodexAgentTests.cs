using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Codex.Acp;

namespace Codex.Tests;

/// <summary>
/// <c>coder-codex --acp</c> between a fake ACP client (Coder's side) and a fake <c>codex app-server</c> that answers
/// requests and sends notifications and approval requests the way the real one does.
/// </summary>
public sealed class CodexAgentTests : IAsyncDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("codex-acp-").FullName;
    private readonly JsonRpcPeer _client;
    private readonly JsonRpcPeer _agentSide;
    private readonly CodexAgent _agent;
    private readonly List<JsonObject> _updates = [];
    private readonly List<CodexLaunch> _launches = [];
    private readonly List<JsonObject> _permissionRequests = [];
    private Func<JsonNode?, JsonNode?> _permission = _ => Selected("allow");
    private string? _codex = @"C:\Users\me\AppData\Roaming\npm\codex.exe";

    public CodexAgentTests()
    {
        _client = new JsonRpcPeer(text =>
        {
            _agentSide!.Receive(text);
            return Task.CompletedTask;
        });
        _agentSide = new JsonRpcPeer(text =>
        {
            _client.Receive(text);
            return Task.CompletedTask;
        });
        _client.OnNotification("session/update", p =>
        {
            lock (_updates)
            {
                _updates.Add((JsonObject)p!["update"]!.DeepClone());
            }
        });
        _client.OnRequest("session/request_permission", (p, _) =>
        {
            lock (_permissionRequests)
            {
                _permissionRequests.Add((JsonObject)p!.DeepClone());
            }

            return Task.FromResult(_permission(p));
        });
        _agent = new CodexAgent(_agentSide, () => _codex, (launch, configure) =>
        {
            _launches.Add(launch);
            Server = new FakeAppServer(configure);
            return Server;
        });
        _agent.Register(new TaskCompletionSource());
    }

    private FakeAppServer? Server { get; set; }

    public async ValueTask DisposeAsync()
    {
        await _agent.DisposeAsync();
        Directory.Delete(_work, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static JsonObject Selected(string option) => new() { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = option } };

    [Fact]
    public async Task Initialize_says_who_it_is_and_that_it_can_load_chats()
    {
        var result = await _client.RequestAsync("initialize", new JsonObject { ["protocolVersion"] = 1 }, Token);
        Assert.Equal("Codex", result!["agentInfo"]!["title"]!.GetValue<string>());
        Assert.True(result["agentCapabilities"]!["loadSession"]!.GetValue<bool>());
        Assert.Empty(_launches); // nothing starts Codex before a chat opens
    }

    [Fact]
    public async Task A_new_chat_is_a_codex_thread_with_codexs_models_and_the_modes()
    {
        var session = await _client.RequestAsync("session/new", new JsonObject { ["cwd"] = _work }, Token);

        Assert.Equal(["app-server"], _launches.Single().Arguments);
        var start = Server!.Requests("thread/start").Single();
        Assert.Equal(_work, start["cwd"]!.GetValue<string>());
        Assert.Equal("on-request", start["approvalPolicy"]!.GetValue<string>());
        Assert.Equal("workspace-write", start["sandbox"]!.GetValue<string>());
        Assert.Equal("thread-1", session!["sessionId"]!.GetValue<string>());
        Assert.Equal("agent", session["modes"]!["currentModeId"]!.GetValue<string>());
        var models = session["models"]!["availableModels"]!.AsArray().Select(m => m!["modelId"]!.GetValue<string>()).ToList();
        Assert.Equal(["default", "gpt-fast", "gpt-big"], models); // the hidden one is left out
        Assert.Equal("coder", Server.Requests("initialize").Single()["clientInfo"]!["name"]!.GetValue<string>());

        // Its commands: Codex's own, then the skills in the folder.
        var commands = await WaitForAsync(() => Updates().FirstOrDefault(u => u["sessionUpdate"]!.GetValue<string>() == "available_commands_update"));
        var names = commands["availableCommands"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["compact", "review", "init", "tidy"], names);
    }

    [Fact]
    public async Task A_turn_streams_text_and_reasoning_shows_commands_and_ends_the_turn()
    {
        var sessionId = await NewSessionAsync();
        Server!.OnTurn = async (server, thread) =>
        {
            await server.NotifyAsync("turn/started", new JsonObject { ["threadId"] = thread, ["turn"] = new JsonObject { ["id"] = "turn-1" } });
            await server.NotifyAsync("item/reasoning/summaryTextDelta", new JsonObject { ["threadId"] = thread, ["itemId"] = "r1", ["delta"] = "Thinking" });
            await server.NotifyAsync("item/agentMessage/delta", new JsonObject { ["threadId"] = thread, ["itemId"] = "m1", ["delta"] = "Let me look." });
            var command = new JsonObject
            {
                ["type"] = "commandExecution", ["id"] = "c1", ["command"] = "bash -lc 'cat notes.md'", ["cwd"] = _work, ["status"] = "inProgress",
                ["commandActions"] = new JsonArray(new JsonObject { ["type"] = "read", ["command"] = "cat notes.md", ["name"] = "notes.md", ["path"] = "notes.md" }),
            };
            await server.NotifyAsync("item/started", new JsonObject { ["threadId"] = thread, ["item"] = command });
            var finished = (JsonObject)command.DeepClone();
            finished["status"] = "completed";
            finished["aggregatedOutput"] = "# Notes";
            finished["exitCode"] = 0;
            await server.NotifyAsync("item/completed", new JsonObject { ["threadId"] = thread, ["item"] = finished });
            await server.NotifyAsync("item/completed", new JsonObject { ["threadId"] = thread, ["item"] = new JsonObject { ["type"] = "agentMessage", ["id"] = "m2", ["text"] = "It's notes." } });
            await server.NotifyAsync("turn/plan/updated", new JsonObject { ["threadId"] = thread, ["plan"] = new JsonArray(new JsonObject { ["step"] = "Read", ["status"] = "inProgress" }) });
            await server.NotifyAsync("thread/tokenUsage/updated", new JsonObject { ["threadId"] = thread, ["tokenUsage"] = new JsonObject { ["last"] = new JsonObject { ["totalTokens"] = 5000 }, ["modelContextWindow"] = 200000 } });
            await server.NotifyAsync("turn/completed", new JsonObject { ["threadId"] = thread, ["turn"] = new JsonObject { ["id"] = "turn-1", ["status"] = "completed" } });
        };

        var result = await PromptAsync(sessionId, "What's in notes.md?");

        Assert.Equal("end_turn", result!["stopReason"]!.GetValue<string>());
        var turn = Server.Requests("turn/start").Single();
        Assert.Equal("What's in notes.md?", turn["input"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("workspaceWrite", turn["sandboxPolicy"]!["type"]!.GetValue<string>());
        Assert.Null(turn["model"]); // Codex's default

        var updates = Updates();
        Assert.Contains(updates, u => Kind(u) == "agent_thought_chunk" && Text(u) == "Thinking");
        var call = updates.Single(u => Kind(u) == "tool_call");
        Assert.Equal("Read notes.md", call["title"]!.GetValue<string>());
        Assert.Equal("read", call["kind"]!.GetValue<string>());
        var done = updates.Single(u => Kind(u) == "tool_call_update");
        Assert.Equal("completed", done["status"]!.GetValue<string>());
        Assert.Equal("# Notes", done["content"]![0]!["content"]!["text"]!.GetValue<string>());
        // The message after the command is its own paragraph.
        Assert.Equal(["Let me look.", "It's notes."], updates.Where(u => Kind(u) == "agent_message_chunk").Select(Text));
        Assert.Equal("in_progress", updates.Single(u => Kind(u) == "plan")["entries"]![0]!["status"]!.GetValue<string>());
        var usage = updates.Single(u => Kind(u) == "usage_update");
        Assert.Equal(5000, usage["used"]!.GetValue<long>());
    }

    [Fact]
    public async Task An_edit_asks_first_with_the_whole_file_as_a_diff_and_a_rejection_declines_it()
    {
        var file = Path.Combine(_work, "a.txt");
        await File.WriteAllTextAsync(file, "one\ntwo\nthree\n", Token);
        var sessionId = await NewSessionAsync();
        _permission = _ => Selected("reject");
        JsonNode? decision = null;
        Server!.OnTurn = async (server, thread) =>
        {
            var change = new JsonObject
            {
                ["type"] = "fileChange", ["id"] = "p1", ["status"] = "inProgress",
                ["changes"] = new JsonArray(new JsonObject { ["path"] = file, ["kind"] = new JsonObject { ["type"] = "update", ["move_path"] = null }, ["diff"] = "@@ -1,3 +1,3 @@\n one\n-two\n+TWO\n three\n" }),
            };
            await server.NotifyAsync("item/started", new JsonObject { ["threadId"] = thread, ["item"] = change.DeepClone() });
            decision = await server.RequestAsync("item/fileChange/requestApproval", new JsonObject { ["threadId"] = thread, ["turnId"] = "turn-1", ["itemId"] = "p1" });
            change["status"] = "declined";
            await server.NotifyAsync("item/completed", new JsonObject { ["threadId"] = thread, ["item"] = change });
            await server.NotifyAsync("turn/completed", new JsonObject { ["threadId"] = thread, ["turn"] = new JsonObject { ["id"] = "turn-1", ["status"] = "completed" } });
        };

        await PromptAsync(sessionId, "Shout two");

        Assert.Equal("decline", decision!["decision"]!.GetValue<string>());
        var asked = _permissionRequests.Single()["toolCall"]!;
        Assert.Equal("Edit a.txt", asked["title"]!.GetValue<string>());
        var diff = asked["content"]![0]!;
        Assert.Equal("one\ntwo\nthree\n", diff["oldText"]!.GetValue<string>());
        Assert.Equal("one\nTWO\nthree\n", diff["newText"]!.GetValue<string>());
        Assert.Equal("failed", Updates().Last(u => Kind(u) == "tool_call_update")["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Always_allowing_a_command_accepts_it_for_the_session()
    {
        var sessionId = await NewSessionAsync();
        _permission = _ => Selected("always");
        JsonNode? decision = null;
        Server!.OnTurn = async (server, thread) =>
        {
            // Asked before Codex reports the item: the call is shown from the request itself.
            decision = await server.RequestAsync("item/commandExecution/requestApproval", new JsonObject
            {
                ["threadId"] = thread, ["turnId"] = "turn-1", ["itemId"] = "c9", ["command"] = "npm test", ["cwd"] = _work, ["reason"] = "Run the tests",
            });
            await server.NotifyAsync("turn/completed", new JsonObject { ["threadId"] = thread, ["turn"] = new JsonObject { ["id"] = "turn-1", ["status"] = "completed" } });
        };

        await PromptAsync(sessionId, "Test it");

        Assert.Equal("acceptForSession", decision!["decision"]!.GetValue<string>());
        var asked = _permissionRequests.Single()["toolCall"]!;
        Assert.Equal("Run `npm test`", asked["title"]!.GetValue<string>());
        Assert.Equal("Run the tests", asked["content"]![0]!["content"]!["text"]!.GetValue<string>());
        Assert.Contains(Updates(), u => Kind(u) == "tool_call" && u["toolCallId"]!.GetValue<string>() == "c9");
    }

    [Fact]
    public async Task Stop_interrupts_the_turn_and_ends_it_as_cancelled()
    {
        var sessionId = await NewSessionAsync();
        var started = new TaskCompletionSource();
        Server!.OnTurn = async (server, thread) =>
        {
            await server.NotifyAsync("turn/started", new JsonObject { ["threadId"] = thread, ["turn"] = new JsonObject { ["id"] = "turn-1" } });
            started.SetResult();
        };
        Server.OnInterrupt = (server, thread) =>
            _ = server.NotifyAsync("turn/completed", new JsonObject { ["threadId"] = thread, ["turn"] = new JsonObject { ["id"] = "turn-1", ["status"] = "interrupted" } });

        var turn = PromptAsync(sessionId, "Work for a long time");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        await _client.Notify("session/cancel", new JsonObject { ["sessionId"] = sessionId });

        Assert.Equal("cancelled", (await turn)!["stopReason"]!.GetValue<string>());
        Assert.Equal("turn-1", Server.Requests("turn/interrupt").Single()["turnId"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_failed_turn_is_an_error_with_codexs_words()
    {
        var sessionId = await NewSessionAsync();
        Server!.OnTurn = (server, thread) => server.NotifyAsync("turn/completed", new JsonObject
        {
            ["threadId"] = thread,
            ["turn"] = new JsonObject { ["id"] = "turn-1", ["status"] = "failed", ["error"] = new JsonObject { ["message"] = "Rate limit reached" } },
        });

        var error = await Assert.ThrowsAsync<RpcException>(() => PromptAsync(sessionId, "Hi"));
        Assert.Equal("Rate limit reached", error.Message);
    }

    [Fact]
    public async Task Without_an_account_a_prompt_says_how_to_sign_in()
    {
        var sessionId = await NewSessionAsync();
        Server!.SignedIn = false;

        var error = await Assert.ThrowsAsync<RpcException>(() => PromptAsync(sessionId, "Hi"));

        Assert.Equal(CodexAgent.AuthRequired, error.Code);
        Assert.Contains("codex login", error.Message, StringComparison.Ordinal);
        Assert.Empty(Server.Requests("turn/start"));
    }

    [Fact]
    public async Task Without_codex_a_chat_opens_and_its_first_message_says_how_to_install()
    {
        _codex = null;
        var session = await _client.RequestAsync("session/new", new JsonObject { ["cwd"] = _work }, Token);
        Assert.Equal(["default"], session!["models"]!["availableModels"]!.AsArray().Select(m => m!["modelId"]!.GetValue<string>()));

        var error = await Assert.ThrowsAsync<RpcException>(() => PromptAsync(session["sessionId"]!.GetValue<string>(), "Hi"));
        Assert.Contains(CodexCli.InstallCommand, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_loaded_chat_resumes_its_thread_with_the_chosen_mode_and_model()
    {
        await _client.RequestAsync("session/load", new JsonObject { ["sessionId"] = "old-thread", ["cwd"] = _work }, Token);
        await _client.RequestAsync("session/set_mode", new JsonObject { ["sessionId"] = "old-thread", ["modeId"] = "full-access" }, Token);
        await _client.RequestAsync("session/set_model", new JsonObject { ["sessionId"] = "old-thread", ["modelId"] = "gpt-big" }, Token);
        Server!.OnTurn = (server, thread) => server.NotifyAsync("turn/completed", new JsonObject { ["threadId"] = thread, ["turn"] = new JsonObject { ["id"] = "t", ["status"] = "completed" } });

        await PromptAsync("old-thread", "Carry on");

        var resume = Server.Requests("thread/resume").Single();
        Assert.Equal("old-thread", resume["threadId"]!.GetValue<string>());
        Assert.Empty(Server.Requests("thread/start"));
        var turn = Server.Requests("turn/start").Single();
        Assert.Equal("old-thread", turn["threadId"]!.GetValue<string>());
        Assert.Equal("never", turn["approvalPolicy"]!.GetValue<string>());
        Assert.Equal("dangerFullAccess", turn["sandboxPolicy"]!["type"]!.GetValue<string>());
        Assert.Equal("gpt-big", turn["model"]!.GetValue<string>());
    }

    [Fact]
    public async Task Commands_become_codexs_own_requests_and_skills_go_with_the_message()
    {
        var sessionId = await NewSessionAsync();
        await WaitForAsync(() => Updates().FirstOrDefault(u => Kind(u) == "available_commands_update"));
        Server!.OnTurn = (server, thread) => server.NotifyAsync("turn/completed", new JsonObject { ["threadId"] = thread, ["turn"] = new JsonObject { ["id"] = "t", ["status"] = "completed" } });
        Server.OnCompact = (server, thread) => server.NotifyAsync("thread/compacted", new JsonObject { ["threadId"] = thread });

        await PromptAsync(sessionId, "/review the error handling");
        await PromptAsync(sessionId, "/compact");
        await PromptAsync(sessionId, "/tidy the imports");

        var review = Server.Requests("review/start").Single();
        Assert.Equal("custom", review["target"]!["type"]!.GetValue<string>());
        Assert.Equal("the error handling", review["target"]!["instructions"]!.GetValue<string>());
        Assert.Single(Server.Requests("thread/compact/start"));
        var skill = Server.Requests("turn/start").Single()["input"]!.AsArray();
        Assert.Equal("skill", skill[0]!["type"]!.GetValue<string>());
        Assert.Equal(@"C:\skills\tidy\SKILL.md", skill[0]!["path"]!.GetValue<string>());
        Assert.Equal("the imports", skill[1]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void Prompt_blocks_become_codex_input()
    {
        var input = CodexAgent.Input(
        [
            new JsonObject { ["type"] = "text", ["text"] = "Look" },
            new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = "AAAA" },
            new JsonObject { ["type"] = "resource_link", ["uri"] = new Uri(Path.Combine(_work, "a.cs")).AbsoluteUri, ["name"] = "a.cs" },
        ]);

        Assert.Equal("data:image/png;base64,AAAA", input[1]!["url"]!.GetValue<string>());
        Assert.Equal($"@{Path.Combine(_work, "a.cs")}", input[2]!["text"]!.GetValue<string>());
    }

    // Helpers ------------------------------------------------------------------------------------------------

    private async Task<string> NewSessionAsync()
    {
        var session = await _client.RequestAsync("session/new", new JsonObject { ["cwd"] = _work }, Token);
        return session!["sessionId"]!.GetValue<string>();
    }

    private Task<JsonNode?> PromptAsync(string sessionId, string text) =>
        _client.RequestAsync("session/prompt", new JsonObject
        {
            ["sessionId"] = sessionId,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        }, Token).WaitAsync(TimeSpan.FromSeconds(20), Token);

    private List<JsonObject> Updates()
    {
        lock (_updates)
        {
            return [.. _updates];
        }
    }

    private static string Kind(JsonObject update) => update["sessionUpdate"]!.GetValue<string>();

    private static string Text(JsonObject update) => update["content"]!["text"]!.GetValue<string>();

    private static async Task<T> WaitForAsync<T>(Func<T?> find) where T : class
    {
        for (var i = 0; i < 200; i++)
        {
            if (find() is { } found)
            {
                return found;
            }

            await Task.Delay(25, Token);
        }

        throw new TimeoutException("It never came.");
    }

    /// <summary>A scripted app server: answers the requests the agent makes and plays a turn when one starts.</summary>
    private sealed class FakeAppServer : ICodexServer
    {
        private readonly JsonRpcPeer _server;
        private readonly ConcurrentQueue<(string Method, JsonObject Parameters)> _requests = new();
        private readonly TaskCompletionSource _exited = new();
        private int _threads;

        public FakeAppServer(Action<JsonRpcPeer> configure)
        {
            Rpc = new JsonRpcPeer(text =>
            {
                _ = Task.Run(() => _server!.Receive(text));
                return Task.CompletedTask;
            });
            _server = new JsonRpcPeer(text =>
            {
                Rpc.Receive(text);
                return Task.CompletedTask;
            });
            configure(Rpc);
            _server.Fallback = (method, parameters, cancellation) =>
            {
                var thread = parameters?["threadId"]?.GetValue<string>();
                _requests.Enqueue((method, parameters as JsonObject ?? []));
                switch (method)
                {
                    case "initialize":
                        return Task.FromResult<JsonNode?>(new JsonObject { ["userAgent"] = "codex" });
                    case "model/list":
                        return Task.FromResult<JsonNode?>(new JsonObject
                        {
                            ["data"] = new JsonArray(
                                new JsonObject { ["id"] = "gpt-fast", ["displayName"] = "GPT Fast", ["description"] = "Quick", ["hidden"] = false },
                                new JsonObject { ["id"] = "gpt-big", ["displayName"] = "GPT Big", ["description"] = "Capable", ["hidden"] = false },
                                new JsonObject { ["id"] = "gpt-secret", ["displayName"] = "Secret", ["description"] = "", ["hidden"] = true }),
                        });
                    case "skills/list":
                        return Task.FromResult<JsonNode?>(new JsonObject
                        {
                            ["data"] = new JsonArray(new JsonObject
                            {
                                ["skills"] = new JsonArray(new JsonObject { ["name"] = "tidy", ["description"] = "Tidy up", ["path"] = @"C:\skills\tidy\SKILL.md", ["enabled"] = true }),
                            }),
                        });
                    case "account/read":
                        return Task.FromResult<JsonNode?>(SignedIn
                            ? new JsonObject { ["account"] = new JsonObject { ["type"] = "chatgpt" }, ["requiresOpenaiAuth"] = true }
                            : new JsonObject { ["account"] = null, ["requiresOpenaiAuth"] = true });
                    case "thread/start":
                        return Task.FromResult<JsonNode?>(new JsonObject { ["thread"] = new JsonObject { ["id"] = $"thread-{Interlocked.Increment(ref _threads)}" } });
                    case "thread/resume":
                        return Task.FromResult<JsonNode?>(new JsonObject { ["thread"] = new JsonObject { ["id"] = thread } });
                    case "turn/start" or "review/start":
                        _ = Task.Run(() => OnTurn(this, thread!));
                        return Task.FromResult<JsonNode?>(new JsonObject { ["turn"] = new JsonObject { ["id"] = "turn-1", ["status"] = "inProgress" } });
                    case "thread/compact/start":
                        _ = Task.Run(() => OnCompact(this, thread!));
                        return Task.FromResult<JsonNode?>(new JsonObject());
                    case "turn/interrupt":
                        OnInterrupt(this, thread!);
                        return Task.FromResult<JsonNode?>(new JsonObject());
                    default:
                        throw new RpcException(RpcException.MethodNotFound, method);
                }
            };
        }

        public JsonRpcPeer Rpc { get; }

        public Task Exited => _exited.Task;

        public string ErrorOutput => string.Empty;

        public bool SignedIn { get; set; } = true;

        public Func<FakeAppServer, string, Task> OnTurn { get; set; } = (_, _) => Task.CompletedTask;

        public Func<FakeAppServer, string, Task> OnCompact { get; set; } = (_, _) => Task.CompletedTask;

        public Action<FakeAppServer, string> OnInterrupt { get; set; } = (_, _) => { };

        public List<JsonObject> Requests(string method) => [.. _requests.Where(r => r.Method == method).Select(r => r.Parameters)];

        public Task NotifyAsync(string method, JsonObject parameters) => _server.Notify(method, parameters);

        public Task<JsonNode?> RequestAsync(string method, JsonObject parameters) => _server.RequestAsync(method, parameters);

        public ValueTask DisposeAsync()
        {
            _exited.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
