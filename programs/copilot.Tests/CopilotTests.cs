using System.Text.Json.Nodes;
using Coder.Extensions.AgentBridge;
using Coder.Extensions.AgentBridge.Tests;

namespace Copilot.Tests;

public sealed class CopilotBridgeTests : AcpBridgeTests
{
    protected override AgentCli Cli => Program.Cli;
}

public sealed class CopilotIntegrationTests : AgentIntegrationTests
{
    protected override AgentCli Cli => Program.Cli;
}

/// <summary>What is particular to GitHub Copilot's CLI (<c>copilot --acp</c>), from what it sends.</summary>
public sealed class CopilotTests
{
    [Fact]
    public void Runs_copilot_as_an_acp_agent_and_signs_in_with_copilot_login()
    {
        Assert.Equal("copilot", Program.Cli.Command);
        Assert.Equal(["--acp"], Program.Cli.AcpArguments);
        Assert.Equal(["login"], Program.Cli.SignInArguments);
        Assert.Equal("npm install -g @github/copilot", Program.Cli.InstallCommand);
        Assert.Null(Program.Cli.NeedsSignIn); // Copilot says itself when it needs a sign-in
    }

    [Fact]
    public async Task Copilots_session_keeps_its_modes_and_lists_auto_once()
    {
        const string Agent = "https://agentclientprotocol.com/protocol/session-modes#agent";
        const string Plan = "https://agentclientprotocol.com/protocol/session-modes#plan";
        var agent = new FakeAgent();
        agent.Respond = message => [FakeAgent.Result(message["id"]!, new JsonObject
        {
            ["sessionId"] = "c1",
            ["modes"] = new JsonObject
            {
                ["currentModeId"] = Agent,
                ["availableModes"] = new JsonArray(new JsonObject { ["id"] = Agent, ["name"] = "Agent" }, new JsonObject { ["id"] = Plan, ["name"] = "Plan" }),
            },
            ["models"] = new JsonObject
            {
                ["currentModelId"] = "auto",
                ["availableModels"] = new JsonArray(
                    new JsonObject { ["modelId"] = "auto", ["name"] = "Auto", ["description"] = "Let Copilot pick the best model" },
                    new JsonObject { ["modelId"] = "auto", ["name"] = "Auto", ["_meta"] = new JsonObject { ["copilotUsage"] = "1x" } }),
            },
            ["configOptions"] = new JsonArray(
                new JsonObject { ["type"] = "select", ["id"] = "mode", ["category"] = "mode", ["currentValue"] = Agent, ["options"] = new JsonArray(new JsonObject { ["value"] = Agent, ["name"] = "Agent" }) },
                new JsonObject { ["type"] = "select", ["id"] = "allow_all", ["category"] = "permissions", ["currentValue"] = "off", ["options"] = new JsonArray(new JsonObject { ["value"] = "off", ["name"] = "Off" }) }),
        })];
        await using var client = new FakeClient(Program.Cli, agent);

        var result = (await client.RequestAsync("session/new", new JsonObject { ["cwd"] = "C:/work" }))["result"]!;
        Assert.Equal([Agent, Plan], result["modes"]!["availableModes"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()));
        var auto = Assert.Single(result["models"]!["availableModels"]!.AsArray());
        Assert.Equal("Let Copilot pick the best model", auto!["description"]!.GetValue<string>());

        // Copilot answers session/set_mode itself.
        await client.RequestAsync("session/set_mode", new JsonObject { ["sessionId"] = "c1", ["modeId"] = Plan });
        Assert.Equal("session/set_mode", agent.Received[^1]["method"]!.GetValue<string>());
    }

    [Fact]
    public async Task Signed_out_copilot_says_to_run_copilot_login()
    {
        var agent = new FakeAgent();
        agent.Respond = message => [FakeAgent.Error(message["id"]!, -32000, "Authentication required")];
        await using var client = new FakeClient(Program.Cli, agent);

        var error = (await client.RequestAsync("session/new", new JsonObject { ["cwd"] = "C:/work" }))["error"]!;
        Assert.Equal(-32000, error["code"]!.GetValue<int>());
        Assert.Contains("copilot login", error["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("GitHub Copilot: Sign In", error["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }
}
