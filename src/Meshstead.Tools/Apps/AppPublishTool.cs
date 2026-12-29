using System.Globalization;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools.Mcp;
using Meshstead.UiCards;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Apps;

/// <summary>
/// <c>app_publish</c>: publishes or updates a self-contained Meshstead App from inline HTML
/// or a multi-file workspace project exported and inlined through <see cref="ISandboxClient"/>.
/// </summary>
public sealed class AppPublishTool : ITool
{
    public const string Name = AppToolNames.Publish;
    public const int MaxSummaryLength = 200;

    private static string BuildToolDescription(AppStorageSettings limits)
    {
        var dbLimit = AppStorageSettings.FormatBytes(limits.MaxDatabaseBytes);
        var filesTotal = AppStorageSettings.FormatBytes(limits.MaxTotalFileBytesPerApp);
        var fileEach = AppStorageSettings.FormatBytes(limits.MaxFileBytes);
        return
            "Publish/update a Meshstead App (<= 5 MiB; path or html; path inlines relative css/js/img, <= 32 assets). "
            + "Offline iframe (connect-src 'none'; no CDNs/fetch). "
            + $"SDK: window.meshstead.db.query(sql,params?)->{{columns,rows,rowCount,truncated}}, db.exec(sql,params?)->{{rowsAffected,lastInsertRowId}} ({dbLimit} SQLite); "
            + $"files.{{list,upload,getDataUrl,delete}} ({filesTotal}/{limits.MaxFilesPerApp} files, <= {fileEach}/file, no SVG); "
            + "lists.{list,addItem,addItems}; storage.{get,set,delete,list} (200x64 KiB); toast(msg,kind); openChat(prompt); user; canWriteData; canManage; "
            + "onThemeChange(cb) + --color-background-primary, --color-text-primary, --color-background-inverse, --color-border-primary. "
            + "Init SQLite schema via app_sql_exec at publish (not CREATE TABLE on load; DDL is 403 for non-managers) and check window.meshstead.canWriteData/canManage for read-only viewers. "
            + "Tools: app_sql_query, app_sql_exec, app_write_state, app_get_bundle. "
            + "Not for CRMs, ERPs, public websites, or backend servers; use a standalone project.";
    }

    private const string Schema =
        """{"type":"object","required":["name","scope"],"properties":{"name":{"type":"string","maxLength":80,"description":"Display name for the app."},"slug":{"type":"string","maxLength":48,"description":"Optional lowercase slug (2–48 chars of a-z, 0-9, '-'). Derived from name if omitted; reused slug updates the existing app."},"description":{"type":"string","maxLength":300,"description":"Optional short description of what the app does."},"icon":{"type":"string","description":"Optional icon name (e.g. layout-grid, sprout, wallet, calendar, gauge, check-square, bar-chart, wrench, sparkles, home, book-open, heart)."},"scope":{"type":"string","enum":["personal","group","everyone"],"description":"Who can open and use the app: personal (owner only), group (selected org groups), or everyone (whole org)."},"groupIds":{"type":"array","items":{"type":"string"},"description":"Required when scope is 'group': org group GUIDs."},"viewersCanEditData":{"type":"boolean","description":"Optional for shared apps ('group' or 'everyone'): allow viewers to edit app state, files, and SQLite rows (defaults to false; schema changes stay manager-only)."},"summary":{"type":"string","maxLength":200,"description":"Optional version note describing what changed."},"path":{"type":"string","description":"Workspace file path containing the self-contained HTML bundle. Mutually exclusive with html."},"html":{"type":"string","description":"Inline self-contained HTML bundle string. Mutually exclusive with path."}}}""";

    private readonly TimeProvider _clock;

    public AppPublishTool(TimeProvider clock, AppStorageSettings? storageSettings = null)
    {
        _clock = clock;
        Definition = new(
            Name,
            BuildToolDescription(storageSettings ?? new AppStorageSettings()),
            Schema,
            ToolEffect.Write,
            ToolLimits.Ordinary,
            Group: ToolGroups.Apps);
    }

    public ToolDefinition Definition { get; }

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var defaultVis = AppToolHelpers.ResultVisibility(ctx);

        if (Initiators.IsUnattended(ctx.InitiatedBy))
        {
            return ToolResult.Fail(
                "Unattended runs (such as scheduled jobs) cannot publish or modify app code. Use app_write_state to update app data instead.",
                defaultVis);
        }

