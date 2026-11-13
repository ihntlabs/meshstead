using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Identity;

/// <summary>The Identity schema version the host and the design-time factory must agree on.</summary>
public static class IdentitySchema
{
    /// <summary>Version 3 includes the .NET 10 passkey store.</summary>
    public static readonly Version Version = IdentitySchemaVersions.Version3;
}

/// <summary>Lets the host wire the EF-backed Identity stack without referencing EF types.</summary>
public static class IdentityRegistration
{
    public static IServiceCollection AddMeshsteadIdentityDb(this IServiceCollection services) =>
        services.AddDbContext<IdentityDb>((sp, options) =>
            IdentityDb.Configure(options, sp.GetRequiredService<IConfiguration>().GetConnectionString("Meshstead")
                ?? throw new InvalidOperationException("ConnectionStrings:Meshstead is not configured.")));

    public static IdentityBuilder AddMeshsteadIdentityStores(this IdentityBuilder builder) =>
        builder.AddEntityFrameworkStores<IdentityDb>();

    public static IServiceCollection AddMeshsteadIdentityMigrator(this IServiceCollection services) =>
        services.AddHostedService<IdentityMigrator>();
}
