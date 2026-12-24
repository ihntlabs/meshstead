using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Skills;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>What every agent is told about the system it runs in, assembled for one agent: the blocks, the name line, the tail note's shape, the rule an agent is told on a turn it may pass, and the estimated baseline token budget.</summary>
public sealed record PlatformPromptView(
    string NameLine,
    IReadOnlyList<PromptBlock> Blocks,
    string TailExample,
    string ListeningExample,
    HarnessTokenBudget? Budget = null);

public static class AgentPlatformPromptEndpoint
{
    // The "This turn" note that every turn ends with, in its shape with placeholders — not a real person.
    private const string ThisTurnExample =
        "## This turn\nYou are talking with {speaker}. Also here: {others}.\nIt is {date and time} in {zone}, {speaker}'s time zone.";

    /// <summary>
    /// Loads the agent and the caller's org in one batch. An agent that does not exist or belongs to another org gets the fixed 404
    /// problem (<see cref="Refusals.NotFound"/>, not told apart).
    /// </summary>
    public static async Task<(ProblemDetails, AgentDefinition?, Organization?)> LoadAsync(
        string id, [NotBody] Person caller, IQuerySession session, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var agentRead = batch.Load<AgentDefinition>(id);
        var orgRead = batch.Load<Organization>(caller.OrgId);
        await batch.Execute(ct);
        var agent = await agentRead;
        if (agent is null || agent.OrgId != caller.OrgId || (agent.OwnerPersonId is { } owner && owner != caller.Id)) return (Refusals.NotFound(), null, null);
        return (WolverineContinue.NoProblems, agent, await orgRead);
    }

    /// <summary>
    /// The platform prompt for an agent of the caller's org; the 404 for a missing or foreign-org agent comes from
    /// <see cref="LoadAsync"/>. The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/agents/{id}/platform-prompt")]
    public static async Task<PlatformPromptView> Get(
        [NotBody] AgentDefinition agent, [NotBody] Organization? org, ISandboxShape shape, IToolCatalog catalog, CompactionSettings compaction, CancellationToken ct)
    {
        var orgName = org?.Name ?? "";
        var nameLine = PromptBuilder.NameLine(agent, orgName);
        IReadOnlyList<PromptBlock> blocks = PlatformPrompt.For(agent.Tools, toolsOffered: agent.Tools.Count > 0, machineContainers: agent.MachineContainers,
            microVmContainers: await shape.MicroVmContainersAsync(ct));
        // The skills block lists the conversation's skills, so the admin view shows its sentences with a placeholder line.
        if (agent.Tools.Contains(SkillTools.View))
            blocks = [.. blocks, new PromptBlock(PlatformPrompt.SkillsKey, "Skills", PlatformPrompt.SkillsPreview(agent.Tools))];

        // Exclude dormant conditional per-turn groups (paired devices, mail, calendar) to match DecideNextHandler's fresh-room baseline.
        var baselineToolDefs = catalog.For(agent.Tools)
            .Where(t => !string.Equals(t.Group, ToolGroups.Device, StringComparison.OrdinalIgnoreCase)
                && !NodeAccess.IsDeviceToolName(t.Name)
                && !string.Equals(t.Group, ToolGroups.Mail, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(t.Group, ToolGroups.Calendar, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var toolSearchDef = catalog.For([McpToolSearch.ToolName]).FirstOrDefault();
        var fold = UnifiedToolFolding.Fold(baselineToolDefs, [], [], [], compaction.AssumedWindow, compaction, toolSearchTool: toolSearchDef);
        var budget = HarnessBudget.Compute(nameLine, blocks, fold.OfferedTools, fold.DeferredBuiltInCount);

        return new PlatformPromptView(
            nameLine,
            blocks,
            ThisTurnExample + "\n" + PromptBuilder.AnchorExample + "\n\n" + PromptBuilder.OthersNote("{your role}", [new RoomMate("{id}", "{name}", "{role}", ["{tool}"])]),
            PromptBuilder.ListeningExample,
            budget);
    }
}
