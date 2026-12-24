using System.Text.Json;
using Meshstead.Apps;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Apps;

public sealed record AppSqlRequest(string Sql, IReadOnlyList<JsonElement>? Params = null);

public static class QueryAppDbEndpoint
{
    public static async Task<(ProblemDetails, MeshsteadApp?)> LoadAsync(
        Guid appId,
        [NotBody] Person caller,
        AppStore apps,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var app = await apps.GetByIdForViewerAsync(caller.OrgId, appId, new PersonId(caller.Id), org, ct);
        return app is null
            ? (Refusals.NotFound(), null)
            : (WolverineContinue.NoProblems, app);
    }

    public static ProblemDetails Validate(AppSqlRequest? cmd)
    {
        if (cmd is null || string.IsNullOrWhiteSpace(cmd.Sql))
            return Refusals.BadRequest("SQL statement is required.");

        if (cmd.Sql.Length > AppSqliteService.MaxSqlLength)
            return Refusals.BadRequest($"SQL statement exceeds the {AppSqliteService.MaxSqlLength:N0} character limit.");

        if (cmd.Params is { Count: > AppSqliteService.MaxParams })
            return Refusals.BadRequest($"SQL statement accepts at most {AppSqliteService.MaxParams} parameters.");

        return WolverineContinue.NoProblems;
    }

    // Idiom deviation: returns TypedResults to map AppSqlException (SQL/sandbox/timeout errors) to 400/408 ProblemDetails.
    [WolverinePost("/api/apps/{appId:guid}/db/query")]
    public static async Task<IResult> Post(
        AppSqlRequest cmd,
        [NotBody] MeshsteadApp app,
        AppSqliteService sqlite,
        CancellationToken ct)
    {
        try
        {
            var result = await sqlite.QueryAsync(app.Id, cmd.Sql, cmd.Params, ct);
            return TypedResults.Ok(result);
        }
        catch (AppSqlException ex) when (ex.IsTimeout)
        {
            return TypedResults.Problem(new ProblemDetails
            {
                Status = StatusCodes.Status408RequestTimeout,
                Title = ex.Message,
            });
        }
        catch (AppSqlException ex)
        {
            return TypedResults.Problem(Refusals.BadRequest(ex.Message));
        }
    }
}
