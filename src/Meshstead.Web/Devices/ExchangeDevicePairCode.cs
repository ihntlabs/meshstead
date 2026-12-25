using Marten;
using Meshstead.Devices;
using Meshstead.Messages;
using Meshstead.NodeProtocol;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Devices;

public sealed record LoadedPairingExchange(
    DevicePairingCode? Code,
    Person? Person,
    Organization? Org);

public static class ExchangeDevicePairCodeEndpoint
{
    public const string InvalidCodeTitle = "Pairing code is invalid, expired, or already used.";

    public static async Task<LoadedPairingExchange> LoadAsync(
        NodePairExchangeRequest? cmd,
        UserDeviceStore devices,
        IQuerySession session,
        CancellationToken ct)
    {
        if (cmd is null || !NodeCrypto.TryNormalizePairingCode(cmd.Code, out var normalized))
            return new LoadedPairingExchange(null, null, null);

        var hash = NodeCrypto.Hash(normalized);
        var code = await devices.FindPairingCodeByHashAsync(hash, ct);
        if (code is null)
            return new LoadedPairingExchange(null, null, null);

        var batch = session.CreateBatchQuery();
        var personRead = batch.Load<Person>(code.PersonId);
        var orgRead = batch.Load<Organization>(code.OrgId);
        await batch.Execute(ct);

        return new LoadedPairingExchange(code, await personRead, await orgRead);
    }

    public static ProblemDetails Validate(
        NodePairExchangeRequest? cmd,
        [NotBody] LoadedPairingExchange loaded,
        TimeProvider clock)
    {
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Code))
            return Refusals.BadRequest("Pairing code is required.");

        var now = clock.GetUtcNow();
        if (loaded.Code is null || !loaded.Code.IsUsableAt(now))
            return new ProblemDetails { Status = StatusCodes.Status401Unauthorized, Title = InvalidCodeTitle };

        if (loaded.Code.Kind == NodeDeviceKind.LanBridge)
        {
            if (loaded.Org is null || !loaded.Org.AllowLanBridges)
                return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = NodeAccess.LanBridgeDisabledRefusal };
        }
        else if (loaded.Code.Kind == NodeDeviceKind.WorkspaceHost)
        {
            if (loaded.Org is null || !loaded.Org.AllowWorkspaceHosts)
                return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = WorkspaceHostAccess.DisabledRefusal };
        }
        else
        {
            if (loaded.Person is null || loaded.Person.DisabledAt is not null || loaded.Person.OrgId != loaded.Code.OrgId || !Enum.IsDefined(loaded.Person.Role))
                return new ProblemDetails { Status = StatusCodes.Status401Unauthorized, Title = InvalidCodeTitle };

            if (loaded.Org is null || !loaded.Org.AllowPersonalDevices)
                return new ProblemDetails { Status = StatusCodes.Status403Forbidden, Title = NodeAccess.OrgDisabledRefusal };
        }

        var chosenName = ResolveName(cmd.Name, loaded.Code.SuggestedName, loaded.Code.Kind);
        if (chosenName.Length > UserDevice.MaxNameLength)
            return Refusals.BadRequest($"Device name must be at most {UserDevice.MaxNameLength} characters.");

        return WolverineContinue.NoProblems;
    }

    [AllowAnonymous]
    [EnableRateLimiting(PasswordRateLimit.NodePairPolicy)]
    [WolverinePost("/api/node/pair/exchange")]
    public static (NodePairExchangeResponse, Update<DevicePairingCode>, Insert<UserDevice>, OutgoingMessages) Post(
        NodePairExchangeRequest cmd,
        [NotBody] LoadedPairingExchange loaded,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var code = loaded.Code!;
        code.UsedAt = now;

        var (rawToken, displayPrefix, tokenHash) = NodeCrypto.GenerateDeviceToken();
        var deviceName = ResolveName(cmd.Name, code.SuggestedName, code.Kind);
        var device = new UserDevice
        {
            Id = Guid.NewGuid(),
            OrgId = code.OrgId,
            PersonId = code.PersonId,
            Kind = code.Kind,
            BridgeScope = code.Kind == NodeDeviceKind.LanBridge
                ? (code.InitialBridgeScope ?? new LanBridgeScope())
                : null,
            HostScope = code.Kind == NodeDeviceKind.WorkspaceHost
                ? (code.InitialHostScope ?? new WorkspaceHostScope())
                : null,
            Name = deviceName,
            TokenHash = tokenHash,
            TokenPrefix = displayPrefix,
            Os = Truncate(cmd.Os, 120),
            Arch = Truncate(cmd.Arch, 32),
            ClientVersion = Truncate(cmd.ClientVersion, 40),
            CreatedAt = now,
            LastSeenAt = now,
        };

        var response = new NodePairExchangeResponse(
            device.Id,
            device.Name,
            rawToken,
            device.TokenPrefix,
            NodeLimits.HubPath);

        OutgoingMessages outgoing =
        [
            new NotifySecurityEvent(code.OrgId, code.PersonId, SecurityAlertKind.DevicePaired),
        ];

        return (response, Storage.Update(code), Storage.Insert(device), outgoing);
    }

    private static string ResolveName(string? requestName, string? suggestedName, NodeDeviceKind kind)
    {
        if (!string.IsNullOrWhiteSpace(requestName)) return requestName.Trim();
        if (!string.IsNullOrWhiteSpace(suggestedName)) return suggestedName.Trim();
        return kind switch
        {
            NodeDeviceKind.LanBridge => "Home LAN Bridge",
            NodeDeviceKind.WorkspaceHost => "Workspace Host",
            _ => "My device",
        };
    }

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
