using System.Security.Claims;
using System.Text.Encodings.Web;
using Marten;
using Marten.Patching;
using Meshstead.Devices;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Wolverine.Attributes;

namespace Meshstead.Web.Auth;

/// <summary>
/// Standalone non-default authentication scheme (<c>NodeDevice</c>) for <c>/hubs/node</c> companion connections.
/// Accepts <c>Authorization: Bearer msn_...</c> header ONLY (rejecting <c>?access_token=</c> query strings),
/// and deliberately emits dedicated <c>meshstead:node_*</c> claims WITHOUT <see cref="ClaimsPrincipalExtensions.PersonClaim"/>
/// so standard <c>Audience.Member</c>/<c>Admin</c> routes and <c>CallerMiddleware</c> always fail closed.
/// </summary>
[WolverineIgnore]
public sealed class NodeTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IDocumentStore store,
    TimeProvider clock)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "NodeDevice";
    public const string NodeDeviceIdClaim = "meshstead:node_device_id";
    public const string NodePersonIdClaim = "meshstead:node_person_id";
    public const string NodeOrgIdClaim = "meshstead:node_org_id";
    public const string NodeKindClaim = "meshstead:node_kind";
    private const string BearerPrefix = "Bearer ";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Reject query-string tokens so bearer credentials never leak into reverse-proxy logs or browser CSWSH.
        if (Request.Query.ContainsKey("access_token"))
            return AuthenticateResult.Fail("Query-string access tokens are not accepted on /hubs/node; send Authorization: Bearer msn_... header.");

        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();

        var token = header[BearerPrefix.Length..].Trim();
        if (!NodeCrypto.LooksLikeNodeToken(token))
            return AuthenticateResult.Fail("Invalid node bearer token format.");

        var hash = NodeCrypto.Hash(token);
        await using var query = store.QuerySession();
        var deviceStore = new UserDeviceStore(query);
        var device = await deviceStore.FindActiveByTokenHashAsync(hash, Context.RequestAborted);
        if (device is null || !NodeCrypto.Verify(token, device.TokenHash))
            return AuthenticateResult.Fail("Invalid or revoked device token.");

        var batch = query.CreateBatchQuery();
        var personRead = batch.Load<Person>(device.PersonId);
        var orgRead = batch.Load<Organization>(device.OrgId);
        await batch.Execute(Context.RequestAborted);

        var person = await personRead;
        var org = await orgRead;
        if (org is null)
            return AuthenticateResult.Fail("Device organization was not found.");

        if (device.Kind == NodeDeviceKind.LanBridge)
        {
            if (!org.AllowLanBridges)
                return AuthenticateResult.Fail("LAN bridges are disabled for this organization.");
        }
        else if (device.Kind == NodeDeviceKind.WorkspaceHost)
        {
            if (!org.AllowWorkspaceHosts)
                return AuthenticateResult.Fail(WorkspaceHostAccess.DisabledRefusal);
        }
        else
        {
            if (person is null || person.DisabledAt is not null || person.ErasedAt is not null || person.OrgId != device.OrgId || !Enum.IsDefined(person.Role))
                return AuthenticateResult.Fail("Device owner is not an active person in the org.");

            if (!org.AllowPersonalDevices)
                return AuthenticateResult.Fail("Personal devices are disabled for this organization.");
        }

        var now = clock.GetUtcNow();
        if (device.LastSeenAt is null || now - device.LastSeenAt > TimeSpan.FromMinutes(1))
        {
            try
            {
                await using var write = store.LightweightSession();
                write.Patch<UserDevice>(d => d.Id == device.Id && d.RevokedAt == null)
                    .Set(d => d.LastSeenAt, now);
                await write.SaveChangesAsync(Context.RequestAborted);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Best-effort LastSeenAt update failed for device {DeviceId}.", device.Id);
            }
        }

        // Deliberately omit ClaimsPrincipalExtensions.PersonClaim so OrgPersonHandler and CallerMiddleware fail closed.
        var claims = new List<Claim>
        {
            new(NodeDeviceIdClaim, device.Id.ToString()),
            new(NodePersonIdClaim, device.PersonId.ToString()),
            new(NodeOrgIdClaim, org.Id.ToString()),
            new(NodeKindClaim, device.Kind.ToString()),
        };

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }
}
