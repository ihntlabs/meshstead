namespace Meshstead.Turns;

/// <summary>Shared constants for bridged ACP dual-surface permission approval cards.</summary>
public static class AcpApprovals
{
    public const string Target = "acp:permission";
    public const string TurnKey = "acp:turn";
    public const string TurnLabel = "Approve all actions for this turn";
}

/// <summary>
/// Seam between server-side approval decisions (Web/Mobile/Telegram/Discord/expiry/stop)
/// and <c>Meshstead.Web</c>'s <c>NodeHub</c>, forwarding the winning decision to the device running the ACP turn.
/// </summary>
public interface IAcpPermissionCoordinator
{
    /// <param name="turnId">The running ACP turn id.</param>
    /// <param name="callId">The ACP <c>PermissionId</c> stored as the approval card's <c>CallId</c>.</param>
    /// <param name="granted">True to allow, false to deny.</param>
    /// <param name="mode">Decision scope: <c>"once"</c>, <c>"turn"</c>, or <c>"deny"</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    Task NotifyServerDecisionAsync(Guid turnId, string callId, bool granted, string mode, CancellationToken ct);
}

public sealed class NoAcpPermissionCoordinator : IAcpPermissionCoordinator
{
    public static readonly NoAcpPermissionCoordinator Instance = new();

    public Task NotifyServerDecisionAsync(Guid turnId, string callId, bool granted, string mode, CancellationToken ct) =>
        Task.CompletedTask;
}
