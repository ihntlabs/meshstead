using System.Buffers.Text;
using System.Text.Json;
using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Wolverine;
using Wolverine.Http;

namespace Meshstead.Web.Auth;

public sealed record PasskeySummary(
    string Id,
    string? Name,
    DateTimeOffset CreatedAt,
    IReadOnlyList<string> Transports,
    bool IsBackedUp);

public sealed record MyPasskeysResponse(IReadOnlyList<PasskeySummary> Passkeys, bool CanRemoveLast);

public sealed record AddMyPasskey(JsonElement Credential, string? Name = null);

public sealed record RenameMyPasskey(string Name);

internal static class PasskeyMapping
{
    public static PasskeySummary ToSummary(UserPasskeyInfo passkey) =>
        new(
            Base64Url.EncodeToString(passkey.CredentialId),
            passkey.Name,
            passkey.CreatedAt,
            passkey.Transports ?? [],
            passkey.IsBackedUp);

    public static bool TryDecodeCredentialId(string? credentialId, out byte[] decoded)
    {
        decoded = [];
        if (string.IsNullOrEmpty(credentialId) || credentialId.Length > 1368)
            return false;

        Span<byte> buffer = stackalloc byte[1024];
        if (!Base64Url.TryDecodeFromChars(credentialId, buffer, out var written) || written == 0)
            return false;

        decoded = buffer[..written].ToArray();
        return true;
    }
}

public static class ListMyPasskeysEndpoint
{
    [WolverineGet("/api/me/passkeys")]
    public static async Task<MyPasskeysResponse> Get(
        [NotBody] Person caller,
        UserManager<MeshsteadUser> users,
        IQuerySession session,
        CancellationToken ct)
    {
        var login = await users.FindByIdAsync(caller.Id.ToString());
        var passkeys = login is not null ? await users.GetPasskeysAsync(login) : [];
        var config = await session.LoadAsync<OidcProviderConfig>(caller.OrgId, ct);
        var link = await Marten.QueryableExtensions.FirstOrDefaultAsync(
            session.Query<ExternalLoginLink>(), l => l.OrgId == caller.OrgId && l.PersonId == caller.Id, ct);

        var summaries = passkeys
            .OrderBy(p => p.CreatedAt)
            .Select(PasskeyMapping.ToSummary)
            .ToList();

        var canRemoveLast = SignInMethods.CanRemovePasskey(login, 1, link, config);
        return new MyPasskeysResponse(summaries, canRemoveLast);
    }
}

public static class BeginMyPasskeyEndpoint
{
    public static async Task<ProblemDetails> BeforeAsync(
        [NotBody] Person caller,
        IQuerySession session,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        var gate = await LocalAuthGate.CheckAsync(session, caller.OrgId, ct);
        if (gate != WolverineContinue.NoProblems)
            return gate;

        if (!SignIns.SignedInRecently(context, clock))
            return SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.NotRecentReverifyTitle);

        return WolverineContinue.NoProblems;
    }

    // Idiom deviation: returns raw WebAuthn creation options JSON built by ASP.NET Identity.
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/passkeys/options")]
    public static async Task<ContentHttpResult> Post(
        [NotBody] Person caller,
        SignInManager<MeshsteadUser> signIn)
    {
        var json = await signIn.MakePasskeyCreationOptionsAsync(new PasskeyUserEntity
        {
            Id = caller.Id.ToString(),
            Name = caller.DisplayName,
            DisplayName = caller.DisplayName,
        });
        return TypedResults.Content(json, "application/json");
    }
}

public static class AddMyPasskeyEndpoint
{
    public static async Task<ProblemDetails> BeforeAsync(
        [NotBody] Person caller,
        IQuerySession session,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        var gate = await LocalAuthGate.CheckAsync(session, caller.OrgId, ct);
        if (gate != WolverineContinue.NoProblems)
            return gate;

        if (!SignIns.SignedInRecently(context, clock))
            return SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.NotRecentReverifyTitle);

