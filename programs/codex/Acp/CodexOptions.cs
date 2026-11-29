using System.Text.Json.Nodes;

namespace Codex.Acp;

/// <summary>
/// What a Codex session offers a client beyond messages: how freely Codex may act (ACP's session <c>modes</c>, each
/// an approval policy and a sandbox), its models (<c>models</c>, from Codex's own list), and its commands.
/// </summary>
public static class CodexOptions
{
    public const string Default = "default";
    public const string AgentMode = "agent";

    /// <summary>The modes, as Codex's approval presets: an approval policy and a sandbox.</summary>
    public static readonly IReadOnlyList<Mode> Modes =
    [
        new("read-only", "Read only", "Codex reads files and answers. It asks before it changes anything or runs a command that does.", "on-request", "read-only"),
        new("untrusted", "Ask first", "Codex asks before it runs any command that isn't a known safe read.", "untrusted", "workspace-write"),
        new(AgentMode, "Agent", "Codex reads, edits and runs commands in this folder. It asks before going outside it or using the network.", "on-request", "workspace-write"),
        new("full-access", "Full access", "Codex edits files and runs commands anywhere, with network access, without asking. Use with care.", "never", "danger-full-access"),
    ];

    public static Mode FindMode(string id) => Modes.FirstOrDefault(m => m.Id == id) ?? Modes.First(m => m.Id == AgentMode);

    /// <summary>The commands Codex runs from the chat, besides the user's skills.</summary>
    public static readonly IReadOnlyList<(string Name, string Description)> BuiltInCommands =
    [
        ("compact", "Summarize the conversation so far, to free up context"),
        ("review", "Review your uncommitted changes (add what to focus on after it)"),
        ("init", "Create an AGENTS.md that describes this project for Codex"),
    ];

    /// <summary>What <c>/init</c> asks Codex to do.</summary>
    public const string InitPrompt =
        "Generate a file named AGENTS.md that serves as a contributor guide for this repository. Look at the project's " +
        "structure, build, test and lint commands, coding style and conventions, and write concise, specific " +
        "instructions a coding agent needs to work here. Keep it under 400 words, with short sections and headings. " +
        "If an AGENTS.md already exists, improve it instead.";

    public static JsonObject ModesJson(string current) => new()
    {
        ["currentModeId"] = current,
        ["availableModes"] = new JsonArray([.. Modes.Select(m => (JsonNode)new JsonObject { ["id"] = m.Id, ["name"] = m.Name, ["description"] = m.Description })]),
    };

    /// <summary>Codex's default model first (whatever the user's config says), then the models Codex lists.</summary>
    public static JsonObject ModelsJson(string current, IReadOnlyList<(string Id, string Name, string Description)> models) => new()
    {
        ["currentModelId"] = current,
        ["availableModels"] = new JsonArray(
        [
            new JsonObject { ["modelId"] = Default, ["name"] = "Default", ["description"] = "Codex's default model (from your Codex config)." },
            .. models.Select(m => (JsonNode)new JsonObject { ["modelId"] = m.Id, ["name"] = m.Name, ["description"] = m.Description }),
        ]),
    };

    /// <summary>The visible models from <c>model/list</c>'s answer.</summary>
    public static List<(string Id, string Name, string Description)> ParseModels(JsonNode? list) =>
    [
        .. (list?["data"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(m => m["hidden"]?.GetValue<bool>() != true && m["id"]?.GetValue<string>() is { Length: > 0 })
            .Select(m => (m["id"]!.GetValue<string>(), m["displayName"]?.GetValue<string>() ?? m["id"]!.GetValue<string>(), m["description"]?.GetValue<string>() ?? string.Empty)),
    ];

    /// <summary>The enabled skills from <c>skills/list</c>'s answer: name, description and path.</summary>
    public static List<(string Name, string Description, string Path)> ParseSkills(JsonNode? list)
    {
        var skills = new List<(string, string, string)>();
        foreach (var entry in (list?["data"] as JsonArray ?? []).OfType<JsonObject>())
        {
            foreach (var skill in (entry["skills"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (skill["enabled"]?.GetValue<bool>() == false || skill["name"]?.GetValue<string>() is not { Length: > 0 } name || skill["path"]?.GetValue<string>() is not { Length: > 0 } path)
                {
                    continue;
                }

                var description = skill["shortDescription"]?.GetValue<string>() ?? skill["interface"]?["shortDescription"]?.GetValue<string>() ?? skill["description"]?.GetValue<string>() ?? string.Empty;
                if (!skills.Any(s => s.Item1 == name))
                {
                    skills.Add((name, description, path));
                }
            }
        }

        return skills;
    }

    /// <summary>The commands to offer: Codex's own, then the skills.</summary>
    public static JsonArray Commands(IEnumerable<(string Name, string Description, string Path)> skills) =>
    [
        .. BuiltInCommands.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["description"] = c.Description }),
        .. skills.Where(s => BuiltInCommands.All(c => c.Name != s.Name)).Select(s => (JsonNode)new JsonObject { ["name"] = s.Name, ["description"] = s.Description }),
    ];

    /// <summary>The sandbox as a turn takes it (<c>turn/start</c>'s <c>sandboxPolicy</c>).</summary>
    public static JsonObject SandboxPolicy(string sandbox) => sandbox switch
    {
        "read-only" => new JsonObject { ["type"] = "readOnly", ["networkAccess"] = false },
        "danger-full-access" => new JsonObject { ["type"] = "dangerFullAccess" },
        _ => new JsonObject { ["type"] = "workspaceWrite", ["writableRoots"] = new JsonArray(), ["networkAccess"] = false, ["excludeTmpdirEnvVar"] = false, ["excludeSlashTmp"] = false },
    };

    /// <param name="Approval">Codex's approval policy (<c>untrusted</c>, <c>on-request</c>, <c>never</c>).</param>
    /// <param name="Sandbox">Codex's sandbox mode (<c>read-only</c>, <c>workspace-write</c>, <c>danger-full-access</c>).</param>
    public sealed record Mode(string Id, string Name, string Description, string Approval, string Sandbox);
}
