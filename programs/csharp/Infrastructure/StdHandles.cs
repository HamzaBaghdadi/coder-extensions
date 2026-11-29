using System.Runtime.InteropServices;

namespace CSharp.Infrastructure;

/// <summary>
/// Keeps Coder's pipes to this program out of everything it starts. On Windows a child process inherits every
/// inheritable handle, including this program's stdin, stdout and stderr (Coder's pipes). Long-lived helpers that
/// <c>dotnet build</c> leaves behind (MSBuild's reusable nodes, the compiler server) would then hold those pipes open,
/// and Coder wouldn't see this program end until they exit, minutes later. Children whose output is read get pipes
/// of their own, so nothing else changes.
/// </summary>
public static class StdHandles
{
    private const int StdInput = -10;
    private const int StdOutput = -11;
    private const int StdError = -12;
    private const uint HandleFlagInherit = 1;

    public static void KeepFromChildren()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // .NET marks them close-on-exec elsewhere
        }

        foreach (var which in (int[])[StdInput, StdOutput, StdError])
        {
            var handle = GetStdHandle(which);
            if (handle != IntPtr.Zero && handle != new IntPtr(-1))
            {
                _ = SetHandleInformation(handle, HandleFlagInherit, 0);
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetStdHandle(int which);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
}
