using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeCode.Acp;

/// <summary>
/// Turns Claude Code's headless output (<c>--output-format stream-json</c>, one JSON event per line) into
/// Agent Client Protocol updates (<c>session/update</c>'s <c>update</c>): streamed text and thinking, tool calls
/// with their results, and the to-do list as a plan. It keeps the session id (for <c>--resume</c>) and the result.
/// </summary>
public sealed class StreamTranslator(Action<JsonObject> update, string workingDirectory)
{
    /// <summary>Longest tool output kept in a tool call's content.</summary>
    public const int MaxToolOutput = 4000;

    private readonly Dictionary<string, (string Name, JsonNode? Input)> _tools = new(StringComparer.Ordinal);
    private bool _streamed;

    /// <summary>Claude Code's session id, from the first event that names it.</summary>
    public string? SessionId { get; private set; }

    /// <summary>The final <c>result</c> event, once it arrived.</summary>
    public JsonObject? Result { get; private set; }

    /// <summary>Claude's <c>init</c> event (its commands, model and mode), once it arrived.</summary>
    public JsonObject? Init { get; private set; }

    /// <summary>The last assistant message's usage and model (how full the context is).</summary>
    public JsonObject? LastUsage { get; private set; }

    public string? LastModel { get; private set; }

    /// <summary>The tool calls seen so far (id: name and input), for matching permission requests.</summary>
    public IReadOnlyDictionary<string, (string Name, JsonNode? Input)> Tools => _tools;

    /// <summary>Handles one line of output; lines that aren't JSON events are ignored.</summary>
    public void Handle(string line)
    {
        JsonObject? message;
        try
        {
            message = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }

        if (message is null)
        {
            return;
        }

        if (message["session_id"]?.GetValue<string>() is { Length: > 0 } session)
        {
            SessionId ??= session;
        }

        switch (message["type"]?.GetValue<string>())
        {
            case "stream_event":
                OnStreamEvent(message["event"] as JsonObject);
                break;
            case "system" when message["subtype"]?.GetValue<string>() == "init":
                Init = message;
                break;
            case "assistant":
                if (message["parent_tool_use_id"] is null) // the main conversation's, not a subagent's
                {
                    LastUsage = message["message"]?["usage"] as JsonObject ?? LastUsage;
                    LastModel = message["message"]?["model"]?.GetValue<string>() ?? LastModel;
                }

                OnAssistant(message["message"]?["content"] as JsonArray);
                break;
            case "user":
                OnToolResults(message["message"]?["content"] as JsonArray);
                break;
            case "result":
                Result = message;
                break;
        }
    }

    /// <summary>Partial output (<c>--include-partial-messages</c>): text and thinking as they're written.</summary>
    private void OnStreamEvent(JsonObject? streamEvent)
    {
        if (streamEvent?["type"]?.GetValue<string>() != "content_block_delta" || streamEvent["delta"] is not JsonObject delta)
        {
            return;
        }

        switch (delta["type"]?.GetValue<string>())
        {
            case "text_delta" when delta["text"]?.GetValue<string>() is { Length: > 0 } text:
                _streamed = true;
                update(Chunk("agent_message_chunk", text));
                break;
            case "thinking_delta" when delta["thinking"]?.GetValue<string>() is { Length: > 0 } thinking:
                _streamed = true;
                update(Chunk("agent_thought_chunk", thinking));
                break;
        }
    }

    /// <summary>A complete assistant message: its tool uses (and its text, when nothing was streamed).</summary>
    private void OnAssistant(JsonArray? content)
    {
        foreach (var block in (content ?? []).OfType<JsonObject>())
        {
            switch (block["type"]?.GetValue<string>())
            {
                case "text" when !_streamed && block["text"]?.GetValue<string>() is { Length: > 0 } text:
                    update(Chunk("agent_message_chunk", text));
                    break;
                case "thinking" when !_streamed && block["thinking"]?.GetValue<string>() is { Length: > 0 } thinking:
                    update(Chunk("agent_thought_chunk", thinking));
                    break;
                case "tool_use" when block["id"]?.GetValue<string>() is { } id && block["name"]?.GetValue<string>() is { } name:
                    var input = block["input"]?.DeepClone();
                    _tools[id] = (name, input);
                    if (name == "TodoWrite")
                    {
                        update(Plan(input));
                    }

                    update(ToolCall(id, name, input, workingDirectory));
                    break;
            }
        }
    }

    /// <summary>Tool results come back in a "user" message.</summary>
    private void OnToolResults(JsonArray? content)
    {
        foreach (var block in (content ?? []).OfType<JsonObject>().Where(b => b["type"]?.GetValue<string>() == "tool_result"))
        {
            if (block["tool_use_id"]?.GetValue<string>() is not { } id)
            {
                continue;
            }

            var output = ResultText(block["content"]);
            var result = new JsonObject
            {
                ["sessionUpdate"] = "tool_call_update",
                ["toolCallId"] = id,
                ["status"] = block["is_error"]?.GetValue<bool>() == true ? "failed" : "completed",
            };
            if (output.Length > 0)
            {
                result["content"] = new JsonArray(TextContent(output.Length > MaxToolOutput ? output[..MaxToolOutput] + "\n…" : output));
            }

            update(result);
        }
    }

    // ACP shapes ----------------------------------------------------------------------------------------

