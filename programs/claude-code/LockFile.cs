using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeCode;

/// <summary>
/// <c>~/.claude/ide/&lt;port&gt;.lock</c> (or under <c>CLAUDE_CONFIG_DIR</c>): how Claude Code finds an editor.
/// It names the editor's process (Coder's), its folders and the token a connection must present.
/// </summary>
public sealed class LockFile(string folder, int port, int ownerPid, string token)
{
    public string Path { get; } = System.IO.Path.Combine(folder, $"{port}.lock");

    public static string DefaultFolder() =>
        System.IO.Path.Combine(
            Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } config
                ? config
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"),
            "ide");

    /// <summary>Writes (or rewrites, when the folders change) the file, atomically.</summary>
    public void Write(IReadOnlyList<string> workspaceFolders)
    {
        Directory.CreateDirectory(folder);
        var content = new JsonObject
        {
            ["pid"] = ownerPid,
            ["workspaceFolders"] = new JsonArray(workspaceFolders.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
            ["ideName"] = "Semi Coder",
            ["transport"] = "ws",
            ["runningInWindows"] = OperatingSystem.IsWindows(),
            ["authToken"] = token,
        };
        var temporary = Path + ".tmp";
        File.WriteAllText(temporary, content.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, Path, overwrite: true);
    }

    public void Delete()
    {
        try
        {
            File.Delete(Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // gone already, or locked: Claude Code skips locks whose port doesn't answer
        }
    }

    /// <summary>
    /// Removes lock files an earlier run of this extension left for the same Coder (after a crash): Coder
    /// still runs, so Claude Code would try their dead ports.
    /// </summary>
    public static void RemoveStale(string folder, int ownerPid, string keep)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*.lock"))
        {
            if (string.Equals(file, keep, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                if (JsonNode.Parse(File.ReadAllText(file)) is JsonObject lockFile
                    && lockFile["ideName"]?.GetValue<string>() is "Semi Coder" or "Coder" // "Coder": written before the rename
                    && lockFile["pid"]?.GetValue<int>() == ownerPid)
                {
                    File.Delete(file);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
            {
                // someone else's, or unreadable: leave it
            }
        }
    }
}
