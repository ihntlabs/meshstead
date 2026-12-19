using System.Text;
using Marten;
using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Memories;

public sealed record ExportMemoriesData(
    IReadOnlyList<Memory> Memories,
    IReadOnlyList<LearnedMemory>? Learned,
    IReadOnlyDictionary<string, string> AgentNames);

public static class ExportMyMemoriesEndpoint
{
    public static async Task<ExportMemoriesData> LoadAsync(
        [NotBody] Person caller,
        MemoryStore memories,
        LearnedStore learned,
        IQuerySession session,
        CancellationToken ct,
        string? format = null,
        bool includeLearned = false)
    {
        var org = new OrgId(caller.OrgId);
        var person = new PersonId(caller.Id);
        var notes = await memories.ListForAsync(org, person, ct);
        var learnedItems = includeLearned ? await learned.ListForAsync(org, person, ct) : null;

        IReadOnlyDictionary<string, string> agentNames = new Dictionary<string, string>();
        if (IsMarkdown(format))
        {
            var agents = await session.Query<AgentDefinition>()
                .Where(a => a.OrgId == caller.OrgId && (a.OwnerPersonId == null || a.OwnerPersonId == caller.Id))
                .ToListAsync(ct);
            agentNames = agents.ToDictionary(a => a.Id, a => a.DisplayName, StringComparer.Ordinal);
        }

        return new ExportMemoriesData(notes, learnedItems, agentNames);
    }

    public static ProblemDetails Validate(string? format = null)
    {
        if (string.IsNullOrWhiteSpace(format)) return WolverineContinue.NoProblems;
        return format.Trim().ToLowerInvariant() is "json" or "markdown" or "md"
            ? WolverineContinue.NoProblems
            : Refusals.BadRequest("Unsupported export format. Use 'json' or 'markdown'.");
    }

    /// <summary>Exports the caller's own memories (and optionally learned facts) as a downloadable JSON or Markdown file.</summary>
    [NonTransactional]
    [WolverineGet("/api/me/memories/export")]
    public static IResult Get([NotBody] ExportMemoriesData data, TimeProvider clock, string? format = null)
    {
        var exportedAt = clock.GetUtcNow();
        if (IsMarkdown(format))
        {
            var markdown = MemoryExporter.ToMarkdown(data.Memories, exportedAt, data.Learned, data.AgentNames);
            return Results.File(Encoding.UTF8.GetBytes(markdown), "text/markdown; charset=utf-8", "meshstead-memories.md");
        }

        var json = MemoryExporter.ToJson(data.Memories, exportedAt, data.Learned);
        return Results.File(Encoding.UTF8.GetBytes(json), "application/json; charset=utf-8", "meshstead-memories.json");
    }

    private static bool IsMarkdown(string? format) =>
        !string.IsNullOrWhiteSpace(format) && format.Trim().ToLowerInvariant() is "markdown" or "md";
}
