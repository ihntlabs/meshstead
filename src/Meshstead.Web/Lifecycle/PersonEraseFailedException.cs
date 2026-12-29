namespace Meshstead.Web.Lifecycle;

/// <summary>
/// A person's account erasure failed and will be retried.
/// Carries fixed text and the person's opaque ID only, with no inner exception so underlying SQL, file paths, or PII never reach logs or dead-letter storage.
/// </summary>
public sealed class PersonEraseFailedException(Guid personId)
    : Exception($"Person {personId} could not be erased.")
{
    public Guid PersonId { get; } = personId;
}
