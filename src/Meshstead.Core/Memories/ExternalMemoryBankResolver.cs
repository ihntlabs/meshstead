using Meshstead.Orgs;

namespace Meshstead.Memories;

/// <summary>
/// Context used by <see cref="ExternalMemoryBankResolver"/> to resolve the primary write/recall bank
/// and any additional read-only banks for a turn or memory sync operation.
/// </summary>
public sealed record ExternalMemoryBankContext(
    Guid OrgId,
    string ScopeKey,
    Guid? PersonId = null,
    Guid? RoomId = null,
    string? AgentId = null,
    bool? IsPrivateChat = null,
    bool SharedAgentMemory = false,
    bool ExcludePrivateWritesFromShared = false,
    IReadOnlySet<Guid>? AudienceGroupIds = null);

/// <summary>Resolved external bank keys for a memory operation.</summary>
public sealed record ResolvedExternalBanks(
    string PrimaryBankKey,
    IReadOnlyList<string> AdditionalReadOnlyBankKeys);

/// <summary>Resolved scope/bank context computed from a stored memory scope string and optional agent/room/org metadata.</summary>
public sealed record ExternalMemoryScopeTarget(
    string ScopeKey,
    string? AgentId,
    Guid? PersonId,
    Guid? RoomId,
    bool IsPrivateChat,
    bool SharedAgentMemory,
    bool ExcludePrivateWritesFromShared,
    IReadOnlyCollection<Guid>? AudienceGroupIds);

/// <summary>
/// Pure resolver that computes the primary external memory bank and any additional read-only banks
/// from an organization's <see cref="ExternalMemoryConfig"/> and <see cref="ExternalMemoryBankContext"/>.
/// </summary>
public static class ExternalMemoryBankResolver
{
    /// <summary>Builds a consistent <see cref="ExternalMemoryScopeTarget"/> for a stored <see cref="Scope"/> string (used by forget/erase cascades).</summary>
    public static ExternalMemoryScopeTarget? ResolveTarget(
        Guid orgId,
        string scopeString,
        string? agentId,
        IReadOnlySet<Guid>? audienceGroupIds = null)
    {
        if (!Scope.TryParse(scopeString, out var parsed))
            return null;

        var normalizedAgentId = string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim();

        return parsed.Kind switch
        {
            ScopeKind.Person when Guid.TryParse(parsed.Id, out var personId) => new ExternalMemoryScopeTarget(
                ExternalMemoryScopeKey.ForPrivate(orgId, personId),
                normalizedAgentId,
                personId,
                null,
                IsPrivateChat: true,
                SharedAgentMemory: false,
                ExcludePrivateWritesFromShared: false,
                AudienceGroupIds: audienceGroupIds),
            ScopeKind.Room when Guid.TryParse(parsed.Id, out var roomId) => new ExternalMemoryScopeTarget(
                ExternalMemoryScopeKey.ForRoom(orgId, roomId),
                normalizedAgentId,
                null,
                roomId,
                IsPrivateChat: false,
                SharedAgentMemory: false,
                ExcludePrivateWritesFromShared: false,
                AudienceGroupIds: audienceGroupIds),
            ScopeKind.Agent => new ExternalMemoryScopeTarget(
                ExternalMemoryScopeKey.ForAgent(orgId, parsed.Id),
                normalizedAgentId ?? parsed.Id,
                null,
                null,
                IsPrivateChat: false,
                SharedAgentMemory: true,
                ExcludePrivateWritesFromShared: false,
                AudienceGroupIds: audienceGroupIds),
            _ => null,
        };
    }

    /// <summary>Returns the org group ids that every person in <paramref name="audience"/> belongs to.</summary>
    public static IReadOnlySet<Guid> CommonGroupIds(IReadOnlySet<PersonId> audience, OrgSnapshot org)
    {
        if (audience.Count == 0 || org.GroupMembers is null || org.GroupMembers.Count == 0)
            return new HashSet<Guid>();
        var common = new HashSet<Guid>();
        foreach (var (groupId, members) in org.GroupMembers)
        {
            if (audience.All(members.Contains))
                common.Add(groupId);
        }
        return common;
    }

