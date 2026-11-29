using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Codex.Acp;

/// <summary>
/// Turns what Codex's app server reports during one turn (<c>item/*</c>, <c>turn/plan/updated</c>, <c>error</c>)
/// into Agent Client Protocol updates (<c>session/update</c>'s <c>update</c>): streamed text and reasoning, tool
/// calls for commands, file changes (as diffs), MCP tools and web searches, and the plan.
/// </summary>
public sealed partial class TurnTranslator(Action<JsonObject> update, string workingDirectory)
{
    /// <summary>Longest tool output kept in a tool call's content.</summary>
    public const int MaxToolOutput = 4000;

    private readonly Dictionary<string, JsonObject> _items = new(StringComparer.Ordinal);
    private readonly HashSet<string> _streamed = new(StringComparer.Ordinal);
    private bool _textSinceTool;
    private string? _lastMessage;

    /// <summary>The last error Codex reported that it won't retry.</summary>
    public string? Error { get; private set; }

    /// <summary>The item Codex started with this id (for approvals, which name an item).</summary>
    public JsonObject? Item(string id)
    {
        lock (_items)
        {
            return _items.GetValueOrDefault(id);
        }
    }

    public void Handle(string method, JsonObject parameters)
    {
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        switch (method)
        {
            case "item/agentMessage/delta" when Text(parameters["delta"]) is { Length: > 0 } delta && Text(parameters["itemId"]) is { } id:
                BeginMessage(id);
                _streamed.Add(id);
                _textSinceTool = true;
                update(Chunk("agent_message_chunk", delta));
                break;
            case "item/reasoning/summaryTextDelta" or "item/reasoning/textDelta" when Text(parameters["delta"]) is { Length: > 0 } delta && Text(parameters["itemId"]) is { } id:
                _streamed.Add(id);
                update(Chunk("agent_thought_chunk", delta));
                break;
            case "item/reasoning/summaryPartAdded" when Text(parameters["itemId"]) is { } id && _streamed.Contains(id):
                update(Chunk("agent_thought_chunk", "\n\n"));
                break;
            case "item/started" when parameters["item"] is JsonObject item:
                Started(item);
                break;
            case "item/completed" when parameters["item"] is JsonObject item:
                Completed(item);
                break;
            case "turn/plan/updated":
                update(Plan(parameters["plan"] as JsonArray));
                break;
            case "error" when parameters["willRetry"]?.GetValue<bool>() != true:
                Error = Text(parameters["error"]?["message"]) ?? Error;
                break;
        }
    }

    /// <summary>Two messages in a row are separate paragraphs, not one run-on line.</summary>
    private void BeginMessage(string id)
    {
        if (_lastMessage != id && _lastMessage is not null && _textSinceTool)
        {
            update(Chunk("agent_message_chunk", "\n\n"));
        }

        _lastMessage = id;
    }

    private void Started(JsonObject item)
    {
        if (item["id"]?.GetValue<string>() is not { } id)
        {
            return;
        }

        bool known;
        lock (_items)
        {
            known = _items.ContainsKey(id);
            _items[id] = (JsonObject)item.DeepClone();
        }

        if (ToolCall(item, workingDirectory) is { } call)
        {
            _textSinceTool = false;
            if (known)
            {
                call["sessionUpdate"] = "tool_call_update"; // shown already (for its approval): now with all Codex says about it
            }

            update(call);
        }
    }

    private void Completed(JsonObject item)
    {
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        if (Text(item["id"]) is not { } id)
        {
            return;
        }

        bool started;
        lock (_items)
        {
            started = _items.ContainsKey(id);
            _items[id] = (JsonObject)item.DeepClone();
        }

        switch (Text(item["type"]))
        {
            case "agentMessage" when !_streamed.Contains(id) && Text(item["text"]) is { Length: > 0 } text:
                BeginMessage(id);
                _textSinceTool = true;
                update(Chunk("agent_message_chunk", text));
                return;
            case "reasoning" when !_streamed.Contains(id):
                var summary = string.Join("\n\n", (item["summary"] as JsonArray ?? []).Select(Text).Where(s => !string.IsNullOrWhiteSpace(s)));
                if (summary.Length > 0)
                {
                    update(Chunk("agent_thought_chunk", summary));
                }

                return;
        }

        if (!started && ToolCall(item, workingDirectory) is { } call)
        {
            update(call); // finished before it was reported as started
        }

        if (Result(item) is { } result)
        {
            update(result);
        }
    }

    // ACP shapes ----------------------------------------------------------------------------------------

    /// <summary>The tool call an item shows as (null for messages, reasoning and the like).</summary>
    public static JsonObject? ToolCall(JsonObject item, string workingDirectory)
    {
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var id = Text(item["id"]);
        if (id is null)
        {
            return null;
        }

        JsonObject Call(string title, string kind) => new()
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = id,
            ["title"] = title,
            ["kind"] = kind,
            ["status"] = "in_progress",
        };

