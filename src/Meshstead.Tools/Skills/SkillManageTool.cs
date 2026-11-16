using Meshstead.Skills;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>skill_manage</c>: saves or changes one of the agent's skills in this conversation's room (<see cref="SkillCommands.ManageAsync"/>),
/// as the agent, for the turn's speaker, carrying what the call's turn had read (<see cref="ToolCallScope"/>). A change it made is
/// proposed as a <see cref="SkillChangeOutput"/>, which becomes the turn's notice. A <see cref="ToolEffect.Write"/>, so each call is
/// claimed and runs once; it never asks for approval (every change is shown with Undo instead).
/// </summary>
public sealed class SkillManageTool : ITool
{
    public ToolDefinition Definition { get; } =
        new(SkillTools.Manage, SkillTools.ManageDescription, SkillTools.ManageSchema, ToolEffect.Write, TimeSpan.FromSeconds(10));

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var scope = services.GetRequiredService<ToolCallScope>();
        var write = new SkillWrite(SkillUse.Of(ctx), SkillAuthor.Agent, ctx.Speaker, ctx.Thread, ctx.Turn, call.CallId, scope.SourceTags,
            scope.AudienceHasGuest, scope.ReadPrivate, scope.ReadOutside);
        var answer = await SkillCommands.ManageAsync(services.GetRequiredService<SkillStore>(), write, call.ArgumentsJson, ct);
        var result = SkillResults.Of(answer, ctx);
        return answer is { Ok: true, ChangeId: { } change } ? result with { Outputs = [new SkillChangeOutput(change)] } : result;
    }
}
