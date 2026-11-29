using System.Text.Json.Nodes;
using Coder.Extensions.AgentBridge;
using Coder.Extensions.AgentBridge.Tests;

namespace KiloCode.Tests;

public sealed class KiloCodeBridgeTests : AcpBridgeTests
{
    // Signed in, so the shared tests' prompts reach the fake agent (the sign-in check has its own tests below).
    protected override AgentCli Cli => Program.Cli with { NeedsSignIn = model => KiloAuth.NeedsSignIn(model, new HashSet<string> { "kilo" }) };
}

public sealed class KiloCodeIntegrationTests : AgentIntegrationTests
{
    protected override AgentCli Cli => Program.Cli;
}

/// <summary>What is particular to Kilo's CLI (<c>kilo acp</c>): its sign-in, read from its auth.json.</summary>
public sealed class KiloCodeTests
{
    private static readonly HashSet<string> SignedOut = [];

    [Fact]
    public void Runs_kilo_acp_and_signs_in_with_kilo_auth_login()
    {
        Assert.Equal("kilo", Program.Cli.Command);
        Assert.Equal(["acp"], Program.Cli.AcpArguments);
        Assert.Equal(["auth", "login"], Program.Cli.SignInArguments);
        Assert.Equal("npm install -g @kilocode/cli", Program.Cli.InstallCommand);
        Assert.NotNull(Program.Cli.NeedsSignIn);
    }

    [Theory]
    [InlineData("kilo/kilo-auto/free", "", true)] // signed out, a Kilo Gateway model: Kilo would wait without a word
    [InlineData("kilo/anthropic/claude-sonnet-5", "kilo", false)]
    [InlineData("kilo/anthropic/claude-sonnet-5", "anthropic", true)] // a key for Anthropic, but this model goes through Kilo
    [InlineData("anthropic/claude-sonnet-5", "anthropic", false)] // the user's own provider
    [InlineData(null, "", true)]
    [InlineData(null, "openrouter", false)]
    public void Needs_sign_in_only_for_kilo_gateway_models_without_a_kilo_sign_in(string? model, string providers, bool needed)
    {
        var signedIn = providers.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(needed, KiloAuth.NeedsSignIn(model, signedIn));
    }

    [Fact]
    public void Reads_the_providers_from_auth_json_and_nothing_when_it_is_missing_or_broken()
    {
        var folder = Directory.CreateTempSubdirectory("kilo-auth-").FullName;
        try
        {
            var path = Path.Combine(folder, "auth.json");
            Assert.Empty(KiloAuth.Providers(path));

            File.WriteAllText(path, """{ "kilo": { "type": "oauth" }, "anthropic": { "type": "api" }, "note": "x" }""");
            Assert.Equal(["anthropic", "kilo"], KiloAuth.Providers(path).Order());

            File.WriteAllText(path, "{ not json");
            Assert.Empty(KiloAuth.Providers(path));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Auth_json_is_where_kilo_keeps_it()
    {
        var path = KiloAuth.DefaultPath();
        Assert.EndsWith(Path.Combine("kilo", "auth.json"), path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signed_out_a_message_says_to_sign_in_at_once_instead_of_waiting_forever()
    {
        var agent = new FakeAgent();
        agent.Respond = message => message["method"]?.GetValue<string>() switch
        {
            "session/new" => [FakeAgent.Result(message["id"]!, KiloSession("kilo/google/gemini-3-pro-image"))],
            "session/prompt" => [], // what Kilo does signed out: nothing
            _ => [FakeAgent.Result(message["id"]!, new JsonObject())],
        };
        await using var client = new FakeClient(Program.Cli with { NeedsSignIn = model => KiloAuth.NeedsSignIn(model, SignedOut) }, agent);

        var session = (await client.RequestAsync("session/new", new JsonObject { ["cwd"] = "C:/work" }))["result"]!;
        Assert.Equal(["code", "ask"], session["modes"]!["availableModes"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()));
        Assert.Equal("kilo/google/gemini-3-pro-image", session["models"]!["currentModelId"]!.GetValue<string>());

        var error = (await client.RequestAsync("session/prompt", new JsonObject { ["sessionId"] = "ses_1", ["prompt"] = new JsonArray() }))["error"]!;
        Assert.Equal(AcpBridge.AuthRequired, error["code"]!.GetValue<int>());
        Assert.Contains("kilo auth login", error["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("Kilo Code: Sign In", error["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(agent.Received, m => m["method"]?.GetValue<string>() == "session/prompt");

        // Picking the model of a provider the user connected sends it.
        await client.RequestAsync("session/set_model", new JsonObject { ["sessionId"] = "ses_1", ["modelId"] = "anthropic/claude-sonnet-5" });
        Assert.Equal("session/set_config_option", agent.Received[^1]["method"]!.GetValue<string>());
        _ = client.RequestAsync("session/prompt", new JsonObject { ["sessionId"] = "ses_1", ["prompt"] = new JsonArray() });
        for (var wait = 0; wait < 100 && !agent.Received.Any(m => m["method"]?.GetValue<string>() == "session/prompt"); wait++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.Contains(agent.Received, m => m["method"]?.GetValue<string>() == "session/prompt");
    }

    /// <summary>A <c>session/new</c> answer shaped like Kilo's: everything in config options.</summary>
    private static JsonObject KiloSession(string model) => new()
    {
        ["sessionId"] = "ses_1",
        ["configOptions"] = new JsonArray(
            new JsonObject
            {
                ["id"] = "model", ["name"] = "Model", ["category"] = "model", ["type"] = "select", ["currentValue"] = model,
                ["options"] = new JsonArray(
                    new JsonObject { ["value"] = "kilo/google/gemini-3-pro-image", ["name"] = "Kilo Gateway/Google: Gemini 3 Pro Image" },
                    new JsonObject { ["value"] = "anthropic/claude-sonnet-5", ["name"] = "Anthropic/Claude Sonnet 5" }),
            },
            new JsonObject { ["id"] = "effort", ["name"] = "Effort", ["category"] = "thought_level", ["type"] = "select", ["currentValue"] = "medium", ["options"] = new JsonArray(new JsonObject { ["value"] = "medium", ["name"] = "Medium" }) },
            new JsonObject
            {
                ["id"] = "mode", ["name"] = "Mode", ["category"] = "mode", ["type"] = "select", ["currentValue"] = "code",
                ["options"] = new JsonArray(new JsonObject { ["value"] = "code", ["name"] = "Code" }, new JsonObject { ["value"] = "ask", ["name"] = "Ask" }),
            }),
    };
}