        return WolverineContinue.NoProblems;
    }

    public static Task<(ProblemDetails, MeshsteadUser?)> LoadAsync(
        [NotBody] Person caller,
        UserManager<MeshsteadUser> users) =>
        SignIns.LoadLoginAsync(caller, users);

    public static async Task<(ProblemDetails, UserPasskeyInfo?)> ValidateAsync(
        AddMyPasskey cmd,
        [NotBody] Person caller,
        SignInManager<MeshsteadUser> signIn)
    {
        if (!string.IsNullOrEmpty(cmd.Name) && SignInRules.PasskeyNameProblem(cmd.Name) is { } nameProblem)
            return (SignIns.Problem(StatusCodes.Status400BadRequest, nameProblem), null);

        PasskeyAttestationResult attestation;
        try
        {
            attestation = await signIn.PerformPasskeyAttestationAsync(cmd.Credential.GetRawText());
        }
        catch (Exception e) when (e is PasskeyException or JsonException or InvalidOperationException or FormatException)
        {
            return (new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = PasskeyRegisterEndpoint.UnverifiedTitle,
                Detail = e.Message,
            }, null);
        }

        if (!attestation.Succeeded)
        {
            return (new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = PasskeyRegisterEndpoint.UnverifiedTitle,
                Detail = attestation.Failure?.Message,
            }, null);
        }

        if (attestation.UserEntity.Id != caller.Id.ToString())
            return (SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.PasskeyWrongAccountTitle), null);

        return (WolverineContinue.NoProblems, attestation.Passkey);
    }

    // Idiom deviation: 409/500 is decided by Identity's passkey store write.
    [EnableRateLimiting(PasswordRateLimit.Policy)]
    [WolverinePost("/api/me/passkeys")]
    public static async Task<IResult> Post(
        AddMyPasskey cmd,
        [NotBody] Person caller,
        [NotBody] MeshsteadUser login,
        [NotBody] UserPasskeyInfo passkey,
        UserManager<MeshsteadUser> users)
    {
        passkey.Name = string.IsNullOrWhiteSpace(cmd.Name) ? null : cmd.Name.Trim();

        IdentityResult result;
        try
        {
            result = await users.AddOrUpdatePasskeyAsync(login, passkey);
        }
        catch (DbUpdateException)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.ConcurrencyConflictTitle);
        }

        if (!result.Succeeded)
        {
            return SignIns.IsConcurrencyFailure(result)
                ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.ConcurrencyConflictTitle)
                : Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "Could not store the passkey.");
        }

        var summary = PasskeyMapping.ToSummary(passkey);
        return Results.Created($"/api/me/passkeys/{summary.Id}", summary);
    }

    public static OutgoingMessages After(IResult result, [NotBody] Person caller) =>
        result is Created<PasskeySummary>
            ? [new NotifySecurityEvent(caller.OrgId, caller.Id, SecurityAlertKind.PasskeyAdded)]
            : [];
}

public static class RenameMyPasskeyEndpoint
{
    public static async Task<(ProblemDetails, MeshsteadUser?, UserPasskeyInfo?)> LoadAsync(
        [NotBody] Person caller,
        string credentialId,
        UserManager<MeshsteadUser> users)
    {
        if (!PasskeyMapping.TryDecodeCredentialId(credentialId, out var decodedId))
            return (SignIns.Problem(StatusCodes.Status404NotFound, "Passkey not found."), null, null);

        var login = await users.FindByIdAsync(caller.Id.ToString());
        if (login is null)
            return (SignIns.Problem(StatusCodes.Status404NotFound, "Passkey not found."), null, null);

        var passkey = await users.GetPasskeyAsync(login, decodedId);
        if (passkey is null)
            return (SignIns.Problem(StatusCodes.Status404NotFound, "Passkey not found."), null, null);

        return (WolverineContinue.NoProblems, login, passkey);
    }

