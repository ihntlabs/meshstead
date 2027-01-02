namespace Meshstead.Artifacts;

/// <summary>What a finished write kept: its size in bytes and its SHA-256 as lowercase hex.</summary>
public sealed record StoredFile(long Size, string Sha256);

/// <summary>
/// Keeps the bytes of files shared into chats, one folder per chat. It knows nothing about who may see a file: that is
/// decided by the record that names it, never here. Every method throws <see cref="ArgumentException"/> unless the
/// artifact id passes <see cref="ArtifactIds.IsValid"/>, before any path is built.
/// </summary>
public interface IArtifactFileStore
{
    /// <summary>
    /// Copies <paramref name="source"/> in, hashing as it goes, and keeps it only if it is at most <paramref name="maxBytes"/>.
    /// Returns null, keeping nothing, when the source goes past that. Nothing is kept either when the copy throws or is
    /// cancelled: a half-written file is never left under the id.
    /// </summary>
    Task<StoredFile?> WriteAsync(Guid threadId, string artifactId, Stream source, long maxBytes, CancellationToken ct);

    /// <summary>Opens the file for reading, or returns null when there is none.</summary>
    Task<Stream?> OpenReadAsync(Guid threadId, string artifactId, CancellationToken ct);

    /// <summary>Removes one file. Quiet when it is already gone.</summary>
    Task DeleteAsync(Guid threadId, string artifactId);

    /// <summary>Removes every file of a chat, for when the chat is deleted. Quiet when there are none.</summary>
    Task DeleteThreadAsync(Guid threadId);

    /// <summary>
    /// Lists candidate thread ids whose backing folder/prefix is older than <paramref name="olderThan"/>,
    /// so <c>SweepOrphanedDraftAttachmentsHandler</c> can remove blob folders left by rolled-back branch commits.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListOrphanCandidateThreadsAsync(DateTimeOffset olderThan, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);
}
