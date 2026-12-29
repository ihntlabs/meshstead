using System.Security.Cryptography;
using System.Text;
using Marten;
using Meshstead.Knowledge;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Knowledge;

public sealed record KnowledgeSourceView(
    string Kind,
    string? DirectoryPath,
    string? GitRepoUrl,
    string? GitBranch,
    string? PathPrefix,
    bool HasAuthToken,
    string? AuthTokenLast4,
    bool HasWebhookSecret,
    IReadOnlyList<string> IgnoreGlobs,
    int SyncIntervalMinutes,
    string? WritebackSubfolder,
    DateTimeOffset? LastSyncedAt,
    string? LastSyncError,
    string? LastSyncSummary)
{
    public static KnowledgeSourceView From(KnowledgeSourceConfig s) => new(
        Kind: s.Kind switch
        {
            KnowledgeSourceKind.Directory => "directory",
            KnowledgeSourceKind.Git => "git",
            _ => "manual",
        },
        DirectoryPath: s.DirectoryPath,
        GitRepoUrl: s.GitRepoUrl,
        GitBranch: s.GitBranch,
        PathPrefix: s.PathPrefix,
        HasAuthToken: !string.IsNullOrEmpty(s.EncryptedAuthToken),
        AuthTokenLast4: s.AuthTokenLast4,
        HasWebhookSecret: !string.IsNullOrEmpty(s.WebhookSecretHash),
        IgnoreGlobs: s.IgnoreGlobs,
        SyncIntervalMinutes: s.SyncIntervalMinutes,
        WritebackSubfolder: s.WritebackSubfolder,
        LastSyncedAt: s.LastSyncedAt,
        LastSyncError: s.LastSyncError,
        LastSyncSummary: s.LastSyncSummary);
}

public sealed record KnowledgeCapabilitiesView(
    bool DirectorySyncEnabled,
    bool EmbeddingsEnabled,
    string? EmbeddingsProvider,
    string? EmbeddingsModel);

public static class KnowledgeCapabilitiesEndpoint
{
    [WolverineGet("/api/knowledge/capabilities")]
    public static async Task<KnowledgeCapabilitiesView> Get(
        [NotBody] Person caller,
        IOptions<KnowledgeSyncOptions> options,
        Meshstead.Providers.DynamicEmbedder? embedder,
        CancellationToken ct)
    {
        var status = embedder is not null
            ? await embedder.ResolveStatusAsync(caller.OrgId, ct)
            : new Meshstead.Memories.EmbeddingStatus(false, null, null, "off");
        return new KnowledgeCapabilitiesView(
            options.Value.AllowedSourceRoots.Count > 0,
            status.Enabled,
            status.Provider,
            status.Model);
    }
}

public sealed record UpdateKnowledgeSourceRequest(
    string Kind,
    string? DirectoryPath,
    string? GitRepoUrl,
    string? GitBranch,
    string? PathPrefix,
    string? AuthToken,
    bool? ClearAuthToken,
    bool? RotateWebhookSecret,
    List<string>? IgnoreGlobs,
    int SyncIntervalMinutes,
    string? WritebackSubfolder);

public sealed record UpdateKnowledgeSourceResponse(
    KnowledgeSourceView Source,
    string? WebhookSecret);

public sealed record TriggerKnowledgeSyncResponse(
    int Upserted,
    int Unchanged,
    int Deleted,
    IReadOnlyList<string> Errors,
    DateTimeOffset SyncedAt);

public static class PutKnowledgeSourceEndpoint
{
    public sealed record Plan(
        KnowledgeCollection Collection,
        KnowledgeSourceKind Kind,
        string? DirectoryPath,
        string? GitRepoUrl,
        string? GitBranch,
        string? PathPrefix,
        string? WritebackSubfolder);