    public static ResolvedExternalBanks Resolve(ExternalMemoryConfig config, ExternalMemoryBankContext ctx)
    {
        var isPrivate = ctx.IsPrivateChat ?? (ctx.PersonId is not null && ctx.RoomId is null);
        var normalizedAgentId = string.IsNullOrWhiteSpace(ctx.AgentId) ? null : ctx.AgentId.Trim();
        var useNativeSharedAgent = ctx.SharedAgentMemory && normalizedAgentId is not null;

        string defaultPrimary;
        var readOnlyCandidates = new List<string>();

        if (useNativeSharedAgent && (!isPrivate || !ctx.ExcludePrivateWritesFromShared))
        {
            defaultPrimary = ExternalMemoryScopeKey.ForAgent(ctx.OrgId, normalizedAgentId!, config.BankPrefix);
        }
        else if (isPrivate && ctx.PersonId is { } personId)
        {
            defaultPrimary = config.IsolatePrivateByAgent && normalizedAgentId is not null
                ? ExternalMemoryScopeKey.ForPrivateAgent(ctx.OrgId, personId, normalizedAgentId, config.BankPrefix)
                : ExternalMemoryScopeKey.ForPrivate(ctx.OrgId, personId, config.BankPrefix);
            if (useNativeSharedAgent)
                readOnlyCandidates.Add(ExternalMemoryScopeKey.ForAgent(ctx.OrgId, normalizedAgentId!, config.BankPrefix));
        }
        else if (!isPrivate && ctx.RoomId is { } roomId)
        {
            defaultPrimary = ExternalMemoryScopeKey.ForRoom(ctx.OrgId, roomId, config.BankPrefix);
        }
        else
        {
            defaultPrimary = HttpExternalMemoryProvider.ApplyBankPrefix(config.BankPrefix, ctx.ScopeKey);
        }

        ExternalMemoryBankMapping? bestPrimary = null;
        var bestRank = 0;

        if (config.BankMappings is { Count: > 0 })
        {
            foreach (var mapping in config.BankMappings)
            {
                if (string.IsNullOrWhiteSpace(mapping.BankId)) continue;
                var kind = mapping.TargetKind.Trim().ToLowerInvariant();
                if (!MatchesTarget(kind, mapping.TargetId, ctx, isPrivate)) continue;

                var mappingAgent = string.IsNullOrWhiteSpace(mapping.AgentId) ? null : mapping.AgentId.Trim();
                if (mappingAgent is not null)
                {
                    if (normalizedAgentId is null || !string.Equals(mappingAgent, normalizedAgentId, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                var effectiveReadOnly = mapping.ReadOnly || (isPrivate && mapping.ExcludePrivateWrites);
                if (!effectiveReadOnly)
                {
                    var rank = Specificity(kind, mappingAgent is not null);
                    if (rank > bestRank)
                    {
                        bestRank = rank;
                        bestPrimary = mapping;
                    }
                }
                else
                {
                    readOnlyCandidates.Add(mapping.BankId.Trim());
                }
            }
        }

        var primary = bestPrimary?.BankId.Trim() ?? defaultPrimary;

        if (readOnlyCandidates.Count == 0)
            return new ResolvedExternalBanks(primary, []);

        var seen = new HashSet<string>(StringComparer.Ordinal) { primary };
        var additional = new List<string>(readOnlyCandidates.Count);
        foreach (var bankId in readOnlyCandidates)
        {
            if (seen.Add(bankId))
                additional.Add(bankId);
        }

        return new ResolvedExternalBanks(primary, additional);
    }

    private static bool MatchesTarget(string kind, Guid targetId, ExternalMemoryBankContext ctx, bool isPrivate) =>
        kind switch
        {
            "private" => isPrivate && ctx.PersonId is { } personId && targetId == personId,
            "room" => !isPrivate && ctx.RoomId is { } roomId && targetId == roomId,
            "group" => ctx.AudienceGroupIds is not null && ctx.AudienceGroupIds.Contains(targetId),
            "org" => targetId == ctx.OrgId,
            _ => false,
        };

    private static int Specificity(string kind, bool hasAgent) =>
        (kind, hasAgent) switch
        {
            ("private", true) => 8,
            ("private", false) => 7,
            ("room", true) => 6,
            ("room", false) => 5,
            ("group", true) => 4,
            ("group", false) => 3,
            ("org", true) => 2,
            ("org", false) => 1,
            _ => 0,
        };
}
