using System.Runtime.InteropServices;

namespace Meshstead.Sandbox.MicroVm;

/// <summary>
/// How the host names a program for a root exec in a guest: from the guest's read-only lower (<see cref="Lower"/>, the root image
/// as guest-init mounts it), started through the lower's own loader with the lower's libraries and no <c>ld.so.cache</c>, so neither
/// the program nor its loader nor its libraries come from the merged root, which a machine's layer can change (the plan's section 3, F18). The
/// guest agent's own heads are the same (<c>Meshstead.GuestAgent.Heads</c>; a row holds the two to one another). The guest runs on
/// the host's architecture (KVM), so the host's is the guest's.
/// </summary>
public static class LowerHeads
{
    /// <summary>The read-only lower in every guest.</summary>
    public const string Lower = "/run/meshstead/ro";

    /// <summary>The lower's bash, which runs the host's scripts (never their <c>#!</c> line, which names the merged root's).</summary>
    public const string Bash = Lower + "/usr/bin/bash";

    /// <summary>The host's scripts in the runtime image (and so in the lower).</summary>
    public const string GuestSleep = Lower + "/usr/local/libexec/meshstead/guest-sleep";
    public const string GuestBusy = Lower + "/usr/local/libexec/meshstead/guest-busy";

    /// <summary>The lower's loader for this machine's architecture.</summary>
    public static string Loader => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => Lower + "/lib64/ld-linux-x86-64.so.2",
        Architecture.Arm64 => Lower + "/lib/ld-linux-aarch64.so.1",
        var other => throw new PlatformNotSupportedException($"No microVMs on {other}."),
    };

    /// <summary>The lower's library folders for this machine's architecture.</summary>
    public static string LibraryPath => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => Lower + "/lib/x86_64-linux-gnu:" + Lower + "/usr/lib/x86_64-linux-gnu",
        Architecture.Arm64 => Lower + "/lib/aarch64-linux-gnu:" + Lower + "/usr/lib/aarch64-linux-gnu",
        var other => throw new PlatformNotSupportedException($"No microVMs on {other}."),
    };

    /// <summary>The argv that runs the lower's copy of <paramref name="program"/> (an absolute path in the image) through the lower's loader.</summary>
    public static IReadOnlyList<string> Run(string program, IEnumerable<string> args)
    {
        if (!IsPlainAbsolute(program)) throw new ArgumentException("A root exec's program must be a plain absolute path.", nameof(program));
        var inLower = program.StartsWith(Lower + "/", StringComparison.Ordinal) ? program : Lower + program;
        return [Loader, "--inhibit-cache", "--library-path", LibraryPath, inLower, .. args];
    }

    /// <summary>The argv that runs one of the host's scripts (in the lower) with the lower's bash, through the lower's loader.</summary>
    public static IReadOnlyList<string> Script(string script) => Run(Bash, [script]);

    /// <summary>
    /// A root exec's argv as the guest is to run it: <paramref name="argv"/>'s program from the lower, through its loader, with the
    /// rest of the argv as it is.
    /// </summary>
    public static IReadOnlyList<string> ForRoot(IReadOnlyList<string> argv) =>
        argv.Count > 0 ? Run(argv[0], argv.Skip(1)) : throw new ArgumentException("An exec needs a program.", nameof(argv));

    private static bool IsPlainAbsolute(string path) =>
        path.Length > 1 && path[0] == '/' && !path.Contains("/../", StringComparison.Ordinal) && !path.EndsWith("/..", StringComparison.Ordinal)
        && path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '.' or '-');
}
