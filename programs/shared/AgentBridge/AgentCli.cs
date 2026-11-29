using System.Text.Json;
using System.Text.Json.Nodes;

namespace Coder.Extensions.AgentBridge;

/// <summary>
/// A coding agent's command-line program that speaks the Agent Client Protocol itself (GitHub Copilot's
/// <c>copilot --acp</c>, Kilo's <c>kilo acp</c>): how to find it, start it, install it and sign in.
/// </summary>
/// <param name="Name">Shown to the user ("GitHub Copilot").</param>
/// <param name="Command">The command's name ("copilot").</param>
/// <param name="AcpArguments">What starts it as an ACP agent on stdio.</param>
/// <param name="NpmPackage">The npm package it installs from ("@github/copilot").</param>
/// <param name="SignIn">How to sign in, as a sentence for messages.</param>
/// <param name="SignInArguments">What runs its sign-in in a terminal (after the command), or null when it signs in from its own interface.</param>
/// <param name="Website">Where to read more.</param>
/// <param name="ViewId">The extension's chat view.</param>
/// <param name="CommandPrefix">The extension's command ids start with this ("copilot").</param>
public sealed record AgentCli(
    string Name,
    string Command,
    IReadOnlyList<string> AcpArguments,
    string NpmPackage,
    string SignIn,
    IReadOnlyList<string>? SignInArguments,
    string Website,
    string ViewId,
    string CommandPrefix)
{
    /// <summary>
    /// Says, before a message goes out, that it can't be answered without signing in (for the session's model), for an
    /// agent that waits silently instead of saying so; null when the agent reports it itself.
    /// </summary>
    public Func<string?, bool>? NeedsSignIn { get; init; }

    public string InstallCommand => $"npm install -g {NpmPackage}";

    public string OpenCommand => $"{CommandPrefix}.open";

    public string OpenTerminalCommand => $"{CommandPrefix}.openTerminal";

    public string SignInCommand => $"{CommandPrefix}.signIn";

    public string AddSelectionCommand => $"{CommandPrefix}.addSelection";

    /// <summary>The full path of the command (on PATH, or where npm puts it), or null when it isn't installed.</summary>
    public string? Find()
    {
        if (FindOnPath(Command) is { } found)
        {
            return found;
        }

        string[] candidates = OperatingSystem.IsWindows()
            ? [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", Command + ".cmd")]
            : [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", Command), "/usr/local/bin/" + Command, "/opt/homebrew/bin/" + Command];
        return candidates.FirstOrDefault(File.Exists);
    }

    public static string? FindNpm() => FindOnPath("npm");

    internal static string? FindOnPath(string name)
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
    /// How to run it directly: an executable as is; npm's <c>.cmd</c> shim as the node script it starts (the
    /// package's <c>bin</c> entry), so no cmd.exe sits in between; through cmd.exe when that isn't found.
    /// </summary>
    public (string Program, string[] Arguments) Launch(string path)
    {
        if (!path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            return (path, []);
        }

        var folder = Path.GetDirectoryName(path) ?? string.Empty;
        var packageParts = NpmPackage.Split('/');
        foreach (var packageFolder in new[] { Path.Combine([folder, "node_modules", .. packageParts]), Path.Combine([folder, "..", .. packageParts]) }.Select(Path.GetFullPath))
        {
            if (Script(packageFolder) is { } script)
            {
                var bundledNode = Path.Combine(folder, "node.exe");
                if ((File.Exists(bundledNode) ? bundledNode : FindOnPath("node")) is { } node)
                {
                    return (node, [script]);
                }
            }
        }

        return ("cmd.exe", ["/c", path]);
    }

    /// <summary>The package's script for the command, from its package.json's <c>bin</c>.</summary>
    private string? Script(string packageFolder)
    {
        try
        {
            var manifest = Path.Combine(packageFolder, "package.json");
            if (!File.Exists(manifest) || JsonNode.Parse(File.ReadAllText(manifest)) is not JsonObject package)
            {
                return null;
            }

            var relative = package["bin"] switch
            {
                JsonValue single when single.TryGetValue<string>(out var only) => only,
                JsonObject bins => bins[Command]?.GetValue<string>() ?? bins.Select(b => b.Value?.GetValue<string>()).FirstOrDefault(),
                _ => null,
            };
            var script = relative is null ? null : Path.GetFullPath(Path.Combine(packageFolder, relative));
            return script is not null && File.Exists(script) ? script : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>What a Coder that can't run programs directly types into the shell.</summary>
    public static string TypedCommand(string path) =>
        !path.Contains(' ', StringComparison.Ordinal) ? path
        : OperatingSystem.IsWindows() ? $"& \"{path}\""
        : $"\"{path}\"";

    /// <summary>Installs it with npm, then runs it from where npm put it (the shell's PATH may not have it yet).</summary>
    public (string Program, string[] Arguments) InstallThenRun() => OperatingSystem.IsWindows()
        ? ("powershell.exe", ["-NoProfile", "-Command", $"{InstallCommand}; if ($?) {{ $cli = Join-Path $env:APPDATA 'npm\\{Command}.cmd'; if (Test-Path -LiteralPath $cli) {{ & $cli }} else {{ {Command} }} }}"])
        : ("/bin/sh", ["-c", $"{InstallCommand} && exec {Command}"]);
}
