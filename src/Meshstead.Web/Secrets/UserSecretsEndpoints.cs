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
    string? PublicKey = null);

public sealed record SecretsListView(
    bool KeyConfigured,
    IReadOnlyList<UserSecretView> Secrets);

public sealed record SaveUserSecretRequest(
    string? Kind = null,
    string? Description = null,
    string? Username = null,
    string? Value = null);

public sealed record GenerateSshKeyRequest(
    string? Description = null,
    string? Username = null);

public static class UserSecretsEndpoints
{
    private static UserSecretView ToView(UserSecret s) => new(
        s.Name,
        UserSecretRules.ToWireKind(s.Kind),
        s.Description,
        s.Username,
        UserSecretRules.EnvVarsFor(s.Name, s.Kind, s.Username),
        s.UpdatedAt,
        s.PublicKey);

    private static IResult BadRequestResult(string title) =>
        TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: title);

    [WolverineGet("/api/me/secrets")]
    public static async Task<SecretsListView> List([NotBody] Person caller, SecretKey key, UserSecretStore secrets, CancellationToken ct)
    {
        var list = await secrets.ListAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), ct);
        return new SecretsListView(key.Present, [.. list.Select(ToView)]);
    }

    [WolverinePut("/api/me/secrets/{name}")]
    public static async Task<IResult> Put(
        string name,
        SaveUserSecretRequest? body,
        [NotBody] Person caller,
        SecretKey key,
        UserSecretStore secrets,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!key.Present)
            return TypedResults.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: GitConnectionProblems.NoKey);

        if (!UserSecretRules.TryNormalizeName(name, out var normalized, out var nameError))
            return BadRequestResult(nameError!);

        if (body is null)
            return BadRequestResult("Send the secret details.");

        if (!UserSecretRules.TryParseKind(body.Kind, out var kind))
            return BadRequestResult("Secret kind must be token, login, or ssh_key.");

        var desc = (body.Description ?? "").Trim();
        if (desc.Length > UserSecretRules.MaxDescriptionLength)
            return BadRequestResult($"Description must be at most {UserSecretRules.MaxDescriptionLength} characters.");

        var username = kind switch
        {
            UserSecretKind.Login => (body.Username ?? "").Trim(),
            UserSecretKind.SshKey => string.IsNullOrWhiteSpace(body.Username) ? null : body.Username.Trim(),
            _ => null,
        };
        if (kind == UserSecretKind.Login && string.IsNullOrEmpty(username))
            return BadRequestResult("Enter a username for login credentials.");
        if (username is not null && username.Length > UserSecretRules.MaxUsernameLength)
            return BadRequestResult($"Username must be at most {UserSecretRules.MaxUsernameLength} characters.");

        if (body.Value is not null)
        {
            if (body.Value.Contains('\0', StringComparison.Ordinal))
                return BadRequestResult("Secret value contains an invalid character.");
            if (System.Text.Encoding.UTF8.GetByteCount(body.Value) > UserSecretRules.MaxValueBytes)
                return BadRequestResult($"Secret value must be at most {UserSecretRules.MaxValueBytes} bytes.");
        }

        try
        {
            var saved = await secrets.SaveAsync(
                new OrgId(caller.OrgId),
                new PersonId(caller.Id),
                normalized,
                kind,
                desc,
                username,
                string.IsNullOrEmpty(body.Value) ? null : body.Value,
                clock.GetUtcNow(),
                ct);
            return TypedResults.Ok(ToView(saved));
        }
        catch (UserSecretRaceException e)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: e.Message);
        }
        catch (ArgumentException e)
        {
            return BadRequestResult(e.Message);
        }
        catch (InvalidOperationException e)
        {
            return BadRequestResult(e.Message);
        }
    }

    [WolverinePost("/api/me/secrets/{name}/generate-ssh-key")]
    public static async Task<IResult> GenerateSshKey(
        string name,
        GenerateSshKeyRequest? body,
        [NotBody] Person caller,
        SecretKey key,
        UserSecretStore secrets,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!key.Present)
            return TypedResults.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: GitConnectionProblems.NoKey);

        if (!UserSecretRules.TryNormalizeName(name, out var normalized, out var nameError))
            return BadRequestResult(nameError!);

        var desc = (body?.Description ?? "").Trim();
        if (desc.Length > UserSecretRules.MaxDescriptionLength)
            return BadRequestResult($"Description must be at most {UserSecretRules.MaxDescriptionLength} characters.");

        var username = string.IsNullOrWhiteSpace(body?.Username) ? null : body.Username.Trim();
        if (username is not null && username.Length > UserSecretRules.MaxUsernameLength)
            return BadRequestResult($"Username must be at most {UserSecretRules.MaxUsernameLength} characters.");

        try
        {
            var saved = await secrets.GenerateSshKeyAsync(
                new OrgId(caller.OrgId),
                new PersonId(caller.Id),
                normalized,
                desc,
                username,
                clock.GetUtcNow(),
                ct);
            return TypedResults.Ok(ToView(saved));
        }
        catch (UserSecretRaceException e)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: e.Message);
        }
        catch (ArgumentException e)
        {
            return BadRequestResult(e.Message);
        }
        catch (InvalidOperationException e)
        {
            return BadRequestResult(e.Message);
        }
    }

    [WolverineDelete("/api/me/secrets/{name}")]
    public static async Task<IResult> Delete(string name, [NotBody] Person caller, UserSecretStore secrets, CancellationToken ct)
    {
        if (!UserSecretRules.TryNormalizeName(name, out var normalized, out _))
            return TypedResults.NotFound();
        var removed = await secrets.DeleteAsync(new OrgId(caller.OrgId), new PersonId(caller.Id), normalized, ct);
        return removed ? TypedResults.NoContent() : TypedResults.NotFound();
    }
}
