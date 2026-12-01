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
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--acp"))
        {
            return await Acp.AcpMain.RunAsync(); // Claude Code as an ACP agent (Coder Agent's picker)
        }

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
                Log.Write($"Semi Coder's connection broke: {exception.Message}");
            }
        });

        await Task.WhenAny(reading, exit.Task); // Coder said exit, or Coder is gone
        coder.Close();
        return 0;
    }
}

/// <summary>Everything between Coder and Claude Code; one per run.</summary>
/// <param name="findClaude">Finds the <c>claude</c> executable (null: not installed); tests replace it.</param>
public sealed class Integration(JsonRpcPeer coder, int coderPid, string lockFolder, Func<string?>? findClaude = null) : IAsyncDisposable
{
    private readonly Func<string?> _findClaude = findClaude ?? ClaudeCli.Find;

    public const string OpenCommand = "claude-code.open";
    public const string AddSelectionCommand = "claude-code.addSelection";
    public const string OpenTerminalCommand = "claude-code.openTerminal";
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
                if (!await ShowChatAsync(cancellationToken))
                {
                    await OpenTerminalAsync(cancellationToken); // a Coder before chat views: the tab is a terminal
                }

                break;
            case OpenTerminalCommand:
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
    /// Claude Code in its tab in Coder's secondary side bar: <c>claude</c> run directly in a terminal, with the
    /// variables that connect it to Coder at once. When it is already open, Coder just shows it. Without the
    /// CLI, Coder asks whether to install it: yes runs Anthropic's installer in the tab, then Claude (which asks
    /// to sign in the first time); no (or a Coder without questions) shows how to install it by hand.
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
        if (_findClaude() is { } claude)
        {
            var (program, arguments) = ClaudeCli.Launch(claude);
            request["program"] = program;
            request["args"] = new JsonArray([.. arguments.Select(a => (JsonNode)a)]);
            request["command"] = ClaudeCli.TypedCommand(claude); // what a Coder before 0.5.0 (no "program") types instead
            request["replace"] = _showingHelp; // the help shell gives way to Claude
            _showingHelp = false;
        }
        else if (await AskToInstallAsync(cancellationToken))
        {
            var (program, arguments) = ClaudeCli.InstallThenRun();
            request["program"] = program;
            request["args"] = new JsonArray([.. arguments.Select(a => (JsonNode)a)]);
            request["message"] = "Installing Claude Code with Anthropic's installer. Claude starts here when it's done; the first time, it asks you to sign in.";
            request["replace"] = true;
            _showingHelp = false;
        }
        else
        {
            request["message"] = InstallHelp;
            _showingHelp = true;
        }

