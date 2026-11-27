using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeCode;

/// <summary>
/// The MCP tools Claude Code calls on its editor (the same names and results as VS Code's extension), each
/// answered through Coder's Editor API. Results are MCP content: <c>{content: [{type: "text", text}]}</c>,
/// the text usually a JSON document.
/// </summary>
public sealed class Tools(JsonRpcPeer coder, SelectionTracker selection)
{
    public JsonArray List() =>
    new(
        Tool("openFile", "Open a file in the editor and optionally select a range of text",
            Properties(
                ("filePath", "string", "Path to the file to open"),
                ("preview", "boolean", "Whether to open the file in preview mode"),
                ("startLine", "integer", "Optional: Line number to start selection"),
                ("endLine", "integer", "Optional: Line number to end selection"),
                ("startText", "string", "Text pattern to find the start of the selection range. Selects from the beginning of this match."),
                ("endText", "string", "Text pattern to find the end of the selection range. Selects up to the end of this match. If not provided, only the startText match will be selected."),
                ("selectToEndOfLine", "boolean", "If true, selection will extend to the end of the line containing the endText match."),
                ("makeFrontmost", "boolean", "Whether to make the file the active editor tab. If false, the file will be opened in the background without changing focus.")),
            "filePath"),
        Tool("openDiff", "Open a diff view comparing old file content with new file content",
            Properties(
                ("old_file_path", "string", "Path to the old file to compare"),
                ("new_file_path", "string", "Path to the new file to compare"),
                ("new_file_contents", "string", "Contents for the new file version"),
                ("tab_name", "string", "Name for the diff tab/view")),
            "old_file_path", "new_file_path", "new_file_contents", "tab_name"),
        Tool("getCurrentSelection", "Get the current text selection in the active editor", Properties()),
        Tool("getLatestSelection", "Get the most recent text selection (even if not in the active editor)", Properties()),
        Tool("getOpenEditors", "Get information about currently open editors", Properties()),
        Tool("getWorkspaceFolders", "Get all workspace folders currently open in the IDE", Properties()),
        Tool("getDiagnostics", "Get language diagnostics from the editor",
            Properties(("uri", "string", "Optional file URI to get diagnostics for. If not provided, gets diagnostics for all files."))),
        Tool("checkDocumentDirty", "Check if a document has unsaved changes (is dirty)", Properties(("filePath", "string", "Path to the file to check")), "filePath"),
        Tool("saveDocument", "Save a document with unsaved changes", Properties(("filePath", "string", "Path to the file to save")), "filePath"),
        Tool("closeAllDiffTabs", "Close all diff tabs in the editor", Properties()));

    /// <summary>Runs a tool. Unknown tools and bad arguments are JSON-RPC errors, as Claude Code expects.</summary>
    public async Task<JsonNode?> CallAsync(JsonNode? parameters, CancellationToken cancellationToken)
    {
        var name = parameters?["name"]?.GetValue<string>() ?? throw new RpcException(RpcException.InvalidParams, "Missing tool name");
        var a = parameters["arguments"] as JsonObject ?? [];
        return name switch
        {
            "openFile" => await OpenFileAsync(a, cancellationToken),
            "openDiff" => await OpenDiffAsync(a, cancellationToken),
            "getCurrentSelection" => Text(await CurrentSelectionAsync(cancellationToken) ?? Failure("No active editor found")),
            "getLatestSelection" => Text(selection.Latest is { } latest ? Selection(latest) : await CurrentSelectionAsync(cancellationToken) ?? Failure("No selection available")),
            "getOpenEditors" => Text(await OpenEditorsAsync(cancellationToken)),
            "getWorkspaceFolders" => Text(await WorkspaceFoldersAsync(cancellationToken)),
            "getDiagnostics" => Text(await DiagnosticsAsync(String(a, "uri"), cancellationToken)),
            "checkDocumentDirty" => Text(await DirtyAsync(Required(a, "filePath"), cancellationToken)),
            "saveDocument" => Text(await SaveAsync(Required(a, "filePath"), cancellationToken)),
            "close_tab" => await CloseTabAsync(Required(a, "tab_name"), cancellationToken),
            "closeAllDiffTabs" => Text($"CLOSED_{(await coder.RequestAsync("diff/closeAll", null, cancellationToken))?["closed"]?.GetValue<int>() ?? 0}_DIFF_TABS"),
            _ => throw new RpcException(RpcException.MethodNotFound, $"Tool not found: {name}"),
        };
    }

