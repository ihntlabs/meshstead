using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Marten;

namespace Meshstead.Web.Memories;

public sealed record MemoryImportRequest(
    string? Content,
    string? Format = null,
    bool AllAgents = true,
    string? AgentId = null,
    bool IncludeLearned = true);

public sealed record MemoryImportPreviewView(
    int TotalCount,
    int AddCount,
    int DuplicateCount,
    int TooLongCount,
    int OverLimitCount,
    int RemainingCapacity,
    IReadOnlyList<MemoryImportPreviewItem> Items,
    bool Truncated);

public sealed record MemoryImportResultView(
    int AddedCount,
    int DuplicateCount,
    int TooLongCount,
    int OverLimitCount,
    int RemainingCapacity,
    IReadOnlyList<MemoryView> AddedMemories);

public sealed record MemoryImportContext(
    IReadOnlyList<Memory> ExistingMemories,
    IReadOnlyDictionary<string, AgentDefinition> ActiveAgents,
    IReadOnlySet<Guid> CallerGroupIds,
    ExternalMemoryConfig? ExternalConfig,
    IReadOnlyDictionary<string, string?>? ScrubbedExternalTexts);

internal static class MemoryImportValidation
{
    public const int MaxPayloadBytes = 512 * 1024;
    public const int MaxPreviewItems = 200;

    public static async Task<MemoryImportContext> LoadContextAsync(
        MemoryImportRequest? request,
        Person caller,
        MemoryStore memories,
        IQuerySession session,
        IEnumerable<IKnownSecrets>? secrets,
        bool prepareExternalScrub,
        CancellationToken ct)
    {
        var org = new OrgId(caller.OrgId);
        var person = new PersonId(caller.Id);
        var existing = await memories.ListForAsync(org, person, ct);

        var batch = session.CreateBatchQuery();
        var agentsTask = batch.Query<AgentDefinition>()
            .Where(a => a.OrgId == caller.OrgId && a.ArchivedAt == null && (a.OwnerPersonId == null || a.OwnerPersonId == caller.Id))
            .ToList();
        var groupsTask = caller.Role == OrgRole.Admin
            ? null
            : batch.Query<OrgGroup>()
                .Where(g => g.OrgId == caller.OrgId && g.Members.Contains(caller.Id))
                .Select(g => g.Id)
                .ToList();
        var extConfigTask = prepareExternalScrub
            ? batch.Load<ExternalMemoryConfig>(caller.OrgId)
            : null;

        await batch.Execute(ct);

        var activeAgents = (await agentsTask).ToDictionary(a => a.Id, StringComparer.Ordinal);
        IReadOnlySet<Guid> callerGroups = groupsTask is null
            ? new HashSet<Guid>()
            : (await groupsTask).ToHashSet();
        var externalConfig = extConfigTask is null ? null : await extConfigTask;

        Dictionary<string, string?>? scrubbed = null;
        if (prepareExternalScrub
            && externalConfig is { ProviderKind: not ExternalMemoryProviderKind.None }
            && secrets is not null
            && request is not null
            && ValidateRequest(request, caller, activeAgents, callerGroups) == WolverineContinue.NoProblems)
        {
            var candidates = MemoryImportParser.Parse(request.Content, request.Format, request.IncludeLearned);
            var plan = MemoryImportPlanner.Plan(candidates, existing, request.AllAgents, request.AgentId);
            scrubbed = new Dictionary<string, string?>(plan.ToAdd.Count, StringComparer.Ordinal);
            foreach (var item in plan.ToAdd)
            {
                if (!scrubbed.ContainsKey(item.Text))
                    scrubbed[item.Text] = await MemoryQueryScrubber.ScrubAsync(item.Text, secrets, ct);
            }
        }

        return new MemoryImportContext(existing, activeAgents, callerGroups, externalConfig, scrubbed);
    }

    public static ProblemDetails ValidateRequest(
        MemoryImportRequest? request,
        Person caller,
        IReadOnlyDictionary<string, AgentDefinition> activeAgents,
        IReadOnlySet<Guid> callerGroupIds)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Content))
            return Refusals.BadRequest("Paste or upload memories to import.");

        if (Encoding.UTF8.GetByteCount(request.Content) > MaxPayloadBytes)
            return Refusals.BadRequest("Import payload exceeds the 512 KB limit.");

        if (!MemoryImportParser.TryParseFormat(request.Format, out var format))
            return Refusals.BadRequest($"Unsupported import format '{request.Format}'.");

        if (format == MemoryImportFormat.Json)
        {
            try
            {
                _ = MemoryImportParser.Parse(request.Content, MemoryImportFormat.Json, request.IncludeLearned);
            }
            catch (JsonException)
            {
                return Refusals.BadRequest("Invalid JSON import payload.");
            }
        }

        if (!request.AllAgents)
        {
            var agentId = request.AgentId?.Trim();
            if (string.IsNullOrEmpty(agentId))
                return Refusals.BadRequest("Choose an agent or select all agents.");
            if (!activeAgents.TryGetValue(agentId, out var agent))
                return Refusals.BadRequest("Selected agent does not exist in this organization.");
            if (!GroupAccess.CanAccessAgent(agent, caller.Id, caller.Role, callerGroupIds))
                return Refusals.Forbidden();
        }

        return WolverineContinue.NoProblems;
    }
}

