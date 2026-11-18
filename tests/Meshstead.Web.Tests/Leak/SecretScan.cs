using System.Diagnostics;
using System.Text;
using Meshstead.Secrets;
using Npgsql;

namespace Meshstead.Web.Tests.Leak;

/// <summary>Where <see cref="SecretScan.EverywhereAsync"/> found a secret: how many rows of each column, log entries and spans hold it.</summary>
/// <param name="Columns">Rows per <c>schema.table.column</c>, only the places that hold it.</param>
/// <param name="Logs">Captured log entries (messages, scopes, exception texts) that hold it.</param>
/// <param name="Spans">Recorded spans whose name, tags, events (and their tags) or baggage hold it.</param>
/// <param name="SpansSeen">How many spans the recording held: a span scan that saw none proves nothing, so a spec that scans spans asserts this is above zero.</param>
public sealed record ScanResult(IReadOnlyDictionary<string, long> Columns, int Logs, int Spans, int SpansSeen)
{
    /// <summary>Every place it was found, one line each, for a failure message.</summary>
    public IReadOnlyList<string> Places =>
    [
        .. Columns.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}: {c.Value} row(s)"),
        .. Logs > 0 ? [$"logs: {Logs} entr(ies)"] : Array.Empty<string>(),
        .. Spans > 0 ? [$"spans: {Spans}"] : Array.Empty<string>(),
    ];

    public bool FoundNothing => Places.Count == 0;
}

/// <summary>
/// Looks for a secret everywhere the host could have put it: every text, varchar, json, jsonb and bytea column of every table of every
/// schema but the catalogs (Marten's documents and events, Wolverine's envelopes, the identity tables), every captured log entry, and
/// every recorded span's name, tags, events and baggage. It looks for the secret itself, its percent-encoding, and each form
/// <see cref="SecretForms.Encodings"/> lists (hex, base64, base64url). It asserts, on its own, that it saw what it should have seen
/// (the event table, both Wolverine envelope tables, more than ten tables), so an empty answer from the tables means nothing was there.
/// A span scan reports how many spans it saw (<see cref="ScanResult.SpansSeen"/>), for the caller to assert is above zero.
/// </summary>
public static class SecretScan
{
    public static async Task<ScanResult> EverywhereAsync(this MeshsteadFixture f, string secret, SpanRecorder.Recording? recording = null)
    {
        var needles = Needles(secret);
        var columns = new Dictionary<string, long>();

        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();

        var places = new List<(string Schema, string Table, string Column, string Type)>();
        await using (var list = new NpgsqlCommand(
            """
            select c.table_schema, c.table_name, c.column_name, c.data_type
            from information_schema.columns c
            join information_schema.tables t on t.table_schema = c.table_schema and t.table_name = c.table_name and t.table_type = 'BASE TABLE'
            where c.table_schema not in ('pg_catalog', 'information_schema')
              and c.data_type in ('text', 'character varying', 'json', 'jsonb', 'bytea')
            """, connection))
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync()) places.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));

        var tables = places.Select(p => p.Table).Distinct().ToList();
        tables.ShouldContain("mt_events", "the scan did not see the event table");
        tables.ShouldContain("wolverine_incoming_envelopes", "the scan did not see Wolverine's incoming envelopes");
        tables.ShouldContain("wolverine_outgoing_envelopes", "the scan did not see Wolverine's outgoing envelopes");
        tables.Count.ShouldBeGreaterThan(10, "the scan must see the tables, or it passes by matching nothing");

        foreach (var (schema, table, column, type) in places)
        {
            var bytea = type == "bytea";
            // position(), not LIKE: no character of the secret or of its encodings is a wildcard. Compared lower-cased for the
            // forms that match ignoring case (hex); a bytea column is compared as the bytes of the text.
            var tests = new List<string>();
            await using var count = new NpgsqlCommand { Connection = connection };
            for (var i = 0; i < needles.Count; i++)
            {
                var (text, ignoreCase) = needles[i];
                if (bytea)
                {
                    tests.Add($"position(@n{i} in \"{column}\") > 0");
                    count.Parameters.AddWithValue($"n{i}", Encoding.UTF8.GetBytes(text));
                    if (ignoreCase)
                    {
                        tests.Add($"position(@u{i} in \"{column}\") > 0");
                        count.Parameters.AddWithValue($"u{i}", Encoding.UTF8.GetBytes(text.ToUpperInvariant()));
                    }
                }
                else
                {
                    tests.Add(ignoreCase
                        ? $"position(lower(@n{i}) in lower(\"{column}\"::text)) > 0"
                        : $"position(@n{i} in \"{column}\"::text) > 0");
                    count.Parameters.AddWithValue($"n{i}", text);
                }
            }
            count.CommandText = $"select count(*) from \"{schema}\".\"{table}\" where {string.Join(" or ", tests)}";
            var rows = (long)(await count.ExecuteScalarAsync())!;
            if (rows > 0) columns[$"{schema}.{table}.{column}"] = rows;
        }

        var logs = f.Logs.Entries.Count(entry => Holds(entry, needles));

        int spans = 0, seen = 0;
        if (recording is not null)
        {
            var recorded = recording.Spans;
            seen = recorded.Count;
            spans = recorded.Count(span => SpanTexts(span).Any(text => Holds(text, needles)));
        }

        return new ScanResult(columns, logs, spans, seen);
    }

    /// <summary>The secret, its percent-encoding when that differs, and each of <see cref="SecretForms.Encodings"/>, with whether to match ignoring case.</summary>
    private static List<(string Text, bool IgnoreCase)> Needles(string secret)
    {
        var needles = new List<(string, bool)> { (secret, false) };
        var escaped = Uri.EscapeDataString(secret);
        if (escaped != secret) needles.Add((escaped, true));
        needles.AddRange(SecretForms.Encodings(secret).Select(e => (e.Text, e.Comparison == StringComparison.OrdinalIgnoreCase)));
        return needles;
    }

    private static bool Holds(string text, List<(string Text, bool IgnoreCase)> needles) =>
        needles.Any(n => text.Contains(n.Text, n.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

    private static IEnumerable<string> SpanTexts(Activity span) =>
        new[] { span.OperationName, span.DisplayName }
            .Concat(span.TagObjects.SelectMany(t => new[] { t.Key, t.Value?.ToString() ?? "" }))
            .Concat(span.Events.SelectMany(e => new[] { e.Name }.Concat(e.Tags.SelectMany(t => new[] { t.Key, t.Value?.ToString() ?? "" }))))
            .Concat(span.Baggage.SelectMany(b => new[] { b.Key, b.Value ?? "" }));
}
