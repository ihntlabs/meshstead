using Meshstead.Jobs;
using Meshstead.Skills;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>skill_manage</c>: saves or changes one of the agent's skills in this conversation's room (<see cref="SkillCommands.ManageAsync"/>),
/// as the agent, for the turn's speaker, carrying what the call's turn had read (<see cref="ToolCallScope"/>). A change it made is
/// proposed as a <see cref="SkillChangeOutput"/>, which becomes the turn's notice. A <see cref="ToolEffect.Write"/>, so each call is
/// claimed and runs once. It asks for approval only in a turn that has read content from outside (Ruling 32), and then only where other
/// people's words could be kept as instructions: anywhere but the speaker's own message in their private chat, where only a delete
/// asks (friction slice 2, owner ruling 2026-11-18). Every other change is shown with its notice instead.
/// </summary>
public sealed class SkillManageTool : ITool
{
    /// <summary>
    /// What the answer of a change kept with no card after outside content adds, so the agent tells the person what was kept: there is no
    /// Skills page yet, so asking the agent is how a person removes it.
    /// </summary>
    internal const string KeptAfterOutside =
        ". It was kept after outside content in this reply, so tell the person what you saved; they can ask you to change or remove it.";

    public ToolDefinition Definition { get; } =
        new(SkillTools.Manage, SkillTools.ManageDescription, SkillTools.ManageSchema, ToolEffect.Write, TimeSpan.FromSeconds(10), Group: ToolGroups.Skills);

    /// <summary>
    /// Ruling 32: a call from a turn that has read content from outside (<see cref="ToolCallScope.ReadOutside"/>) waits for its
    /// speaker, on a card that says what it would do (<see cref="SkillCommands.CardReason"/>) and shows its arguments, unless it is the
    /// speaker's own message in their private chat (<see cref="JobTools.InPrivateChatBySpeaker"/>) and not a delete: only their own words
    /// are there to keep, so it is kept with its notice. A shared room, another person's message, an agent's turn and a job's run still
    /// ask. The card is the speaker's (only they approve; they or an admin may deny), and it offers no "for this reply" and no "always": a
    /// person sees every such change before it is kept. Nobody is asked about a call the store refuses whatever a person says: one whose
    /// arguments won't do, or one from a turn that read something private outside the speaker's own private room (Ruling 1). It
    /// runs, and fails with the store's own sentence, its result narrowed as any such refusal's is.
    /// </summary>
    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var scope = services.GetRequiredService<ToolCallScope>();
        var refusedAnyway = SkillUse.Of(ctx).RefusesPrivateRead(scope.ReadPrivate);
        var reason = Asks(call, ctx, scope) && !refusedAnyway ? SkillCommands.CardReason(call.ArgumentsJson) : null;
        return Task.FromResult(reason is null ? null : new ApprovalNeed(reason, Scope.Person(ctx.Speaker)));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var scope = services.GetRequiredService<ToolCallScope>();
        var asks = Asks(call, ctx, scope);
        // A person approved this call on its card after seeing it, or it needed none: what the turn read from outside no longer refuses
        // it. Every other rule of the store (the room, what the turn read privately, the arguments, the name, the limits) still applies.
        // Kept with no card after outside content: the version and the skill are marked, so a later view of it marks its chat (I1c).
        var write = new SkillWrite(SkillUse.Of(ctx), SkillAuthor.Agent, ctx.Speaker, ctx.Thread, ctx.Turn, call.CallId, scope.SourceTags,
            scope.ReadPrivate, asks && !scope.Approved, FromOutside: scope.ReadOutside && !asks);
        var answer = await SkillCommands.ManageAsync(services.GetRequiredService<SkillStore>(), write, call.ArgumentsJson, ct);
        // Kept with no card after outside content: the answer says so, so the agent tells the person.
        if (answer.Ok && scope.ReadOutside && !asks) answer = answer with { Text = answer.Text + KeptAfterOutside };
        var result = SkillResults.Of(answer, ctx);
        return answer is { Ok: true, ChangeId: { } change } ? result with { Outputs = [new SkillChangeOutput(change)] } : result;
    }

    /// <summary>
    /// Whether the call waits for its speaker (before the store's own checks): the turn read from outside, and it is not the speaker's own
    /// message in their private chat, or it is a delete there.
    /// </summary>
    private static bool Asks(ToolCall call, TurnContext ctx, ToolCallScope scope) =>
        scope.ReadOutside && (!JobTools.InPrivateChatBySpeaker(ctx) || SkillCommands.IsDelete(call.ArgumentsJson));
}
