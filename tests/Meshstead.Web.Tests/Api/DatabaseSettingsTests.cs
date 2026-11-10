using Alba;
using Marten;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Wolverine;

namespace Meshstead.Web.Tests.Api;

public class DatabaseSettingsTests
{
    private static IConfiguration Config(string? schema)
    {
        var settings = new Dictionary<string, string?>();
        if (schema is not null) settings["Meshstead:Database:Schema"] = schema;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void the_schema_defaults_to_meshstead(string? value) =>
        DatabaseSettings.Schema(Config(value)).ShouldBe("meshstead");

    [Fact]
    public void a_configured_schema_is_used() =>
        DatabaseSettings.Schema(Config(" porchlight ")).ShouldBe("porchlight");

    [Theory]
    [InlineData("Porchlight")]
    [InlineData("1schema")]
    [InlineData("a-b")]
    [InlineData("a;drop schema public")]
    [InlineData("a b")]
    public void a_schema_that_is_not_a_plain_lower_case_identifier_is_refused(string value) =>
        Should.Throw<InvalidOperationException>(() => DatabaseSettings.Schema(Config(value))).Message
            .ShouldContain("Meshstead:Database:Schema must be a lower-case Postgres identifier");
}

[Collection("meshstead")]
public class DatabaseSchemaHostTests(MeshsteadFixture fixture)
{
    private static async Task<string[]> Schemas(string connectionString, string table = "mt_events")
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "select distinct table_schema from information_schema.tables where table_name = @table order by 1", conn);
        cmd.Parameters.AddWithValue("table", table);
        await using var reader = await cmd.ExecuteReaderAsync();
        var found = new List<string>();
        while (await reader.ReadAsync()) found.Add(reader.GetString(0));
        return found.ToArray();
    }

    [Fact]
    public async Task a_new_install_keeps_its_data_in_the_meshstead_schema()
    {
        fixture.Host.Services.GetRequiredService<IDocumentStore>().Options.DatabaseSchemaName.ShouldBe("meshstead");
        (await Schemas(fixture.ConnectionString)).ShouldBe(["meshstead"]);
        // Wolverine's message tables share Marten's schema, so one setting moves both.
        (await Schemas(fixture.ConnectionString, "wolverine_incoming_envelopes")).ShouldBe(["meshstead"]);
    }

    [Fact]
    public async Task an_install_that_was_called_porchlight_keeps_its_schema_through_configuration()
    {
        // A throwaway database in the same server: the host creates it, and nothing else is in it.
        var database = "meshstead_schema_" + Guid.NewGuid().ToString("N")[..12];
        var conn = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = database }.ConnectionString;
        try
        {
            await using (var host = await AlbaHost.For<Program>(x =>
            {
                x.UseSetting("ConnectionStrings:Meshstead", conn);
                x.UseSetting("Meshstead:Database:Schema", "porchlight");
                x.UseSetting("Meshstead:DataDir", fixture.DataDir);
                x.UseSetting("Meshstead:PublicUrl", "https://meshstead.test");
                x.UseSetting("Meshstead:SetupToken", MeshsteadFixture.SetupToken);
                x.ConfigureServices(services =>
                {
                    services.DisableAllExternalWolverineTransports();
                    services.RunWolverineInSoloMode();
                });
            }))
            {
                host.Services.GetRequiredService<IDocumentStore>().Options.DatabaseSchemaName.ShouldBe("porchlight");
            }

            (await Schemas(conn)).ShouldBe(["porchlight"]);
            (await Schemas(conn, "wolverine_incoming_envelopes")).ShouldBe(["porchlight"]);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(fixture.ConnectionString);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"drop database if exists \"{database}\" with (force)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
