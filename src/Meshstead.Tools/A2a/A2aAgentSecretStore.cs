using System.Security.Cryptography;
using System.Text;
using Marten;
using Meshstead.Agents;
using Meshstead.Connections;

namespace Meshstead.Tools.A2a;

/// <summary>
/// Sole reader and writer of <see cref="SecretBlob"/> documents for HTTP A2A v1.0 peer agents
/// (to be registered in <c>ReadPathTests</c> alongside the other secret-bearing stores).
/// Auth tokens are sealed via <see cref="SecretBox"/> with deterministic binding AAD.
/// </summary>
public sealed class A2aAgentSecretStore(IDocumentStore store, SecretKey key) : IA2aAgentSecretReader
{
    public const string BindingKind = "a2a-agent-auth";

    /// <summary>Deterministic RFC-4122-shaped identifier binding an A2A secret to its <c>(orgId, agentId)</c>.</summary>
    public static Guid DeterministicGuid(Guid orgId, string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"meshstead:{BindingKind}:{orgId:N}:{agentId}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>Returns the canonical <c>scheme://host:port</c> origin string used in <see cref="SecretBinding"/> AAD.</summary>
    public static string CanonicalOrigin(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("A2A URL must be an absolute http or https URL.", nameof(url));
        }

        var normalizedHost = GuardedConnector.NormaliseHost(uri.IdnHost) ?? uri.Host.ToLowerInvariant();
        var hostPart = normalizedHost.Contains(':', StringComparison.Ordinal) ? $"[{normalizedHost}]" : normalizedHost;
        return $"{uri.Scheme.ToLowerInvariant()}://{hostPart}:{uri.Port}";
    }

    public static SecretBinding BindOf(Guid orgId, string agentId, string canonicalOrigin) =>
        new(orgId, Guid.Empty, DeterministicGuid(orgId, agentId), BindingKind, agentId, [canonicalOrigin]);

    public static SecretBinding BindOf(AgentDefinition agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (agent.A2a is null)
            throw new InvalidOperationException($"Agent '{agent.Id}' has no A2A configuration.");
        return BindOf(agent.OrgId, agent.Id, CanonicalOrigin(agent.A2a.BaseUrl));
    }

    /// <summary>
    /// Seals <paramref name="token"/> in a <see cref="SecretBlob"/> bound to <c>(orgId, agentId, canonicalOrigin)</c>
    /// and returns the blob id. Reuses <paramref name="existingBlobId"/> when provided.
    /// </summary>
    public async Task<Guid> SaveAuthTokenAsync(
        Guid orgId,
        string agentId,
        string baseUrl,
        string token,
        Guid? existingBlobId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (!key.Present)
            throw new InvalidOperationException("Cannot store A2A auth token: the secrets key is not configured.");

        var origin = CanonicalOrigin(baseUrl);
        var sealedSecret = SecretBox.Seal(token, BindOf(orgId, agentId, origin), key);
        var blobId = existingBlobId is { } id && id != Guid.Empty ? id : Guid.NewGuid();

        var blob = new SecretBlob
        {
            Id = blobId,
            OrgId = orgId,
            Owner = Guid.Empty,
            WrapNonce = sealedSecret.WrapNonce,
            WrappedDek = sealedSecret.WrappedDek,
            PayloadNonce = sealedSecret.PayloadNonce,
            Payload = sealedSecret.Payload,
            CreatedAt = now,
        };

        await using var session = store.LightweightSession();
        session.Store(blob);
        await session.SaveChangesAsync(ct);
        return blobId;
    }

    /// <summary>Opens an A2A peer's sealed auth token, returning null when absent, unreadable, or bound to a different origin/agent.</summary>
    public async Task<string?> OpenAuthTokenAsync(
        Guid orgId,
        string agentId,
        string baseUrl,
        Guid blobId,
        CancellationToken ct)
    {
        if (!key.Present || blobId == Guid.Empty)
            return null;

        string origin;
        try
        {
            origin = CanonicalOrigin(baseUrl);
        }
        catch (ArgumentException)
        {
            return null;
        }

        await using var q = store.QuerySession();
        var blob = await q.LoadAsync<SecretBlob>(blobId, ct);
        if (blob is null || blob.OrgId != orgId || blob.Owner != Guid.Empty)
            return null;

        return SecretBox.TryOpen(blob.ToSealed(), BindOf(orgId, agentId, origin), key, out var secret)
            ? secret
            : null;
    }

    /// <inheritdoc />
    public Task<string?> OpenAuthTokenAsync(AgentDefinition agent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(agent);
        if (agent.Runtime != AgentRuntimeKind.ExternalA2a || agent.A2a is not { SecretBlobId: { } blobId })
            return Task.FromResult<string?>(null);

        return OpenAuthTokenAsync(agent.OrgId, agent.Id, agent.A2a.BaseUrl, blobId, ct);
    }

    /// <summary>Deletes an org-owned A2A <see cref="SecretBlob"/> if present.</summary>
    public async Task DeleteAuthTokenAsync(Guid orgId, Guid blobId, CancellationToken ct)
    {
        if (blobId == Guid.Empty) return;
        await using var session = store.LightweightSession();
        var blob = await session.LoadAsync<SecretBlob>(blobId, ct);
        if (blob is null || blob.OrgId != orgId || blob.Owner != Guid.Empty)
            return;
        session.Delete(blob);
        await session.SaveChangesAsync(ct);
    }

    /// <summary>Lists all currently readable A2A peer auth tokens for <c>IKnownSecrets</c> scrubbing.</summary>
    public async Task<IReadOnlyList<string>> AllSecretsAsync(CancellationToken ct)
    {
        if (!key.Present) return [];

        await using var q = store.QuerySession();
        var agents = await q.Query<AgentDefinition>()
            .Where(a => a.Runtime == AgentRuntimeKind.ExternalA2a && a.A2a != null && a.A2a.SecretBlobId != null)
            .ToListAsync(ct);
        if (agents.Count == 0) return [];

        var results = new List<string>(agents.Count);
        foreach (var agent in agents)
        {
            if (agent.A2a?.SecretBlobId is not { } blobId) continue;
            var blob = await q.LoadAsync<SecretBlob>(blobId, ct);
            if (blob is null || blob.OrgId != agent.OrgId || blob.Owner != Guid.Empty) continue;

            string origin;
            try
            {
                origin = CanonicalOrigin(agent.A2a.BaseUrl);
            }
            catch (ArgumentException)
            {
                continue;
            }

            if (SecretBox.TryOpen(blob.ToSealed(), BindOf(agent.OrgId, agent.Id, origin), key, out var secret)
                && !string.IsNullOrEmpty(secret))
            {
                results.Add(secret);
            }
        }
        return results;
    }
}