        switch (Text(item["type"]))
        {
            case "commandExecution":
            {
                var command = Text(item["command"]) ?? string.Empty;
                var (title, kind) = CommandTitle(command, item["commandActions"] as JsonArray, workingDirectory);
                var call = Call(title, kind);
                call["rawInput"] = new JsonObject { ["command"] = Unwrap(command), ["cwd"] = Text(item["cwd"]) };
                return call;
            }

            case "fileChange":
            {
                var changes = (item["changes"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                var paths = changes.Select(c => FullPath(Text(c["path"]) ?? string.Empty, workingDirectory)).ToList();
                var call = Call(paths.Count == 1 ? $"Edit {Relative(paths[0], workingDirectory)}" : $"Edit {paths.Count} files", "edit");
                call["locations"] = new JsonArray([.. paths.Select(p => (JsonNode)new JsonObject { ["path"] = p })]);
                call["content"] = new JsonArray([.. changes.Select(c => (JsonNode)Diff(c, workingDirectory))]);
                return call;
            }

            case "mcpToolCall":
            {
                var call = Call($"{Text(item["server"])}: {Text(item["tool"])}", "other");
                call["rawInput"] = item["arguments"]?.DeepClone();
                return call;
            }

            case "dynamicToolCall":
            {
                var call = Call(Text(item["tool"]) ?? "Tool", "other");
                call["rawInput"] = item["arguments"]?.DeepClone();
                return call;
            }

            case "webSearch":
            {
                var action = item["action"];
                var title = Text(action?["type"]) switch
                {
                    "openPage" when Text(action?["url"]) is { } url => $"Open {url}",
                    "findInPage" when Text(action?["pattern"]) is { } pattern => $"Find \"{pattern}\" in the page",
                    _ when Text(item["query"]) is { Length: > 0 } query => $"Search the web for \"{query}\"",
                    _ => "Search the web",
                };
                return Call(title, "fetch");
            }

            case "imageView" when Text(item["path"]) is { } path:
                return Call($"View {Relative(path, workingDirectory)}", "read");
            case "contextCompaction":
                return Call("Compact the conversation", "think");
            case "enteredReviewMode":
                return Call("Review", "think");
            case "collabAgentToolCall" or "subAgentActivity":
                return Call("Run a sub-agent", "think");
            default:
                return null;
        }
    }

    /// <summary>How a finished item updates its tool call: its status, and for a command or a tool, its output.</summary>
    public static JsonObject? Result(JsonObject item)
    {
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        if (Text(item["id"]) is not { } id)
        {
            return null;
        }

        var status = Text(item["status"]);
        var result = new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = id,
            ["status"] = status is "failed" or "declined" ? "failed" : "completed",
        };
        string? output = null;
        switch (Text(item["type"]))
        {
            case "commandExecution":
                output = Text(item["aggregatedOutput"]);
                if (item["exitCode"] is JsonValue code && code.TryGetValue<int>(out var exit) && exit != 0)
                {
                    result["status"] = "failed";
                    output = $"{output?.TrimEnd()}\n(exit code {exit})".TrimStart('\n');
                }

                if (status == "declined")
                {
                    output = "Declined.";
                }

                break;
            case "mcpToolCall":
                output = item["error"] is JsonObject error
                    ? Text(error["message"])
                    : string.Join("\n", (item["result"]?["content"] as JsonArray ?? []).OfType<JsonObject>().Select(c => Text(c["text"])).Where(t => t is not null));
                if (item["error"] is JsonObject)
                {
                    result["status"] = "failed";
                }

                break;
            case "dynamicToolCall":
                output = string.Join("\n", (item["contentItems"] as JsonArray ?? []).OfType<JsonObject>().Select(c => Text(c["text"])).Where(t => t is not null));
                if (item["success"]?.GetValue<bool>() == false)
                {
                    result["status"] = "failed";
                }

                break;
            case "fileChange" or "webSearch" or "imageView" or "contextCompaction" or "enteredReviewMode" or "collabAgentToolCall" or "subAgentActivity":
                break;
            default:
                return null;
        }

        if (!string.IsNullOrEmpty(output))
        {
            result["content"] = new JsonArray(TextContent(output.Length > MaxToolOutput ? output[..MaxToolOutput] + "\n…" : output));
        }

        return result;
    }

