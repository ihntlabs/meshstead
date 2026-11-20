using Docker.DotNet;
using Docker.DotNet.Models;

namespace Meshstead.Sandbox.Containers;

/// <summary>
/// The one call that makes a checkpoint helper, through the profile file (<see cref="ProfileFile.CreateContainerAsync"/>), with the
/// helper's own flags for the key (<see cref="HelperFlags.For"/>), built here: it takes no parameters of anyone else's.
/// <see cref="ContainerWorkspaceStore"/> calls it; <paramref name="name"/> is the helper's name, for removing one the engine may have
/// made without answering. The layout row that pins every container-making call by file name
/// (<c>SealLayoutTests.only_the_profile_file_creates_containers</c>) names this file.
/// </summary>
static class HelperContainers
{
    internal static Task<CreateContainerResponse> CreateAsync(HelperFlags helper, IDockerClient docker, string workspace, HelperAccess access,
        IReadOnlyList<string> argv, CancellationToken ct, out string name)
    {
        var parameters = helper.For(workspace, access, argv);
        name = parameters.Name!;
        return helper.Profile.CreateContainerAsync(docker, parameters, ct);
    }
}
