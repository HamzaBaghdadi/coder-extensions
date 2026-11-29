using System.Text.Json.Nodes;
using CSharp.Solution;
using static CSharp.Explorer.Ui;

namespace CSharp.Explorer;

/// <summary>What Solution Explorer shows: a solution, or the projects of a folder without one.</summary>
public sealed record WorkspaceSnapshot(string Root, SolutionInfo? Solution, IReadOnlyList<string> LooseProjects, IReadOnlyDictionary<string, ProjectInfo> Projects)
{
    public IEnumerable<string> AllProjectPaths => Solution?.Projects.Select(p => p.Path) ?? LooseProjects;

    public ProjectInfo? Project(string path) => Projects.TryGetValue(path, out var info) ? info : null;

    /// <summary>The project a file or folder belongs to: the one whose folder holds it most closely.</summary>
    public ProjectInfo? ProjectOf(string path) => Projects.Values
        .Where(p => path.StartsWith(p.Folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || path.Equals(p.Folder, StringComparison.OrdinalIgnoreCase))
        .OrderByDescending(p => p.Folder.Length)
        .FirstOrDefault();
}

/// <summary>Builds Solution Explorer's tree. Item ids say what they are: <c>proj:</c>, <c>dir:</c>, <c>file:</c>, <c>pkg:</c>…</summary>
public static class SolutionTree
{
    /// <summary>Folders a project's tree leaves out: build output and tool folders.</summary>
    public static readonly HashSet<string> HiddenFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".vs", ".git", ".idea", ".vscode", ".coder", "node_modules", "TestResults",
    };

    private const int MaxEntriesPerFolder = 2000;

    public static JsonArray Build(WorkspaceSnapshot workspace, ISet<string> expandedFolders, string? startupProject)
    {
        if (workspace.Solution is { } solution)
        {
            var count = solution.Projects.Count();
            return
            [
                Item("solution", $"Solution '{solution.Name}'", icon: $"file:{Path.GetFileName(solution.Path)}",
                    detail: count == 1 ? "1 project" : $"{count} projects",
                    children: Items(solution.Entries.Select(e => Entry(workspace, e, expandedFolders, startupProject, string.Empty))),
                    menu: SolutionMenu(hasSolution: true), expanded: true),
            ];
        }

        if (workspace.LooseProjects.Count == 0)
        {
            return [];
        }

        return Items(workspace.LooseProjects.Select(p => Project(workspace, p, Path.GetFileNameWithoutExtension(p), expandedFolders, startupProject)));
    }

    private static JsonNode Entry(WorkspaceSnapshot workspace, SolutionEntry entry, ISet<string> expanded, string? startup, string parentPath) => entry switch
    {
        SolutionFolder folder => Item($"sf:{parentPath}/{folder.Name}", folder.Name, icon: $"folder:{folder.Name}",
            children: Items(folder.Children.Select(c => Entry(workspace, c, expanded, startup, $"{parentPath}/{folder.Name}"))), expanded: true),
        SolutionProject project => Project(workspace, project.Path, project.Name, expanded, startup),
        _ => Item("unknown", entry.Name),
    };

    private static JsonNode Project(WorkspaceSnapshot workspace, string path, string name, ISet<string> expanded, string? startup)
    {
        if (workspace.Project(path) is not { } info)
        {
            return Item($"proj:{path}", name, icon: $"file:{Path.GetFileName(path)}",
                detail: File.Exists(path) ? "couldn't be read" : "missing", menu: [Menu("removeFromSolution", "Remove from Solution", danger: true)]);
        }

        var details = new List<string>();
        if (info.TargetFrameworks.Count > 0)
        {
            details.Add(string.Join(", ", info.TargetFrameworks));
        }

        if (info.IsTest)
        {
            details.Add("tests");
        }

        if (string.Equals(startup, path, StringComparison.OrdinalIgnoreCase))
        {
            details.Add("startup");
        }

        var children = new JsonArray { Dependencies(workspace, info) };
        foreach (var node in Folder(info.Folder, expanded, skipFile: info.Path))
        {
            children.Add(node);
        }

        return Item($"proj:{path}", name, icon: $"file:{Path.GetFileName(path)}", detail: string.Join(" · ", details),
            children: children, menu: ProjectMenu(info, isStartup: string.Equals(startup, path, StringComparison.OrdinalIgnoreCase), inSolution: workspace.Solution is not null), expanded: true);
    }

