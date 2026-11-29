using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CSharp.Roslyn;

/// <summary>
/// Sits between Coder (a standard LSP client) and Roslyn's language server, passing messages through and adding
/// what Roslyn expects from Microsoft's C# extension:
/// <list type="bullet">
/// <item>opening the solution (or projects) once the session starts (<c>solution/open</c>, <c>project/open</c>);</item>
/// <item>answering its option requests (<see cref="RoslynSettings"/>);</item>
/// <item>restoring NuGet packages when it asks (<c>workspace/_roslyn_projectNeedsRestore</c>);</item>
/// <item>diagnostics: Roslyn only answers when asked (pull, <c>textDocument/diagnostic</c>), so the bridge asks for
/// every open file after edits and sends Coder the results as ordinary <c>textDocument/publishDiagnostics</c>.</item>
/// </list>
/// </summary>
public sealed class LspBridge
{
    private const string OwnIdPrefix = "coder.csharp:";
    private static readonly TimeSpan DiagnosticsDelay = TimeSpan.FromMilliseconds(350);

    private readonly Func<string, Task> _toCoder;
    private readonly Func<string, Task> _toServer;
    private readonly string _root;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task> _restore;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly ConcurrentDictionary<string, int> _openDocuments = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _lastResultIds = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _diagnosticsGate = new(1, 1);
    private long _nextId;
    private int _diagnosticsGeneration;
    private volatile bool _projectsLoaded;

    /// <param name="toCoder">Sends one message to Coder.</param>
    /// <param name="toServer">Sends one message to Roslyn.</param>
    /// <param name="root">The folder Coder started the server for (the solution's).</param>
    /// <param name="restore">Restores packages for these project files (<c>dotnet restore</c>).</param>
    public LspBridge(Func<string, Task> toCoder, Func<string, Task> toServer, string root, Func<IReadOnlyList<string>, CancellationToken, Task> restore)
    {
        _toCoder = toCoder;
        _toServer = toServer;
        _root = root;
        _restore = restore;
    }

    /// <summary>Raised when Coder asks the bridge to end (<c>exit</c>).</summary>
    public event EventHandler? ExitRequested;

    // Coder → Roslyn ----------------------------------------------------------------------------------------

    public async Task FromCoderAsync(string text)
    {
        if (Parse(text) is not { } message)
        {
            return;
        }

        var method = message["method"]?.GetValue<string>();
        switch (method)
        {
            case "initialized":
                await _toServer(text);
                await OpenWorkspaceAsync();
                return;

            case "textDocument/didOpen":
                if (message["params"]?["textDocument"] is { } opened && opened["uri"]?.GetValue<string>() is { } openedUri)
                {
                    _openDocuments[openedUri] = opened["version"]?.GetValue<int>() ?? 0;
                }

                await _toServer(text);
                ScheduleDiagnostics();
                return;

            case "textDocument/didChange":
                if (message["params"]?["textDocument"] is { } changed && changed["uri"]?.GetValue<string>() is { } changedUri)
                {
                    _openDocuments[changedUri] = changed["version"]?.GetValue<int>() ?? 0;
                }

                await _toServer(text);
                ScheduleDiagnostics();
                return;

            case "textDocument/didClose":
                if (message["params"]?["textDocument"]?["uri"]?.GetValue<string>() is { } closedUri)
                {
                    _openDocuments.TryRemove(closedUri, out _);
                    _lastResultIds.TryRemove(closedUri, out _);
                    await _toServer(text);
                    await PublishAsync(closedUri, null, []); // a closed file's errors go away, as in VS Code
                    return;
                }

                break;

            case "textDocument/didSave":
                await _toServer(text);
                ScheduleDiagnostics();
                return;

            case "exit":
                await _toServer(text);
                ExitRequested?.Invoke(this, EventArgs.Empty);
                return;
        }

        await _toServer(text);
    }

    // Roslyn → Coder ----------------------------------------------------------------------------------------

