using Marten;
using Porchlight.Circles;

namespace Porchlight.Web.Auth;

internal static class Invites
{
    /// <summary>The invite and its person, or null when the code is missing, used, expired or orphaned.</summary>
    public static async Task<(Invite Invite, Person Person)?> LoadUsableAsync(IQuerySession session, string? code, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var invite = await session.LoadAsync<Invite>(code, ct);
        if (invite is null || !invite.IsUsableAt(now)) return null;
        var person = await session.LoadAsync<Person>(invite.PersonId, ct);
        return person is null ? null : (invite, person);
    }

    public static IResult InvalidInvite() =>
        Results.Problem(statusCode: 403, title: "This invite link isn't valid any more.");
}
