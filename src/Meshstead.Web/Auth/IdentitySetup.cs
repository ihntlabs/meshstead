using System.Security.Claims;
using Marten;
using Marten.Patching;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Meshstead.Auth;
using Meshstead.Identity;

namespace Meshstead.Web.Auth;

public static class IdentitySetup
{
    private const string PolicySchemeName = "MeshsteadAuth";

    public static IServiceCollection AddMeshsteadIdentity(this IServiceCollection services, IConfiguration config)
    {
        services.AddMeshsteadIdentityDb();

        services.AddAuthentication(o =>
            {
                o.DefaultScheme = PolicySchemeName;
                o.DefaultAuthenticateScheme = PolicySchemeName;
                o.DefaultChallengeScheme = PolicySchemeName;
                o.DefaultForbidScheme = PolicySchemeName;
            })
            .AddPolicyScheme(PolicySchemeName, "Cookies or Personal API Key", o =>
            {
                o.ForwardDefaultSelector = ctx =>
                {
                    var auth = ctx.Request.Headers.Authorization.ToString();
                    return auth.StartsWith("Bearer msk_", StringComparison.OrdinalIgnoreCase)
                        ? ApiKeyAuthenticationHandler.SchemeName
                        : IdentityConstants.ApplicationScheme;
                };
            })
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, _ => { })
            // Standalone non-default scheme for /hubs/node companion devices; deliberately excluded from ForwardDefaultSelector.
            .AddScheme<AuthenticationSchemeOptions, NodeTokenAuthenticationHandler>(NodeTokenAuthenticationHandler.SchemeName, _ => { })
            .AddIdentityCookies();

        services.AddIdentityCore<MeshsteadUser>(o =>
            {
                o.Stores.SchemaVersion = IdentitySchema.Version;
                o.User.RequireUniqueEmail = false;
                // Length and the common-password list are SignInRules' job; Identity checks only the length.
                o.Password.RequiredLength = 10;
                o.Password.RequiredUniqueChars = 1;
                o.Password.RequireDigit = false;
                o.Password.RequireLowercase = false;
                o.Password.RequireUppercase = false;
                o.Password.RequireNonAlphanumeric = false;
                o.Lockout.MaxFailedAccessAttempts = 5;
                o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
                o.Lockout.AllowedForNewUsers = true;
            })
            .AddMeshsteadIdentityStores()
            .AddSignInManager()
            .AddClaimsPrincipalFactory<MeshsteadClaimsFactory>();

        // A changed password or security stamp refuses the old cookies within a minute, while preserving sid and amr.
        services.AddOptions<SecurityStampValidatorOptions>().Configure<TimeProvider>((o, clock) =>
        {
            o.ValidationInterval = TimeSpan.FromMinutes(1);
            o.TimeProvider = clock;
            o.OnRefreshingPrincipal = ctx =>
            {
                if (ctx.CurrentPrincipal is not null && ctx.NewPrincipal?.Identity is ClaimsIdentity newIdentity)
                {
                    foreach (var claimType in new[] { ClaimsPrincipalExtensions.SessionIdClaim, "amr" })
                    {
                        if (ctx.CurrentPrincipal.FindFirst(claimType) is { } existing
                            && !ctx.NewPrincipal.HasClaim(c => c.Type == claimType))
                        {
                            newIdentity.AddClaim(new Claim(claimType, existing.Value));
                        }
                    }
                }
                return Task.CompletedTask;
            };
        });

        services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme)
            .Configure<TimeProvider>((o, clock) => o.TimeProvider = clock);

        services.ConfigureApplicationCookie(o =>
        {
            o.Cookie.Name = "meshstead.auth";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.ExpireTimeSpan = SignIns.SessionLifetime;
            o.SlidingExpiration = true;
            // An API answers 401/403; it never redirects to a login page.
            o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
            o.Events.OnValidatePrincipal = async ctx =>
            {
                await SecurityStampValidator.ValidatePrincipalAsync(ctx);
                if (ctx.Principal is null
                    || ctx.Principal.GetPersonId() is not { } personId
                    || ctx.Principal.GetSessionId() is not { } sid)
                {
                    return;
                }

                var store = ctx.HttpContext.RequestServices.GetRequiredService<IDocumentStore>();
                var now = ctx.HttpContext.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();

                await using var q = store.QuerySession();
                var sessionDoc = await q.LoadAsync<UserSession>(sid, ctx.HttpContext.RequestAborted);
                if (sessionDoc is null || sessionDoc.PersonId != personId.Value || sessionDoc.ExpiresAt <= now)
                {
                    ctx.RejectPrincipal();
                    await ctx.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
                    return;
                }

                if (sessionDoc.LastSeenAt < now - SignIns.SessionTouchInterval)
                {
                    try
                    {
                        await using var w = store.LightweightSession();
                        var cutoff = now - SignIns.SessionTouchInterval;
                        w.Patch<UserSession>(x => x.Id == sid && x.LastSeenAt < cutoff)
                            .Set(x => x.LastSeenAt, now)
                            .Set(x => x.ExpiresAt, now + SignIns.SessionLifetime);
                        await w.SaveChangesAsync(ctx.HttpContext.RequestAborted);
                    }
                    catch
                    {
                        // Best-effort sliding touch; never fail a valid request on a transient patch error.
                    }
                }
            };
        });

        // The passkey domain is the public URL's host unless Meshstead:Passkeys:ServerDomain overrides it.
        services.AddOptions<IdentityPasskeyOptions>().Configure<PublicUrl>((o, publicUrl) =>
            o.ServerDomain = config["Meshstead:Passkeys:ServerDomain"] is { Length: > 0 } d ? d : publicUrl.Value.Host);

        services.AddMeshsteadIdentityMigrator();
        return services;
    }
}
