using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Web.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Secrets;

public sealed record UserSecretView(
    string Name,
    string Kind,
    string Description,
    string? Username,
    IReadOnlyList<string> EnvVars,
    DateTimeOffset UpdatedAt,
    string? PublicKey = null,
    IReadOnlyList<string>? AllowedHosts = null,
    bool AllowUrlSubstitution = false,
    bool AllowBodySubstitution = false);

public sealed record SecretsListView(
    bool KeyConfigured,
    IReadOnlyList<UserSecretView> Secrets);

public sealed record SaveUserSecretRequest(
    string? Kind = null,
    string? Description = null,
    string? Username = null,
    string? Value = null,
    IReadOnlyList<string>? AllowedHosts = null,
    bool? AllowUrlSubstitution = null,
    bool? AllowBodySubstitution = null);

public sealed record GenerateSshKeyRequest(
    string? Description = null,
    string? Username = null);

internal static class UserSecretViewMapper
{
    public static UserSecretView ToView(UserSecret s) => new(
        s.Name,
        UserSecretRules.ToWireKind(s.Kind),
        s.Description,
        s.Username,
        UserSecretRules.EnvVarsFor(s.Name, s.Kind, s.Username),
        s.UpdatedAt,
        s.PublicKey,
        s.AllowedHosts is { Count: > 0 } ? s.AllowedHosts : null,
        s.AllowUrlSubstitution,
        s.AllowBodySubstitution);

    public static ProblemDetails ServiceUnavailable(string title) => new()
    {
        Status = StatusCodes.Status503ServiceUnavailable,
        Title = title,
    };
}

public static class ListUserSecretsEndpoint
{
    [WolverineGet("/api/me/secrets")]
    public static async Task<SecretsListView> Get(
        [NotBody] Person caller,
        SecretKey key,
        UserSecretStore secrets,
        CancellationToken ct)
    {
        var list = await secrets.ListAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), ct);
        return new SecretsListView(key.Present, [.. list.Select(UserSecretViewMapper.ToView)]);
    }
}

public static class PutUserSecretEndpoint
{
    public sealed record Plan(
        string NormalizedName,
        UserSecretKind Kind,
        string Description,
        string? Username,
        string? Value,
        IReadOnlyList<string>? AllowedHosts,
        bool? AllowUrlSubstitution,
        bool? AllowBodySubstitution);

    public static (ProblemDetails, Plan?) Validate(
        string name,
        SaveUserSecretRequest? body,
        SecretKey key)
    {
        if (!key.Present)
            return (UserSecretViewMapper.ServiceUnavailable(GitConnectionProblems.NoKey), null);

        if (!UserSecretRules.TryNormalizeName(name, out var normalized, out var nameError))
            return (Refusals.BadRequest(nameError!), null);

        if (body is null)
            return (Refusals.BadRequest("Send the secret details."), null);

        if (!UserSecretRules.TryParseKind(body.Kind, out var kind))
            return (Refusals.BadRequest("Secret kind must be token, login, or ssh_key."), null);

        var desc = (body.Description ?? "").Trim();
        if (desc.Length > UserSecretRules.MaxDescriptionLength)
            return (Refusals.BadRequest($"Description must be at most {UserSecretRules.MaxDescriptionLength} characters."), null);

        var username = kind switch
        {
            UserSecretKind.Login => (body.Username ?? "").Trim(),
            UserSecretKind.SshKey => string.IsNullOrWhiteSpace(body.Username) ? null : body.Username.Trim(),
            _ => null,
        };
        if (kind == UserSecretKind.Login && string.IsNullOrEmpty(username))
            return (Refusals.BadRequest("Enter a username for login credentials."), null);
        if (username is not null && username.Length > UserSecretRules.MaxUsernameLength)
            return (Refusals.BadRequest($"Username must be at most {UserSecretRules.MaxUsernameLength} characters."), null);

        if (body.Value is not null)
        {
            if (body.Value.Contains('\0', StringComparison.Ordinal))
                return (Refusals.BadRequest("Secret value contains an invalid character."), null);
            if (System.Text.Encoding.UTF8.GetByteCount(body.Value) > UserSecretRules.MaxValueBytes)
                return (Refusals.BadRequest($"Secret value must be at most {UserSecretRules.MaxValueBytes} bytes."), null);
        }

        IReadOnlyList<string>? allowedHosts = null;
        if (body.AllowedHosts is not null)
        {
            if (!UserSecretRules.TryNormalizeAllowedHosts(body.AllowedHosts, kind, out var normalizedHosts, out var hostsError))
                return (Refusals.BadRequest(hostsError!), null);
            allowedHosts = normalizedHosts;
        }

        if (body.AllowUrlSubstitution == true || body.AllowBodySubstitution == true)
        {
            if (kind == UserSecretKind.SshKey)
                return (Refusals.BadRequest("URL and body substitution apply only to host-bound token and login secrets."), null);
            if (allowedHosts is { Count: 0 })
                return (Refusals.BadRequest("Pin at least one allowed host before enabling URL or body substitution."), null);
        }

        var value = string.IsNullOrEmpty(body.Value) ? null : body.Value;
        return (WolverineContinue.NoProblems, new Plan(
            normalized, kind, desc, username, value, allowedHosts, body.AllowUrlSubstitution, body.AllowBodySubstitution));
    }

