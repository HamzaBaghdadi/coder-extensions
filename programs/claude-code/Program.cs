using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;

namespace ClaudeCode;

/// <summary>
/// Coder starts this program for the Claude Code extension. It talks to Coder on stdio (Coder's Editor
/// API) and serves Claude Code's IDE protocol on a localhost WebSocket, announced in a lock file, so that
/// <c>claude</c> sees the open files and selection, reads diagnostics, and proposes edits as diffs in Coder.
/// </summary>
public static class Program
{
    public static async Task<int> Main()
    {
        var coderPid = int.TryParse(Environment.GetEnvironmentVariable("CODER_PID"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ? pid : Environment.ProcessId;
        var stdio = new ContentLengthStream(Console.OpenStandardInput(), Console.OpenStandardOutput());
        var coder = new JsonRpcPeer(stdio.WriteAsync);
        await using var integration = new Integration(coder, coderPid, LockFile.DefaultFolder());
        var exit = new TaskCompletionSource();
        integration.Register(exit);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => integration.RemoveLockFile(); // never leave a lock pointing at nothing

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
                Log.Write($"Coder's connection broke: {exception.Message}");
            }
        });

        await Task.WhenAny(reading, exit.Task); // Coder said exit, or Coder is gone
        coder.Close();
        return 0;
    }
}

/// <summary>Everything between Coder and Claude Code; one per run.</summary>
public sealed class Integration(JsonRpcPeer coder, int coderPid, string lockFolder) : IAsyncDisposable
{
    public const string OpenCommand = "claude-code.open";
    public const string AddSelectionCommand = "claude-code.addSelection";
    private static readonly string Version = typeof(Integration).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0.0";

    private readonly SelectionTracker _selection = new();
    private readonly string _token = Guid.NewGuid().ToString();
    private IdeServer? _server;
    private LockFile? _lockFile;
    private List<string> _folders = [];

    public int? Port => _server?.Port;

    public string Token => _token;

    public IdeServer? Server => _server;

    public void Register(TaskCompletionSource exit)
    {
        coder.OnRequest("initialize", (p, _) =>
        {
            _folders = (p?["workspaceFolders"] as JsonArray ?? []).Select(f => f!.GetValue<string>()).ToList();
            Start();
            return Task.FromResult<JsonNode?>(new JsonObject { ["name"] = "claude-code", ["version"] = Version });
        });
        coder.OnNotification("initialized", _ => { });
        coder.OnRequest("commands/execute", async (p, token) =>
        {
            await ExecuteAsync(p?["command"]?.GetValue<string>(), token);
            return null;
        });
        coder.OnRequest("shutdown", async (_, _) =>
        {
            await DisposeAsync();
            return null;
        });
        coder.OnNotification("exit", _ => exit.TrySetResult());
        coder.OnNotification("workspace/foldersChanged", p =>
        {
            _folders = (p?["folders"] as JsonArray ?? []).Select(f => f!.GetValue<string>()).ToList();
            _lockFile?.Write(_folders);
        });
        coder.OnNotification("editor/selectionChanged", p =>
        {
            if (p is JsonObject selection && selection["path"] is not null)
            {
                _selection.Update(selection);
                var shown = Tools.Selection(selection);
                shown.Remove("success");
                _ = _server?.BroadcastAsync("selection_changed", shown);
            }
        });
    }

    /// <summary>Starts the WebSocket server and announces it in the lock file.</summary>
    private void Start()
    {
        if (_server is not null)
        {
            return;
        }

        var tools = new Tools(coder, _selection);
        _server = new IdeServer(_token, client => Serve(client, tools));
        _lockFile = new LockFile(lockFolder, _server.Port, coderPid, _token);
        LockFile.RemoveStale(lockFolder, coderPid, _lockFile.Path);
        _lockFile.Write(_folders);
        Log.Write($"Listening on 127.0.0.1:{_server.Port.ToString(CultureInfo.InvariantCulture)}; lock file {_lockFile.Path}");
    }

