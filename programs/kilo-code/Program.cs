using System.Text.Json;
using System.Text.Json.Nodes;
using Coder.Extensions.AgentBridge;

namespace KiloCode;

/// <summary>Coder starts this program for the Kilo Code extension (see <see cref="BridgeMain"/>).</summary>
public static class Program
{
    public static readonly AgentCli Cli = new(
        Name: "Kilo Code",
        Command: "kilo",
        AcpArguments: ["acp"],
        NpmPackage: "@kilocode/cli",
        SignIn: "run \"Kilo Code: Sign In\" (or \"kilo auth login\" in any terminal) and sign in to Kilo, or pick a model from a provider you've connected.",
        SignInArguments: ["auth", "login"],
        Website: "https://kilo.ai/cli",
        ViewId: "kilo-code.view",
        CommandPrefix: "kilo-code")
    {
        // Signed out, Kilo's ACP agent starts a turn on a Kilo Gateway model and then waits without a word.
        NeedsSignIn = model => KiloAuth.NeedsSignIn(model, KiloAuth.Providers(KiloAuth.DefaultPath())),
    };

    public static Task<int> Main(string[] args) => BridgeMain.RunAsync(Cli, args);
}

/// <summary>Which providers Kilo is signed in to, from the names in its <c>auth.json</c> (the credentials themselves aren't used).</summary>
public static class KiloAuth
{
    /// <summary>Kilo's own provider: the Kilo Gateway, whose models are <c>kilo/…</c>.</summary>
    public const string Gateway = "kilo";

    /// <summary>Where Kilo keeps its sign-ins: <c>$XDG_DATA_HOME/kilo/auth.json</c>, by default <c>~/.local/share/kilo/auth.json</c> (Windows too).</summary>
    public static string DefaultPath()
    {
        var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrWhiteSpace(data))
        {
            data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }

        return Path.Combine(data, "kilo", "auth.json");
    }

    /// <summary>The providers Kilo has credentials for (none when the file is missing or unreadable).</summary>
    public static IReadOnlySet<string> Providers(string path)
    {
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject providers)
            {
                return providers.Where(p => p.Value is JsonObject).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Console.Error.WriteLine($"[kilo-code] Couldn't read {path}: {exception.Message}");
        }

        return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a message to <paramref name="model"/> can't be answered before signing in: a Kilo Gateway model without
    /// a Kilo sign-in, or (the model unknown) no sign-in at all. Models of other providers use their own keys.
    /// </summary>
    public static bool NeedsSignIn(string? model, IReadOnlySet<string> providers) =>
        !providers.Contains(Gateway)
        && (model is null ? providers.Count == 0 : model.StartsWith(Gateway + "/", StringComparison.OrdinalIgnoreCase));
}
