using System.Text.Json.Nodes;
using CSharp.Infrastructure;
using CSharp.Roslyn;
using CSharp.Solution;

namespace CSharp.Explorer;

/// <summary>What Solution Explorer's menus, toolbar and the C# commands do.</summary>
public sealed partial class App
{
    // Commands (the palette) ------------------------------------------------------------------------------------

    private async Task RunCommandAsync(string command)
    {
        switch (command)
        {
            case "csharp.showSolutionExplorer":
                await RenderAsync(reveal: true);
                break;
            case "csharp.build":
                await DotNetInTerminalAsync("build", await SolutionOrProjectAsync());
                break;
            case "csharp.rebuild":
                await DotNetInTerminalAsync("rebuild", await SolutionOrProjectAsync());
                break;
            case "csharp.clean":
                await DotNetInTerminalAsync("clean", await SolutionOrProjectAsync());
                break;
            case "csharp.restore":
                await DotNetInTerminalAsync("restore", await SolutionOrProjectAsync());
                break;
            case "csharp.test":
                await DotNetInTerminalAsync("test", await SolutionOrProjectAsync());
                break;
            case "csharp.run":
                await DotNetInTerminalAsync("run", await StartupOrPickAsync());
                break;
            case "csharp.watch":
                await DotNetInTerminalAsync("watch", await StartupOrPickAsync());
                break;
            case "csharp.publish":
                await DotNetInTerminalAsync("publish", await PickProjectAsync("Publish which project?", p => p.IsRunnable));
                break;
            case "csharp.newProject":
                await NewProjectAsync();
                break;
            case "csharp.selectStartupProject":
                if (await PickProjectAsync("Select the startup project (Run and Debug start it)", p => p.IsRunnable) is { } startup)
                {
                    SetStartup(startup);
                }

                break;
            case "csharp.managePackages":
                if (await PickProjectAsync("Manage NuGet packages of which project?", _ => true) is { } project)
                {
                    await ShowNuGetAsync(project);
                }

                break;
            case "csharp.runTests":
                _tab = "tests";
                await RenderAsync(reveal: true);
                await _tests.RunAllAsync();
                break;
            default:
                throw new RpcException(RpcException.MethodNotFound, $"Unknown command {command}");
        }
    }

    private async Task RunToolbarAsync(string id)
    {
        switch (id)
        {
            case "build":
                await DotNetInTerminalAsync("build", await SolutionOrProjectAsync());
                break;
            case "run":
                await DotNetInTerminalAsync("run", await StartupOrPickAsync());
                break;
            case "test":
                _tab = "tests";
                await RenderAsync();
                await _tests.RunAllAsync();
                break;
            case "newProject":
                await NewProjectAsync();
                break;
            case "refresh":
                Load();
                await RenderAsync();
                break;
        }
    }

    // Menu actions ----------------------------------------------------------------------------------------------

