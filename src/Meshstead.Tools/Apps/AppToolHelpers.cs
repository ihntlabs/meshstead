using System.Text.Json;
using System.Text.Json.Serialization;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Secrets;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Apps;

/// <summary>Shared tool names, visibility, scope formatting, and lookup helpers for Meshstead App tools.</summary>
public static class AppToolNames
{
    public const string Publish = "app_publish";
    public const string List = "app_list";
    public const string ReadState = "app_read_state";
    public const string WriteState = "app_write_state";
    public const string SqlQuery = "app_sql_query";
    public const string SqlExec = "app_sql_exec";
    public const string GetBundle = "app_get_bundle";
}

internal enum SecretCheckStatus
{
    Clean,
    ContainsSecret,
    Unavailable,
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

    public static async Task<SecretCheckStatus> CheckForKnownSecretsAsync(
        IServiceProvider services,
        IEnumerable<string> values,
        CancellationToken ct)
    {
        HeldSecrets held;
        try
        {
            var listed = new List<string>();
            foreach (var source in services.GetServices<IKnownSecrets>())
            {
                var items = await source.ListAsync(ct);
                listed.AddRange(source.ForContent(items));
            }
            held = HeldSecrets.Of(listed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return SecretCheckStatus.Unavailable;
        }

        foreach (var value in values)
        {
            if (string.IsNullOrEmpty(value)) continue;
            SecretForms.ScrubContent(value, held, out var hits);
            if (hits > 0)
                return SecretCheckStatus.ContainsSecret;
        }

        return SecretCheckStatus.Clean;
    }

    public static bool TryReadSqlArguments(
        string json,
        out string appRef,
        out string sql,
        out List<JsonElement>? parameters,
        out string? paramsRawJson,
        out string? error)
    {
        appRef = null!;
        sql = null!;
        parameters = null;
        paramsRawJson = null;

        if (!McpManagementHelpers.TryParseObject(json, out var root, out error))
            return false;

        if (!McpManagementHelpers.TryGetOptionalString(root, "app", out var parsedApp, out error) || parsedApp is null)
        {
            error ??= "Parameter \"app\" is required.";
            return false;
        }

        if (!root.TryGetProperty("sql", out var sqlEl) || sqlEl.ValueKind != JsonValueKind.String)
        {
            error = "Parameter \"sql\" is required and must be a string.";
            return false;
        }

        var parsedSql = sqlEl.GetString();
        if (string.IsNullOrWhiteSpace(parsedSql))
        {
            error = "Parameter \"sql\" must not be empty.";
            return false;
        }

        if (parsedSql.Length > AppSqliteService.MaxSqlLength)
        {
            error = $"SQL statement exceeds the {AppSqliteService.MaxSqlLength:N0} character limit.";
            return false;
        }

        if (root.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind != JsonValueKind.Null)
        {
            if (paramsEl.ValueKind != JsonValueKind.Array)
            {
                error = "Parameter \"params\" must be an array.";
                return false;
            }

            if (paramsEl.GetArrayLength() > AppSqliteService.MaxParams)
            {
                error = $"SQL statement accepts at most {AppSqliteService.MaxParams} parameters.";
                return false;
            }

            paramsRawJson = paramsEl.GetRawText();
            var list = new List<JsonElement>(paramsEl.GetArrayLength());
            foreach (var item in paramsEl.EnumerateArray())
                list.Add(item.Clone());
            parameters = list;
        }

        appRef = parsedApp;
        sql = parsedSql;
        return true;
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
