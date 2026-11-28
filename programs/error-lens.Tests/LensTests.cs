using System.Text.Json.Nodes;

namespace ErrorLens.Tests;

/// <summary>Error Lens against a fake Coder: diagnostics in, decorations out.</summary>
public sealed class LensTests
{
    private readonly JsonRpcPeer _coder;
    private readonly JsonRpcPeer _program;
    private readonly Lens _lens;
    private readonly List<JsonObject> _decorations = [];
    private JsonObject _diagnostics = new() { ["files"] = new JsonArray() };

    public LensTests()
    {
        // Two peers wired to each other in memory, as Coder and the program are over stdio.
        _coder = new JsonRpcPeer(text =>
        {
            _program!.Receive(text);
            return Task.CompletedTask;
        });
        _program = new JsonRpcPeer(text =>
        {
            _coder.Receive(text);
            return Task.CompletedTask;
        });
        _coder.OnRequest("diagnostics/get", (_, _) => Task.FromResult<JsonNode?>(_diagnostics.DeepClone()));
        _coder.OnRequest("editor/setDecorations", (p, _) =>
        {
            lock (_decorations)
            {
                _decorations.Add((JsonObject)p!.DeepClone());
            }

            return Task.FromResult<JsonNode?>(new JsonObject());
        });
        _coder.OnRequest("window/showMessage", (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        _lens = new Lens(_program);
        _lens.Register(new TaskCompletionSource());
    }

    [Fact]
    public void Each_line_shows_its_most_severe_problem_and_how_many_more()
    {
        var decorations = Lens.Decorations(
        [
            Diagnostic(3, "warning", "Unused variable 'x'"),
            Diagnostic(3, "error", "Cannot find name 'y'\nDid you mean 'z'?"),
            Diagnostic(3, "information", "Consider const"),
            Diagnostic(1, "information", "Prefer string interpolation"),
            Diagnostic(5, "hint", "Unnecessary using"),
        ]);

        Assert.Equal(2, decorations.Count); // the hint-only line is left out
        Assert.Equal((1, "Prefer string interpolation", "information"), Read(decorations[0]!));
        Assert.Equal((3, "Cannot find name 'y'  +2", "error"), Read(decorations[1]!)); // first line of the message only
    }

    [Fact]
    public async Task Refreshing_decorates_files_with_problems_and_clears_files_that_got_clean()
    {
        _diagnostics = Files(("C:\\a.cs", [Diagnostic(0, "error", "boom")]), ("C:\\b.cs", [Diagnostic(2, "warning", "meh")]));
        await _lens.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["C:\\a.cs", "C:\\b.cs"], _decorations.Select(d => d["path"]!.GetValue<string>()).Order());
        Assert.Equal((0, "boom", "error"), Read(_decorations.Single(d => d["path"]!.GetValue<string>() == "C:\\a.cs")["decorations"]![0]!));

        // b.cs is fixed: its decorations are cleared; a.cs is set again.
        _decorations.Clear();
        _diagnostics = Files(("C:\\a.cs", [Diagnostic(0, "error", "boom")]));
        await _coder.Notify("diagnostics/changed", new JsonObject());
        await WaitUntilAsync(() => _decorations.Count == 2);
        var cleared = _decorations.Single(d => d["path"]!.GetValue<string>() == "C:\\b.cs");
        Assert.Empty(cleared["decorations"]!.AsArray());
    }

    [Fact]
    public async Task Toggle_turns_it_off_clearing_everything_and_back_on()
    {
        _diagnostics = Files(("C:\\a.cs", [Diagnostic(0, "error", "boom")]));
        await _lens.RefreshAsync(TestContext.Current.CancellationToken);
        _decorations.Clear();

        await _coder.RequestAsync("commands/execute", new JsonObject { ["command"] = Lens.ToggleCommand }, TestContext.Current.CancellationToken);
        Assert.False(_lens.IsEnabled);
        Assert.Empty(Assert.Single(_decorations)["decorations"]!.AsArray());

        _decorations.Clear();
        await _coder.RequestAsync("commands/execute", new JsonObject { ["command"] = Lens.ToggleCommand }, TestContext.Current.CancellationToken);
        Assert.True(_lens.IsEnabled);
        Assert.Equal("boom", Assert.Single(_decorations)["decorations"]![0]!["text"]!.GetValue<string>());
    }

    private static JsonObject Diagnostic(int line, string severity, string message) => new()
    {
        ["range"] = new JsonObject
        {
            ["start"] = new JsonObject { ["line"] = line, ["character"] = 0 },
            ["end"] = new JsonObject { ["line"] = line, ["character"] = 1 },
        },
        ["severity"] = severity,
        ["message"] = message,
    };

    private static JsonObject Files(params (string Path, JsonObject[] Diagnostics)[] files) => new()
    {
        ["files"] = new JsonArray([.. files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["diagnostics"] = new JsonArray([.. f.Diagnostics]) })]),
    };

    private static (int Line, string Text, string Kind) Read(JsonNode decoration) =>
        (decoration["line"]!.GetValue<int>(), decoration["text"]!.GetValue<string>(), decoration["kind"]!.GetValue<string>());

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(condition());
    }
}
