namespace CSharp;

/// <summary>
/// The C# extension's program. Coder runs it as the extension program (no arguments: Solution Explorer, tests,
/// NuGet and commands), as the C# language server (<c>lsp</c>), and as the debug adapter (<c>dap</c>).
/// </summary>
public static class Program
{
    public static Task<int> Main(string[] args)
    {
        Infrastructure.StdHandles.KeepFromChildren(); // builds and servers it starts mustn't hold Coder's pipes open
        return args.FirstOrDefault() switch
        {
            "lsp" => Roslyn.LspMain.RunAsync(),
            "dap" => Debugging.DapMain.RunAsync(),
            _ => Explorer.ExtensionMain.RunAsync(),
        };
    }
}
