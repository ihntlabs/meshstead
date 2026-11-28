using System.Collections.Concurrent;
using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Providers.ChatGpt;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>What starting a sign-in answers: the code the admin types at <see cref="VerificationUrl"/>.</summary>
public sealed record ChatGptSignInStarted(Guid SignInId, string UserCode, string VerificationUrl, DateTimeOffset ExpiresAt);

/// <summary>Where a sign-in is: <c>waiting</c>, <c>done</c>, <c>expired</c> or <c>refused</c> (with why).</summary>
public sealed record ChatGptSignInState(string State, string? Title = null);

/// <summary>
/// The sign-ins in progress, in memory (Durability is Solo: one process). Each is bound to the admin who started it, their
/// org and the provider name. Checks of one sign-in run one at a time; removing a provider drops its sign-ins.
/// </summary>
public sealed class ChatGptSignIns
{
    public const string OneAccount = "The org already has a ChatGPT account.";

    private readonly ConcurrentDictionary<Guid, Pending> pending = new();

    public sealed class Pending(Guid personId, Guid orgId, string name, DeviceCode code, Guid? replacing)
    {
        public Guid PersonId { get; } = personId;
        public Guid OrgId { get; } = orgId;
        public string Name { get; } = name;
        public DeviceCode Code { get; } = code;
        /// <summary>The sign-in this one replaces, or null for a new provider.</summary>
        public Guid? Replacing { get; } = replacing;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTimeOffset LastAsked { get; set; } = DateTimeOffset.MinValue;
    }

    public Guid Add(Pending p)
    {
        var id = Guid.NewGuid();
        pending[id] = p;
        return id;
    }

    /// <summary>The sign-in, when it is <paramref name="caller"/>'s for <paramref name="name"/>; null otherwise.</summary>
    public Pending? Find(Guid id, Person caller, string name) =>
        pending.TryGetValue(id, out var p) && p.PersonId == caller.Id && p.OrgId == caller.OrgId && p.Name == name ? p : null;

    /// <summary>True while <paramref name="p"/> is still pending (not dropped by a removal or a cancel).</summary>
    public bool Holds(Guid id, Pending p) => pending.TryGetValue(id, out var held) && ReferenceEquals(held, p);

    public void Remove(Guid id) => pending.TryRemove(id, out _);

    /// <summary>Drops every sign-in for the provider, as removing it does.</summary>
    public void DropFor(Guid orgId, string name)
    {
        foreach (var (id, p) in pending)
            if (p.OrgId == orgId && p.Name == name) pending.TryRemove(id, out _);
    }
}

public static class StartChatGptSignInEndpoint
{
    /// <summary><paramref name="create"/>: the admin means a new provider (the page's New provider form), so an existing one is refused, not
    /// signed in again.</summary>
    public static async Task<ProblemDetails> ValidateAsync(string name, bool? create, ProviderDirectory directory, [NotBody] Person caller,
        IQuerySession session, CancellationToken ct)
    {
        if (!ProviderRules.ValidName(name))
            return new ProblemDetails { Status = 400, Title = "A provider name is a lowercase slug: a letter, then 1-31 letters, digits or dashes." };
        if (ProviderRules.NotConfigured(name, directory) is { } configured) return configured;
        var stored = await session.LoadAsync<StoredProvider>(name, ct);
        if (create == true && stored is not null)
            return new ProblemDetails { Status = 409, Title = $"A provider named {name} already exists." };
        if (stored is { Kind: not ProviderKinds.ChatGptAccount })
            return new ProblemDetails { Status = 400, Title = $"'{name}' is a different kind of provider." };
        if (await session.Query<StoredProvider>().AnyAsync(p => p.OrgId == caller.OrgId && p.Kind == ProviderKinds.ChatGptAccount && p.Id != name, ct))
            return new ProblemDetails { Status = 400, Title = ChatGptSignIns.OneAccount };
        return WolverineContinue.NoProblems;
    }

