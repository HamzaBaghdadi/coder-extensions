using System.Text.Json.Nodes;

namespace ClaudeCode.Acp;

/// <summary>
/// What a Claude Code session offers a client beyond messages: its permission modes and models (ACP's session
/// <c>modes</c> and <c>models</c>, passed to <c>claude</c> as <c>--permission-mode</c> and <c>--model</c>), its
/// slash commands and skills (<c>available_commands_update</c>), and how full its context is (<c>usage_update</c>).
/// </summary>
public static class ClaudeOptions
{
    public const string Default = "default";

    /// <summary>Permission modes, as Claude Code names them (<c>default</c> passes no flag).</summary>
    public static readonly IReadOnlyList<(string Id, string Name, string Description)> Modes =
    [
        (Default, "Ask before edits", "Claude asks before it edits a file or runs a command."),
        ("acceptEdits", "Edit automatically", "Claude edits files without asking; it still asks before running commands."),
        ("plan", "Plan mode", "Claude explores and proposes a plan, without changing anything."),
        ("bypassPermissions", "Bypass permissions", "Claude does everything without asking. Use with care."),
    ];

    /// <summary>Models, as the aliases <c>claude --model</c> takes (<c>default</c> passes no flag).</summary>
    public static readonly IReadOnlyList<(string Id, string Name, string Description)> Models =
    [
        (Default, "Default", "Claude Code's default model for your account (recommended)."),
        ("fable", "Fable", "The most capable model."),
        ("opus", "Opus", "Very capable, for complex work."),
        ("sonnet", "Sonnet", "Fast and capable, for everyday work."),
        ("haiku", "Haiku", "The fastest, for quick tasks."),
    ];

    /// <summary>Commands Claude Code runs in a prompt even before it lists its own (it does at the start of each turn).</summary>
    private static readonly IReadOnlyList<string> StartingCommands = ["compact", "context", "init", "review", "security-review"];

