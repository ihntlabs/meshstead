using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Messages.Apps;

namespace Meshstead.Web.Apps;

public static class DeleteAppBundlesHandler
{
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
