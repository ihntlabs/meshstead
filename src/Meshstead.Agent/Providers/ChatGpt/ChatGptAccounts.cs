using System.Collections.Concurrent;
using System.Text.Json;
using Marten;
using Meshstead.Secrets;

namespace Meshstead.Providers.ChatGpt;

/// <summary>
/// The org's linked ChatGPT account: its tokens, kept encrypted, and the one refresh at a time they need. A refresh token
/// is single-use, so a refresh happens under the org's Postgres advisory lock (and an in-process gate in front of it),
/// re-reads what it decides on inside the lock, and from the moment the lock is held runs to its commit on its own
/// bounded token: a caller that gives up can't lose a rotated token. As <see cref="IKnownSecrets"/> it answers with every
/// token it holds, so none can reach a prompt or a tool's output.
/// </summary>
public sealed class ChatGptAccounts(IDocumentStore store, ISecretProtector protector, ChatGptAuth auth, TimeProvider clock) : IKnownSecrets
{
    public const string SignInLost = "The ChatGPT account needs to be signed in again. An admin can do that on the Providers page.";

    /// <summary>An access token is refreshed this long before it expires.</summary>
    public static readonly TimeSpan RefreshAhead = TimeSpan.FromMinutes(5);

    /// <summary>The longest a refresh may take once the lock is held, whatever the caller does.</summary>
    public static readonly TimeSpan RefreshBound = TimeSpan.FromSeconds(30);

    /// <summary>How long the save after a refresh may take, counted from OpenAI's answer.</summary>
    public static readonly TimeSpan CommitBound = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> gates = new();

