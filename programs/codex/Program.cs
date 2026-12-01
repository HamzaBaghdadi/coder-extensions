using System.Reflection;
using System.Text.Json.Nodes;

namespace Codex;

/// <summary>
/// Coder starts this program for the Codex extension. On stdio it speaks Coder's Editor API and runs the
/// extension's commands (open the chat, open Codex in a terminal, add the selection to the chat). Started with
/// <c>--acp</c>, it is instead the agent behind the Codex chat tab (<see cref="Acp.AcpMain"/>).
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--acp"))
        {
            return await Acp.AcpMain.RunAsync();
        }

        var stdio = new ContentLengthStream(Console.OpenStandardInput(), Console.OpenStandardOutput());
        var coder = new JsonRpcPeer(stdio.WriteAsync);
        var integration = new Integration(coder);
        var exit = new TaskCompletionSource();
        integration.Register(exit);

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

/// <summary>The extension's commands, between Coder and the <c>codex</c> CLI; one per run.</summary>
/// <param name="findCodex">Finds the <c>codex</c> command (null: not installed); tests replace it.</param>
/// <param name="findNpm">Finds <c>npm</c>, which installs Codex (null: no Node.js); tests replace it.</param>
public sealed class Integration(JsonRpcPeer coder, Func<string?>? findCodex = null, Func<string?>? findNpm = null)
{
    public const string OpenCommand = "codex.open";
    public const string OpenTerminalCommand = "codex.openTerminal";
    public const string AddSelectionCommand = "codex.addSelection";
    public const string ViewId = "codex.view";
    public const string InstallAction = "Install Codex";

    private static readonly string Version = typeof(Integration).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0.0";

    private readonly Func<string?> _findCodex = findCodex ?? CodexCli.Find;
    private readonly Func<string?> _findNpm = findNpm ?? CodexCli.FindNpm;
    private List<string> _folders = [];
    private bool _showingHelp;

