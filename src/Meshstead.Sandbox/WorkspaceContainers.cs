using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Containers;

namespace Meshstead.Sandbox;

/// <summary>
/// The workspace machines (<see cref="WorkspaceMachines"/>) on the container backend (<see cref="PodmanBackend"/>), under the name
/// and with the members they had before the backend seam: a shim, so callers and tests are unchanged until the renames. What only
/// containers have (volumes, a removal by id) goes to the backend and its workspace store. Temporary: the renames delete it.
/// </summary>
sealed class WorkspaceContainers(PodmanBackend backend, SandboxSettings settings, EgressSockets egress, IRunnerDelays delays,
    TimeProvider time, ILogger log) : WorkspaceMachines(backend, settings, egress, delays, time, log)
{
    private readonly PodmanBackend _backend = backend;

    public const string ImageChanged = PodmanBackend.ImageChanged;

    /// <summary>See <see cref="PodmanBackend.RemoveAsync(string)"/>.</summary>
    public Task<bool> RemoveAsync(string id) => _backend.RemoveAsync(id);

    /// <summary>See <see cref="ContainerWorkspaceStore.VolumeExistsAsync"/>.</summary>
    public Task<bool> VolumeExistsAsync(string name, CancellationToken ct) => _backend.Store.VolumeExistsAsync(name, ct);

    /// <summary>See <see cref="ContainerWorkspaceStore.RemoveVolumeAsync"/>.</summary>
    public Task RemoveVolumeAsync(string name, CancellationToken ct) => _backend.Store.RemoveVolumeAsync(name, ct);

    /// <summary>See <see cref="ContainerWorkspaceStore.EnsureVolumeAsync"/>.</summary>
    public Task EnsureVolumeAsync(string name, string workspace, CancellationToken ct) => _backend.Store.EnsureVolumeAsync(name, workspace, ct);

    /// <summary>
    /// The one call that makes a workspace's container, through the profile file (<see cref="ProfileFile.CreateContainerAsync"/>), with
    /// the seal's own flags for the key (<see cref="SealFlags.For"/>), built in the call itself: it takes no parameters of anyone else's.
    /// <see cref="PodmanBackend.CreateAsync"/> calls it. It stays in this file while the layout row that pins every container-making
    /// call by file name (<c>SealLayoutTests.only_the_profile_file_creates_containers</c>) names this file; the renames move the call
    /// and the pin together.
    /// </summary>
    internal static Task<CreateContainerResponse> CreateMachineAsync(SealFlags seal, IDockerClient docker, string workspace, string path, bool containers,
        bool systemPathsRoot, CancellationToken ct) =>
        seal.Profile.CreateContainerAsync(docker, seal.For(workspace, path, containers, systemPathsRoot), ct);
}
