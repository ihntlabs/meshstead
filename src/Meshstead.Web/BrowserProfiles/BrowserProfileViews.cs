using Marten;
using Meshstead.Agents;
using Meshstead.BrowserProfiles;
using Meshstead.Jobs;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Tools.BrowserProfiles;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.BrowserProfiles;

/// <summary>Metadata-only wire representation of a saved durable browser profile (never includes cookies or storage values).</summary>
public sealed record BrowserProfileView(
    Guid Id,
    BrowserProfileScopeKind ScopeKind,
    string? AgentId,
    string? AgentName,
    Guid? JobId,
    string? JobName,
    IReadOnlyList<string> Domains,
    int CookieCount,
    int OriginCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastUsedAt);

/// <summary>Browser profile and live recording status for a thread's Screen drawer.</summary>
public sealed record ThreadBrowserSessionStatusView(
    bool PrivateEligible,
    bool SecretKeyConfigured,
    BrowserProfileView? Profile,
    bool RecordingActive,
    int RecordedStepCount,
    int MaskedFieldCount);

/// <summary>Current state of a Record-to-Skill capture running inside the private browser session.</summary>
public sealed record BrowserRecordingStateView(
    bool Active,
    int StepCount,
    int MaskedFieldCount,
    DateTimeOffset? StartedAt);

public sealed record SaveThreadBrowserProfileRequest(string Agent);

public sealed record StartBrowserRecordingRequest(string Agent);

public sealed record StopBrowserRecordingRequest(string Agent, string? SuggestedName = null);

/// <summary>Validated private 1:1 thread context shared across browser session write endpoints.</summary>
public sealed record PrivateBrowserSessionTarget(
    Guid RoomId,
    BrowserProfileScope Scope,
    string WorkspaceKey,
    string? AgentName);

internal static class BrowserProfileViews
{
    public const string PrivateOnlyTitle = "Saved browser sessions and workflow recording are only available in active private 1:1 chats.";
    public const string AgentRequiredTitle = "An agent belonging to this room is required.";
    public const string SecretsKeyMissingTitle = "No secrets key is configured on this server, so browser sessions cannot be saved.";
    public const string SecretListingFailedTitle = "Held secrets could not be listed; refusing to return an unscrubbed skill draft.";
    public const string NoStepsCapturedTitle = "No browser actions were captured during this recording.";

    public static BrowserProfileView ToView(
        BrowserProfile profile,
        string? agentName = null,
        string? jobName = null) =>
        new(
            Id: profile.Id,
            ScopeKind: profile.ScopeKind,
            AgentId: profile.AgentId,
            AgentName: agentName,
            JobId: profile.JobId,
            JobName: jobName,
            Domains: profile.Domains,
            CookieCount: profile.CookieCount,
            OriginCount: profile.OriginCount,
            CreatedAt: profile.CreatedAt,
            UpdatedAt: profile.UpdatedAt,
            LastUsedAt: profile.LastUsedAt);

    public static BrowserRecordingStateView ToView(BrowserRecordingState state) =>
        new(
            Active: state.Active,
            StepCount: state.StepCount,
            MaskedFieldCount: state.MaskedFieldCount,
            StartedAt: state.StartedAtMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null);

    public static bool IsPrivateSingleOwnerRoom(Room room, Person caller) =>
        room.Kind == RoomKind.Private
        && room.ArchivedAt is null
        && !room.Gone
        && room.People.Count == 1
        && room.People[0] == caller.Id;

    public static async Task<(ProblemDetails, PrivateBrowserSessionTarget?)> ResolvePrivateTargetAsync(
        Guid threadId,
        string? requestedAgent,
        Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        // Wall 1 refusal order: check room/thread membership FIRST so outsiders always get 404 before body/room checks.
        var (gate, _, room) = await session.MemberOfThreadAsync(threadId, caller, ct);
        if (!ReferenceEquals(gate, WolverineContinue.NoProblems) || room is null)
            return (gate, null);

        if (!IsPrivateSingleOwnerRoom(room, caller))
            return (Refusals.BadRequest(PrivateOnlyTitle), null);

        var agent = requestedAgent?.Trim();
        if (string.IsNullOrEmpty(agent) || !room.Agents.Contains(agent, StringComparer.Ordinal))
            return (Refusals.BadRequest(AgentRequiredTitle), null);

        var workspace = Workspaces.TryOfPrivateRoom(room.People, [agent]);
        if (workspace is null)
            return (Refusals.BadRequest(PrivateOnlyTitle), null);

        var agentDoc = await session.LoadAsync<AgentDefinition>(agent, ct);
        var agentName = agentDoc is not null && agentDoc.OrgId == caller.OrgId && !string.IsNullOrWhiteSpace(agentDoc.DisplayName)
            ? agentDoc.DisplayName
            : null;

        var scope = BrowserProfileScope.Personal(caller.OrgId, caller.Id, agent);
        return (WolverineContinue.NoProblems, new PrivateBrowserSessionTarget(room.Id, scope, workspace.Key, agentName));
    }

    public static async Task<RoomId> FindPrivateRoomIdAsync(
        IQuerySession session,
        BrowserProfile profile,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(profile.AgentId))
            return new RoomId(Guid.Empty);

        var rooms = await session.Query<Room>()
            .Where(r => r.OrgId == profile.OrgId && r.Kind == RoomKind.Private && r.People.Contains(profile.Owner))
            .ToListAsync(ct);

        var match = rooms.FirstOrDefault(r =>
            r.People.Count == 1
            && r.People[0] == profile.Owner
            && r.Agents.Contains(profile.AgentId, StringComparer.Ordinal));
        return new RoomId(match?.Id ?? Guid.Empty);
    }
}
