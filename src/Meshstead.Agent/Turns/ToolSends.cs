using Meshstead.Orgs;
using Meshstead.Messages;
using Meshstead.Rooms;
using Wolverine;

namespace Meshstead.Turns;

/// <summary>
/// The one place that chooses where an <see cref="ExecuteTool"/> goes. A long tool's call goes to its own durable local
/// queue, <see cref="LongQueue"/>, so slow commands never hold up an ordinary tool's start window; every other call is
/// published to the tools queue by its routing rule. Both go through the write's outbox and commit with it.
/// </summary>
public static class ToolSends
{
    /// <summary>The local queue long tools run on.</summary>
    public const string LongQueue = "sandbox";

    /// <summary>
    /// Sends <paramref name="message"/> on the write's outbox. <paramref name="longTool"/>: the call's tool is a long one
    /// (at the decision, its timeout is over <see cref="Meshstead.Tools.ToolLimits.Ordinary"/>; at a grant, the stored call has
    /// a budget, which only a long tool's call is given). Same message and handler either way; only the queue differs.
    /// </summary>
    public static async Task SendAsync(TurnWrite w, ExecuteTool message, bool longTool)
    {
        if (longTool) await w.Outbox.EndpointFor(LongQueue).SendAsync(message);
        else await w.Outbox.PublishAsync(message);
    }

    /// <summary>
    /// Every tag on what the turn has read: its record's (each step decided so far) and <paramref name="step"/>'s, the
    /// step being decided now. A call carries them (<see cref="ExecuteTool.SourceTags"/>) to the workspace it may change.
    /// </summary>
    public static List<string> SourceTags(TurnRecord record, IEnumerable<string>? step = null) =>
        [.. record.SourceTags.Concat(step ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Whether the turn speaks to a guest (<see cref="ExecuteTool.AudienceHasGuest"/>). Someone not in the org counts as
    /// one, as they do for a summary: when in doubt, the workspace is kept from them.
    /// </summary>
    public static bool AudienceHasGuest(TurnContext ctx, OrgSnapshot org) =>
        ctx.Audience.Any(p => !org.People.TryGetValue(p, out var role) || role == OrgRole.Guest);

    /// <summary>Whether the turn has read something narrower than its room: its record's steps, or the step being decided.</summary>
    public static bool ReadPrivate(TurnRecord record, bool step = false) => record.ReadPrivate || step;

    /// <summary>
    /// Whether the turn has read content from outside (<see cref="ExecuteTool.ReadOutside"/>, skills plan Ruling 25): a
    /// step of this turn (<paramref name="turn"/>; an earlier turn's never counts) holds a result, of any outcome, of a call to a tool
    /// whose definition <see cref="Meshstead.Tools.ToolDefinition.BringsOutsideContent"/>, or a result that came from outside itself
    /// (<see cref="StepCall.Outside"/>; the tool's name still counts for a step stored before that was kept); or the prompt's <paramref name="history"/>
    /// holds a job's message that is not <paramref name="speaker"/>'s own instruction (<see cref="JobPosts.IsOutsideFor"/>: an output
    /// post, a notice, a part-less message or another person's trigger, which the prompt shows as a tool's result is shown). A call
    /// still running has no result yet.
    /// </summary>
    public static bool ReadOutside(IEnumerable<TurnStepRecord> steps, TurnId turn, Meshstead.Tools.IToolCatalog catalog,
        IEnumerable<MessageRecord> history, PersonId speaker)
    {
        var outside = catalog.All.Where(t => t.BringsOutsideContent).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        return steps.Where(s => s.TurnId == turn.Value).SelectMany(s => s.Calls)
            .Any(c => c.State == StepCallState.Done && (c.Outside || outside.Contains(c.Tool)))
            || history.Any(m => JobPosts.IsOutsideFor(m, speaker));
    }
}