        if (!TryParseArguments(call.ArgumentsJson, out var args, out var parseError))
            return ToolResult.Fail(parseError!, defaultVis);

        var db = services.GetRequiredService<IDocumentStore>();
        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);

        List<Guid> resolvedGroupIds = [];
        await using (var query = db.QuerySession())
        {
            if (args.ScopeKind == AppScopeKind.Group)
            {
                if (args.RawGroupRefs.Count == 0)
                    return ToolResult.Fail("Parameter \"groupIds\" is required when scope is \"group\".", defaultVis);

                var (ids, resolveError) = await ResolveGroupRefsAsync(query, ctx.Org.Value, args.RawGroupRefs, ct);
                if (resolveError is not null)
                    return ToolResult.Fail(resolveError, defaultVis);
                resolvedGroupIds = ids;

                if (await AgentValidation.CheckGroupsAsync(query, ctx.Org.Value, resolvedGroupIds, ct) is { } groupError)
                    return ToolResult.Fail(groupError, defaultVis);
            }

            if (!AppAccess.CanSetScope(args.ScopeKind, resolvedGroupIds, ctx.Speaker, org))
            {
                return ToolResult.Fail(
                    args.ScopeKind == AppScopeKind.Group
                        ? "You are not authorized to share an app with one or more of the specified groups."
                        : "You are not authorized to publish an app with that scope.",
                    defaultVis);
            }

            var existingPrecheck = await new AppStore(query).GetBySlugAsync(ctx.Org.Value, args.Slug, ct);
            if (existingPrecheck is not null)
            {
                if (!AppAccess.UsableInTurn(existingPrecheck, ctx, org))
                {
                    return ToolResult.Fail(
                        $"An app with slug '{args.Slug}' already exists and cannot be updated from this conversation.",
                        defaultVis);
                }

                if (!AppAccess.CanManage(existingPrecheck, ctx.Speaker, org))
                {
                    return ToolResult.Fail(
                        $"You are not authorized to update app '{args.Slug}'.",
                        AppToolHelpers.AppVisibility(existingPrecheck, ctx));
                }
            }
        }

        string? rawHtml;
        var inlinedAssets = 0;
        if (args.WorkspacePath is not null)
        {
            var (exportedHtml, exportError) = await ExportHtmlFromWorkspaceAsync(args.WorkspacePath, ctx, services, ct);
            if (exportError is not null)
                return ToolResult.Fail(exportError, defaultVis);

            var inlined = await AppWorkspaceInliner.InlineAsync(
                exportedHtml!,
                args.WorkspacePath,
                (assetPath, token) => ExportAssetBytesAsync(assetPath, ctx, services, token),
                ct);
            if (!inlined.IsValid)
                return ToolResult.Fail(inlined.Error ?? "Could not inline workspace assets.", defaultVis);

            rawHtml = inlined.Html;
            inlinedAssets = inlined.InlinedAssetCount;
        }
        else
        {
            rawHtml = args.InlineHtml;
        }

        var validated = await AppHtmlValidator.ValidateAndScrubAsync(
            rawHtml,
            services.GetServices<IKnownSecrets>(),
            ct);
        if (!validated.IsValid)
            return ToolResult.Fail(validated.Error ?? "App HTML bundle is invalid.", defaultVis);

        var bundleBytes = validated.Bytes!;
        var files = services.GetRequiredService<IArtifactFileStore>();
        var logger = services.GetRequiredService<ILogger<AppPublishTool>>();

        Guid appId;
        await using (var lookupQuery = db.QuerySession())
        {
            var current = await new AppStore(lookupQuery).GetBySlugAsync(ctx.Org.Value, args.Slug, ct);
            if (current is not null && (!AppAccess.UsableInTurn(current, ctx, org) || !AppAccess.CanManage(current, ctx.Speaker, org)))
                return ToolResult.Fail($"You are not authorized to update app '{args.Slug}'.", defaultVis);
            appId = current?.Id ?? Guid.NewGuid();
        }

        var artifactId = ArtifactIds.New();
        StoredFile? stored;
        try
        {
            await using var ms = new MemoryStream(bundleBytes, writable: false);
            stored = await files.WriteAsync(appId, artifactId, ms, AppBundleLimits.MaxBundleBytes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not store app bundle for app {AppId}: {Error}", appId, ex.GetType().Name);
            return ToolResult.Fail("The app bundle could not be saved.", defaultVis);
        }

        if (stored is null)
            return ToolResult.Fail($"App HTML bundle exceeds the {AppBundleLimits.MaxBundleBytes / (1024 * 1024)} MiB limit.", defaultVis);

        var kept = false;
        List<string> prunedArtifacts = [];
        MeshsteadApp savedApp;
        try
        {
            await using var session = db.LightweightSession();
            var existing = await new AppStore(session).GetBySlugAsync(ctx.Org.Value, args.Slug, ct);
            if (existing is not null)
            {
                if (existing.Id != appId)
                {
                    return ToolResult.Fail(
                        $"An app with slug '{args.Slug}' was created concurrently. Please try again.",
                        defaultVis);
                }

                if (!AppAccess.UsableInTurn(existing, ctx, org))
                {
                    return ToolResult.Fail(
                        $"An app with slug '{args.Slug}' already exists and cannot be updated from this conversation.",
                        defaultVis);
                }

                if (!AppAccess.CanManage(existing, ctx.Speaker, org))
                {
                    return ToolResult.Fail(
                        $"You are not authorized to update app '{args.Slug}'.",
                        AppToolHelpers.AppVisibility(existing, ctx));
                }
            }

            var now = _clock.GetUtcNow();
            var isCreate = existing is null;
            var app = existing ?? new MeshsteadApp
            {
                Id = appId,
                OrgId = ctx.Org.Value,
                Slug = args.Slug,
                OwnerPersonId = ctx.Speaker.Value,
                CreatedAt = now,
                Versions = [],
                CurrentVersion = 0,
            };

            var nextVersion = (app.Versions.Count > 0 ? Math.Max(app.CurrentVersion, app.Versions.Max(v => v.Version)) : app.CurrentVersion) + 1;
            app.Name = args.Name;
            app.Description = args.Description ?? (isCreate ? "" : app.Description);
            if (args.Icon is not null)
                app.Icon = MeshsteadApp.NormalizeIcon(args.Icon);
            else if (isCreate)
                app.Icon = MeshsteadApp.DefaultIcon;

            var agentSlug = string.IsNullOrWhiteSpace(ctx.Agent.Value) ? null : ctx.Agent.Value;
            var scopeChanged = !isCreate && app.ScopeKind != args.ScopeKind;
            app.ScopeKind = args.ScopeKind;
            app.GroupIds = args.ScopeKind == AppScopeKind.Group ? [.. resolvedGroupIds] : [];
            app.ViewersCanEditData = app.ScopeKind == AppScopeKind.Personal
                ? false
                : isCreate
                    ? args.ViewersCanEditData == true
                    : args.ViewersCanEditData ?? (scopeChanged ? false : app.ViewersCanEditData);
            app.SourceRoomId = ctx.Room.Value;
            app.SourceAgentId = agentSlug;
            app.SourceWorkspacePath = args.WorkspacePath;
            app.CurrentVersion = nextVersion;
            app.CurrentArtifactId = artifactId;
            app.BundleBytes = stored.Size;
            app.BundleSha256 = stored.Sha256;
            app.UpdatedAt = now;

            app.Versions.Add(new AppVersionRecord
            {
                Version = nextVersion,
                ArtifactId = artifactId,
                BundleBytes = stored.Size,
                BundleSha256 = stored.Sha256,
                ChangeNote = args.Summary,
                PublishedByPersonId = ctx.Speaker.Value,
                PublishedByAgentId = agentSlug,
                PublishedAt = now,
            });

            var previousIds = app.Versions.Select(v => v.ArtifactId).Distinct(StringComparer.Ordinal).ToList();
            MeshsteadApp.TrimVersions(app.Versions);
            var retainedIds = app.Versions.Select(v => v.ArtifactId).ToHashSet(StringComparer.Ordinal);
            prunedArtifacts = [.. previousIds.Where(id => !retainedIds.Contains(id))];

            session.Store(app);
            await session.SaveChangesAsync(ct);
            kept = true;
            savedApp = app;
        }
        catch (Exception ex) when (StoreRaces.IsLostRace(ex))
        {
            return ToolResult.Fail(
                $"App '{args.Slug}' was modified concurrently. Please try again.",
                defaultVis);
        }
        finally
        {
            if (!kept)
                await AppToolHelpers.DeleteArtifactQuietlyAsync(files, appId, artifactId, logger);
        }

        foreach (var oldArtifactId in prunedArtifacts)
            await AppToolHelpers.DeleteArtifactQuietlyAsync(files, savedApp.Id, oldArtifactId, logger);

        var scopeLabel = AppToolHelpers.ScopeToString(savedApp.ScopeKind);
        var url = AppToolHelpers.AppUrl(savedApp.Id);
        var scrubNote = validated.SecretsScrubbed > 0
            ? string.Create(CultureInfo.InvariantCulture, $" ({validated.SecretsScrubbed} secret value(s) scrubbed)")
            : "";
        var assetNote = inlinedAssets > 0
            ? string.Create(CultureInfo.InvariantCulture, $" ({inlinedAssets} asset(s) inlined)")
            : "";
        var message = string.Create(
            CultureInfo.InvariantCulture,
            $"Published [{savedApp.Name}]({url}) (id: {savedApp.Id}, slug: {savedApp.Slug}, v{savedApp.CurrentVersion}, scope: {scopeLabel}){assetNote}{scrubNote}.");

        var sharingLabel = savedApp.ScopeKind switch
        {
            AppScopeKind.Personal => "Personal (only you)",
            AppScopeKind.Group => "Group",
            AppScopeKind.Org => "Everyone",
            _ => scopeLabel,
        };
        var bundleLabel = FormatBytes(savedApp.BundleBytes);
        var subtitle = string.IsNullOrWhiteSpace(savedApp.Description)
            ? null
            : savedApp.Description.Length <= UiCardPartData.MaxSubtitleChars
                ? savedApp.Description
                : savedApp.Description[..(UiCardPartData.MaxSubtitleChars - 1)] + "…";
        var launchCard = new UiCardPartData(
            Title: $"Published {savedApp.Name}",
            Subtitle: subtitle,
            Tone: "success",
            Badge: $"v{savedApp.CurrentVersion}",
            Blocks:
            [
                new UiCardKeyValueBlock(
                [
                    new UiCardKeyValueItem("Slug", savedApp.Slug, Mono: true),
                    new UiCardKeyValueItem("Sharing", sharingLabel),
                    new UiCardKeyValueItem("Bundle", bundleLabel, Mono: true),
                ]),
            ],
            Actions:
            [
                new UiCardOpenUrlAction("Open App", url, "primary"),
            ],
            Footer: null,
            Untrusted: false,
            CardKey: $"app-publish:{savedApp.Slug}");

        return new ToolResult(
            ToolOutcome.Succeeded,
            message,
            AppToolHelpers.AppVisibility(savedApp, ctx))
        {
            Outputs = [new UiCardOutput(launchCard.ToJson(), Untrusted: false)],
        };
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.0} MiB"),
        >= 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.0} KiB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
    };

    private static async Task<AppWorkspaceReadResult> ExportAssetBytesAsync(
        string workspacePath,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        var workspace = Workspaces.For(ctx);
        SandboxExport? export;
        try
        {
            export = await services.GetRequiredService<ISandboxClient>()
                .ExportAsync(workspace.Key, Workspaces.ResolvePath(ctx, workspacePath), AppBundleLimits.MaxBundleBytes, ct);
        }
        catch (SandboxUnavailableException ex) when (ex.Message.EndsWith(ExportProblems.TooLarge, StringComparison.Ordinal))
        {
            return AppWorkspaceReadResult.Fail($"Asset '{workspacePath}' exceeds the {AppBundleLimits.MaxBundleBytes / (1024 * 1024)} MiB limit.");
        }
        catch (SandboxUnavailableException ex)
        {
            return AppWorkspaceReadResult.Fail(ex.Message);
        }

        if (export is null)
            return AppWorkspaceReadResult.NotFound();

        await using (export)
        {
            if (export.Size > AppBundleLimits.MaxBundleBytes)
                return AppWorkspaceReadResult.Fail($"Asset '{workspacePath}' exceeds the {AppBundleLimits.MaxBundleBytes / (1024 * 1024)} MiB limit.");

            try
            {
                await using var exact = new ExactLengthStream(export.Content, export.Size);
                using var buffer = new MemoryStream(export.Size > 0 ? (int)Math.Min(export.Size, AppBundleLimits.MaxBundleBytes) : 0);
                var chunk = new byte[16 * 1024];
                long total = 0;
                int read;
                while ((read = await exact.ReadAsync(chunk, ct)) > 0)
                {
                    total += read;
                    if (total > AppBundleLimits.MaxBundleBytes)
                        return AppWorkspaceReadResult.Fail($"Asset '{workspacePath}' exceeds the {AppBundleLimits.MaxBundleBytes / (1024 * 1024)} MiB limit.");
                    buffer.Write(chunk, 0, read);
                }
                return AppWorkspaceReadResult.Found(buffer.ToArray());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return AppWorkspaceReadResult.Fail($"Could not read asset from '{workspacePath}'.");
            }
        }
    }

    private static async Task<(string? Html, string? Error)> ExportHtmlFromWorkspaceAsync(
        string workspacePath,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        var workspace = Workspaces.For(ctx);
        SandboxExport? export;
        try
        {
            export = await services.GetRequiredService<ISandboxClient>()
                .ExportAsync(workspace.Key, Workspaces.ResolvePath(ctx, workspacePath), AppBundleLimits.MaxBundleBytes, ct);
        }
        catch (SandboxUnavailableException ex) when (ex.Message.EndsWith(ExportProblems.TooLarge, StringComparison.Ordinal))
        {
            return (null, $"App HTML bundle exceeds the {AppBundleLimits.MaxBundleBytes / (1024 * 1024)} MiB limit.");
        }
        catch (SandboxUnavailableException ex)
        {
            return (null, ex.Message);
        }

        if (export is null)
            return (null, $"There is no file at {workspacePath}.");

        await using (export)
        {
            if (export.Size > AppBundleLimits.MaxBundleBytes)
                return (null, $"App HTML bundle exceeds the {AppBundleLimits.MaxBundleBytes / (1024 * 1024)} MiB limit.");

            byte[] rawBytes;
            try
            {
                await using var exact = new ExactLengthStream(export.Content, export.Size);
                using var buffer = new MemoryStream(export.Size > 0 ? (int)Math.Min(export.Size, AppBundleLimits.MaxBundleBytes) : 0);
                var chunk = new byte[16 * 1024];
                long total = 0;
                int read;
                while ((read = await exact.ReadAsync(chunk, ct)) > 0)
                {
                    total += read;
                    if (total > AppBundleLimits.MaxBundleBytes)
                        return (null, $"App HTML bundle exceeds the {AppBundleLimits.MaxBundleBytes / (1024 * 1024)} MiB limit.");
                    buffer.Write(chunk, 0, read);
                }
                rawBytes = buffer.ToArray();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return (null, $"Could not read app bundle from {workspacePath}.");
            }

            var byteCheck = AppHtmlValidator.Validate(rawBytes);
            return byteCheck.IsValid ? (byteCheck.Html, null) : (null, byteCheck.Error);
        }
    }

    private sealed record PublishArgs(
        string Name,
        string Slug,
        string? Description,
        string? Icon,
        AppScopeKind ScopeKind,
        List<string> RawGroupRefs,
        bool? ViewersCanEditData,
        string? Summary,
        string? WorkspacePath,
        string? InlineHtml);

    private static async Task<(List<Guid> GroupIds, string? Error)> ResolveGroupRefsAsync(
        IQuerySession query,
        Guid orgId,
        IReadOnlyList<string> rawRefs,
        CancellationToken ct)
    {
        var ids = new List<Guid>(rawRefs.Count);
        IReadOnlyList<OrgGroup>? orgGroups = null;

        foreach (var rawRef in rawRefs)
        {
            if (Guid.TryParse(rawRef, out var gid) && gid != Guid.Empty)
            {
                ids.Add(gid);
                continue;
            }

            orgGroups ??= await query.Query<OrgGroup>()
                .Where(g => g.OrgId == orgId)
                .ToListAsync(ct);

            var trimmed = rawRef.Trim();
            var matches = orgGroups
                .Where(g => string.Equals(g.Name, trimmed, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(g.Slug, trimmed, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matches.Count == 0)
                return ([], $"No group matching '{rawRef}' was found in this organization.");
            if (matches.Count > 1)
                return ([], $"Group reference '{rawRef}' is ambiguous; pass the group GUID instead.");

            ids.Add(matches[0].Id);
        }

        return ([.. ids.Distinct()], null);
    }

    private static bool TryParseArguments(string json, out PublishArgs args, out string? error)
    {
        args = null!;
        if (!McpManagementHelpers.TryParseObject(json, out var root, out error))
            return false;

        if (!McpManagementHelpers.TryGetOptionalString(root, "name", out var name, out error) || name is null)
        {
            error ??= "Parameter \"name\" is required.";
            return false;
        }
        if (name.Length > MeshsteadApp.MaxNameLength)
        {
            error = $"App name must be at most {MeshsteadApp.MaxNameLength} characters.";
            return false;
        }

        if (!McpManagementHelpers.TryGetOptionalString(root, "slug", out var rawSlug, out error))
            return false;
        var slug = MeshsteadApp.NormalizeSlug(rawSlug ?? name);
        if (!MeshsteadApp.IsValidSlug(slug))
        {
            error = $"App slug must be {MeshsteadApp.MinSlugLength}–{MeshsteadApp.MaxSlugLength} lowercase letters, digits, or dashes (starting with a letter or digit).";
            return false;
        }

        if (!McpManagementHelpers.TryGetOptionalString(root, "description", out var description, out error))
            return false;
        if (description is not null && description.Length > MeshsteadApp.MaxDescriptionLength)
        {
            error = $"App description must be at most {MeshsteadApp.MaxDescriptionLength} characters.";
            return false;
        }

        if (!McpManagementHelpers.TryGetOptionalString(root, "icon", out var icon, out error))
            return false;

        if (!McpManagementHelpers.TryGetOptionalString(root, "scope", out var rawScope, out error) || rawScope is null)
        {
            error ??= "Parameter \"scope\" is required (\"personal\", \"group\", or \"everyone\").";
            return false;
        }
        if (!AppToolHelpers.TryParseScope(rawScope, out var scopeKind))
        {
            error = "Parameter \"scope\" must be \"personal\", \"group\", or \"everyone\".";
            return false;
        }

        if (!McpManagementHelpers.TryGetOptionalStringList(root, "groupIds", out var rawGroupIds, out error))
            return false;
        var rawGroupRefs = rawGroupIds
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        bool? viewersCanEditData = null;
        if (root.TryGetProperty("viewersCanEditData", out var vcedEl) && vcedEl.ValueKind != JsonValueKind.Null)
        {
            if (vcedEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = "Parameter \"viewersCanEditData\" must be a boolean.";
                return false;
            }
            viewersCanEditData = vcedEl.GetBoolean();
        }

        if (!McpManagementHelpers.TryGetOptionalString(root, "summary", out var summary, out error))
            return false;
        if (summary is not null && summary.Length > MaxSummaryLength)
        {
            error = $"Parameter \"summary\" must be at most {MaxSummaryLength} characters.";
            return false;
        }

        if (!McpManagementHelpers.TryGetOptionalString(root, "path", out var rawPath, out error))
            return false;

        string? inlineHtml = null;
        var hasHtml = false;
        if (root.TryGetProperty("html", out var htmlEl) && htmlEl.ValueKind != JsonValueKind.Null)
        {
            if (htmlEl.ValueKind != JsonValueKind.String)
            {
                error = "Parameter \"html\" must be a string.";
                return false;
            }
            inlineHtml = htmlEl.GetString();
            hasHtml = !string.IsNullOrEmpty(inlineHtml);
        }

        var hasPath = rawPath is not null;
        if (hasPath == hasHtml)
        {
            error = "Provide either \"path\" (workspace file) or \"html\" (inline HTML), not both or neither.";
            return false;
        }

        string? normalizedPath = null;
        if (hasPath)
        {
            if (!SandboxPath.TryNormalize(rawPath, out var file, out var pathError) || file == ".")
            {
                error = pathError.Length > 0 ? pathError : "Give the path of the HTML file in \"path\".";
                return false;
            }
            normalizedPath = file;
        }

        args = new PublishArgs(name, slug, description, icon, scopeKind, rawGroupRefs, viewersCanEditData, summary, normalizedPath, inlineHtml);
        return true;
    }

    /// <summary>
    /// Holds the sandbox export stream to the exact byte length reported by the sandbox:
    /// reading more bytes or hitting EOF early raises <see cref="IOException"/>.
    /// </summary>
    private sealed class ExactLengthStream(Stream inner, long expected) : Stream
    {
        private long _read;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = await inner.ReadAsync(buffer, cancellationToken);
            _read += n;
            if (_read > expected) throw new IOException("The file was longer than the sandbox said it was.");
            if (n == 0 && buffer.Length > 0 && _read < expected) throw new IOException("The file ended before the size the sandbox said it was.");
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
