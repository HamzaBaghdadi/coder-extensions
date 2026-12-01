using System.Text.Json;
using System.Text.Json.Nodes;
using CSharp.Infrastructure;
using CSharp.Roslyn;
using CSharp.Solution;
using CSharp.Testing;
using static CSharp.Explorer.Ui;

namespace CSharp.Explorer;

/// <summary>
/// The extension program: Solution Explorer (a side-bar view beside Coder's Explorer) with its Tests tab, the NuGet
/// package manager (an editor tab per project), and the C# commands. It reads the solution and projects itself
/// and runs the .NET CLI for everything that changes them, so the files stay exactly what <c>dotnet</c> writes.
/// </summary>
public sealed partial class App : IDisposable
{
    public const string ExplorerView = "csharp.solutionExplorer";
    public const string NuGetPanel = "csharp.nuget";

    private readonly JsonRpcPeer _coder;
    private readonly object _gate = new();
    private readonly HashSet<string> _expanded = new(StringComparer.OrdinalIgnoreCase);
    private readonly TestExplorer _tests;
    private readonly Dictionary<string, NuGetView> _nuget = new(StringComparer.OrdinalIgnoreCase);
    private string? _root;
    private WorkspaceSnapshot? _workspace;
    private string? _startup;
    private string _tab = "solution";
    private bool _viewShown;
    private string? _selected;
    private FileSystemWatcher? _watcher;
    private Timer? _reloadTimer;

    public App(JsonRpcPeer coder)
    {
        _coder = coder;
        _tests = new TestExplorer(() => _workspace, () => DotNetPath, () => _ = RenderAsync(), OpenAsync, StatusAsync);
    }

    /// <summary>The .NET CLI, found once.</summary>
    internal string? DotNetPath { get; } = DotNet.Find();

    public void Register(TaskCompletionSource exit)
    {
        _coder.OnRequest("initialize", (p, _) =>
        {
            _root = p?["workspaceFolders"]?[0]?.GetValue<string>();
            return Task.FromResult<JsonNode?>(new JsonObject { ["name"] = "csharp" });
        });
        _coder.OnNotification("initialized", p =>
        {
            Load();
            _ = PrefetchLanguageServerAsync();
        });
        _coder.OnNotification("workspace/foldersChanged", p =>
        {
            _root = p?["folders"]?[0]?.GetValue<string>();
            lock (_gate)
            {
                _expanded.Clear();
            }

            Load();
            _ = RenderAsync();
        });
        _coder.OnNotification("editor/activeChanged", _ => { });
        _coder.OnNotification("editor/selectionChanged", _ => { });
        _coder.OnNotification("diagnostics/changed", _ => { });
        _coder.OnRequest("commands/execute", async (p, _) =>
        {
            await RunCommandAsync(p?["command"]?.GetValue<string>() ?? string.Empty);
            return null;
        });
        _coder.OnNotification("panel/event", p => _ = OnPanelEventAsync(p));
        _coder.OnNotification("panel/closed", p =>
        {
            if (p?["panel"]?.GetValue<string>() == NuGetPanel && p["key"]?.GetValue<string>() is { } key)
            {
                lock (_gate)
                {
                    _nuget.Remove(key);
                }
            }
        });
        _coder.OnRequest("shutdown", (_, _) => Task.FromResult<JsonNode?>(null));
        _coder.OnNotification("exit", _ => exit.TrySetResult());
    }

    // The workspace ---------------------------------------------------------------------------------------------

