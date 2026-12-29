using System.Security.Claims;
using System.Text.Encodings.Web;
using Marten;
using Marten.Patching;
using Meshstead.ApiKeys;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Wolverine.Attributes;

namespace Meshstead.Web.Auth;

/// <summary>
/// Authenticates <c>Authorization: Bearer msk_...</c> personal API keys into standard Meshstead
/// claims (<c>PersonId</c>, <c>OrgId</c>, <c>Role</c>) for API and <c>/v1</c> endpoints.
/// </summary>
[WolverineIgnore]
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IDocumentStore store,
    TimeProvider clock)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";
    public const string ApiKeyIdClaim = "meshstead:api_key_id";
    public const string ApiKeyScopeClaim = "meshstead:api_key_scope";
    public const string DefaultAgentClaim = "meshstead:api_key_default_agent";
    private const string BearerPrefix = "Bearer ";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            return AuthenticateResult.NoResult();

        var token = header[BearerPrefix.Length..].Trim();
        if (!ApiKeyCrypto.LooksLikeApiKey(token))
            return AuthenticateResult.NoResult();

        var hash = ApiKeyCrypto.Hash(token);
        await using var query = store.QuerySession();
        var key = await query.Query<PersonalApiKey>()
            .FirstOrDefaultAsync(k => k.KeyHash == hash, Context.RequestAborted);

        if (key is null || key.RevokedAt is not null || !ApiKeyCrypto.Verify(token, key.KeyHash))
            return AuthenticateResult.Fail("Invalid or revoked API key.");

        var person = await query.LoadAsync<Person>(key.PersonId, Context.RequestAborted);
        if (person is null || person.DisabledAt is not null || person.ErasedAt is not null || person.OrgId != key.OrgId || !Enum.IsDefined(person.Role))
            return AuthenticateResult.Fail("API key owner is not an active person in the org.");

        var now = clock.GetUtcNow();
        if (key.LastUsedAt is null || now - key.LastUsedAt > TimeSpan.FromMinutes(1))
        {
            try
            {
                await using var write = store.LightweightSession();
                write.Patch<PersonalApiKey>(k => k.Id == key.Id && k.RevokedAt == null)
                    .Set(k => k.LastUsedAt, now);
                await write.SaveChangesAsync(Context.RequestAborted);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Best-effort LastUsedAt update failed for API key {KeyId}.", key.Id);
            }
        }

        var effectiveRole = person.Role == OrgRole.Admin && key.HasScope(ApiKeyScopes.Admin)
            ? OrgRole.Admin
            : OrgRole.Member;

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, person.Id.ToString()),
            new(ClaimTypes.Name, person.Id.ToString("N")),
            new(ClaimsPrincipalExtensions.PersonClaim, person.Id.ToString()),
            new("meshstead:org", person.OrgId.ToString()),
            new(ClaimTypes.Role, effectiveRole.ToString()),
            new(ApiKeyIdClaim, key.Id.ToString()),
        };
        if (key.Scopes is not { Count: > 0 } || key.HasScope(ApiKeyScopes.Chat))
            claims.Add(new(ApiKeyScopeClaim, ApiKeyScopes.Chat));
        if (person.Role == OrgRole.Admin && key.HasScope(ApiKeyScopes.Admin))
            claims.Add(new(ApiKeyScopeClaim, ApiKeyScopes.Admin));
        if (!string.IsNullOrEmpty(key.DefaultAgentId))
            claims.Add(new(DefaultAgentClaim, key.DefaultAgentId));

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
