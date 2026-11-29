using System.Text.Json.Nodes;
using Codex.Acp;

namespace Codex.Tests;

/// <summary>The small translations: diffs applied to files, commands without their shell, titles, usage.</summary>
public sealed class TranslationTests
{
    [Fact]
    public void A_unified_diff_applies_to_the_file_keeping_its_line_endings()
    {
        var original = "a\r\nb\r\nc\r\nd\r\ne\r\n";
        var diff = "--- a/x\n+++ b/x\n@@ -1,2 +1,2 @@\n a\n-b\n+B\n@@ -4,2 +4,3 @@\n d\n e\n+f\n";

        Assert.Equal("a\r\nB\r\nc\r\nd\r\ne\r\nf\r\n", UnifiedDiff.Apply(original, diff));
    }

    [Fact]
    public void A_hunk_whose_lines_moved_is_found_further_down()
    {
        Assert.Equal("x\ny\none\nTWO\n", UnifiedDiff.Apply("x\ny\none\ntwo\n", "@@ -1,2 +1,2 @@\n one\n-two\n+TWO\n"));
    }

    [Fact]
    public void A_diff_that_doesnt_match_gives_null_and_its_sides_instead()
    {
        Assert.Null(UnifiedDiff.Apply("other\n", "@@ -1 +1 @@\n-two\n+TWO\n"));
        Assert.Equal(("two", "TWO"), UnifiedDiff.Sides("@@ -1 +1 @@\n-two\n+TWO\n"));
    }

    [Theory]
    [InlineData("bash -lc 'npm test'", "npm test")]
    [InlineData("\"C:\\WINDOWS\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -Command 'Get-ChildItem src'", "Get-ChildItem src")]
    [InlineData("pwsh.exe -NoProfile -Command \"dotnet build\"", "dotnet build")]
    [InlineData("git status", "git status")]
    public void Commands_are_shown_without_the_shell_codex_runs_them_in(string command, string shown)
    {
        Assert.Equal(shown, TurnTranslator.Unwrap(command));
    }

    [Fact]
    public void Commands_are_titled_by_what_they_do()
    {
        var root = Path.GetTempPath();
        JsonArray Actions(params JsonObject[] actions) => [.. actions];

        Assert.Equal(("Search for \"TODO\"", "search"), TurnTranslator.CommandTitle("rg TODO", Actions(new JsonObject { ["type"] = "search", ["query"] = "TODO" }), root));
        Assert.Equal(("List files", "search"), TurnTranslator.CommandTitle("ls", Actions(new JsonObject { ["type"] = "listFiles" }), root));
        Assert.Equal(("Run `make all`", "execute"), TurnTranslator.CommandTitle("bash -lc 'make all'", Actions(new JsonObject { ["type"] = "unknown" }), root));
    }

    [Fact]
    public void A_new_file_shows_its_content_and_a_deleted_one_empties()
    {
        var root = Directory.CreateTempSubdirectory("codex-diff-").FullName;
        try
        {
            var gone = Path.Combine(root, "gone.txt");
            File.WriteAllText(gone, "bye\n");
            var added = TurnTranslator.Diff(new JsonObject { ["path"] = "new.txt", ["kind"] = new JsonObject { ["type"] = "add" }, ["diff"] = "hello\n" }, root);
            var deleted = TurnTranslator.Diff(new JsonObject { ["path"] = gone, ["kind"] = new JsonObject { ["type"] = "delete" }, ["diff"] = "bye\n" }, root);

            Assert.Equal(Path.Combine(root, "new.txt"), added["path"]!.GetValue<string>());
            Assert.Null(added["oldText"]);
            Assert.Equal("hello\n", added["newText"]!.GetValue<string>());
            Assert.Equal("bye\n", deleted["oldText"]!.GetValue<string>());
            Assert.Equal(string.Empty, deleted["newText"]!.GetValue<string>());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Usage_is_the_last_requests_tokens_of_the_window()
    {
        Assert.Equal((12000L, 400000L), CodexAgent.Usage(JsonNode.Parse("""{"last":{"totalTokens":12000},"total":{"totalTokens":90000},"modelContextWindow":400000}""")));
        Assert.Null(CodexAgent.Usage(JsonNode.Parse("""{"last":{"totalTokens":12000},"modelContextWindow":null}""")));
    }
}
