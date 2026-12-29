using Meshstead.Jobs;

namespace Meshstead.Memories;

/// <summary>
/// Builds strictly isolated external bank/namespace keys. Every key includes the org id and the exact scope
/// (<c>private:{personId}</c>, <c>room:{roomId}</c>, or <c>agent:{agentId}</c>), so private memories never mix across people.
/// </summary>
public static class ExternalMemoryScopeKey
{
    public static string ForTurn(TurnContext ctx, string? bankPrefix = null) =>
        JobTools.InPrivateChat(ctx)
            ? ForPrivate(ctx.Org.Value, ctx.Speaker.Value, bankPrefix)
            : ForRoom(ctx.Org.Value, ctx.Room.Value, bankPrefix);

    public static string ForPrivate(Guid orgId, Guid personId, string? bankPrefix = null) =>
        ForPrivate(orgId, personId.ToString("N"), bankPrefix);

    public static string ForPrivate(Guid orgId, string personId, string? bankPrefix = null) =>
        $"{NormalizePrefix(bankPrefix)}org:{orgId:N}:private:{NormalizeId(personId)}";

    public static string ForPrivateAgent(Guid orgId, Guid personId, string agentId, string? bankPrefix = null) =>
        ForPrivateAgent(orgId, personId.ToString("N"), agentId, bankPrefix);

    public static string ForPrivateAgent(Guid orgId, string personId, string agentId, string? bankPrefix = null) =>
        $"{NormalizePrefix(bankPrefix)}org:{orgId:N}:private:{NormalizeId(personId)}:agent:{NormalizeId(agentId)}";

    public static string ForRoom(Guid orgId, Guid roomId, string? bankPrefix = null) =>
        ForRoom(orgId, roomId.ToString("N"), bankPrefix);

    public static string ForRoom(Guid orgId, string roomId, string? bankPrefix = null) =>
        $"{NormalizePrefix(bankPrefix)}org:{orgId:N}:room:{NormalizeId(roomId)}";

    public static string ForAgent(Guid orgId, Guid agentId, string? bankPrefix = null) =>
        ForAgent(orgId, agentId.ToString("N"), bankPrefix);

    public static string ForAgent(Guid orgId, string agentId, string? bankPrefix = null) =>
        $"{NormalizePrefix(bankPrefix)}org:{orgId:N}:agent:{NormalizeId(agentId)}";

    private static string NormalizeId(string id) =>
        Guid.TryParse(id, out var g) ? g.ToString("N") : id.Trim();

    private static string NormalizePrefix(string? bankPrefix)
    {
        if (string.IsNullOrWhiteSpace(bankPrefix)) return "";
        var trimmed = bankPrefix.Trim().Trim(':');
        return trimmed.Length == 0 ? "" : $"{trimmed}:";
    }
}

public sealed record ExternalMemoryRecallRequest(
    Guid OrgId,
    string ScopeKey,
    string Query,
    int Limit = 10,
    Guid? PersonId = null,
    Guid? RoomId = null,
    string? AgentId = null,
    bool? IsPrivateChat = null,
    bool SharedAgentMemory = false,
    bool ExcludePrivateWritesFromShared = false,
    IReadOnlySet<Guid>? AudienceGroupIds = null);

public sealed record ExternalMemoryEntry(string Text, DateTimeOffset? At = null, string? ExternalId = null);

public sealed record ExternalMemoryRecallResult(
    bool Configured,
    bool Succeeded,
    ExternalMemoryMode Mode,
    IReadOnlyList<ExternalMemoryEntry> Memories)
{
    public static ExternalMemoryRecallResult NotConfigured { get; } =
        new(Configured: false, Succeeded: false, ExternalMemoryMode.Augment, []);

    public static ExternalMemoryRecallResult Failed(ExternalMemoryMode mode) =>
        new(Configured: true, Succeeded: false, mode, []);
}

/// <summary>Deterministic external document identifiers so local forget/erase cascades can delete matching remote items.</summary>
public static class ExternalMemoryDocumentId
{
    public static string ForNote(Guid memoryId) => $"meshstead:note:{memoryId:N}";
    public static string ForLearned(Guid learnedMemoryId) => $"meshstead:learned:{learnedMemoryId:N}";
}

public enum ExternalMemoryForgetOutcome
{
    NotConfigured = 0,
    Deleted = 1,
    NotSupported = 2,
    Failed = 3,
}

public sealed record ExternalMemoryRetainRequest(
    Guid OrgId,
    string ScopeKey,
    string Text,
    string? AgentId = null,
    Guid? ThreadId = null,
    DateTimeOffset? At = null,
    Guid? PersonId = null,
    Guid? RoomId = null,
    bool? IsPrivateChat = null,
    bool SharedAgentMemory = false,
    bool ExcludePrivateWritesFromShared = false,
    IReadOnlySet<Guid>? AudienceGroupIds = null,
    string? DocumentId = null);

public sealed record ExternalMemoryForgetRequest(
    Guid OrgId,
    string ScopeKey,
    IReadOnlyList<string> DocumentIds,
    string? AgentId = null,
    Guid? PersonId = null,
    Guid? RoomId = null,
    bool? IsPrivateChat = null,
    bool SharedAgentMemory = false,
    bool ExcludePrivateWritesFromShared = false,
    IReadOnlySet<Guid>? AudienceGroupIds = null,
    bool DeleteEntireBank = false);

public sealed record ExternalMemoryForgetResult(
    ExternalMemoryForgetOutcome Outcome,
    int DeletedCount = 0,
    string? Detail = null)
{
    public static ExternalMemoryForgetResult NotConfigured { get; } = new(ExternalMemoryForgetOutcome.NotConfigured);
    public static ExternalMemoryForgetResult Deleted(int count) => new(ExternalMemoryForgetOutcome.Deleted, count);
    public static ExternalMemoryForgetResult NotSupported(string? detail = null) => new(ExternalMemoryForgetOutcome.NotSupported, 0, detail);
    public static ExternalMemoryForgetResult Failed(string? detail = null) => new(ExternalMemoryForgetOutcome.Failed, 0, detail);
}

public sealed record ExternalMemoryHealthResult(bool Configured, bool Reachable, int? StatusCode, long LatencyMs);

/// <summary>
/// Pluggable external memory backend (Hindsight or an MCP server hook). Implementations must enforce strict
/// per-call timeouts and degrade gracefully on network or server errors without throwing.
/// </summary>
public interface IExternalMemoryProvider
{
    Task<ExternalMemoryRecallResult> RecallAsync(ExternalMemoryRecallRequest request, CancellationToken ct);

    Task<bool> RetainAsync(ExternalMemoryRetainRequest request, CancellationToken ct);

    Task<ExternalMemoryForgetResult> ForgetAsync(ExternalMemoryForgetRequest request, CancellationToken ct);

    Task<ExternalMemoryHealthResult> CheckHealthAsync(ExternalMemoryConfig config, CancellationToken ct);

    Task<bool> ConsolidateAsync(Guid orgId, string bankKey, CancellationToken ct);
}
