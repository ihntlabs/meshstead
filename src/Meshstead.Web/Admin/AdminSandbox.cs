using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Meshstead.Web.Auth;
using Wolverine.Http;

namespace Meshstead.Web.Admin;

/// <summary>The sandbox's state for an admin: set up, reachable, image present, and whatever it warns about. Never its address or its token.</summary>
public sealed record SandboxView(bool Configured, bool Reachable, bool ImagePresent, IReadOnlyList<string> Warnings, string? Problem);

public static class AdminSandboxEndpoint
{
    /// <summary>The warning while <c>Meshstead:Egress:HostAddresses</c> is empty (egress §2; plan E1 Task 1).</summary>
    public const string HostAddressesUnset =
        "The address of the machine Meshstead runs on isn't set (MESHSTEAD_HOST_ADDRESSES), so workspaces can't be kept from reaching it by a public address. See the README.";

    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/sandbox")]
    public static async Task<SandboxView> Get(IOptions<SandboxOptions> options, ISandboxClient sandbox, GuardFloor floor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Url))
            return new SandboxView(false, false, false, [], null);

        // The core's own warning, shown whether or not the sandbox answers.
        IReadOnlyList<string> own = floor.HostAddresses.Count == 0 ? [HostAddressesUnset] : [];
        try
        {
            var status = await sandbox.StatusAsync(ct);
            // A sandbox from before protocol 2 has no usage, stop or delete routes: the admin is told to update it.
            IReadOnlyList<string> warnings = status.Protocol < SandboxProtocol.Current
                ? [.. status.Warnings, SandboxClient.LifecycleUnsupported, .. own]
                : [.. status.Warnings, .. own];
            return new SandboxView(true, true, status.ImagePresent, warnings, null);
        }
        catch (SandboxUnavailableException e)
        {
            return new SandboxView(true, false, false, own, e.Message);
        }
    }
}
