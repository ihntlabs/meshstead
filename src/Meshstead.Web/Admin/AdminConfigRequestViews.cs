using Marten;
using Meshstead.Config;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Tools.Admin;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// Secret-free wire view of an inline <see cref="AdminConfigRequest"/> card delivered to the target active admin
/// in their private 1:1 thread. Never carries any API key, bot token, or secret env value.
/// </summary>
public sealed record AdminConfigRequestView(
    Guid Id,
    Guid ThreadId,
    Guid TurnId,
    string Agent,
    Guid TargetPersonId,
    string Target,
    string Title,
    string? Description,
    string? PresetId,
    string? ProviderName,
    string? ProviderKind,
    string? EndpointUrl,
    string? EndpointHost,
    bool IsPinnedPreset,
    bool AllowKeyless,
    string? SuggestedModel,
    string? SwitchAgentId,
    string? VoiceCapability,
    string? VoiceId,
    string? ChannelId,
    string? ChannelAgentId,
    string? McpSlug,
    string? McpName,
    string? McpTransport,
    string? McpAuthKind,
    string? McpAuthHeaderName,
    string? McpTrust,
    string? McpCommand,
    IReadOnlyList<string> McpArgs,
    IReadOnlyDictionary<string, string> McpPlainEnv,
    IReadOnlyList<string> McpSecretEnvKeys,
    bool McpAutoEnableTools,
    string Status,
    string? OutcomeSummary,
    bool CanSubmit,
    bool CanCancel,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SubmittedAt,
    DateTimeOffset? CancelledAt)
{
    public static AdminConfigRequestView Of(AdminConfigRequest r, bool canSubmit, bool canCancel) => new(
        r.Id,
        r.ThreadId,
        r.TurnId,
        r.Agent,
        r.TargetPersonId,
        AdminConfigRequestRules.ToWireTarget(r.Target),
        r.Title,
        r.Description,
        r.PresetId,
        r.ProviderName,
        r.ProviderKind,
        r.EndpointUrl,
        string.IsNullOrWhiteSpace(r.EndpointUrl) ? null : ProviderPresets.ExtractHostDisplay(r.EndpointUrl),
        r.IsPinnedPreset,
        r.AllowKeyless,
        r.SuggestedModel,
        r.SwitchAgentId,
        r.VoiceCapability,
        r.VoiceId,
        r.ChannelId,
        r.ChannelAgentId,
        r.McpSlug,
        r.McpName,
        r.McpTransport,
        r.McpAuthKind,
        r.McpAuthHeaderName,
        r.McpTrust,
        r.McpCommand,
        r.McpArgs ?? [],
        r.McpPlainEnv ?? [],
        r.McpSecretEnvKeys ?? [],
        r.McpAutoEnableTools,
        AdminConfigRequestRules.ToWireStatus(r.Status),
        r.OutcomeSummary,
        canSubmit,
        canCancel,
        r.CreatedAt,
        r.SubmittedAt,
        r.CancelledAt);
}

public sealed record AdminConfigActionScene(
    AdminConfigRequest Request,
    ConversationThread Thread,
    Room Room,
    bool CanSubmit,
    bool CanCancel,
    bool Archived);

internal static class AdminConfigRequestLoading
{
    public static async Task<(ProblemDetails, AdminConfigActionScene?)> LoadActionAsync(
        Guid id,
        Person caller,
        IQuerySession session,
        AdminConfigRequestStore configStore,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var request = await configStore.FindByIdAsync(session, id, ct);
        if (request is null)
            return (Refusals.NotFound(), null);

        var found = await session.MemberThreadAsync(request.ThreadId, caller, ct);
        if (found is not { } pair)
            return (Refusals.NotFound(), null);

        if (pair.Room.Kind != RoomKind.Private)
            return (Refusals.Forbidden(), null);

        var org = await snapshots.GetAsync(new OrgId(pair.Room.OrgId), ct);
        var viewer = new PersonId(caller.Id);
        var roomId = new RoomId(pair.Room.Id);
        if (!ApprovalAuthority.CanSeeConfigRequest(viewer, request, roomId, org))
            return (Refusals.Forbidden(), null);

        var (canSubmit, canCancel) = ApprovalAuthority.ForConfigRequestRole(viewer, request, roomId, org);
        return (WolverineContinue.NoProblems, new AdminConfigActionScene(
            request,
            pair.Thread,
            pair.Room,
            canSubmit,
            canCancel,
            pair.Room.Archived));
    }
}