    private async Task RunActionAsync(string action, string item)
    {
        // What the item stands for: the solution, a project, a folder or file, a package or a reference.
        var path = item switch
        {
            "solution" => _workspace?.Solution?.Path,
            _ when item.StartsWith("proj:", StringComparison.Ordinal) => item[5..],
            _ when item.StartsWith("dir:", StringComparison.Ordinal) => item[4..],
            _ when item.StartsWith("file:", StringComparison.Ordinal) => item[5..],
            _ when item.Contains('|', StringComparison.Ordinal) => item[(item.IndexOf(':') + 1)..item.IndexOf('|')], // the project a package or reference is in
            _ when item.IndexOf(':') > 0 => item[(item.IndexOf(':') + 1)..], // deps:, pkgs:, refs: carry their project
            _ => null,
        };
        var detail = item.Contains('|', StringComparison.Ordinal) ? item[(item.IndexOf('|') + 1)..] : null;

        switch (action)
        {
            case "build" or "rebuild" or "clean" or "restore" or "test" or "publish" or "run" or "watch" when path is not null:
                await DotNetInTerminalAsync(action, path);
                break;
            case "open" or "openProjectFile" or "openSolutionFile" when path is not null:
                await OpenAsync(path);
                break;
            case "openReferenced" when detail is not null:
                await OpenAsync(detail);
                break;
            case "newFile" when path is not null:
                await NewFileAsync(FolderOf(item, path));
                break;
            case "newFolder" when path is not null:
                await NewFolderAsync(FolderOf(item, path));
                break;
            case "rename" when path is not null:
                await RenameAsync(path);
                break;
            case "delete" when path is not null:
                await DeleteAsync(path);
                break;
            case "setStartup" when path is not null:
                SetStartup(path);
                break;
            case "addPackage" or "managePackages" when path is not null:
                await ShowNuGetAsync(path);
                break;
            case "updatePackage" when path is not null && detail is not null:
                await UpdatePackageAsync(path, detail);
                break;
            case "removePackage" when path is not null && detail is not null:
                await RunDotNetAsync(["remove", path, "package", detail], $"Removing {detail}…", $"Removed {detail}.");
                break;
            case "addReference" when path is not null:
                await AddReferenceAsync(path);
                break;
            case "removeReference" when path is not null && detail is not null:
                await RunDotNetAsync(["remove", path, "reference", detail], $"Removing the reference to {Path.GetFileNameWithoutExtension(detail)}…", "Reference removed.");
                break;
            case "removeFromSolution" when path is not null && _workspace?.Solution is { } solution:
                if (await ConfirmAsync($"Remove {Path.GetFileNameWithoutExtension(path)} from the solution?", "The project's files stay on disk.", "Remove"))
                {
                    await RunDotNetAsync(["sln", solution.Path, "remove", path], "Removing the project…", "Project removed from the solution.");
                }

                break;
            case "newProject":
                await NewProjectAsync();
                break;
            case "addExisting":
                await AddExistingProjectAsync();
                break;
            case "newSolution":
                await NewSolutionAsync();
                break;
        }
    }

    /// <summary>The folder a "New File…" goes in: the folder itself, a project's folder, or a file's folder.</summary>
    private static string FolderOf(string item, string path) =>
        item.StartsWith("dir:", StringComparison.Ordinal) ? path
        : item.StartsWith("file:", StringComparison.Ordinal) ? Path.GetDirectoryName(path)!
        : Directory.Exists(path) ? path : Path.GetDirectoryName(path)!;

    // Building and running --------------------------------------------------------------------------------------

    /// <summary>Runs a dotnet command on a solution or project in a terminal, where its output and errors stay readable.</summary>
    private async Task DotNetInTerminalAsync(string verb, string? target)
    {
        if (target is null)
        {
            return;
        }

        if (DotNetPath is null)
        {
            await StatusAsync("C#: the .NET SDK isn't installed (https://dot.net/download).");
            return;
        }

        var name = Path.GetFileNameWithoutExtension(target);
        string[] args = verb switch
        {
            "rebuild" => ["build", target, "--no-incremental"],
            "run" => ["run", "--project", target],
            "watch" => ["watch", "--project", target, "run"],
            "publish" => ["publish", target, "-c", "Release"],
            _ => [verb, target],
        };
        await _coder.RequestAsync("terminal/create", new JsonObject
        {
            ["name"] = $"{Capitalize(verb)} {name}",
            ["program"] = DotNetPath,
            ["args"] = new JsonArray(args.Select(a => (JsonNode)a).ToArray()),
            ["cwd"] = Path.GetDirectoryName(target),
            ["command"] = $"dotnet {string.Join(' ', args.Select(Quote))}",
        });
    }

    private static string Capitalize(string verb) => verb switch
    {
        "watch" => "Watch",
        _ => char.ToUpperInvariant(verb[0]) + verb[1..],
    };

    private static string Quote(string argument) => argument.Contains(' ', StringComparison.Ordinal) ? $"\"{argument}\"" : argument;

    /// <summary>The solution, else the only project, else one the user picks.</summary>
    private async Task<string?> SolutionOrProjectAsync()
    {
        if (_workspace?.Solution is { } solution)
        {
            return solution.Path;
        }

        return _workspace?.LooseProjects.Count == 1 ? _workspace.LooseProjects[0] : await PickProjectAsync("Which project?", _ => true);
    }

