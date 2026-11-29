using System.Xml.Linq;

namespace CSharp.Solution;

/// <summary>A NuGet package a project uses; <see cref="Version"/> is null when central package management sets it.</summary>
public sealed record PackageReference(string Id, string? Version);

/// <summary>What Solution Explorer shows about a project file.</summary>
/// <param name="Sdk">"Microsoft.NET.Sdk", "Microsoft.NET.Sdk.Web"..., or null for an old-style project.</param>
/// <param name="OutputType">"Exe", "WinExe" or "Library".</param>
public sealed record ProjectInfo(
    string Path,
    string? Sdk,
    IReadOnlyList<string> TargetFrameworks,
    string OutputType,
    bool IsTest,
    string RootNamespace,
    IReadOnlyList<PackageReference> Packages,
    IReadOnlyList<string> ProjectReferences)
{
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);

    public string Folder => System.IO.Path.GetDirectoryName(Path)!;

    public bool IsWeb => Sdk is not null && (Sdk.StartsWith("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase) || Sdk.StartsWith("Microsoft.NET.Sdk.Razor", StringComparison.OrdinalIgnoreCase)
                                             || Sdk.StartsWith("Microsoft.NET.Sdk.BlazorWebAssembly", StringComparison.OrdinalIgnoreCase));

    /// <summary>Something <c>dotnet run</c> can start: an executable, a web app, or a test project (no).</summary>
    public bool IsRunnable => !IsTest && (OutputType is "Exe" or "WinExe" || IsWeb);
}

/// <summary>Reads project files (SDK-style and old-style), as far as Solution Explorer needs.</summary>
public static class ProjectFile
{
    private static readonly string[] TestPackages =
    [
        "Microsoft.NET.Test.Sdk", "xunit", "xunit.v3", "NUnit", "MSTest", "MSTest.TestFramework", "TUnit",
    ];

    public static ProjectInfo Read(string path)
    {
        var document = XDocument.Load(path);
        var root = document.Root ?? throw new InvalidDataException($"{path} is empty.");
        string? Property(string name) => root.Descendants().LastOrDefault(e => e.Name.LocalName == name && e.Parent?.Name.LocalName == "PropertyGroup")?.Value.Trim();

        var sdk = root.Attribute("Sdk")?.Value
                  ?? root.Elements().FirstOrDefault(e => e.Name.LocalName == "Sdk")?.Attribute("Name")?.Value
                  ?? root.Elements().FirstOrDefault(e => e.Name.LocalName == "Import" && e.Attribute("Sdk") is not null)?.Attribute("Sdk")?.Value;
        var frameworks = (Property("TargetFrameworks") ?? Property("TargetFramework") ?? Property("TargetFrameworkVersion") ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(f => !f.Contains("$(", StringComparison.Ordinal))
            .ToList();
        var packages = root.Descendants()
            .Where(e => e.Name.LocalName == "PackageReference")
            .Select(e => (Id: e.Attribute("Include")?.Value ?? e.Attribute("Update")?.Value, Version: e.Attribute("Version")?.Value ?? e.Elements().FirstOrDefault(v => v.Name.LocalName == "Version")?.Value))
            .Where(p => p.Id is { Length: > 0 } && !p.Id.Contains("$(", StringComparison.Ordinal))
            .Select(p => new PackageReference(p.Id!, p.Version))
            .DistinctBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var references = root.Descendants()
            .Where(e => e.Name.LocalName == "ProjectReference" && e.Attribute("Include")?.Value is { Length: > 0 })
            .Select(e => Path.GetFullPath(Path.Combine(folder, e.Attribute("Include")!.Value.Replace('\\', Path.DirectorySeparatorChar))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var isTest = string.Equals(Property("IsTestProject"), "true", StringComparison.OrdinalIgnoreCase)
                     || (sdk?.StartsWith("MSTest.Sdk", StringComparison.OrdinalIgnoreCase) ?? false)
                     || packages.Any(p => TestPackages.Contains(p.Id, StringComparer.OrdinalIgnoreCase));
        var outputType = Property("OutputType") ?? (sdk?.StartsWith("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase) == true ? "Exe" : "Library");
        var name = Path.GetFileNameWithoutExtension(path);
        var rootNamespace = Property("RootNamespace") is { Length: > 0 } ns && !ns.Contains("$(", StringComparison.Ordinal) ? ns : SafeNamespace(name);
        return new ProjectInfo(Path.GetFullPath(path), sdk, frameworks, outputType, isTest, rootNamespace, packages, references);
    }

    /// <summary>A project name as a namespace, as the SDK makes it ("My-App" → "My_App").</summary>
    public static string SafeNamespace(string name)
    {
        var parts = name.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(part =>
        {
            var chars = part.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
            var text = new string(chars);
            return text.Length > 0 && char.IsDigit(text[0]) ? "_" + text : text;
        });
        return string.Join('.', parts);
    }
}
