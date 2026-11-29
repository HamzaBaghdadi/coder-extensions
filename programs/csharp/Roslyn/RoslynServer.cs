using System.Diagnostics;
using CSharp.Infrastructure;

namespace CSharp.Roslyn;

/// <summary>
/// Microsoft's C# language server (Roslyn's <c>Microsoft.CodeAnalysis.LanguageServer</c>, MIT): the one inside
/// Microsoft's C# extension for VS Code. It is downloaded on first use from Microsoft's public package feed and
/// runs on the machine's .NET runtime (10 or later).
/// </summary>
public static class RoslynServer
{
    public const string Version = "5.4.0-2.26179.14";

    /// <summary>The runtime it needs (its runtimeconfig: net10.0, rolling forward to newer majors).</summary>
    public const int RuntimeMajor = 10;

    public static DownloadedTool Tool { get; } = new(
        "the C# language server (Roslyn)",
        "https://pkgs.dev.azure.com/azure-public/3ccf6661-f8ce-4e8a-bb2e-eff943ddd3c7/_packaging/3c18fd2c-cc7c-4cef-8ed7-20227ab3275b/nuget/v3/flat2/"
        + $"microsoft.codeanalysis.languageserver.neutral/{Version}/microsoft.codeanalysis.languageserver.neutral.{Version}.nupkg",
        "5BDBCFA5B620D347D8BFFDB2F87E0213E501A7549F89B662EB6BF9F7A67EE768",
        "content/LanguageServer/neutral/",
        Path.Combine(DataFolder.Root, "roslyn", Version),
        "Microsoft.CodeAnalysis.LanguageServer.dll");

    /// <summary>Starts it on stdio for a project folder.</summary>
    public static Process Start(string dotnet, string root)
    {
        Directory.CreateDirectory(DataFolder.Logs);
        var start = new ProcessStartInfo(dotnet)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = root,
        };
        foreach (var argument in (string[])[Tool.MarkerPath, "--logLevel", "Warning", "--extensionLogDirectory", DataFolder.Logs, "--telemetryLevel", "off", "--stdio"])
        {
            start.ArgumentList.Add(argument);
        }

        // Workstation GC: the server asks for server GC, which reserves far more memory than an editor needs.
        start.Environment["DOTNET_gcServer"] = "0";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the C# language server.");
    }
}
