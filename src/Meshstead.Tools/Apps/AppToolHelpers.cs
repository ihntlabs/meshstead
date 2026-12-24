using System.Text.Json;
using System.Text.Json.Serialization;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Memories;
using Meshstead.Orgs;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Apps;

/// <summary>Shared tool names, visibility, scope formatting, and lookup helpers for Meshstead App tools.</summary>
public static class AppToolNames
{
    public const string Publish = "app_publish";
    public const string List = "app_list";
    public const string ReadState = "app_read_state";
    public const string WriteState = "app_write_state";
}

internal static class AppToolHelpers
{
    public static readonly TimeSpan StateTimeout = TimeSpan.FromSeconds(15);

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static Visibility ResultVisibility(TurnContext ctx) =>
        Visibility.Of(MemoryStore.ScopeOf(ctx));

    public static Visibility AppVisibility(MeshsteadApp app, TurnContext ctx) =>
        app.ScopeKind == AppScopeKind.Personal
            ? Visibility.Of(Scope.Person(new PersonId(app.OwnerPersonId)))
            : ResultVisibility(ctx);

    public static string ScopeToString(AppScopeKind scope) => scope switch
    {
        AppScopeKind.Personal => "personal",
        AppScopeKind.Group => "group",
        AppScopeKind.Org => "everyone",
        _ => "personal",
    };

    public static bool TryParseScope(string? raw, out AppScopeKind scope)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "personal":
                scope = AppScopeKind.Personal;
                return true;
            case "group":
                scope = AppScopeKind.Group;
                return true;
            case "everyone":
                scope = AppScopeKind.Org;
                return true;
            default:
                scope = default;
                return false;
        }
    }

    public static string AppUrl(Guid appId) => $"/apps/{appId}";

    public static async Task<MeshsteadApp?> ResolveVisibleAppAsync(
        AppStore store,
        TurnContext ctx,
        OrgSnapshot org,
        string idOrSlug,
        CancellationToken ct)
    {
        MeshsteadApp? app;
        if (Guid.TryParse(idOrSlug, out var appId))
        {
            app = await store.GetByIdAsync(ctx.Org.Value, appId, ct);
        }
        else
        {
            var normalized = idOrSlug.Trim().ToLowerInvariant();
            app = await store.GetBySlugAsync(ctx.Org.Value, normalized, ct);
        }

        return app is not null && AppAccess.UsableInTurn(app, ctx, org) ? app : null;
    }

    public static async Task DeleteArtifactQuietlyAsync(
        IArtifactFileStore files,
        Guid appId,
        string artifactId,
        ILogger logger)
    {
        try
        {
            await files.DeleteAsync(appId, artifactId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Could not delete app bundle artifact {ArtifactId} for app {AppId}: {Error}",
                artifactId,
                appId,
                ex.GetType().Name);
        }
    }
}
