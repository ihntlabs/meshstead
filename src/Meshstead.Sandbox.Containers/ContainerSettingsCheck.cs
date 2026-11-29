using Meshstead.Sandbox.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Containers;

/// <summary>
/// The container backend's settings, checked when the service starts with its runner: the engine's endpoint, and the egress folder as
/// Podman sees it (<see cref="ContainerSettings.EgressDirectoryOnHost"/>) and as the service sees it, neither of which may be, be in or
/// hold the Podman socket's folder. Each sentence names its setting. Registered only with the container runner, so a microVM service
/// is asked for none of them.
/// </summary>
internal sealed class ContainerSettingsCheck(IOptions<ContainerSettings> container) : IValidateOptions<SandboxSettings>
{
    public const string NoEndpoint = "Sandbox:Endpoint is required: the engine's API socket, e.g. unix:///run/podman/podman.sock.";
    public const string NestsWithPodman = "Sandbox:EgressDirectory must not be the Podman socket's folder, inside it, or hold it.";
    public const string HostDirectoryNotKept =
        "Sandbox:EgressDirectoryOnHost must not be under /run or /var/run, which are emptied at every reboot: use a folder in the sandbox user's home (see the README).";

    public static string HostDirectoryNotFull(string value) =>
        $"Sandbox:EgressDirectoryOnHost must be a full path (it starts with /), not {value}.";

    public ValidateOptionsResult Validate(string? name, SandboxSettings settings)
    {
        var wrong = Problems(container.Value, settings).ToList();
        return wrong.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(wrong);
    }

    private static IEnumerable<string> Problems(ContainerSettings c, SandboxSettings s)
    {
        if (string.IsNullOrWhiteSpace(c.Endpoint)) yield return NoEndpoint;
        // No usable egress folder: the egress settings' own sentence says so, and there is nothing here to compare it with.
        if (!Path.IsPathFullyQualified(s.EgressDirectory)) yield break;
        var directory = Normal(s.EgressDirectory);

        var onHost = string.IsNullOrEmpty(c.EgressDirectoryOnHost) ? directory : c.EgressDirectoryOnHost;
        if (!Path.IsPathFullyQualified(onHost))
        {
            yield return HostDirectoryNotFull(onHost);
            yield break;
        }
        onHost = Normal(onHost);
        // The host's path, which the service cannot resolve from inside its container: /var/run is a link to /run on Debian and Ubuntu.
        if (Nests(onHost, "/run") || Nests(onHost, "/var/run")) yield return HostDirectoryNotKept;

        // The Podman socket's folder, as the service sees it and as the host does: the egress folder may be neither, in neither, nor hold either.
        var podman = PodmanFolder(c);
        var podmanOnHost = string.IsNullOrEmpty(c.SharedDirectoryOnHost) ? podman : c.SharedDirectoryOnHost;
        if ((podman is not null && Related(directory, Normal(podman)))
            || (podmanOnHost is not null && Path.IsPathFullyQualified(podmanOnHost) && Related(onHost, Normal(podmanOnHost))))
            yield return NestsWithPodman;
    }

    /// <summary>The folder the service writes its seccomp profile into: <see cref="ContainerSettings.SharedDirectory"/>, or the endpoint socket's.</summary>
    private static string? PodmanFolder(ContainerSettings c)
    {
        if (!string.IsNullOrEmpty(c.SharedDirectory)) return Path.IsPathFullyQualified(c.SharedDirectory) ? c.SharedDirectory : null;
        return Uri.TryCreate(c.Endpoint, UriKind.Absolute, out var endpoint) && endpoint.Scheme == "unix"
            && Path.GetDirectoryName(endpoint.LocalPath) is { Length: > 0 } folder ? folder : null;
    }

    private static string Normal(string path)
    {
        var full = Path.GetFullPath(path);
        return full.Length > 1 ? full.TrimEnd('/') : full;
    }

    /// <summary>The same folder, or one inside the other.</summary>
    private static bool Related(string a, string b) => Nests(a, b) || Nests(b, a);

    /// <summary><paramref name="inner"/> is <paramref name="outer"/> or inside it.</summary>
    private static bool Nests(string inner, string outer) =>
        inner == outer || outer == "/" || inner.StartsWith(outer + "/", StringComparison.Ordinal);
}
