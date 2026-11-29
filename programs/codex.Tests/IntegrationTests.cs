using System.Text.Json.Nodes;

namespace Codex.Tests;

/// <summary>The extension's commands over Coder's Editor API, against a fake Coder.</summary>
public sealed class IntegrationTests
{
    private readonly JsonRpcPeer _coder;
    private readonly JsonRpcPeer _program;
    private readonly List<(string Method, JsonObject Parameters)> _requests = [];
    private string? _codex = @"C:\Tools\codex.exe";
    private string? _npm = @"C:\Program Files\nodejs\npm.cmd";
    private string _answer = Integration.InstallAction;
    private bool _hasChat = true;

    public IntegrationTests()
    {
        _coder = new JsonRpcPeer(text =>
        {
            _program!.Receive(text);
            return Task.CompletedTask;
        });
        _program = new JsonRpcPeer(text =>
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
                "view/show" when !_hasChat => throw new RpcException(RpcException.MethodNotFound, method),
                "window/showMessageRequest" => Task.FromResult<JsonNode?>(new JsonObject { ["title"] = _answer }),
                _ => Task.FromResult<JsonNode?>(null),
            };
        };
        new Integration(_program, () => _codex, () => _npm).Register(new TaskCompletionSource());
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task RunAsync(string command)
    {
        await _coder.RequestAsync("initialize", new JsonObject { ["workspaceFolders"] = new JsonArray(@"C:\work\app") }, Token);
        await _coder.RequestAsync("commands/execute", new JsonObject { ["command"] = command }, Token);
    }

    private JsonObject Request(string method)
    {
        lock (_requests)
        {
            return _requests.Last(r => r.Method == method).Parameters;
        }
    }

    [Fact]
    public async Task Open_shows_the_chat_tab()
    {
        await RunAsync(Integration.OpenCommand);
        Assert.Equal(Integration.ViewId, Request("view/show")["view"]!.GetValue<string>());
    }

    [Fact]
    public async Task Open_in_an_older_coder_runs_codex_in_the_tabs_terminal()
    {
        _hasChat = false;
        await RunAsync(Integration.OpenCommand);

        var terminal = Request("terminal/create");
        Assert.Equal(@"C:\Tools\codex.exe", terminal["program"]!.GetValue<string>());
        Assert.Equal(@"C:\work\app", terminal["cwd"]!.GetValue<string>());
        Assert.Equal(Integration.ViewId, terminal["view"]!.GetValue<string>());
    }

    [Fact]
    public async Task Without_codex_the_terminal_installs_it_when_the_user_says_so()
    {
        _codex = null;
        await RunAsync(Integration.OpenTerminalCommand);

        var terminal = Request("terminal/create");
        Assert.Contains(CodexCli.InstallCommand, string.Join(' ', terminal["args"]!.AsArray().Select(a => a!.GetValue<string>())), StringComparison.Ordinal);
        Assert.True(terminal["replace"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Without_node_it_explains_what_to_install()
    {
        (_codex, _npm) = (null, null);
        await RunAsync(Integration.OpenTerminalCommand);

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
        await RunAsync(Integration.AddSelectionCommand);
        Assert.Equal(Integration.ViewId, Request("chat/addSelection")["view"]!.GetValue<string>());
    }

    [Fact]
    public void Npms_shim_runs_as_the_node_script_it_starts()
    {
        var folder = Directory.CreateTempSubdirectory("codex-npm-").FullName;
        try
        {
            var shim = Path.Combine(folder, "codex.cmd");
            File.WriteAllText(shim, "@echo off");
            var script = Path.Combine(folder, "node_modules", "@openai", "codex", "bin", "codex.js");
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            File.WriteAllText(script, string.Empty);
            File.WriteAllText(Path.Combine(folder, "node.exe"), string.Empty);

            var (program, arguments) = CodexCli.Launch(shim);
            Assert.Equal(Path.Combine(folder, "node.exe"), program);
            Assert.Equal([script], arguments);
            Assert.Equal("codex.exe", CodexCli.Launch("codex.exe").Program);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
