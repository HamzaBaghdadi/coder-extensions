using System.Text.Json.Nodes;
using Coder.Extensions.AgentBridge;

namespace Coder.Extensions.AgentBridge.Tests;

/// <summary>An extension's commands over Coder's Editor API, against a fake Coder; run for each extension by a derived class.</summary>
public abstract class AgentIntegrationTests
{
    private readonly JsonRpcPeer _coder;
    private readonly List<(string Method, JsonObject Parameters)> _requests = [];
    private string? _installed = @"C:\Tools\agent.exe";
    private string? _npm = @"C:\Program Files\nodejs\npm.cmd";
    private string _answer = AgentIntegration.InstallAction;
    private bool _hasChat = true;

    protected AgentIntegrationTests()
    {
        JsonRpcPeer program = null!;
        _coder = new JsonRpcPeer(text =>
        {
            program.Receive(text);
            return Task.CompletedTask;
        });
        program = new JsonRpcPeer(text =>
        {
            _coder.Receive(text);
            return Task.CompletedTask;
        });
        _coder.Fallback = (method, parameters, _) =>
        {
            lock (_requests)
            {
                _requests.Add((method, parameters as JsonObject ?? []));
            }

            return method switch
            {
                "view/show" or "chat/addSelection" when !_hasChat => throw new RpcException(RpcException.MethodNotFound, method),
                "window/showMessageRequest" => Task.FromResult<JsonNode?>(new JsonObject { ["title"] = _answer }),
                _ => Task.FromResult<JsonNode?>(null),
            };
        };
        new AgentIntegration(Cli, program, () => _installed, () => _npm).Register(new TaskCompletionSource());
    }

    protected abstract AgentCli Cli { get; }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<JsonNode?> RunAsync(string command)
    {
        var initialize = await _coder.RequestAsync("initialize", new JsonObject { ["workspaceFolders"] = new JsonArray(@"C:\work\app") }, Token);
        await _coder.RequestAsync("commands/execute", new JsonObject { ["command"] = command }, Token);
        return initialize;
    }

    private JsonObject Request(string method)
    {
        lock (_requests)
        {
            return _requests.Last(r => r.Method == method).Parameters;
        }
    }

    private static string Args(JsonObject terminal) => string.Join(' ', terminal["args"]!.AsArray().Select(a => a!.GetValue<string>()));

    [Fact]
    public async Task Initialize_names_the_extension_and_its_version()
    {
        var info = await RunAsync(Cli.OpenCommand);
        Assert.Equal(Cli.CommandPrefix, info!["name"]!.GetValue<string>());
        Assert.Equal("1.0.0", info["version"]!.GetValue<string>());
    }

    [Fact]
    public async Task Open_shows_the_chat_tab()
    {
        await RunAsync(Cli.OpenCommand);
        Assert.Equal(Cli.ViewId, Request("view/show")["view"]!.GetValue<string>());
    }

