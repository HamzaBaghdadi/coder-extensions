using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ClaudeCode.Acp;

namespace ClaudeCode.Tests;

/// <summary>
/// <c>claude-code --acp</c> between a fake ACP client (Coder Agent's side) and a scripted fake <c>claude</c>
/// (its stream-json output, and permission requests over the real MCP endpoint, as Claude makes them).
/// </summary>
public sealed class AcpAgentTests : IAsyncDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("claude-acp-").FullName;
    private readonly JsonRpcPeer _client;
    private readonly JsonRpcPeer _agentSide;
    private readonly AcpAgent _agent;
    private readonly List<JsonObject> _updates = [];
    private readonly List<JsonObject> _sessionUpdates = [];
    private readonly List<ClaudeLaunch> _launches = [];
    private readonly Channel<FakeClaude> _started = Channel.CreateUnbounded<FakeClaude>();
    private Func<JsonNode?, JsonNode?> _permission = _ => new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = "allow" } };
    private string? _claude = @"C:\Users\me\.local\bin\claude.exe";

    public AcpAgentTests()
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
            var update = (JsonObject)p!["update"]!.DeepClone();
            var aboutSession = update["sessionUpdate"]!.GetValue<string>() is "available_commands_update" or "usage_update" or "current_mode_update";
            lock (_updates)
            {
                (aboutSession ? _sessionUpdates : _updates).Add(update); // the session's own updates apart from the turn's
            }
        });
        _client.OnRequest("session/request_permission", (p, _) => Task.FromResult(_permission(p)));
        _agent = new AcpAgent(_agentSide, () => _claude, launch =>
        {
            _launches.Add(launch);
            var fake = new FakeClaude();
            _started.Writer.TryWrite(fake);
            return fake;
        });
        _agent.Register(new TaskCompletionSource());
    }

    public async ValueTask DisposeAsync()
    {
        await _agent.DisposeAsync();
        Directory.Delete(_work, recursive: true);
    }

    [Fact]
    public async Task Initialize_says_who_it_is_and_that_it_takes_images()
    {
        var result = await _client.RequestAsync("initialize", new JsonObject { ["protocolVersion"] = 1 }, TestContext.Current.CancellationToken);
        Assert.Equal(1, result!["protocolVersion"]!.GetValue<int>());
        Assert.Equal("Claude Code", result["agentInfo"]!["title"]!.GetValue<string>());
        Assert.True(result["agentCapabilities"]!["promptCapabilities"]!["image"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_turn_runs_claude_streams_its_work_asks_permission_and_resumes_next_time()
    {
        var file = Path.Combine(_work, "a.txt");
        await File.WriteAllTextAsync(file, "hello world\n", TestContext.Current.CancellationToken);
        var session = await NewSessionAsync();

        var turn = PromptAsync(session, "Make it loud");
        var claude = await NextClaudeAsync();

        // How Claude was started, and what it was told.
        var launch = _launches.Single();
        Assert.Equal((@"C:\Users\me\.local\bin\claude.exe", _work), (launch.Program, launch.WorkingDirectory));
        Assert.Contains("stream-json", launch.Arguments);
        Assert.Equal(PermissionServer.QualifiedToolName, launch.Arguments[launch.Arguments.ToList().IndexOf("--permission-prompt-tool") + 1]);
        Assert.DoesNotContain("--resume", launch.Arguments);
        var config = JsonNode.Parse(await File.ReadAllTextAsync(launch.Arguments[launch.Arguments.ToList().IndexOf("--mcp-config") + 1], TestContext.Current.CancellationToken))!;
        var url = config["mcpServers"]![PermissionServer.ServerName]!["url"]!.GetValue<string>();
        var message = JsonNode.Parse(claude.Input.Single())!;
        Assert.Equal(("user", "Make it loud"), (message["type"]!.GetValue<string>(), message["message"]!["content"]![0]!["text"]!.GetValue<string>()));

        // Its output: init, streamed text, an Edit, a permission request, the result.
        claude.Emit("""{"type":"system","subtype":"init","session_id":"abc-123","cwd":"x"}""");
        claude.Emit("""{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"On it."}},"session_id":"abc-123"}""");
        claude.Emit("""{"type":"assistant","message":{"content":[{"type":"text","text":"On it."},{"type":"tool_use","id":"toolu_1","name":"Edit","input":{"file_path":"FILE","old_string":"hello","new_string":"HELLO"}}]}}""".Replace("FILE", file.Replace("\\", "\\\\", StringComparison.Ordinal), StringComparison.Ordinal));
        var decision = await AskPermissionAsync(url, new JsonObject
        {
            ["tool_name"] = "Edit",
            ["input"] = new JsonObject { ["file_path"] = file, ["old_string"] = "hello", ["new_string"] = "HELLO" },
            ["tool_use_id"] = "toolu_1",
        });
        Assert.Equal("allow", decision["behavior"]!.GetValue<string>());
        Assert.Equal("HELLO", decision["updatedInput"]!["new_string"]!.GetValue<string>());
        claude.Emit("""{"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"Edited a.txt"}]}}""");
        claude.Emit("""{"type":"result","subtype":"success","is_error":false,"result":"Done","session_id":"abc-123"}""");
        claude.Finish();

        Assert.Equal("end_turn", (await turn)!["stopReason"]!.GetValue<string>());
        Assert.Equal(["agent_message_chunk", "tool_call", "tool_call_update"], _updates.Select(u => u["sessionUpdate"]!.GetValue<string>()));
        Assert.Equal("On it.", _updates[0]["content"]!["text"]!.GetValue<string>()); // streamed once, not again from the full message
        var call = _updates[1];
        Assert.Equal(("toolu_1", "Edit a.txt", "edit"), (call["toolCallId"]!.GetValue<string>(), call["title"]!.GetValue<string>(), call["kind"]!.GetValue<string>()));
        var diff = call["content"]![0]!;
        Assert.Equal(("hello world\n", "HELLO world\n"), (diff["oldText"]!.GetValue<string>(), diff["newText"]!.GetValue<string>())); // the whole file
        Assert.Equal("completed", _updates[2]["status"]!.GetValue<string>());

        // The permission card had the tool call and the change.
        // The next turn continues Claude's session.
        var next = PromptAsync(session, "Thanks");
        var again = await NextClaudeAsync();
        Assert.Equal("abc-123", _launches[1].Arguments[_launches[1].Arguments.ToList().IndexOf("--resume") + 1]);
        again.Emit("""{"type":"result","subtype":"success","is_error":false,"session_id":"abc-123"}""");
        again.Finish();
        Assert.Equal("end_turn", (await next)!["stopReason"]!.GetValue<string>());
    }

    /// <summary>
    /// A session's id is Claude's: its first turn runs with <c>--session-id</c>, so a client can continue it later
    /// (even in a new process) with <c>session/load</c>, whose next turn resumes it.
    /// </summary>
    [Fact]
    public async Task Sessions_can_be_loaded_again_and_resume_claudes_session()
    {
        var initialize = await _client.RequestAsync("initialize", new JsonObject { ["protocolVersion"] = 1 }, TestContext.Current.CancellationToken);
        Assert.True(initialize!["agentCapabilities"]!["loadSession"]!.GetValue<bool>());

        var session = await NewSessionAsync();
        Assert.True(Guid.TryParse(session, out _));
        var turn = PromptAsync(session, "Hello");
        var claude = await NextClaudeAsync();
        var first = _launches[0].Arguments.ToList();
        Assert.Equal(session, first[first.IndexOf("--session-id") + 1]);
        Assert.DoesNotContain("--resume", first);
        claude.Emit($$"""{"type":"result","subtype":"success","is_error":false,"session_id":"{{session}}"}""");
        claude.Finish();
        await turn;

        // Later (another Coder run): load it and go on.
        var saved = Guid.NewGuid().ToString();
        await _client.RequestAsync("session/load", new JsonObject { ["sessionId"] = saved, ["cwd"] = _work, ["mcpServers"] = new JsonArray() }, TestContext.Current.CancellationToken);
        var next = PromptAsync(saved, "Still there?");
        var again = await NextClaudeAsync();
        var resumed = _launches[1].Arguments.ToList();
        Assert.Equal(saved, resumed[resumed.IndexOf("--resume") + 1]);
        Assert.DoesNotContain("--session-id", resumed);
        again.Emit($$"""{"type":"result","subtype":"success","is_error":false,"session_id":"{{saved}}"}""");
        again.Finish();
        Assert.Equal("end_turn", (await next)!["stopReason"]!.GetValue<string>());

        await Assert.ThrowsAsync<RpcException>(() => _client.RequestAsync("session/load", new JsonObject { ["sessionId"] = "nope", ["cwd"] = _work }, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// A session offers Claude's modes and models (passed as --permission-mode and --model once picked), lists its
    /// commands (a starting set at once, then what Claude itself lists, without terminal-only ones), and reports
    /// after a turn how full the context is (the last request's tokens of the model's window) and the cost so far.
    /// </summary>
    [Fact]
    public async Task Sessions_offer_modes_models_commands_and_report_usage()
    {
        var opened = await _client.RequestAsync("session/new", new JsonObject { ["cwd"] = _work, ["mcpServers"] = new JsonArray() }, TestContext.Current.CancellationToken);
        var session = opened!["sessionId"]!.GetValue<string>();
        Assert.Equal("default", opened["modes"]!["currentModeId"]!.GetValue<string>());
        Assert.Contains("plan", opened["modes"]!["availableModes"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()));
        Assert.Contains("opus", opened["models"]!["availableModels"]!.AsArray().Select(m => m!["modelId"]!.GetValue<string>()));
        await WaitUntilAsync(() => _sessionUpdates.Count > 0);
        var starting = _sessionUpdates[0]["availableCommands"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("compact", starting);

        await _client.RequestAsync("session/set_mode", new JsonObject { ["sessionId"] = session, ["modeId"] = "acceptEdits" }, TestContext.Current.CancellationToken);
        await _client.RequestAsync("session/set_model", new JsonObject { ["sessionId"] = session, ["modelId"] = "opus" }, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<RpcException>(() => _client.RequestAsync("session/set_model", new JsonObject { ["sessionId"] = session, ["modelId"] = "gpt" }, TestContext.Current.CancellationToken));

        var turn = PromptAsync(session, "Hi");
        var claude = await NextClaudeAsync();
        var arguments = _launches[0].Arguments.ToList();
        Assert.Equal("opus", arguments[arguments.IndexOf("--model") + 1]);
        Assert.Equal("acceptEdits", arguments[arguments.IndexOf("--permission-mode") + 1]);
        claude.Emit("""{"type":"system","subtype":"init","session_id":"s","slash_commands":["compact","my-skill","clear","doctor","__hidden"],"terminal_slash_commands":["doctor"]}""");
        claude.Emit("""{"type":"assistant","parent_tool_use_id":null,"message":{"model":"claude-opus-5-5","content":[{"type":"text","text":"Hello"}],"usage":{"input_tokens":10,"cache_creation_input_tokens":1000,"cache_read_input_tokens":40000,"output_tokens":90}}}""");
        claude.Emit("""{"type":"result","subtype":"success","is_error":false,"session_id":"s","total_cost_usd":0.25,"modelUsage":{"claude-opus-5-5":{"contextWindow":200000}}}""");
        claude.Finish();
        await turn;

        await WaitUntilAsync(() => _sessionUpdates.Any(u => u["sessionUpdate"]!.GetValue<string>() == "usage_update"));
        var commands = _sessionUpdates.Last(u => u["sessionUpdate"]!.GetValue<string>() == "available_commands_update");
        Assert.Equal(["compact", "my-skill"], commands["availableCommands"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()));
        var usage = _sessionUpdates.Single(u => u["sessionUpdate"]!.GetValue<string>() == "usage_update");
        Assert.Equal((41100L, 200000L, 0.25m), (usage["used"]!.GetValue<long>(), usage["size"]!.GetValue<long>(), usage["cost"]!["amount"]!.GetValue<decimal>()));
    }

    [Fact]
    public async Task Rejecting_denies_and_always_allow_stops_asking_for_that_tool()
    {
        var session = await NewSessionAsync();
        var turn = PromptAsync(session, "Run things");
        var claude = await NextClaudeAsync();
        var url = McpUrl(_launches[0]);
        var asked = new List<JsonNode?>();

        _permission = p =>
        {
            asked.Add(p?.DeepClone());
            return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = "reject" } };
        };
        var rejected = await AskPermissionAsync(url, new JsonObject { ["tool_name"] = "Bash", ["input"] = new JsonObject { ["command"] = "rm -rf build" } });
        Assert.Equal(("deny", "The user rejected this in Semi Coder."), (rejected["behavior"]!.GetValue<string>(), rejected["message"]!.GetValue<string>()));
        var request = Assert.Single(asked)!;
        Assert.Equal("Run `rm -rf build`", request["toolCall"]!["title"]!.GetValue<string>());
        Assert.Equal(["allow_once", "allow_always", "reject_once"], request["options"]!.AsArray().Select(o => o!["kind"]!.GetValue<string>()));
        Assert.Contains(_updates, u => u["sessionUpdate"]!.GetValue<string>() == "tool_call"); // Claude hadn't shown the call yet: the agent did

        _permission = p =>
        {
            asked.Add(p?.DeepClone());
            return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = "always" } };
        };
        Assert.Equal("allow", (await AskPermissionAsync(url, new JsonObject { ["tool_name"] = "Bash", ["input"] = new JsonObject { ["command"] = "dotnet build" } }))["behavior"]!.GetValue<string>());
        Assert.Equal("allow", (await AskPermissionAsync(url, new JsonObject { ["tool_name"] = "Bash", ["input"] = new JsonObject { ["command"] = "dotnet test" } }))["behavior"]!.GetValue<string>());
        Assert.Equal(2, asked.Count); // the third wasn't asked

        claude.Emit("""{"type":"result","subtype":"success","is_error":false,"session_id":"s"}""");
        claude.Finish();
        await turn;
    }

    [Fact]
    public async Task Cancel_ends_claude_and_the_turn_answers_cancelled()
    {
        var session = await NewSessionAsync();
        var turn = PromptAsync(session, "Long job");
        var claude = await NextClaudeAsync();
        claude.Emit("""{"type":"system","subtype":"init","session_id":"keep-me"}""");
        await WaitUntilAsync(() => claude.Lines.Reader.Count == 0);

        await _client.Notify("session/cancel", new JsonObject { ["sessionId"] = session });

        Assert.Equal("cancelled", (await turn.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken))!["stopReason"]!.GetValue<string>());
        Assert.True(claude.Killed);

        // Stopped mid-turn, the conversation still resumes.
        var next = PromptAsync(session, "Go on");
        var again = await NextClaudeAsync();
        Assert.Contains("keep-me", _launches[1].Arguments);
        again.Emit("""{"type":"result","subtype":"success","is_error":false}""");
        again.Finish();
        await next;
    }

    [Fact]
    public async Task Failures_read_well_and_signing_in_is_flagged()
    {
        var session = await NewSessionAsync();

        var notSignedIn = PromptAsync(session, "hi");
        var claude = await NextClaudeAsync();
        claude.Emit("""{"type":"result","subtype":"success","is_error":true,"result":"Not logged in · Please run /login"}""");
        claude.Finish();
        var error = await Assert.ThrowsAsync<RpcException>(() => notSignedIn);
        Assert.Equal(AcpAgent.AuthRequired, error.Code);
        Assert.Contains("sign in", error.Message, StringComparison.Ordinal);

        var crashed = PromptAsync(session, "hi");
        var second = await NextClaudeAsync();
        second.ErrorText = "boom: something broke";
        second.Finish();
        Assert.Contains("boom", (await Assert.ThrowsAsync<RpcException>(() => crashed)).Message, StringComparison.Ordinal);

        _claude = null;
        var missing = await Assert.ThrowsAsync<RpcException>(() => PromptAsync(session, "hi"));
        Assert.Contains("isn't installed", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Tool_calls_get_readable_titles_kinds_and_todo_lists_become_plans()
    {
        Assert.Equal("Read src/a.cs", StreamTranslator.Title("Read", new JsonObject { ["file_path"] = Path.Combine(_work, "src", "a.cs") }, _work));
        Assert.Equal("Build it: `dotnet build`", StreamTranslator.Title("Bash", new JsonObject { ["command"] = "dotnet build", ["description"] = "Build it" }, _work));
        Assert.Equal("Search for \"TODO\"", StreamTranslator.Title("Grep", new JsonObject { ["pattern"] = "TODO" }, _work));
        Assert.Equal(("execute", "search", "fetch", "other"), (StreamTranslator.Kind("Bash"), StreamTranslator.Kind("Glob"), StreamTranslator.Kind("WebFetch"), StreamTranslator.Kind("Mystery")));

        var plan = StreamTranslator.Plan(JsonNode.Parse("""{"todos":[{"content":"Read","status":"completed"},{"content":"Fix","status":"in_progress"},{"content":"Test","status":"pending"}]}"""));
        Assert.Equal(["completed", "in_progress", "pending"], plan["entries"]!.AsArray().Select(e => e!["status"]!.GetValue<string>()));

        // A new file: no old text.
        var created = StreamTranslator.Change("Write", new JsonObject { ["file_path"] = Path.Combine(_work, "new.txt"), ["content"] = "hi" });
        Assert.Equal((null, "hi"), (created!.Value.OldText, created.Value.NewText));
    }

    [Fact]
    public void The_prompt_becomes_a_stream_json_user_message_with_images()
    {
        var message = AcpAgent.UserMessage(JsonNode.Parse("""[{"type":"text","text":"look"},{"type":"image","mimeType":"image/png","data":"AQID"}]""")!.AsArray());
        var content = message["message"]!["content"]!.AsArray();
        Assert.Equal("look", content[0]!["text"]!.GetValue<string>());
        Assert.Equal(("base64", "image/png", "AQID"), (content[1]!["source"]!["type"]!.GetValue<string>(), content[1]!["source"]!["media_type"]!.GetValue<string>(), content[1]!["source"]!["data"]!.GetValue<string>()));
    }

    // Helpers ----------------------------------------------------------------------------------------

    private async Task<string> NewSessionAsync() =>
        (await _client.RequestAsync("session/new", new JsonObject { ["cwd"] = _work, ["mcpServers"] = new JsonArray() }, TestContext.Current.CancellationToken))!["sessionId"]!.GetValue<string>();

    private Task<JsonNode?> PromptAsync(string session, string text) =>
        _client.RequestAsync("session/prompt", new JsonObject { ["sessionId"] = session, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) }, TestContext.Current.CancellationToken);

    private async Task<FakeClaude> NextClaudeAsync()
    {
        var claude = await _started.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => claude.Input.Count > 0);
        return claude;
    }

    private static string McpUrl(ClaudeLaunch launch)
    {
        var config = JsonNode.Parse(File.ReadAllText(launch.Arguments[launch.Arguments.ToList().IndexOf("--mcp-config") + 1]))!;
        return config["mcpServers"]![PermissionServer.ServerName]!["url"]!.GetValue<string>();
    }

    /// <summary>What Claude does: initialize the MCP server, then call its approve tool; returns the decision.</summary>
    private static async Task<JsonObject> AskPermissionAsync(string url, JsonObject arguments)
    {
        using var http = new HttpClient();
        var init = await http.PostAsJsonAsync(url, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = "2025-06-18" } }, TestContext.Current.CancellationToken);
        init.EnsureSuccessStatusCode();
        var notified = await http.PostAsJsonAsync(url, new { jsonrpc = "2.0", method = "notifications/initialized" }, TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, notified.StatusCode);
        var tools = JsonNode.Parse(await (await http.PostAsJsonAsync(url, new { jsonrpc = "2.0", id = 2, method = "tools/list" }, TestContext.Current.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        Assert.Equal(PermissionServer.ToolName, tools["result"]!["tools"]![0]!["name"]!.GetValue<string>());

        var call = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 3, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = PermissionServer.ToolName, ["arguments"] = arguments } };
        var response = await http.PostAsync(url, new StringContent(call.ToJsonString(), System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!;
        return (JsonObject)JsonNode.Parse(body["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(condition());
    }

    /// <summary>A scripted claude: lines the test emits, input it records, Kill ends it.</summary>
    private sealed class FakeClaude : IClaudeProcess
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Channel<string> Lines { get; } = Channel.CreateUnbounded<string>();

        public List<string> Input { get; } = [];

        public bool Killed { get; private set; }

        public string ErrorText { get; set; } = string.Empty;

        public string ErrorOutput => ErrorText;

        public void Emit(string line) => Lines.Writer.TryWrite(line);

        public void Finish()
        {
            Lines.Writer.TryComplete();
            _exited.TrySetResult();
        }

        public Task WriteLineAsync(string line)
        {
            lock (Input)
            {
                Input.Add(line);
            }

            return Task.CompletedTask;
        }

        public void CloseInput()
        {
        }

        public IAsyncEnumerable<string> ReadLinesAsync(CancellationToken cancellationToken) => Lines.Reader.ReadAllAsync(cancellationToken);

        public Task WaitForExitAsync() => _exited.Task;

        public void Kill()
        {
            Killed = true;
            Finish();
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
