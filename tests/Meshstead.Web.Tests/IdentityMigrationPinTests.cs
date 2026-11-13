using Meshstead.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Meshstead.Web.Tests;

/// <summary>
/// Pins what the live database already holds. <c>IdentityMigrator</c> runs at every startup, so moving or
/// renaming any of these would make EF try to apply the migration again, or look in the wrong history table.
/// </summary>
[Collection("meshstead")]
public class IdentityMigrationPinTests(MeshsteadFixture f)
{
    private const string InitialMigration = "20261110034530_InitialIdentity";

    [Fact]
    public void the_context_has_exactly_the_one_migration_the_live_database_applied()
    {
        using var scope = f.Host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();

        db.Database.GetMigrations().ShouldBe([InitialMigration]);
    }

    [Fact]
    public void the_schema_is_identity() => IdentityDb.Schema.ShouldBe("identity");

    private static readonly string[] IdentityTables =
    [
        "AspNetRoleClaims", "AspNetRoles", "AspNetUserClaims", "AspNetUserLogins", "AspNetUserPasskeys",
        "AspNetUserRoles", "AspNetUserTokens", "AspNetUsers", "__EFMigrationsHistory",
    ];

    [Fact]
    public async Task the_identity_schema_holds_exactly_the_tables_the_live_database_has()
    {
        await using var conn = new NpgsqlConnection(f.ConnectionString);
        await conn.OpenAsync();
        // Read from information_schema by literal schema name, so a renamed table or schema cannot move the test with it.
        await using var cmd = new NpgsqlCommand("select table_name from information_schema.tables where table_schema = 'identity'", conn);
        var tables = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) tables.Add(reader.GetString(0));

        tables.Order(StringComparer.Ordinal).ShouldBe(IdentityTables);
    }

    [Fact]
    public async Task an_already_migrated_database_has_nothing_pending_and_migrating_again_changes_nothing()
    {
        // The fixture's database was migrated at host startup, so this is the state a deployed database is in at every restart.
        using var scope = f.Host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
        (await db.Database.GetPendingMigrationsAsync()).ShouldBeEmpty();

        await db.Database.MigrateAsync();

        (await db.Database.GetAppliedMigrationsAsync()).ShouldBe([InitialMigration]);
        await using var conn = new NpgsqlConnection(f.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""select count(*) from identity."__EFMigrationsHistory" """, conn);
        ((long)(await cmd.ExecuteScalarAsync())!).ShouldBe(1);
    }

    [Fact]
    public async Task the_startup_migration_recorded_itself_in_the_history_table_in_the_identity_schema()
    {
        using var scope = f.Host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDb>();
        (await db.Database.GetAppliedMigrationsAsync()).ShouldBe([InitialMigration]);

        // Read the table by its literal name, not through EF, so a changed history-table setting cannot move the test with it.
        await using var conn = new NpgsqlConnection(f.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""select "MigrationId" from identity."__EFMigrationsHistory" """, conn);
        var ids = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) ids.Add(reader.GetString(0));

        ids.ShouldBe([InitialMigration]);
    }
}
