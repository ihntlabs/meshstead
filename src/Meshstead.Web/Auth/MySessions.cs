using Marten;
using Meshstead.Auth;
using Meshstead.Identity;
using Meshstead.Orgs;
using Meshstead.Web.Chat;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace Meshstead.Web.Auth;

public sealed record MySessionSummary(
    Guid Id,
    string SignInMethod,
    string DeviceLabel,
    bool IsPersistent,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    bool IsCurrent);

public sealed record SignOutOthersResult(int RevokedCount);

public static class ListMySessionsEndpoint
{
    [WolverineGet("/api/me/sessions")]
    public static async Task<IReadOnlyList<MySessionSummary>> Get(
        [NotBody] Person caller,
        IQuerySession session,
        HttpContext context,
        TimeProvider clock,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var currentSid = context.User.GetSessionId();
        var rows = await Marten.QueryableExtensions.ToListAsync(
            session.Query<UserSession>().Where(s => s.PersonId == caller.Id && s.ExpiresAt > now), ct);

        return rows
            .Select(s => new MySessionSummary(
                s.Id,
                s.SignInMethod,
                s.DeviceLabel,
                s.IsPersistent,
                s.CreatedAt,
                s.LastSeenAt,
                currentSid == s.Id))
            .OrderByDescending(s => s.IsCurrent)
            .ThenByDescending(s => s.LastSeenAt)
            .ToList();
    }
}

public static class RevokeMySessionEndpoint
{
    public static async Task<(ProblemDetails, UserSession?)> LoadAsync(
        Guid sessionId,
        [NotBody] Person caller,
        IQuerySession session,
        TimeProvider clock,
        CancellationToken ct)
    {
        var target = await session.LoadAsync<UserSession>(sessionId, ct);
        if (target is null || target.PersonId != caller.Id || target.ExpiresAt <= clock.GetUtcNow())
            return (Refusals.NotFound(), null);

        return (WolverineContinue.NoProblems, target);
    }

    public static ProblemDetails Validate(Guid sessionId, HttpContext context, TimeProvider clock)
    {
        if (!SignIns.SignedInRecently(context, clock))
            return SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.NotRecentReverifyTitle);

        if (context.User.GetSessionId() == sessionId)
            return SignIns.Problem(StatusCodes.Status409Conflict, SignInRules.CannotRevokeCurrentSessionTitle);

        return WolverineContinue.NoProblems;
    }

    [WolverineDelete("/api/me/sessions/{sessionId:guid}")]
    public static Delete<UserSession> Delete(
        Guid sessionId,
        [NotBody] Person caller,
        [NotBody] UserSession target,
        HttpContext context,
        ConnectionRegistry connections)
    {
        context.Response.OnCompleted(() =>
        {
            connections.AbortSession(caller.Id, sessionId);
            return Task.CompletedTask;
        });
        return Storage.Delete(target);
    }
}

public static class SignOutOtherSessionsEndpoint
{
    public static Task<(ProblemDetails, MeshsteadUser?)> LoadAsync(
        [NotBody] Person caller,
        UserManager<MeshsteadUser> users) =>
        SignIns.LoadLoginAsync(caller, users);

    public static ProblemDetails Validate(HttpContext context, TimeProvider clock)
    {
        if (!SignIns.SignedInRecently(context, clock))
            return SignIns.Problem(StatusCodes.Status403Forbidden, SignInRules.NotRecentReverifyTitle);

        return WolverineContinue.NoProblems;
    }

    // Idiom deviation: 409/500 is decided by Identity's UserManager.UpdateAsync outside Marten's transaction.
    [WolverinePost("/api/me/sessions/sign-out-others")]
    public static async Task<IResult> Post(
        [NotBody] Person caller,
        [NotBody] MeshsteadUser login,
        HttpContext context,
        IDocumentStore store,
        UserManager<MeshsteadUser> users,
        SignInManager<MeshsteadUser> signIn,
        ConnectionRegistry connections,
        TimeProvider clock,
        CancellationToken ct)
    {
        login.SecurityStamp = Guid.NewGuid().ToString("N");
        try
        {
            var result = await users.UpdateAsync(login);
            if (!result.Succeeded)
            {
                return SignIns.IsConcurrencyFailure(result)
                    ? SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle)
                    : SignIns.Refused(StatusCodes.Status500InternalServerError, PasswordRegisterEndpoint.WriteFailedTitle);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            return SignIns.Refused(StatusCodes.Status409Conflict, SignInRules.ConcurrencyConflictTitle);
        }

        var revokedCount = await SignIns.SignInAgainAfterCredentialChangeAsync(
            context, store, signIn, connections, login, caller.OrgId, clock, keepTime: true, ct: ct);
        return Results.Ok(new SignOutOthersResult(revokedCount));
    }
}
