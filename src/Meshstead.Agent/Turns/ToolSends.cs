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
}
