using Marten;
using Meshstead.Connections;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Marten;

namespace Meshstead.MailCalendar;

/// <summary>
/// The sole reader and writer of <see cref="MailCalAccount"/> and its sealed <see cref="SecretBlob"/>. Uses the same
/// <see cref="SecretKey"/> + <see cref="SecretBox"/> AES-256-GCM envelope as <see cref="ConnectionStore"/>.
/// </summary>
public sealed class MailCalAccountStore(IDocumentStore store, SecretKey key)
{
    public const string UniqueIndex = "mail_cal_account_org_owner_label";

    public static SecretBinding BindOf(MailCalAccount account) => new(
        account.OrgId,
        account.Owner,
        account.Id,
        $"mail-cal:{account.Kind}",
        account.AccountAddress,
        [account.NormalizedLabel, account.Endpoint, account.SmtpEndpoint ?? "", account.Scope.ToString(), account.AgentId ?? ""]);

    public async Task<IReadOnlyList<MailCalAccount>> ListAsync(OrgId org, PersonId owner, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var list = await q.Query<MailCalAccount>()
            .Where(a => a.OrgId == org.Value && a.Owner == owner.Value && a.Scope == MailCalAccountScope.Personal)
            .ToListAsync(ct);
        return [.. list.OrderBy(a => a.NormalizedLabel, StringComparer.Ordinal)];
    }

    public async Task<MailCalAccount?> FindAsync(OrgId org, PersonId owner, Guid accountId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var account = await q.LoadAsync<MailCalAccount>(accountId, ct);
        return account is not null
            && account.OrgId == org.Value
            && account.Owner == owner.Value
            && account.Scope == MailCalAccountScope.Personal
            ? account
            : null;
    }

    /// <summary>True when <paramref name="orgId"/> has at least one mail or calendar account.</summary>
    public static Task<bool> AnyInOrgAsync(IQuerySession session, Guid orgId, CancellationToken ct) =>
        session.Query<MailCalAccount>().AnyAsync(a => a.OrgId == orgId, ct);

