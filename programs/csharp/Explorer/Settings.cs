using System.Text.Json;
using System.Text.Json.Nodes;
using CSharp.Infrastructure;

namespace CSharp.Explorer;

/// <summary>What the extension remembers per folder (the startup project), in its data folder: nothing is written into the project.</summary>
public static class Settings
{
    private static readonly object Gate = new();

    private static string FilePath => Path.Combine(DataFolder.Root, "workspaces.json");

    public static string? StartupProject(string root) => Read()[Key(root)]?["startup"]?.GetValue<string>();

    public static void SetStartupProject(string root, string project)
    {
        lock (Gate)
        {
            var all = Read();
            all[Key(root)] = new JsonObject { ["startup"] = project };
            Directory.CreateDirectory(DataFolder.Root);
            File.WriteAllText(FilePath, all.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static string Key(string root) => Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant();

    private static JsonObject Read()
    {
        lock (Gate)
        {
            try
            {
                return File.Exists(FilePath) && JsonNode.Parse(File.ReadAllText(FilePath)) is JsonObject json ? json : [];
            }
            catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
            {
                return [];
            }
        }
    }
}
