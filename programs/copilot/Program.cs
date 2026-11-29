using Coder.Extensions.AgentBridge;

namespace Copilot;

/// <summary>Coder starts this program for the GitHub Copilot extension (see <see cref="BridgeMain"/>).</summary>
public static class Program
{
    public static readonly AgentCli Cli = new(
        Name: "GitHub Copilot",
        Command: "copilot",
        AcpArguments: ["--acp"],
        NpmPackage: "@github/copilot",
        SignIn: "run \"GitHub Copilot: Sign In\" (or \"copilot login\" in any terminal) and sign in with your GitHub account.",
        SignInArguments: ["login"],
        Website: "https://github.com/features/copilot/cli",
        ViewId: "copilot.view",
        CommandPrefix: "copilot");

    public static Task<int> Main(string[] args) => BridgeMain.RunAsync(Cli, args);
}