    /// <summary>What Claude Code's own commands do (it lists only their names).</summary>
    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.Ordinal)
    {
        ["compact"] = "Summarize the conversation so far, to free up context",
        ["context"] = "Show what fills the context",
        ["init"] = "Create a CLAUDE.md that describes this project",
        ["review"] = "Review a pull request",
        ["security-review"] = "Review the pending changes for security issues",
        ["pr-comments"] = "Get the comments of a pull request",
        ["usage"] = "Show your plan's usage",
        ["cost"] = "Show this session's cost",
        ["insights"] = "Report on your Claude Code sessions",
        ["recap"] = "Recap this session",
        ["loop"] = "Run a prompt again and again on an interval",
        ["schedule"] = "Schedule a cloud agent",
        ["code-review"] = "Review the changes for bugs",
        ["simplify"] = "Review the changes for simplifications, and apply them",
        ["debug"] = "Find the cause of a bug",
        ["verify"] = "Check that a change works",
    };

    /// <summary>Commands that only work in Claude's interactive terminal (settings screens and the like), left out of the list.</summary>
    private static readonly HashSet<string> TerminalOnly = new(StringComparer.Ordinal)
    {
        "clear", "color", "config", "model", "effort", "fast", "focus", "output-style", "agents", "mcp", "import", "rename",
        "heapdump", "reload-plugins", "reload-skills", "autocompact", "auto-mode-setup", "doctor", "usage-credits", "extra-usage",
        "design-consent", "design-revoke", "team-onboarding", "login", "logout", "resume", "exit", "vim", "terminal-setup", "theme",
        "permissions", "hooks", "statusline", "ide", "memory", "add-dir", "bashes", "export", "release-notes", "upgrade",
        "privacy-settings", "status", "plugin", "plugins", "skill-doctor", "list-agents", "workflow-launch-exec", "ultrareview",
    };

    public static JsonObject ModesJson(string current) => new()
    {
        ["currentModeId"] = current,
        ["availableModes"] = new JsonArray([.. Modes.Select(m => (JsonNode)new JsonObject { ["id"] = m.Id, ["name"] = m.Name, ["description"] = m.Description })]),
    };

    public static JsonObject ModelsJson(string current) => new()
    {
        ["currentModelId"] = current,
        ["availableModels"] = new JsonArray([.. Models.Select(m => (JsonNode)new JsonObject { ["modelId"] = m.Id, ["name"] = m.Name, ["description"] = m.Description })]),
    };

    /// <summary>
    /// The commands to offer: the names Claude listed in its last <c>init</c> (or a few that always work before
    /// that), less those only its terminal runs, with descriptions from Claude's list above and from the command
    /// and skill files themselves (in the project's and the user's <c>.claude</c> folders).
    /// </summary>
    public static JsonArray Commands(IReadOnlyCollection<string>? listed, IReadOnlyCollection<string>? terminalOnly, string workingDirectory, string? home = null)
    {
        var files = CommandFiles(workingDirectory, home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var names = new List<string>(listed ?? [.. StartingCommands, .. files.Keys]);
        var result = new JsonArray();
        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            if (name.StartsWith("__", StringComparison.Ordinal) || TerminalOnly.Contains(name) || terminalOnly?.Contains(name) == true)
            {
                continue;
            }

            var description = files.GetValueOrDefault(name) ?? Descriptions.GetValueOrDefault(name);
            result.Add((JsonNode)new JsonObject { ["name"] = name, ["description"] = description ?? string.Empty });
        }

        return result;
    }

    /// <summary>Custom commands (<c>commands/*.md</c>) and skills (<c>skills/*/SKILL.md</c>) by name, with their descriptions.</summary>
    internal static Dictionary<string, string?> CommandFiles(string workingDirectory, string home)
    {
        var found = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var root in new[] { Path.Combine(workingDirectory, ".claude"), Path.Combine(home, ".claude") })
        {
            var commands = Path.Combine(root, "commands");
            if (Directory.Exists(commands))
            {
                foreach (var file in SafeFiles(commands, "*.md"))
                {
                    var name = Path.ChangeExtension(Path.GetRelativePath(commands, file), null).Replace('\\', ':').Replace('/', ':');
                    found.TryAdd(name, Describe(file));
                }
            }

            var skills = Path.Combine(root, "skills");
            if (Directory.Exists(skills))
            {
                foreach (var folder in SafeFolders(skills))
                {
                    var file = Path.Combine(folder, "SKILL.md");
                    if (File.Exists(file))
                    {
                        found.TryAdd(Frontmatter(file, "name") ?? Path.GetFileName(folder), Describe(file));
                    }
                }
            }
        }

        return found;
    }

    /// <summary>A command file's description: its frontmatter's, else its first line of text.</summary>
    private static string? Describe(string file) =>
        Frontmatter(file, "description") ?? ReadLines(file).Select(l => l.Trim().TrimStart('#').Trim()).FirstOrDefault(l => l.Length > 0 && l != "---");

    private static string? Frontmatter(string file, string key)
    {
        var lines = ReadLines(file).Take(40).ToList();
        if (lines.Count == 0 || lines[0].Trim() != "---")
        {
            return null;
        }

        foreach (var line in lines.Skip(1).TakeWhile(l => l.Trim() != "---"))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && line[..colon].Trim() == key)
            {
                var value = line[(colon + 1)..].Trim().Trim('"', '\'');
                return value.Length > 0 ? value : null;
            }
        }

        return null;
    }

    private static IEnumerable<string> ReadLines(string file)
    {
        try
        {
            return File.ReadLines(file).Take(60).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IEnumerable<string> SafeFiles(string folder, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories).Take(500).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IEnumerable<string> SafeFolders(string folder)
    {
        try
        {
            return Directory.EnumerateDirectories(folder).Take(500).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// How full the context is after a turn: the last request's tokens (its input, cached and new, plus its output)
    /// of the model's window, from Claude's last assistant message and its result; null when it didn't say.
    /// </summary>
    public static (long Used, long Size)? Usage(JsonObject? lastUsage, string? lastModel, JsonObject? result)
    {
        static long Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;
        if (lastUsage is null || result?["modelUsage"] is not JsonObject models)
        {
            return null;
        }

        var used = Number(lastUsage["input_tokens"]) + Number(lastUsage["cache_creation_input_tokens"]) + Number(lastUsage["cache_read_input_tokens"]) + Number(lastUsage["output_tokens"]);
        var window = (lastModel is not null && models[lastModel] is JsonObject model ? Number(model["contextWindow"]) : 0) is > 0 and var size
            ? size
            : models.Select(m => Number(m.Value?["contextWindow"])).DefaultIfEmpty(0).Max();
        return used > 0 && window > 0 ? (used, window) : null;
    }
}