    public static async Task<(ProblemDetails, Plan?)> LoadAsync(
        Guid id,
        UpdateKnowledgeSourceRequest input,
        [NotBody] Person caller,
        KnowledgeStore store,
        IOrgSnapshotSource snapshots,
        IOptions<KnowledgeSyncOptions> syncOptions,
        IKnowledgeGitUrlValidator gitUrlValidator,
        CancellationToken ct)
    {
        var collection = await store.GetCollectionAsync(caller.OrgId, id, ct);
        if (collection is null)
            return (Refusals.NotFound(), null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        if (!KnowledgeStore.CanManageCollection(collection, new PersonId(caller.Id), org))
            return (Refusals.Forbidden(), null);

        if (input is null || string.IsNullOrWhiteSpace(input.Kind))
            return (Refusals.BadRequest("Source kind is required."), null);

        KnowledgeSourceKind kind;
        switch (input.Kind.Trim().ToLowerInvariant())
        {
            case "manual":
                kind = KnowledgeSourceKind.Manual;
                break;
            case "directory":
                kind = KnowledgeSourceKind.Directory;
                break;
            case "git":
                kind = KnowledgeSourceKind.Git;
                break;
            default:
                return (Refusals.BadRequest("Source kind must be 'manual', 'directory', or 'git'."), null);
        }

        if (input.SyncIntervalMinutes < 0)
            return (Refusals.BadRequest("Sync interval must be 0 or greater."), null);

        if (!KnowledgeSyncOptions.TryNormalizeWritebackSubfolder(input.WritebackSubfolder, out var writebackSubfolder, out var wbErr))
            return (Refusals.BadRequest(wbErr!), null);

        string? directoryPath = null;
        string? gitRepoUrl = null;
        string? gitBranch = null;
        string? pathPrefix = null;

        if (kind == KnowledgeSourceKind.Directory)
        {
            if (!syncOptions.Value.TryValidateDirectoryPath(input.DirectoryPath, out var canonicalDir, out var dirErr))
                return (Refusals.BadRequest(dirErr!), null);
            directoryPath = canonicalDir;
        }
        else if (kind == KnowledgeSourceKind.Git)
        {
            var validation = await gitUrlValidator.ValidateAsync(caller.OrgId, input.GitRepoUrl, ct);
            if (!validation.Allowed)
                return (Refusals.BadRequest(validation.Error ?? "Invalid Git repository URL."), null);

            gitRepoUrl = input.GitRepoUrl!.Trim();
            gitBranch = string.IsNullOrWhiteSpace(input.GitBranch) ? null : input.GitBranch.Trim();
            if (!GitKnowledgeSyncer.TryValidateBranch(gitBranch, out var branchErr))
                return (Refusals.BadRequest(branchErr!), null);

            if (!string.IsNullOrWhiteSpace(input.PathPrefix))
            {
                if (!KnowledgeDocument.TryNormalizePath(input.PathPrefix.Trim().Trim('/', '\\'), out pathPrefix, out var prefixErr))
                    return (Refusals.BadRequest($"Invalid path prefix: {prefixErr}"), null);
            }
        }

        return (WolverineContinue.NoProblems, new Plan(
            collection, kind, directoryPath, gitRepoUrl, gitBranch, pathPrefix, writebackSubfolder));
    }

    [WolverinePut("/api/knowledge/collections/{id}/source")]
    public static (UpdateKnowledgeSourceResponse, IStorageAction<KnowledgeCollection>) Put(
        Guid id,
        UpdateKnowledgeSourceRequest input,
        [NotBody] Plan plan,
        ISecretProtector protector,
        TimeProvider clock)
    {
        var col = plan.Collection;
        col.Source.Kind = plan.Kind;
        col.Source.DirectoryPath = plan.DirectoryPath;
        col.Source.GitRepoUrl = plan.GitRepoUrl;
        col.Source.GitBranch = plan.GitBranch;
        col.Source.PathPrefix = plan.PathPrefix;
        col.Source.SyncIntervalMinutes = input.SyncIntervalMinutes;
        col.Source.WritebackSubfolder = plan.WritebackSubfolder;

        if (input.IgnoreGlobs is not null)
            col.Source.IgnoreGlobs = [.. input.IgnoreGlobs.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim())];

        if (input.ClearAuthToken == true)
        {
            col.Source.EncryptedAuthToken = null;
            col.Source.AuthTokenLast4 = null;
        }
        else if (!string.IsNullOrWhiteSpace(input.AuthToken))
        {
            var token = input.AuthToken.Trim();
            col.Source.EncryptedAuthToken = protector.Protect(token);
            col.Source.AuthTokenLast4 = token.Length >= 4 ? token[^4..] : token;
        }

        string? newWebhookSecret = null;
        if (input.RotateWebhookSecret == true)
        {
            newWebhookSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            col.Source.WebhookSecretHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(newWebhookSecret)));
            col.Source.EncryptedWebhookSecret = protector.Protect(newWebhookSecret);
        }

        col.UpdatedAt = clock.GetUtcNow();
        return (
            new UpdateKnowledgeSourceResponse(KnowledgeSourceView.From(col.Source), newWebhookSecret),
            Storage.Store(col));
    }
}

