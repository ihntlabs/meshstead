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
    [Authorize(Policy = Policies.Admin)]
    [WolverineGet("/api/admin/sandbox")]
    public static async Task<SandboxView> Get(IOptions<SandboxOptions> options, ISandboxClient sandbox, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Url))
            return new SandboxView(false, false, false, [], null);

        try
        {
            var status = await sandbox.StatusAsync(ct);
            // A sandbox from before protocol 2 has no usage, stop or delete routes: the admin is told to update it.
            IReadOnlyList<string> warnings = status.Protocol < SandboxProtocol.Current
                ? [.. status.Warnings, SandboxClient.LifecycleUnsupported]
                : status.Warnings;
            return new SandboxView(true, true, status.ImagePresent, warnings, null);
        }
        catch (SandboxUnavailableException e)
        {
            return new SandboxView(true, false, false, [], e.Message);
        }
    }
}