    public void Register(TaskCompletionSource exit)
    {
        coder.OnRequest("initialize", (p, _) =>
        {
            _folders = Folders(p?["workspaceFolders"]);
            return Task.FromResult<JsonNode?>(new JsonObject { ["name"] = "codex", ["version"] = Version });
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
                try
                {
                    await coder.RequestAsync("chat/addSelection", new JsonObject { ["view"] = ViewId }, cancellationToken);
                }
                catch (RpcException)
                {
                    await ShowAsync("Open the Codex tab first (Codex: Open); adding the selection to its chat needs Semi Coder 0.7.0 or later.", cancellationToken);
                }

                break;
            default:
                throw new RpcException(RpcException.MethodNotFound, $"Unknown command {command}");
        }
    }

    /// <summary>Shows the Codex tab, which Coder 0.7.0+ draws as a chat. False on an older Coder (no <c>view/show</c>).</summary>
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
    /// Codex's own terminal interface, in a terminal in the Codex tab. Without the CLI, Coder asks whether to
    /// install it with npm: yes installs it in the terminal and starts it (it asks to sign in the first time);
    /// no shows how to install it by hand.
    /// </summary>
    private async Task OpenTerminalAsync(CancellationToken cancellationToken)
    {
        var request = new JsonObject
        {
            ["name"] = "Codex",
            ["view"] = ViewId,
            ["cwd"] = _folders.FirstOrDefault(),
        };
        if (_findCodex() is { } codex)
        {
            var (program, arguments) = CodexCli.Launch(codex);
            request["program"] = program;
            request["args"] = new JsonArray([.. arguments.Select(a => (JsonNode)a)]);
            request["command"] = CodexCli.TypedCommand(codex); // what a Coder before 0.5.0 (no "program") types instead
            request["replace"] = _showingHelp; // the help shell gives way to Codex
            _showingHelp = false;
        }
        else if (_findNpm() is not null && await AskToInstallAsync(cancellationToken))
        {
            var (program, arguments) = CodexCli.InstallThenRun();
            request["program"] = program;
            request["args"] = new JsonArray([.. arguments.Select(a => (JsonNode)a)]);
            request["message"] = "Installing Codex with npm. Codex starts here when it's done; the first time, it asks you to sign in with ChatGPT or an API key.";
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

    /// <summary>Asks whether to install the CLI now. False when the user says no, or Coder can't ask.</summary>
    private async Task<bool> AskToInstallAsync(CancellationToken cancellationToken)
    {
        try
        {
            var answer = await coder.RequestAsync("window/showMessageRequest", new JsonObject
            {
                ["message"] = "Codex isn't installed. Install it now?",
                ["detail"] = $"Semi Coder will run \"{CodexCli.InstallCommand}\" in the Codex tab, then start Codex. You'll need a ChatGPT account or an OpenAI API key to sign in.",
                ["actions"] = new JsonArray(new JsonObject { ["title"] = InstallAction }, new JsonObject { ["title"] = "Not Now" }),
            }, cancellationToken);
            return answer?["title"]?.GetValue<string>() == InstallAction;
        }
        catch (RpcException exception)
        {
            Log.Write($"Couldn't ask to install Codex ({exception.Message}); showing how instead.");
            return false;
        }
    }

    /// <summary>Shown above the tab's terminal when the CLI is missing and won't be installed now (plain text).</summary>
    internal static string InstallHelp(bool hasNpm) => hasNpm
        ? $"Codex isn't installed yet. Run this in the terminal below to install it:\n\n    {CodexCli.InstallCommand}\n\nThen run \"Codex: Open in Terminal\" to start it and sign in. More: https://developers.openai.com/codex/cli"
        : $"Codex isn't installed yet. It installs with npm, which comes with Node.js (https://nodejs.org). Install Node.js, then run:\n\n    {CodexCli.InstallCommand}\n\nThen run \"Codex: Open in Terminal\" to start it and sign in. More: https://developers.openai.com/codex/cli";

    private Task ShowAsync(string text, CancellationToken cancellationToken) =>
        coder.RequestAsync("window/showMessage", new JsonObject { ["text"] = text }, cancellationToken);
}

/// <summary>Finds, starts and installs the <c>codex</c> command.</summary>
public static class CodexCli
{
    public const string InstallCommand = "npm install -g @openai/codex";

    /// <summary>The full path of the <c>codex</c> command (on PATH, or where npm and Homebrew put it), or null when it isn't installed.</summary>
    public static string? Find()
    {
        if (FindOnPath("codex") is { } found)
        {
            return found;
        }

        string[] candidates = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "codex.cmd")]
            : [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "codex"), "/usr/local/bin/codex", "/opt/homebrew/bin/codex"];
        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? FindNpm() => FindOnPath("npm");

    private static string? FindOnPath(string name)
    {
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(folder.Trim('"'), name + extension.ToLowerInvariant());
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// How to run it directly: an executable as is; npm's <c>codex.cmd</c> as the <c>node</c> script it starts
    /// (no cmd.exe in between, which breaks on paths with spaces and outlives a stopped Codex), or through
    /// cmd.exe when that script isn't where npm puts it.
    /// </summary>
    public static (string Program, string[] Arguments) Launch(string codex)
    {
        if (!codex.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) && !codex.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            return (codex, []);
        }

        var folder = Path.GetDirectoryName(codex) ?? string.Empty;
        // A global install keeps the package beside the shim; a project's node_modules/.bin one folder up.
        var script = new[] { Path.Combine(folder, "node_modules", "@openai", "codex", "bin", "codex.js"), Path.Combine(folder, "..", "@openai", "codex", "bin", "codex.js") }
            .Select(Path.GetFullPath)
            .FirstOrDefault(File.Exists);
        var bundledNode = Path.Combine(folder, "node.exe");
        if (script is not null && (File.Exists(bundledNode) ? bundledNode : FindOnPath("node")) is { } node)
        {
            return (node, [script]);
        }

        return ("cmd.exe", ["/c", codex]);
    }

    /// <summary>What a Coder that can't run programs directly types into the shell.</summary>
    public static string TypedCommand(string codex) =>
        !codex.Contains(' ', StringComparison.Ordinal) ? codex
        : OperatingSystem.IsWindows() ? $"& \"{codex}\""
        : $"\"{codex}\"";

    /// <summary>Installs Codex with npm, then runs it from where npm put it (the shell's PATH may not have it yet).</summary>
    public static (string Program, string[] Arguments) InstallThenRun() => OperatingSystem.IsWindows()
        ? ("powershell.exe", ["-NoProfile", "-Command", InstallCommand + "; if ($?) { $codex = Join-Path $env:APPDATA 'npm\\codex.cmd'; if (Test-Path -LiteralPath $codex) { & $codex } else { codex } }"])
        : ("/bin/sh", ["-c", $"{InstallCommand} && exec codex"]);
}

/// <summary>Writes to stderr, which Coder keeps for error messages (stdout is the protocol).</summary>
public static class Log
{
    public static void Write(string message) => Console.Error.WriteLine($"[codex] {message}");
}