    /// <summary>A file change as an ACP diff: the whole file before and after when the diff applies to it.</summary>
    public static JsonObject Diff(JsonObject change, string workingDirectory)
    {
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var path = FullPath(Text(change["path"]) ?? string.Empty, workingDirectory);
        var diff = Text(change["diff"]) ?? string.Empty;
        var kind = Text(change["kind"]?["type"]);
        var current = File.Exists(path) ? SafeRead(path) : null;
        var target = Text(change["kind"]?["move_path"]) is { Length: > 0 } moved ? FullPath(moved, workingDirectory) : path;
        string? oldText;
        string newText;
        switch (kind)
        {
            case "add":
                (oldText, newText) = (null, diff.Contains("@@ ", StringComparison.Ordinal) ? UnifiedDiff.Sides(diff).Added : diff);
                break;
            case "delete":
                (oldText, newText) = (current ?? diff, string.Empty);
                break;
            default:
                if (current is not null && UnifiedDiff.Apply(current, diff) is { } applied)
                {
                    (oldText, newText) = (current, applied);
                }
                else
                {
                    var (removed, added) = UnifiedDiff.Sides(diff); // already applied, or the file changed: the changed lines alone
                    (oldText, newText) = (removed, added);
                }

                break;
        }

        var content = new JsonObject { ["type"] = "diff", ["path"] = target, ["newText"] = newText };
        content["oldText"] = oldText;
        return content;
    }

    /// <summary>A readable title and ACP kind for a command, from what Codex says it does.</summary>
    public static (string Title, string Kind) CommandTitle(string command, JsonArray? actions, string workingDirectory)
    {
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        var known = (actions ?? []).OfType<JsonObject>().ToList();
        if (known.Count == 1)
        {
            var action = known[0];
            switch (Text(action["type"]))
            {
                case "read" when Text(action["path"]) is { } path:
                    return ($"Read {Relative(FullPath(path, workingDirectory), workingDirectory)}", "read");
                case "listFiles":
                    return (Text(action["path"]) is { Length: > 0 } folder ? $"List {Relative(FullPath(folder, workingDirectory), workingDirectory)}" : "List files", "search");
                case "search" when Text(action["query"]) is { Length: > 0 } query:
                    return ($"Search for \"{query}\"", "search");
            }
        }
        else if (known.Count > 1 && known.All(a => Text(a["type"]) == "read"))
        {
            return ($"Read {string.Join(", ", known.Select(a => Path.GetFileName(Text(a["path"]) ?? Text(a["name"]) ?? string.Empty)))}", "read");
        }

        var shown = Unwrap(command);
        return ($"Run `{(shown.Length > 160 ? shown[..160] + "…" : shown)}`", "execute");
    }

    [GeneratedRegex("""^(?:"[^"]*(?:powershell|pwsh)(?:\.exe)?"|\S*(?:powershell|pwsh)(?:\.exe)?)\s+(?:-\w+\s+)*?-Command\s+(.+)$""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PowerShellWrapper();

    [GeneratedRegex("""^\S*(?:bash|zsh|sh)\s+-l?c\s+(.+)$""", RegexOptions.Singleline)]
    private static partial Regex ShellWrapper();

    /// <summary>The command without the shell Codex runs it in (<c>bash -lc '…'</c>, <c>powershell.exe -Command "…"</c>).</summary>
    public static string Unwrap(string command)
    {
        var trimmed = command.Trim();
        var match = PowerShellWrapper().Match(trimmed);
        if (!match.Success)
        {
            match = ShellWrapper().Match(trimmed);
        }

        if (match.Success
            && match.Groups[1].Value.Trim() is { Length: >= 2 } inner
            && (inner[0] == '\'' && inner[^1] == '\'' || inner[0] == '"' && inner[^1] == '"'))
        {
            return inner[1..^1];
        }

        return trimmed;
    }

    /// <summary>Codex's plan as an ACP plan.</summary>
    public static JsonObject Plan(JsonArray? steps) => new()
    {
        ["sessionUpdate"] = "plan",
        ["entries"] = new JsonArray([.. (steps ?? []).OfType<JsonObject>().Select(step => (JsonNode)new JsonObject
        {
            ["content"] = step["step"]?.GetValue<string>() ?? string.Empty,
            ["priority"] = "medium",
            ["status"] = step["status"]?.GetValue<string>() switch
            {
                "completed" => "completed",
                "inProgress" => "in_progress",
                _ => "pending",
            },
        })]),
    };

    public static JsonObject Chunk(string kind, string text) => new()
    {
        ["sessionUpdate"] = kind,
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
    };

    public static JsonObject TextContent(string text) => new()
    {
        ["type"] = "content",
        ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
    };

    private static string FullPath(string path, string root)
    {
        try
        {
            return Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(root, path));
        }
        catch (ArgumentException)
        {
            return path;
        }
    }

    private static string? SafeRead(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string Relative(string path, string root)
    {
        try
        {
            var relative = Path.GetRelativePath(root, path);
            return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative.Replace('\\', '/');
        }
        catch (ArgumentException)
        {
            return path;
        }
    }
}
