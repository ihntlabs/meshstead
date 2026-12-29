using System.Data;
using Marten;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

public sealed record TableStorageRow(
    string TableName,
    long TotalBytes,
    long TableBytes,
    long IndexBytes,
    long LiveRows,
    long DeadRows,
    DateTimeOffset? LastAutovacuum);

public sealed record DatabaseStorageView(
    long DatabaseTotalBytes,
    long MeasuredTablesBytes,
    int TableCount,
    IReadOnlyList<TableStorageRow> Tables);

/// <summary>
/// Read-only PostgreSQL table storage and autovacuum snapshot for admins.
/// </summary>
public static class AdminDatabaseStorageEndpoint
{
    public const int TopTableLimit = 30;

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/storage")]
    public static async Task<DatabaseStorageView> Get(
        IQuerySession session,
        [NotBody] Person caller,
        CancellationToken ct)
    {
        var schemaName = session.DocumentStore.Options.DatabaseSchemaName;
        var conn = session.Connection
            ?? throw new InvalidOperationException("Query session has no active database connection.");

        var openedHere = conn.State != ConnectionState.Open;
        if (openedHere)
            await conn.OpenAsync(ct);

        try
        {
            long databaseTotalBytes;
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT pg_database_size(current_database())::bigint;";
                var scalar = await cmd.ExecuteScalarAsync(ct);
                databaseTotalBytes = scalar is null or DBNull ? 0L : Convert.ToInt64(scalar);
            }

            int tableCount;
            long measuredTablesBytes;
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT COUNT(*)::int,
                           COALESCE(SUM(pg_total_relation_size(relid)), 0)::bigint
                    FROM pg_catalog.pg_stat_user_tables
                    WHERE schemaname = @schema;
                    """;
                var p = cmd.CreateParameter();
                p.ParameterName = "schema";
                p.Value = schemaName;
                cmd.Parameters.Add(p);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    tableCount = reader.GetInt32(0);
                    measuredTablesBytes = reader.GetInt64(1);
                }
                else
                {
                    tableCount = 0;
                    measuredTablesBytes = 0L;
                }
            }

            var tables = new List<TableStorageRow>(TopTableLimit);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"""
                    SELECT relname,
                           pg_total_relation_size(relid)::bigint,
                           pg_relation_size(relid)::bigint,
                           pg_indexes_size(relid)::bigint,
                           COALESCE(n_live_tup, 0)::bigint,
                           COALESCE(n_dead_tup, 0)::bigint,
                           last_autovacuum
                    FROM pg_catalog.pg_stat_user_tables
                    WHERE schemaname = @schema
                    ORDER BY pg_total_relation_size(relid) DESC, relname ASC
                    LIMIT {TopTableLimit};
                    """;
                var p = cmd.CreateParameter();
                p.ParameterName = "schema";
                p.Value = schemaName;
                cmd.Parameters.Add(p);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    DateTimeOffset? lastAutovacuum = null;
                    if (!reader.IsDBNull(6))
                    {
                        var raw = reader.GetValue(6);
                        lastAutovacuum = raw switch
                        {
                            DateTimeOffset dto => dto.ToUniversalTime(),
                            DateTime dt => new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)),
                            _ => null,
                        };
                    }

                    tables.Add(new TableStorageRow(
                        reader.GetString(0),
                        reader.GetInt64(1),
                        reader.GetInt64(2),
                        reader.GetInt64(3),
                        reader.GetInt64(4),
                        reader.GetInt64(5),
                        lastAutovacuum));
                }
            }

            return new DatabaseStorageView(databaseTotalBytes, measuredTablesBytes, tableCount, tables);
        }
        finally
        {
            if (openedHere && conn.State == ConnectionState.Open)
                await conn.CloseAsync();
        }
    }
}
