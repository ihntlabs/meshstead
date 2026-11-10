using JasperFx;
using JasperFx.CodeGeneration;
using Porchlight.Turns;
using Wolverine.Configuration;
using Wolverine.Runtime.Handlers;

namespace Porchlight.Web;

/// <summary>
/// Gives the <see cref="RunTurn"/> handler its own execution timeout. Without one, local queues apply
/// Wolverine's <c>DefaultExecutionTimeout</c> (60 s) and silently cancel a turn that
/// <see cref="TurnSettings.Timeout"/> still allows to run longer.
/// </summary>
public sealed class RunTurnTimeoutPolicy(int seconds) : IHandlerPolicy
{
    public void Apply(IReadOnlyList<HandlerChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains.Where(c => c.MessageType == typeof(RunTurn)))
            chain.ExecutionTimeoutInSeconds = seconds;
    }
}
