using System.Text.Json.Nodes;

namespace ErrorLens;

/// <summary>
/// Coder starts this program for the Error Lens extension. It talks to Coder on stdio (Coder's Editor API) and
/// shows each line's problems at the end of the line, so you see them without hovering or opening Problems.
/// </summary>
public static class Program
{
    public static async Task<int> Main()
    {
        var stdio = new ContentLengthStream(Console.OpenStandardInput(), Console.OpenStandardOutput());
        var coder = new JsonRpcPeer(stdio.WriteAsync);
        var lens = new Lens(coder);
        var exit = new TaskCompletionSource();
        lens.Register(exit);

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
                Console.Error.WriteLine($"Coder's connection broke: {exception.Message}");
            }
        });

        await Task.WhenAny(reading, exit.Task); // Coder said exit, or Coder is gone
        coder.Close();
        return 0;
    }
}

/// <summary>
/// Turns diagnostics into end-of-line decorations: on each line, the most severe problem's message (and how
/// many more there are), colored by severity. Refreshes when Coder says diagnostics changed.
/// </summary>
public sealed class Lens(JsonRpcPeer coder)
{
    public const string ToggleCommand = "errorLens.toggle";

    /// <summary>Severities shown, most severe first. Hints are left out: they're usually faded code, not problems.</summary>
    public static readonly string[] Shown = ["error", "warning", "information"];

    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private readonly HashSet<string> _decorated = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private int _pending;

    public bool IsEnabled { get; private set; } = true;

    public void Register(TaskCompletionSource exit)
    {
        coder.OnRequest("initialize", (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["name"] = "error-lens" }));
        coder.OnNotification("initialized", p => _ = RefreshAsync());
        coder.OnNotification("diagnostics/changed", p => _ = RefreshAsync());
        coder.OnNotification("editor/activeChanged", _ => { });
        coder.OnNotification("editor/selectionChanged", _ => { });
        coder.OnNotification("workspace/foldersChanged", _ => { });
        coder.OnRequest("commands/execute", async (p, token) =>
        {
            if (p?["command"]?.GetValue<string>() != ToggleCommand)
            {
                throw new RpcException(RpcException.MethodNotFound, $"Unknown command {p?["command"]}");
            }

            IsEnabled = !IsEnabled;
            await RefreshAsync(token);
            await coder.RequestAsync("window/showMessage", new JsonObject { ["text"] = IsEnabled ? "Error Lens: on" : "Error Lens: off" }, token);
            return null;
        });
        coder.OnRequest("shutdown", (_, _) => Task.FromResult<JsonNode?>(null));
        coder.OnNotification("exit", _ => exit.TrySetResult());
    }

    /// <summary>
    /// Brings the decorations in line with the diagnostics. Calls that arrive while one runs are folded into a
    /// single follow-up, so a burst of changes costs at most two rounds.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _pending);
        await _refreshing.WaitAsync(cancellationToken);
        try
        {
            if (Interlocked.Exchange(ref _pending, 0) == 0)
            {
                return; // a refresh that started after this call already covered it
            }

            var files = IsEnabled
                ? await coder.RequestAsync("diagnostics/get", new JsonObject(), cancellationToken) as JsonObject
                : null;
            var now = new Dictionary<string, JsonArray>(_decorated.Comparer);
            foreach (var file in files?["files"] as JsonArray ?? [])
            {
                if (file?["path"]?.GetValue<string>() is { } path && Decorations(file["diagnostics"] as JsonArray) is { Count: > 0 } decorations)
                {
                    now[path] = decorations;
                }
            }

            foreach (var (path, decorations) in now)
            {
                await coder.RequestAsync("editor/setDecorations", new JsonObject { ["path"] = path, ["decorations"] = decorations }, cancellationToken);
            }

            foreach (var path in _decorated.Where(p => !now.ContainsKey(p)).ToList())
            {
                await coder.RequestAsync("editor/setDecorations", new JsonObject { ["path"] = path, ["decorations"] = new JsonArray() }, cancellationToken);
            }

            _decorated.Clear();
            _decorated.UnionWith(now.Keys);
        }
        catch (RpcException exception)
        {
            Console.Error.WriteLine($"Error Lens couldn't refresh: {exception.Message}");
        }
        finally
        {
            _refreshing.Release();
        }
    }

    /// <summary>One decoration per line: the most severe problem (the first reported among equals), plus how many more.</summary>
    public static JsonArray Decorations(JsonArray? diagnostics)
    {
        var lines = (diagnostics ?? [])
            .OfType<JsonObject>()
            .Select(d => (
                Line: d["range"]?["start"]?["line"]?.GetValue<int>() ?? -1,
                Severity: d["severity"]?.GetValue<string>() ?? "error",
                Message: FirstLine(d["message"]?.GetValue<string>() ?? string.Empty)))
            .Where(d => d.Line >= 0 && d.Message.Length > 0 && Array.IndexOf(Shown, d.Severity) >= 0)
            .GroupBy(d => d.Line)
            .OrderBy(g => g.Key);

        var result = new JsonArray();
        foreach (var line in lines)
        {
            var problems = line.OrderBy(d => Array.IndexOf(Shown, d.Severity)).ToList();
            var first = problems[0];
            result.Add((JsonNode)new JsonObject
            {
                ["line"] = line.Key,
                ["text"] = problems.Count > 1 ? $"{first.Message}  +{problems.Count - 1}" : first.Message,
                ["kind"] = first.Severity,
            });
        }

        return result;
    }

    private static string FirstLine(string message) => message.Split('\n', 2)[0].Trim();
}
