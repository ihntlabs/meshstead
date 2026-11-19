using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using Docker.DotNet;
using Docker.DotNet.Models;

namespace Meshstead.TestSupport;

/// <summary>
/// The runtime image the sandbox and end-to-end tests run in, built from <c>deploy/</c> through the engine API. This file is
/// compiled into both test projects (a link in each csproj), so both name and build the same image.
/// <para>
/// The tag is content-addressed: <c>test-&lt;12 hex of a SHA-256 over every file of the build context&gt;</c>. Test runs from
/// different worktrees share the login user's Podman. With one fixed tag, a run from a worktree whose context differs would
/// replace the image under a run in progress. With this tag, two worktrees with the same context share one image, and
/// different contexts never meet. The tar and the hash both come from <see cref="ContextFiles"/>, so the hash
/// can never leave out something the build uses.
/// </para>
/// </summary>
internal static class SandboxImageBuild
{
    public const string Repository = "localhost/meshstead-sandbox-runtime";
    public const string Dockerfile = "sandbox-runtime.Dockerfile";

    /// <summary>
    /// Every file of the build context, relative to <c>deploy/</c> with <c>/</c> separators: the Dockerfile, the forwarder script,
    /// every file under <c>deploy/workspace/</c>, its subfolders included (the settings and scripts the image copies in), and the
    /// microVM guest kit's three scripts (<see cref="GuestFiles"/>). Listed from the folder, so a file added there is in the tar the
    /// build is given and in the hash of the tag.
    /// </summary>
    public static IReadOnlyList<string> ContextFiles(string deployDirectory) =>
    [
        Dockerfile, "egress-forwarder.py",
        .. WorkspaceFiles(deployDirectory),
        .. GuestFiles,
    ];

    /// <summary>The files of <c>deploy/vm/</c> the image copies in (the rest of that folder runs on the host, not in the image).</summary>
    public static readonly IReadOnlyList<string> GuestFiles = ["vm/guest-init", "vm/guest-sleep", "vm/guest-busy"];

    /// <summary>Every file under <c>deploy/workspace/</c>, as <c>workspace/…</c> with <c>/</c> separators, in ordinal order.</summary>
    private static IEnumerable<string> WorkspaceFiles(string deployDirectory) =>
        Directory.EnumerateFiles(Path.Combine(deployDirectory, "workspace"), "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(deployDirectory, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal);

    /// <summary>The tag for the context in this <c>deploy/</c> folder.</summary>
    public static string Tag(string deployDirectory) =>
        Tag(ContextFiles(deployDirectory).ToDictionary(file => file, file => File.ReadAllBytes(Path.Combine(deployDirectory, file)), StringComparer.Ordinal));

    /// <summary>The tag for a context given as file names and contents. The order of the files does not matter.</summary>
    public static string Tag(IReadOnlyDictionary<string, byte[]> context)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, content) in context.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            // Name, a separator, the length, then the bytes: no two different contexts feed the hash the same stream.
            hash.AppendData(Encoding.UTF8.GetBytes(name));
            hash.AppendData([0]);
            hash.AppendData(BitConverter.GetBytes((long)content.Length));
            hash.AppendData(content);
        }
        return Repository + ":test-" + Convert.ToHexStringLower(hash.GetHashAndReset())[..12];
    }

    /// <summary>Builds the image for this <c>deploy/</c> folder under its tag when the engine does not have it yet.</summary>
    public static async Task EnsureAsync(DockerClient docker, string deployDirectory)
    {
        var tag = Tag(deployDirectory);
        try
        {
            await docker.Images.InspectImageAsync(tag);
            return;
        }
        catch (DockerImageNotFoundException) { }

        using var context = new MemoryStream();
        await using (var tar = new TarWriter(context, TarEntryFormat.Pax, leaveOpen: true))
            foreach (var file in ContextFiles(deployDirectory))
                await tar.WriteEntryAsync(Path.Combine(deployDirectory, file), file);
        context.Position = 0;

        var errors = new List<string>();
        await docker.Images.BuildImageFromDockerfileAsync(
            new ImageBuildParameters { Dockerfile = Dockerfile, Tags = [tag], Remove = true }, context, null, null, new BuildErrors(errors));
        var image = await docker.Images.InspectImageAsync(tag);
        lock (errors)
            if (errors.Count > 0 || image is null)
                throw new InvalidOperationException("Building the sandbox runtime image failed: " + string.Join("; ", errors));
    }

    /// <summary>Synchronous, unlike <see cref="Progress{T}"/>: every error is in the list when the build call returns.</summary>
    private sealed class BuildErrors(List<string> errors) : IProgress<JSONMessage>
    {
        public void Report(JSONMessage value)
        {
            if (value.Error?.Message is { Length: > 0 } message) lock (errors) errors.Add(message);
        }
    }
}
