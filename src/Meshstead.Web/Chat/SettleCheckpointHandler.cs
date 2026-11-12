using Meshstead.Messages;
using Meshstead.Tools;

namespace Meshstead.Web.Chat;

/// <summary>
/// Measures a turn's files once it has ended (<see cref="CheckpointStore.SettleAsync"/>), and when that changed its record
/// tells the thread's room to re-read its checkpoints: an undo card for a turn that only read goes away, and one for a
/// turn that changed files says so.
/// </summary>
public static class SettleCheckpointHandler
{
    public static async Task Handle(SettleCheckpoint message, CheckpointStore checkpoints, HubTurnNotifier notifier, CancellationToken ct)
    {
        if (await checkpoints.SettleAsync(message.TurnId, ct) is { } settled)
            await notifier.CheckpointsChanged(settled.ThreadId, settled.RoomId);
    }
}