    /// <summary>Reads the folder's solution (or projects) and every project file, and watches the folder for changes.</summary>
    private void Load()
    {
        var root = _root;
        WorkspaceSnapshot? snapshot = null;
        if (root is not null && Directory.Exists(root))
        {
            var (solutionPath, loose) = Workspace.Find(root);
            SolutionInfo? solution = null;
            if (solutionPath is not null)
            {
                try
                {
                    solution = SolutionFile.Read(solutionPath);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or System.Xml.XmlException or UnauthorizedAccessException)
                {
                    _ = StatusAsync($"C#: couldn't read {Path.GetFileName(solutionPath)}: {exception.Message}");
                }
            }

            var projects = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in solution?.Projects.Select(p => p.Path) ?? loose)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        projects[path] = ProjectFile.Read(path);
                    }
                }
                catch (Exception exception) when (exception is IOException or System.Xml.XmlException or UnauthorizedAccessException or InvalidDataException)
                {
                    // shown as "couldn't be read"
                }
            }

            snapshot = new WorkspaceSnapshot(root, solution, solution is null ? loose : [], projects);
        }

        lock (_gate)
        {
            _workspace = snapshot;
            _startup = snapshot is null ? null : Settings.StartupProject(snapshot.Root) is { } saved && snapshot.Projects.ContainsKey(saved)
                ? saved
                : snapshot.Projects.Values.Where(p => p.IsRunnable).Select(p => p.Path).FirstOrDefault();
        }

        Watch(root);
    }

    private void Watch(string? root)
    {
        _watcher?.Dispose();
        _watcher = null;
        if (root is null || !Directory.Exists(root))
        {
            return;
        }

        _watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite };
        FileSystemEventHandler changed = (_, e) => OnFileChanged(e.FullPath);
        _watcher.Created += changed;
        _watcher.Deleted += changed;
        _watcher.Changed += changed;
        _watcher.Renamed += (_, e) => OnFileChanged(e.FullPath);
        _watcher.EnableRaisingEvents = true;
    }

    private void OnFileChanged(string path)
    {
        var separator = Path.DirectorySeparatorChar;
        if (path.Contains($"{separator}bin{separator}", StringComparison.OrdinalIgnoreCase) || path.Contains($"{separator}obj{separator}", StringComparison.OrdinalIgnoreCase)
            || path.Contains($"{separator}.git{separator}", StringComparison.OrdinalIgnoreCase) || path.Contains($"{separator}.vs{separator}", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // A burst of changes (a build, a git checkout) reloads once it settles.
        _reloadTimer?.Dispose();
        _reloadTimer = new Timer(_ =>
        {
            Load();
            _ = RenderAsync();
        }, null, 400, Timeout.Infinite);
    }

    /// <summary>
    /// Fetches the language server in the background as soon as a C# folder opens, so the first C# file doesn't
    /// wait for the download (the language server waits for this one if it is still going).
    /// </summary>
    private async Task PrefetchLanguageServerAsync()
    {
        if (_workspace is not { Projects.Count: > 0 } || RoslynServer.Tool.IsInstalled || DotNetPath is null
            || await DotNet.RuntimeMajorAsync(DotNetPath) < RoslynServer.RuntimeMajor)
        {
            return;
        }

        try
        {
            await Download.EnsureAsync(RoslynServer.Tool);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or TaskCanceledException or UnauthorizedAccessException)
        {
            await Console.Error.WriteLineAsync($"Prefetching the language server failed: {exception.Message}");
        }
    }

    // Rendering -------------------------------------------------------------------------------------------------

    private async Task RenderAsync(bool reveal = false)
    {
        if (!_viewShown && !reveal)
        {
            return;
        }

        _viewShown = true;
        JsonNode content;
        lock (_gate)
        {
            content = Content();
        }

        try
        {
            await _coder.RequestAsync("panel/show", new JsonObject { ["panel"] = ExplorerView, ["content"] = content, ["reveal"] = reveal });
        }
        catch (Exception exception) when (exception is RpcException or IOException)
        {
            await Console.Error.WriteLineAsync($"panel/show failed: {exception.Message}");
        }
    }

    private JsonNode Content()
    {
        var failed = _tests.FailedCount;
        return new JsonObject
        {
            ["type"] = "column",
            ["padding"] = 8,
            ["gap"] = 6,
            ["scroll"] = true,
            ["children"] = new JsonArray
            {
                (JsonNode)new JsonObject
                {
                    ["type"] = "tabs",
                    ["id"] = "tab",
                    ["selected"] = _tab,
                    ["items"] = new JsonArray
                    {
                        (JsonNode)new JsonObject { ["id"] = "solution", ["label"] = "Solution", ["content"] = SolutionContent() },
                        (JsonNode)new JsonObject
                        {
                            ["id"] = "tests",
                            ["label"] = "Tests",
                            ["badge"] = failed > 0 ? failed.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
                            ["content"] = _tests.Content(),
                        },
                    },
                },
            },
        };
    }

    private JsonNode SolutionContent()
    {
        if (DotNetPath is null)
        {
            return Column(
                Text("The .NET SDK isn't installed (or isn't on PATH).", "warning"),
                Text("Install it from https://dot.net/download, then restart Semi Coder.", "muted", selectable: true));
        }

        if (_workspace is not { } workspace || (workspace.Solution is null && workspace.LooseProjects.Count == 0))
        {
            return Column(
                Text(_root is null ? "Open a folder to see its solution." : "No .NET solution or project in this folder.", "muted"),
                _root is null ? null : Row(Button("newProject", "New Project…", "primary")));
        }

        var runnable = _startup is not null;
        var toolbar = Row(
            Button("build", "Build", "secondary"),
            Button("run", "Run", "secondary", disabled: !runnable),
            Button("test", "Test", "ghost"),
            new JsonObject { ["type"] = "spacer" },
            Button("newProject", "New Project…", "ghost"),
            Button("refresh", "Refresh", "ghost"));
        var tree = new JsonObject { ["type"] = "tree", ["id"] = "tree", ["items"] = SolutionTree.Build(workspace, _expanded, _startup), ["selected"] = _selected };
        return Column(toolbar, tree);
    }

    // Events ----------------------------------------------------------------------------------------------------

    private async Task OnPanelEventAsync(JsonNode? p)
    {
        var panel = p?["panel"]?.GetValue<string>();
        var id = p?["id"]?.GetValue<string>() ?? string.Empty;
        var type = p?["type"]?.GetValue<string>() ?? string.Empty;
        var value = p?["value"];
        try
        {
            if (panel == NuGetPanel && p?["key"]?.GetValue<string>() is { } key)
            {
                NuGetView? view;
                lock (_gate)
                {
                    view = _nuget.GetValueOrDefault(key);
                }

                if (view is not null)
                {
                    await view.OnEventAsync(id, type, value);
                }

                return;
            }

            if (panel != ExplorerView)
            {
                return;
            }

            if (id == "tab" && type == "select")
            {
                _tab = value?.GetValue<string>() ?? "solution";
                if (_tab == "tests")
                {
                    _tests.DiscoverIfNeeded();
                }

                await RenderAsync();
                return;
            }

            if (id.StartsWith("tests.", StringComparison.Ordinal) || id == "testTree")
            {
                await _tests.OnEventAsync(id, type, value);
                return;
            }

            switch (id, type)
            {
                case ("tree", "select"):
                    await OnSelectAsync(value?["item"]?.GetValue<string>() ?? string.Empty);
                    return;
                case ("tree", "activate"):
                    await OnActivateAsync(value?["item"]?.GetValue<string>() ?? string.Empty);
                    return;
                case ("tree", "menu"):
                    await RunActionAsync(value?["action"]?.GetValue<string>() ?? string.Empty, value?["item"]?.GetValue<string>() ?? string.Empty);
                    return;
                case (_, "click"):
                    await RunToolbarAsync(id);
                    return;
            }
        }
        catch (Exception exception) when (exception is RpcException or IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            await StatusAsync($"C#: {exception.Message}");
        }
    }

    private async Task OnSelectAsync(string item)
    {
        _selected = item;
        if (item.StartsWith("file:", StringComparison.Ordinal))
        {
            await OpenAsync(item[5..]);
            return;
        }

        if (item.StartsWith("dir:", StringComparison.Ordinal))
        {
            var path = item[4..];
            lock (_gate)
            {
                if (!_expanded.Remove(path))
                {
                    _expanded.Add(path); // Coder opened or closed it in the tree: load its contents to match
                }
            }

            await RenderAsync();
            return;
        }

        if (item.StartsWith("more:", StringComparison.Ordinal))
        {
            lock (_gate)
            {
                _expanded.Add(item[5..]); // the tree remembered it open from before: fill it in
            }

            await RenderAsync();
        }
    }

    private Task OnActivateAsync(string item) => item switch
    {
        _ when item.StartsWith("proj:", StringComparison.Ordinal) => OpenAsync(item[5..]),
        _ when item.StartsWith("ref:", StringComparison.Ordinal) => OpenAsync(item[(item.IndexOf('|') + 1)..]),
        _ when item.StartsWith("pkg:", StringComparison.Ordinal) => ShowNuGetAsync(item[4..item.IndexOf('|')]),
        "solution" when _workspace?.Solution is { } solution => OpenAsync(solution.Path),
        _ => Task.CompletedTask,
    };

    // Shared helpers --------------------------------------------------------------------------------------------

    internal async Task OpenAsync(string path, int? line = null)
    {
        var parameters = new JsonObject { ["path"] = path };
        if (line is { } l)
        {
            parameters["range"] = new JsonObject
            {
                ["start"] = new JsonObject { ["line"] = l, ["character"] = 0 },
                ["end"] = new JsonObject { ["line"] = l, ["character"] = 0 },
            };
        }

        await _coder.RequestAsync("editor/open", parameters);
    }

    internal async Task StatusAsync(string text)
    {
        try
        {
            await _coder.RequestAsync("window/showMessage", new JsonObject { ["text"] = text });
        }
        catch (Exception exception) when (exception is RpcException or IOException)
        {
        }
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _reloadTimer?.Dispose();
        _tests.Dispose();
    }
}
