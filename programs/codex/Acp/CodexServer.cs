using System.Diagnostics;
using System.Text;

namespace Codex.Acp;

/// <summary>How to start Codex's app server.</summary>
public sealed record CodexLaunch(string Program, IReadOnlyList<string> Arguments);

/// <summary>
/// A running <c>codex app-server</c>: JSON-RPC, one message per line on its stdio. Its requests and notifications
/// reach the handlers registered on <see cref="Rpc"/> before it starts reading.
/// </summary>
public interface ICodexServer : IAsyncDisposable
{
    JsonRpcPeer Rpc { get; }

    /// <summary>Completes when the server is gone (its output ended).</summary>
    Task Exited { get; }

    /// <summary>The last of what it wrote to stderr (for error messages).</summary>
    string ErrorOutput { get; }
}

/// <summary>A real <c>codex app-server</c> process, its stdio redirected (UTF-8).</summary>
public sealed class CodexProcess : ICodexServer
{
    private readonly Process _process;
    private readonly StringBuilder _errors = new();
    private readonly SemaphoreSlim _writing = new(1, 1);

    private CodexProcess(Process process, Action<JsonRpcPeer> configure)
    {
        _process = process;
        Rpc = new JsonRpcPeer(WriteAsync);
        configure(Rpc);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            lock (_errors)
            {
                _errors.AppendLine(e.Data);
                if (_errors.Length > 8000)
                {
                    _errors.Remove(0, _errors.Length - 8000);
                }
            }
        };
        process.BeginErrorReadLine();
        Exited = Task.Run(ReadAsync);
    }

    public JsonRpcPeer Rpc { get; }

    public Task Exited { get; }

    public string ErrorOutput
    {
        get
        {
            lock (_errors)
            {
                return _errors.ToString();
            }
        }
    }

    public static ICodexServer Start(CodexLaunch launch, Action<JsonRpcPeer> configure)
    {
        var info = new ProcessStartInfo(launch.Program)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in launch.Arguments)
        {
            info.ArgumentList.Add(argument);
        }

        info.Environment["RUST_LOG"] = "error"; // keep stderr to what went wrong
        return new CodexProcess(Process.Start(info) ?? throw new InvalidOperationException($"{launch.Program} didn't start."), configure);
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.Length > 0)
                {
                    Rpc.Receive(line);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Log.Write($"Codex's output broke: {exception.Message}");
        }
        finally
        {
            Rpc.Close(); // whatever waited on Codex fails now
        }
    }

    private async Task WriteAsync(string json)
    {
        await _writing.WaitAsync();
        try
        {
            await _process.StandardInput.WriteLineAsync(json);
            await _process.StandardInput.FlushAsync();
        }
        finally
        {
            _writing.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            _process.StandardInput.Close(); // the app server's way to end
            if (!_process.WaitForExit(2000))
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            // already gone
        }

        await Exited.WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { }, TaskScheduler.Default);
        _process.Dispose();
    }
}