    [WolverinePut("/api/me/secrets/{name}")]
    public static async Task<IResult> Put(
        string name,
        SaveUserSecretRequest? body,
        [NotBody] Plan plan,
        [NotBody] Person caller,
        UserSecretStore secrets,
        TimeProvider clock,
        CancellationToken ct)
    {
        try
        {
            var saved = await secrets.SaveAsync(
                new OrgId(caller.OrgId),
                new PersonId(caller.Id),
                plan.NormalizedName,
                plan.Kind,
                plan.Description,
                plan.Username,
                plan.Value,
                publicKey: null,
                plan.AllowedHosts,
                plan.AllowUrlSubstitution,
                plan.AllowBodySubstitution,
                clock.GetUtcNow(),
                ct);
            return TypedResults.Ok(UserSecretViewMapper.ToView(saved));
        }
        catch (UserSecretRaceException e)
        {
            return TypedResults.Problem(Refusals.Conflict(e.Message));
        }
        catch (ArgumentException e)
        {
            return TypedResults.Problem(Refusals.BadRequest(e.Message));
        }
        catch (InvalidOperationException e)
        {
            return TypedResults.Problem(Refusals.BadRequest(e.Message));
        }
    }
}

public static class GenerateSshKeyEndpoint
{
    public sealed record Plan(
        string NormalizedName,
        string Description,
        string? Username);

    public static (ProblemDetails, Plan?) Validate(
        string name,
        GenerateSshKeyRequest? body,
        SecretKey key)
    {
        if (!key.Present)
            return (UserSecretViewMapper.ServiceUnavailable(GitConnectionProblems.NoKey), null);

        if (!UserSecretRules.TryNormalizeName(name, out var normalized, out var nameError))
            return (Refusals.BadRequest(nameError!), null);

        var desc = (body?.Description ?? "").Trim();
        if (desc.Length > UserSecretRules.MaxDescriptionLength)
            return (Refusals.BadRequest($"Description must be at most {UserSecretRules.MaxDescriptionLength} characters."), null);

        var username = string.IsNullOrWhiteSpace(body?.Username) ? null : body.Username.Trim();
        if (username is not null && username.Length > UserSecretRules.MaxUsernameLength)
            return (Refusals.BadRequest($"Username must be at most {UserSecretRules.MaxUsernameLength} characters."), null);

        return (WolverineContinue.NoProblems, new Plan(normalized, desc, username));
    }

    [WolverinePost("/api/me/secrets/{name}/generate-ssh-key")]
    public static async Task<IResult> Post(
        string name,
        GenerateSshKeyRequest? body,
        [NotBody] Plan plan,
        [NotBody] Person caller,
        UserSecretStore secrets,
        TimeProvider clock,
        CancellationToken ct)
    {
        try
        {
            var saved = await secrets.GenerateSshKeyAsync(
                new OrgId(caller.OrgId),
                new PersonId(caller.Id),
                plan.NormalizedName,
                plan.Description,
                plan.Username,
                clock.GetUtcNow(),
                ct);
            return TypedResults.Ok(UserSecretViewMapper.ToView(saved));
        }
        catch (UserSecretRaceException e)
        {
            return TypedResults.Problem(Refusals.Conflict(e.Message));
        }
        catch (ArgumentException e)
        {
            return TypedResults.Problem(Refusals.BadRequest(e.Message));
        }
        catch (InvalidOperationException e)
        {
            return TypedResults.Problem(Refusals.BadRequest(e.Message));
        }
    }
}

public static class DeleteUserSecretEndpoint
{
    public sealed record NormalizedName(string Value);

    public static (ProblemDetails, NormalizedName?) Validate(string name)
    {
        if (!UserSecretRules.TryNormalizeName(name, out var normalized, out _))
            return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, new NormalizedName(normalized));
    }

    [WolverineDelete("/api/me/secrets/{name}")]
    public static async Task<IResult> Delete(
        string name,
        [NotBody] NormalizedName normalized,
        [NotBody] Person caller,
        UserSecretStore secrets,
        CancellationToken ct)
    {
        var removed = await secrets.DeleteAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), normalized.Value, ct);
        return removed ? TypedResults.NoContent() : TypedResults.NotFound();
    }
}
