using Meshstead.Skills;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>skill_manage</c>: saves or changes one of the agent's skills in this conversation's room (<see cref="SkillCommands.ManageAsync"/>),
/// as the agent, for the turn's speaker, carrying what the call's turn had read (<see cref="ToolCallScope"/>). A change it made is
/// proposed as a <see cref="SkillChangeOutput"/>, which becomes the turn's notice. A <see cref="ToolEffect.Write"/>, so each call is
/// claimed and runs once. It asks for approval only in a turn that has read content from outside (Ruling 32); every other change is
/// shown with Undo instead.
/// </summary>
public sealed class SkillManageTool : ITool
{
    public ToolDefinition Definition { get; } =
        new(SkillTools.Manage, SkillTools.ManageDescription, SkillTools.ManageSchema, ToolEffect.Write, TimeSpan.FromSeconds(10));

    /// <summary>
    /// Ruling 32: a call from a turn that has read content from outside (<see cref="ToolCallScope.ReadOutside"/>) waits for its
    /// speaker, on a card that says what it would do (<see cref="SkillCommands.CardReason"/>) and shows its arguments. The card is the
    /// speaker's (only they approve; they or an admin may deny), and it offers no "for this reply" and no "always": a person sees
    /// every such change before it is kept. Nobody is asked about a call the store refuses whatever a person says: one whose
    /// arguments won't do, or one from a turn that read something private outside the speaker's own private room (Ruling 1). It
    /// runs, and fails with the store's own sentence, its result narrowed as any such refusal's is.
    /// </summary>
    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var scope = services.GetRequiredService<ToolCallScope>();
        var refusedAnyway = scope.ReadPrivate && SkillUse.Of(ctx).PrivatePerson is null;
        var reason = scope.ReadOutside && !refusedAnyway ? SkillCommands.CardReason(call.ArgumentsJson) : null;
        return Task.FromResult(reason is null ? null : new ApprovalNeed(reason, Scope.Person(ctx.Speaker)));
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var scope = services.GetRequiredService<ToolCallScope>();
        // A person approved this call on its card after seeing it: what the turn read from outside no longer refuses it. Every other
        // rule of the store (the room, what the turn read privately, the arguments, the name, the limits) still applies.
        var write = new SkillWrite(SkillUse.Of(ctx), SkillAuthor.Agent, ctx.Speaker, ctx.Thread, ctx.Turn, call.CallId, scope.SourceTags,
            scope.ReadPrivate, scope.ReadOutside && !scope.Approved);
        var answer = await SkillCommands.ManageAsync(services.GetRequiredService<SkillStore>(), write, call.ArgumentsJson, ct);
        var result = SkillResults.Of(answer, ctx);
        return answer is { Ok: true, ChangeId: { } change } ? result with { Outputs = [new SkillChangeOutput(change)] } : result;
    }
}
