using System.Text;

namespace CSharp.Solution;

/// <summary>A kind of file "New File…" can make; <see cref="Body"/> is the code inside the namespace.</summary>
public sealed record FileTemplate(string Id, string Label, string Description, string Extension, Func<string, string> Body, bool IsCode = true);

/// <summary>A project template for "New Project…" (<c>dotnet new &lt;ShortName&gt;</c>).</summary>
public sealed record ProjectTemplate(string ShortName, string Label, string Description, bool WindowsOnly = false);

/// <summary>The templates Solution Explorer offers.</summary>
public static class Templates
{
    public static IReadOnlyList<FileTemplate> Files { get; } =
    [
        new("class", "Class", "public class", ".cs", name => $"public class {name}\n{{\n}}\n"),
        new("interface", "Interface", "public interface", ".cs", name => $"public interface {name}\n{{\n}}\n"),
        new("record", "Record", "public record", ".cs", name => $"public record {name}();\n"),
        new("recordstruct", "Record Struct", "public readonly record struct", ".cs", name => $"public readonly record struct {name}();\n"),
        new("struct", "Struct", "public struct", ".cs", name => $"public struct {name}\n{{\n}}\n"),
        new("enum", "Enum", "public enum", ".cs", name => $"public enum {name}\n{{\n}}\n"),
        new("static", "Static Class", "public static class", ".cs", name => $"public static class {name}\n{{\n}}\n"),
        new("abstract", "Abstract Class", "public abstract class", ".cs", name => $"public abstract class {name}\n{{\n}}\n"),
        new("exception", "Exception", "a custom exception with the usual constructors", ".cs", name =>
            $"public class {name} : Exception\n{{\n    public {name}()\n    {{\n    }}\n\n    public {name}(string message)\n        : base(message)\n    {{\n    }}\n\n"
            + $"    public {name}(string message, Exception innerException)\n        : base(message, innerException)\n    {{\n    }}\n}}\n"),
        new("attribute", "Attribute", "a custom attribute", ".cs", name =>
            $"[AttributeUsage(AttributeTargets.All, Inherited = false, AllowMultiple = false)]\npublic sealed class {name} : Attribute\n{{\n}}\n"),
        new("controller", "API Controller", "an ASP.NET Core API controller", ".cs", name =>
            $"using Microsoft.AspNetCore.Mvc;\n\n[ApiController]\n[Route(\"api/[controller]\")]\npublic class {name} : ControllerBase\n{{\n    [HttpGet]\n    public IActionResult Get()\n    {{\n        return Ok();\n    }}\n}}\n"),
        new("xunit", "xUnit Test Class", "a test class with one [Fact]", ".cs", name =>
            $"using Xunit;\n\npublic class {name}\n{{\n    [Fact]\n    public void Test1()\n    {{\n    }}\n}}\n"),
        new("nunit", "NUnit Test Class", "a [TestFixture] with one [Test]", ".cs", name =>
            $"using NUnit.Framework;\n\n[TestFixture]\npublic class {name}\n{{\n    [Test]\n    public void Test1()\n    {{\n    }}\n}}\n"),
        new("mstest", "MSTest Test Class", "a [TestClass] with one [TestMethod]", ".cs", name =>
            $"using Microsoft.VisualStudio.TestTools.UnitTesting;\n\n[TestClass]\npublic class {name}\n{{\n    [TestMethod]\n    public void TestMethod1()\n    {{\n    }}\n}}\n"),
        new("razor", "Razor Component", "a Blazor component (.razor)", ".razor", name => $"<h3>{name}</h3>\n\n@code {{\n\n}}\n", IsCode: false),
        new("json", "JSON File", "an empty .json file", ".json", _ => "{\n}\n", IsCode: false),
        new("empty", "Empty File", "type the extension too (\"notes.md\")", string.Empty, _ => string.Empty, IsCode: false),
    ];

    public static IReadOnlyList<ProjectTemplate> Projects { get; } =
    [
        new("console", "Console App", "A command-line application"),
        new("classlib", "Class Library", "A library of code other projects reference"),
        new("webapi", "ASP.NET Core Web API", "A REST API with controllers or minimal APIs"),
        new("web", "ASP.NET Core Empty", "An empty ASP.NET Core application"),
        new("webapp", "ASP.NET Core Web App (Razor Pages)", "A web application with Razor Pages"),
        new("mvc", "ASP.NET Core Web App (MVC)", "A web application with controllers and views"),
        new("blazor", "Blazor Web App", "Interactive web UI with Blazor"),
        new("worker", "Worker Service", "A long-running background service"),
        new("grpc", "gRPC Service", "A gRPC service with ASP.NET Core"),
        new("xunit", "xUnit Test Project", "Tests with xUnit"),
        new("nunit", "NUnit Test Project", "Tests with NUnit"),
        new("mstest", "MSTest Test Project", "Tests with MSTest"),
        new("wpf", "WPF Application", "A Windows desktop application with WPF", WindowsOnly: true),
        new("winforms", "Windows Forms App", "A Windows desktop application with Windows Forms", WindowsOnly: true),
    ];

    /// <summary>
    /// A new file's text: the template's code in the namespace for its folder (project's root namespace plus the
    /// folders below the project), file-scoped on modern .NET, in a block for old frameworks.
    /// </summary>
    public static string Render(FileTemplate template, string name, string? @namespace, bool fileScoped)
    {
        var body = template.Body(name);
        if (!template.IsCode || @namespace is null)
        {
            return body;
        }

        // Usings go above the namespace.
        var lines = body.Split('\n').ToList();
        var usings = lines.TakeWhile(l => l.StartsWith("using ", StringComparison.Ordinal)).ToList();
        var code = string.Join('\n', lines.Skip(usings.Count)).TrimStart('\n');
        var text = new StringBuilder();
        foreach (var line in usings)
        {
            text.Append(line).Append('\n');
        }

        if (text.Length > 0)
        {
            text.Append('\n');
        }

        if (fileScoped)
        {
            text.Append("namespace ").Append(@namespace).Append(";\n\n").Append(code);
        }
        else
        {
            text.Append("namespace ").Append(@namespace).Append("\n{\n");
            foreach (var line in code.TrimEnd('\n').Split('\n'))
            {
                text.Append(line.Length == 0 ? string.Empty : "    " + line).Append('\n');
            }

            text.Append("}\n");
        }

        return text.ToString();
    }

    /// <summary>The namespace for a folder inside a project: its root namespace, then each folder name below the project.</summary>
    public static string NamespaceFor(ProjectInfo project, string folder)
    {
        var relative = Path.GetRelativePath(project.Folder, folder);
        if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal))
        {
            return project.RootNamespace;
        }

        var parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).Select(ProjectFile.SafeNamespace);
        return string.Join('.', [project.RootNamespace, .. parts]);
    }

    /// <summary>File-scoped namespaces need C# 10, the default from .NET 6 on.</summary>
    public static bool SupportsFileScoped(ProjectInfo project) =>
        project.TargetFrameworks.Count == 0 || project.TargetFrameworks.All(tfm =>
            tfm.StartsWith("net", StringComparison.OrdinalIgnoreCase) && tfm.Length > 3 && char.IsDigit(tfm[3])
            && int.TryParse(tfm[3..].Split('.', '-')[0], out var major) && major >= 6 && major < 40); // net6.0+, not net472
}
