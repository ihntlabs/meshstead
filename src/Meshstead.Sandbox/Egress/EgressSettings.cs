using System.Text;
using Meshstead.Sandbox.Abstractions;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox;

/// <summary>
/// The service's egress settings, checked when it starts: each one it cannot use stops the start with a sentence that names the setting
/// (and never holds the token). Compose sets all four from <c>deploy/.env</c>, and refuses to start without them.
/// </summary>
internal sealed class EgressSettings : IValidateOptions<SandboxSettings>
{
    /// <summary>A socket's path, its last byte included, fits in <c>sun_path</c> (108 bytes with the closing zero).</summary>
    internal const int MaxSocketPathBytes = 107;
    /// <summary>The longest workspace key: <c>p-</c>, 32 hex digits, <c>-</c>, and an agent name of 32.</summary>
    internal const int LongestKey = 67;
    /// <summary>The container placement's socket name (<c>ContainerEgressPlacement.SocketName</c>), which the longest path is measured with.</summary>
    internal const string SocketName = EgressSocketNames.Container;

    public const string NoDirectory = "Sandbox:EgressDirectory must be set to a full path: the folder for the workspaces' network sockets.";
    public const string NestsWithPodman = "Sandbox:EgressDirectory must not be the Podman socket's folder, inside it, or hold it.";
    public const string NoToken = "Sandbox:EgressToken is required and must be at least 32 and at most 256 printable characters with no spaces.";
    public const string NoCore = "Sandbox:EgressCore must be the core's egress listener as host:port, such as core:8091.";
    public const string HostDirectoryNotKept =
        "Sandbox:EgressDirectoryOnHost must not be under /run or /var/run, which are emptied at every reboot: use a folder in the sandbox user's home (see the README).";

    public static string TooLong(int bytes) =>
        $"Sandbox:EgressDirectory is too long: a workspace's socket path would be {bytes} bytes, over {MaxSocketPathBytes}. Use a shorter folder.";

    public static string HostDirectoryNotFull(string value) =>
        $"Sandbox:EgressDirectoryOnHost must be a full path (it starts with /), not {value}.";

    public ValidateOptionsResult Validate(string? name, SandboxSettings settings)
    {
        var wrong = Problems(settings).ToList();
        return wrong.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(wrong);
    }

    private static IEnumerable<string> Problems(SandboxSettings s)
    {
        if (!IsToken(s.EgressToken)) yield return NoToken;
        if (!TryCore(s.EgressCore, out _, out _)) yield return NoCore;
        if (!Path.IsPathFullyQualified(s.EgressDirectory))
        {
            yield return NoDirectory;
            yield break;
        }
        var directory = Normal(s.EgressDirectory);
        // The container placement's socket path; the microVM backend's sockets are elsewhere, and measured by its own settings check.
        var bytes = Encoding.UTF8.GetByteCount(Path.Join(directory, new string('k', LongestKey), SocketName));
        if (bytes > MaxSocketPathBytes && !s.IsMicroVm) yield return TooLong(bytes);

        var onHost = string.IsNullOrEmpty(s.EgressDirectoryOnHost) ? directory : s.EgressDirectoryOnHost;
        if (!Path.IsPathFullyQualified(onHost))
        {
            yield return HostDirectoryNotFull(onHost);
            yield break;
        }
        onHost = Normal(onHost);
        // The host's path, which the service cannot resolve from inside its container: /var/run is a link to /run on Debian and Ubuntu.
        if (Nests(onHost, "/run") || Nests(onHost, "/var/run")) yield return HostDirectoryNotKept;

        // The Podman socket's folder, as the service sees it and as the host does: the egress folder may be neither, in neither, nor hold either.
        var podman = PodmanFolder(s);
        var podmanOnHost = string.IsNullOrEmpty(s.SharedDirectoryOnHost) ? podman : s.SharedDirectoryOnHost;
        if ((podman is not null && Related(directory, Normal(podman)))
            || (podmanOnHost is not null && Path.IsPathFullyQualified(podmanOnHost) && Related(onHost, Normal(podmanOnHost))))
            yield return NestsWithPodman;
    }

    /// <summary>
    /// The egress token's one shape: <see cref="EgressWire.MinTokenLength"/> to <see cref="EgressWire.MaxTokenLength"/> printable characters, no
    /// space, as the wire reads it and the core's own check takes it.
    /// </summary>
    internal static bool IsToken(string? token) =>
        token is { Length: >= EgressWire.MinTokenLength and <= EgressWire.MaxTokenLength } && token.All(c => c is > ' ' and <= '~');

    /// <summary><paramref name="text"/> as <c>host:port</c>: a host with no space or slash (an IPv6 one in brackets) and a port from 1 to 65535.</summary>
    internal static bool TryCore(string? text, out string host, out int port)
    {
        host = "";
        port = 0;
        var colon = text?.LastIndexOf(':') ?? -1;
        if (colon < 1) return false;
        host = text![..colon];
        if (host.StartsWith('[') && host.EndsWith(']')) host = host[1..^1];
        return host.Length > 0 && !host.Any(c => char.IsWhiteSpace(c) || c is '/' or '@' or '[' or ']')
            && int.TryParse(text[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port)
            && port is >= 1 and <= 65535;
    }

    /// <summary>The folder the service writes its seccomp profile into: <see cref="SandboxSettings.SharedDirectory"/>, or the endpoint socket's.</summary>
    private static string? PodmanFolder(SandboxSettings s)
    {
        if (!string.IsNullOrEmpty(s.SharedDirectory)) return Path.IsPathFullyQualified(s.SharedDirectory) ? s.SharedDirectory : null;
        return Uri.TryCreate(s.Endpoint, UriKind.Absolute, out var endpoint) && endpoint.Scheme == "unix"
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