    [Fact]
    public async Task Open_in_an_older_coder_runs_the_agent_in_the_tabs_terminal()
    {
        _hasChat = false;
        await RunAsync(Cli.OpenCommand);

        var terminal = Request("terminal/create");
        Assert.Equal(@"C:\Tools\agent.exe", terminal["program"]!.GetValue<string>());
        Assert.Equal(@"C:\work\app", terminal["cwd"]!.GetValue<string>());
        Assert.Equal(Cli.ViewId, terminal["view"]!.GetValue<string>());
        Assert.Equal(Cli.Name, terminal["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task Sign_in_runs_the_agents_sign_in_in_its_tab()
    {
        await RunAsync(Cli.SignInCommand);

        var terminal = Request("terminal/create");
        Assert.Equal(@"C:\Tools\agent.exe", terminal["program"]!.GetValue<string>());
        Assert.Equal(string.Join(' ', Cli.SignInArguments ?? []), Args(terminal));
        Assert.Equal(string.Join(' ', [@"C:\Tools\agent.exe", .. Cli.SignInArguments ?? []]), terminal["command"]!.GetValue<string>());
    }

    [Fact]
    public async Task Without_the_agent_the_terminal_installs_it_when_the_user_says_so()
    {
        _installed = null;
        await RunAsync(Cli.OpenTerminalCommand);

        Assert.Contains(Cli.Name, Request("window/showMessageRequest")["message"]!.GetValue<string>(), StringComparison.Ordinal);
        var terminal = Request("terminal/create");
        Assert.Contains(Cli.InstallCommand, Args(terminal), StringComparison.Ordinal);
        Assert.True(terminal["replace"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Without_the_agent_and_a_no_it_shows_how_to_install_it()
    {
        (_installed, _answer) = (null, "Not Now");
        await RunAsync(Cli.OpenTerminalCommand);

        var terminal = Request("terminal/create");
        Assert.Null(terminal["program"]);
        Assert.Contains(Cli.InstallCommand, terminal["message"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_node_it_explains_what_to_install()
    {
        (_installed, _npm) = (null, null);
        await RunAsync(Cli.OpenTerminalCommand);

        var terminal = Request("terminal/create");
        Assert.Null(terminal["program"]);
        Assert.Contains("Node.js", terminal["message"]!.GetValue<string>(), StringComparison.Ordinal);
        lock (_requests)
        {
            Assert.DoesNotContain(_requests, r => r.Method == "window/showMessageRequest"); // nothing to install it with
        }
    }

    [Fact]
    public async Task Add_selection_goes_to_the_chat()
    {
        await RunAsync(Cli.AddSelectionCommand);
        Assert.Equal(Cli.ViewId, Request("chat/addSelection")["view"]!.GetValue<string>());
    }

    [Fact]
    public async Task Add_selection_in_an_older_coder_says_what_it_needs()
    {
        _hasChat = false;
        await RunAsync(Cli.AddSelectionCommand);
        Assert.Contains("Semi Coder 0.7.0", Request("window/showMessage")["text"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unknown_command_fails()
    {
        await _coder.RequestAsync("initialize", new JsonObject(), Token);
        await Assert.ThrowsAsync<RpcException>(() => _coder.RequestAsync("commands/execute", new JsonObject { ["command"] = "other.thing" }, Token));
    }

    [Fact]
    public void Npms_shim_runs_as_the_node_script_its_package_names()
    {
        var folder = Directory.CreateTempSubdirectory("agent-npm-").FullName;
        try
        {
            // A global install: the shim, node_modules/<package> beside it, and node.exe (nvm and the like).
            var shim = Path.Combine(folder, Cli.Command + ".cmd");
            File.WriteAllText(shim, "@echo off");
            var package = Path.Combine([folder, "node_modules", .. Cli.NpmPackage.Split('/')]);
            Directory.CreateDirectory(Path.Combine(package, "dist"));
            File.WriteAllText(Path.Combine(package, "package.json"), new JsonObject { ["name"] = Cli.NpmPackage, ["bin"] = new JsonObject { [Cli.Command] = "./dist/cli.js" } }.ToJsonString());
            var script = Path.Combine(package, "dist", "cli.js");
            File.WriteAllText(script, string.Empty);
            File.WriteAllText(Path.Combine(folder, "node.exe"), string.Empty);

            var (program, arguments) = Cli.Launch(shim);
            Assert.Equal(Path.Combine(folder, "node.exe"), program);
            Assert.Equal([script], arguments);
            Assert.Equal("agent.exe", Cli.Launch("agent.exe").Program);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_shim_without_its_package_runs_through_cmd()
    {
        var (program, arguments) = Cli.Launch(@"C:\nowhere\" + Cli.Command + ".cmd");
        Assert.Equal("cmd.exe", program);
        Assert.Equal(["/c", @"C:\nowhere\" + Cli.Command + ".cmd"], arguments);
    }
}
