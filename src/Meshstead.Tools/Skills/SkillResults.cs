using Meshstead.Skills;

namespace Meshstead.Tools;

/// <summary>A skill tool's answer as a tool result: the room's, with the tags of the skill read or written; failed unless it was done.</summary>
internal static class SkillResults
{
    private static readonly IReadOnlySet<PersonId> NoShares = new HashSet<PersonId>();

    public static ToolResult Of(SkillAnswer answer, TurnContext ctx)
    {
        var visibility = new Visibility(Scope.Room(ctx.Room), answer.Tags.ToHashSet(StringComparer.Ordinal), NoShares, false);
        return answer.Ok ? ToolResult.Ok(answer.Text, visibility) : ToolResult.Fail(answer.Text, visibility);
    }
}
