using System.Text.Json.Nodes;
using Coder.Extensions.AgentBridge;

namespace Coder.Extensions.AgentBridge.Tests;

/// <summary>
/// The ACP bridge between Coder and an agent's own ACP program (a <see cref="FakeAgent"/>), run for each extension's
/// <see cref="AgentCli"/> by a derived class in its test project.
/// </summary>
public abstract class AcpBridgeTests
{
    protected abstract AgentCli Cli { get; }

    private static JsonObject NewSession(string sessionId, JsonObject? extra = null)
    {
        var result = new JsonObject { ["sessionId"] = sessionId };
        foreach (var (key, value) in extra ?? [])
        {
            result[key] = value?.DeepClone();
        }

        return result;
    }

    /// <summary>Session config options the way Kilo sends them: a model and a mode select, the models in groups.</summary>
    private static JsonObject ConfigOptions(string mode = "code", string model = "kilo/auto") => new()
    {
        ["configOptions"] = new JsonArray(
            new JsonObject
            {
                ["id"] = "model", ["name"] = "Model", ["category"] = "model", ["type"] = "select", ["currentValue"] = model,
                ["options"] = new JsonArray(
                    new JsonObject { ["group"] = "Kilo", ["name"] = "Kilo", ["options"] = new JsonArray(new JsonObject { ["value"] = "kilo/auto", ["name"] = "Auto" }, new JsonObject { ["value"] = "kilo/fast", ["name"] = "Fast" }) },
                    new JsonObject { ["value"] = "anthropic/sonnet", ["name"] = "Sonnet", ["description"] = "Your own key" }),
            },
            new JsonObject { ["id"] = "effort", ["name"] = "Effort", ["category"] = "thought_level", ["type"] = "select", ["currentValue"] = "high", ["options"] = new JsonArray(new JsonObject { ["value"] = "high", ["name"] = "High" }) },
            new JsonObject
            {
                ["id"] = "mode", ["name"] = "Mode", ["category"] = "mode", ["type"] = "select", ["currentValue"] = mode,
                ["options"] = new JsonArray(new JsonObject { ["value"] = "code", ["name"] = "Code" }, new JsonObject { ["value"] = "plan", ["name"] = "Plan", ["description"] = "Plans first" }),
            }),
    };

