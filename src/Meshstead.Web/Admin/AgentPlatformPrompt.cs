using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Agents;
using Meshstead.Orgs;
using Meshstead.Skills;
using Meshstead.Turns;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>What every agent is told about the system it runs in, assembled for one agent: the blocks, the name line, the tail note's shape, and the rule an agent is told on a turn it may pass.</summary>
public sealed record PlatformPromptView(string NameLine, IReadOnlyList<PromptBlock> Blocks, string TailExample, string ListeningExample);

public static class AgentPlatformPromptEndpoint
{
    // The "This turn" note that every turn ends with, in its shape with placeholders — not a real person.
    private const string ThisTurnExample =
        "## This turn\nYou are talking with {speaker}. Also here: {others}.\nIt is {date and time} in {zone}, {speaker}'s time zone.";

    /// <summary>
    /// The platform prompt for an agent of the caller's org; an empty 404 for an agent that does not exist or is another org's (not
    /// told apart). The caller is the caller middleware's (<c>[NotBody] Person caller</c>).
    /// </summary>
    // Idiom deviation: the agent is still loaded by hand and refused with an empty IResult 404 (plan 2026-11-16, Task 1.3: this file
    // gets only the caller here); Task 2.4 moves the load to [Entity] with a Validate for the other org and returns the view itself.
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/agents/{id}/platform-prompt")]
    public static async Task<IResult> Get(string id, [NotBody] Person caller, IQuerySession session, ISandboxShape shape, CancellationToken ct)
    {
        var agent = await session.LoadAsync<AgentDefinition>(id, ct);
        if (agent is null || agent.OrgId != caller.OrgId) return Results.NotFound();

        var orgName = (await session.LoadAsync<Organization>(agent.OrgId, ct))?.Name ?? "";
        IReadOnlyList<PromptBlock> blocks = PlatformPrompt.For(agent.Tools, toolsOffered: agent.Tools.Count > 0, machineContainers: agent.MachineContainers,
            microVmContainers: await shape.MicroVmContainersAsync(ct));
        // The skills block lists the conversation's skills, so the admin view shows its sentences with a placeholder line.
        if (agent.Tools.Contains(SkillTools.View))
            blocks = [.. blocks, new PromptBlock(PlatformPrompt.SkillsKey, "Skills", PlatformPrompt.SkillsPreview(agent.Tools))];
        return Results.Ok(new PlatformPromptView(
            PromptBuilder.NameLine(agent, orgName),
            blocks,
            ThisTurnExample + "\n" + PromptBuilder.AnchorExample + "\n\n" + PromptBuilder.OthersNote("{your role}", [new RoomMate("{id}", "{name}", "{role}", ["{tool}"])]),
            PromptBuilder.ListeningExample));
    }
}
