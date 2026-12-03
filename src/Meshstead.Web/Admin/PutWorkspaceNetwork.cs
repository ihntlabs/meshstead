using Marten;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Admin;

/// <summary>
/// The org's switch for workspace network: supports either legacy <paramref name="On"/> (true -> <c>full</c>, false -> <c>off</c>)
/// or explicit <paramref name="Mode"/> (<c>full</c>, <c>allowlist</c>, <c>off</c>) with optional <paramref name="Presets"/> and
/// <paramref name="AllowedHosts"/> patterns.
/// </summary>
public sealed record NetworkSwitch(
    bool? On = null,
    string? Mode = null,
    IReadOnlyList<string>? Presets = null,
    IReadOnlyList<string>? AllowedHosts = null);

public static class PutWorkspaceNetworkEndpoint
{
    /// <summary>
    /// The caller's org, which the switch belongs to (the caller is the caller middleware's, <c>[NotBody] Person caller</c>). It always
    /// exists for a signed-in caller; were it gone, the request fails (a 500), as the jobs switch's does.
    /// </summary>
    public static async Task<Organization> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        await session.LoadAsync<Organization>(caller.OrgId, ct)
        ?? throw new InvalidOperationException("The caller's org does not exist.");

    /// <summary>
    /// A body that does not say which way is a 400 problem with a plain sentence: a missing value must never read as "off", which would
    /// cut every open connection. Also validates <paramref name="setting"/> mode, preset IDs, and custom host patterns.
    /// </summary>
    public static ProblemDetails Validate(NetworkSwitch? setting)
    {
        if (setting is null || (setting.On is null && setting.Mode is null))
            return Refusals.BadRequest("Say whether workspace network is on.");

        if (setting.Mode is not null && !WorkspaceNetworkAllowlist.TryParseMode(setting.Mode, out _))
            return Refusals.BadRequest("Workspace network mode must be full, allowlist, or off.");

        if (setting.Presets is not null && !WorkspaceNetworkAllowlist.TryNormalizePresets(setting.Presets, out _, out var presetError))
            return Refusals.BadRequest(presetError!);

        if (setting.AllowedHosts is not null && !WorkspaceNetworkAllowlist.TryNormalizeHosts(setting.AllowedHosts, out _, out var hostError))
            return Refusals.BadRequest(hostError!);

        return WolverineContinue.NoProblems;
    }

    /// <summary>
    /// Updates the org's workspace network mode (and optional allow-list presets/custom hosts), stored in one commit
    /// (<see cref="Storage.Store{T}"/>). When mode or allow-list changes it leaves one <see cref="OrgAudit"/> row, and moving into
    /// <c>off</c> or modifying/enabling <c>allowlist</c> sends <see cref="WorkspaceNetworkTurnedOff"/> in the same commit to cut open
    /// relays so existing commands pick up the stricter policy. Admin only. 204.
    /// </summary>
    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/workspace-network"), EmptyResponse]
    public static (Store<Organization>, IStorageAction<OrgAudit>, OutgoingMessages) Put(
        NetworkSwitch setting, [NotBody] Organization org, [NotBody] Person caller, TimeProvider clock)
    {
        var prevMode = org.GetWorkspaceNetworkMode();
        var prevPresets = org.WorkspaceNetworkPresets ?? [];
        var prevHosts = org.WorkspaceNetworkAllowedHosts ?? [];

        var targetMode = setting.Mode is not null
            ? (WorkspaceNetworkAllowlist.TryParseMode(setting.Mode, out var parsed) ? parsed : WorkspaceNetworkMode.Full)
            : (setting.On!.Value ? WorkspaceNetworkMode.Full : WorkspaceNetworkMode.Off);

        var nextPresets = setting.Presets is not null && WorkspaceNetworkAllowlist.TryNormalizePresets(setting.Presets, out var np, out _)
            ? np.ToList()
            : prevPresets;

        var nextHosts = setting.AllowedHosts is not null && WorkspaceNetworkAllowlist.TryNormalizeHosts(setting.AllowedHosts, out var nh, out _)
            ? nh.ToList()
            : prevHosts;

        var presetsChanged = setting.Presets is not null && !prevPresets.SequenceEqual(nextPresets, StringComparer.OrdinalIgnoreCase);
        var hostsChanged = setting.AllowedHosts is not null && !prevHosts.SequenceEqual(nextHosts, StringComparer.OrdinalIgnoreCase);
        var changed = prevMode != targetMode || presetsChanged || hostsChanged;

        org.WorkspaceNetworkOff = targetMode == WorkspaceNetworkMode.Off;
        org.WorkspaceNetworkRestricted = targetMode == WorkspaceNetworkMode.Allowlist;
        org.WorkspaceNetworkPresets = nextPresets;
        org.WorkspaceNetworkAllowedHosts = nextHosts;

        var auditKind = targetMode switch
        {
            WorkspaceNetworkMode.Off => OrgAuditKind.WorkspaceNetworkOff,
            WorkspaceNetworkMode.Allowlist => OrgAuditKind.WorkspaceNetworkAllowlist,
            _ => OrgAuditKind.WorkspaceNetworkOn,
        };

        OutgoingMessages cut = changed && targetMode != WorkspaceNetworkMode.Full ? [new WorkspaceNetworkTurnedOff(org.Id)] : [];
        return (Storage.Store(org), changed
            ? Storage.Insert(OrgAudit.Of(org.Id, auditKind, caller.Id, clock.GetUtcNow()))
            : Storage.Nothing<OrgAudit>(), cut);
    }
}
