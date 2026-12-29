using Meshstead.Apps;
using Meshstead.Orgs;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace Meshstead.Web.Apps;

public static class ExecAppDbEndpoint
{
    public sealed record ExecAppContext(MeshsteadApp App, bool CanManage);

    public static async Task<(ProblemDetails, ExecAppContext?)> LoadAsync(
        Guid appId,
        [NotBody] Person caller,
        AppStore apps,
        IOrgSnapshotSource snapshots,
        CancellationToken ct)
    {
        var org = await snapshots.GetAsync(new OrgId(caller.OrgId), ct);
        var callerId = new PersonId(caller.Id);
        var app = await apps.GetByIdAsync(caller.OrgId, appId, ct);
        if (app is null || !AppAccess.CanRead(app, callerId, org))
            return (Refusals.NotFound(), null);

        if (!AppAccess.CanWriteData(app, callerId, org))
            return (Refusals.Forbidden(), null);

        return (WolverineContinue.NoProblems, new ExecAppContext(app, AppAccess.CanManage(app, callerId, org)));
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

    // Idiom deviation: returns TypedResults to map AppSqlException (SQL/sandbox/forbidden/timeout errors) to 400/403/408 ProblemDetails.
    [WolverinePost("/api/apps/{appId:guid}/db/exec")]
    public static async Task<IResult> Post(
        AppSqlRequest cmd,
        [NotBody] ExecAppContext context,
        AppStore apps,
        AppSqliteService sqlite,
        CancellationToken ct)
    {
        var app = context.App;
        try
        {
            var result = await sqlite.ExecAsync(
                app.Id,
                cmd.Sql,
                cmd.Params,
                ct,
                verifyExists: async innerCt => await apps.GetByIdAsync(app.OrgId, app.Id, innerCt) is not null,
                allowSchemaChanges: context.CanManage);
            return TypedResults.Ok(result);
        }
        catch (AppDeletedException)
        {
            return TypedResults.Problem(Refusals.NotFound());
        }
        catch (AppSqlException ex) when (ex.IsForbidden)
        {
            return TypedResults.Problem(new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = ex.Message,
            });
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
