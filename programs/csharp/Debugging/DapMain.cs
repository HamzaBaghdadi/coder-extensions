using System.Diagnostics;
using System.Text.Json.Nodes;
using CSharp.Infrastructure;

namespace CSharp.Debugging;

/// <summary>
/// <c>csharp dap</c>: the debug adapter Coder starts for a .NET debug session. It makes sure netcoredbg is there
/// (downloading it on first use), starts it, and bridges (<see cref="DapBridge"/>).
/// </summary>
public static class DapMain
{
    public static async Task<int> RunAsync()
    {
        var root = Environment.CurrentDirectory; // Coder starts the adapter in the workspace folder
        var coder = new ContentLengthStream(Console.OpenStandardInput(), Console.OpenStandardOutput());
        var dotnet = DotNet.Find();
        var tool = Netcoredbg.Tool;

        // netcoredbg itself is fetched before anything else; the launch then builds the project.
        Process? debugger = null;
        ContentLengthStream? debuggerStream = null;
        string? problem = dotnet is null ? "Debugging .NET needs the .NET SDK: https://dot.net/download"
            : tool is null ? "netcoredbg, the .NET debugger, has no build for this machine (it supports Windows x64, Linux x64/ARM64 and Apple silicon Macs)."
            : null;
        var outputBeforeStart = new List<string>();
        if (problem is null && !tool!.IsInstalled)
        {
            try
            {
                await Download.EnsureAsync(tool);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(tool.MarkerPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }

                outputBeforeStart.Add("Downloaded the .NET debugger (netcoredbg).\n");
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or TaskCanceledException or UnauthorizedAccessException)
            {
                problem = $"Couldn't download the .NET debugger (netcoredbg): {exception.Message}";
            }
        }

        if (problem is not null)
        {
            return await RefuseAsync(coder, problem);
        }

        var start = new ProcessStartInfo(tool!.MarkerPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = root,
        };
        start.ArgumentList.Add("--interpreter=vscode");
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        debugger = Process.Start(start) ?? throw new InvalidOperationException("Could not start netcoredbg.");
        debuggerStream = new ContentLengthStream(debugger.StandardOutput.BaseStream, debugger.StandardInput.BaseStream);
        _ = Task.Run(async () =>
        {
            while (await debugger.StandardError.ReadLineAsync() is { } line)
            {
                await Console.Error.WriteLineAsync(line);
            }
        });

        var finished = new TaskCompletionSource();
        var bridge = new DapBridge(coder.WriteAsync, debuggerStream.WriteAsync, (arguments, output) => PrepareAsync(dotnet!, root, arguments, output));
        bridge.Finished += (_, _) => finished.TrySetResult();
        foreach (var line in outputBeforeStart)
        {
            await bridge.OutputAsync(line);
        }

        var fromCoder = Pump(coder, bridge.FromCoderAsync);
        var fromDebugger = Pump(debuggerStream, bridge.FromDebuggerAsync);
        await Task.WhenAny(fromCoder, fromDebugger, finished.Task);
        if (finished.Task.IsCompleted)
        {
            await Task.WhenAny(fromCoder, Task.Delay(TimeSpan.FromSeconds(5))); // let Coder read the failure, then end
        }

        if (!debugger.WaitForExit(TimeSpan.FromSeconds(3)))
        {
            try
            {
                debugger.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }

        return 0;
    }

    /// <summary>Builds the project and fills in the launch for netcoredbg; null arguments with the reason when it can't.</summary>
    private static async Task<(JsonNode? Arguments, string? Problem)> PrepareAsync(string dotnet, string root, JsonNode? arguments, Func<string, Task> output)
    {
        try
        {
            var workspace = arguments?["workspaceFolder"]?.GetValue<string>() is { Length: > 0 } folder ? folder : root;
            var (project, problem) = LaunchResolver.FindProject(arguments, workspace);
            if (project is null)
            {
                return (null, problem);
            }

            var (plan, buildProblem) = await LaunchResolver.BuildAsync(dotnet, project, arguments, output, CancellationToken.None);
            if (plan is null)
            {
                return (null, buildProblem);
            }

            await output($"Starting {plan.ProjectName}…\n");
            var launch = arguments?.DeepClone() as JsonObject ?? [];
            launch["program"] = plan.Program;
            launch["args"] = new JsonArray(plan.Args.Select(a => (JsonNode)a).ToArray());
            launch["cwd"] = plan.Cwd;
            var env = new JsonObject();
            foreach (var (name, value) in plan.Env)
            {
                env[name] = value;
            }

            launch["env"] = env;
            launch["justMyCode"] ??= true;
            launch["stopAtEntry"] ??= false;
            return (launch, null);
        }
        catch (Exception exception) when (exception is IOException or System.Xml.XmlException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            return (null, exception.Message);
        }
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

    /// <summary>Can't debug: answers every request with the reason (Coder shows it), and ends at <c>disconnect</c>.</summary>
    private static async Task<int> RefuseAsync(ContentLengthStream coder, string problem)
    {
        await Console.Error.WriteLineAsync(problem);
        while (await coder.ReadAsync() is { } text)
        {
            var message = JsonNode.Parse(text);
            if (message?["type"]?.GetValue<string>() != "request")
            {
                continue;
            }

            var command = message["command"]?.GetValue<string>();
            await coder.WriteAsync(new JsonObject
            {
                ["seq"] = 0,
                ["type"] = "response",
                ["request_seq"] = message["seq"]?.DeepClone(),
                ["command"] = command,
                ["success"] = false,
                ["message"] = problem,
            }.ToJsonString());
            if (command == "disconnect")
            {
                break;
            }
        }

        return 1;
    }
}
