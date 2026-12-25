using Marten;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Meshstead.Web.Auth;
using Meshstead.Web.Chat;
using Meshstead.Web.Preview;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>
/// The org's workspace network for an admin: <paramref name="On"/> is false only after an admin turned it off. <paramref name="Since"/> and
/// <paramref name="ByName"/> (a display name, "Someone" for a person who has since gone) say when and by whom it was last turned on or
/// off, and are null for an org whose switch was never touched (the default, which leaves no audit row).
/// </summary>
public sealed record NetworkPresetView(
    string Id,
    string Name,
    string Description,
    IReadOnlyList<string> Patterns);

public sealed record WorkspaceNetworkView(
    bool On,
    DateTimeOffset? Since,
    string? ByName,
    string Mode = "full",
    IReadOnlyList<string>? Presets = null,
    IReadOnlyList<string>? AllowedHosts = null,
    IReadOnlyList<NetworkPresetView>? AvailablePresets = null);

/// <summary>
/// What the sandbox says about its machines: <paramref name="MemoryMb"/> each machine's memory, <paramref name="TotalMemoryMb"/> the most all
/// running machines may use together (0: no such check), <paramref name="ImageHasContainers"/> whether its runtime image can run containers
/// in a machine, and <paramref name="ContainersSupported"/> whether its protocol honours the container flag
/// (<see cref="UpdateAgentEndpoint.ContainersProtocol"/> or later): the facts the agent form's checkbox is disabled by. Numbers and flags only.
/// The disk threshold is not here: the sandbox's own warning for it is in <see cref="SandboxView.Warnings"/>.
/// </summary>
public sealed record MachineView(int MemoryMb, int TotalMemoryMb, bool ImageHasContainers, bool ContainersSupported, bool GuestCompose = false);

/// <summary>The machines running now: how many, and the memory in MB the sandbox has reserved for them together.</summary>
public sealed record RunningMachinesView(int Count, int ReservedMemoryMb);

public sealed record OriginStatusView(
    string PublicUrl,
    bool IsHttps,
    bool PreviewEnabled,
    bool PreviewWildcard,
    string? PreviewOrigin);

/// <summary>
/// The sandbox's state for an admin: set up, reachable, image present, and whatever it warns about. Never its address or its token. And the
/// org's workspace network, which is the org's and not the sandbox's, so it is answered when the sandbox is not. <paramref name="Machine"/> is
/// null when the sandbox is not set up, cannot be reached, or is from before it sent machine settings.
/// <paramref name="Isolation"/> (<see cref="SandboxIsolation"/>: <c>containers</c> or <c>microvm</c>), <paramref name="IsolationReason"/> (the one
/// sentence behind it) and <paramref name="Machines"/> are null in the same cases, and for a sandbox from before protocol 4.
/// </summary>
public sealed record SandboxView(bool Configured, bool Reachable, bool ImagePresent, IReadOnlyList<string> Warnings, string? Problem,
    WorkspaceNetworkView Network, MachineView? Machine = null, string? Isolation = null, string? IsolationReason = null, RunningMachinesView? Machines = null,
    BackupSummary? Backups = null, OriginStatusView? Origin = null);

