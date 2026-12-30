using Marten;
using Meshstead.Auth;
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
public sealed record PersonSignIn(Guid PersonId, string? Name, bool Passkey, bool Password, string? Email = null, bool Totp = false);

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
        var batch = session.CreateBatchQuery();
        var peopleRead = batch.Query<Person>()
            .Where(p => p.OrgId == caller.OrgId)
            .OrderBy(p => p.DisplayName)
            .ToList();
        var withTotpRead = batch.Query<UserTotp>()
            .Where(t => t.OrgId == caller.OrgId && t.Enabled)
            .Select(t => t.Id)
            .ToList();
        await batch.Execute(ct);

        var people = await peopleRead;
        var withTotp = (await withTotpRead).ToHashSet();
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
                return new PersonSignIn(p.Id, null, false, false, p.ErasedAt is not null ? null : p.Email, false);
            var name = SignInRules.HasChosenName(login.UserName, login.PersonId) ? login.UserName : null;
            return new PersonSignIn(p.Id, name, withPasskey.Contains(p.Id), login.HasPassword, p.Email, login.HasPassword && withTotp.Contains(p.Id));
        }).ToList();
    }
}
