using System.Net;
using Docker.DotNet;
using Docker.DotNet.Models;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox;

/// <summary>
/// One container per workspace, named from the key alone (<see cref="SandboxNames.Container"/>), with the key's own
/// volume as its only mount. No code path takes a container id from anywhere but <see cref="EnsureAsync"/>.
/// </summary>
sealed class WorkspaceContainers(IDockerClient docker, SandboxSettings settings, SealFlags seal, TimeProvider time, ILogger log)
{
    /// <summary>
    /// A removal's own bound. Removal is cleanup that must happen even when the request that needed it was cancelled, so
    /// it does not take the request's token; it gets this fixed time instead, and gives up (logged) when the engine
    /// does not answer.
    /// </summary>
    public static readonly TimeSpan RemoveTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The id of the workspace's running container, creating and starting it when there is none.</summary>
    public async Task<string> EnsureAsync(string workspace, CancellationToken ct)
    {
        if (!WorkspaceKey.IsValid(workspace)) throw new ArgumentException("That is not a workspace key.", nameof(workspace));
        var name = SandboxNames.Container(settings.Prefix, workspace);

        var existing = await InspectAsync(name, ct);
        if (existing is not null)
        {
            var difference = existing.State?.Running == true ? seal.Difference(existing, workspace) : "not running";
            if (difference is null && await OutOfProcessIdsAsync(existing.ID, ct)) difference = "out of process ids";
            if (difference is null) return existing.ID;
            log.LogWarning("Replacing the container for {Workspace}: {Difference}", workspace, difference);
            await RemoveAsync(existing.ID);
        }

        await EnsureVolumeAsync(workspace, ct);
        var created = await docker.Containers.CreateContainerAsync(seal.For(workspace, await ImagePathAsync(ct)), ct);
        try
        {
            await docker.Containers.StartContainerAsync(created.ID, new ContainerStartParameters(), ct);
        }
        catch
        {
            await RemoveAsync(created.ID);
            throw;
        }
        log.LogInformation("Started the container for {Workspace}", workspace);
        return created.ID;
    }

    /// <summary>Removes the container, ending whatever runs in it. The volume stays. Never takes longer than <see cref="RemoveTimeout"/>.</summary>
    public async Task RemoveAsync(string id)
    {
        using var bound = new CancellationTokenSource(RemoveTimeout, time);
        try
        {
            await docker.Containers.RemoveContainerAsync(id, new ContainerRemoveParameters { Force = true }, bound.Token);
        }
        catch (DockerContainerNotFoundException)
        {
        }
        catch (OperationCanceledException) when (bound.IsCancellationRequested)
        {
            log.LogWarning("The engine did not remove container {ContainerId} within {Seconds} s", id[..Math.Min(12, id.Length)], RemoveTimeout.TotalSeconds);
        }
    }

    /// <summary>
    /// True when more than half the pids limit is in use between commands: what a fork bomb leaves behind, since its
    /// first shell returns at once and the bomb outlives its command, hovering just under the limit (it never falls far:
    /// each process that ends is replaced). Such a container is replaced, not reused; its files stay in the volume.
    /// </summary>
    private async Task<bool> OutOfProcessIdsAsync(string id, CancellationToken ct)
    {
        var stats = new LastStats();
        try
        {
            await docker.Containers.GetContainerStatsAsync(id, new ContainerStatsParameters { Stream = false, OneShot = true }, stats, ct);
        }
        catch (DockerApiException)
        {
            return false;
        }
        return stats.Value?.PidsStats?.Current is { } current && (long)current > settings.PidsLimit / 2;
    }

    private sealed class LastStats : IProgress<ContainerStatsResponse>
    {
        public ContainerStatsResponse? Value { get; private set; }
        public void Report(ContainerStatsResponse value) => Value = value;
    }

    private async Task<ContainerInspectResponse?> InspectAsync(string name, CancellationToken ct)
    {
        try
        {
            return await docker.Containers.InspectContainerAsync(name, ct);
        }
        catch (DockerContainerNotFoundException)
        {
            return null;
        }
    }

    private async Task EnsureVolumeAsync(string workspace, CancellationToken ct)
    {
        var name = SandboxNames.WorkspaceVolume(settings.Prefix, workspace);
        try
        {
            await docker.Volumes.InspectAsync(name, ct);
            return;
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
        }
        try
        {
            await docker.Volumes.CreateAsync(new VolumesCreateParameters
            {
                Name = name,
                Labels = new Dictionary<string, string> { [SealFlags.OwnerLabel] = settings.Prefix, [SealFlags.WorkspaceLabel] = workspace },
            }, ct);
        }
        catch (DockerApiException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            // Made at the same moment by another call: it exists, which is all that is needed.
        }
    }

    /// <summary>The image's own <c>PATH=</c> entry, which the container's environment carries unchanged.</summary>
    private async Task<string> ImagePathAsync(CancellationToken ct)
    {
        var image = await docker.Images.InspectImageAsync(settings.Image, ct);
        return image.Config?.Env?.FirstOrDefault(e => e.StartsWith("PATH=", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("The sandbox image sets no PATH.");
    }
}
