using System.Formats.Tar;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace Meshstead.TestSupport;

/// <summary>
/// The image nested containers run in the machine rows: alpine, pinned by digest, pulled by the host's engine once (that needs the
/// network on a cold cache, as the runtime image's bases do; the rows are not gated) and copied into a machine with the engine's
/// archive call as <c>/workspace/alpine.tar</c>, owned by the agent. The command <see cref="Load"/> loads it there and names it
/// <c>docker.io/library/alpine:latest</c>. Compiled into both test projects (a link in each csproj).
/// </summary>
internal static class PinnedAlpine
{
    /// <summary>alpine:latest (3.24.4) on 2026-11-18, the manifest list.</summary>
    public const string Image = "docker.io/library/alpine@sha256:0f49f331d9212aff11b932863be4eb01cdf962969aa86dab7d1ee21ac6f5f52b";

    /// <summary>Run as the agent in the machine after <see cref="UploadAsync"/>: prints <c>loaded</c>.</summary>
    public const string Load =
        "image=$(podman load -q -i /workspace/alpine.tar | sed -n 's/^Loaded image: //p') && podman tag \"$image\" docker.io/library/alpine:latest && echo loaded";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static byte[]? _tar;

    /// <summary>Copies the image's archive into the container (by id or name) at <c>/workspace/alpine.tar</c>, owned by 10001.</summary>
    public static async Task UploadAsync(IDockerClient docker, string container)
    {
        var tar = await TarAsync(docker);
        using var archive = new MemoryStream();
        await using (var writer = new TarWriter(archive, TarEntryFormat.Pax, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, "alpine.tar")
            {
                DataStream = new MemoryStream(tar), Uid = 10001, Gid = 10001,
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            };
            await writer.WriteEntryAsync(entry);
        }
        archive.Position = 0;
        await docker.Containers.ExtractArchiveToContainerAsync(container, new CopyToContainerParameters { Path = "/workspace" }, archive);
    }

    /// <summary>The image as an archive, from the host's engine: pulled by digest only when it does not have it.</summary>
    private static async Task<byte[]> TarAsync(IDockerClient docker)
    {
        await Gate.WaitAsync();
        try
        {
            if (_tar is not null) return _tar;
            try
            {
                await docker.Images.InspectImageAsync(Image);
            }
            catch (DockerImageNotFoundException)
            {
                await docker.Images.CreateImageAsync(new ImagesCreateParameters { FromImage = Image }, null, new Progress<JSONMessage>());
            }
            using var saved = await docker.Images.SaveImageAsync(Image);
            using var copy = new MemoryStream();
            await saved.CopyToAsync(copy);
            return _tar = copy.ToArray();
        }
        finally
        {
            Gate.Release();
        }
    }
}
