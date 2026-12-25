using Meshstead.Apps;
using Wolverine.Http;

namespace Meshstead.Web.Apps;

public static class GetAppLimitsEndpoint
{
    [WolverineGet("/api/apps/limits")]
    public static AppStorageLimitsView Get(AppStorageSettings settings) =>
        AppStorageLimitsView.Of(settings);
}
