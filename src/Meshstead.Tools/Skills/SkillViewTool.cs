using Meshstead.Skills;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>skill_view</c>: reads one of the agent's skills in full, or one of its files, for a skill usable in this conversation
/// (<see cref="SkillCommands.ViewAsync"/>). Anything else reads as not found, in the same words. The result is the room's, with
/// the skill's tags. It never asks for approval.
/// </summary>
public sealed class SkillViewTool : ITool
{
    public ToolDefinition Definition { get; } =
        new(SkillTools.View, SkillTools.ViewDescription, SkillTools.ViewSchema, ToolEffect.Read, TimeSpan.FromSeconds(10));

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var answer = await SkillCommands.ViewAsync(services.GetRequiredService<SkillStore>(), SkillUse.Of(ctx), call.ArgumentsJson, ct);
        return SkillResults.Of(answer, ctx);
    }
}
