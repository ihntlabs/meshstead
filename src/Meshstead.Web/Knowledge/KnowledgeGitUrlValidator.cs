using System.Net;
using Marten;
using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.Web.Knowledge;

/// <summary>Dispatches <see cref="EmbedKnowledgeDocument"/> messages through Wolverine (atomically via <see cref="IMartenOutbox"/> when given a session).</summary>
public sealed class WolverineKnowledgeEmbeddingDispatcher(IMartenOutbox outbox, IMessageBus bus) : IKnowledgeEmbeddingDispatcher
{
    public ValueTask DispatchEmbedAsync(Guid orgId, Guid collectionId, Guid documentId, string contentHash, CancellationToken ct) =>
        bus.PublishAsync(new EmbedKnowledgeDocument(orgId, collectionId, documentId, contentHash));

    public ValueTask DispatchEmbedAsync(IDocumentSession session, Guid orgId, Guid collectionId, Guid documentId, string contentHash, CancellationToken ct)
    {
        outbox.Enroll(session);
        return outbox.PublishAsync(new EmbedKnowledgeDocument(orgId, collectionId, documentId, contentHash));
    }
}

/// <summary>
/// Validates external Git repository URLs for Knowledge sync: requires <c>http</c> or <c>https</c>,
/// rejects embedded userinfo, enforces <see cref="GuardFloor"/> (no loopback, link-local, metadata, or core subnets),
/// and allows private/LAN hosts only when pinned in <see cref="InternalDestinations"/> for the org.
/// </summary>
public sealed class KnowledgeGitUrlValidator(GuardFloor floor, InternalDestinations destinations) : IKnowledgeGitUrlValidator
{
    public async Task<GitUrlValidationResult> ValidateAsync(Guid orgId, string? gitRepoUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(gitRepoUrl))
            return new GitUrlValidationResult(false, "Git repository URL is required.");

        if (!Uri.TryCreate(gitRepoUrl.Trim(), UriKind.Absolute, out var uri))
            return new GitUrlValidationResult(false, "Git repository URL is not a valid absolute URL.");

        if (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return new GitUrlValidationResult(false, "Git repository URL must use http or https.");

        if (!string.IsNullOrEmpty(uri.UserInfo))
            return new GitUrlValidationResult(false, "Git repository URL must not contain embedded credentials.");

        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host))
            return new GitUrlValidationResult(false, "Git repository URL must include a host.");

        var name = host.Length > 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;

        IPAddress[] addresses;
        if (IPAddress.TryParse(name, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(name, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new GitUrlValidationResult(false, $"Unable to resolve Git host '{name}': {ex.Message}");
            }
        }

        if (addresses.Length == 0)
            return new GitUrlValidationResult(false, $"Git host '{name}' resolved to no addresses.");

        if (addresses.Any(floor.Refuses))
            return new GitUrlValidationResult(false, $"Git host '{name}' resolves to a blocked or special address.");

        var pinnedIp = (addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            ?? addresses[0]).ToString();

        if (addresses.All(UrlGuard.IsPublic))
            return new GitUrlValidationResult(true, null, name, uri.Port, pinnedIp);

        var entry = await destinations.FindAsync(new OrgId(orgId), uri.Host, uri.Port, ct);
        if (entry is { Addresses.Count: > 0 })
        {
            var pinned = entry.Addresses
                .Select(a => IPAddress.TryParse(a, out var ip) ? ip : null)
                .OfType<IPAddress>()
                .ToHashSet();

            if (addresses.All(pinned.Contains))
                return new GitUrlValidationResult(true, null, name, uri.Port, pinnedIp);
        }

        return new GitUrlValidationResult(false, $"Git host '{name}' is on a private/local network and is not in this organization's allowed internal destinations.");
    }
}
