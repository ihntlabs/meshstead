using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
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

        // A changed password or security stamp refuses the old cookies within a minute.
        services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.FromMinutes(1));

        services.ConfigureApplicationCookie(o =>
        {
            o.Cookie.Name = "meshstead.auth";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.ExpireTimeSpan = TimeSpan.FromDays(30);
            o.SlidingExpiration = true;
            // An API answers 401/403; it never redirects to a login page.
            o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
        });

        // The passkey domain is the public URL's host unless Meshstead:Passkeys:ServerDomain overrides it.
        services.AddOptions<IdentityPasskeyOptions>().Configure<PublicUrl>((o, publicUrl) =>
            o.ServerDomain = config["Meshstead:Passkeys:ServerDomain"] is { Length: > 0 } d ? d : publicUrl.Value.Host);

        services.AddMeshsteadIdentityMigrator();
        return services;
    }
}
