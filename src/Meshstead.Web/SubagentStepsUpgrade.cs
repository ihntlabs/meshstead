using System.Text.Json;
using Marten;
using Marten.Schema;
using Meshstead.Agents;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Microsoft.Extensions.Logging;

namespace Meshstead.Web;

/// <summary>
/// One-time idempotent startup migration extracting legacy embedded <c>Steps</c> arrays from
/// <c>mt_doc_subagentrun</c> into standalone <see cref="SubagentStepRecord"/> documents and stripping
/// the legacy <c>Steps</c> key from <c>mt_doc_subagentrun.data</c>.
/// </summary>
public sealed class SubagentStepsUpgradeInitialData(ILogger<SubagentStepsUpgradeInitialData> log) : IInitialData
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public async Task Populate(IDocumentStore store, CancellationToken cancellation) =>
        await RunAsync(store, cancellation, log);

    public static async Task<int> RunAsync(IDocumentStore store, CancellationToken ct, ILogger? log = null)
    {
        var schema = store.Options.DatabaseSchemaName;
        var runTable = $"{schema}.mt_doc_subagentrun";

        var migratedRuns = new List<Guid>();
        var migratedSteps = 0;

        var legacyRows = new List<(Guid RunId, Guid OrgId, Guid RoomId, Guid ParentThreadId, string StepsJson)>();
        await using (var conn = store.Storage.Database.CreateConnection())
        {
            await conn.OpenAsync(ct);
            await using var select = conn.CreateCommand();
            select.CommandText = $"""
                SELECT id,
                       COALESCE(data->>'OrgId', data->>'orgId', ''),
                       COALESCE(data->>'RoomId', data->>'roomId', ''),
                       COALESCE(data->>'ParentThreadId', data->>'parentThreadId', ''),
                       COALESCE(data->'Steps', data->'steps')
                FROM {runTable}
                WHERE jsonb_typeof(COALESCE(data->'Steps', data->'steps')) = 'array'
                  AND jsonb_array_length(COALESCE(data->'Steps', data->'steps')) > 0
                """;
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var runId = reader.GetGuid(0);
                Guid.TryParse(reader.GetString(1), out var orgId);
                Guid.TryParse(reader.GetString(2), out var roomId);
                Guid.TryParse(reader.GetString(3), out var parentThreadId);
                var stepsJson = reader.GetString(4);
                legacyRows.Add((runId, orgId, roomId, parentThreadId, stepsJson));
            }
        }

        if (legacyRows.Count == 0)
            return 0;

        await using var session = store.LightweightSession();

        foreach (var (runId, orgId, roomId, parentThreadId, stepsJson) in legacyRows)
        {
            var legacySteps = JsonSerializer.Deserialize<List<LegacySubagentStep>>(stepsJson, JsonOptions);
            if (legacySteps is null || legacySteps.Count == 0)
                continue;

            foreach (var step in legacySteps)
            {
                session.Store(new SubagentStepRecord
                {
                    Id = SubagentStepRecord.IdFor(runId, step.Step),
                    RunId = runId,
                    OrgId = orgId,
                    RoomId = roomId,
                    ParentThreadId = parentThreadId,
                    Step = step.Step,
                    AssistantText = step.AssistantText,
                    Reasoning = step.Reasoning,
                    Calls = step.Calls ?? [],
                    Usage = step.Usage,
                    At = step.At,
                });
                migratedSteps++;
            }
            migratedRuns.Add(runId);
        }

        if (migratedRuns.Count == 0)
            return 0;

        session.QueueSqlCommand($"UPDATE {runTable} SET data = data - 'Steps' WHERE id = ANY(?)", (object)migratedRuns.ToArray());
        await session.SaveChangesAsync(ct);

        log?.LogInformation(
            "Migrated {StepCount} legacy embedded subagent steps across {RunCount} runs into SubagentStepRecord.",
            migratedSteps, migratedRuns.Count);

        return migratedSteps;
    }

    private sealed class LegacySubagentStep
    {
        public int Step { get; set; }
        public string? AssistantText { get; set; }
        public string? Reasoning { get; set; }
        public List<SubagentCall>? Calls { get; set; }
        public TokenUsage? Usage { get; set; }
        public DateTimeOffset At { get; set; }
    }
}