        await coder.RequestAsync("terminal/create", request, cancellationToken);
    }

    public const string ViewId = "claude-code.view";
    public const string InstallAction = "Install Claude Code";

    private bool _showingHelp;

    /// <summary>Asks whether to install the CLI now. False when the user says no, or Coder can't ask (before 0.5.0).</summary>
    private async Task<bool> AskToInstallAsync(CancellationToken cancellationToken)
    {
        try
        {
            var answer = await coder.RequestAsync("window/showMessageRequest", new JsonObject
            {
                ["message"] = "Claude Code isn't installed. Install it now?",
                ["detail"] = $"Semi Coder will run Anthropic's official installer ({ClaudeCli.InstallerUrl}) in the Claude Code tab, then start Claude. You'll need a Claude account to sign in.",
                ["actions"] = new JsonArray(new JsonObject { ["title"] = InstallAction }, new JsonObject { ["title"] = "Not Now" }),
            }, cancellationToken);
            return answer?["title"]?.GetValue<string>() == InstallAction;
        }
        catch (RpcException exception)
        {
            Log.Write($"Couldn't ask to install Claude Code ({exception.Message}); showing how instead.");
            return false;
        }
    }

    /// <summary>Shown above the tab's terminal when the CLI is missing and won't be installed now (plain text: Coder shows it as a banner).</summary>
    private static string InstallHelp =>
        "Claude Code isn't installed yet. Run this in the terminal below to install it:\n\n    "
        + ClaudeCli.InstallCommand
        + "\n\nThen run \"Claude Code: Open in Terminal\" (Ctrl+Escape in a Semi Coder before 0.7.0) to start Claude, connected to Semi Coder. More: https://claude.com/claude-code";

    /// <summary>
    /// Shows the Claude Code tab, which Coder 0.7.0+ draws as its own chat (<c>"type": "agent"</c>). False on an
    /// older Coder (no <c>view/show</c>), whose tab is a terminal this program opens.
    /// </summary>
    private async Task<bool> ShowChatAsync(CancellationToken cancellationToken)
    {
        try
        {
            await coder.RequestAsync("view/show", new JsonObject { ["view"] = ViewId }, cancellationToken);
            return true;
        }
        catch (RpcException exception)
        {
            Log.Write($"Semi Coder can't show the chat ({exception.Message}); opening the terminal instead.");
            return false;
        }
    }

    /// <summary>
    /// Puts the selected lines into Claude's prompt: as <c>@file#L3-9</c> in a <c>claude</c> connected from a
    /// terminal, else as an attachment in the Claude Code chat (Coder 0.7.0+).
    /// </summary>
    private async Task AddSelectionAsync(CancellationToken cancellationToken)
    {
        if (_server is null || _server.Clients.Count == 0)
        {
            try
            {
                await coder.RequestAsync("chat/addSelection", new JsonObject { ["view"] = ViewId }, cancellationToken);
            }
            catch (RpcException)
            {
                await ShowAsync("Claude Code isn't connected: open the Claude Code tab first (Ctrl+Escape).", cancellationToken);
            }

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

/// <summary>Finds, starts and installs the <c>claude</c> command.</summary>
public static class ClaudeCli
{
    public static string InstallerUrl => OperatingSystem.IsWindows() ? "https://claude.ai/install.ps1" : "https://claude.ai/install.sh";

    /// <summary>The install command a user types (PowerShell on Windows, any shell elsewhere).</summary>
    public static string InstallCommand => OperatingSystem.IsWindows() ? $"irm {InstallerUrl} | iex" : $"curl -fsSL {InstallerUrl} | bash";

    /// <summary>Where Anthropic's installer puts it.</summary>
    public static string InstalledPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", OperatingSystem.IsWindows() ? "claude.exe" : "claude");

    /// <summary>The full path of the <c>claude</c> executable (on PATH, or where its installers put it), or null when it isn't installed.</summary>
    public static string? Find()
    {
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        var path = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var folder in path)
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(folder.Trim('"'), "claude" + extension.ToLowerInvariant());
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] candidates = OperatingSystem.IsWindows()
            ? [InstalledPath, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "claude.cmd")]
            : [InstalledPath, Path.Combine(home, ".claude", "local", "claude"), "/usr/local/bin/claude", "/opt/homebrew/bin/claude"];
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>How Coder runs it directly: an .exe as is; a .cmd or .bat (npm's) through cmd.exe.</summary>
    public static (string Program, string[] Arguments) Launch(string claude) =>
        claude.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || claude.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
            ? ("cmd.exe", ["/c", claude])
            : (claude, []);

    /// <summary>What a Coder that can't run programs directly types into the shell: PowerShell's call operator for a quoted path.</summary>
    public static string TypedCommand(string claude) =>
        !claude.Contains(' ', StringComparison.Ordinal) ? claude
        : OperatingSystem.IsWindows() ? $"& \"{claude}\""
        : $"\"{claude}\"";

    /// <summary>Runs Anthropic's installer, then Claude from where the installer put it (the shell's PATH isn't updated yet).</summary>
    public static (string Program, string[] Arguments) InstallThenRun() => OperatingSystem.IsWindows()
        ? ("powershell.exe", ["-NoProfile", "-Command", $"{InstallCommand}; if (Test-Path -LiteralPath '{InstalledPath.Replace("'", "''", StringComparison.Ordinal)}') {{ & '{InstalledPath.Replace("'", "''", StringComparison.Ordinal)}' }}"])
        : ("/bin/sh", ["-c", $"{InstallCommand} && exec \"$HOME/.local/bin/claude\""]);
}
