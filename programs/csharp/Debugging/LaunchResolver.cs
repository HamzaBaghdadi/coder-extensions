using System.Text.Json;
using System.Text.Json.Nodes;
using CSharp.Explorer;
using CSharp.Infrastructure;
using CSharp.Roslyn;
using CSharp.Solution;

namespace CSharp.Debugging;

/// <summary>What to start under the debugger: the built program and how to run it.</summary>
public sealed record LaunchPlan(string Program, IReadOnlyList<string> Args, string Cwd, IReadOnlyDictionary<string, string> Env, string ProjectName);

/// <summary>
/// Turns Coder's launch request into a full one for netcoredbg. A launch that names a <c>program</c> (from
/// <c>.coder/launch.json</c>) is used as is; otherwise the project (the request's <c>project</c>, else the startup
/// project picked in Solution Explorer, else the only runnable one) is built, and its output, working folder and
/// launch profile (<c>Properties/launchSettings.json</c>: environment, URLs, arguments) are used, as <c>dotnet run</c> does.
/// </summary>
public static class LaunchResolver
{
    /// <summary>The project to debug, or why there isn't one.</summary>
    public static (string? Project, string? Problem) FindProject(JsonNode? arguments, string root)
    {
        if (arguments?["project"]?.GetValue<string>() is { Length: > 0 } named)
        {
            var path = Path.IsPathRooted(named) ? named : Path.Combine(root, named);
            return File.Exists(path) ? (Path.GetFullPath(path), null) : (null, $"The project {named} doesn't exist.");
        }

        var (solution, loose) = Workspace.Find(root);
        var paths = solution is not null ? SolutionFile.Read(solution).Projects.Select(p => p.Path).Where(File.Exists).ToList() : loose.ToList();
        var runnable = paths.Select(TryRead).OfType<ProjectInfo>().Where(p => p.IsRunnable).ToList();
        if (Settings.StartupProject(root) is { } startup && runnable.Any(p => p.Path.Equals(startup, StringComparison.OrdinalIgnoreCase)))
        {
            return (startup, null);
        }

        return runnable.Count switch
        {
            0 => (null, "There's no project to run here (a console, web or desktop app)."),
            1 => (runnable[0].Path, null),
            _ => (null, "Several projects can run: pick one with \"C#: Select Startup Project\" (or Set as Startup Project in Solution Explorer)."),
        };
    }

    /// <summary>Builds the project (Debug), reporting each line of the build's output, and works out how to start it.</summary>
    public static async Task<(LaunchPlan? Plan, string? Problem)> BuildAsync(string dotnet, string project, JsonNode? arguments, Func<string, Task> output, CancellationToken cancellationToken)
    {
        var info = ProjectFile.Read(project);
        var framework = arguments?["framework"]?.GetValue<string>() ?? info.TargetFrameworks.FirstOrDefault();
        List<string> frameworkArgs = info.TargetFrameworks.Count > 1 && framework is not null ? ["-f", framework] : [];

        await output($"Building {info.Name}…\n");
        var (code, log) = await DotNet.RunAsync(dotnet, ["build", project, "-c", "Debug", "-nologo", "-clp:NoSummary", .. frameworkArgs], info.Folder, cancellationToken);
        foreach (var line in log.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Contains(": error ", StringComparison.Ordinal) || l.Contains(": warning ", StringComparison.Ordinal)))
        {
            await output(line + "\n");
        }

        if (code != 0)
        {
            var errors = log.Split('\n').Count(l => l.Contains(": error ", StringComparison.Ordinal));
            return (null, errors > 0 ? $"The build failed with {errors} error{(errors == 1 ? string.Empty : "s")} (see the Debug Console)." : "The build failed (see the Debug Console).");
        }

