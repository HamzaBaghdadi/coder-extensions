using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;

namespace Coder.Extensions.AgentBridge;

/// <summary>
/// The program of an extension that brings an ACP agent into Coder. With <c>--acp</c> it is the agent behind the
/// extension's chat tab (<see cref="AcpBridge"/> in front of the agent's own program); otherwise it speaks Coder's
/// Editor API and runs the extension's commands (<see cref="AgentIntegration"/>).
/// </summary>
public static class BridgeMain
{
    public static Task<int> RunAsync(AgentCli cli, string[] args) => args.Contains("--acp") ? RunAgentAsync(cli) : RunCommandsAsync(cli);

    private static async Task<int> RunAgentAsync(AgentCli cli)
    {
        var output = Console.OpenStandardOutput();
        var writing = new SemaphoreSlim(1, 1);
        async Task ToClient(string json)
        {
            var line = Encoding.UTF8.GetBytes(json + "\n");
            await writing.WaitAsync();
            try
            {
                await output.WriteAsync(line);
                await output.FlushAsync();
            }
            finally
            {
                writing.Release();
            }
        }

        IAgentProcess? agent = null;
        if (cli.Find() is { } path)
        {
            var (program, prefix) = cli.Launch(path);
            try
            {
                agent = AgentProcess.Start(program, [.. prefix, .. cli.AcpArguments]);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                Console.Error.WriteLine($"{cli.Name} didn't start: {exception.Message}");
            }
        }

        var bridge = new AcpBridge(cli, ToClient, agent);
        var fromAgent = agent is null ? Task.CompletedTask : Task.Run(bridge.ForwardAgentOutputAsync);

        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var fromClient = Task.Run(async () =>
        {
            try
            {
                while (await input.ReadLineAsync() is { } line)
                {
                    if (line.Trim().Length > 0)
                    {
                        await bridge.FromClientAsync(line);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                Console.Error.WriteLine($"The client's connection broke: {exception.Message}");
            }
        });

        // Coder closed the connection (ACP's way to end), or the agent ended.
        await Task.WhenAny(fromClient, agent is null ? fromClient : fromAgent);
        if (agent is not null)
        {
            await agent.DisposeAsync();
        }

        return 0;
    }

    private static async Task<int> RunCommandsAsync(AgentCli cli)
    {
        var stdio = new ContentLengthStream(Console.OpenStandardInput(), Console.OpenStandardOutput());
        var coder = new JsonRpcPeer(stdio.WriteAsync);
        var exit = new TaskCompletionSource();
        new AgentIntegration(cli, coder).Register(exit);
        var reading = Task.Run(async () =>
        {
            try
            {
                while (await stdio.ReadAsync() is { } message)
                {
                    coder.Receive(message);
                }
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException)
            {
                Console.Error.WriteLine($"Semi Coder's connection broke: {exception.Message}");
            }
        });

        await Task.WhenAny(reading, exit.Task);
        coder.Close();
        return 0;
    }
}

/// <summary>The extension's commands: open its chat, open the agent in a terminal (installing it when needed), sign in, add the selection.</summary>
/// <param name="find">Finds the agent's command (null: not installed); tests replace it.</param>
/// <param name="findNpm">Finds npm (null: no Node.js); tests replace it.</param>
public sealed class AgentIntegration(AgentCli cli, JsonRpcPeer coder, Func<string?>? find = null, Func<string?>? findNpm = null)
{
    public const string InstallAction = "Install";

    /// <summary>The program's version (this file is compiled into each extension's program).</summary>
    private static readonly string Version = typeof(AgentIntegration).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0.0";

    private readonly Func<string?> _find = find ?? cli.Find;
    private readonly Func<string?> _findNpm = findNpm ?? AgentCli.FindNpm;
    private List<string> _folders = [];
    private bool _showingHelp;

    public void Register(TaskCompletionSource exit)
    {
        coder.OnRequest("initialize", (p, _) =>
        {
            _folders = Folders(p?["workspaceFolders"]);
            return Task.FromResult<JsonNode?>(new JsonObject { ["name"] = cli.CommandPrefix, ["version"] = Version });
        });
        coder.OnNotification("initialized", _ => { });
        coder.OnRequest("commands/execute", async (p, token) =>
        {
            await ExecuteAsync(p?["command"]?.GetValue<string>(), token);
            return null;
        });
        coder.OnRequest("shutdown", (_, _) => Task.FromResult<JsonNode?>(null));
        coder.OnNotification("exit", _ => exit.TrySetResult());
        coder.OnNotification("workspace/foldersChanged", p => _folders = Folders(p?["folders"]));
    }

    private static List<string> Folders(JsonNode? list) =>
        [.. (list as JsonArray ?? []).Select(f => f is JsonValue value && value.TryGetValue<string>(out var path) ? path : null).OfType<string>()];

    private async Task ExecuteAsync(string? command, CancellationToken cancellationToken)
    {
        if (command == cli.OpenCommand)
        {
            try
            {
                await coder.RequestAsync("view/show", new JsonObject { ["view"] = cli.ViewId }, cancellationToken);
            }
            catch (RpcException)
            {
                await OpenTerminalAsync([], cancellationToken); // a Coder before chat views: the tab is a terminal
            }
        }
        else if (command == cli.OpenTerminalCommand)
        {
            await OpenTerminalAsync([], cancellationToken);
        }
        else if (command == cli.SignInCommand)
        {
            await OpenTerminalAsync(cli.SignInArguments ?? [], cancellationToken);
        }
        else if (command == cli.AddSelectionCommand)
        {
            try
            {
                await coder.RequestAsync("chat/addSelection", new JsonObject { ["view"] = cli.ViewId }, cancellationToken);
            }
            catch (RpcException)
            {
                await coder.RequestAsync("window/showMessage", new JsonObject { ["text"] = $"Open the {cli.Name} tab first; adding the selection to its chat needs Semi Coder 0.7.0 or later." }, cancellationToken);
            }
        }
        else
        {
            throw new RpcException(RpcException.MethodNotFound, $"Unknown command {command}");
        }
    }

    /// <summary>
    /// The agent's own interface (or its sign-in) in a terminal in the extension's tab. Without it installed,
    /// Coder asks whether to install it with npm; no (or no npm) shows how to install it by hand.
    /// </summary>
    private async Task OpenTerminalAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var request = new JsonObject { ["name"] = cli.Name, ["view"] = cli.ViewId, ["cwd"] = _folders.FirstOrDefault() };
        if (_find() is { } path)
        {
            var (program, prefix) = cli.Launch(path);
            request["program"] = program;
            request["args"] = new JsonArray([.. prefix.Concat(arguments).Select(a => (JsonNode)a)]);
            request["command"] = string.Join(' ', [AgentCli.TypedCommand(path), .. arguments]);
            request["replace"] = _showingHelp;
            _showingHelp = false;
        }
        else if (_findNpm() is not null && await AskToInstallAsync(cancellationToken))
        {
            var (program, installArguments) = cli.InstallThenRun();
            request["program"] = program;
            request["args"] = new JsonArray([.. installArguments.Select(a => (JsonNode)a)]);
            request["message"] = $"Installing {cli.Name} with npm. It starts here when it's done; the first time, {cli.SignIn}";
            request["replace"] = true;
            _showingHelp = false;
        }
        else
        {
            request["message"] = InstallHelp(_findNpm() is not null);
            _showingHelp = true;
        }

        await coder.RequestAsync("terminal/create", request, cancellationToken);
    }

    private async Task<bool> AskToInstallAsync(CancellationToken cancellationToken)
    {
        try
        {
            var answer = await coder.RequestAsync("window/showMessageRequest", new JsonObject
            {
                ["message"] = $"{cli.Name} isn't installed. Install it now?",
                ["detail"] = $"Semi Coder will run \"{cli.InstallCommand}\" in the {cli.Name} tab, then start it.",
                ["actions"] = new JsonArray(new JsonObject { ["title"] = InstallAction }, new JsonObject { ["title"] = "Not Now" }),
            }, cancellationToken);
            return answer?["title"]?.GetValue<string>() == InstallAction;
        }
        catch (RpcException)
        {
            return false;
        }
    }

    internal string InstallHelp(bool hasNpm) => hasNpm
        ? $"{cli.Name} isn't installed yet. Run this in the terminal below to install it:\n\n    {cli.InstallCommand}\n\nThen run \"{cli.Name}: Open in Terminal\". More: {cli.Website}"
        : $"{cli.Name} isn't installed yet. It installs with npm, which comes with Node.js (https://nodejs.org). Install Node.js, then run:\n\n    {cli.InstallCommand}\n\nThen run \"{cli.Name}: Open in Terminal\". More: {cli.Website}";
}
