using Meshstead.Memories;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Agent.Memories;

/// <summary>Raised when deleting from an external memory provider fails transiently so Wolverine retries durably.</summary>
public sealed class ExternalMemoryForgetTransientException(string message) : Exception(message);

/// <summary>
/// Handles durable <see cref="ForgetExternalMemory"/> messages on <see cref="MemoryLearningSettings.Queue"/>,
/// retrying transient upstream failures and logging a clear disclosure when a provider does not support deletion.
/// </summary>
public static class ForgetExternalMemoryHandler
{
    public static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromHours(1),
    ];

    public static void Configure(HandlerChain chain) =>
        chain.OnException<ExternalMemoryForgetTransientException>().ScheduleRetry(RetryDelays);

    public static async Task HandleAsync(
        ForgetExternalMemory message,
        IExternalMemoryProvider externalMemory,
        ILogger<ForgetExternalMemory> logger,
        CancellationToken ct)
    {
        var result = await externalMemory.ForgetAsync(
            new ExternalMemoryForgetRequest(
                message.OrgId,
                message.ScopeKey,
                message.DocumentIds,
                message.AgentId,
                message.PersonId,
                message.RoomId,
                message.IsPrivateChat,
                message.SharedAgentMemory,
                message.ExcludePrivateWritesFromShared,
                message.AudienceGroupIds?.ToHashSet(),
                message.DeleteEntireBank),
            ct);

        switch (result.Outcome)
        {
            case ExternalMemoryForgetOutcome.NotSupported:
                logger.LogWarning(
                    "External memory deletion is not supported for org {OrgId} ({Detail}); forgotten items remain in the external provider.",
                    message.OrgId,
                    result.Detail ?? "unsupported");
                break;
            case ExternalMemoryForgetOutcome.Failed:
                throw new ExternalMemoryForgetTransientException(
                    $"External memory forget failed for org {message.OrgId} ({result.Detail ?? "error"}).");
        }
    }
}
