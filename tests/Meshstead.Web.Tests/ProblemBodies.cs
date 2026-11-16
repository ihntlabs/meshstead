using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Http;

namespace Meshstead.Web.Tests;

/// <summary>
/// The exact bodies of the fixed refusals (owner's default 1, 2026-11-16): a 403 or 404 that a gate, loader or <c>Validate</c>
/// answers carries the RFC problem body, the same bytes for every request with that status, so it tells a caller nothing an
/// empty body did not. Pin these in place of <c>""</c>. (An ASP.NET authorization-policy 403 is not ours and stays empty.)
/// </summary>
public static class ProblemBodies
{
    public const string Forbidden = "{\"type\":\"https://tools.ietf.org/html/rfc9110#section-15.5.4\",\"title\":\"Forbidden\",\"status\":403}";
    public const string NotFound = "{\"type\":\"https://tools.ietf.org/html/rfc9110#section-15.5.5\",\"title\":\"Not Found\",\"status\":404}";

    /// <summary>The content type every problem answer carries.</summary>
    public const string ContentType = "application/problem+json";

    /// <summary>The bytes for a refusal's status: <see cref="Forbidden"/> or <see cref="NotFound"/>.</summary>
    public static string For(int status) => status switch
    {
        403 => Forbidden,
        404 => NotFound,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "only 403 and 404 have a fixed body"),
    };
}

/// <summary>
/// What a refusal looks like on the wire, written by Wolverine's own <c>WriteProblems</c> (the call every generated chain makes
/// when a <c>Load</c>/<c>Validate</c> hands back anything but <see cref="WolverineContinue.NoProblems"/>), with the test host's
/// services, so whatever the host registers for problem answers is in it. A gate's unit test can then pin the bytes its answer
/// would send without a route that answers it.
/// </summary>
public sealed class ProblemWire(WolverineHttpOptions options) : HttpHandler(options)
{
    public sealed record Written(int Status, string? ContentType, string Body);

    public override Task Handle(HttpContext httpContext) => throw new NotSupportedException("a writer only");

    public static async Task<Written> WriteAsync(MeshsteadFixture f, ProblemDetails problem)
    {
        using var scope = f.Host.Services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        using var body = new MemoryStream();
        context.Response.Body = body;
        await new ProblemWire(f.Host.Services.GetRequiredService<WolverineHttpOptions>()).WriteAsync(problem, context);
        return new Written(context.Response.StatusCode, context.Response.ContentType, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    private Task WriteAsync(ProblemDetails problem, HttpContext context) => WriteProblems(problem, context);
}
