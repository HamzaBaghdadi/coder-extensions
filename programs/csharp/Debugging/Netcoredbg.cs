using System.Runtime.InteropServices;
using CSharp.Infrastructure;

namespace CSharp.Debugging;

/// <summary>
/// netcoredbg (Samsung, MIT): an open-source debugger for .NET that speaks the Debug Adapter Protocol. Microsoft's
/// own (vsdbg) may only be used inside Microsoft's products, so this is the one an editor like Coder can ship.
/// Downloaded on first use from its GitHub releases, checked against pinned hashes.
/// </summary>
public static class Netcoredbg
{
    public const string Version = "3.2.0-1092";

    /// <summary>The build for this machine, or null when netcoredbg has none (Intel Macs, Windows on ARM run the x64 one).</summary>
    public static DownloadedTool? Tool
    {
        get
        {
            var (asset, hash) = (OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), OperatingSystem.IsMacOS(), RuntimeInformation.OSArchitecture) switch
            {
                (true, _, _, _) => ("netcoredbg-win64.zip", WindowsHash),
                (_, true, _, Architecture.Arm64) => ("netcoredbg-linux-arm64.tar.gz", LinuxArm64Hash),
                (_, true, _, _) => ("netcoredbg-linux-amd64.tar.gz", LinuxX64Hash),
                (_, _, true, Architecture.Arm64) => ("netcoredbg-osx-arm64.zip", MacArm64Hash),
                _ => (null, null),
            };
            return asset is null
                ? null
                : new DownloadedTool(
                    "the .NET debugger (netcoredbg)",
                    $"https://github.com/Samsung/netcoredbg/releases/download/{Version}/{asset}",
                    hash!,
                    "netcoredbg/",
                    Path.Combine(DataFolder.Root, "netcoredbg", Version),
                    OperatingSystem.IsWindows() ? "netcoredbg.exe" : "netcoredbg");
        }
    }

    private const string WindowsHash = "3C410A45FA502415203A94FCB88654AF65BF8E3DAC158A5527A722E7A6B9274A";
    private const string LinuxX64Hash = "080EB3B2D2152465F599D3B33D1EE6E747794E11CC0A3773EC689F5E5F2C5AFA";
    private const string LinuxArm64Hash = "065FF49BADEC8A695DBEA2DE6AB6A330C774A191E426A217AB8CC05250627CCB";
    private const string MacArm64Hash = "F4FA33B3FF874910CC184B4BB3B9C56D0ABDF5C6521CEE0B144D7C6E4A6E59EA";
}
