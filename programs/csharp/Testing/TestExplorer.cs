using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CSharp.Explorer;
using CSharp.Infrastructure;
using static CSharp.Explorer.Ui;

namespace CSharp.Testing;

/// <summary>
/// Solution Explorer's Tests tab: the test projects' tests as a tree (project, namespace, class, test), run all of
/// them or any part (<c>dotnet test --filter</c>), with pass/fail, times, and a failure's message and stack.
/// </summary>
public sealed partial class TestExplorer(
    Func<WorkspaceSnapshot?> workspace,
    Func<string?> dotnet,
    Action changed,
    Func<string, int?, Task> open,
    Func<string, Task> status) : IDisposable
{
    private readonly object _gate = new();
    private readonly List<TestCase> _tests = [];
    private readonly HashSet<string> _discovered = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _running;
    private string? _activity;
    private string? _selected;
    private string? _problem;
    private bool _discovering;
    private TimeSpan? _lastRunTime;

    public int FailedCount
    {
        get
        {
            lock (_gate)
            {
                return _tests.Count(t => t.Outcome == TestOutcome.Failed);
            }
        }
    }

    private IEnumerable<Solution.ProjectInfo> TestProjects => workspace()?.Projects.Values.Where(p => p.IsTest).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase) ?? Enumerable.Empty<Solution.ProjectInfo>();

    /// <summary>The first time the tab opens: list every test project's tests (this builds them).</summary>
    public void DiscoverIfNeeded()
    {
        if (!_discovering && TestProjects.Any(p => !_discovered.Contains(p.Path)))
        {
            _ = DiscoverAsync();
        }
    }

    public async Task DiscoverAsync()
    {
        if (dotnet() is not { } cli || _discovering)
        {
            return;
        }

        _discovering = true;
        _problem = null;
        foreach (var project in TestProjects.ToList())
        {
            _activity = $"Finding tests in {project.Name} (building)…";
            changed();
            var (code, output) = await DotNet.RunAsync(cli, ["test", project.Path, "--list-tests"], project.Folder);
            var found = TestResults.ParseListing(output);
            lock (_gate)
            {
                _discovered.Add(project.Path);
                var known = _tests.Where(t => t.Project == project.Path).ToDictionary(t => t.FullyQualifiedName, StringComparer.Ordinal);
                _tests.RemoveAll(t => t.Project == project.Path && !found.Any(f => $"{f.ClassName}.{f.Method}" == t.FullyQualifiedName));
                foreach (var (className, method) in found.DistinctBy(f => $"{f.ClassName}.{f.Method}"))
                {
                    if (!known.ContainsKey($"{className}.{method}"))
                    {
                        _tests.Add(new TestCase(project.Path, className, method));
                    }
                }
            }

            if (code != 0 && found.Count == 0)
            {
                _problem = $"{project.Name}: {LastError(output)}";
            }
        }

        _discovering = false;
        _activity = null;
        changed();
    }

    public Task RunAllAsync() => RunAsync(TestProjects.Select(p => (p.Path, (string?)null)).ToList(), "all tests");

    // The tab's content -----------------------------------------------------------------------------------------

    public JsonNode Content()
    {
        lock (_gate)
        {
            var projects = TestProjects.ToList();
            if (projects.Count == 0)
            {
                return Column(
                    Text("No test projects in this solution.", "muted"),
                    Text("Add one with New Project… (xUnit, NUnit or MSTest).", "muted"));
            }

            var running = _running is not null;
            var passed = _tests.Count(t => t.Outcome == TestOutcome.Passed);
            var failed = _tests.Count(t => t.Outcome == TestOutcome.Failed);
            var skipped = _tests.Count(t => t.Outcome == TestOutcome.Skipped);
            var toolbar = Row(
                running ? Button("tests.cancel", "Cancel", "secondary") : Button("tests.runAll", "Run All", "primary"),
                Button("tests.runFailed", "Run Failed", "secondary", disabled: running || failed == 0),
                new JsonObject { ["type"] = "spacer" },
                Button("tests.refresh", "Refresh", "ghost", disabled: running || _discovering));
            var summary = _activity is not null
                ? Text(_activity, "muted")
                : passed + failed + skipped > 0
                    ? Text($"{passed} passed · {failed} failed · {skipped} skipped" + (_lastRunTime is { } t ? $" · {t.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s" : string.Empty),
                        failed > 0 ? "error" : "success")
                    : Text(_tests.Count == 0 ? (_discovering ? "Finding tests…" : "Run the tests, or Refresh to list them.") : $"{_tests.Count} tests", "muted");

            var tree = new JsonArray();
            foreach (var project in projects)
            {
                var tests = _tests.Where(t => t.Project == project.Path).ToList();
                var namespaces = tests.GroupBy(t => t.Namespace).OrderBy(g => g.Key, StringComparer.Ordinal).Select(ns =>
                    Group($"tns:{project.Path}|{ns.Key}", ns.Key, "folder:namespace", ns.ToList(),
                        ns.GroupBy(t => t.ClassName).OrderBy(g => g.Key, StringComparer.Ordinal).Select(cls =>
                            Group($"tcls:{project.Path}|{cls.Key}", cls.First().ShortClassName, "file:class.cs", cls.ToList(),
                                cls.OrderBy(t => t.Method, StringComparer.Ordinal).Select(Leaf).ToList()))
                        .ToList()));
                tree.Add(Group($"tproj:{project.Path}", project.Name, $"file:{Path.GetFileName(project.Path)}", tests, namespaces.ToList(), expanded: true));
            }

            var children = new JsonArray { toolbar, summary };
            if (_problem is not null)
            {
                children.Add(Text(_problem, "warning", selectable: true));
            }

            children.Add((JsonNode)new JsonObject { ["type"] = "tree", ["id"] = "testTree", ["items"] = tree, ["selected"] = _selected });
            if (_tests.FirstOrDefault(t => $"test:{t.Project}|{t.FullyQualifiedName}" == _selected) is { Outcome: TestOutcome.Failed } failedTest)
            {
                children.Add(Divider());
                children.Add(Row(Text(failedTest.Method, "heading"), new JsonObject { ["type"] = "spacer" }, Button("tests.goto", "Go to Test", "ghost")));
                if (failedTest.FailedCases.Count > 0)
                {
                    children.Add(Text("Failed cases: " + string.Join(", ", failedTest.FailedCases), "muted", selectable: true));
                }

                children.Add(Text(failedTest.Message ?? "Failed.", "error", selectable: true));
                if (failedTest.StackTrace is { Length: > 0 } stack)
                {
                    children.Add(Text(stack, "code", selectable: true));
                }
            }

            return new JsonObject { ["type"] = "column", ["gap"] = 6, ["children"] = children };
        }
    }

    private static JsonNode Group(string id, string label, string icon, List<TestCase> tests, List<JsonNode> children, bool expanded = false)
    {
        var passed = tests.Count(t => t.Outcome == TestOutcome.Passed);
        var failed = tests.Count(t => t.Outcome == TestOutcome.Failed);
        var badge = tests.Any(t => t.Outcome == TestOutcome.Running) ? Badge("RUN", "blue")
            : failed > 0 ? Badge("FAIL", "red")
            : tests.Count > 0 && passed == tests.Count ? Badge("PASS", "green")
            : null;
        return Item(id, label, icon: icon, detail: tests.Count == 0 ? null : failed > 0 || passed > 0 ? $"{passed}/{tests.Count}" : $"{tests.Count}",
            children: Items(children), badge: badge, expanded: expanded || failed > 0,
            menu: [Menu("tests.run", "Run"), Menu("tests.debug", "Debug")]);
    }

    private static JsonNode Leaf(TestCase test) => Item(
        $"test:{test.Project}|{test.FullyQualifiedName}",
        test.Method,
        detail: test.Duration is { } d && test.Outcome is TestOutcome.Passed or TestOutcome.Failed ? FormatDuration(d) : null,
        badge: test.Outcome switch
        {
            TestOutcome.Passed => Badge("PASS", "green"),
            TestOutcome.Failed => Badge("FAIL", "red"),
            TestOutcome.Skipped => Badge("SKIP", "gray"),
            TestOutcome.Running => Badge("RUN", "blue"),
            _ => Badge("·", "gray"),
        },
        menu: [Menu("tests.run", "Run"), Menu("tests.debug", "Debug"), Menu("tests.goto", "Go to Test")]);

    private static string FormatDuration(TimeSpan d) => d.TotalMilliseconds < 1000
        ? $"{Math.Max(1, (int)d.TotalMilliseconds)} ms"
        : $"{d.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s";

    // Events ----------------------------------------------------------------------------------------------------

    public async Task OnEventAsync(string id, string type, JsonNode? value)
    {
        var item = value is JsonObject ? value["item"]?.GetValue<string>() : null;
        switch (id, type)
        {
            case ("tests.runAll", "click"):
                await RunAllAsync();
                return;
            case ("tests.runFailed", "click"):
                await RunFailedAsync();
                return;
            case ("tests.cancel", "click"):
                _running?.Cancel();
                return;
            case ("tests.refresh", "click"):
                lock (_gate)
                {
                    _discovered.Clear();
                }

                await DiscoverAsync();
                return;
            case ("tests.goto", "click") when _selected is not null:
                await GoToAsync(_selected);
                return;
            case ("testTree", "select"):
                _selected = item;
                changed();
                return;
            case ("testTree", "activate") when item is not null:
                await GoToAsync(item);
                return;
            case ("testTree", "menu") when item is not null:
                switch (value!["action"]?.GetValue<string>())
                {
                    case "tests.run":
                        await RunItemAsync(item);
                        break;
                    case "tests.debug":
                        await status("C#: debugging tests needs Semi Coder's debugger (Run and Debug), coming with the debugger support.");
                        break;
                    case "tests.goto":
                        await GoToAsync(item);
                        break;
                }

                return;
        }
    }

    private Task RunItemAsync(string item)
    {
        var bar = item.IndexOf('|');
        var colon = item.IndexOf(':');
        if (colon < 0)
        {
            return Task.CompletedTask;
        }

        var kind = item[..colon];
        var project = bar > 0 ? item[(colon + 1)..bar] : item[(colon + 1)..];
        var name = bar > 0 ? item[(bar + 1)..] : null;
        return kind switch
        {
            "tproj" => RunAsync([(project, null)], Path.GetFileNameWithoutExtension(project)),
            "tns" => RunAsync([(project, $"FullyQualifiedName~{Escape(name!)}.")], name!),
            "tcls" => RunAsync([(project, $"FullyQualifiedName~{Escape(name!)}.")], name!),
            "test" => RunAsync([(project, $"FullyQualifiedName={Escape(name!)}")], name!),
            _ => Task.CompletedTask,
        };
    }

    private Task RunFailedAsync()
    {
        List<(string, string?)> runs;
        lock (_gate)
        {
            runs = _tests.Where(t => t.Outcome == TestOutcome.Failed).GroupBy(t => t.Project)
                .Select(g => (g.Key, (string?)string.Join('|', g.Select(t => $"FullyQualifiedName={Escape(t.FullyQualifiedName)}"))))
                .ToList();
        }

        return RunAsync(runs, "failed tests");
    }

    /// <summary>VSTest filter values escape their operators.</summary>
    private static string Escape(string value) => FilterSpecial().Replace(value, @"\$0");

    [GeneratedRegex(@"[\\()&|=!~]")]
    private static partial Regex FilterSpecial();

    // Running ---------------------------------------------------------------------------------------------------

    /// <summary>Runs tests (per project: all, or those matching a filter), writing a TRX file to read the results from.</summary>
    private async Task RunAsync(IReadOnlyList<(string Project, string? Filter)> runs, string what)
    {
        if (dotnet() is not { } cli || runs.Count == 0)
        {
            return;
        }

        if (_running is not null)
        {
            await status("C#: tests are already running.");
            return;
        }

        var cancel = _running = new CancellationTokenSource();
        var started = DateTime.UtcNow;
        _problem = null;
        try
        {
            foreach (var (project, filter) in runs)
            {
                lock (_gate)
                {
                    foreach (var test in _tests.Where(t => t.Project == project && (filter is null || Matches(filter, t))))
                    {
                        test.Outcome = TestOutcome.Running;
                    }
                }

                _activity = $"Running {what} ({Path.GetFileNameWithoutExtension(project)})…";
                changed();
                var results = Path.Combine(Path.GetTempPath(), "coder-csharp-tests", Guid.NewGuid().ToString("N"));
                List<string> args = ["test", project, "--logger", "trx;LogFileName=results.trx", "--results-directory", results];
                if (filter is not null)
                {
                    args.AddRange(["--filter", filter]);
                }

                var (code, output) = await DotNet.RunAsync(cli, args, Path.GetDirectoryName(project), cancel.Token);
                var trx = Directory.Exists(results) ? Directory.EnumerateFiles(results, "*.trx", SearchOption.AllDirectories).FirstOrDefault() : null;
                if (trx is null)
                {
                    _problem = $"{Path.GetFileNameWithoutExtension(project)}: {LastError(output)}";
                    lock (_gate)
                    {
                        foreach (var test in _tests.Where(t => t.Outcome == TestOutcome.Running))
                        {
                            test.Outcome = TestOutcome.NotRun;
                        }
                    }

                    continue;
                }

                Apply(project, TestResults.ParseTrx(trx));
                try
                {
                    Directory.Delete(results, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
            _problem = "Cancelled.";
        }
        finally
        {
            lock (_gate)
            {
                foreach (var test in _tests.Where(t => t.Outcome == TestOutcome.Running))
                {
                    test.Outcome = TestOutcome.NotRun;
                }
            }

            _running = null;
            _activity = null;
            _lastRunTime = DateTime.UtcNow - started;
            changed();
        }
    }

    private static bool Matches(string filter, TestCase test) =>
        filter.Split('|').Any(part =>
        {
            var value = part[(part.IndexOfAny(['=', '~']) + 1)..].Replace("\\", string.Empty, StringComparison.Ordinal);
            return part.Contains('~', StringComparison.Ordinal) ? test.FullyQualifiedName.Contains(value, StringComparison.Ordinal) : test.FullyQualifiedName == value;
        });

    private void Apply(string project, IReadOnlyList<(string ClassName, string Method, TestOutcome Outcome, TimeSpan Duration, string? Message, string? Stack, string CaseName)> results)
    {
        lock (_gate)
        {
            foreach (var group in results.GroupBy(r => (r.ClassName, r.Method)))
            {
                var test = _tests.FirstOrDefault(t => t.Project == project && t.ClassName == group.Key.ClassName && t.Method == group.Key.Method);
                if (test is null)
                {
                    test = new TestCase(project, group.Key.ClassName, group.Key.Method); // a test discovery didn't list (or no discovery yet)
                    _tests.Add(test);
                }

                var failed = group.Where(r => r.Outcome == TestOutcome.Failed).ToList();
                test.Outcome = failed.Count > 0 ? TestOutcome.Failed : group.All(r => r.Outcome == TestOutcome.Skipped) ? TestOutcome.Skipped : TestOutcome.Passed;
                test.Duration = TimeSpan.FromTicks(group.Sum(r => r.Duration.Ticks));
                test.Message = failed.FirstOrDefault().Message;
                test.StackTrace = failed.FirstOrDefault().Stack;
                test.FailedCases.Clear();
                if (group.Count() > 1)
                {
                    test.FailedCases.AddRange(failed.Select(f => f.CaseName));
                }
            }

            _discovered.Add(project);
        }
    }

    // Going to a test -------------------------------------------------------------------------------------------

    /// <summary>Opens the file declaring a test's class (or the test itself), at the declaration.</summary>
    private async Task GoToAsync(string item)
    {
        var colon = item.IndexOf(':');
        var bar = item.IndexOf('|');
        if (colon < 0 || bar < 0)
        {
            return;
        }

        var project = item[(colon + 1)..bar];
        var name = item[(bar + 1)..];
        var (className, method) = item.StartsWith("test:", StringComparison.Ordinal) && TestResults.Split(name) is { } split ? split : (name, null);
        var shortClass = className[(className.LastIndexOf('.') + 1)..];
        var folder = Path.GetDirectoryName(project)!;
        foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var lines = await File.ReadAllLinesAsync(file);
            var classLine = Array.FindIndex(lines, l => Regex.IsMatch(l, $@"\b(class|record|struct)\s+{Regex.Escape(shortClass)}\b"));
            if (classLine < 0)
            {
                continue;
            }

            var target = method is null ? classLine : Array.FindIndex(lines, classLine, l => Regex.IsMatch(l, $@"\b{Regex.Escape(method)}\s*\("));
            await open(file, target >= 0 ? target : classLine);
            return;
        }

        await status($"C#: couldn't find {shortClass} in {Path.GetFileNameWithoutExtension(project)}.");
    }

    private static string LastError(string output)
    {
        var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return lines.LastOrDefault(l => l.Contains(": error ", StringComparison.Ordinal)) ?? lines.LastOrDefault() ?? "dotnet test failed.";
    }

    public void Dispose() => _running?.Cancel();
}
