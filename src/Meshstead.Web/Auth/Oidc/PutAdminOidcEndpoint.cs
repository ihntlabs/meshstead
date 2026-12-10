using Marten;
using Meshstead.Auth;
using Meshstead.Orgs;
using Meshstead.Providers;
using Meshstead.Secrets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Auth.Oidc;

public sealed record PutAdminOidc(
    bool Enabled,
    string? DisplayName,
    string? IssuerUrl,
    string? ClientId,
    string? ClientSecret,
    List<string>? Scopes,
    List<string>? AllowedEmailDomains,
    bool AutoProvisionUsers,
    bool SsoOnly = false)
{
    /// <summary>Leaves the client secret out so the record never prints it.</summary>
    public override string ToString() =>
        $"{nameof(PutAdminOidc)} {{ Enabled = {Enabled}, DisplayName = {DisplayName}, IssuerUrl = {IssuerUrl}, ClientId = {ClientId}, AutoProvisionUsers = {AutoProvisionUsers}, SsoOnly = {SsoOnly} }}";
}

public static class PutAdminOidcEndpoint
{
    public const string InvalidIssuerUrl = "Issuer URL must be a valid https URL (only localhost / 127.0.0.1 may use http).";
    public const string MissingClientId = "Client ID is required when single sign-on is enabled.";
    public const string InvalidDisplayName = "Display name must be at most 100 characters.";
    public const string InvalidSecret = "Client secret holds only printable characters with no spaces.";
    public const string SsoOnlyRequiresEnabled = "Single sign-on must be enabled before enabling SSO-only mode.";
    public const string SsoOnlySelfLockout = "Link your own account to this SSO provider before enabling SSO-only mode.";

    public static async Task<(OidcProviderConfig? Existing, ExternalLoginLink? CallerLink, IReadOnlyList<Guid> OrgPersonIds)> LoadAsync(
        PutAdminOidc? cmd,
        [NotBody] Person caller,
        IQuerySession session,
        CancellationToken ct)
    {
        var batch = session.CreateBatchQuery();
        var configTask = batch.Load<OidcProviderConfig>(caller.OrgId);
        var linkTask = batch.Query<ExternalLoginLink>()
            .FirstOrDefault(l => l.OrgId == caller.OrgId && l.PersonId == caller.Id);
        var personIdsTask = cmd?.SsoOnly == true
            ? batch.Query<Person>()
                .Where(p => p.OrgId == caller.OrgId)
                .Select(p => p.Id)
                .ToList()
            : null;
        await batch.Execute(ct);
        IReadOnlyList<Guid> personIds = personIdsTask is not null ? await personIdsTask : [];
        return (await configTask, await linkTask, personIds);
    }

    public static ProblemDetails Validate(PutAdminOidc cmd, [NotBody] ExternalLoginLink? callerLink)
    {
        if (cmd is null)
            return Refusals.BadRequest("Request body is required.");

        if (cmd.SsoOnly && !cmd.Enabled)
            return Refusals.BadRequest(SsoOnlyRequiresEnabled);

        if (!string.IsNullOrWhiteSpace(cmd.DisplayName) && cmd.DisplayName.Trim().Length > 100)
            return Refusals.BadRequest(InvalidDisplayName);

        if (cmd.Enabled || !string.IsNullOrWhiteSpace(cmd.IssuerUrl))
        {
            if (!OidcClient.IsValidIssuerUrl(cmd.IssuerUrl, out _))
                return Refusals.BadRequest(InvalidIssuerUrl);
        }

        if (cmd.Enabled && string.IsNullOrWhiteSpace(cmd.ClientId))
            return Refusals.BadRequest(MissingClientId);

        if (cmd.SsoOnly)
        {
            var normalizedIssuer = string.IsNullOrWhiteSpace(cmd.IssuerUrl)
                ? ""
                : OidcClient.NormalizeIssuer(cmd.IssuerUrl);
            if (callerLink is null || !string.Equals(callerLink.Issuer, normalizedIssuer, StringComparison.Ordinal))
                return Refusals.Conflict(SsoOnlySelfLockout);
        }

        if (!string.IsNullOrWhiteSpace(cmd.ClientSecret))
        {
            var trimmed = cmd.ClientSecret.Trim();
            if (!trimmed.All(c => c is > ' ' and < '\u007f'))
                return Refusals.BadRequest(InvalidSecret);
        }

        return WolverineContinue.NoProblems;
    }

    [Authorize(Policy = Policies.Admin)]
    [WolverinePut("/api/admin/oidc"), EmptyResponse]
    public static (IStorageAction<OidcProviderConfig>, IEnumerable<IMartenOp>) Put(
        PutAdminOidc cmd,
        [NotBody] OidcProviderConfig? existing,
        [NotBody] IReadOnlyList<Guid> orgPersonIds,
        [NotBody] Person caller,
        ISecretProtector protector,
        TimeProvider clock)
    {
        var normalizedIssuer = string.IsNullOrWhiteSpace(cmd.IssuerUrl)
            ? ""
            : OidcClient.NormalizeIssuer(cmd.IssuerUrl);
        var normalizedClientId = cmd.ClientId?.Trim() ?? "";

        var sameIssuerAndClient = existing is not null
            && string.Equals(existing.IssuerUrl, normalizedIssuer, StringComparison.Ordinal)
            && string.Equals(existing.ClientId, normalizedClientId, StringComparison.Ordinal);

        var config = existing ?? new OidcProviderConfig { OrgId = caller.OrgId };
        config.Enabled = cmd.Enabled;
        config.DisplayName = string.IsNullOrWhiteSpace(cmd.DisplayName) ? "Single sign-on" : cmd.DisplayName.Trim();
        config.IssuerUrl = normalizedIssuer;
        config.ClientId = normalizedClientId;

        var scopes = (cmd.Scopes ?? [])
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (!scopes.Contains("openid", StringComparer.Ordinal))
            scopes.Insert(0, "openid");
        if (scopes.Count == 1 && cmd.Scopes is null)
            scopes.AddRange(["profile", "email"]);
        config.Scopes = scopes;

        config.AllowedEmailDomains = (cmd.AllowedEmailDomains ?? [])
            .Select(d => d.Trim().TrimStart('@').ToLowerInvariant())
            .Where(d => !string.IsNullOrEmpty(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        config.AutoProvisionUsers = cmd.AutoProvisionUsers;
        config.SsoOnly = cmd.Enabled && cmd.SsoOnly;

        if (!string.IsNullOrWhiteSpace(cmd.ClientSecret))
        {
            var secret = cmd.ClientSecret.Trim();
            config.EncryptedClientSecret = protector.Protect(secret);
            config.ClientSecretLast4 = ProviderDirectory.Last4(secret);
        }
        else if (!sameIssuerAndClient)
        {
            config.EncryptedClientSecret = null;
            config.ClientSecretLast4 = null;
        }

        config.UpdatedAt = clock.GetUtcNow();
        var ops = new List<IMartenOp>();
        if (config.SsoOnly && orgPersonIds.Count > 0)
        {
            var ids = orgPersonIds.ToArray();
            ops.Add(MartenOps.DeleteWhere<Invite>(i => i.IsRecovery && i.UsedAt == null && ids.Contains(i.PersonId)));
        }
        return (Storage.Store(config), ops);
    }
}