    /// <summary>
    /// Case-insensitive set of Google <see cref="MailCalAccount.AccountAddress"/> values in <paramref name="org"/>
    /// belonging to accounts NOT in <paramref name="excludeAccountIds"/>. Used to guard Google's grant-wide
    /// <c>/revoke</c> endpoint against cancelling a surviving sibling account sharing the same Google identity.
    /// </summary>
    public async Task<HashSet<string>> ListGoogleAddressesAsync(
        OrgId org,
        IEnumerable<Guid> excludeAccountIds,
        CancellationToken ct)
    {
        var excluded = excludeAccountIds as HashSet<Guid> ?? [.. excludeAccountIds];
        await using var q = store.QuerySession();
        var googleAccounts = await q.Query<MailCalAccount>()
            .Where(a => a.OrgId == org.Value && a.Kind == MailCalAccountKind.Google)
            .ToListAsync(ct);

        var addresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in googleAccounts)
        {
            if (!excluded.Contains(account.Id) && !string.IsNullOrWhiteSpace(account.AccountAddress))
                addresses.Add(account.AccountAddress.Trim());
        }
        return addresses;
    }

    /// <summary>
    /// Case-insensitive counts of Google <see cref="MailCalAccount.AccountAddress"/> values across all scopes in
    /// <paramref name="org"/>, so list/view endpoints know when a Google account shares its grant with a sibling.
    /// </summary>
    public async Task<Dictionary<string, int>> ListGoogleAddressCountsAsync(OrgId org, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var googleAccounts = await q.Query<MailCalAccount>()
            .Where(a => a.OrgId == org.Value && a.Kind == MailCalAccountKind.Google)
            .ToListAsync(ct);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in googleAccounts)
        {
            if (string.IsNullOrWhiteSpace(account.AccountAddress)) continue;
            var addr = account.AccountAddress.Trim();
            counts[addr] = counts.TryGetValue(addr, out var n) ? n + 1 : 1;
        }
        return counts;
    }

    public async Task<IReadOnlyList<MailCalAccount>> ListSharedInOrgAsync(OrgId org, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var list = await q.Query<MailCalAccount>()
            .Where(a => a.OrgId == org.Value && a.Scope != MailCalAccountScope.Personal)
            .ToListAsync(ct);
        return [.. list
            .OrderBy(a => a.Scope)
            .ThenBy(a => a.AgentId ?? "", StringComparer.Ordinal)
            .ThenBy(a => a.NormalizedLabel, StringComparer.Ordinal)];
    }

    public async Task<MailCalAccount?> FindSharedAsync(OrgId org, Guid accountId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var account = await q.LoadAsync<MailCalAccount>(accountId, ct);
        return account is not null
            && account.OrgId == org.Value
            && account.Scope is MailCalAccountScope.Org or MailCalAccountScope.Agent
            ? account
            : null;
    }

    public async Task<MailCalAccount?> FindByScopeAndLabelAsync(
        OrgId org,
        MailCalAccountScope scope,
        PersonId? person,
        string? agentId,
        string label,
        CancellationToken ct)
    {
        if (!MailCalRules.TryNormalizeLabel(label, out var normalized, out _)) return null;
        var owner = MailCalRules.OwnerFor(scope, org, person, agentId);
        await using var q = store.QuerySession();
        return await q.Query<MailCalAccount>()
            .Where(a => a.OrgId == org.Value && a.Owner == owner && a.NormalizedLabel == normalized)
            .SingleOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<MailCalAccount>> ListEligibleAsync(
        OrgId org,
        PersonId speaker,
        AgentId agent,
        bool isPrivateRoom,
        bool speakerIsDirectPerson,
        CancellationToken ct)
    {
        var orgVal = org.Value;
        var speakerOwner = speaker.Value;
        var orgOwner = MailCalRules.OrgOwner;
        var agentOwner = MailCalRules.AgentOwnerId(org, agent);

        await using var q = store.QuerySession();
        var candidates = await q.Query<MailCalAccount>()
            .Where(a => a.OrgId == orgVal && (a.Owner == speakerOwner || a.Owner == orgOwner || a.Owner == agentOwner))
            .ToListAsync(ct);

        return [.. candidates
            .Where(a => a.Scope switch
            {
                MailCalAccountScope.Personal => a.Owner == speakerOwner
                    && (isPrivateRoom || (speakerIsDirectPerson && a.AllowInSharedRoomsWithApproval)),
                MailCalAccountScope.Org => a.Owner == orgOwner,
                MailCalAccountScope.Agent => a.Owner == agentOwner
                    && string.Equals(a.AgentId, agent.Value, StringComparison.OrdinalIgnoreCase),
                _ => false,
            })
            .OrderBy(a => a.Scope)
            .ThenBy(a => a.NormalizedLabel, StringComparer.Ordinal)];
    }

    public async Task<(MailCalAccount? Account, string? Error)> ResolveEligibleAsync(
        OrgId org,
        PersonId speaker,
        AgentId agent,
        bool isPrivateRoom,
        bool speakerIsDirectPerson,
        string? selector,
        bool requireMail,
        bool requireCalendar,
        CancellationToken ct)
    {
        var all = await ListEligibleAsync(org, speaker, agent, isPrivateRoom, speakerIsDirectPerson, ct);
        var capable = all.Where(a => (!requireMail || a.SupportsMail) && (!requireCalendar || a.SupportsCalendar)).ToList();

        if (!string.IsNullOrWhiteSpace(selector))
        {
            var trimmed = selector.Trim();
            MailCalAccount? match = null;
            if (Guid.TryParse(trimmed, out var id))
            {
                match = all.FirstOrDefault(a => a.Id == id);
            }
            else
            {
                var lower = trimmed.ToLowerInvariant();
                var qualified = all.Where(a => string.Equals(MailCalRules.QualifiedLabel(a), lower, StringComparison.Ordinal)).ToList();
                if (qualified.Count == 1)
                {
                    match = qualified[0];
                }
                else
                {
                    var byLabel = all.Where(a => string.Equals(a.NormalizedLabel, lower, StringComparison.Ordinal)).ToList();
                    if (byLabel.Count == 1)
                    {
                        match = byLabel[0];
                    }
                    else if (byLabel.Count > 1)
                    {
                        var options = string.Join(", ", byLabel.Select(a => $"\"{MailCalRules.QualifiedLabel(a)}\""));
                        return (null, $"Multiple accounts match '{trimmed}' ({options}). Specify one of those qualified labels.");
                    }
                }
            }

            if (match is null)
            {
                return (null, isPrivateRoom
                    ? $"No connected mail/calendar account matched '{trimmed}'. Connect it in Settings > Mail & Calendar."
                    : $"No mail/calendar account usable in this room matched '{trimmed}'.");
            }
            if (requireMail && !match.SupportsMail)
                return (null, $"Account '{match.Label}' does not support mail.");
            if (requireCalendar && !match.SupportsCalendar)
                return (null, $"Account '{match.Label}' does not support calendar.");
            return (match, null);
        }

        if (capable.Count == 0)
        {
            var what = (requireMail, requireCalendar) switch
            {
                (true, true) => "mail and calendar",
                (true, false) => "mail",
                (false, true) => "calendar",
                _ => "mail or calendar",
            };
            return (null, isPrivateRoom
                ? $"You haven't connected a {what} account. Connect one in Settings > Mail & Calendar."
                : $"No {what} account is available in this shared room. Your personal accounts can only be accessed in a private chat unless you enable shared-room access (with approval) in Settings > Mail & Calendar.");
        }

        if (capable.Count > 1)
        {
            var labels = string.Join(", ", capable.Select(a => $"\"{MailCalRules.QualifiedLabel(a)}\""));
            return (null, $"Multiple accounts are available ({labels}). Specify which account to use.");
        }

        return (capable[0], null);
    }

    public async Task<MailCalAccount?> FindForJobAsync(
        OrgId org,
        PersonId owner,
        string agentId,
        bool isSharedRoom,
        Guid accountId,
        CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var account = await q.LoadAsync<MailCalAccount>(accountId, ct);
        if (account is null || account.OrgId != org.Value) return null;
        var allowed = account.Scope switch
        {
            MailCalAccountScope.Personal => !isSharedRoom && account.Owner == owner.Value,
            MailCalAccountScope.Org => true,
            MailCalAccountScope.Agent => string.Equals(account.AgentId, agentId, StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
        return allowed ? account : null;
    }

    public sealed record PreparedUpsert(MailCalAccount Account, SecretBlob Blob, Guid? DeleteOldBlobId, MailCalAccount? Existing)
    {
        public IMartenOp ToOp() => new UpsertOp(this);

        public void Execute(IDocumentSession session)
        {
            if (Existing is not null) session.Delete(Existing);
            if (DeleteOldBlobId is { } oldBlobId) session.Delete<SecretBlob>(oldBlobId);
            session.Insert(Blob);
            session.Insert(Account);
        }
    }

    private sealed class UpsertOp(PreparedUpsert prepared) : IMartenOp
    {
        public void Execute(IDocumentSession session) => prepared.Execute(session);
    }

    private sealed class DeleteAccountOp(Guid accountId, Guid blobId) : IMartenOp
    {
        public void Execute(IDocumentSession session)
        {
            session.Delete<MailCalAccount>(accountId);
            session.Delete<SecretBlob>(blobId);
        }
    }

    public static IMartenOp DeleteOp(MailCalAccount account) => new DeleteAccountOp(account.Id, account.SecretBlobId);

    public PreparedUpsert PrepareUpsert(
        OrgId org,
        PersonId owner,
        string label,
        MailCalAccountKind kind,
        string accountAddress,
        string endpoint,
        bool useTls,
        string? smtpEndpoint,
        bool smtpUseTls,
        string? defaultCalendarId,
        MailCalSecretPayload payload,
        MailCalAccount? existing,
        DateTimeOffset now,
        MailCalAccountScope scope = MailCalAccountScope.Personal,
        string? agentId = null,
        bool allowInSharedRoomsWithApproval = false,
        MailAccessMode mailAccessMode = MailAccessMode.Full,
        bool? supportsMailOverride = null,
        bool? supportsCalendarOverride = null)
    {
        if (!key.Present) throw new InvalidOperationException("There is no secrets key, so no mail/calendar account can be stored.");
        if (!MailCalRules.TryNormalizeLabel(label, out var normalized, out var labelErr))
            throw new ArgumentException(labelErr, nameof(label));
        ArgumentException.ThrowIfNullOrWhiteSpace(accountAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        ArgumentNullException.ThrowIfNull(payload);
        if (!payload.HasAnyCredential())
            throw new ArgumentException("At least one credential (password, bearer token, or refresh token) is required.", nameof(payload));

        var normalizedAgent = scope == MailCalAccountScope.Agent
            ? (string.IsNullOrWhiteSpace(agentId) ? throw new ArgumentException("An agent id is required for agent-scoped accounts.", nameof(agentId)) : agentId.Trim().ToLowerInvariant())
            : null;
        var resolvedOwner = MailCalRules.OwnerFor(scope, org, scope == MailCalAccountScope.Personal ? owner : null, normalizedAgent);

        var (capMail, capCal) = MailCalRules.CapabilitiesFor(kind);
        var supportsMail = capMail && (supportsMailOverride ?? true);
        var supportsCal = capCal && (supportsCalendarOverride ?? true);
        var account = new MailCalAccount
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            OrgId = org.Value,
            Owner = resolvedOwner,
            Scope = scope,
            AgentId = normalizedAgent,
            AllowInSharedRoomsWithApproval = scope == MailCalAccountScope.Personal && allowInSharedRoomsWithApproval,
            Label = label.Trim(),
            NormalizedLabel = normalized,
            Kind = kind,
            AccountAddress = accountAddress.Trim(),
            Endpoint = endpoint.Trim(),
            UseTls = useTls,
            SmtpEndpoint = string.IsNullOrWhiteSpace(smtpEndpoint) ? null : smtpEndpoint.Trim(),
            SmtpUseTls = smtpUseTls,
            DefaultCalendarId = string.IsNullOrWhiteSpace(defaultCalendarId) ? null : defaultCalendarId.Trim(),
            SupportsMail = supportsMail,
            SupportsCalendar = supportsCal,
            MailAccessMode = supportsMail ? mailAccessMode : MailAccessMode.Full,
            SecretBlobId = Guid.NewGuid(),
            ConnectedAt = existing?.ConnectedAt ?? now,
            UpdatedAt = now,
        };

        var sealedSecret = SecretBox.Seal(payload.Serialize(), BindOf(account), key);
        var blob = new SecretBlob
        {
            Id = account.SecretBlobId,
            OrgId = account.OrgId,
            Owner = account.Owner,
            CreatedAt = now,
            WrapNonce = sealedSecret.WrapNonce,
            WrappedDek = sealedSecret.WrappedDek,
            PayloadNonce = sealedSecret.PayloadNonce,
            Payload = sealedSecret.Payload,
        };

        return new PreparedUpsert(account, blob, existing?.SecretBlobId, existing);
    }

    public async Task<MailCalAccount> SaveAsync(
        OrgId org,
        PersonId owner,
        string label,
        MailCalAccountKind kind,
        string accountAddress,
        string endpoint,
        bool useTls,
        string? smtpEndpoint,
        bool smtpUseTls,
        string? defaultCalendarId,
        MailCalSecretPayload payload,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!MailCalRules.TryNormalizeLabel(label, out var normalized, out var labelErr))
            throw new ArgumentException(labelErr, nameof(label));

        await using var session = store.LightweightSession();
        var existing = await session.Query<MailCalAccount>()
            .Where(a => a.OrgId == org.Value && a.Owner == owner.Value && a.NormalizedLabel == normalized)
            .SingleOrDefaultAsync(ct);

        var prepared = PrepareUpsert(
            org, owner, label, kind, accountAddress, endpoint, useTls, smtpEndpoint, smtpUseTls, defaultCalendarId, payload, existing, now);
        prepared.Execute(session);
        await session.SaveChangesAsync(ct);
        return prepared.Account;
    }

    public async Task<MailCalSecretPayload?> OpenSecretAsync(MailCalAccount account, CancellationToken ct)
    {
        if (!key.Present) return null;
        await using var q = store.QuerySession();
        var blob = await q.LoadAsync<SecretBlob>(account.SecretBlobId, ct);
        if (blob is null || !SecretBox.TryOpen(blob.ToSealed(), BindOf(account), key, out var json))
            return null;
        return MailCalSecretPayload.TryDeserialize(json);
    }

    /// <summary>Updates the sealed secret payload (e.g. refreshed OAuth2 access token) without changing account metadata.</summary>
    public async Task UpdateSecretAsync(MailCalAccount account, MailCalSecretPayload updated, DateTimeOffset now, CancellationToken ct)
    {
        if (!key.Present) return;
        await using var session = store.LightweightSession();
        var current = await session.LoadAsync<MailCalAccount>(account.Id, ct);
        if (current is null || current.OrgId != account.OrgId || current.Owner != account.Owner) return;

        var oldBlobId = current.SecretBlobId;
        var newBlobId = Guid.NewGuid();
        current.SecretBlobId = newBlobId;
        current.UpdatedAt = now;

        var sealedSecret = SecretBox.Seal(updated.Serialize(), BindOf(current), key);
        var blob = new SecretBlob
        {
            Id = newBlobId,
            OrgId = current.OrgId,
            Owner = current.Owner,
            CreatedAt = now,
            WrapNonce = sealedSecret.WrapNonce,
            WrappedDek = sealedSecret.WrappedDek,
            PayloadNonce = sealedSecret.PayloadNonce,
            Payload = sealedSecret.Payload,
        };

        session.Delete<SecretBlob>(oldBlobId);
        session.Insert(blob);
        session.Store(current);
        await session.SaveChangesAsync(ct);

        account.SecretBlobId = newBlobId;
        account.UpdatedAt = now;
    }

    public static IEnumerable<IMartenOp> RemoveOps(IEnumerable<MailCalAccount> accounts)
    {
        foreach (var account in accounts)
        {
            yield return MartenOps.Delete<MailCalAccount>(account.Id);
            if (account.SecretBlobId != Guid.Empty)
                yield return MartenOps.Delete<SecretBlob>(account.SecretBlobId);
        }
    }

    public async Task<bool> RemoveAsync(OrgId org, PersonId owner, Guid accountId, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var existing = await session.LoadAsync<MailCalAccount>(accountId, ct);
        if (existing is null || existing.OrgId != org.Value || existing.Owner != owner.Value) return false;
        DeleteOp(existing).Execute(session);
        await session.SaveChangesAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<string>> AllSecretStringsAsync(CancellationToken ct)
    {
        if (!key.Present) return [];
        await using var q = store.QuerySession();
        var accounts = await q.Query<MailCalAccount>().ToListAsync(ct);
        if (accounts.Count == 0) return [];
        var blobs = (await q.LoadManyAsync<SecretBlob>(ct, accounts.Select(a => a.SecretBlobId).Distinct().ToList()))
            .ToDictionary(b => b.Id);
        var result = new List<string>();
        foreach (var account in accounts)
        {
            if (blobs.TryGetValue(account.SecretBlobId, out var blob)
                && SecretBox.TryOpen(blob.ToSealed(), BindOf(account), key, out var json)
                && MailCalSecretPayload.TryDeserialize(json) is { } payload)
            {
                result.AddRange(payload.SecretValues());
            }
        }
        return result;
    }
}

/// <summary>Exposes all sealed mail/calendar credentials to <see cref="IKnownSecrets"/> so outputs and URLs never leak them.</summary>
public sealed class MailCalKnownSecrets(IServiceScopeFactory scopes) : IKnownSecrets
{
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<MailCalAccountStore>().AllSecretStringsAsync(ct);
    }
}

/// <summary>Reports which mail and calendar accounts are eligible for the current turn.</summary>
public sealed class MailCalCapabilityProbe(MailCalAccountStore store) : IMailCalCapabilityProbe
{
    public async Task<MailCalAvailability> ForTurnAsync(TurnContext ctx, CancellationToken ct)
    {
        var isPrivate = MailCalAccess.IsOwnPrivateTurn(ctx);
        var isDirectPerson = MailCalAccess.IsDirectPersonTurn(ctx);
        var eligible = await store.ListEligibleAsync(ctx.Org, ctx.Speaker, ctx.Agent, isPrivate, isDirectPerson, ct);
        if (eligible.Count == 0) return MailCalAvailability.None;

        var summaries = eligible
            .Select(a =>
            {
                var needsApproval = !isPrivate && a.Scope == MailCalAccountScope.Personal;
                return new MailCalAccountSummary(
                    a.Label,
                    a.Scope,
                    a.AgentId,
                    needsApproval ? null : a.AccountAddress,
                    a.SupportsMail,
                    a.SupportsCalendar,
                    needsApproval,
                    a.MailAccessMode);
            })
            .ToList();

        return new MailCalAvailability(
            eligible.Any(a => a.SupportsMail),
            eligible.Any(a => a.SupportsCalendar),
            summaries);
    }
}
