using System.Text.Json;
using Marten;
using Meshstead.MailCalendar;
using Meshstead.MailCalendar.Providers;
using Meshstead.Mcp;
using Meshstead.Messages;
using Meshstead.Tools.Mcp;
using Wolverine.Marten;

namespace Meshstead.Connections;

/// <summary>
/// A sealed <see cref="PendingOAuthRevocation"/> and its <see cref="SecretBlob"/> ready to commit atomically
/// alongside the disconnect, deletion, deactivation, or account erasure that triggered it.
/// </summary>
public sealed record PreparedOAuthRevocation(PendingOAuthRevocation Record, SecretBlob Blob)
{
    public IMartenOp ToOp() => new InsertRevocationOp(Record, Blob);

    public void Execute(IDocumentSession session)
    {
        session.Insert(Blob);
        session.Insert(Record);
    }

    public RevokeUpstreamOAuthGrant Message => new(Record.Id);

    private sealed class InsertRevocationOp(PendingOAuthRevocation record, SecretBlob blob) : IMartenOp
    {
        public void Execute(IDocumentSession session)
        {
            session.Insert(blob);
            session.Insert(record);
        }
    }
}

/// <summary>
/// Sole reader and writer of <see cref="PendingOAuthRevocation"/> and its sealed <see cref="SecretBlob"/>.
/// Sealed blobs always use <c>Owner = Guid.Empty</c> so <c>ErasePersonHandler</c>'s person-owned
/// <c>SecretBlob</c> backstop delete never strips in-flight upstream revocations.
/// </summary>
public sealed class OAuthRevocationStore(IDocumentStore store, SecretKey key)
{
    public PreparedOAuthRevocation? Prepare(
        OrgId org,
        string providerKind,
        OAuthRevocationProtocol protocol,
        string? revocationEndpoint,
        bool useGuardedTransport,
        PendingOAuthRevocationPayload payload,
        DateTimeOffset now)
    {
        if (!key.Present
            || string.IsNullOrWhiteSpace(revocationEndpoint)
            || (string.IsNullOrWhiteSpace(payload.RefreshToken) && string.IsNullOrWhiteSpace(payload.AccessToken)))
        {
            return null;
        }

        var record = new PendingOAuthRevocation
        {
            Id = Guid.NewGuid(),
            OrgId = org.Value,
            SecretBlobId = Guid.NewGuid(),
            ProviderKind = providerKind,
            Protocol = protocol,
            RevocationEndpoint = revocationEndpoint.Trim(),
            UseGuardedTransport = useGuardedTransport,
            CreatedAt = now,
        };

        var json = JsonSerializer.Serialize(payload);
        var sealedPayload = SecretBox.Seal(json, record.Bind(), key);
        var blob = new SecretBlob
        {
            Id = record.SecretBlobId,
            OrgId = record.OrgId,
            Owner = Guid.Empty,
            CreatedAt = now,
            WrapNonce = sealedPayload.WrapNonce,
            WrappedDek = sealedPayload.WrappedDek,
            PayloadNonce = sealedPayload.PayloadNonce,
            Payload = sealedPayload.Payload,
        };

        return new PreparedOAuthRevocation(record, blob);
    }

    public async Task<PendingOAuthRevocation?> FindAsync(Guid revocationId, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.LoadAsync<PendingOAuthRevocation>(revocationId, ct);
    }