    public async Task FromServerAsync(string text)
    {
        if (Parse(text) is not { } message)
        {
            return;
        }

        var method = message["method"]?.GetValue<string>();
        var id = message["id"];
        if (method is null && id is not null)
        {
            // A response: to one of the bridge's own requests, or to Coder's.
            if (id.GetValueKind() == JsonValueKind.String && id.GetValue<string>() is { } own && own.StartsWith(OwnIdPrefix, StringComparison.Ordinal))
            {
                if (_pending.TryRemove(own, out var waiting))
                {
                    if (message["error"] is { } error)
                    {
                        waiting.TrySetException(new RpcException(error["code"]?.GetValue<int>() ?? 0, error["message"]?.GetValue<string>() ?? "error"));
                    }
                    else
                    {
                        waiting.TrySetResult(message["result"]?.DeepClone());
                    }
                }

                return;
            }

            await _toCoder(text);
            return;
        }

        switch (method)
        {
            case "workspace/configuration" when id is not null:
                await AnswerServerAsync(id, RoslynSettings.Answer(message["params"]));
                return;

            case "workspace/_roslyn_projectNeedsRestore" when id is not null:
                _ = RestoreAsync(id.DeepClone(), message["params"]);
                return;

            case "workspace/diagnostic/refresh" when id is not null:
                await AnswerServerAsync(id, null);
                ScheduleDiagnostics();
                return;

            case "workspace/projectInitializationComplete":
                _projectsLoaded = true;
                await ProgressAsync("end", null);
                ScheduleDiagnostics();
                return;

            case "window/logMessage":
                if (message["params"]?["type"]?.GetValue<int>() == 1)
                {
                    await Console.Error.WriteLineAsync(message["params"]?["message"]?.GetValue<string>());
                }

                return; // Roslyn's log is chatty; Coder has nowhere useful to show it

            case "window/_roslyn_showToast":
                if (message["params"]?["message"]?.GetValue<string>() is { } toast)
                {
                    await NotifyCoderAsync("window/showMessage", new JsonObject { ["type"] = 3, ["message"] = toast });
                }

                return;
        }

        if (method is not null && method.StartsWith("workspace/_roslyn_", StringComparison.Ordinal) && id is not null)
        {
            await AnswerServerAsync(id, null); // Roslyn-only requests Coder wouldn't know
            return;
        }

        await _toCoder(text);
    }

    // The workspace -----------------------------------------------------------------------------------------

    /// <summary>Tells Roslyn what to load: the folder's solution, else every project under it.</summary>
    private async Task OpenWorkspaceAsync()
    {
        await ProgressAsync("begin", "C#: loading projects");
        var (solution, projects) = Workspace.Find(_root);
        if (solution is not null)
        {
            await NotifyServerAsync("solution/open", new JsonObject { ["solution"] = Uri(solution) });
        }
        else if (projects.Count > 0)
        {
            await NotifyServerAsync("project/open", new JsonObject { ["projects"] = new JsonArray(projects.Select(p => (JsonNode)Uri(p)).ToArray()) });
        }
        else
        {
            await ProgressAsync("end", null); // loose .cs files: Roslyn still helps with them on its own
        }
    }

    private async Task RestoreAsync(JsonNode id, JsonNode? parameters)
    {
        var projects = parameters?["projectFilePaths"]?.AsArray().Select(p => p?.GetValue<string>()).OfType<string>().ToList() ?? [];
        try
        {
            if (projects.Count > 0)
            {
                await ProgressAsync("report", $"C#: restoring packages for {Describe(projects)}");
                await _restore(projects, CancellationToken.None);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await NotifyCoderAsync("window/showMessage", new JsonObject { ["type"] = 2, ["message"] = $"C#: restoring packages failed: {exception.Message}" });
        }

        await AnswerServerAsync(id, null);
    }

    private static string Describe(IReadOnlyList<string> projects) =>
        projects.Count == 1 ? Path.GetFileNameWithoutExtension(projects[0]) : $"{projects.Count} projects";

    // Diagnostics -------------------------------------------------------------------------------------------

    /// <summary>Asks Roslyn for every open file's errors once edits settle (an edit in one file can break another).</summary>
    private void ScheduleDiagnostics()
    {
        var generation = Interlocked.Increment(ref _diagnosticsGeneration);
        _ = Task.Run(async () =>
        {
            await Task.Delay(DiagnosticsDelay);
            if (generation != Volatile.Read(ref _diagnosticsGeneration))
            {
                return; // more edits came: their own run will ask
            }

            await _diagnosticsGate.WaitAsync();
            try
            {
                foreach (var (uri, version) in _openDocuments.ToArray())
                {
                    if (generation != Volatile.Read(ref _diagnosticsGeneration))
                    {
                        return;
                    }

                    await PullAsync(uri, version);
                }
            }
            finally
            {
                _diagnosticsGate.Release();
            }
        });
    }

    private async Task PullAsync(string uri, int version)
    {
        JsonNode? report;
        try
        {
            var parameters = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } };
            if (_lastResultIds.TryGetValue(uri, out var previous))
            {
                parameters["previousResultId"] = previous;
            }

            report = await RequestServerAsync("textDocument/diagnostic", parameters, TimeSpan.FromSeconds(30));
        }
        catch (Exception exception) when (exception is RpcException or TimeoutException or IOException)
        {
            return; // the file may not be part of a loaded project yet; the next edit asks again
        }

