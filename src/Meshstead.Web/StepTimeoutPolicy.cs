using JasperFx;
using JasperFx.CodeGeneration;
using Meshstead.Turns;
using Wolverine.Configuration;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web;

/// <summary>
/// Gives the handlers of <paramref name="messageTypes"/> their own execution timeout. Without one, local
/// queues apply Wolverine's <c>DefaultExecutionTimeout</c> (60 s) and silently cancel a step (such as a
/// <see cref="DecideNext"/> model call, or a <see cref="CompactThread"/> summary call) that <see cref="TurnSettings.Timeout"/>
/// still allows to run longer.
/// </summary>
public sealed class StepTimeoutPolicy(int seconds, params Type[] messageTypes) : IHandlerPolicy
{
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains.Where(c => messageTypes.Contains(c.MessageType)))
            chain.ExecutionTimeoutInSeconds = seconds;
    }
}
