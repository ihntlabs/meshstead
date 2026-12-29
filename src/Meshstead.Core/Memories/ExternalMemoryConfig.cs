namespace Meshstead.Memories;

/// <summary>Supported external memory backends for an organization.</summary>
public enum ExternalMemoryProviderKind
{
    None = 0,
    Hindsight = 1,
    Mcp = 4,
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
    public const int MaxBankMappings = 100;

    public Guid OrgId { get; set; }

    public ExternalMemoryProviderKind ProviderKind { get; set; } = ExternalMemoryProviderKind.None;

    public string? BaseUrl { get; set; }

    public string? BankPrefix { get; set; }

    public string? EncryptedApiKey { get; set; }

    public string? ApiKeyLast4 { get; set; }

    public ExternalMemoryMode Mode { get; set; } = ExternalMemoryMode.Augment;

    public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;

    public bool IsolatePrivateByAgent { get; set; }

    public List<ExternalMemoryBankMapping> BankMappings { get; set; } = [];

    public string? McpServerSlug { get; set; }

    public string? McpRecallTool { get; set; }

    public string? McpRecallQueryArg { get; set; }

    public string? McpRetainTool { get; set; }

    public string? McpRetainTextArg { get; set; }

    public string? McpScopeArg { get; set; }

    public string? McpForgetTool { get; set; }

    public string? McpForgetIdArg { get; set; }

    public bool SupportsForget => ProviderKind switch
    {
        ExternalMemoryProviderKind.Hindsight => !string.IsNullOrWhiteSpace(BaseUrl),
        ExternalMemoryProviderKind.Mcp => !string.IsNullOrWhiteSpace(McpServerSlug) && !string.IsNullOrWhiteSpace(McpForgetTool),
        _ => false,
    };

    public DateTimeOffset UpdatedAt { get; set; }

    public Guid UpdatedBy { get; set; }

    /// <summary>Leaves the encrypted API key out so it never appears in logs or diagnostics.</summary>
    public override string ToString() =>
        $"{nameof(ExternalMemoryConfig)} {{ OrgId = {OrgId}, ProviderKind = {ProviderKind}, BaseUrl = {BaseUrl}, BankPrefix = {BankPrefix}, ApiKeyLast4 = {ApiKeyLast4}, Mode = {Mode}, TimeoutSeconds = {TimeoutSeconds}, IsolatePrivateByAgent = {IsolatePrivateByAgent}, BankMappings = {BankMappings.Count}, McpServerSlug = {McpServerSlug}, McpRecallTool = {McpRecallTool}, McpRetainTool = {McpRetainTool}, McpForgetTool = {McpForgetTool}, UpdatedAt = {UpdatedAt} }}";
}

/// <summary>
/// Admin-configured mapping from a Meshstead private person or shared room (optionally scoped to one agent)
/// to an external memory bank id.
/// </summary>
public sealed class ExternalMemoryBankMapping
{
    public const int MaxBankIdLength = 128;

    public string Id { get; set; } = "";

    /// <summary><c>"private"</c>, <c>"room"</c>, <c>"org"</c>, or <c>"group"</c>.</summary>
    public string TargetKind { get; set; } = "";

    public Guid TargetId { get; set; }

    /// <summary>Optional agent slug when scoping this mapping to a single agent.</summary>
    public string? AgentId { get; set; }

    public string BankId { get; set; } = "";

    public bool ReadOnly { get; set; } = true;

    /// <summary>When true, private 1:1 chats never write to this mapped bank even if <see cref="ReadOnly"/> is false.</summary>
    public bool ExcludePrivateWrites { get; set; }
}