    public async Task<PendingOAuthRevocationPayload?> OpenPayloadAsync(PendingOAuthRevocation record, CancellationToken ct)
    {
        if (!key.Present || record.SecretBlobId == Guid.Empty) return null;
        await using var q = store.QuerySession();
        var blob = await q.LoadAsync<SecretBlob>(record.SecretBlobId, ct);
        if (blob is null || !SecretBox.TryOpen(blob.ToSealed(), record.Bind(), key, out var json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<PendingOAuthRevocationPayload>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<PendingOAuthRevocation>> ListExpiredAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return await q.Query<PendingOAuthRevocation>()
            .Where(r => r.CreatedAt <= cutoff)
            .ToListAsync(ct);
    }

    public static IMartenOp DeleteOp(PendingOAuthRevocation record) =>
        new DeleteRevocationOp(record.Id, record.SecretBlobId);

    public static IEnumerable<IMartenOp> DeleteOps(IEnumerable<PendingOAuthRevocation> records)
    {
        foreach (var record in records)
            yield return DeleteOp(record);
    }

    public async Task<PreparedOAuthRevocation?> PrepareForMailCalAsync(
        MailCalAccount account,
        MailCalAccountStore mailCalStore,
        IOAuthAppCatalog catalog,
        DateTimeOffset now,
        CancellationToken ct,
        IReadOnlySet<Guid>? excludedAccountIds = null)
    {
        if (!key.Present || account.Kind != MailCalAccountKind.Google)
            return null;

        var exclude = excludedAccountIds is not null
            ? new HashSet<Guid>(excludedAccountIds) { account.Id }
            : [account.Id];
        var survivingAddresses = await mailCalStore.ListGoogleAddressesAsync(new OrgId(account.OrgId), exclude, ct);
        if (!string.IsNullOrWhiteSpace(account.AccountAddress)
            && survivingAddresses.Contains(account.AccountAddress.Trim()))
        {
            return null;
        }

        return await PrepareSingleGoogleMailCalAsync(account, mailCalStore, catalog, now, ct);
    }

    public async Task<IReadOnlyList<PreparedOAuthRevocation>> PrepareForMailCalAccountsAsync(
        IReadOnlyList<MailCalAccount> accounts,
        MailCalAccountStore mailCalStore,
        IOAuthAppCatalog catalog,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!key.Present || accounts.Count == 0)
            return [];

        var googleAccounts = accounts.Where(a => a.Kind == MailCalAccountKind.Google).ToList();
        if (googleAccounts.Count == 0)
            return [];

        var results = new List<PreparedOAuthRevocation>();
        foreach (var orgGroup in googleAccounts.GroupBy(a => a.OrgId))
        {
            var excludedIds = orgGroup.Select(a => a.Id).ToHashSet();
            var survivingAddresses = await mailCalStore.ListGoogleAddressesAsync(new OrgId(orgGroup.Key), excludedIds, ct);
            var stagedAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var account in orgGroup)
            {
                var address = account.AccountAddress?.Trim() ?? "";
                if (!string.IsNullOrEmpty(address)
                    && (survivingAddresses.Contains(address) || stagedAddresses.Contains(address)))
                {
                    continue;
                }

                var prepared = await PrepareSingleGoogleMailCalAsync(account, mailCalStore, catalog, now, ct);
                if (prepared is null)
                    continue;

                results.Add(prepared);
                if (!string.IsNullOrEmpty(address))
                    stagedAddresses.Add(address);
            }
        }

        return results;
    }

    private async Task<PreparedOAuthRevocation?> PrepareSingleGoogleMailCalAsync(
        MailCalAccount account,
        MailCalAccountStore mailCalStore,
        IOAuthAppCatalog catalog,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var secret = await mailCalStore.OpenSecretAsync(account, ct);
        if (secret is null)
            return null;

        var hasCatalogEntry = catalog.TryGet(GoogleMailCalOAuth.ProviderId, out var descriptor) && descriptor is not null;
        var endpoint = hasCatalogEntry && !string.IsNullOrWhiteSpace(descriptor!.RevocationEndpoint)
            ? descriptor.RevocationEndpoint
            : GoogleMailCalOAuth.Descriptor.RevocationEndpoint;
        var protocol = hasCatalogEntry
            ? descriptor!.RevocationProtocol
            : GoogleMailCalOAuth.Descriptor.RevocationProtocol;

        return Prepare(
            new OrgId(account.OrgId),
            GoogleMailCalOAuth.ProviderId,
            protocol,
            endpoint,
            useGuardedTransport: false,
            new PendingOAuthRevocationPayload(
                RefreshToken: secret.RefreshToken,
                AccessToken: secret.BearerToken),
            now);
    }

    public async Task<PreparedOAuthRevocation?> PrepareForConnectionAsync(
        Connection connection,
        ConnectionStore connectionStore,
        IEnumerable<IConnectionKind> kinds,
        IOAuthClientResolver oauthClients,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!key.Present)
            return null;

        var oauthKind = kinds
            .OfType<IOAuthConnectionKind>()
            .FirstOrDefault(k => string.Equals(k.Id, connection.Kind, StringComparison.OrdinalIgnoreCase));
        if (oauthKind is null || string.IsNullOrWhiteSpace(oauthKind.OAuth.RevocationEndpoint))
            return null;

        var accessToken = await connectionStore.SecretOfAsync(connection, ct);
        var refreshToken = await connectionStore.RefreshTokenOfAsync(connection, ct);

