using Microsoft.AspNetCore.Identity;

namespace Meshstead.Web.Auth;

public static class IdentitySetup
{
    /// <summary>Version 3 includes the .NET 10 passkey store.</summary>
    public static readonly Version SchemaVersion = IdentitySchemaVersions.Version3;

    public static IServiceCollection AddMeshsteadIdentity(this IServiceCollection services, IConfiguration config)
    {
        services.AddDbContext<IdentityDb>((sp, options) =>
            IdentityDb.Configure(options, sp.GetRequiredService<IConfiguration>().GetConnectionString("Meshstead")
                ?? throw new InvalidOperationException("ConnectionStrings:Meshstead is not configured.")));

        services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();

        services.AddIdentityCore<MeshsteadUser>(o =>
            {
                o.Stores.SchemaVersion = SchemaVersion;
                o.User.RequireUniqueEmail = false;
            })
            .AddEntityFrameworkStores<IdentityDb>()
            .AddSignInManager()
            .AddClaimsPrincipalFactory<MeshsteadClaimsFactory>();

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

        services.AddHostedService<IdentityMigrator>();
        return services;
    }
}
