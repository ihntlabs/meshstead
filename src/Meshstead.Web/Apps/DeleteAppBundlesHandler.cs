using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Messages.Apps;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace Meshstead.Web.Apps;

public static class AppFileCleanupRetries
{
    public static readonly TimeSpan[] Delays =
        [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    public static void Configure(HandlerChain chain) =>
        chain.OnException<IOException>().Or<UnauthorizedAccessException>().ScheduleRetry(Delays);
}

public static class DeleteAppBundlesHandler
{
    public static void Configure(HandlerChain chain) => AppFileCleanupRetries.Configure(chain);

    public static async Task HandleAsync(
        DeleteAppBundles message,
        IArtifactFileStore files,
        AppSqliteService sqlite,
        CancellationToken ct)
    {
        await files.DeleteThreadAsync(message.AppId);
        await sqlite.DeleteDatabaseAsync(message.AppId, ct);
    }
}

public static class DeleteAppFileBlobHandler
{
    public static void Configure(HandlerChain chain) => AppFileCleanupRetries.Configure(chain);

    public static Task HandleAsync(DeleteAppFileBlob message, IArtifactFileStore files) =>
        files.DeleteAsync(message.AppId, message.ArtifactId);
}