    private async Task<string?> StartupOrPickAsync()
    {
        if (_startup is not null)
        {
            return _startup;
        }

        if (await PickProjectAsync("Which project should run?", p => p.IsRunnable) is { } picked)
        {
            SetStartup(picked);
            return picked;
        }

        return null;
    }

    private void SetStartup(string project)
    {
        lock (_gate)
        {
            _startup = project;
        }

        if (_workspace is { } workspace)
        {
            Settings.SetStartupProject(workspace.Root, project);
        }

        _ = RenderAsync();
    }

    /// <summary>The startup project, for the debugger (Run and Debug).</summary>
    internal string? StartupProject => _startup;

    // Files and folders -----------------------------------------------------------------------------------------

    private async Task NewFileAsync(string folder)
    {
        var picked = await PickAsync("What kind of file?", Templates.Files.Select(t => (t.Id, t.Label, t.Description)));
        if (picked is null || Templates.Files.FirstOrDefault(t => t.Id == picked) is not { } template)
        {
            return;
        }

        var suggestion = template.Id switch
        {
            "interface" => "IService",
            "controller" => "ValuesController",
            "exception" => "MyException",
            "xunit" or "nunit" or "mstest" => "MyTests",
            "empty" => "file.txt",
            _ => template.Label.Replace(" ", string.Empty, StringComparison.Ordinal) + "1",
        };
        var name = (await InputAsync($"Name of the new {template.Label.ToLowerInvariant()}", suggestion))?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        // "Customer.cs" or "Customer": the template's extension once.
        var fileName = template.Extension.Length > 0 && !name.EndsWith(template.Extension, StringComparison.OrdinalIgnoreCase) ? name + template.Extension : name;
        var typeName = Path.GetFileNameWithoutExtension(fileName);
        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            await StatusAsync($"C#: \"{fileName}\" isn't a valid file name.");
            return;
        }

        var path = Path.Combine(folder, fileName);
        if (File.Exists(path))
        {
            await StatusAsync($"C#: {fileName} already exists.");
            await OpenAsync(path);
            return;
        }

        var project = _workspace?.ProjectOf(folder);
        var text = Templates.Render(template, typeName, project is null ? null : Templates.NamespaceFor(project, folder), project is null || Templates.SupportsFileScoped(project));
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(path, text);
        lock (_gate)
        {
            _expanded.Add(folder);
            _selected = $"file:{path}";
        }

