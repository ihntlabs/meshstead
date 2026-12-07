using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Web.Chat;
using Meshstead.Web.Lifecycle;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using Wolverine;
using Wolverine.Marten;

namespace Meshstead.Web.Auth.Oidc;

internal static class OidcHelpers
{
    public const string CorrelationCookieName = "meshstead.oidc.flow";
    public const string CallbackPath = "/api/auth/oidc/callback";
    public static readonly TimeSpan FlowStateTtl = TimeSpan.FromMinutes(10);

    public static string CallbackUrl(PublicUrl publicUrl) =>
        new Uri(publicUrl.Value, CallbackPath).ToString();

    public static void SetCorrelationCookie(HttpContext httpContext, string correlationToken, DateTimeOffset expiresAt)
    {
        httpContext.Response.Cookies.Append(CorrelationCookieName, correlationToken, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = httpContext.Request.IsHttps,
            Path = CallbackPath,
            Expires = expiresAt,
            IsEssential = true,
        });
    }

    public static bool VerifyAndClearCorrelationCookie(HttpContext httpContext, string expectedToken)
    {
        var hasCookie = httpContext.Request.Cookies.TryGetValue(CorrelationCookieName, out var actual);
        httpContext.Response.Cookies.Delete(CorrelationCookieName, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = httpContext.Request.IsHttps,
            Path = CallbackPath,
        });

        if (!hasCookie || string.IsNullOrEmpty(actual) || string.IsNullOrEmpty(expectedToken))
            return false;

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(actual),
            Encoding.UTF8.GetBytes(expectedToken));
    }

    public static async Task<bool> ConsumeFlowStateAsync(
        IDocumentStore store,
        string stateId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var cmd = new NpgsqlCommand($$"""
            delete from {{store.Options.DatabaseSchemaName}}.mt_doc_oidcflowstate
            where id = @id and (data->>'ExpiresAt')::timestamptz > @now
            """);
        cmd.Parameters.AddWithValue("id", stateId);
        cmd.Parameters.AddWithValue("now", now.ToUniversalTime());
        return await session.ExecuteAsync(cmd, ct) == 1;
    }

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

    public static async Task<(MeshsteadUser User, List<IMartenOp> Ops, OutgoingMessages Cascade)> PrepareProvisionUserAsync(
        IQuerySession querySession,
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

        // Match PasskeyRegister's placeholder UserName convention so SignInRules.HasChosenName returns false.
        var user = new MeshsteadUser
        {
            Id = person.Id,
            PersonId = person.Id,
            UserName = person.Id.ToString("N"),
            Email = claims.Email,
            EmailConfirmed = claims.EmailVerified == true,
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

        List<IMartenOp> ops = [MartenOps.Insert(person), MartenOps.Insert(link)];
        var cascade = new OutgoingMessages();

        var openRooms = await querySession.Query<Room>()
            .Where(r => r.OrgId == orgId && r.Kind == RoomKind.Shared && r.OpenToOrg && r.DeletingAt == null)
            .ToListAsync(ct);
        foreach (var room in openRooms)
        {
            List<Guid> before = [.. room.People];
            RoomOwnership.Join(room, person.Id, now);
            ops.Add(MartenOps.Update(room));
            ops.Add(MartenOps.Insert(new RoomAudit
            {
                Id = Guid.NewGuid(),
                RoomId = room.Id,
                OrgId = room.OrgId,
                Kind = RoomEventKind.PeopleChanged,
                Actor = person.Id,
                Subject = person.Id,
                At = now,
            }));
            cascade.Add(LifecycleNotice.RoomChanged(room, before));
        }

        return (user, ops, cascade);
    }

    public static async Task SyncGroupsAsync(
        IQuerySession querySession,
        Guid orgId,
        Guid personId,
        IReadOnlyList<string>? claimGroups,
        DateTimeOffset now,
        List<IMartenOp> ops,
        OutgoingMessages cascade,
        CancellationToken ct)
    {
        if (claimGroups is null || claimGroups.Count == 0) return;

        var claimSet = claimGroups
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (claimSet.Count == 0) return;

        var orgGroups = await querySession.Query<OrgGroup>()
            .Where(g => g.OrgId == orgId && g.ExternalClaim != null)
            .ToListAsync(ct);

        var matched = orgGroups
            .Where(g => !string.IsNullOrWhiteSpace(g.ExternalClaim) && claimSet.Contains(g.ExternalClaim.Trim()))
            .ToList();
        if (matched.Count == 0) return;

        foreach (var group in matched)
        {
            if (!group.Members.Contains(personId))
            {
                group.Members.Add(personId);
                group.UpdatedAt = now;
                ops.Add(MartenOps.Store(group));
            }
        }

        var matchedIds = matched.Select(g => g.Id).ToHashSet();
        var openRooms = await querySession.Query<Room>()
            .Where(r => r.OrgId == orgId && r.Kind == RoomKind.Shared && r.OpenToGroup && r.GroupId != null && r.DeletingAt == null)
            .ToListAsync(ct);

        foreach (var room in openRooms.Where(r => r.GroupId is { } gid && matchedIds.Contains(gid)))
        {
            if (room.HasMember(new PersonId(personId))) continue;
            List<Guid> before = [.. room.People];
            RoomOwnership.Join(room, personId, now);
            ops.Add(MartenOps.Update(room));
            ops.Add(MartenOps.Insert(new RoomAudit
            {
                Id = Guid.NewGuid(),
                RoomId = room.Id,
                OrgId = room.OrgId,
                Kind = RoomEventKind.PeopleChanged,
                Actor = personId,
                Subject = personId,
                At = now,
            }));
            cascade.Add(LifecycleNotice.RoomChanged(room, before));
        }
    }
}
