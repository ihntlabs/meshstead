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
    bool? IsPrivateChat = null);

/// <summary>Resolved external bank keys for a memory operation.</summary>
public sealed record ResolvedExternalBanks(
    string PrimaryBankKey,
    IReadOnlyList<string> AdditionalReadOnlyBankKeys);

/// <summary>
/// Pure resolver that computes the primary external memory bank and any additional read-only banks
/// from an organization's <see cref="ExternalMemoryConfig"/> and <see cref="ExternalMemoryBankContext"/>.
/// </summary>
public static class ExternalMemoryBankResolver
{
    public static ResolvedExternalBanks Resolve(ExternalMemoryConfig config, ExternalMemoryBankContext ctx)
    {
        var isPrivate = ctx.IsPrivateChat ?? (ctx.PersonId is not null && ctx.RoomId is null);
        var normalizedAgentId = string.IsNullOrWhiteSpace(ctx.AgentId) ? null : ctx.AgentId.Trim();

        string defaultPrimary;
        string? targetKind = null;
        Guid? targetId = null;

        if (isPrivate && ctx.PersonId is { } personId)
        {
            targetKind = "private";
            targetId = personId;
            defaultPrimary = config.IsolatePrivateByAgent && normalizedAgentId is not null
                ? ExternalMemoryScopeKey.ForPrivateAgent(ctx.OrgId, personId, normalizedAgentId, config.BankPrefix)
                : ExternalMemoryScopeKey.ForPrivate(ctx.OrgId, personId, config.BankPrefix);
        }
        else if (!isPrivate && ctx.RoomId is { } roomId)
        {
            targetKind = "room";
            targetId = roomId;
            defaultPrimary = ExternalMemoryScopeKey.ForRoom(ctx.OrgId, roomId, config.BankPrefix);
        }
        else
        {
            defaultPrimary = HttpExternalMemoryProvider.ApplyBankPrefix(config.BankPrefix, ctx.ScopeKey);
        }

        if (targetKind is null || targetId is null || config.BankMappings is not { Count: > 0 })
            return new ResolvedExternalBanks(defaultPrimary, []);

        ExternalMemoryBankMapping? agentOverride = null;
        ExternalMemoryBankMapping? generalOverride = null;
        var readOnlyCandidates = new List<string>();

        foreach (var mapping in config.BankMappings)
        {
            if (string.IsNullOrWhiteSpace(mapping.BankId)) continue;
            if (!string.Equals(mapping.TargetKind, targetKind, StringComparison.OrdinalIgnoreCase)) continue;
            if (mapping.TargetId != targetId.Value) continue;

            var mappingAgent = string.IsNullOrWhiteSpace(mapping.AgentId) ? null : mapping.AgentId.Trim();
            if (mappingAgent is not null)
            {
                if (normalizedAgentId is null || !string.Equals(mappingAgent, normalizedAgentId, StringComparison.OrdinalIgnoreCase))
                    continue;
            }

            if (!mapping.ReadOnly)
            {
                if (mappingAgent is not null)
                    agentOverride ??= mapping;
                else
                    generalOverride ??= mapping;
            }
            else
            {
                readOnlyCandidates.Add(mapping.BankId.Trim());
            }
        }

        var primary = (agentOverride ?? generalOverride)?.BankId.Trim() ?? defaultPrimary;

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
}