        // Where the build put the program.
        List<string> property = ["msbuild", project, "-getProperty:TargetPath", "-getProperty:RunWorkingDirectory", "-p:Configuration=Debug", .. framework is null || info.TargetFrameworks.Count <= 1 ? Array.Empty<string>() : [$"-p:TargetFramework={framework}"]];
        var (propertyCode, propertyJson) = await DotNet.RunAsync(dotnet, property, info.Folder, cancellationToken);
        string? target = null, workingDirectory = null;
        if (propertyCode == 0)
        {
            try
            {
                var properties = JsonNode.Parse(propertyJson[propertyJson.IndexOf('{', StringComparison.Ordinal)..])?["Properties"];
                target = properties?["TargetPath"]?.GetValue<string>();
                workingDirectory = properties?["RunWorkingDirectory"]?.GetValue<string>();
            }
            catch (Exception exception) when (exception is JsonException or ArgumentOutOfRangeException)
            {
            }
        }

        if (string.IsNullOrEmpty(target) || !File.Exists(target))
        {
            return (null, $"Couldn't find what the build of {info.Name} produced.");
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var args = new List<string>();
        var profile = LaunchProfile(info, arguments?["launchProfile"]?.GetValue<string>());
        if (profile is not null)
        {
            foreach (var (name, value) in profile["environmentVariables"]?.AsObject() ?? [])
            {
                if (value?.GetValue<string>() is { } text)
                {
                    env[name] = text;
                }
            }

            if (profile["applicationUrl"]?.GetValue<string>() is { Length: > 0 } urls && !env.ContainsKey("ASPNETCORE_URLS"))
            {
                env["ASPNETCORE_URLS"] = urls;
            }

            if (profile["commandLineArgs"]?.GetValue<string>() is { Length: > 0 } commandLine)
            {
                args.AddRange(SplitArguments(commandLine));
            }
        }
        else if (info.IsWeb)
        {
            env["ASPNETCORE_ENVIRONMENT"] = "Development";
        }

        // The launch request's own args and env come last: they win.
        foreach (var arg in arguments?["args"]?.AsArray() ?? [])
        {
            if (arg?.GetValue<string>() is { } text)
            {
                args.Add(text);
            }
        }

        foreach (var (name, value) in arguments?["env"]?.AsObject() ?? [])
        {
            if (value?.GetValue<string>() is { } text)
            {
                env[name] = text;
            }
        }

        var cwd = arguments?["cwd"]?.GetValue<string>() is { Length: > 0 } given ? given
            : !string.IsNullOrEmpty(workingDirectory) ? workingDirectory
            : info.Folder; // dotnet run starts in the project folder (appsettings.json is found there)
        return (new LaunchPlan(target, args, cwd, env, info.Name), null);
    }

    /// <summary>The launch profile to use: the one named, else the first that runs the project itself (not IIS Express).</summary>
    private static JsonNode? LaunchProfile(ProjectInfo project, string? name)
    {
        var path = Path.Combine(project.Folder, "Properties", "launchSettings.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var profiles = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })?["profiles"]?.AsObject();
            if (profiles is null)
            {
                return null;
            }

            if (name is not null && profiles[name] is { } named)
            {
                return named;
            }

            return profiles.Select(p => p.Value).FirstOrDefault(p => p?["commandName"]?.GetValue<string>() == "Project");
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Splits a command line the way .NET does for Main's args (spaces, double quotes).</summary>
    internal static IReadOnlyList<string> SplitArguments(string commandLine)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        var any = false;
        foreach (var c in commandLine)
        {
            if (c == '"')
            {
                quoted = !quoted;
                any = true;
            }
            else if (char.IsWhiteSpace(c) && !quoted)
            {
                if (any)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    any = false;
                }
            }
            else
            {
                current.Append(c);
                any = true;
            }
        }

        if (any)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private static ProjectInfo? TryRead(string path)
    {
        try
        {
            return ProjectFile.Read(path);
        }
        catch (Exception exception) when (exception is IOException or System.Xml.XmlException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
