using Meshstead.Skills;

namespace Meshstead.Tools;

/// <summary>A skill tool's answer as a tool result: the room's; failed unless it was done.</summary>
internal static class SkillResults
{
    public static ToolResult Of(SkillAnswer answer, TurnContext ctx)
    {
        var visibility = Visibility.Of(Scope.Room(ctx.Room));
        // A view of a skill kept after outside content with no card carries outside words: the chat that reads it is marked (I1c).
        return answer.Ok ? ToolResult.Ok(answer.Text, visibility) with { FromOutside = answer.FromOutside } : ToolResult.Fail(answer.Text, visibility);
    }
}
