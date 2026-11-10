using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Porchlight.Web.Auth;

/// <summary>ASP.NET Core Identity (with the .NET 10 passkey store) in the <c>identity</c> schema.</summary>
public sealed class IdentityDb(DbContextOptions<IdentityDb> options)
    : IdentityDbContext<PorchlightUser, IdentityRole<Guid>, Guid>(options)
{
    public const string Schema = "identity";

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.HasDefaultSchema(Schema);
        base.OnModelCreating(builder);
    }

    public static void Configure(DbContextOptionsBuilder options, string connectionString) =>
        options.UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__EFMigrationsHistory", Schema));
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host.</summary>
public sealed class IdentityDbDesignTimeFactory : IDesignTimeDbContextFactory<IdentityDb>
{
    public IdentityDb CreateDbContext(string[] args)
    {
        // Identity picks its model version (3 = passkeys) from IdentityOptions in the application
        // service provider, so design time must supply the same options the host does.
#pragma warning disable ASP0000 // design-time only; there is no host here
        var services = new ServiceCollection()
            .Configure<IdentityOptions>(o => o.Stores.SchemaVersion = IdentitySetup.SchemaVersion)
            .BuildServiceProvider();
#pragma warning restore ASP0000
        var options = new DbContextOptionsBuilder<IdentityDb>().UseApplicationServiceProvider(services);
        IdentityDb.Configure(options, "Host=localhost;Database=porchlight;Username=postgres;Password=postgres");
        return new IdentityDb(options.Options);
    }
}

/// <summary>Applies Identity migrations at startup (Development and tests; production uses the deploy step).</summary>
public sealed class IdentityMigrator(IServiceProvider services, IHostEnvironment env) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        if (!env.IsDevelopment()) return;
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IdentityDb>().Database.MigrateAsync(ct);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
