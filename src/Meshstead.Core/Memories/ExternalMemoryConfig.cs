namespace Meshstead.Memories;

/// <summary>Supported external memory backends for an organization.</summary>
public enum ExternalMemoryProviderKind
{
    None = 0,
    Hindsight = 1,
    Honcho = 2,
    GenericHttp = 3,
}

/// <summary>How external memory recall combines with Meshstead's built-in Marten/pgvector recall.</summary>
public enum ExternalMemoryMode
{
    Augment = 0,
    ReplaceRecall = 1,
}

/// <summary>
/// Per-organization configuration for a pluggable external memory provider. Stored in Marten keyed by <see cref="OrgId"/>.
/// The API key is encrypted with <see cref="Meshstead.Secrets.ISecretProtector"/> and never exposed to callers.
/// </summary>
public sealed class ExternalMemoryConfig
{
    public const int DefaultTimeoutSeconds = 3;
    public const int MinTimeoutSeconds = 1;
    public const int MaxTimeoutSeconds = 30;

    public Guid OrgId { get; set; }

    public ExternalMemoryProviderKind ProviderKind { get; set; } = ExternalMemoryProviderKind.None;

    public string? BaseUrl { get; set; }

    public string? BankPrefix { get; set; }

    public string? EncryptedApiKey { get; set; }

    public string? ApiKeyLast4 { get; set; }

    public ExternalMemoryMode Mode { get; set; } = ExternalMemoryMode.Augment;

    public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid UpdatedBy { get; set; }

    /// <summary>Leaves the encrypted API key out so it never appears in logs or diagnostics.</summary>
    public override string ToString() =>
        $"{nameof(ExternalMemoryConfig)} {{ OrgId = {OrgId}, ProviderKind = {ProviderKind}, BaseUrl = {BaseUrl}, BankPrefix = {BankPrefix}, ApiKeyLast4 = {ApiKeyLast4}, Mode = {Mode}, TimeoutSeconds = {TimeoutSeconds}, UpdatedAt = {UpdatedAt} }}";
}
