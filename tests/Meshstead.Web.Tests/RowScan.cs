using Npgsql;

namespace Meshstead.Web.Tests;

/// <summary>
/// The SQL scan the erasure tests share (moved, unchanged, from <c>LifecycleLeakTests</c>, with an optional table prefix): how many
/// rows hold a marker anywhere in their JSON.
/// </summary>
public static class RowScan
{
    /// <summary>
    /// Rows of every Marten document table, and of the event table, whose JSON holds <paramref name="marker"/>. With
    /// <paramref name="tablePrefix"/> (<c>mt_doc_skill</c>), only the tables whose name starts with it (the event table is then not scanned).
    /// </summary>
    public static async Task<long> RowsHoldingAsync(this MeshsteadFixture f, string marker, string? tablePrefix = null)
    {
        var schema = f.Host.DocumentStore().Options.DatabaseSchemaName;
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand(
            "select table_name from information_schema.tables where table_schema = @schema and (table_name like 'mt_doc_%' or table_name = 'mt_events')", connection))
        {
            list.Parameters.AddWithValue("schema", schema);
            await using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        }
        if (tablePrefix is null)
        {
            tables.ShouldContain("mt_events");
            tables.Count.ShouldBeGreaterThan(10, "the scan must see the document tables, or it passes by matching nothing");
        }
        else
        {
            tables = [.. tables.Where(t => t.StartsWith(tablePrefix, StringComparison.Ordinal))];
            tables.ShouldNotBeEmpty($"no table starts with {tablePrefix}: the scan would pass by matching nothing");
        }

        long total = 0;
        foreach (var table in tables)
        {
            await using var count = new NpgsqlCommand($"select count(*) from \"{schema}\".\"{table}\" where data::text like @marker", connection);
            count.Parameters.AddWithValue("marker", $"%{marker}%");
            total += (long)(await count.ExecuteScalarAsync())!;
        }
        return total;
    }
}
