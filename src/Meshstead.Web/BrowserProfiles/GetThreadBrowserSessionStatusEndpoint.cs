using Marten;
using Meshstead.Agents;
using Meshstead.BrowserProfiles;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Tools.BrowserProfiles;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.BrowserProfiles;

public static class GetThreadBrowserSessionStatusEndpoint
{
    public static Task<(ProblemDetails, ConversationThread?, Room?)> LoadAsync(
        Guid threadId,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct) =>
        session.MemberOfThreadAsync(threadId, caller, ct);

    [NonTransactional]
    [WolverineGet("/api/threads/{threadId:guid}/browser-session")]
    public static async Task<ThreadBrowserSessionStatusView> Get(
        Guid threadId,
        string? agent,
        [NotBody] ConversationThread thread,
        [NotBody] Room room,
        [NotBody] Person caller,
        IQuerySession session,
        BrowserProfileStore profiles,
        BrowserWorkflowRecorder recorder,
        SecretKey secretKey,
        CancellationToken ct)
    {
        if (!BrowserProfileViews.IsPrivateSingleOwnerRoom(room, caller))
            return new ThreadBrowserSessionStatusView(false, secretKey.Present, null, false, 0, 0);

        var requested = string.IsNullOrWhiteSpace(agent)
            ? (room.Agents.Count == 1 ? room.Agents[0] : null)
            : agent.Trim();
        if (string.IsNullOrEmpty(requested) || !room.Agents.Contains(requested, StringComparer.Ordinal))
            return new ThreadBrowserSessionStatusView(false, secretKey.Present, null, false, 0, 0);

        var workspace = Workspaces.TryOfPrivateRoom(room.People, [requested]);
        if (workspace is null)
            return new ThreadBrowserSessionStatusView(false, secretKey.Present, null, false, 0, 0);

        var scope = BrowserProfileScope.Personal(caller.OrgId, caller.Id, requested);
        var profile = await profiles.FindByScopeAsync(session, scope, ct);
        BrowserProfileView? profileView = null;
        if (profile is not null)
        {
            var agentDoc = await session.LoadAsync<AgentDefinition>(requested, ct);
            var agentName = agentDoc is not null && agentDoc.OrgId == caller.OrgId && !string.IsNullOrWhiteSpace(agentDoc.DisplayName)
                ? agentDoc.DisplayName
                : null;
            profileView = BrowserProfileViews.ToView(profile, agentName);
        }

        var recording = await recorder.GetRecordingStateAsync(scope, new RoomId(room.Id), workspace.Key, ct);
        return new ThreadBrowserSessionStatusView(
            PrivateEligible: true,
            SecretKeyConfigured: secretKey.Present,
            Profile: profileView,
            RecordingActive: recording.Active,
            RecordedStepCount: recording.StepCount,
            MaskedFieldCount: recording.MaskedFieldCount);
    }
}