    /// <summary>The MCP side of one Claude Code session.</summary>
    private void Serve(IdeClient client, Tools tools)
    {
        var rpc = client.Rpc;
        rpc.OnRequest("initialize", (_, _) => Task.FromResult<JsonNode?>(new JsonObject
        {
            ["protocolVersion"] = "2024-11-05",
            ["capabilities"] = new JsonObject
            {
                ["logging"] = new JsonObject(),
                ["prompts"] = new JsonObject { ["listChanged"] = true },
                ["tools"] = new JsonObject { ["listChanged"] = true },
            },
            ["serverInfo"] = new JsonObject { ["name"] = "coder-claude-code", ["version"] = Version },
        }));
        rpc.OnNotification("notifications/initialized", _ => { });
        rpc.OnNotification("ide_connected", parameters =>
        {
            Log.Write("Claude Code connected.");
            if (_selection.Latest is { } latest)
            {
                var shown = Tools.Selection(latest);
                shown.Remove("success");
                _ = rpc.Notify("selection_changed", shown);
            }
        });
        rpc.OnRequest("tools/list", (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["tools"] = tools.List() }));
        rpc.OnRequest("tools/call", tools.CallAsync);
        rpc.OnRequest("prompts/list", (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["prompts"] = new JsonArray() }));
        rpc.OnRequest("resources/list", (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["resources"] = new JsonArray() }));
    }

    private async Task ExecuteAsync(string? command, CancellationToken cancellationToken)
    {
        switch (command)
        {
            case OpenCommand:
                await OpenTerminalAsync(cancellationToken);
                break;
            case AddSelectionCommand:
                await AddSelectionAsync(cancellationToken);
                break;
            default:
                throw new RpcException(RpcException.MethodNotFound, $"Unknown command {command}");
        }
    }

    /// <summary>
    /// Claude Code in its tab in Coder's secondary side bar: a terminal running <c>claude</c> with the variables
    /// that connect it to Coder at once. When it is already open, Coder just shows it. Without the CLI, the tab
    /// opens a shell that explains how to install it, and the next time (once installed) Claude replaces it.
    /// </summary>
    private async Task OpenTerminalAsync(CancellationToken cancellationToken)
    {
        if (_server is null)
        {
            throw new RpcException(RpcException.InternalError, "Not started yet.");
        }

        var request = new JsonObject
        {
            ["name"] = "Claude Code",
            ["view"] = ViewId,
            ["cwd"] = _folders.FirstOrDefault(),
            ["env"] = new JsonObject
            {
                ["CLAUDE_CODE_SSE_PORT"] = _server.Port.ToString(CultureInfo.InvariantCulture),
                ["ENABLE_IDE_INTEGRATION"] = "true",
            },
        };
        if (ClaudeCli.CommandLine() is { } commandLine)
        {
            request["command"] = commandLine;
            request["replace"] = _showingInstallHelp; // the help shell gives way to Claude
            _showingInstallHelp = false;
        }
        else
        {
            request["message"] = InstallHelp;
            _showingInstallHelp = true;
        }

        await coder.RequestAsync("terminal/create", request, cancellationToken);
    }

    public const string ViewId = "claude-code.view";

    private bool _showingInstallHelp;

    /// <summary>Shown above the tab's terminal when the CLI is missing (plain text: Coder shows it as a banner); the shell below can run the install command.</summary>
    private static string InstallHelp =>
        "Claude Code isn't installed yet. Run this in the terminal below to install it:\n\n    "
        + (OperatingSystem.IsWindows() ? "irm https://claude.ai/install.ps1 | iex" : "curl -fsSL https://claude.ai/install.sh | bash")
        + "\n\nThen run \"claude\" once to sign in, and press Ctrl+Escape to start Claude here, connected to Coder. More: https://claude.com/claude-code";

    /// <summary>Puts the selected lines into Claude's prompt as <c>@file#L3-9</c>.</summary>
    private async Task AddSelectionAsync(CancellationToken cancellationToken)
    {
        if (_server is null || _server.Clients.Count == 0)
        {
            await ShowAsync("Claude Code isn't connected: open the Claude Code tab first (Ctrl+Escape).", cancellationToken);
            return;
        }

        if (await coder.RequestAsync("editor/selection", null, cancellationToken) is not JsonObject selection || selection["path"]?.GetValue<string>() is not { } path)
        {
            await ShowAsync("Open a saved file to add it to Claude Code.", cancellationToken);
            return;
        }

        var start = selection["range"]?["start"]?["line"]?.GetValue<int>() ?? 0;
        var end = selection["range"]?["end"]?["line"]?.GetValue<int>() ?? start;
        if (end > start && selection["range"]?["end"]?["character"]?.GetValue<int>() == 0)
        {
            end--; // a selection ending at the start of a line doesn't include that line
        }

        await _server.BroadcastAsync("at_mentioned", new JsonObject { ["filePath"] = path, ["lineStart"] = start, ["lineEnd"] = end });
    }

    private Task ShowAsync(string text, CancellationToken cancellationToken) =>
        coder.RequestAsync("window/showMessage", new JsonObject { ["text"] = text }, cancellationToken);

    public void RemoveLockFile() => _lockFile?.Delete();

    public async ValueTask DisposeAsync()
    {
        RemoveLockFile();
        if (_server is { } server)
        {
            _server = null;
            await server.DisposeAsync();
        }
    }
}

/// <summary>Finds the <c>claude</c> command: on PATH, or where its installers put it.</summary>
public static class ClaudeCli
{
    /// <summary>What to type in a terminal to start it, or null when it isn't installed.</summary>
    public static string? CommandLine()
    {
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        var path = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        if (path.Any(folder => extensions.Any(extension => File.Exists(Path.Combine(folder.Trim('"'), "claude" + extension)))))
        {
            return "claude";
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates = OperatingSystem.IsWindows()
            ? [Path.Combine(home, ".local", "bin", "claude.exe"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "claude.cmd")]
            : [Path.Combine(home, ".local", "bin", "claude"), Path.Combine(home, ".claude", "local", "claude"), "/usr/local/bin/claude", "/opt/homebrew/bin/claude"];
        return candidates.FirstOrDefault(File.Exists) is { } found
            ? found.Contains(' ', StringComparison.Ordinal) ? $"\"{found}\"" : found
            : null;
    }
}
