namespace Meshstead.Providers;

public enum OllamaModelPullStatus
{
    Queued = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Cancelled = 4,
}

public sealed class OllamaModelPull
{
    public const string UniqueActiveIndex = "uidx_ollama_model_pull_active";
    public const int MaxActivePullsPerOrg = 3;
    public static readonly TimeSpan MaxPullDuration = TimeSpan.FromHours(2);
    public static readonly TimeSpan StaleActiveCutoff = MaxPullDuration + TimeSpan.FromMinutes(15);

    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string ProviderName { get; set; } = "";
    public string ModelName { get; set; } = "";

    /// <summary>
    /// Collision-free length-prefixed key:
    /// "{providerLower.Length}:{providerLower}|{canonicalModelLower}" while Queued or Running;
    /// "{providerLower.Length}:{providerLower}|{canonicalModelLower}|{Id:N}" once terminal.
    /// </summary>
    public string ActiveKey { get; set; } = "";

    public OllamaModelPullStatus Status { get; set; }
    public string Phase { get; set; } = "Queued";
    public string? CurrentDigest { get; set; }
    public long CompletedBytes { get; set; }
    public long TotalBytes { get; set; }
    public int? Percent { get; set; }
    public string? Error { get; set; }
    public Guid RequestedBy { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    public bool IsActive => Status is OllamaModelPullStatus.Queued or OllamaModelPullStatus.Running;

    public static string LiveActiveKey(string providerName, string canonicalModel)
    {
        var p = providerName.Trim().ToLowerInvariant();
        var m = canonicalModel.Trim().ToLowerInvariant();
        return $"{p.Length}:{p}|{m}";
    }

    public static string TerminalActiveKey(string providerName, string canonicalModel, Guid id) =>
        $"{LiveActiveKey(providerName, canonicalModel)}|{id:N}";
}