    // Tools -------------------------------------------------------------------------------------

    private async Task<JsonNode> OpenFileAsync(JsonObject a, CancellationToken cancellationToken)
    {
        var path = FullPath(Required(a, "filePath"));
        var frontmost = Bool(a, "makeFrontmost") ?? true;
        var request = new JsonObject { ["path"] = path, ["focus"] = frontmost };
        if (await RangeAsync(path, a, cancellationToken) is { } range)
        {
            request["range"] = range;
        }

        var opened = await coder.RequestAsync("editor/open", request, cancellationToken);
        return frontmost
            ? Text($"Opened file: {path}")
            : Text(new JsonObject
            {
                ["success"] = true,
                ["filePath"] = path,
                ["languageId"] = opened?["languageId"]?.DeepClone(),
                ["lineCount"] = opened?["lineCount"]?.DeepClone(),
            });
    }

    /// <summary>The selection openFile asks for: by lines (1-based), or from startText to endText (to the end of its line, if asked).</summary>
    private async Task<JsonObject?> RangeAsync(string path, JsonObject a, CancellationToken cancellationToken)
    {
        var startLine = Int(a, "startLine");
        if (startLine is null && String(a, "startText") is not { Length: > 0 })
        {
            return null;
        }

        var text = (await coder.RequestAsync("editor/text", new JsonObject { ["path"] = path }, cancellationToken))?["text"]?.GetValue<string>()
                   ?? (File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken) : string.Empty);
        if (startLine is { } first)
        {
            var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var from = Math.Clamp(first - 1, 0, lines.Length - 1);
            var to = Math.Clamp((Int(a, "endLine") ?? first) - 1, from, lines.Length - 1);
            return Range(from, 0, to, lines[to].Length);
        }

        var startText = String(a, "startText")!;
        var start = text.IndexOf(startText, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var end = start + startText.Length;
        if (String(a, "endText") is { Length: > 0 } endText && text.IndexOf(endText, end, StringComparison.Ordinal) is var found and >= 0)
        {
            end = found + endText.Length;
        }

        if (Bool(a, "selectToEndOfLine") == true)
        {
            var lineEnd = text.IndexOf('\n', end);
            end = lineEnd < 0 ? text.Length : lineEnd > 0 && text[lineEnd - 1] == '\r' ? lineEnd - 1 : lineEnd;
        }

        var (startLine2, startColumn) = Position(text, start);
        var (endLine2, endColumn) = Position(text, end);
        return Range(startLine2, startColumn, endLine2, endColumn);
    }

