using System.Security.Claims;
using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Microsoft.AspNetCore.Identity;

namespace Meshstead.Web.Auth.Oidc;

internal static class OidcHelpers
{
    public static readonly TimeSpan FlowStateTtl = TimeSpan.FromMinutes(10);

    public static string CallbackUrl(PublicUrl publicUrl) =>
        new Uri(publicUrl.Value, "/api/auth/oidc/callback").ToString();

    /// <summary>
    /// Validates that <paramref name="returnUrl"/> is a safe local relative path starting with '/'
    /// (never '//', '/\', scheme-relative, or containing control characters) to prevent open redirects.
    /// </summary>
    public static bool IsSafeLocalReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrEmpty(returnUrl))
            return false;

        if (returnUrl[0] != '/')
            return false;

        if (returnUrl.Length > 1 && (returnUrl[1] == '/' || returnUrl[1] == '\\'))
            return false;

        if (returnUrl.Any(c => char.IsControl(c) || c == '\\'))
            return false;

        return Uri.TryCreate(returnUrl, UriKind.Relative, out _);
    }

    public static bool IsEmailDomainAllowed(string? email, IReadOnlyList<string> allowedDomains)
    {
        if (allowedDomains.Count == 0)
            return true;

        if (string.IsNullOrWhiteSpace(email))
            return false;

        var at = email.LastIndexOf('@');
        if (at <= 0 || at == email.Length - 1)
            return false;

        var domain = email[(at + 1)..].Trim();
        return allowedDomains.Any(d =>
            !string.IsNullOrWhiteSpace(d)
            && string.Equals(d.Trim().TrimStart('@'), domain, StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<(Organization? Org, OidcProviderConfig? Config)> LoadOrgConfigAsync(
        IQuerySession session,
        CancellationToken ct)
    {
        var org = await session.Query<Organization>().FirstOrDefaultAsync(ct);
        if (org is null)
            return (null, null);

        var config = await session.LoadAsync<OidcProviderConfig>(org.Id, ct);
        return (org, config);
    }

    public static string? UnprotectSecret(OidcProviderConfig config, ISecretProtector protector)
    {
        if (string.IsNullOrEmpty(config.EncryptedClientSecret))
            return null;

        return protector.TryUnprotect(config.EncryptedClientSecret, out var plain) ? plain : null;
    }

    public static async Task SignInWithOidcAsync(
        MeshsteadUser user,
        SignInManager<MeshsteadUser> signIn,
        TimeProvider clock)
    {
        await signIn.SignInWithClaimsAsync(user, SignIns.PropertiesNow(clock), [new Claim("amr", "oidc")]);
    }

    public static async Task<bool> HasOtherLoginMethodAsync(UserManager<MeshsteadUser> users, Guid personId)
    {
        var login = await users.FindByIdAsync(personId.ToString());
        if (login is null)
            return false;

        if (login.PasswordHash is not null)
            return true;

        var passkeys = await users.GetPasskeysAsync(login);
        return passkeys.Count > 0;
    }

    public static string DeriveDisplayName(OidcIdTokenClaims claims)
    {
        if (!string.IsNullOrWhiteSpace(claims.Name))
        {
            var trimmed = claims.Name.Trim();
            return trimmed.Length <= 100 ? trimmed : trimmed[..100];
        }

        if (!string.IsNullOrWhiteSpace(claims.PreferredUsername))
        {
            var trimmed = claims.PreferredUsername.Trim();
            return trimmed.Length <= 100 ? trimmed : trimmed[..100];
        }

        if (!string.IsNullOrWhiteSpace(claims.Email))
        {
            var local = claims.Email.Split('@')[0].Trim();
            if (local.Length > 0)
                return local.Length <= 100 ? local : local[..100];
        }

        return "Member";
    }

    public static async Task<(Person Person, MeshsteadUser User, ExternalLoginLink Link)> ProvisionUserAsync(
        IDocumentStore store,
        UserManager<MeshsteadUser> users,
        Guid orgId,
        string issuer,
        OidcIdTokenClaims claims,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var person = new Person
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            DisplayName = DeriveDisplayName(claims),
            Role = OrgRole.Member,
            HasLogin = true,
            CreatedAt = now,
        };

        var user = new MeshsteadUser
        {
            Id = person.Id,
            PersonId = person.Id,
            UserName = $"oidc_{person.Id:N}",
            Email = claims.Email,
            EmailConfirmed = claims.EmailVerified,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            LockoutEnabled = true,
        };

        var identityResult = await users.CreateAsync(user);
        if (!identityResult.Succeeded)
            throw new InvalidOperationException("Could not create Identity login for OIDC user.");

        var link = new ExternalLoginLink
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            PersonId = person.Id,
            Issuer = issuer,
            Subject = claims.Subject,
            Email = claims.Email,
            DisplayName = claims.Name ?? claims.Email,
            LinkedAt = now,
        };

        await using var session = store.LightweightSession();
        session.Insert(person);
        session.Insert(link);

        var openRooms = await session.Query<Room>()
            .Where(r => r.OrgId == orgId && r.Kind == RoomKind.Shared && r.OpenToOrg && r.DeletingAt == null)
            .ToListAsync(ct);
        foreach (var room in openRooms)
        {
            RoomOwnership.Join(room, person.Id, now);
            session.Update(room);
            session.Insert(new RoomAudit
            {
                Id = Guid.NewGuid(),
                RoomId = room.Id,
                OrgId = room.OrgId,
                Kind = RoomEventKind.PeopleChanged,
                Actor = person.Id,
                Subject = person.Id,
                At = now,
            });
        }

        await session.SaveChangesAsync(ct);
        return (person, user, link);
    }
}