public static class PreviewImportMyMemoriesEndpoint
{
    public static Task<MemoryImportContext> LoadAsync(
        MemoryImportRequest? request,
        [NotBody] Person caller,
        MemoryStore memories,
        IQuerySession session,
        CancellationToken ct) =>
        MemoryImportValidation.LoadContextAsync(request, caller, memories, session, secrets: null, prepareExternalScrub: false, ct);

    public static ProblemDetails Validate(
        MemoryImportRequest? request,
        [NotBody] Person caller,
        [NotBody] MemoryImportContext context) =>
        MemoryImportValidation.ValidateRequest(request, caller, context.ActiveAgents, context.CallerGroupIds);

    /// <summary>Parses and plans a memory import without writing anything, returning counts and up to 200 preview rows.</summary>
    [NonTransactional]
    [WolverinePost("/api/me/memories/import/preview")]
    public static MemoryImportPreviewView Post(
        MemoryImportRequest request,
        [NotBody] MemoryImportContext context)
    {
        var candidates = MemoryImportParser.Parse(request.Content, request.Format, request.IncludeLearned);
        var plan = MemoryImportPlanner.Plan(candidates, context.ExistingMemories, request.AllAgents, request.AgentId);
        var items = plan.Items.Take(MemoryImportValidation.MaxPreviewItems).ToList();
        return new MemoryImportPreviewView(
            plan.TotalCount,
            plan.AddCount,
            plan.DuplicateCount,
            plan.TooLongCount,
            plan.OverLimitCount,
            plan.RemainingCapacity,
            items,
            plan.Items.Count > MemoryImportValidation.MaxPreviewItems);
    }
}

public static class ImportMyMemoriesEndpoint
{
    public static Task<MemoryImportContext> LoadAsync(
        MemoryImportRequest? request,
        [NotBody] Person caller,
        MemoryStore memories,
        IQuerySession session,
        IEnumerable<IKnownSecrets> secrets,
        CancellationToken ct) =>
        MemoryImportValidation.LoadContextAsync(request, caller, memories, session, secrets, prepareExternalScrub: true, ct);

    public static ProblemDetails Validate(
        MemoryImportRequest? request,
        [NotBody] Person caller,
        [NotBody] MemoryImportContext context) =>
        MemoryImportValidation.ValidateRequest(request, caller, context.ActiveAgents, context.CallerGroupIds);

    /// <summary>Imports non-duplicate, in-capacity memories for the caller and queues scrubbed external memory syncs.</summary>
    [WolverinePost("/api/me/memories/import")]
    public static (MemoryImportResultView, IEnumerable<IMartenOp>, OutgoingMessages) Post(
        MemoryImportRequest request,
        [NotBody] Person caller,
        [NotBody] MemoryImportContext context,
        TimeProvider clock)
    {
        var candidates = MemoryImportParser.Parse(request.Content, request.Format, request.IncludeLearned);
        var plan = MemoryImportPlanner.Plan(candidates, context.ExistingMemories, request.AllAgents, request.AgentId);

        var scope = Scope.Person(new PersonId(caller.Id)).ToString();
        var baseAt = KnownQuery.Micro(clock.GetUtcNow());
        var ops = new List<IMartenOp>(plan.ToAdd.Count);
        var added = new List<MemoryView>(plan.ToAdd.Count);
        var outgoing = new OutgoingMessages();

        var extScopeKey = context.ExternalConfig is { ProviderKind: not ExternalMemoryProviderKind.None } cfg
            ? ExternalMemoryScopeKey.ForPrivate(caller.OrgId, caller.Id, cfg.BankPrefix)
            : null;

        for (var i = 0; i < plan.ToAdd.Count; i++)
        {
            var item = plan.ToAdd[i];
            var memory = new Memory
            {
                Id = Guid.NewGuid(),
                OrgId = caller.OrgId,
                Scope = scope,
                Text = item.Text,
                SavedBy = caller.Id,
                Agent = item.Agent,
                AllAgents = item.AllAgents,
                At = baseAt.AddTicks(-i * 10),
                ThreadId = null,
            };
            ops.Add(MartenOps.Insert(memory));
            added.Add(MemoryView.Of(memory));

            if (extScopeKey is not null
                && context.ScrubbedExternalTexts is not null
                && context.ScrubbedExternalTexts.TryGetValue(item.Text, out var scrubbed)
                && scrubbed is not null)
            {
                outgoing.Add(new SyncExternalMemory(
                    caller.OrgId,
                    extScopeKey,
                    scrubbed,
                    string.IsNullOrEmpty(item.Agent) ? null : item.Agent,
                    null,
                    memory.At,
                    DocumentId: ExternalMemoryDocumentId.ForNote(memory.Id)));
            }
        }

        var remainingAfter = Math.Max(0, plan.RemainingCapacity - added.Count);
        var view = new MemoryImportResultView(
            added.Count,
            plan.DuplicateCount,
            plan.TooLongCount,
            plan.OverLimitCount,
            remainingAfter,
            added);

        return (view, ops, outgoing);
    }
}
