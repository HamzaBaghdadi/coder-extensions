namespace CSharp.Infrastructure;

/// <summary>
/// Where the extension keeps what it downloads (the Roslyn language server, the debugger) and its logs. It lives
/// outside the extension's own folder, which an update replaces, so a download survives updates.
/// </summary>
public static class DataFolder
{
    /// <summary>For tests: a folder to use instead of the user's.</summary>
    public static string? Override { get; set; }

    public static string Root => Override ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Coder", "extension-data", "coder.csharp");

    public static string Logs => Path.Combine(Root, "logs");
}