    /// <summary>
    /// Shows Claude's proposed file in Coder's diff view and waits for Accept or Reject. Accepted: Claude
    /// Code writes the file itself (as with VS Code), so Coder only reports the decision.
    /// </summary>
    private async Task<JsonNode> OpenDiffAsync(JsonObject a, CancellationToken cancellationToken)
    {
        var oldPath = FullPath(Required(a, "old_file_path"));
        var newPath = FullPath(Required(a, "new_file_path"));
        var contents = Required(a, "new_file_contents");
        var tabName = Required(a, "tab_name");
        var request = new JsonObject { ["path"] = newPath, ["proposed"] = contents, ["title"] = tabName, ["apply"] = false };
        if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase) && File.Exists(oldPath))
        {
            request["original"] = await File.ReadAllTextAsync(oldPath, cancellationToken);
        }

        var result = await coder.RequestAsync("diff/review", request, cancellationToken);
        return result?["accepted"]?.GetValue<bool>() == true
            ? Content("FILE_SAVED", contents)
            : Content("DIFF_REJECTED", tabName);
    }

    private async Task<JsonNode> CloseTabAsync(string tabName, CancellationToken cancellationToken)
    {
        await coder.RequestAsync("diff/close", new JsonObject { ["title"] = tabName }, cancellationToken);
        return Text("TAB_CLOSED");
    }

    private async Task<JsonObject?> CurrentSelectionAsync(CancellationToken cancellationToken) =>
        await coder.RequestAsync("editor/selection", null, cancellationToken) is JsonObject current && current["path"] is not null
            ? Selection(current)
            : null;

    private async Task<JsonObject> OpenEditorsAsync(CancellationToken cancellationToken)
    {
        var editors = (await coder.RequestAsync("editor/list", null, cancellationToken))?["editors"] as JsonArray ?? [];
        var tabs = new JsonArray();
        foreach (var editor in editors.OfType<JsonObject>())
        {
            var path = editor["path"]?.GetValue<string>();
            tabs.Add((JsonNode)new JsonObject
            {
                ["uri"] = path is null ? $"untitled:{editor["title"]?.GetValue<string>()}" : FileUrl(path),
                ["isActive"] = editor["isActive"]?.DeepClone(),
                ["isPinned"] = false,
                ["isPreview"] = false,
                ["isDirty"] = editor["isDirty"]?.DeepClone(),
                ["label"] = editor["title"]?.DeepClone(),
                ["groupIndex"] = 0,
                ["viewColumn"] = 1,
                ["isGroupActive"] = true,
                ["fileName"] = path,
                ["languageId"] = editor["languageId"]?.DeepClone(),
                ["isUntitled"] = path is null,
            });
        }

        return new JsonObject { ["tabs"] = tabs };
    }

    private async Task<JsonObject> WorkspaceFoldersAsync(CancellationToken cancellationToken)
    {
        var folders = ((await coder.RequestAsync("workspace/folders", null, cancellationToken))?["folders"] as JsonArray ?? [])
            .Select(f => f!.GetValue<string>()).ToList();
        return new JsonObject
        {
            ["success"] = true,
            ["folders"] = new JsonArray(folders.Select(f => (JsonNode)new JsonObject
            {
                ["name"] = System.IO.Path.GetFileName(f.TrimEnd('\\', '/')),
                ["uri"] = FileUrl(f),
                ["path"] = f,
            }).ToArray()),
            ["rootPath"] = folders.FirstOrDefault(),
        };
    }

    private async Task<JsonArray> DiagnosticsAsync(string? uri, CancellationToken cancellationToken)
    {
        var request = uri is { Length: > 0 } ? new JsonObject { ["path"] = PathFromUri(uri) } : null;
        var files = (await coder.RequestAsync("diagnostics/get", request, cancellationToken))?["files"] as JsonArray ?? [];
        return new JsonArray(files.OfType<JsonObject>().Select(file => (JsonNode)new JsonObject
        {
            ["uri"] = FileUrl(file["path"]!.GetValue<string>()),
            ["diagnostics"] = new JsonArray((file["diagnostics"] as JsonArray ?? []).OfType<JsonObject>().Select(d => (JsonNode)new JsonObject
            {
                ["message"] = d["message"]?.DeepClone(),
                ["severity"] = d["severity"]?.GetValue<string>() switch
                {
                    "error" => "Error",
                    "warning" => "Warning",
                    "hint" => "Hint",
                    _ => "Info",
                },
                ["range"] = d["range"]?.DeepClone(),
                ["source"] = d["source"]?.DeepClone(),
                ["code"] = d["code"]?.DeepClone(),
            }).ToArray()),
        }).ToArray());
    }

    private async Task<JsonObject> DirtyAsync(string filePath, CancellationToken cancellationToken)
    {
        var path = FullPath(filePath);
        var state = await coder.RequestAsync("editor/isDirty", new JsonObject { ["path"] = path }, cancellationToken);
        return state?["isOpen"]?.GetValue<bool>() == true
            ? new JsonObject { ["success"] = true, ["filePath"] = path, ["isDirty"] = state["isDirty"]?.DeepClone(), ["isUntitled"] = false }
            : Failure($"Document not open: {filePath}");
    }

    private async Task<JsonObject> SaveAsync(string filePath, CancellationToken cancellationToken)
    {
        var path = FullPath(filePath);
        if ((await coder.RequestAsync("editor/isDirty", new JsonObject { ["path"] = path }, cancellationToken))?["isOpen"]?.GetValue<bool>() != true)
        {
            return Failure($"Document not open: {filePath}");
        }

        return (await coder.RequestAsync("editor/save", new JsonObject { ["path"] = path }, cancellationToken))?["saved"]?.GetValue<bool>() == true
            ? new JsonObject { ["success"] = true, ["filePath"] = path, ["saved"] = true, ["message"] = "Document saved successfully" }
            : new JsonObject { ["success"] = false, ["filePath"] = path, ["message"] = "Failed to save file" };
    }

    // Shapes ------------------------------------------------------------------------------------

    /// <summary>Coder's <c>{path, text, range, isEmpty}</c> as Claude Code's selection result.</summary>
    internal static JsonObject Selection(JsonObject coderSelection) => new()
    {
        ["success"] = true,
        ["text"] = coderSelection["text"]?.DeepClone(),
        ["filePath"] = coderSelection["path"]?.DeepClone(),
        ["fileUrl"] = coderSelection["path"]?.GetValue<string>() is { } path ? FileUrl(path) : null,
        ["selection"] = new JsonObject
        {
            ["start"] = coderSelection["range"]?["start"]?.DeepClone(),
            ["end"] = coderSelection["range"]?["end"]?.DeepClone(),
            ["isEmpty"] = coderSelection["isEmpty"]?.DeepClone(),
        },
    };

    private static JsonObject Failure(string message) => new() { ["success"] = false, ["message"] = message };

    private static JsonObject Text(JsonNode json) => Content(json.ToJsonString());

    private static JsonObject Text(string text) => Content(text);

    private static JsonObject Content(params string[] texts) =>
        new() { ["content"] = new JsonArray(texts.Select(t => (JsonNode)new JsonObject { ["type"] = "text", ["text"] = t }).ToArray()) };

    private static JsonObject Tool(string name, string description, JsonObject properties, params string[] required)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false,
            ["$schema"] = "http://json-schema.org/draft-07/schema#",
        };
        if (required.Length > 0)
        {
            schema["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
        }

        return new JsonObject { ["name"] = name, ["description"] = description, ["inputSchema"] = schema };
    }

    private static JsonObject Properties(params (string Name, string Type, string Description)[] properties)
    {
        var result = new JsonObject();
        foreach (var (name, type, description) in properties)
        {
            result[name] = new JsonObject { ["type"] = type, ["description"] = description };
        }

        return result;
    }

    private static JsonObject Range(int startLine, int startCharacter, int endLine, int endCharacter) => new()
    {
        ["start"] = new JsonObject { ["line"] = Math.Max(0, startLine), ["character"] = startCharacter },
        ["end"] = new JsonObject { ["line"] = Math.Max(0, endLine), ["character"] = endCharacter },
    };

    private static (int Line, int Column) Position(string text, int offset)
    {
        var line = 0;
        var lineStart = 0;
        for (var i = 0; i < offset && i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                lineStart = i + 1;
            }
        }

        return (line, offset - lineStart);
    }

    internal static string FileUrl(string path) => new Uri(System.IO.Path.GetFullPath(path)).AbsoluteUri;

    internal static string PathFromUri(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile ? System.IO.Path.GetFullPath(parsed.LocalPath) : FullPath(uri);

    private static string FullPath(string path) =>
        System.IO.Path.IsPathRooted(path) ? System.IO.Path.GetFullPath(path) : throw new RpcException(RpcException.InvalidParams, $"An absolute path is needed: {path}");

    private static string Required(JsonObject a, string name) =>
        String(a, name) ?? throw new RpcException(RpcException.InvalidParams, $"Missing required parameter: {name}");

    private static string? String(JsonObject a, string name) =>
        a[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool? Bool(JsonObject a, string name) =>
        a[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    private static int? Int(JsonObject a, string name) =>
        a[name] is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue<int>(out var number) ? number : null;
}

/// <summary>The latest non-empty selection Coder reported, for getLatestSelection (Claude may ask from its terminal).</summary>
public sealed class SelectionTracker
{
    private JsonObject? _latest;

    public JsonObject? Latest => Volatile.Read(ref _latest);

    public void Update(JsonObject coderSelection)
    {
        if (coderSelection["path"] is not null && coderSelection["isEmpty"]?.GetValue<bool>() == false)
        {
            Volatile.Write(ref _latest, (JsonObject)coderSelection.DeepClone());
        }
    }
}
