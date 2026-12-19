using Marten;
using Meshstead.BrowserProfiles;
using Meshstead.Connections;
using Wolverine.Marten;

namespace Meshstead.Tools.BrowserProfiles;

/// <summary>Prepared atomic write pairing a <see cref="BrowserProfile"/> metadata doc with its sealed <see cref="SecretBlob"/>.</summary>
public sealed record PreparedBrowserProfileUpsert(
    BrowserProfile Profile,
    SecretBlob Blob,
    BrowserProfile? Earlier)
{
    public IMartenOp ToOp() => new UpsertOp(Profile, Blob, Earlier);

    private sealed class UpsertOp(BrowserProfile profile, SecretBlob blob, BrowserProfile? earlier) : IMartenOp
    {
        public void Execute(IDocumentSession session)
        {
            session.Insert(blob);
            if (earlier is not null)
            {
                session.Delete<SecretBlob>(earlier.SecretBlobId);
                session.Update(profile);
            }
            else
            {
                session.Insert(profile);
            }
        }
    }
}

public sealed class BrowserProfileRaceException(Exception inner)
    : Exception("A browser profile for this scope was saved at the same moment.", inner);

/// <summary>
/// Sole reader and writer of <see cref="BrowserProfile"/> documents in Marten (<c>ReadPathTests</c>).
/// Stores metadata only; Playwright <c>storageState</c> JSON is AES-256-GCM sealed inside a paired
/// <see cref="SecretBlob"/> bound via <see cref="BindOf"/> so blobs cannot be moved across orgs, owners,
/// agents, or between personal and job scopes.
/// </summary>
public sealed class BrowserProfileStore(IDocumentStore store, SecretKey key)
{
    public const string UniqueIndex = "mt_doc_browserprofile_idx_scope";

    public static SecretBinding BindOf(BrowserProfile p) =>
        new(
            Org: p.OrgId,
            Owner: p.Owner,
            ConnectionId: p.Id,
            Kind: $"browser-profile:{(p.ScopeKind == BrowserProfileScopeKind.Job ? "job" : "personal")}",
            Account: p.ScopeKey,
            Origins: p.AgentId is not null ? [$"agent:{p.AgentId}"] : []);

    public async Task<BrowserProfile?> FindByScopeAsync(IQuerySession q, BrowserProfileScope scope, CancellationToken ct)
    {
        var scopeKey = scope.ScopeKey;
        return await q.Query<BrowserProfile>()
            .Where(p => p.OrgId == scope.OrgId && p.Owner == scope.Owner && p.ScopeKey == scopeKey)
            .SingleOrDefaultAsync(ct);
    }

    public async Task<BrowserProfile?> FindByScopeAsync(BrowserProfileScope scope, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await FindByScopeAsync(q, scope, ct);
    }

    public async Task<BrowserProfile?> FindOwnedAsync(IQuerySession q, Guid orgId, Guid owner, Guid profileId, CancellationToken ct)
    {
        var found = await q.LoadAsync<BrowserProfile>(profileId, ct);
        return found is not null && found.OrgId == orgId && found.Owner == owner ? found : null;
    }

    public async Task<IReadOnlyList<BrowserProfile>> ListForOwnerAsync(IQuerySession q, Guid orgId, Guid owner, CancellationToken ct)
    {
        var list = await q.Query<BrowserProfile>()
            .Where(p => p.OrgId == orgId && p.Owner == owner)
            .ToListAsync(ct);
        return [.. list.OrderByDescending(p => p.UpdatedAt).ThenBy(p => p.Id)];
    }

