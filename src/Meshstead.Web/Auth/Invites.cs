using Marten;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

/// <summary>
/// An invite that can still be used, and the person it was issued for. A record, not a bare <see cref="Person"/>: the routes that
/// take it are anonymous, and no anonymous route takes a <see cref="Person"/> (that is the caller middleware's, and an anonymous
/// route has no caller to load).
/// </summary>
public sealed record UsableInvite(Invite Invite, Person Person);

internal static class Invites
{
    /// <summary>The title of the 403 for an invite code that cannot be used. It does not say why: missing, used, expired or orphaned.</summary>
    public const string InvalidTitle = "This invite link isn't valid any more.";

    /// <summary>The invite and its person, or null when the code is missing, used, expired or orphaned.</summary>
    private static async Task<UsableInvite?> LoadUsableAsync(IQuerySession session, string? code, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var invite = await session.LoadAsync<Invite>(code, ct);
        if (invite is null || !invite.IsUsableAt(now)) return null;
        var person = await session.LoadAsync<Person>(invite.PersonId, ct);
        return person is null ? null : new UsableInvite(invite, person);
    }

    /// <summary>
    /// The gate a registration route's <c>LoadAsync</c> returns: a continue with the usable invite, or the 403
    /// <see cref="InvalidInvite"/> with none, so Wolverine stops the request before any ceremony (skill wolverine-http-return-types,
    /// decision table row 1).
    /// </summary>
    public static async Task<(ProblemDetails, UsableInvite?)> GateAsync(IQuerySession session, string? code, DateTimeOffset now, CancellationToken ct) =>
        await LoadUsableAsync(session, code, now, ct) is { } usable ? (WolverineContinue.NoProblems, usable) : (InvalidInvite(), null);

    /// <summary>The 403 for an invite that cannot be used: a new instance each time, with its status set (see <see cref="Refusals"/>).</summary>
    public static ProblemDetails InvalidInvite() => new() { Status = StatusCodes.Status403Forbidden, Title = InvalidTitle };
}