    public static ProblemDetails Validate(RenameMyPasskey cmd)
    {
        if (SignInRules.PasskeyNameProblem(cmd.Name) is { } nameProblem)
            return SignIns.Problem(StatusCodes.Status400BadRequest, nameProblem);

        return WolverineContinue.NoProblems;
    }

    // Idiom deviation: 409/500 is decided by Identity's passkey store write.
    [WolverinePut("/api/me/passkeys/{credentialId}")]
    public static async Task<IResult> Put(
        RenameMyPasskey cmd,
        [NotBody] Person caller,
        [NotBody] MeshsteadUser login,
        [NotBody] UserPasskeyInfo passkey,
        UserManager<MeshsteadUser> users)
    {
        passkey.Name = cmd.Name.Trim();

        IdentityResult result;
        try
        {
            result = await users.AddOrUpdatePasskeyAsync(login, passkey);
        }
        catch (DbUpdateException)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.ConcurrencyConflictTitle);
        }

        if (!result.Succeeded)
        {
            return SignIns.IsConcurrencyFailure(result)
                ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.ConcurrencyConflictTitle)
                : Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "Could not rename the passkey.");
        }

        return Results.Ok(PasskeyMapping.ToSummary(passkey));
    }
}

public static class DeleteMyPasskeyEndpoint
{
    // Idiom deviation: Identity's RemovePasskeyAsync deletes the passkey row before calling UpdateUserAsync,
    // so an explicit EF transaction is required to roll back the passkey delete on a ConcurrencyStamp conflict.
    [WolverineDelete("/api/me/passkeys/{credentialId}")]
    public static async Task<IResult> Delete(
        [NotBody] Person caller,
        string credentialId,
        UserManager<MeshsteadUser> users,
        IdentityDb db,
        IQuerySession session,
        IDocumentStore store,
        SignInManager<MeshsteadUser> signIn,
        ConnectionRegistry connections,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!PasskeyMapping.TryDecodeCredentialId(credentialId, out var decodedId))
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Passkey not found.");

        var login = await users.FindByIdAsync(caller.Id.ToString());
        if (login is null)
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Passkey not found.");

        var passkeys = await users.GetPasskeysAsync(login);
        if (!passkeys.Any(p => p.CredentialId.AsSpan().SequenceEqual(decodedId)))
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Passkey not found.");

        if (!SignIns.SignedInRecently(context, clock))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: SignInRules.NotRecentReverifyTitle);

        var config = await session.LoadAsync<OidcProviderConfig>(caller.OrgId, ct);
        var link = await Marten.QueryableExtensions.FirstOrDefaultAsync(
            session.Query<ExternalLoginLink>(), l => l.OrgId == caller.OrgId && l.PersonId == caller.Id, ct);

        if (!SignInMethods.CanRemovePasskey(login, passkeys.Count, link, config))
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.LastSignInMethodTitle);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        login.SecurityStamp = Guid.NewGuid().ToString("N");

        IdentityResult result;
        try
        {
            result = await users.RemovePasskeyAsync(login, decodedId);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.ConcurrencyConflictTitle);
        }

        if (!result.Succeeded)
        {
            return SignIns.IsConcurrencyFailure(result)
                ? Results.Problem(statusCode: StatusCodes.Status409Conflict, title: SignInRules.ConcurrencyConflictTitle)
                : Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "Could not remove the passkey.");
        }

        await tx.CommitAsync(ct);
        await SignIns.SignInAgainAfterCredentialChangeAsync(context, store, signIn, connections, login, caller.OrgId, clock, keepTime: true, ct: ct);
        return Results.NoContent();
    }

    public static OutgoingMessages After(IResult result, [NotBody] Person caller) =>
        result is NoContent
            ? [new NotifySecurityEvent(caller.OrgId, caller.Id, SecurityAlertKind.PasskeyRemoved)]
            : [];
}