    /// <summary>
    /// The credential to call with. <paramref name="failedRevision"/> is null for "the current one", or the revision that
    /// just got a 401: if the stored one is still that revision it is refreshed, otherwise the newer one is returned.
    /// </summary>
    public async Task<ChatGptCredential> CredentialAsync(string provider, Guid? failedRevision, CancellationToken ct)
    {
        ChatGptAccountTokens seen;
        await using (var q = store.QuerySession())
            seen = await q.LoadAsync<ChatGptAccountTokens>(provider, ct) ?? throw NotConfigured(provider);
        var secret = Usable(seen);
        if (failedRevision != seen.Revision && secret.AccessExpiresAt - clock.GetUtcNow() >= RefreshAhead)
            return Credential(seen, secret);

        var stale = failedRevision ?? seen.Revision;
        var gate = gates.GetOrAdd(seen.OrgId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await using var session = store.LightweightSession();
            await LockOrgAsync(session, seen.OrgId, ct);
            var current = await session.LoadAsync<ChatGptAccountTokens>(provider, ct) ?? throw NotConfigured(provider);
            var held = Usable(current);
            if (current.Revision != stale) return Credential(current, held); // someone else refreshed, or signed in again

            // From here to the commit nothing the caller does may stop us: OpenAI may already have rotated the token.
            using var bound = new CancellationTokenSource(RefreshBound);
            RefreshedTokens? fresh;
            try
            {
                fresh = await auth.RefreshAsync(held.Refresh, bound.Token);
            }
            catch (OperationCanceledException) when (bound.IsCancellationRequested)
            {
                throw new ProviderException("ChatGPT sign-in: refresh failed (no answer)", ErrorDecision.Retry, null);
            }

            // The commit gets its own deadline: a slow answer from OpenAI must not leave no time to save what it rotated.
            using var commit = new CancellationTokenSource(CommitBound);
            if (fresh is null)
            {
                current.NeedsSignIn = true;
                current.UpdatedAt = clock.GetUtcNow();
                session.Store(current);
                await session.SaveChangesAsync(commit.Token);
                throw Lost();
            }

            var access = fresh.AccessToken ?? held.Access;
            var id = fresh.IdToken ?? held.Id;
            // Read leniently: the old refresh token is spent, so an odd id token must not stop the new tokens being saved.
            SignedIn? signedIn = null;
            if (fresh.IdToken is not null)
            {
                try
                {
                    signedIn = SignedIn.FromTokens(access, fresh.RefreshToken ?? held.Refresh, id);
                }
                catch (ProviderException)
                {
                }
            }
            var next = held with
            {
                Access = access,
                Refresh = fresh.RefreshToken ?? held.Refresh,
                Id = id,
                AccessExpiresAt = SignedIn.Expiry(access),
                Email = signedIn?.Email ?? held.Email,
                Plan = signedIn?.Plan ?? held.Plan,
            };
            current.Protected = protector.Protect(JsonSerializer.Serialize(next));
            current.Revision = Guid.NewGuid();
            current.UpdatedAt = clock.GetUtcNow();
            session.Store(current);
            await session.SaveChangesAsync(commit.Token);
            return Credential(current, next);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Stores a completed sign-in in <paramref name="session"/> (the caller commits it, with the provider). Takes the org
    /// lock and re-checks: the org has no other ChatGPT account, and the account is still what the sign-in was started
    /// against: <paramref name="replacing"/> is the <see cref="ChatGptAccountTokens.SignIn"/> it replaces, or null for a
    /// new provider, whose name must still be free. <c>Saved</c> is false when any of that no longer holds.
    /// <c>Replaced</c> is the overwritten sign-in's refresh token, to revoke after the commit.
    /// </summary>
    public async Task<(bool Saved, ChatGptRevocation? Replaced)> CompleteSignInAsync(IDocumentSession session, Guid orgId, string provider,
        SignedIn tokens, Guid? replacing, CancellationToken ct)
    {
        await LockOrgAsync(session, orgId, ct);
        var others = await session.Query<StoredProvider>()
            .Where(p => p.OrgId == orgId && p.Kind == ProviderKinds.ChatGptAccount && p.Id != provider).AnyAsync(ct);
        if (others) return (false, null);

        var existing = await session.LoadAsync<ChatGptAccountTokens>(provider, ct);
        var stored = await session.LoadAsync<StoredProvider>(provider, ct);
        if (replacing is null)
        {
            if (existing is not null || stored is not null) return (false, null);
        }
        else if (existing?.SignIn != replacing || stored is not { Kind: ProviderKinds.ChatGptAccount })
        {
            return (false, null);
        }

        var replaced = existing is not null && Open(existing) is { } old ? new ChatGptRevocation(old.Refresh) : null;
        var doc = existing ?? new ChatGptAccountTokens { Id = provider, OrgId = orgId };
        doc.Protected = protector.Protect(JsonSerializer.Serialize(new Secret(tokens.AccessToken, tokens.RefreshToken, tokens.IdToken,
            tokens.AccountId, tokens.AccessExpiresAt, tokens.Email, tokens.Plan)));
        doc.Revision = Guid.NewGuid();
        doc.SignIn = Guid.NewGuid();
        doc.NeedsSignIn = false;
        doc.UpdatedAt = clock.GetUtcNow();
        session.Store(doc);
        return (true, replaced);
    }

    /// <summary>Removes the provider's tokens in <paramref name="session"/>; their refresh token, to revoke after the commit.</summary>
    public async Task<ChatGptRevocation?> DeleteAsync(IDocumentSession session, Guid orgId, string provider, CancellationToken ct)
    {
        await LockOrgAsync(session, orgId, ct);
        if (await session.LoadAsync<ChatGptAccountTokens>(provider, ct) is not { } doc) return null;
        session.Delete(doc);
        return Open(doc) is { } secret ? new ChatGptRevocation(secret.Refresh) : null;
    }

    public async Task<ChatGptAccountView?> ViewAsync(string provider, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        if (await q.LoadAsync<ChatGptAccountTokens>(provider, ct) is not { } doc) return null;
        var secret = Open(doc);
        return new ChatGptAccountView(secret?.Email, secret?.Plan, doc.NeedsSignIn || secret is null);
    }

    /// <summary>The current sign-in's id, which reasoning replay matches on.</summary>
    public async Task<Guid?> SignInIdAsync(string provider, CancellationToken ct)
    {
        await using var q = store.QuerySession();
        return (await q.LoadAsync<ChatGptAccountTokens>(provider, ct))?.SignIn;
    }

    /// <summary>Takes the org's lock in <paramref name="session"/>'s transaction; it is held until that transaction ends.</summary>
    public async Task LockOrgAsync(IDocumentSession session, Guid orgId, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<bool>("select true from (select pg_advisory_xact_lock(hashtext(?))) as l", ct, $"chatgpt-account:{orgId}");
    }

    async Task<IReadOnlyList<string>> IKnownSecrets.ListAsync(CancellationToken ct)
    {
        await using var q = store.QuerySession();
        var docs = await q.Query<ChatGptAccountTokens>().ToListAsync(ct);
        return docs.Select(Open).OfType<Secret>()
            .SelectMany(s => new[] { s.Access, s.Refresh, s.Id })
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private Secret? Open(ChatGptAccountTokens doc)
    {
        if (!protector.TryUnprotect(doc.Protected, out var json)) return null;
        try
        {
            return JsonSerializer.Deserialize<Secret>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The decrypted tokens, or the sign-in-lost failure when they need a new sign-in or can't be decrypted.</summary>
    private Secret Usable(ChatGptAccountTokens doc) => !doc.NeedsSignIn && Open(doc) is { } s ? s : throw Lost();

    private static ChatGptCredential Credential(ChatGptAccountTokens doc, Secret s) => new(s.Access, s.AccountId, doc.Revision);

    private static ProviderException Lost() => new(SignInLost, ErrorDecision.Fail, 401);

    /// <summary>No sign-in stored for <paramref name="provider"/>: read as a refused key (401), as a lost sign-in is, so an agent's chain moves on.</summary>
    private static ProviderException NotConfigured(string provider) => new($"Provider '{provider}' is not configured.", ErrorDecision.Fail, 401);

    /// <summary>What <see cref="ChatGptAccountTokens.Protected"/> holds, decrypted. Never leaves this class.</summary>
    private sealed record Secret(string Access, string Refresh, string Id, string AccountId, DateTimeOffset AccessExpiresAt, string? Email, string? Plan)
    {
        public override string ToString() => "Secret";
    }
}