        if (oauthKind.OAuth.RevocationProtocol == OAuthRevocationProtocol.GitHubAppToken)
        {
            var isOAuthGrant = connection.ConnectedViaOAuth
                || connection.RefreshTokenBlobId is not null
                || (accessToken?.StartsWith("gho_", StringComparison.Ordinal) == true);
            if (!isOAuthGrant || string.IsNullOrEmpty(accessToken))
                return null;

            var client = await oauthClients.ResolveAsync(connection.OrgId, oauthKind.OAuth.Id, ct);
            if (client is null || string.IsNullOrWhiteSpace(client.ClientId) || string.IsNullOrWhiteSpace(client.ClientSecret))
                return null;

            var endpoint = oauthKind.OAuth.RevocationEndpoint.Replace(
                "{client_id}",
                Uri.EscapeDataString(client.ClientId),
                StringComparison.Ordinal);

            return Prepare(
                new OrgId(connection.OrgId),
                oauthKind.OAuth.Id,
                OAuthRevocationProtocol.GitHubAppToken,
                endpoint,
                useGuardedTransport: false,
                new PendingOAuthRevocationPayload(
                    RefreshToken: null,
                    AccessToken: accessToken,
                    ClientId: client.ClientId,
                    ClientSecret: client.ClientSecret),
                now);
        }

        if (!connection.ConnectedViaOAuth && connection.RefreshTokenBlobId is null)
            return null;

        var rfcClient = await oauthClients.ResolveAsync(connection.OrgId, oauthKind.OAuth.Id, ct);
        return Prepare(
            new OrgId(connection.OrgId),
            oauthKind.OAuth.Id,
            OAuthRevocationProtocol.Rfc7009,
            oauthKind.OAuth.RevocationEndpoint,
            useGuardedTransport: false,
            new PendingOAuthRevocationPayload(
                RefreshToken: refreshToken,
                AccessToken: accessToken,
                ClientId: rfcClient?.ClientId,
                ClientSecret: rfcClient?.ClientSecret),
            now);
    }

    public async Task<PreparedOAuthRevocation?> PrepareForMcpTokenAsync(
        McpOAuthToken token,
        McpServer server,
        McpOAuthTokenStore tokenStore,
        McpServerStore serverStore,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!key.Present
            || server.AuthKind != McpAuthKind.OAuth
            || string.IsNullOrWhiteSpace(server.OAuth?.RevocationEndpoint))
        {
            return null;
        }

        var payload = await tokenStore.OpenPayloadAsync(token, server, ct);
        if (payload is null)
            return null;

        var clientSecret = await serverStore.OpenOAuthClientSecretAsync(server, ct);
        return Prepare(
            new OrgId(token.OrgId),
            $"mcp:{server.Slug}",
            OAuthRevocationProtocol.Rfc7009,
            server.OAuth.RevocationEndpoint,
            useGuardedTransport: true,
            new PendingOAuthRevocationPayload(
                RefreshToken: payload.RefreshToken,
                AccessToken: payload.AccessToken,
                ClientId: server.OAuth.ClientId,
                ClientSecret: clientSecret),
            now);
    }

    public async Task<IReadOnlyList<PreparedOAuthRevocation>> PrepareForMcpTokensAsync(
        IReadOnlyList<McpOAuthToken> tokens,
        IReadOnlyDictionary<Guid, McpServer> serversById,
        McpOAuthTokenStore tokenStore,
        McpServerStore serverStore,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!key.Present || tokens.Count == 0)
            return [];

        var clientSecretCache = new Dictionary<Guid, string?>();
        var results = new List<PreparedOAuthRevocation>();

        foreach (var token in tokens)
        {
            if (!serversById.TryGetValue(token.ServerId, out var server)
                || server.AuthKind != McpAuthKind.OAuth
                || string.IsNullOrWhiteSpace(server.OAuth?.RevocationEndpoint))
            {
                continue;
            }

            var payload = await tokenStore.OpenPayloadAsync(token, server, ct);
            if (payload is null)
                continue;

            if (!clientSecretCache.TryGetValue(server.Id, out var clientSecret))
            {
                clientSecret = await serverStore.OpenOAuthClientSecretAsync(server, ct);
                clientSecretCache[server.Id] = clientSecret;
            }

            var prepared = Prepare(
                new OrgId(token.OrgId),
                $"mcp:{server.Slug}",
                OAuthRevocationProtocol.Rfc7009,
                server.OAuth.RevocationEndpoint,
                useGuardedTransport: true,
                new PendingOAuthRevocationPayload(
                    RefreshToken: payload.RefreshToken,
                    AccessToken: payload.AccessToken,
                    ClientId: server.OAuth.ClientId,
                    ClientSecret: clientSecret),
                now);
            if (prepared is not null)
                results.Add(prepared);
        }

        return results;
    }

    private sealed class DeleteRevocationOp(Guid revocationId, Guid secretBlobId) : IMartenOp
    {
        public void Execute(IDocumentSession session)
        {
            session.Delete<PendingOAuthRevocation>(revocationId);
            if (secretBlobId != Guid.Empty)
                session.Delete<SecretBlob>(secretBlobId);
        }
    }
}
