namespace CSharp.Roslyn;

/// <summary>What a folder holds for C#: its solution, else its projects.</summary>
public static class Workspace
{
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", ".git", ".vs", ".vscode", ".coder", ".idea", "packages", "artifacts", "TestResults",
    };

    /// <summary>
    /// The solution in the folder itself (<c>.slnx</c> or <c>.sln</c>; the one named like the folder when there are
    /// several), else every project below it (at most 6 levels down, skipping build output and tool folders).
    /// </summary>
    public static (string? Solution, IReadOnlyList<string> Projects) Find(string root)
    {
        if (!Directory.Exists(root))
        {
            return (null, []);
        }

        var solutions = Directory.EnumerateFiles(root, "*.slnx").Concat(Directory.EnumerateFiles(root, "*.sln")).ToList();
        if (solutions.Count > 0)
        {
            var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
            var named = solutions.FirstOrDefault(s => Path.GetFileNameWithoutExtension(s).Equals(folderName, StringComparison.OrdinalIgnoreCase));
            return (named ?? solutions.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).First(), []);
        }

        return (null, Projects(root));
    }

    /// <summary>Project files under a folder (C#, F#, VB), skipping build output and tool folders.</summary>
    public static IReadOnlyList<string> Projects(string root, int maxDepth = 6)
    {
        var found = new List<string>();
        void Walk(string folder, int depth)
        {
            try
            {
                found.AddRange(Directory.EnumerateFiles(folder, "*.*proj").Where(IsProject));
                if (depth >= maxDepth)
                {
                    return;
                }

                foreach (var child in Directory.EnumerateDirectories(folder))
                {
                    if (!SkippedFolders.Contains(Path.GetFileName(child)) && !Path.GetFileName(child).StartsWith('.'))
                    {
                        Walk(child, depth + 1);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // a folder we can't read
            }
        }

        Walk(root, 0);
        return found.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsProject(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj";
}
