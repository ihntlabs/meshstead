using System.Diagnostics;
using System.Text;
using Marten;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// The scan other leak tests rely on must be able to find a secret in each kind of place, in each form: an empty answer from it means
/// nothing was there. The marker is made up and shaped like no well-known key.
/// </summary>
[Collection("meshstead")]
public class SecretScanTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Marker = "zsc-PLAIN-scan-probe/9Qw3Er5Ty7Ui+";

    [Fact]
    public async Task the_scan_finds_a_secret_in_a_document_a_column_a_byte_column_a_log_and_a_span_in_each_form()
    {
        // Given the marker in a document, in a text column as its hex (upper case) and its percent-encoding, in a byte column, in a log line and in a span
        var schema = f.Host.DocumentStore().Options.DatabaseSchemaName;
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        await Run(connection, $"create table if not exists {schema}.scan_probe (t text, b bytea)");
        try
        {
            await using (var session = f.Host.DocumentStore().LightweightSession())
            {
                session.Store(new Meshstead.Tools.SharedList { Id = Guid.NewGuid(), Name = Marker });
                await session.SaveChangesAsync();
            }
            await Run(connection, $"insert into {schema}.scan_probe values (@hex, @bytes), (@pct, null)",
                ("hex", Convert.ToHexString(Encoding.UTF8.GetBytes(Marker))), ("bytes", Encoding.UTF8.GetBytes(Marker)), ("pct", Uri.EscapeDataString(Marker)));
            f.Host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("probe").LogInformation("held {Marker}", Marker);
            using var recording = f.Spans.Record();
            using (var source = new ActivitySource("Marten"))
            using (var span = source.StartActivity("probe"))
                span?.SetTag("held", Marker);

            // When the scan looks everywhere for it
            var found = await f.EverywhereAsync(Marker, recording);

            // Then it is found in each place, and nowhere it was not put
            found.Columns.Keys.ShouldContain($"{schema}.scan_probe.t");
            found.Columns[$"{schema}.scan_probe.t"].ShouldBe(2, "the hex and the percent-encoded form, both");
            found.Columns[$"{schema}.scan_probe.b"].ShouldBe(1);
            found.Columns.Keys.ShouldContain(k => k.StartsWith($"{schema}.mt_doc_sharedlist.", StringComparison.Ordinal));
            found.Logs.ShouldBeGreaterThan(0);
            found.SpansSeen.ShouldBe(1);
            found.Spans.ShouldBe(1);
            found.Columns.Keys.ShouldNotContain(k => k.Contains("mt_doc_person", StringComparison.Ordinal));
        }
        finally
        {
            await Run(connection, $"drop table if exists {schema}.scan_probe");
        }
    }

    [Fact]
    public async Task the_scan_finds_nothing_when_the_secret_is_nowhere()
    {
        var found = await f.EverywhereAsync(Marker);
        found.FoundNothing.ShouldBeTrue(string.Join("; ", found.Places));
    }

    private static async Task Run(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }
}