    /// <summary>Starts a device-code sign-in for a new ChatGPT-account provider, or a new sign-in for an existing one.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/providers/{name}/chatgpt-sign-in")]
    public static async Task<ChatGptSignInStarted> Post(string name, [NotBody] Person caller, ChatGptAuth auth, ChatGptAccounts accounts,
        ChatGptSignIns signIns, IQuerySession session, TimeProvider clock, CancellationToken ct)
    {
        var replacing = await session.LoadAsync<StoredProvider>(name, ct) is not null ? await accounts.SignInIdAsync(name, ct) : null;
        var code = await auth.StartDeviceCodeAsync(clock.GetUtcNow(), ct);
        var id = signIns.Add(new ChatGptSignIns.Pending(caller.Id, caller.OrgId, name, code, replacing));
        return new ChatGptSignInStarted(id, code.UserCode, ChatGptAuth.VerificationUrl, code.ExpiresAt);
    }
}

public static class CheckChatGptSignInEndpoint
{
    /// <summary>
    /// Asks OpenAI whether the code was approved (no faster than its interval). On approval, exchanges it and stores the
    /// provider and its tokens in one commit, then revokes the session it replaced. POST, since it may store.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/providers/{name}/chatgpt-sign-in/{signInId}/check")]
    public static async Task<IResult> Post(string name, Guid signInId, [NotBody] Person caller, ChatGptAuth auth, ChatGptAccounts accounts,
        ChatGptSignIns signIns, IDocumentStore store, TimeProvider clock, CancellationToken ct)
    {
        if (signIns.Find(signInId, caller, name) is not { } p) return Results.NotFound();
        await p.Gate.WaitAsync(ct);
        try
        {
            if (!signIns.Holds(signInId, p)) return Results.NotFound(); // cancelled, or the provider was removed
            var now = clock.GetUtcNow();
            if (now >= p.Code.ExpiresAt)
            {
                signIns.Remove(signInId);
                return Results.Ok(new ChatGptSignInState("expired"));
            }
            if (now - p.LastAsked < p.Code.Interval) return Results.Ok(new ChatGptSignInState("waiting"));
            p.LastAsked = now;

            DeviceApproval? approval;
            SignedIn tokens;
            try
            {
                approval = await auth.PollAsync(p.Code, ct);
                if (approval is null) return Results.Ok(new ChatGptSignInState("waiting"));
                tokens = await auth.ExchangeAsync(approval, ct);
            }
            catch (ProviderException e)
            {
                signIns.Remove(signInId);
                return Results.Ok(new ChatGptSignInState("refused", e.Message));
            }

            ChatGptRevocation? replaced;
            await using (var session = store.LightweightSession())
            {
                var (saved, old) = await accounts.CompleteSignInAsync(session, p.OrgId, name, tokens, p.Replacing, ct);
                if (!saved)
                {
                    signIns.Remove(signInId);
                    return Results.Ok(new ChatGptSignInState("refused", ChatGptSignIns.OneAccount));
                }
                var provider = await session.LoadAsync<StoredProvider>(name, ct)
                    ?? new StoredProvider { Id = name, OrgId = p.OrgId, Kind = ProviderKinds.ChatGptAccount };
                provider.UpdatedAt = clock.GetUtcNow();
                provider.UpdatedBy = caller.Id;
                session.Store(provider);
                await session.SaveChangesAsync(ct);
                replaced = old;
            }
            signIns.Remove(signInId);
            if (replaced is not null) await auth.RevokeAsync(replaced, CancellationToken.None);
            return Results.Ok(new ChatGptSignInState("done"));
        }
        finally
        {
            p.Gate.Release();
        }
    }
}

public static class CancelChatGptSignInEndpoint
{
    /// <summary>Drops a sign-in in progress; a check already exchanging its code finishes first.</summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineDelete("/api/admin/providers/{name}/chatgpt-sign-in/{signInId}")]
    public static async Task<IResult> Delete(string name, Guid signInId, [NotBody] Person caller, ChatGptSignIns signIns, CancellationToken ct)
    {
        if (signIns.Find(signInId, caller, name) is not { } p) return Results.NotFound();
        await p.Gate.WaitAsync(ct);
        try
        {
            signIns.Remove(signInId);
        }
        finally
        {
            p.Gate.Release();
        }
        return Results.NoContent();
    }
}
