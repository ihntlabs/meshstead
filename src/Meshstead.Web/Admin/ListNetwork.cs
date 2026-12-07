using Marten;
using Microsoft.AspNetCore.Authorization;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// One internal destination as an admin sees it: the address Meshstead may reach on the org's network (<see cref="Host"/> and
/// <see cref="Port"/>), the addresses it was pinned to when it was allowed, who allowed it (<see cref="AllowedByName"/>, a display name:
/// "Someone" for a person who has since gone) and when. A copy of <see cref="InternalDestination"/> that is the wire's own, so a field
/// added to the stored document reaches no client until it is added here. A host and port are configuration, never a secret.
/// </summary>
public sealed record NetworkEntryView(
    Guid Id,
    string Host,
    int Port,
    IReadOnlyList<string> Addresses,
    string AllowedByName,
    DateTimeOffset AllowedAt,
    string? Alias = null,
    string? SshUser = null,
    string? Notes = null,
    bool AllowSelfHost = false,
    string? SshKey = null)
{
    public static NetworkEntryView From(InternalDestination e, AuthorNames names) =>
        new(e.Id, e.Host, e.Port, e.Addresses, names.Person(e.AllowedBy), e.AllowedAt,
            e.Alias, e.SshUser, e.Notes, e.AllowSelfHost, e.SshKey);
}

public static class ListNetworkEndpoint
{
    /// <summary>
    /// The caller's org's internal destinations, by host and then port (<see cref="InternalDestinations.ListAsync"/>, the one reader of the
    /// list: another org's entries are not in it), each with the display name of the person who allowed it, from the org's own people
    /// (<see cref="AuthorNames"/>): a person who is gone, or is not in the org, is "Someone". The caller is the caller middleware's
    /// (<c>[NotBody] Person caller</c>).
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/network")]
    public static async Task<IReadOnlyList<NetworkEntryView>> Get([NotBody] Person caller, InternalDestinations destinations, IQuerySession session,
        CancellationToken ct)
    {
        var entries = await destinations.ListAsync(new OrgId(caller.OrgId), ct);
        var names = await AuthorNames.LoadAsync(session, caller.OrgId, ct);
        return [.. entries.Select(e => NetworkEntryView.From(e, names))];
    }
}