public static class TriggerKnowledgeSyncEndpoint
{
    public static async Task<(ProblemDetails, KnowledgeCollection?)> LoadAsync(
        Guid id,
        [NotBody] Person caller,
        KnowledgeStore store,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var collection = await store.GetCollectionAsync(caller.OrgId, id, ct);
        if (collection is null)
            return (Refusals.NotFound(), null);

        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        if (!KnowledgeStore.CanManageCollection(collection, new PersonId(caller.Id), org))
            return (Refusals.Forbidden(), null);

        if (collection.Source.Kind == KnowledgeSourceKind.Manual)
            return (Refusals.BadRequest("Collection is configured for manual documents only."), null);

        return (WolverineContinue.NoProblems, collection);
    }

    [WolverinePost("/api/knowledge/collections/{id}/sync")]
    public static async Task<TriggerKnowledgeSyncResponse> Post(
        Guid id,
        KnowledgeSyncCoordinator coordinator,
        TimeProvider clock,
        CancellationToken ct)
    {
        var result = await coordinator.SyncCollectionAsync(id, ct)
            ?? new KnowledgeSyncResult(0, 0, 0, ["Collection is not syncable."], clock.GetUtcNow());

        return new TriggerKnowledgeSyncResponse(
            result.Upserted,
            result.Unchanged,
            result.Deleted,
            result.Errors,
            result.SyncedAt);
    }
}

public static class KnowledgeWebhookEndpoint
{
    public const int MaxWebhookBodyBytes = 262_144;

    [AllowAnonymous]
    [EnableRateLimiting(PasswordRateLimit.WebhookPolicy)]
    [RequestSizeLimit(MaxWebhookBodyBytes)]
    [WolverinePost("/api/knowledge/webhooks/{collectionId}")]
    public static async Task<(IResult, OutgoingMessages)> Post(
        Guid collectionId,
        HttpContext http,
        KnowledgeStore store,
        ISecretProtector protector,
        CancellationToken ct)
    {
        var maxBodyFeature = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (maxBodyFeature is { IsReadOnly: false })
            maxBodyFeature.MaxRequestBodySize = MaxWebhookBodyBytes;

        var (tooLarge, bodyBytes) = await ReadBoundedBodyAsync(http.Request.Body, MaxWebhookBodyBytes, ct);
        if (tooLarge)
            return (Results.StatusCode(StatusCodes.Status413PayloadTooLarge), []);

        var collection = await store.GetCollectionByIdForSystemAsync(collectionId, ct);
        if (collection is null
            || collection.Source.Kind == KnowledgeSourceKind.Manual
            || string.IsNullOrEmpty(collection.Source.WebhookSecretHash))
            return (Results.Unauthorized(), []);

        if (!VerifyWebhookSecret(http.Request.Headers, bodyBytes, collection.Source, protector))
            return (Results.Unauthorized(), []);

        return (
            Results.Accepted(value: new { accepted = true, collectionId }),
            [new SyncKnowledgeCollection(collectionId)]);
    }

    private static async Task<(bool TooLarge, byte[] Body)> ReadBoundedBodyAsync(Stream body, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        while (true)
        {
            var remaining = maxBytes - total + 1;
            var toRead = Math.Min(buffer.Length, remaining);
            var read = await body.ReadAsync(buffer.AsMemory(0, toRead), ct);
            if (read == 0)
                return (false, ms.ToArray());

            total += read;
            if (total > maxBytes)
                return (true, []);

            ms.Write(buffer, 0, read);
        }
    }

    internal static bool VerifyWebhookSecret(
        IHeaderDictionary headers,
        byte[] bodyBytes,
        KnowledgeSourceConfig source,
        ISecretProtector protector)
    {
        if (headers.TryGetValue("X-Meshstead-Webhook-Secret", out var directHeader)
            && !string.IsNullOrEmpty(directHeader.ToString())
            && !string.IsNullOrEmpty(source.WebhookSecretHash))
        {
            var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(directHeader.ToString()));
            try
            {
                var expectedHash = Convert.FromHexString(source.WebhookSecretHash);
                if (candidateHash.Length == expectedHash.Length
                    && CryptographicOperations.FixedTimeEquals(candidateHash, expectedHash))
                    return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        if (headers.TryGetValue("X-Hub-Signature-256", out var ghHeader)
            && !string.IsNullOrEmpty(source.EncryptedWebhookSecret)
            && protector.TryUnprotect(source.EncryptedWebhookSecret, out var plainSecret))
        {
            var sig = ghHeader.ToString();
            const string prefix = "sha256=";
            if (sig.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var provided = Convert.FromHexString(sig[prefix.Length..]);
                    var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(plainSecret), bodyBytes);
                    if (provided.Length == expected.Length
                        && CryptographicOperations.FixedTimeEquals(provided, expected))
                        return true;
                }
                catch (FormatException)
                {
                    return false;
                }
            }
        }

        return false;
    }
}