    public async Task<BrowserProfile?> FindForJobAsync(IQuerySession q, Guid orgId, Guid owner, Guid jobId, CancellationToken ct)
    {
        var scopeKey = $"j:{jobId:N}";
        return await q.Query<BrowserProfile>()
            .Where(p => p.OrgId == orgId && p.Owner == owner && p.ScopeKey == scopeKey)
            .SingleOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<BrowserProfile>> ListForAgentAsync(IQuerySession q, Guid orgId, string agentId, CancellationToken ct)
    {
        var list = await q.Query<BrowserProfile>()
            .Where(p => p.OrgId == orgId && p.AgentId == agentId)
            .ToListAsync(ct);
        return [.. list.OrderBy(p => p.Id)];
    }

    public async Task<string?> OpenStateAsync(IQuerySession q, BrowserProfile profile, CancellationToken ct)
    {
        if (!key.Present) return null;
        var blob = await q.LoadAsync<SecretBlob>(profile.SecretBlobId, ct);
        if (blob is null) return null;
        return SecretBox.TryOpen(blob.ToSealed(), BindOf(profile), key, out var plain) ? plain : null;
    }

    public async Task<string?> OpenStateAsync(BrowserProfile profile, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await OpenStateAsync(q, profile, ct);
    }

    public PreparedBrowserProfileUpsert PrepareUpsert(
        BrowserProfileScope scope,
        BrowserProfile? earlier,
        string storageStateJson,
        IReadOnlyList<string> domains,
        int cookieCount,
        int originCount,
        DateTimeOffset now)
    {
        if (!key.Present)
            throw new InvalidOperationException("There is no secrets key configured, so no browser profile can be sealed.");
        ArgumentNullException.ThrowIfNull(storageStateJson);

        var normalizedDomains = domains
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim().TrimStart('.').ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(d => d, StringComparer.Ordinal)
            .Take(BrowserProfileLimits.MaxDomains)
            .ToList();

        var profile = new BrowserProfile
        {
            Id = earlier?.Id ?? Guid.NewGuid(),
            OrgId = scope.OrgId,
            Owner = scope.Owner,
            ScopeKind = scope.ScopeKind,
            ScopeKey = scope.ScopeKey,
            AgentId = scope.AgentId,
            JobId = scope.ScopeKind == BrowserProfileScopeKind.Job ? scope.JobId : null,
            SecretBlobId = Guid.NewGuid(),
            Domains = normalizedDomains,
            CookieCount = Math.Max(0, cookieCount),
            OriginCount = Math.Max(0, originCount),
            CreatedAt = earlier?.CreatedAt ?? now,
            UpdatedAt = now,
            LastUsedAt = now,
            Version = earlier?.Version ?? Guid.Empty,
        };

        var sealedState = SecretBox.Seal(storageStateJson, BindOf(profile), key);
        var blob = new SecretBlob
        {
            Id = profile.SecretBlobId,
            OrgId = profile.OrgId,
            Owner = profile.Owner,
            CreatedAt = now,
            WrapNonce = sealedState.WrapNonce,
            WrappedDek = sealedState.WrappedDek,
            PayloadNonce = sealedState.PayloadNonce,
            Payload = sealedState.Payload,
        };

        return new PreparedBrowserProfileUpsert(profile, blob, earlier);
    }

    /// <summary>
    /// Commits a prepared upsert inside a manual <see cref="IDocumentStore.LightweightSession"/>.
    /// Intended strictly for tool-side saves inside <c>BrowserTool.InvokeAsync</c> (outside Wolverine HTTP transactions).
    /// </summary>
    public async Task<BrowserProfile> SavePreparedAsync(PreparedBrowserProfileUpsert prepared, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        prepared.ToOp().Execute(session);
        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception e) when (StoreRaces.IsUniqueViolationOn(e, UniqueIndex))
        {
            throw new BrowserProfileRaceException(e);
        }

        return prepared.Profile;
    }

    /// <summary>Deletes a saved profile by scope inside a manual session (tool-side <c>clear_profile</c>).</summary>
    public async Task<BrowserProfile?> DeleteByScopeAsync(BrowserProfileScope scope, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var existing = await FindByScopeAsync(session, scope, ct);
        if (existing is null) return null;
        RemoveOp(existing).Execute(session);
        await session.SaveChangesAsync(ct);
        return existing;
    }

    /// <summary>Returns an atomic <see cref="IMartenOp"/> deleting both the profile metadata document and its sealed blob.</summary>
    public static IMartenOp RemoveOp(BrowserProfile profile) => new RemovalOp(profile.Id, profile.SecretBlobId);

    public static IReadOnlyList<IMartenOp> RemoveOps(IEnumerable<BrowserProfile> profiles) =>
        [.. profiles.Select(RemoveOp)];

    private sealed class RemovalOp(Guid profileId, Guid blobId) : IMartenOp
    {
        public void Execute(IDocumentSession session)
        {
            session.Delete<BrowserProfile>(profileId);
            session.Delete<SecretBlob>(blobId);
        }
    }
}
