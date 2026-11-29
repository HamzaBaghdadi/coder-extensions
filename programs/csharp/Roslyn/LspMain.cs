using System.Text.Json.Nodes;
using CSharp.Infrastructure;

namespace CSharp.Roslyn;

/// <summary>
/// <c>csharp lsp</c>: the language server Coder starts for C# files. It makes sure .NET and Roslyn's server are
/// there (downloading the server on first use, with progress in Coder's status bar), starts it, and bridges.
/// </summary>
public static class LspMain
{
    public static async Task<int> RunAsync()
    {
        var root = Environment.CurrentDirectory; // Coder starts a server in the project root it is for
        var coder = new ContentLengthStream(Console.OpenStandardInput(), Console.OpenStandardOutput());

        string? problem = null;
        var dotnet = DotNet.Find();
        if (dotnet is null)
        {
            problem = "C# needs the .NET SDK. Install .NET 10 or later from https://dot.net/download, then run \"Restart Language Servers\".";
        }
        else if (await DotNet.RuntimeMajorAsync(dotnet) < RoslynServer.RuntimeMajor)
        {
            problem = $"The C# language server needs .NET {RoslynServer.RuntimeMajor} or later. Install it from https://dot.net/download, then run \"Restart Language Servers\".";
        }
        else if (!RoslynServer.Tool.IsInstalled)
        {
            try
            {
                var progressSender = new LspBridge(coder.WriteAsync, _ => Task.CompletedTask, root, (_, _) => Task.CompletedTask);
                await progressSender.ProgressAsync("begin", "C#: downloading the language server (42 MB, once)");
                await Download.EnsureAsync(RoslynServer.Tool, percent => _ = progressSender.ProgressAsync("report", $"C#: downloading the language server… {percent}%"));
                await progressSender.ProgressAsync("end", null);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or TaskCanceledException or UnauthorizedAccessException)
            {
                problem = $"Couldn't download the C# language server: {exception.Message}";
            }
        }

        if (problem is not null)
        {
            return await RefuseAsync(coder, problem);
        }

        using var server = RoslynServer.Start(dotnet!, root);
        var serverStream = new ContentLengthStream(server.StandardOutput.BaseStream, server.StandardInput.BaseStream);
        _ = Task.Run(async () =>
        {
            while (await server.StandardError.ReadLineAsync() is { } line)
            {
                await Console.Error.WriteLineAsync(line); // Coder keeps the last lines for its error messages
            }
        });

        var exit = new TaskCompletionSource();
        var bridge = new LspBridge(coder.WriteAsync, serverStream.WriteAsync, root, (projects, cancellationToken) => RestoreAsync(dotnet!, projects, cancellationToken));
        bridge.ExitRequested += (_, _) => exit.TrySetResult();

        var fromCoder = Pump(coder, bridge.FromCoderAsync);
        var fromServer = Pump(serverStream, bridge.FromServerAsync);
        await Task.WhenAny(fromCoder, fromServer, exit.Task);

        // Coder said exit (Roslyn exits too), or one side went away: give Roslyn a moment, then make sure it's gone.
        if (!server.WaitForExit(TimeSpan.FromSeconds(3)))
        {
            try
            {
                server.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }

        return 0;
    }

    private static Task Pump(ContentLengthStream from, Func<string, Task> handle) => Task.Run(async () =>
    {
        try
        {
            while (await from.ReadAsync() is { } message)
            {
                await handle(message);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ObjectDisposedException)
        {
            await Console.Error.WriteLineAsync($"Connection closed: {exception.Message}");
        }
    });

    private static async Task RestoreAsync(string dotnet, IReadOnlyList<string> projects, CancellationToken cancellationToken)
    {
        foreach (var project in projects)
        {
            var (code, output) = await DotNet.RunAsync(dotnet, ["restore", project], Path.GetDirectoryName(project), cancellationToken);
            if (code != 0)
            {
                throw new InvalidOperationException($"{Path.GetFileName(project)}: {output.Trim().Split('\n').LastOrDefault()?.Trim()}");
            }
        }
    }

    /// <summary>
    /// Can't serve: explains why, answers Coder's <c>initialize</c> with that as the error (Coder shows it), and
    /// ends at <c>exit</c> (or when Coder goes away).
    /// </summary>
    private static async Task<int> RefuseAsync(ContentLengthStream coder, string problem)
    {
        await Console.Error.WriteLineAsync(problem);
        while (await coder.ReadAsync() is { } text)
        {
            var message = JsonNode.Parse(text);
            var method = message?["method"]?.GetValue<string>();
            if (method == "exit")
            {
                break;
            }

            if (message?["id"] is { } id && method is not null)
            {
                await coder.WriteAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32002, ["message"] = problem },
                }.ToJsonString());
            }
        }

        return 1;
    }
}
