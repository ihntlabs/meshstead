using Microsoft.AspNetCore.Identity;

namespace Porchlight.Web.Auth;

public static class IdentitySetup
{
    /// <summary>Version 3 includes the .NET 10 passkey store.</summary>
    public static readonly Version SchemaVersion = IdentitySchemaVersions.Version3;

    public static IServiceCollection AddPorchlightIdentity(this IServiceCollection services, IConfiguration config)
    {
        services.AddDbContext<IdentityDb>((sp, options) =>
            IdentityDb.Configure(options, sp.GetRequiredService<IConfiguration>().GetConnectionString("Porchlight")
                ?? throw new InvalidOperationException("ConnectionStrings:Porchlight is not configured.")));

        services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();

        services.AddIdentityCore<PorchlightUser>(o =>
            {
                o.Stores.SchemaVersion = SchemaVersion;
                o.User.RequireUniqueEmail = false;
            })
            .AddEntityFrameworkStores<IdentityDb>()
            .AddSignInManager()
            .AddClaimsPrincipalFactory<PorchlightClaimsFactory>();

        services.ConfigureApplicationCookie(o =>
        {
            o.Cookie.Name = "porchlight.auth";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.ExpireTimeSpan = TimeSpan.FromDays(30);
            o.SlidingExpiration = true;
            // An API answers 401/403; it never redirects to a login page.
            o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
        });

        // The passkey domain is the public URL's host unless Porchlight:Passkeys:ServerDomain overrides it.
        services.AddOptions<IdentityPasskeyOptions>().Configure<PublicUrl>((o, publicUrl) =>
            o.ServerDomain = config["Porchlight:Passkeys:ServerDomain"] is { Length: > 0 } d ? d : publicUrl.Value.Host);

        services.AddHostedService<IdentityMigrator>();
        return services;
    }
}
