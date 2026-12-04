using Marten;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Tools;
using Meshstead.Tools.Git;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Connections;

public static class PutGitConnectionEndpoint
{
    /// <summary>400's title when the body carries no secret.</summary>
    public const string SecretRequired = "A token is required.";

    /// <summary>
    /// Validates the candidate before anything is stored (skill wolverine-http-return-types: a refusal is the loader's first
    /// tuple value, never the method's answer). Without a usable secrets key nothing can be sealed, so the connect is refused
    /// here, first, before the provider is asked anything and before the candidate secret leaves for a check: the fixed 503
    /// <see cref="GitConnectionProblems.NoKey"/>. The kind must be a registered Git provider, else the route names nothing (404);
    /// the secret must be present (400); then the kind's own check asks the provider through a client that signs each request
    /// with the candidate and sends it only to the kind's catalog origins (<see cref="ConnectionAccess.SignedClient"/>), over the
    /// transport every connection use goes out on. The check's fixed sentence is the 400's title, never the token, never what
    /// the provider sent. The caller's earlier connection of the kind, loaded through the store, rides in the plan so the save
    /// replaces it in one commit.
    /// </summary>
    public static async Task<(ProblemDetails, GitConnectionPlan?)> LoadAsync(string kind, GitConnectionInput input, [NotBody] Person caller,
        GitProviderCatalog git, IPluginCatalog plugins, IQuerySession session, ConnectionStore connections, SecretKey key,
        InternalDestinations destinations, IConnectionTransport transport, CancellationToken ct)
    {
        if (!key.Present) return (new ProblemDetails { Status = StatusCodes.Status503ServiceUnavailable, Title = GitConnectionProblems.NoKey }, null);
        if (git.ForKind(kind) is not { } provider) return (Refusals.NotFound(), null);
        var orgDoc = await session.LoadAsync<Organization>(caller.OrgId, ct);
        if (orgDoc is not null && !orgDoc.IsPluginEnabled(plugins.PluginOfConnectionKind(provider.Id)))
            return (Refusals.NotFound(), null);
        if (input is null || string.IsNullOrWhiteSpace(input.Secret)) return (Refusals.BadRequest(SecretRequired), null);

        var org = new OrgId(caller.OrgId);
        var origins = new List<Origin>();
        var listed = new List<ApprovedDestination>();
        foreach (var host in provider.Hosts)
        {
            // The catalog validated each host as a canonical https host when the kind was registered, so this parse cannot fail.
            Origin.TryParse($"https://{host}", out var origin);
            // An origin the org lists as an internal destination is reached only at its pinned address, as a stored connection is.
            if (await destinations.FindAsync(org, origin.Host, origin.Port, ct) is { Addresses.Count: > 0 } entry) listed.Add(ApprovedDestination.Of(entry));
            origins.Add(origin);
        }

        using var http = ConnectionAccess.SignedClient(provider, input.Secret, origins, listed, transport);
        var check = await provider.CheckAsync(http, ct);
        if (check.Problem is { } problem) return (Refusals.BadRequest(problem), null);

        var earlier = await connections.FindAsync(org, new PersonId(caller.Id), provider.Id, ct);
        return (WolverineContinue.NoProblems, new GitConnectionPlan(provider, check, earlier));
    }

    /// <summary>
    /// Connects or replaces, through the store's replacement builder: the op it returns deletes the earlier connection and its
    /// blob where one was loaded and inserts the new pair, in the endpoint's one commit (skill marten-operation-side-effects: a
    /// returned op is executed against the chain's session, which AutoApplyTransactions commits). A replacement also sends
    /// <see cref="GitConnectionRevoked"/> for the earlier connection's id in that same commit: the credential the old id leased is
    /// cut the moment the new one lands, and a commit that fails sends none. A returned op does not pass
    /// through <see cref="ConnectionStore.SaveAsync"/>'s catch, so the same-kind unique race this can lose is answered 409 by
    /// Program's race middleware, with <see cref="ConnectionRaceException.Race"/>; the response is the card view, never the
    /// secret or any part of it.
    /// </summary>
    [WolverinePut("/api/me/git/connections/{kind}")]
    public static (GitConnectionView, IMartenOp, OutgoingMessages) Put(GitConnectionInput input, [NotBody] GitConnectionPlan plan, [NotBody] Person caller,
        ConnectionStore connections)
    {
        var change = connections.Replacement(new OrgId(caller.OrgId), new PersonId(caller.Id), plan.Kind, plan.Check.Account!,
            [], input.Secret, plan.Check.CommitName, plan.Check.CommitEmail, plan.Earlier);
        OutgoingMessages revoke = change.ReplacedId is { } replaced ? [new GitConnectionRevoked(replaced)] : [];
        return (GitConnectionView.Of(plan.Kind, change.Connection), change.Op, revoke);
    }
}
