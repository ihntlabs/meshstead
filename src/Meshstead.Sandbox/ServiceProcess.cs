using System.Runtime.InteropServices;

namespace Meshstead.Sandbox;

/// <summary>What the service's process does for itself before it starts and when it cannot.</summary>
static class ServiceProcess
{
    private const int PR_SET_DUMPABLE = 4;

    /// <summary>
    /// <c>prctl(PR_SET_DUMPABLE, 0)</c>: the process's memory, its <c>/proc/&lt;pid&gt;/environ</c> and ptrace are closed to every other
    /// process of its user. Its children are dumpable again once they exec (the kernel's rule), so none of them is made so by this.
    /// True when done (or on a system that has no such call).
    /// </summary>
    public static bool MakeNonDumpable() => !OperatingSystem.IsLinux() || prctl(PR_SET_DUMPABLE, 0, 0, 0, 0) == 0;

    /// <summary>Writes why the service did not start, and gives the exit code it ends with.</summary>
    public static int Fail(string reason)
    {
        Console.Error.WriteLine("The sandbox did not start: " + reason);
        return 1;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
}
