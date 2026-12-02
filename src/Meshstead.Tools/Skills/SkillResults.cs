using Meshstead.Skills;

namespace Meshstead.Tools;

/// <summary>A skill tool's answer as a tool result: the room's; failed unless it was done.</summary>
internal static class SkillResults
{
    public static ToolResult Of(SkillAnswer answer, TurnContext ctx)
    {
        var visibility = Visibility.Of(Scope.Room(ctx.Room));
        return answer.Ok ? ToolResult.Ok(answer.Text, visibility) : ToolResult.Fail(answer.Text, visibility);
    }
}
