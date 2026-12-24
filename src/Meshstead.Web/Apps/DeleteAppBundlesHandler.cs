using Meshstead.Artifacts;
using Meshstead.Messages.Apps;

namespace Meshstead.Web.Apps;

public static class DeleteAppBundlesHandler
{
    public static Task HandleAsync(DeleteAppBundles message, IArtifactFileStore files) =>
        files.DeleteThreadAsync(message.AppId);
}