        Load();
        await RenderAsync();
        await OpenAsync(path);
    }

    private async Task NewFolderAsync(string parent)
    {
        var name = (await InputAsync("Name of the new folder", "NewFolder"))?.Trim();
        if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return;
        }

        var path = Path.Combine(parent, name);
        Directory.CreateDirectory(path);
        lock (_gate)
        {
            _expanded.Add(parent);
            _expanded.Add(path);
            _selected = $"dir:{path}";
        }

        await RenderAsync();
    }

    private async Task RenameAsync(string path)
    {
        var isFolder = Directory.Exists(path);
        var name = (await InputAsync($"New name for {Path.GetFileName(path)}", Path.GetFileName(path)))?.Trim();
        if (string.IsNullOrEmpty(name) || name == Path.GetFileName(path) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return;
        }

        var target = Path.Combine(Path.GetDirectoryName(path)!, name);
        if (File.Exists(target) || Directory.Exists(target))
        {
            await StatusAsync($"C#: {name} already exists.");
            return;
        }

        if (isFolder)
        {
            Directory.Move(path, target);
            lock (_gate)
            {
                if (_expanded.Remove(path))
                {
                    _expanded.Add(target);
                }
            }
        }
        else
        {
            File.Move(path, target);
        }

        _selected = (isFolder ? "dir:" : "file:") + target;
        await RenderAsync();
    }

    private async Task DeleteAsync(string path)
    {
        var isFolder = Directory.Exists(path);
        if (!await ConfirmAsync($"Delete {Path.GetFileName(path)}?", isFolder ? "The folder and everything in it are deleted from disk." : "The file is deleted from disk.", "Delete"))
        {
            return;
        }

        if (isFolder)
        {
            Directory.Delete(path, recursive: true);
        }
        else
        {
            File.Delete(path);
        }

        await RenderAsync();
    }

    // Projects and solutions ------------------------------------------------------------------------------------

    private async Task NewProjectAsync()
    {
        if (_root is null)
        {
            await StatusAsync("C#: open a folder first.");
            return;
        }

        var templates = Templates.Projects.Where(t => !t.WindowsOnly || OperatingSystem.IsWindows());
        var picked = await PickAsync("New project: pick a template", templates.Select(t => (t.ShortName, t.Label, t.Description)));
        if (picked is null)
        {
            return;
        }

        var label = Templates.Projects.First(t => t.ShortName == picked).Label;
        var name = (await InputAsync($"Name of the new {label}", Templates.Projects.First(t => t.ShortName == picked).ShortName switch
        {
            "classlib" => "MyLibrary",
            "xunit" or "nunit" or "mstest" => "MyProject.Tests",
            "webapi" => "MyApi",
            _ => "MyApp",
        }))?.Trim();
        if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return;
        }

        var parent = _workspace?.Solution is { } solution ? Path.GetDirectoryName(solution.Path)! : _root;
        var output = Path.Combine(parent, name);
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
        {
            await StatusAsync($"C#: the folder {name} already exists and isn't empty.");
            return;
        }

        if (!await RunDotNetAsync(["new", picked, "-n", name, "-o", output], $"Creating {name} ({label})…", null))
        {
            return;
        }

        var project = Directory.EnumerateFiles(output, "*.*proj").FirstOrDefault();
        if (project is not null && _workspace?.Solution is { } sln)
        {
            await RunDotNetAsync(["sln", sln.Path, "add", project], null, null);
        }

        await StatusAsync($"C#: created {name}.");
        Load();
        await RenderAsync(reveal: true);
        var main = new[] { "Program.cs", "Class1.cs", "UnitTest1.cs", "Test1.cs" }.Select(f => Path.Combine(output, f)).FirstOrDefault(File.Exists);
        if (main is not null)
        {
            await OpenAsync(main);
        }
    }

    private async Task AddExistingProjectAsync()
    {
        if (_workspace?.Solution is not { } solution)
        {
            return;
        }

        var picked = await _coder.RequestAsync("window/showOpenDialog", new JsonObject { ["title"] = "Add existing projects to the solution", ["multiple"] = true });
        foreach (var path in picked?["paths"]?.AsArray().Select(p => p?.GetValue<string>()).OfType<string>() ?? [])
        {
            if (Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj")
            {
                await RunDotNetAsync(["sln", solution.Path, "add", path], $"Adding {Path.GetFileNameWithoutExtension(path)}…", $"Added {Path.GetFileNameWithoutExtension(path)}.");
            }
            else
            {
                await StatusAsync($"C#: {Path.GetFileName(path)} isn't a project file (.csproj).");
            }
        }
    }

    /// <summary>A solution file for a folder of projects, named after the folder, with every project in it.</summary>
    private async Task NewSolutionAsync()
    {
        if (_root is null || _workspace is null)
        {
            return;
        }

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(_root));
        if (!await RunDotNetAsync(["new", "sln", "-n", name, "-o", _root], "Creating the solution…", null))
        {
            return;
        }

        var created = Workspace.Find(_root).Solution;
        if (created is not null && _workspace.LooseProjects.Count > 0)
        {
            await RunDotNetAsync(["sln", created, "add", .. _workspace.LooseProjects], "Adding the projects…", $"Created {Path.GetFileName(created)}.");
        }
    }

    private async Task AddReferenceAsync(string project)
    {
        var info = _workspace?.Project(project);
        var candidates = _workspace?.AllProjectPaths
            .Where(p => !p.Equals(project, StringComparison.OrdinalIgnoreCase) && info?.ProjectReferences.Contains(p, StringComparer.OrdinalIgnoreCase) != true)
            .ToList() ?? [];
        if (candidates.Count == 0)
        {
            await StatusAsync("C#: there's no other project to reference.");
            return;
        }

        var picked = await PickAsync($"Add a reference from {Path.GetFileNameWithoutExtension(project)} to", candidates.Select(c => (c, Path.GetFileNameWithoutExtension(c), Path.GetRelativePath(_root ?? string.Empty, c))));
        if (picked is not null)
        {
            await RunDotNetAsync(["add", project, "reference", picked], "Adding the reference…", $"{Path.GetFileNameWithoutExtension(project)} now references {Path.GetFileNameWithoutExtension(picked)}.");
        }
    }

    private async Task UpdatePackageAsync(string project, string id)
    {
        await StatusAsync($"C#: looking up the latest {id}…");
        var latest = await NuGetClient.LatestStableAsync(id);
        if (latest is null)
        {
            await StatusAsync($"C#: couldn't find {id} on nuget.org.");
            return;
        }

        await RunDotNetAsync(["add", project, "package", id, "--version", latest], $"Updating {id} to {latest}…", $"{id} is now {latest}.");
    }

    internal Task ShowNuGetAsync(string project)
    {
        NuGetView view;
        lock (_gate)
        {
            if (!_nuget.TryGetValue(project, out view!))
            {
                view = _nuget[project] = new NuGetView(_coder, project, () => _workspace?.Project(project), RunDotNetAsync);
            }
        }

        return view.ShowAsync();
    }

    // Asking and running ----------------------------------------------------------------------------------------

    /// <summary>
    /// Runs a dotnet command without a terminal (adding a package, a reference), with its progress in the status
    /// bar; a failure shows its last error line. Returns whether it worked.
    /// </summary>
    internal async Task<bool> RunDotNetAsync(IReadOnlyList<string> args, string? doing, string? done)
    {
        if (DotNetPath is null)
        {
            await StatusAsync("C#: the .NET SDK isn't installed (https://dot.net/download).");
            return false;
        }

        if (doing is not null)
        {
            await StatusAsync($"C#: {doing}");
        }

        var (code, output) = await DotNet.RunAsync(DotNetPath, args, _root);
        if (code != 0)
        {
            var error = output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase))
                        ?? output.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? $"dotnet {args[0]} failed.";
            await StatusAsync($"C#: {error}");
            return false;
        }

        if (done is not null)
        {
            await StatusAsync($"C#: {done}");
        }

        Load();
        await RenderAsync();
        return true;
    }

    private async Task<string?> PickProjectAsync(string placeholder, Func<ProjectInfo, bool> filter)
    {
        var projects = _workspace?.Projects.Values.Where(filter).ToList() ?? [];
        if (projects.Count == 0)
        {
            await StatusAsync("C#: there's no such project in this folder.");
            return null;
        }

        return projects.Count == 1
            ? projects[0].Path
            : await PickAsync(placeholder, projects.Select(p => (p.Path, p.Name, string.Join(", ", p.TargetFrameworks))));
    }

    internal async Task<string?> PickAsync(string placeholder, IEnumerable<(string Id, string Label, string Description)> items)
    {
        var list = new JsonArray(items.Select(i => (JsonNode)new JsonObject { ["id"] = i.Id, ["label"] = i.Label, ["description"] = i.Description }).ToArray());
        var picked = await _coder.RequestAsync("window/showQuickPick", new JsonObject { ["placeholder"] = placeholder, ["items"] = list });
        return picked?["id"]?.GetValue<string>();
    }

    internal async Task<string?> InputAsync(string prompt, string value)
    {
        var answer = await _coder.RequestAsync("window/showInputBox", new JsonObject { ["prompt"] = prompt, ["value"] = value });
        return answer?["value"]?.GetValue<string>();
    }

    private async Task<bool> ConfirmAsync(string message, string detail, string confirm)
    {
        var answer = await _coder.RequestAsync("window/showMessageRequest", new JsonObject
        {
            ["message"] = message,
            ["detail"] = detail,
            ["actions"] = new JsonArray(new JsonObject { ["title"] = confirm, ["id"] = "yes" }, new JsonObject { ["title"] = "Cancel", ["id"] = "no" }),
        });
        return answer?["id"]?.GetValue<string>() == "yes";
    }
}