public static class AdminSandboxEndpoint
{
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/sandbox")]
    public static async Task<SandboxView> Get([NotBody] Person caller, IOptions<SandboxOptions> options, ISandboxClient sandbox,
        GuardFloor floor, IQuerySession session, PublicUrl publicUrl, PreviewUrl previewUrl, CancellationToken ct)
    {
        var network = await NetworkAsync(caller.OrgId, session, ct);
        var origin = new OriginStatusView(
            publicUrl.Value.GetLeftPart(UriPartial.Authority),
            publicUrl.Value.Scheme == Uri.UriSchemeHttps,
            previewUrl.Configured,
            previewUrl.IsWildcard,
            previewUrl.DisplayOrigin);
        if (string.IsNullOrWhiteSpace(options.Value.Url))
            return new SandboxView(false, false, false, [], null, network, Origin: origin);

        // The core's own warning, kept whether or not the sandbox answers: it is about the core's settings, not the sandbox's state.
        IReadOnlyList<string> own = floor.HostAddresses.Count == 0 ? [HostAddressesUnset] : [];
        try
        {
            var status = await sandbox.StatusAsync(ct);
            // A sandbox from before protocol 2 has no usage, stop or delete routes: the admin is told to update it. Later protocols
            // added no route the core needs, so a protocol-3 sandbox is not told that.
            IReadOnlyList<string> warnings = status.Protocol < SandboxClient.LifecycleProtocol
                ? [.. status.Warnings, SandboxClient.LifecycleUnsupported, .. own]
                : [.. status.Warnings, .. own];
            var machine = status.Machine is { } m
                ? new MachineView(m.MemoryMb, m.TotalMemoryMb, m.ImageHasContainers, status.Protocol >= UpdateAgentEndpoint.ContainersProtocol, m.GuestCompose)
                : null;
            // Said only in the two words the page knows; anything else (a newer sandbox's) is not said.
            var isolation = status.Isolation is SandboxIsolation.Containers or SandboxIsolation.MicroVm ? status.Isolation : null;
            var running = status.Machines is { } r ? new RunningMachinesView(r.Count, r.ReservedMemoryMb) : null;
            return new SandboxView(true, true, status.ImagePresent, warnings, null, network, machine, isolation, isolation is null ? null : status.IsolationReason, running,
                status.Backups, origin);
        }
        catch (SandboxUnavailableException e)
        {
            return new SandboxView(true, false, false, own, e.Message, network, Origin: origin);
        }
    }

    /// <summary>
    /// What an admin reads while <c>Meshstead:Egress:HostAddresses</c> is empty: with no address of the machine in the guard's floor, a
    /// workspace on a host with a public address can reach that address through the guard.
    /// </summary>
    public const string HostAddressesUnset =
        "The address of the machine Meshstead runs on isn't set (MESHSTEAD_HOST_ADDRESSES), so workspaces can't be kept from reaching it by a public address. See the README.";

    /// <summary>
    /// The org's switch as it is stored (on unless <see cref="Organization.WorkspaceNetworkOff"/>, so an org stored before the field is on),
    /// and, from the org's latest audit row for it, when and by whom it was last changed.
    /// </summary>
    private static async Task<WorkspaceNetworkView> NetworkAsync(Guid orgId, IQuerySession session, CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var orgRead = batch.Load<Organization>(orgId);
        var lastRead = batch.Query<OrgAudit>()
            .Where(a => a.OrgId == orgId && (
                a.Kind == OrgAuditKind.WorkspaceNetworkOn
                || a.Kind == OrgAuditKind.WorkspaceNetworkOff
                || a.Kind == OrgAuditKind.WorkspaceNetworkAllowlist))
            .OrderByDescending(a => a.At)
            .FirstOrDefault();
        await batch.Execute(ct);
        var org = await orgRead ?? throw new InvalidOperationException("The caller's org does not exist.");
        var last = await lastRead;
        var mode = WorkspaceNetworkAllowlist.ToWireMode(org.GetWorkspaceNetworkMode());
        var presets = (org.WorkspaceNetworkPresets ?? []).ToArray();
        var allowedHosts = (org.WorkspaceNetworkAllowedHosts ?? []).ToArray();
        var availablePresets = WorkspaceNetworkAllowlist.CuratedPresets
            .Select(p => new NetworkPresetView(p.Id, p.Name, p.Description, p.Patterns))
            .ToArray();
        if (last is null)
            return new WorkspaceNetworkView(!org.WorkspaceNetworkOff, null, null, mode, presets, allowedHosts, availablePresets);
        var names = await AuthorNames.LoadAsync(session, orgId, ct);
        return new WorkspaceNetworkView(!org.WorkspaceNetworkOff, last.At, names.Person(last.Actor), mode, presets, allowedHosts, availablePresets);
    }
}
