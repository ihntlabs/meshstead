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
        [account.NormalizedLabel, account.Endpoint, account.SmtpEndpoint ?? ""]);

    public async Task<IReadOnlyList<MailCalAccount>> ListAsync(OrgId org, PersonId owner, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var list = await q.Query<MailCalAccount>()
            .Where(a => a.OrgId == org.Value && a.Owner == owner.Value)
            .ToListAsync(ct);
        return [.. list.OrderBy(a => a.NormalizedLabel, StringComparer.Ordinal)];
    }

    public async Task<MailCalAccount?> FindAsync(OrgId org, PersonId owner, Guid accountId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var account = await q.LoadAsync<MailCalAccount>(accountId, ct);
        return account is not null && account.OrgId == org.Value && account.Owner == owner.Value ? account : null;
    }

    public async Task<MailCalAccount?> FindByLabelAsync(OrgId org, PersonId owner, string label, CancellationToken ct)
    {
        if (!MailCalRules.TryNormalizeLabel(label, out var normalized, out _)) return null;
        await using var q = store.QuerySession();
        return await q.Query<MailCalAccount>()
            .Where(a => a.OrgId == org.Value && a.Owner == owner.Value && a.NormalizedLabel == normalized)
            .SingleOrDefaultAsync(ct);
    }

    /// <summary>
    /// Resolves an account by optional <paramref name="selector"/> (either its UUID or normalized label), or picks the sole
    /// matching account supporting <paramref name="requireMail"/> / <paramref name="requireCalendar"/>.
    /// </summary>
    public async Task<(MailCalAccount? Account, string? Error)> ResolveAsync(
        OrgId org,
        PersonId owner,
        string? selector,
        bool requireMail,
        bool requireCalendar,
        CancellationToken ct)
    {
        var all = await ListAsync(org, owner, ct);
        var capable = all.Where(a => (!requireMail || a.SupportsMail) && (!requireCalendar || a.SupportsCalendar)).ToList();

        if (!string.IsNullOrWhiteSpace(selector))
        {
            var trimmed = selector.Trim();
            MailCalAccount? match = Guid.TryParse(trimmed, out var id)
                ? all.FirstOrDefault(a => a.Id == id)
                : all.FirstOrDefault(a => string.Equals(a.NormalizedLabel, trimmed.ToLowerInvariant(), StringComparison.Ordinal));
            if (match is null)
                return (null, $"No connected mail/calendar account matched '{trimmed}'. Connect it in Settings > Mail & Calendar.");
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
            return (null, $"You haven't connected a {what} account. Connect one in Settings > Mail & Calendar.");
        }

        if (capable.Count > 1)
        {
            var labels = string.Join(", ", capable.Select(a => $"\"{a.Label}\""));
            return (null, $"You have multiple accounts ({labels}). Specify which account to use.");
        }

        return (capable[0], null);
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
        DateTimeOffset now)
    {
        if (!key.Present) throw new InvalidOperationException("There is no secrets key, so no mail/calendar account can be stored.");
        if (!MailCalRules.TryNormalizeLabel(label, out var normalized, out var labelErr))
            throw new ArgumentException(labelErr, nameof(label));
        ArgumentException.ThrowIfNullOrWhiteSpace(accountAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);
        ArgumentNullException.ThrowIfNull(payload);
        if (!payload.HasAnyCredential())
            throw new ArgumentException("At least one credential (password, bearer token, or refresh token) is required.", nameof(payload));

        var (supportsMail, supportsCal) = MailCalRules.CapabilitiesFor(kind);
        var account = new MailCalAccount
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            OrgId = org.Value,
            Owner = owner.Value,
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
