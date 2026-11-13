using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Meshstead.Identity;

/// <summary>ASP.NET Core Identity (with the .NET 10 passkey store) in the <c>identity</c> schema.</summary>
public sealed class IdentityDb(DbContextOptions<IdentityDb> options)
    : IdentityDbContext<MeshsteadUser, IdentityRole<Guid>, Guid>(options)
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

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host: <c>dotnet ef migrations add &lt;Name&gt; --project src/Meshstead.Identity</c>.</summary>
public sealed class IdentityDbDesignTimeFactory : IDesignTimeDbContextFactory<IdentityDb>
{
    public IdentityDb CreateDbContext(string[] args)
    {
        // Identity picks its model version (3 = passkeys) from IdentityOptions in the application
        // service provider, so design time must supply the same options the host does.
#pragma warning disable ASP0000 // design-time only; there is no host here
        var services = new ServiceCollection()
            .Configure<IdentityOptions>(o => o.Stores.SchemaVersion = IdentitySchema.Version)
            .BuildServiceProvider();
#pragma warning restore ASP0000
        var options = new DbContextOptionsBuilder<IdentityDb>().UseApplicationServiceProvider(services);
        IdentityDb.Configure(options, "Host=localhost;Database=meshstead;Username=postgres;Password=postgres");
        return new IdentityDb(options.Options);
    }
}

/// <summary>Applies Identity migrations at startup, in every environment (the deploy takes a backup first; see README).</summary>
public sealed class IdentityMigrator(IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IdentityDb>().Database.MigrateAsync(ct);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
