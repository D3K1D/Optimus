using System.Runtime.InteropServices;

namespace OptimizationTool.Windows.Actions.Scripts;

/// <summary>Native helpers shared by the PowerShell child processes of command steps and the locked worker.</summary>
internal static class ScriptNative
{
    public const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll")]
    public static extern uint GetOEMCP();
}
