using Microsoft.AspNetCore.Mvc;

namespace Meshstead.Web;

/// <summary>
/// The refusals a gate, loader or <c>Validate</c> hands Wolverine (skill wolverine-http-return-types, decision table row 1:
/// "<c>ProblemDetails { Status = n, Title = ... }</c> from <c>Validate</c>/<c>ValidateAsync</c> ... or as the first item of a
/// <c>Load</c>/<c>LoadAsync</c> tuple"). Each call builds a new <see cref="ProblemDetails"/> with its <see cref="ProblemDetails.Status"/>
/// set: without a status the answer is a 500, and the writer fills in <c>Type</c> and <c>Title</c> on the object it is given, so a
/// shared instance would carry what an earlier request wrote ("The empty-body question"). Going on is
/// <c>WolverineContinue.NoProblems</c>, by reference, never one of these and never <c>null</c> (a null throws).
/// <para>
/// <see cref="Forbidden"/> and <see cref="NotFound"/> carry no title of their own: the RFC defaults fill it, so the body is the
/// same for every request with that status (owner's default 1, 2026-11-16) and tells the caller nothing an empty one did not.
/// Never give them a room's name or anything else read from what was refused.
/// </para>
/// </summary>
public static class Refusals
{
    /// <summary>404, <c>{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.5","title":"Not Found","status":404}</c>.</summary>
    public static ProblemDetails NotFound() => new() { Status = StatusCodes.Status404NotFound };

    /// <summary>403, <c>{"type":"https://tools.ietf.org/html/rfc9110#section-15.5.4","title":"Forbidden","status":403}</c>.</summary>
    public static ProblemDetails Forbidden() => new() { Status = StatusCodes.Status403Forbidden };

    /// <summary>409 with <paramref name="title"/>: the request is fine, the state it found refuses it (an archived room).</summary>
    public static ProblemDetails Conflict(string title) => new() { Status = StatusCodes.Status409Conflict, Title = title };

    /// <summary>400 with <paramref name="title"/>: the request itself is wrong.</summary>
    public static ProblemDetails BadRequest(string title) => new() { Status = StatusCodes.Status400BadRequest, Title = title };
}
