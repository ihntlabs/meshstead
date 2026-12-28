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

public static class OidcErrorCodes
{
    public const string ProviderError = "provider_error";
    public const string InvalidState = "invalid_state";
    public const string NotConfigured = "not_configured";
    public const string LinkSessionMismatch = "link_session_mismatch";
    public const string TokenInvalid = "token_invalid";
    public const string EmailNotVerified = "email_not_verified";
    public const string DomainNotAllowed = "domain_not_allowed";
    public const string AlreadyLinkedElsewhere = "already_linked_elsewhere";
    public const string AlreadyLinkedOther = "already_linked_other";
    public const string NotProvisioned = "not_provisioned";
    public const string ProviderUnreachable = "provider_unreachable";
    public const string SignInFailed = "sign_in_failed";
    public const string ReauthRequired = "reauth_required";
    public const string ReauthMismatch = "reauth_mismatch";
}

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

    public static string ErrorRedirectUrl(HttpContext httpContext, OidcFlowState? flow, string code) =>
        flow?.LinkPersonId is not null
        || flow?.ReauthPersonId is not null
        || httpContext.User.Identity?.IsAuthenticated == true
            ? $"/settings/account?tab=sign-in&sso_error={code}"
            : $"/signin?sso_error={code}";

    public static Task<Guid> SignInWithOidcAsync(
        HttpContext httpContext,
        IDocumentStore store,
        MeshsteadUser user,
        Guid orgId,
        SignInManager<MeshsteadUser> signIn,
        TimeProvider clock,
        CancellationToken ct = default) =>
        SignIns.SignInNewSessionAsync(httpContext, store, signIn, user, orgId, "oidc", clock, persistent: true, ct);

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
        string? verifiedEmail = null;
        if (claims.EmailVerified != false && Person.IsValidEmail(claims.Email))
        {
            var candidate = claims.Email!.Trim();
            var taken = await querySession.Query<Person>()
                .AnyAsync(p => p.OrgId == orgId && p.Email != null && p.Email.Equals(candidate, StringComparison.OrdinalIgnoreCase), ct);
            if (!taken)
                verifiedEmail = candidate;
        }

        var person = new Person
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            DisplayName = DeriveDisplayName(claims),
            Email = verifiedEmail,
            EmailVerifiedAt = verifiedEmail is not null && claims.EmailVerified == true ? now : null,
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
        if (claimGroups is null) return;

        var claimSet = claimGroups
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var orgGroups = await querySession.Query<OrgGroup>()
            .Where(g => g.OrgId == orgId && g.ExternalClaim != null)
            .ToListAsync(ct);
        if (orgGroups.Count == 0) return;

        var matchedIds = new HashSet<Guid>();
        var removedIds = new HashSet<Guid>();

        foreach (var group in orgGroups)
        {
            if (string.IsNullOrWhiteSpace(group.ExternalClaim)) continue;

            if (claimSet.Contains(group.ExternalClaim.Trim()))
            {
                matchedIds.Add(group.Id);
                if (!group.Members.Contains(personId))
                {
                    group.Members.Add(personId);
                    if (!group.ExternalMembers.Contains(personId))
                        group.ExternalMembers.Add(personId);
                    group.UpdatedAt = now;
                    ops.Add(MartenOps.Store(group));
                }
            }
            else if (group.ExternalMembers.Remove(personId))
            {
                group.Members.Remove(personId);
                group.UpdatedAt = now;
                ops.Add(MartenOps.Store(group));
                removedIds.Add(group.Id);
            }
        }

        if (matchedIds.Count == 0 && removedIds.Count == 0) return;

        var openRooms = await querySession.Query<Room>()
            .Where(r => r.OrgId == orgId && r.Kind == RoomKind.Shared && r.OpenToGroup && r.GroupId != null && r.DeletingAt == null)
            .ToListAsync(ct);

        foreach (var room in openRooms)
        {
            if (room.GroupId is not { } gid) continue;

            if (matchedIds.Contains(gid) && !room.HasMember(new PersonId(personId)))
            {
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
            else if (removedIds.Contains(gid) && room.HasMember(new PersonId(personId)) && room.Owner != personId)
            {
                List<Guid> before = [.. room.People];
                room.People.Remove(personId);
                room.JoinedAt.Remove(personId);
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
}
