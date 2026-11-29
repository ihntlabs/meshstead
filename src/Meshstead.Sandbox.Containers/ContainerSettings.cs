namespace Meshstead.Sandbox.Containers;

/// <summary>
/// The container backend's engine settings, bound from the same <c>Sandbox</c> section as the neutral ones (so the environment names,
/// <c>Sandbox__Endpoint</c> and the rest, are what they were) and registered only with the container runner: the microVM backend
/// reads none of them. Checked at the service's start by <see cref="ContainerSettingsCheck"/>.
/// </summary>
public sealed class ContainerSettings
{
    /// <summary>The engine's API socket, e.g. <c>unix:///run/podman/podman.sock</c>.</summary>
    public string Endpoint { get; set; } = "";
    /// <summary>
    /// The folder the service writes its seccomp profile into, as the service sees it. Empty: the folder of
    /// <see cref="Endpoint"/>'s unix socket (in Docker Compose, <c>/run/podman</c>). Required when Endpoint is not a unix socket.
    /// </summary>
    public string SharedDirectory { get; set; } = "";
    /// <summary>
    /// The same folder as Podman sees it: the host path when the service runs in a container (Compose sets it from
    /// <c>MESHSTEAD_PODMAN_DIR</c>). A full path. Empty: <see cref="SharedDirectory"/>.
    /// </summary>
    public string SharedDirectoryOnHost { get; set; } = "";
    /// <summary>The egress folder as Podman sees it (Compose sets it from <c>MESHSTEAD_EGRESS_DIR</c>). A full path. Empty: the egress folder as the service sees it.</summary>
    public string EgressDirectoryOnHost { get; set; } = "";
}
