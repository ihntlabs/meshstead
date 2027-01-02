using System.Security.Cryptography;

namespace Meshstead.Artifacts;

/// <summary>
/// <see cref="IArtifactFileStore"/> on the local disk, laid out as <c>&lt;Root&gt;/&lt;threadId:N&gt;/&lt;artifactId&gt;</c>. A file is
/// written under <c>&lt;id&gt;.partial</c> and renamed once complete, so a reader sees all of a file or none of it. Files are
/// readable by the owner only (mode 0600, folders 0700) on Unix.
/// </summary>
public sealed class FileSystemArtifactFileStore : IArtifactFileStore
{
    private const UnixFileMode OwnerOnlyFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const int BufferSize = 81_920;

    private readonly string _root;

    public FileSystemArtifactFileStore(ArtifactSettings settings)
    {
        _root = settings.Root is { Length: > 0 } root
            ? Path.GetFullPath(root)
            : throw new InvalidOperationException($"{ArtifactSettings.Section}:{nameof(ArtifactSettings.Root)} is not set.");
    }

    public async Task<StoredFile?> WriteAsync(Guid threadId, string artifactId, Stream source, long maxBytes, CancellationToken ct)
    {
        RequireValid(artifactId);
        var folder = ThreadFolder(threadId);
        CreateFolder(_root);
        CreateFolder(folder);
        var final = Path.Combine(folder, artifactId);
        var partial = final + ".partial";

        // Set once this call has created the partial: only then is it ours to delete.
        var created = false;
        try
        {
            long size;
            string sha256;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
                BufferSize = 0,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = OwnerOnlyFile;
            }

            await using (var target = new FileStream(partial, options))
            {
                created = true;
                size = 0;
                var buffer = new byte[BufferSize];
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    size += read;
                    if (size > maxBytes)
                    {
                        // Over the cap: close the partial and drop it below; nothing is kept.
                        size = -1;
                        break;
                    }

                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                if (size >= 0)
                {
                    await target.FlushAsync(ct);
                    target.Flush(flushToDisk: true);
                }
            }

            if (size < 0)
            {
                File.Delete(partial);
                return null;
            }

            sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
            File.Move(partial, final, overwrite: false);
            return new StoredFile(size, sha256);
        }
        catch
        {
            // Any failure, cancellation included, leaves no partial behind (but never deletes one this call did not create).
            if (created)
            {
                TryDelete(partial);
            }

            throw;
        }
    }

    public Task<Stream?> OpenReadAsync(Guid threadId, string artifactId, CancellationToken ct)
    {
        RequireValid(artifactId);
        ct.ThrowIfCancellationRequested();
        var path = Path.Combine(ThreadFolder(threadId), artifactId);
        try
        {
            Stream stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read | FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            });
            return Task.FromResult<Stream?>(stream);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.FromResult<Stream?>(null);
        }
    }

    public Task DeleteAsync(Guid threadId, string artifactId)
    {
        RequireValid(artifactId);
        // File.Delete is quiet for a missing file, but not for a missing folder.
        TryDelete(Path.Combine(ThreadFolder(threadId), artifactId));
        return Task.CompletedTask;
    }

    public Task DeleteThreadAsync(Guid threadId)
    {
        var folder = ThreadFolder(threadId);
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Guid>> ListOrphanCandidateThreadsAsync(DateTimeOffset olderThan, CancellationToken ct)
    {
        const int maxCandidates = 200;
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(_root))
        {
            return Task.FromResult<IReadOnlyList<Guid>>([]);
        }

        var cutoffUtc = olderThan.UtcDateTime;
        var candidates = new List<Guid>();
        foreach (var dir in Directory.EnumerateDirectories(_root))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir);
            if (name.Length != 32 || !Guid.TryParseExact(name, "N", out var threadId))
            {
                continue;
            }

            try
            {
                if (Directory.GetLastWriteTimeUtc(dir) <= cutoffUtc)
                {
                    candidates.Add(threadId);
                    if (candidates.Count >= maxCandidates)
                    {
                        break;
                    }
                }
            }
            catch (Exception e) when (e is DirectoryNotFoundException or UnauthorizedAccessException or IOException)
            {
            }
        }

        return Task.FromResult<IReadOnlyList<Guid>>(candidates);
    }

    private string ThreadFolder(Guid threadId) => Path.Combine(_root, threadId.ToString("N"));

    private static void RequireValid(string? artifactId)
    {
        if (!ArtifactIds.IsValid(artifactId))
        {
            throw new ArgumentException("Not a valid artifact id.", nameof(artifactId));
        }
    }

    private static void CreateFolder(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, OwnerOnlyFolder);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is DirectoryNotFoundException or FileNotFoundException)
        {
        }
    }
}
