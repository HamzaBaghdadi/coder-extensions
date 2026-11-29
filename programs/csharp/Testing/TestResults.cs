using System.Globalization;
using System.Xml.Linq;

namespace CSharp.Testing;

public enum TestOutcome
{
    NotRun,
    Running,
    Passed,
    Failed,
    Skipped,
}

/// <summary>One test (a method; a theory's cases share it): where it is and how it last went.</summary>
public sealed class TestCase(string project, string className, string method)
{
    public string Project { get; } = project;

    /// <summary>Namespace and class: <c>MyApp.Tests.CalculatorTests</c>.</summary>
    public string ClassName { get; } = className;

    public string Method { get; } = method;

    public string FullyQualifiedName => $"{ClassName}.{Method}";

    public string Namespace => ClassName.LastIndexOf('.') is var dot and > 0 ? ClassName[..dot] : "(no namespace)";

    public string ShortClassName => ClassName.LastIndexOf('.') is var dot and > 0 ? ClassName[(dot + 1)..] : ClassName;

    public TestOutcome Outcome { get; set; }

    public TimeSpan? Duration { get; set; }

    public string? Message { get; set; }

    public string? StackTrace { get; set; }

    /// <summary>A theory's cases that failed ("Add(a: 1, b: 2)"), when only some did.</summary>
    public List<string> FailedCases { get; } = [];
}

/// <summary>Reads what <c>dotnet test</c> reports: the <c>--list-tests</c> listing and TRX result files.</summary>
public static class TestResults
{
    private static readonly XNamespace Trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";

    /// <summary>
    /// The tests in <c>dotnet test --list-tests</c> output: the indented lines after "The following Tests are
    /// available:", each a fully qualified name (<c>Ns.Class.Method</c>, a theory case with its arguments).
    /// </summary>
    public static IReadOnlyList<(string ClassName, string Method)> ParseListing(string output)
    {
        var tests = new List<(string, string)>();
        var listing = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Contains("The following Tests are available", StringComparison.OrdinalIgnoreCase))
            {
                listing = true;
                continue;
            }

            if (!listing || line.Length == 0 || !char.IsWhiteSpace(line[0]))
            {
                continue;
            }

            if (Split(line.Trim()) is { } test)
            {
                tests.Add(test);
            }
        }

        return tests.Distinct().ToList();
    }

    /// <summary>"Ns.Class.Method(x: 1)" → ("Ns.Class", "Method"); null for something else.</summary>
    public static (string ClassName, string Method)? Split(string name)
    {
        var paren = name.IndexOf('(', StringComparison.Ordinal);
        var bare = paren >= 0 ? name[..paren] : name;
        var dot = bare.LastIndexOf('.');
        return dot > 0 && dot < bare.Length - 1 && !bare.Contains(' ', StringComparison.Ordinal) ? (bare[..dot], bare[(dot + 1)..]) : null;
    }

    /// <summary>A TRX file's results, one per test method (a theory's cases folded together: failed if any failed).</summary>
    public static IReadOnlyList<(string ClassName, string Method, TestOutcome Outcome, TimeSpan Duration, string? Message, string? Stack, string CaseName)> ParseTrx(string path)
    {
        var document = XDocument.Load(path);
        var definitions = document.Descendants(Trx + "UnitTest")
            .Select(u => (Id: u.Attribute("id")?.Value, Method: u.Element(Trx + "TestMethod")))
            .Where(d => d.Id is not null && d.Method is not null)
            .ToDictionary(d => d.Id!, d => (ClassName: d.Method!.Attribute("className")?.Value ?? string.Empty, Name: d.Method!.Attribute("name")?.Value ?? string.Empty));

        var results = new List<(string, string, TestOutcome, TimeSpan, string?, string?, string)>();
        foreach (var result in document.Descendants(Trx + "UnitTestResult"))
        {
            var id = result.Attribute("testId")?.Value;
            if (id is null || !definitions.TryGetValue(id, out var definition))
            {
                continue;
            }

            // className may carry the assembly ("Ns.Class, MyTests"); the method may carry theory arguments.
            var className = definition.ClassName.Split(',')[0].Trim();
            var method = definition.Name.Split('(')[0];
            var dot = method.LastIndexOf('.');
            if (dot > 0 && method[..dot] == className)
            {
                method = method[(dot + 1)..];
            }

            var outcome = result.Attribute("outcome")?.Value switch
            {
                "Passed" => TestOutcome.Passed,
                "Failed" or "Error" or "Timeout" or "Aborted" => TestOutcome.Failed,
                _ => TestOutcome.Skipped,
            };
            var duration = TimeSpan.TryParse(result.Attribute("duration")?.Value, CultureInfo.InvariantCulture, out var d) ? d : TimeSpan.Zero;
            var error = result.Element(Trx + "Output")?.Element(Trx + "ErrorInfo");
            results.Add((className, method, outcome, duration, error?.Element(Trx + "Message")?.Value.Trim(), error?.Element(Trx + "StackTrace")?.Value.Trim(),
                result.Attribute("testName")?.Value ?? method));
        }

        return results;
    }
}
