using Marten;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// How one person signs in, as an admin sees it: the sign-in name they chose (null while they have none, or no login at all) and whether
/// they have a passkey and a password. Never the hash, never a passkey's bytes.
/// </summary>
public sealed record PersonSignIn(Guid PersonId, string? Name, bool Passkey, bool Password, string? Email = null);

public static class AdminPeopleSignInEndpoint
{
    /// <summary>
    /// Every person in the caller's org, by name, with how they sign in (<see cref="PersonSignIn"/>); a person with no login has no name
    /// and neither way. One query for the logins and one for their passkeys. Not rate-limited: it is not a password route.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/people/sign-in")]
    public static async Task<IReadOnlyList<PersonSignIn>> Get([NotBody] Person caller, IQuerySession session, UserManager<MeshsteadUser> users,
        IdentityDb identity, CancellationToken ct)
    {
        var people = await session.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId)
            .OrderBy(p => p.DisplayName)
            .ToListAsync(ct);
        var ids = people.Select(p => p.Id).ToArray();

        // EF's ToListAsync by its full name: with both Marten's extension and EF's in scope the call is ambiguous.
        var logins = (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(users.Users
                .Where(u => ids.Contains(u.Id))
                .Select(u => new { u.Id, u.PersonId, u.UserName, HasPassword = u.PasswordHash != null }), ct))
            .ToDictionary(u => u.Id);
        var withPasskey = (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(identity.UserPasskeys
                .Where(k => ids.Contains(k.UserId))
                .Select(k => k.UserId)
                .Distinct(), ct))
            .ToHashSet();

        return people.Select(p =>
        {
            if (p.ErasedAt is not null || !logins.TryGetValue(p.Id, out var login))
                return new PersonSignIn(p.Id, null, false, false, p.ErasedAt is not null ? null : p.Email);
            var name = SignInRules.HasChosenName(login.UserName, login.PersonId) ? login.UserName : null;
            return new PersonSignIn(p.Id, name, withPasskey.Contains(p.Id), login.HasPassword, p.Email);
        }).ToList();
    }
}
