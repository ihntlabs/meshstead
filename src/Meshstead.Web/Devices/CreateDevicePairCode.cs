using Marten;
using Meshstead.Devices;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace Meshstead.Web.Devices;

public sealed record CreatePairCodeRequest(string? Name = null);

public sealed record PairCodeCreatedView(
    string Code,
    DateTimeOffset ExpiresAt,
    string ServerUrl,
    string Command);

public static class CreateDevicePairCodeEndpoint
{
    public static Task<Organization?> LoadAsync([NotBody] Person caller, IQuerySession session, CancellationToken ct) =>
        session.LoadAsync<Organization>(caller.OrgId, ct);

    public static ProblemDetails Validate(CreatePairCodeRequest? cmd, [NotBody] Organization? org)
    {
        if (org is null)
            return Refusals.NotFound();
        if (!org.AllowPersonalDevices)
            return new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = NodeAccess.OrgDisabledRefusal,
            };
        if (cmd?.Name is { } name && name.Trim().Length > UserDevice.MaxNameLength)
            return Refusals.BadRequest($"Device name must be at most {UserDevice.MaxNameLength} characters.");
        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/api/me/devices/pair-codes")]
    public static (PairCodeCreatedView, Insert<DevicePairingCode>) Post(
        CreatePairCodeRequest? cmd,
        [NotBody] Person caller,
        [NotBody] Organization org,
        PublicUrl publicUrl,
        TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var (displayCode, _, codeHash) = NodeCrypto.GeneratePairingCode();
        var suggestedName = string.IsNullOrWhiteSpace(cmd?.Name) ? null : cmd.Name.Trim();
        var expiresAt = now + DevicePairingCode.Lifetime;

        var doc = new DevicePairingCode
        {
            Id = codeHash,
            OrgId = org.Id,
            PersonId = caller.Id,
            SuggestedName = suggestedName,
            CreatedAt = now,
            ExpiresAt = expiresAt,
        };

        var serverUrl = publicUrl.Value.ToString().TrimEnd('/');
        var command = string.IsNullOrEmpty(suggestedName)
            ? $"meshstead-node pair {serverUrl} --code {displayCode}"
            : $"meshstead-node pair {serverUrl} --code {displayCode} --name \"{suggestedName.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

        return (new PairCodeCreatedView(displayCode, expiresAt, serverUrl, command), Storage.Insert(doc));
    }
}