        if (report?["kind"]?.GetValue<string>() is not "full" || !_openDocuments.ContainsKey(uri))
        {
            return; // "unchanged": Coder already shows the same
        }

        if (report["resultId"]?.GetValue<string>() is { } resultId)
        {
            _lastResultIds[uri] = resultId;
        }

        var items = new JsonArray();
        foreach (var item in report["items"]?.AsArray() ?? [])
        {
            if (item?.DeepClone() is JsonObject diagnostic)
            {
                // Roslyn marks its own kinds of diagnostic with private tag numbers; LSP only has 1 (unnecessary) and 2 (deprecated).
                if (diagnostic["tags"] is JsonArray tags)
                {
                    var known = tags.Select(t => t?.GetValue<int>() ?? 0).Where(t => t is 1 or 2).Select(t => (JsonNode)t).ToArray();
                    diagnostic["tags"] = new JsonArray(known);
                }

                if (diagnostic["severity"]?.GetValue<int>() == 4 && diagnostic["tags"] is JsonArray { Count: > 0 })
                {
                    continue; // "unnecessary code" hints: Coder would show them as problems; they belong to fading, which it doesn't draw
                }

                items.Add((JsonNode)diagnostic);
            }
        }

        await PublishAsync(uri, version, items);
    }

    private Task PublishAsync(string uri, int? version, JsonArray diagnostics)
    {
        var parameters = new JsonObject { ["uri"] = uri, ["diagnostics"] = diagnostics };
        if (version is { } v)
        {
            parameters["version"] = v;
        }

        return NotifyCoderAsync("textDocument/publishDiagnostics", parameters);
    }

    /// <summary>True once Roslyn has loaded the projects (tests).</summary>
    internal bool ProjectsLoaded => _projectsLoaded;

    // Messages ----------------------------------------------------------------------------------------------

    private async Task<JsonNode?> RequestServerAsync(string method, JsonNode parameters, TimeSpan timeout)
    {
        var id = OwnIdPrefix + Interlocked.Increment(ref _nextId);
        var waiting = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiting;
        await _toServer(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }.ToJsonString());
        if (await Task.WhenAny(waiting.Task, Task.Delay(timeout)) != waiting.Task)
        {
            _pending.TryRemove(id, out _);
            await NotifyServerAsync("$/cancelRequest", new JsonObject { ["id"] = id });
            throw new TimeoutException($"{method} took too long.");
        }

        return await waiting.Task;
    }

    private Task AnswerServerAsync(JsonNode id, JsonNode? result) =>
        _toServer(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }.ToJsonString());

    private Task NotifyServerAsync(string method, JsonNode parameters) =>
        _toServer(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters }.ToJsonString());

    private Task NotifyCoderAsync(string method, JsonNode parameters) =>
        _toCoder(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters }.ToJsonString());

    /// <summary>Progress in Coder's status bar, on the bridge's own token (Coder accepts any).</summary>
    public Task ProgressAsync(string kind, string? text)
    {
        var value = new JsonObject { ["kind"] = kind };
        if (text is not null)
        {
            value[kind == "begin" ? "title" : "message"] = text;
        }

        return NotifyCoderAsync("$/progress", new JsonObject { ["token"] = "coder.csharp.progress", ["value"] = value });
    }

    private static JsonObject? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Uri(string path) => new System.Uri(Path.GetFullPath(path)).AbsoluteUri;
}
