namespace Meshstead.TestSupport;

/// <summary>
/// The egress settings a test's sandbox host starts with, which it cannot start without: a fresh egress folder of its own (short, so the
/// longest socket path fits in 107 bytes, and its own, so one host's start never deletes another's sockets), a token, and a core address
/// nothing listens on unless the test gives its own. Compiled into both test projects (a link in each csproj).
/// </summary>
internal static class SandboxEgressArgs
{
    public const string Token = "test-egress-token-0123456789-abcdefgh";

    public static string[] For(string? core = null, string? folder = null) =>
    [
        $"--Sandbox:EgressDirectory={folder ?? NewFolder()}", $"--Sandbox:EgressToken={Token}", $"--Sandbox:EgressCore={core ?? "127.0.0.1:9"}",
    ];

    /// <summary>A new, empty folder under <c>/tmp</c>, mode 0700, deleted when the test process exits.</summary>
    public static string NewFolder()
    {
        var path = Path.Join("/tmp", "mseg-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(path);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        };
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }
}