    private static JsonNode Dependencies(WorkspaceSnapshot workspace, ProjectInfo project)
    {
        var groups = new JsonArray();
        if (project.TargetFrameworks.Count > 0)
        {
            groups.Add(Item($"fws:{project.Path}", "Frameworks", icon: "folder:frameworks",
                children: Items(project.TargetFrameworks.Select(f => Item($"fw:{project.Path}|{f}", f, icon: "file:framework.dll")))));
        }

        if (project.Packages.Count > 0)
        {
            groups.Add(Item($"pkgs:{project.Path}", "Packages", icon: "folder:packages", detail: project.Packages.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                children: Items(project.Packages.Select(p => Item($"pkg:{project.Path}|{p.Id}", p.Id, icon: "file:nuget.config", detail: p.Version,
                    menu: [Menu("updatePackage", "Update to Latest Version"), Menu("managePackages", "Manage NuGet Packages…"), Separator(), Menu("removePackage", "Remove Package", danger: true)]))),
                menu: [Menu("addPackage", "Add NuGet Package…"), Menu("managePackages", "Manage NuGet Packages…")]));
        }

        if (project.ProjectReferences.Count > 0)
        {
            groups.Add(Item($"refs:{project.Path}", "Projects", icon: "folder:references", detail: project.ProjectReferences.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                children: Items(project.ProjectReferences.Select(r => Item($"ref:{project.Path}|{r}", Path.GetFileNameWithoutExtension(r), icon: $"file:{Path.GetFileName(r)}",
                    menu: [Menu("openReferenced", "Open Project File"), Separator(), Menu("removeReference", "Remove Reference", danger: true)]))),
                menu: [Menu("addReference", "Add Project Reference…")]));
        }

        return Item($"deps:{project.Path}", "Dependencies", icon: "folder:dependencies", children: groups,
            menu: [Menu("addPackage", "Add NuGet Package…"), Menu("managePackages", "Manage NuGet Packages…"), Menu("addReference", "Add Project Reference…")]);
    }

    /// <summary>A folder's contents (folders first, then files); a collapsed folder gets one placeholder child so it shows an arrow.</summary>
    private static IEnumerable<JsonNode> Folder(string folder, ISet<string> expanded, string? skipFile = null)
    {
        List<string> directories, files;
        try
        {
            directories = Directory.EnumerateDirectories(folder)
                .Where(d => !HiddenFolders.Contains(Path.GetFileName(d)) && !IsOtherProject(d))
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                .ToList();
            files = Directory.EnumerateFiles(folder)
                .Where(f => !string.Equals(f, skipFile, StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".user", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        var shown = 0;
        foreach (var directory in directories)
        {
            if (shown++ >= MaxEntriesPerFolder)
            {
                break;
            }

            var name = Path.GetFileName(directory);
            var children = expanded.Contains(directory)
                ? Items(Folder(directory, expanded))
                : [Item($"more:{directory}", "…")];
            if (children.Count == 0)
            {
                children = [Item($"empty:{directory}", "(empty)")];
            }

            yield return Item($"dir:{directory}", name, icon: $"folder:{name}", children: children, menu: FolderMenu());
        }

        foreach (var file in files)
        {
            if (shown++ >= MaxEntriesPerFolder)
            {
                yield return Item($"truncated:{folder}", $"{directories.Count + files.Count - MaxEntriesPerFolder} more items not shown");
                yield break;
            }

            yield return Item($"file:{file}", Path.GetFileName(file), icon: $"file:{Path.GetFileName(file)}", menu: FileMenu());
        }
    }

    /// <summary>A folder holding its own project belongs to that project, not this one (as the SDK sees it).</summary>
    private static bool IsOtherProject(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*.*proj").Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Right-click menus (entry ids are the actions App runs) ----------------------------------------------------

    public static JsonArray SolutionMenu(bool hasSolution) =>
    [
        Menu("build", "Build"), Menu("rebuild", "Rebuild"), Menu("clean", "Clean"), Menu("restore", "Restore Packages"), Menu("test", "Run Tests"),
        Separator(),
        Menu("newProject", "Add New Project…"), Menu("addExisting", "Add Existing Project…"),
        Separator(),
        Menu(hasSolution ? "openSolutionFile" : "newSolution", hasSolution ? "Open Solution File" : "Create Solution File"),
    ];

    private static JsonArray ProjectMenu(ProjectInfo project, bool isStartup, bool inSolution)
    {
        var menu = new JsonArray { Menu("build", "Build"), Menu("rebuild", "Rebuild"), Menu("clean", "Clean") };
        if (project.IsRunnable)
        {
            menu.Add(Menu("run", "Run"));
            menu.Add(Menu("watch", "Run with Hot Reload (dotnet watch)"));
        }

        if (project.IsTest)
        {
            menu.Add(Menu("test", "Run Tests"));
        }

        menu.Add(Menu("publish", "Publish"));
        menu.Add(Separator());
        menu.Add(Menu("newFile", "New File…"));
        menu.Add(Menu("newFolder", "New Folder…"));
        menu.Add(Separator());
        menu.Add(Menu("addPackage", "Add NuGet Package…"));
        menu.Add(Menu("managePackages", "Manage NuGet Packages…"));
        menu.Add(Menu("addReference", "Add Project Reference…"));
        menu.Add(Separator());
        menu.Add(Menu("openProjectFile", "Open Project File"));
        if (project.IsRunnable && !isStartup)
        {
            menu.Add(Menu("setStartup", "Set as Startup Project"));
        }

        if (inSolution)
        {
            menu.Add(Separator());
            menu.Add(Menu("removeFromSolution", "Remove from Solution", danger: true));
        }

        return menu;
    }

    private static JsonArray FolderMenu() =>
    [
        Menu("newFile", "New File…"), Menu("newFolder", "New Folder…"),
        Separator(),
        Menu("rename", "Rename…"), Menu("delete", "Delete", danger: true),
    ];

    private static JsonArray FileMenu() =>
    [
        Menu("open", "Open"),
        Separator(),
        Menu("rename", "Rename…"), Menu("delete", "Delete", danger: true),
    ];
}
