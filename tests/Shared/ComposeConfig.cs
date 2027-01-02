using System.Diagnostics;
using System.Text.Json;

namespace Meshstead.TestSupport;

/// <summary>
/// <c>docker compose config</c> over copies of the deploy folder's compose files and a stub <c>.env</c>, for the rows that check what
/// Compose makes of the files. Where Docker (or its Compose plugin) is not installed <see cref="Available"/> is false and the rows
/// skip, or fall back to reading the files. Compiled into both compose test projects (a link in each csproj).
/// </summary>
internal static class ComposeConfig
{
    /// <summary>The settings every file's required variables need, so that <c>config</c> can render them.</summary>
    public const string StubEnv = """
        MESHSTEAD_SANDBOX_TOKEN=t
        MESHSTEAD_EGRESS_TOKEN=e
        POSTGRES_PASSWORD=p
        MESHSTEAD_SANDBOX_UID=1002
        MESHSTEAD_SANDBOX_GID=1002
        MESHSTEAD_PODMAN_DIR=/run/user/1002/podman
        MESHSTEAD_KVM_GID=36
        MESHSTEAD_SANDBOX_LIMIT_MB=4608
        MESHSTEAD_SANDBOX_CPUS=3
        MESHSTEAD_DOMAIN=meshstead.example.org
        """;

    public static bool Available { get; } = Run(Path.GetTempPath(), ["compose", "version"]).Exit == 0;

    /// <summary>
    /// Renders the files in order, as <c>docker compose -f a -f b config --format json</c>, from a scratch folder that holds copies of them
    /// and <paramref name="env"/> as <c>.env</c>. A failed render throws with Compose's own message.
    /// </summary>
    public static JsonElement Render(string deploy, string[] files, string env = StubEnv)
    {
        var dir = Directory.CreateTempSubdirectory("compose-config-").FullName;
        try
        {
            foreach (var file in files) File.Copy(Path.Combine(deploy, file), Path.Combine(dir, file));
            File.WriteAllText(Path.Combine(dir, ".env"), env + "\n");
            var args = new List<string> { "compose", "--project-directory", dir };
            foreach (var file in files) args.AddRange(["-f", Path.Combine(dir, file)]);
            args.AddRange(["config", "--format", "json"]);
            var (exit, output) = Run(dir, args);
            if (exit != 0) throw new InvalidOperationException($"docker compose config failed ({exit}): {output}");
            return JsonDocument.Parse(output).RootElement.Clone();
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static (int Exit, string Output) Run(string workingDirectory, IEnumerable<string> args)
    {
        var start = new ProcessStartInfo("docker") { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        // The files are named with -f; a COMPOSE_FILE of the person running the tests must not add to them.
        start.Environment.Remove("COMPOSE_FILE");
        start.Environment.Remove("COMPOSE_PROJECT_NAME");
        start.Environment.Remove("MESHSTEAD_BACKUP_DAYS");
        start.Environment.Remove("MESHSTEAD_BACKUP_OFFBOX");
        try
        {
            using var process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(TimeSpan.FromSeconds(60))) { process.Kill(); return (-1, "timed out"); }
            return (process.ExitCode, process.ExitCode == 0 ? output : output + error.Result);
        }
        catch (System.ComponentModel.Win32Exception) { return (-1, "docker is not installed"); }
    }
}