    [Fact]
    public async Task A_turn_passes_through_both_ways()
    {
        var agent = new FakeAgent();
        agent.Respond = message =>
        {
            var id = message["id"];
            return message["method"]?.GetValue<string>() switch
            {
                "initialize" => [FakeAgent.Result(id!, new JsonObject { ["protocolVersion"] = 1, ["agentInfo"] = new JsonObject { ["name"] = Cli.Command } })],
                "session/new" => [FakeAgent.Result(id!, NewSession("s1"))],
                "session/prompt" =>
                [
                    FakeAgent.Update("s1", new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "OK" } }),
                    FakeAgent.Result(id!, new JsonObject { ["stopReason"] = "end_turn" }),
                ],
                _ => [],
            };
        };
        await using var client = new FakeClient(Cli, agent);

        var initialize = await client.RequestAsync("initialize", new JsonObject { ["protocolVersion"] = 1, ["clientInfo"] = new JsonObject { ["name"] = "coder" } });
        Assert.Equal(Cli.Command, initialize["result"]!["agentInfo"]!["name"]!.GetValue<string>());
        var session = await client.RequestAsync("session/new", new JsonObject { ["cwd"] = "C:/work", ["mcpServers"] = new JsonArray() });
        Assert.Equal("s1", session["result"]!["sessionId"]!.GetValue<string>());

        var prompt = await client.RequestAsync("session/prompt", new JsonObject { ["sessionId"] = "s1", ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Hi" }) });
        Assert.Equal("end_turn", prompt["result"]!["stopReason"]!.GetValue<string>());
        var chunk = client.All.Single(m => m["method"]?.GetValue<string>() == "session/update");
        Assert.Equal("OK", chunk["params"]!["update"]!["content"]!["text"]!.GetValue<string>());

        // The agent got Coder's messages as they were sent.
        Assert.Equal(["initialize", "session/new", "session/prompt"], agent.Received.Select(m => m["method"]!.GetValue<string>()));
        Assert.Equal("Hi", agent.Received[2]["params"]!["prompt"]![0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Requests_from_the_agent_reach_coder_and_the_answers_go_back()
    {
        var agent = new FakeAgent();
        await using var client = new FakeClient(Cli, agent);

        await agent.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 7, ["method"] = "session/request_permission",
            ["params"] = new JsonObject { ["sessionId"] = "s1", ["options"] = new JsonArray(new JsonObject { ["optionId"] = "allow", ["kind"] = "allow_once" }) },
        });
        var permission = await client.NextAsync(m => m["method"]?.GetValue<string>() == "session/request_permission");
        Assert.Equal(7, permission["id"]!.GetValue<int>());

        await client.Bridge.FromClientAsync(FakeAgent.Result(permission["id"]!, new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = "allow" } }).ToJsonString());
        var answer = agent.Received.Single();
        Assert.Equal(7, answer["id"]!.GetValue<int>());
        Assert.Equal("allow", answer["result"]!["outcome"]!["optionId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Config_options_become_modes_and_models_for_coders_pickers()
    {
        var agent = new FakeAgent();
        agent.Respond = message => message["method"]?.GetValue<string>() == "session/new"
            ? [FakeAgent.Result(message["id"]!, NewSession("s1", ConfigOptions()))]
            : message["id"] is { } id && message["method"] is not null ? [FakeAgent.Result(id, new JsonObject())] : [];
        await using var client = new FakeClient(Cli, agent);

        var result = (await client.RequestAsync("session/new", new JsonObject { ["cwd"] = "C:/work" }))["result"]!;
        Assert.Equal("code", result["modes"]!["currentModeId"]!.GetValue<string>());
        Assert.Equal(["code", "plan"], result["modes"]!["availableModes"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()));
        Assert.Equal("Plans first", result["modes"]!["availableModes"]![1]!["description"]!.GetValue<string>());
        Assert.Equal("kilo/auto", result["models"]!["currentModelId"]!.GetValue<string>());
        Assert.Equal(["kilo/auto", "kilo/fast", "anthropic/sonnet"], result["models"]!["availableModels"]!.AsArray().Select(m => m!["modelId"]!.GetValue<string>()));
        Assert.NotNull(result["configOptions"]); // still there for clients that read them

        // Picking a mode or a model sets the option behind it.
        await client.RequestAsync("session/set_mode", new JsonObject { ["sessionId"] = "s1", ["modeId"] = "plan" });
        await client.RequestAsync("session/set_model", new JsonObject { ["sessionId"] = "s1", ["modelId"] = "anthropic/sonnet" });
        var setMode = agent.Received[^2];
        Assert.Equal("session/set_config_option", setMode["method"]!.GetValue<string>());
        Assert.Equal("mode", setMode["params"]!["configId"]!.GetValue<string>());
        Assert.Equal("plan", setMode["params"]!["value"]!.GetValue<string>());
        var setModel = agent.Received[^1];
        Assert.Equal("session/set_config_option", setModel["method"]!.GetValue<string>());
        Assert.Equal("model", setModel["params"]!["configId"]!.GetValue<string>());
        Assert.Equal("anthropic/sonnet", setModel["params"]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_mode_the_agent_changes_itself_moves_coders_mode_button()
    {
        var agent = new FakeAgent();
        agent.Respond = message => [FakeAgent.Result(message["id"]!, NewSession("s1", ConfigOptions()))];
        await using var client = new FakeClient(Cli, agent);
        await client.RequestAsync("session/new", new JsonObject { ["cwd"] = "C:/work" });

        await agent.SendAsync(FakeAgent.Update("s1", new JsonObject { ["sessionUpdate"] = "config_option_update", ["configOptions"] = ConfigOptions(mode: "plan")["configOptions"]!.DeepClone() }));
        var moved = await client.NextAsync(m => m["params"]?["update"]?["sessionUpdate"]?.GetValue<string>() == "current_mode_update");
        Assert.Equal("plan", moved["params"]!["update"]!["currentModeId"]!.GetValue<string>());
        Assert.Equal("s1", moved["params"]!["sessionId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Modes_and_models_the_agent_offers_itself_stay_and_are_listed_once()
    {
        var agent = new FakeAgent();
        agent.Respond = message => [FakeAgent.Result(message["id"]!, NewSession("s1", new JsonObject
        {
            ["modes"] = new JsonObject { ["currentModeId"] = "agent", ["availableModes"] = new JsonArray(new JsonObject { ["id"] = "agent", ["name"] = "Agent" }, new JsonObject { ["id"] = "plan", ["name"] = "Plan" }) },
            ["models"] = new JsonObject { ["currentModelId"] = "auto", ["availableModels"] = new JsonArray(new JsonObject { ["modelId"] = "auto", ["name"] = "Auto" }, new JsonObject { ["modelId"] = "auto", ["name"] = "Auto" }, new JsonObject { ["modelId"] = "gpt", ["name"] = "GPT" }) },
            ["configOptions"] = ConfigOptions()["configOptions"]!.DeepClone(),
        }))];
        await using var client = new FakeClient(Cli, agent);

        var result = (await client.RequestAsync("session/new", new JsonObject { ["cwd"] = "C:/work" }))["result"]!;
        Assert.Equal(["agent", "plan"], result["modes"]!["availableModes"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()));
        Assert.Equal(["auto", "gpt"], result["models"]!["availableModels"]!.AsArray().Select(m => m!["modelId"]!.GetValue<string>()));

        // The agent handles session/set_mode itself: it goes through unchanged.
        await client.RequestAsync("session/set_mode", new JsonObject { ["sessionId"] = "s1", ["modeId"] = "plan" });
        Assert.Equal("session/set_mode", agent.Received[^1]["method"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_load_without_a_session_id_in_its_answer_is_adapted_too()
    {
        var agent = new FakeAgent();
        agent.Respond = message => [FakeAgent.Result(message["id"]!, ConfigOptions())];
        await using var client = new FakeClient(Cli, agent);

        var result = (await client.RequestAsync("session/load", new JsonObject { ["sessionId"] = "old", ["cwd"] = "C:/work" }))["result"]!;
        Assert.Equal("code", result["modes"]!["currentModeId"]!.GetValue<string>());
        await client.RequestAsync("session/set_mode", new JsonObject { ["sessionId"] = "old", ["modeId"] = "plan" });
        Assert.Equal("session/set_config_option", agent.Received[^1]["method"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(-32000, "Authentication required")]
    [InlineData(-32603, "Not logged in. Run /login")]
    [InlineData(-32603, "Request failed with status 401")]
    public async Task A_sign_in_error_says_how_to_sign_in(int code, string message)
    {
        var agent = new FakeAgent();
        agent.Respond = request => request["method"]?.GetValue<string>() == "session/new" ? [FakeAgent.Error(request["id"]!, code, message)] : [];
        await using var client = new FakeClient(Cli, agent);

        var error = (await client.RequestAsync("session/new", new JsonObject { ["cwd"] = "C:/work" }))["error"]!;
        Assert.Equal(AcpBridge.AuthRequired, error["code"]!.GetValue<int>());
        var text = error["message"]!.GetValue<string>();
        Assert.StartsWith(message.TrimEnd('.'), text, StringComparison.Ordinal);
        Assert.Contains($"Sign in to {Cli.Name} first", text, StringComparison.Ordinal);
        Assert.Contains($"{Cli.Name}: Sign In", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Other_errors_pass_unchanged()
    {
        var agent = new FakeAgent();
        agent.Respond = request => [FakeAgent.Error(request["id"]!, -32602, "Invalid params: cwd")];
        await using var client = new FakeClient(Cli, agent);

        var error = (await client.RequestAsync("session/new", new JsonObject()))["error"]!;
        Assert.Equal(-32602, error["code"]!.GetValue<int>());
        Assert.Equal("Invalid params: cwd", error["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task When_the_agent_stops_mid_turn_the_turn_fails_with_what_it_said()
    {
        var agent = new FakeAgent { ErrorOutput = "TypeError: fetch failed\n" };
        agent.Respond = request => request["method"]?.GetValue<string>() == "session/prompt" ? [] : [FakeAgent.Result(request["id"]!, NewSession("s1"))];
        await using var client = new FakeClient(Cli, agent);
        await client.RequestAsync("session/new", new JsonObject { ["cwd"] = "C:/work" });

        var prompt = client.RequestAsync("session/prompt", new JsonObject { ["sessionId"] = "s1", ["prompt"] = new JsonArray() });
        agent.Stop();
        var error = (await prompt)["error"]!;
        Assert.Equal($"{Cli.Name} stopped: TypeError: fetch failed", error["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Cancel_goes_to_the_agent()
    {
        var agent = new FakeAgent();
        await using var client = new FakeClient(Cli, agent);

        await client.NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = "s1" });
        Assert.Equal("session/cancel", agent.Received.Single()["method"]!.GetValue<string>());
    }

    [Fact]
    public async Task Without_the_agent_installed_chats_open_and_sending_says_how_to_install_it()
    {
        await using var client = new FakeClient(Cli, agent: null);

        var initialize = (await client.RequestAsync("initialize", new JsonObject { ["protocolVersion"] = 1 }))["result"]!;
        Assert.Equal(1, initialize["protocolVersion"]!.GetValue<int>());
        Assert.Equal(Cli.Name, initialize["agentInfo"]!["title"]!.GetValue<string>());
        var session = (await client.RequestAsync("session/new", new JsonObject { ["cwd"] = "C:/work" }))["result"]!;
        Assert.False(string.IsNullOrEmpty(session["sessionId"]!.GetValue<string>()));
        Assert.NotNull((await client.RequestAsync("session/set_mode", new JsonObject { ["sessionId"] = "x", ["modeId"] = "plan" }))["result"]);

        var error = (await client.RequestAsync("session/prompt", new JsonObject { ["sessionId"] = "x", ["prompt"] = new JsonArray() }))["error"]!;
        var text = error["message"]!.GetValue<string>();
        Assert.Contains($"{Cli.Name} isn't installed", text, StringComparison.Ordinal);
        Assert.Contains($"npm install -g {Cli.NpmPackage}", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_prompt_that_needs_sign_in_first_is_answered_at_once_without_reaching_the_agent()
    {
        var agent = new FakeAgent();
        agent.Respond = request => [FakeAgent.Result(request["id"]!, NewSession("s1", ConfigOptions(model: "kilo/auto")))];
        await using var client = new FakeClient(Cli with { NeedsSignIn = model => model == "kilo/auto" }, agent);
        await client.RequestAsync("session/new", new JsonObject { ["cwd"] = "C:/work" });

        var error = (await client.RequestAsync("session/prompt", new JsonObject { ["sessionId"] = "s1", ["prompt"] = new JsonArray() }))["error"]!;
        Assert.Equal(AcpBridge.AuthRequired, error["code"]!.GetValue<int>());
        Assert.Contains($"Sign in to {Cli.Name} first", error["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(agent.Received, m => m["method"]?.GetValue<string>() == "session/prompt");

        // Another model (one the user has a key for) goes through.
        await client.RequestAsync("session/set_model", new JsonObject { ["sessionId"] = "s1", ["modelId"] = "anthropic/sonnet" });
        var prompt = await client.RequestAsync("session/prompt", new JsonObject { ["sessionId"] = "s1", ["prompt"] = new JsonArray() });
        Assert.Null(prompt["error"]);
        Assert.Contains(agent.Received, m => m["method"]?.GetValue<string>() == "session/prompt");
    }

    [Fact]
    public async Task A_real_process_is_read_line_by_line_with_its_errors_kept()
    {
        var (program, arguments) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "echo hello& echo oops 1>&2" })
            : ("/bin/sh", new[] { "-c", "echo hello; echo oops >&2" });
        await using var process = AgentProcess.Start(program, arguments);

        var lines = new List<string>();
        await foreach (var line in process.ReadLinesAsync())
        {
            lines.Add(line.Trim());
        }

        Assert.Equal("hello", Assert.Single(lines));
        for (var wait = 0; wait < 50 && process.ErrorOutput.Length == 0; wait++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken); // stderr is read on its own
        }

        Assert.Equal("oops", process.ErrorOutput.Trim());
    }
}
