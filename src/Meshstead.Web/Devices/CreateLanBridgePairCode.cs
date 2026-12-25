using Marten;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Devices;

public sealed record CreateLanBridgePairCodeRequest(
    string? Name = null,
    LanBridgeScopeInput? Scope = null);

public sealed record LanBridgeScopeInput(
    string RoomScope = "AllOrgRooms",
    IReadOnlyList<Guid>? AllowedRoomIds = null,
    bool AllowScheduledJobs = true,
    bool AllowExternalChannels = true,
    bool AllowSubagents = false);

public sealed record LanBridgePairCodeCreatedView(
    string Code,
    DateTimeOffset ExpiresAt,
    string ServerUrl,
    string CliCommand,
    string DockerComposeYaml,
    string HaAddonConfigSnippet);

public static class CreateLanBridgePairCodeEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    public static ProblemDetails Validate(CreateLanBridgePairCodeRequest? cmd, [NotBody] Organization? org)
    {
        if (org is null)
            return Refusals.NotFound();
        if (!org.AllowLanBridges)
        {
            return new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = NodeAccess.LanBridgeDisabledRefusal,
            };
        }
        if (cmd?.Name is { } name && name.Trim().Length > UserDevice.MaxNameLength)
            return Refusals.BadRequest($"Bridge name must be at most {UserDevice.MaxNameLength} characters.");
        if (cmd?.Scope is { } scope && !Enum.TryParse<LanBridgeRoomScopeMode>(scope.RoomScope, ignoreCase: true, out _))
            return Refusals.BadRequest("Invalid roomScope. Expected 'AllOrgRooms' or 'SelectedRooms'.");
        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePost("/api/admin/bridges/pair-codes")]
    public static (LanBridgePairCodeCreatedView, Insert<DevicePairingCode>) Post(
        CreateLanBridgePairCodeRequest? cmd,
        [NotBody] Person caller,
        [NotBody] Organization org,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var (displayCode, _, codeHash) = NodeCrypto.GeneratePairingCode();
        var suggestedName = string.IsNullOrWhiteSpace(cmd?.Name) ? null : cmd.Name.Trim();
        var expiresAt = now + DevicePairingCode.Lifetime;

        var initialScope = cmd?.Scope is { } s
            ? new LanBridgeScope
            {
                RoomScope = Enum.Parse<LanBridgeRoomScopeMode>(s.RoomScope, ignoreCase: true),
                AllowedRoomIds = s.AllowedRoomIds?.Distinct().ToList() ?? [],
                AllowScheduledJobs = s.AllowScheduledJobs,
                AllowExternalChannels = s.AllowExternalChannels,
                AllowSubagents = s.AllowSubagents,
            }
            : new LanBridgeScope();

        var doc = new DevicePairingCode
        {
            Id = codeHash,
            OrgId = org.Id,
            PersonId = caller.Id,
            Kind = NodeDeviceKind.LanBridge,
            InitialBridgeScope = initialScope,
            SuggestedName = suggestedName,
            CreatedAt = now,
            ExpiresAt = expiresAt,
        };

        var serverUrl = publicUrl.Value.ToString().TrimEnd('/');
        var nameFlag = string.IsNullOrEmpty(suggestedName)
            ? ""
            : $" --name \"{suggestedName.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

        var cliCommand = $"meshstead-node pair {serverUrl} --code {displayCode} --profile lan-bridge{nameFlag}";

        var dockerComposeYaml =
            $"""
            # Run from a Meshstead checkout (see deploy/bridge/compose.yaml)
            services:
              meshstead-bridge:
                build:
                  context: .
                  dockerfile: deploy/bridge/Dockerfile
                restart: unless-stopped
                environment:
                  MESHSTEAD_NODE_SERVER_URL: "{serverUrl}"
                  MESHSTEAD_NODE_PAIR_CODE: "{displayCode}"
                  MESHSTEAD_BRIDGE_HA_URL: "http://homeassistant.local:8123"
                  MESHSTEAD_BRIDGE_HA_TOKEN: "<your-long-lived-ha-token>"
                volumes:
                  - meshstead-bridge-data:/data
            volumes:
              meshstead-bridge-data:
            """;

        var haAddonSnippet =
            $"""
            server_url: "{serverUrl}"
            pair_code: "{displayCode}"
            bridge_name: "{suggestedName ?? "Home Assistant Bridge"}"
            read_only: false
            """;

        return (
            new LanBridgePairCodeCreatedView(displayCode, expiresAt, serverUrl, cliCommand, dockerComposeYaml, haAddonSnippet),
            Storage.Insert(doc));
    }
}
