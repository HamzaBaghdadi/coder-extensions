using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CSharp.Solution;

/// <summary>A solution's contents: projects, grouped in solution folders.</summary>
public abstract record SolutionEntry(string Name);

/// <summary>A solution folder ("src", "tests"), only a grouping: it isn't a folder on disk.</summary>
public sealed record SolutionFolder(string Name, IReadOnlyList<SolutionEntry> Children) : SolutionEntry(Name);

/// <summary>A project in the solution, by its full path.</summary>
public sealed record SolutionProject(string Name, string Path) : SolutionEntry(Name);

/// <summary>A solution file (<c>.slnx</c> or the classic <c>.sln</c>), read.</summary>
public sealed record SolutionInfo(string Path, IReadOnlyList<SolutionEntry> Entries)
{
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);

    /// <summary>Every project, folders flattened.</summary>
    public IEnumerable<SolutionProject> Projects => Flatten(Entries);

    private static IEnumerable<SolutionProject> Flatten(IEnumerable<SolutionEntry> entries) =>
        entries.SelectMany(e => e switch
        {
            SolutionProject p => [p],
            SolutionFolder f => Flatten(f.Children),
            _ => [],
        });
}

/// <summary>Reads <c>.sln</c> and <c>.slnx</c> files.</summary>
public static partial class SolutionFile
{
    private const string FolderType = "2150E333-8FDC-42A3-9474-1A3956D46DE8";

    public static SolutionInfo Read(string path)
    {
        var text = File.ReadAllText(path);
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return new SolutionInfo(path, path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? ReadSlnx(text, folder) : ReadSln(text, folder));
    }

    // .slnx: <Solution><Folder Name="/src/"><Project Path="src/App/App.csproj" /></Folder><Project Path="..." /></Solution>

    internal static IReadOnlyList<SolutionEntry> ReadSlnx(string text, string folder)
    {
        var root = XDocument.Parse(text).Root ?? throw new InvalidDataException("An empty solution file.");
        var top = new List<SolutionEntry>();
        var folders = new Dictionary<string, (string Name, List<SolutionEntry> Children)>(StringComparer.OrdinalIgnoreCase);

        List<SolutionEntry> FolderList(string slashPath)
        {
            var trimmed = slashPath.Trim('/');
            if (trimmed.Length == 0)
            {
                return top;
            }

            if (folders.TryGetValue(trimmed, out var known))
            {
                return known.Children;
            }

            var cut = trimmed.LastIndexOf('/');
            var parent = cut < 0 ? top : FolderList(trimmed[..cut]);
            var entry = (Name: trimmed[(cut + 1)..], Children: new List<SolutionEntry>());
            folders[trimmed] = entry;
            parent.Add(new PendingFolder(entry.Name, trimmed));
            return entry.Children;
        }

        foreach (var element in root.Elements())
        {
            if (element.Name.LocalName == "Project" && element.Attribute("Path")?.Value is { } projectPath)
            {
                top.Add(Project(folder, projectPath));
            }
            else if (element.Name.LocalName == "Folder" && element.Attribute("Name")?.Value is { } folderName)
            {
                var list = FolderList(folderName);
                foreach (var project in element.Elements().Where(e => e.Name.LocalName == "Project"))
                {
                    if (project.Attribute("Path")?.Value is { } p)
                    {
                        list.Add(Project(folder, p));
                    }
                }
            }
        }

        return Resolve(top, folders);
    }

    /// <summary>A folder placeholder while reading .slnx; <see cref="Resolve"/> swaps in its children.</summary>
    private sealed record PendingFolder(string Name, string Key) : SolutionEntry(Name);

    private static List<SolutionEntry> Resolve(List<SolutionEntry> entries, Dictionary<string, (string Name, List<SolutionEntry> Children)> folders) =>
        entries.Select(e => e is PendingFolder pending
            ? new SolutionFolder(pending.Name, Resolve(folders[pending.Key].Children, folders))
            : e).ToList();

    // .sln: Project("{type}") = "Name", "relative\path.csproj", "{guid}" ... GlobalSection(NestedProjects): {child} = {parent}

    internal static IReadOnlyList<SolutionEntry> ReadSln(string text, string folder)
    {
        var projects = new Dictionary<string, (string Name, string Path, bool IsFolder)>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in ProjectLine().Matches(text))
        {
            var type = match.Groups["type"].Value;
            projects[match.Groups["guid"].Value] = (match.Groups["name"].Value, match.Groups["path"].Value, type.Equals(FolderType, StringComparison.OrdinalIgnoreCase));
        }

        var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nested = NestedSection().Match(text);
        if (nested.Success)
        {
            foreach (Match pair in NestedPair().Matches(nested.Groups["body"].Value))
            {
                parents[pair.Groups["child"].Value] = pair.Groups["parent"].Value;
            }
        }

        List<SolutionEntry> ChildrenOf(string? parent) => projects
            .Where(p => (parents.TryGetValue(p.Key, out var owner) ? owner : null) is var actual
                        && string.Equals(actual, parent, StringComparison.OrdinalIgnoreCase))
            .Where(p => p.Value.IsFolder || IsProjectFile(p.Value.Path))
            .Select(p => p.Value.IsFolder
                ? (SolutionEntry)new SolutionFolder(p.Value.Name, ChildrenOf(p.Key))
                : Project(folder, p.Value.Path, p.Value.Name))
            .ToList();

        return ChildrenOf(null);
    }

    private static bool IsProjectFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj" or ".sqlproj" or ".esproj" or ".shproj";

    private static SolutionProject Project(string folder, string relative, string? name = null)
    {
        var full = Path.GetFullPath(Path.Combine(folder, relative.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));
        return new SolutionProject(name ?? Path.GetFileNameWithoutExtension(full), full);
    }

    [GeneratedRegex("""^Project\("\{(?<type>[^}]+)\}"\)\s*=\s*"(?<name>[^"]*)"\s*,\s*"(?<path>[^"]*)"\s*,\s*"\{(?<guid>[^}]+)\}"\s*$""", RegexOptions.Multiline)]
    private static partial Regex ProjectLine();

    [GeneratedRegex(@"GlobalSection\(NestedProjects\)[^\r\n]*\r?\n(?<body>.*?)EndGlobalSection", RegexOptions.Singleline)]
    private static partial Regex NestedSection();

    [GeneratedRegex(@"\{(?<child>[^}]+)\}\s*=\s*\{(?<parent>[^}]+)\}")]
    private static partial Regex NestedPair();
}
