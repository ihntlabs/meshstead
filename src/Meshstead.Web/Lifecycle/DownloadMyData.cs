using System.Globalization;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Devices;
using Meshstead.MailCalendar;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Web.Auth;
using Meshstead.WorkspaceBindings;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Wolverine.Attributes;
using Wolverine.Http;

namespace Meshstead.Web.Lifecycle;

public static class DownloadMyDataEndpoint
{
    /// <summary>Defense-in-depth gate rejecting disabled or erased accounts before planning or streaming an export.</summary>
    public static ProblemDetails Validate([NotBody] Person caller) =>
        caller.DisabledAt is not null || caller.ErasedAt is not null
            ? Refusals.Forbidden()
            : WolverineContinue.NoProblems;

    /// <summary>
    /// Streams a self-service personal data export archive (<c>meshstead-my-data-YYYY-MM-DD.zip</c>) directly to the HTTP
    /// response without persisting it on disk. Covers every <see cref="PersonDataEntry.IncludeInPersonalExport"/> document
    /// family in <see cref="PersonDataCatalog"/> while excluding credentials, secrets, off-the-record messages and artifacts,
    /// and other users' data. Enforces at most 1 concurrent export and 5 exports per minute per person.
    /// </summary>
    // Idiom deviation: the answer is a zip streamed straight to the response (PersonalDataExport.Result writes it, never
    // stored), not a resource Wolverine can serialize, so this stays IResult (matching DownloadRoomEndpoint).
    [NonTransactional]
    [EnableRateLimiting(PasswordRateLimit.DataExportPolicy)]
    [WolverineGet("/api/me/data-export")]
    public static async Task<IResult> Get(
        [NotBody] Person caller,
        IQuerySession session,
        IDocumentStore store,
        IOrgSnapshotSource snapshots,
        MailCalAccountStore mailCalAccounts,
        UserDeviceStore deviceStore,
        LearnedStore learnedStore,
        SshWorkspaceTargetStore sshTargets,
        WorkspaceBindingStore workspaceBindingStore,
        IArtifactFileStore files,
        TimeProvider clock,
        ILogger logger,
        CancellationToken ct)
    {
        if (!PersonalDataExport.TryBeginExport(caller.Id))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status429TooManyRequests,
                title: PersonalDataExport.ExportInProgressTitle);
        }

        try
        {
            var plan = await PersonalDataExport.PlanAsync(
                caller,
                session,
                snapshots,
                mailCalAccounts,
                deviceStore,
                learnedStore,
                sshTargets,
                workspaceBindingStore,
                clock,
                ct);

            var fileName = $"meshstead-my-data-{plan.ExportedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.zip";
            return new PersonalDataExport.Result(plan, fileName, store, files, logger);
        }
        catch
        {
            PersonalDataExport.EndExport(caller.Id);
            throw;
        }
    }
}
