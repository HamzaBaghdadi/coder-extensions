using System.Diagnostics;
using System.Text;

namespace CSharp.Infrastructure;

/// <summary>The .NET SDK on this machine: where <c>dotnet</c> is, which runtimes it has, and running its commands.</summary>
public static class DotNet
{
    /// <summary>The <c>dotnet</c> executable: <c>DOTNET_ROOT</c>, then PATH, then the usual install folders; null when there is none.</summary>
    public static string? Find()
    {
        var name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root)
        {
            candidates.Add(Path.Combine(root, name));
        }

        candidates.AddRange((Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(folder => Path.Combine(folder.Trim('"'), name)));
        if (OperatingSystem.IsWindows())
        {
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", name));
        }
        else
        {
            candidates.AddRange(["/usr/local/share/dotnet/dotnet", "/usr/share/dotnet/dotnet", "/usr/lib/dotnet/dotnet", "/opt/homebrew/bin/dotnet",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "dotnet")]);
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>The highest major version of the .NET runtime (Microsoft.NETCore.App) installed, or 0.</summary>
    public static async Task<int> RuntimeMajorAsync(string dotnet, CancellationToken cancellationToken = default)
    {
        var (code, output) = await RunAsync(dotnet, ["--list-runtimes"], null, cancellationToken);
        if (code != 0)
        {
            return 0;
        }

        return output.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("Microsoft.NETCore.App ", StringComparison.Ordinal))
            .Select(line => int.TryParse(line.Split(' ')[1].Split('.')[0], out var major) ? major : 0)
            .DefaultIfEmpty(0)
            .Max();
    }

    /// <summary>Runs a program to the end; returns its exit code and its output (stdout then stderr).</summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(string program, IEnumerable<string> arguments, string? workingDirectory, CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardInput = true, // never the extension's own stdin (Coder's pipe)
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {program}.");
        process.StandardInput.Close();
        var output = new StringBuilder();
        var reading = Task.WhenAll(
            Task.Run(async () => output.Append(await process.StandardOutput.ReadToEndAsync(cancellationToken)), cancellationToken),
            Task.Run(async () =>
            {
                var error = await process.StandardError.ReadToEndAsync(cancellationToken);
                lock (output)
                {
                    output.Append(error);
                }
            }, cancellationToken));
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            await reading;
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // already gone
            }

            throw;
        }

        return (process.ExitCode, output.ToString());
    }
}