    /// <summary>A tool call as ACP shows it: a readable title, its kind, the files it touches, and for edits the change.</summary>
    public static JsonObject ToolCall(string id, string name, JsonNode? input, string workingDirectory)
    {
        var path = input?["file_path"]?.GetValue<string>() ?? input?["notebook_path"]?.GetValue<string>();
        var call = new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = id,
            ["title"] = Title(name, input, workingDirectory),
            ["kind"] = Kind(name),
            ["status"] = "pending",
            ["rawInput"] = input?.DeepClone(),
        };
        if (path is not null)
        {
            call["locations"] = new JsonArray(new JsonObject { ["path"] = path });
        }

        if (Change(name, input) is { } change)
        {
            var diff = new JsonObject { ["type"] = "diff", ["path"] = change.Path, ["newText"] = change.NewText };
            diff["oldText"] = change.OldText;
            call["content"] = new JsonArray(diff);
        }

        return call;
    }

    public static string Kind(string name) => name switch
    {
        "Read" or "NotebookRead" => "read",
        "Edit" or "MultiEdit" or "Write" or "NotebookEdit" => "edit",
        "Bash" or "BashOutput" or "KillShell" or "KillBash" => "execute",
        "Grep" or "Glob" or "LS" => "search",
        "WebFetch" or "WebSearch" => "fetch",
        "TodoWrite" => "think",
        "ExitPlanMode" => "switch_mode",
        _ => "other",
    };

    public static string Title(string name, JsonNode? input, string workingDirectory)
    {
        string? Field(string key) => input?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
        string Shown(string path) => Relative(path, workingDirectory);
        return name switch
        {
            "Read" when Field("file_path") is { } path => $"Read {Shown(path)}",
            "Edit" or "MultiEdit" when Field("file_path") is { } path => $"Edit {Shown(path)}",
            "Write" when Field("file_path") is { } path => $"Write {Shown(path)}",
            "NotebookEdit" when Field("notebook_path") is { } path => $"Edit {Shown(path)}",
            "Bash" when Field("command") is { } command => Field("description") is { Length: > 0 } description ? $"{description}: `{command}`" : $"Run `{command}`",
            "Grep" when Field("pattern") is { } pattern => $"Search for \"{pattern}\"",
            "Glob" when Field("pattern") is { } pattern => $"Find {pattern}",
            "LS" when Field("path") is { } path => $"List {Shown(path)}",
            "WebFetch" when Field("url") is { } url => $"Fetch {url}",
            "WebSearch" when Field("query") is { } query => $"Search the web for \"{query}\"",
            "TodoWrite" => "Update the to-do list",
            "Task" when Field("description") is { } task => $"Task: {task}",
            _ => name,
        };
    }

    /// <summary>
    /// The whole-file change an edit makes (old text, null for a new file; new text), worked out from the file
    /// on disk; for an edit whose text isn't found (the file changed), just the replaced part.
    /// </summary>
    public static (string Path, string? OldText, string NewText)? Change(string name, JsonNode? input)
    {
        if (input?["file_path"]?.GetValue<string>() is not { Length: > 0 } path)
        {
            return null;
        }

        var current = File.Exists(path) ? SafeRead(path) : null;
        switch (name)
        {
            case "Write":
                return input["content"]?.GetValue<string>() is { } content ? (path, current, content) : null;
            case "Edit":
                return Apply(path, current, [(input["old_string"]?.GetValue<string>(), input["new_string"]?.GetValue<string>(), input["replace_all"]?.GetValue<bool>() == true)]);
            case "MultiEdit" when input["edits"] is JsonArray edits:
                return Apply(path, current, [.. edits.OfType<JsonObject>().Select(e => (e["old_string"]?.GetValue<string>(), e["new_string"]?.GetValue<string>(), e["replace_all"]?.GetValue<bool>() == true))]);
            default:
                return null;
        }
    }

    private static (string Path, string? OldText, string NewText)? Apply(string path, string? current, IReadOnlyList<(string? Old, string? New, bool All)> edits)
    {
        if (edits.Any(e => e.Old is null || e.New is null))
        {
            return null;
        }

        if (current is not null)
        {
            var text = current;
            var applied = true;
            foreach (var (old, @new, all) in edits)
            {
                var at = old!.Length == 0 ? -1 : text.IndexOf(old, StringComparison.Ordinal);
                if (at < 0)
                {
                    applied = false;
                    break;
                }

                text = all ? text.Replace(old, @new, StringComparison.Ordinal) : text[..at] + @new + text[(at + old.Length)..];
            }

            if (applied)
            {
                return (path, current, text);
            }
        }

        // The text isn't in the file (or there's no file yet): show the replaced parts alone.
        return (path, string.Join("\n", edits.Select(e => e.Old)), string.Join("\n", edits.Select(e => e.New)));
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

    /// <summary>TodoWrite's list as an ACP plan.</summary>
    public static JsonObject Plan(JsonNode? input) => new()
    {
        ["sessionUpdate"] = "plan",
        ["entries"] = new JsonArray([.. (input?["todos"] as JsonArray ?? []).OfType<JsonObject>().Select(todo => (JsonNode)new JsonObject
        {
            ["content"] = todo["content"]?.GetValue<string>() ?? string.Empty,
            ["priority"] = "medium",
            ["status"] = todo["status"]?.GetValue<string>() switch
            {
                "completed" => "completed",
                "in_progress" => "in_progress",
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

    /// <summary>A tool result's content: a string, or blocks of which the text ones count.</summary>
    private static string ResultText(JsonNode? content) => content switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        JsonArray blocks => string.Join("\n", blocks.OfType<JsonObject>().Where(b => b["type"]?.GetValue<string>() == "text").Select(b => b["text"]?.GetValue<string>())),
        _ => string.Empty,
    };

    private static string Relative(string path, string root)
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
