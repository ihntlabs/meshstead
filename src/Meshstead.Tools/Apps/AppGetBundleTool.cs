using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Apps;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools.Apps;

/// <summary>
/// <c>app_get_bundle</c>: reads the published HTML bundle of a visible Meshstead App from
/// <see cref="IArtifactFileStore"/> so another agent (or a new room after the original agent is deleted)
/// can inspect, edit, and republish the app.
/// </summary>
public sealed class AppGetBundleTool : ITool
{
    public const string Name = AppToolNames.GetBundle;
    public const int DefaultMaxChars = 100_000;
    public const int MaxAllowedChars = 200_000;

    private const string Schema =
        """{"type":"object","required":["app"],"properties":{"app":{"type":"string","description":"App ID (GUID) or slug."},"version":{"type":"integer","minimum":1,"description":"Optional retained version number (defaults to current version)."},"offset":{"type":"integer","minimum":0,"description":"Optional character offset into the HTML bundle (default 0)."},"maxChars":{"type":"integer","minimum":1,"maximum":200000,"description":"Optional maximum characters to return (default 100000, max 200000)."}}}""";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Read the published HTML bundle of a visible Meshstead App (supports optional version, offset, and maxChars) so any agent can inspect or update an app even if its original workspace/agent is gone.",
        Schema,
        ToolEffect.Read,
        AppToolHelpers.StateTimeout,
        Group: ToolGroups.Apps);

    public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
        Task.FromResult<ApprovalNeed?>(null);

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var defaultVis = AppToolHelpers.ResultVisibility(ctx);
        if (!McpManagementHelpers.TryParseObject(call.ArgumentsJson, out var root, out var parseError))
            return ToolResult.Fail(parseError!, defaultVis);

        if (!McpManagementHelpers.TryGetOptionalString(root, "app", out var appRef, out var appErr) || appRef is null)
            return ToolResult.Fail(appErr ?? "Parameter \"app\" is required.", defaultVis);

        int? requestedVersion = null;
        if (root.TryGetProperty("version", out var versionEl) && versionEl.ValueKind != JsonValueKind.Null)
        {
            if (versionEl.ValueKind != JsonValueKind.Number || !versionEl.TryGetInt32(out var v) || v < 1)
                return ToolResult.Fail("Parameter \"version\" must be a positive integer.", defaultVis);
            requestedVersion = v;
        }

        var offset = 0;
        if (root.TryGetProperty("offset", out var offsetEl) && offsetEl.ValueKind != JsonValueKind.Null)
        {
            if (offsetEl.ValueKind != JsonValueKind.Number || !offsetEl.TryGetInt32(out var o) || o < 0)
                return ToolResult.Fail("Parameter \"offset\" must be a non-negative integer.", defaultVis);
            offset = o;
        }

        var maxChars = DefaultMaxChars;
        if (root.TryGetProperty("maxChars", out var maxCharsEl) && maxCharsEl.ValueKind != JsonValueKind.Null)
        {
            if (maxCharsEl.ValueKind != JsonValueKind.Number || !maxCharsEl.TryGetInt32(out var mc) || mc < 1 || mc > MaxAllowedChars)
                return ToolResult.Fail($"Parameter \"maxChars\" must be an integer between 1 and {MaxAllowedChars}.", defaultVis);
            maxChars = mc;
        }

        var org = await services.GetRequiredService<IOrgSnapshotSource>().GetAsync(ctx.Org, ct);
        var db = services.GetRequiredService<IDocumentStore>();

        MeshsteadApp? app;
        await using (var query = db.QuerySession())
        {
            app = await AppToolHelpers.ResolveVisibleAppAsync(new AppStore(query), ctx, org, appRef, ct);
        }

        if (app is null)
            return ToolResult.Fail($"App '{appRef}' was not found or is not accessible in this conversation.", defaultVis);

        var vis = AppToolHelpers.AppVisibility(app, ctx);

        int targetVersion;
        string? artifactId;
        if (requestedVersion is null || requestedVersion.Value == app.CurrentVersion)
        {
            targetVersion = app.CurrentVersion;
            artifactId = app.CurrentArtifactId;
        }
        else
        {
            var record = app.Versions.FirstOrDefault(v => v.Version == requestedVersion.Value);
            if (record is null)
            {
                var retained = app.Versions.Count > 0
                    ? $"Retained versions: {string.Join(", ", app.Versions.OrderBy(v => v.Version).Select(v => $"v{v.Version}"))}"
                    : $"Current version: v{app.CurrentVersion}";
                return ToolResult.Fail($"Version v{requestedVersion.Value} of app '{app.Slug}' is not available. {retained}.", vis);
            }
            targetVersion = record.Version;
            artifactId = record.ArtifactId;
        }

        if (string.IsNullOrWhiteSpace(artifactId))
            return ToolResult.Fail($"App '{app.Slug}' does not have a stored HTML bundle.", vis);

        var files = services.GetRequiredService<IArtifactFileStore>();
        await using var stream = await files.OpenReadAsync(app.Id, artifactId, ct);
        if (stream is null)
            return ToolResult.Fail($"The stored bundle for '{app.Slug}' v{targetVersion} could not be found.", vis);

        byte[] rawBytes;
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            long totalRead = 0;
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                totalRead += read;
                if (totalRead > AppBundleLimits.MaxBundleBytes)
                    return ToolResult.Fail($"Stored bundle for '{app.Slug}' exceeds the {AppBundleLimits.MaxBundleBytes / (1024 * 1024)} MiB limit.", vis);
                buffer.Write(chunk, 0, read);
            }
            rawBytes = buffer.ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolResult.Fail($"Could not read stored bundle for '{app.Slug}' v{targetVersion}.", vis);
        }

        var fullHtml = Encoding.UTF8.GetString(rawBytes);
        var totalChars = fullHtml.Length;

        string slice;
        bool truncated;
        int? nextOffset;
        if (offset >= totalChars)
        {
            slice = "";
            truncated = false;
            nextOffset = null;
        }
        else
        {
            if (offset > 0 && char.IsLowSurrogate(fullHtml[offset]))
                offset++;

            if (offset >= totalChars)
            {
                slice = "";
                truncated = false;
                nextOffset = null;
            }
            else
            {
                var take = Math.Min(maxChars, totalChars - offset);
                if (take > 1 && offset + take < totalChars && char.IsHighSurrogate(fullHtml[offset + take - 1]))
                    take--;

                slice = fullHtml.Substring(offset, take);
                truncated = offset + take < totalChars;
                nextOffset = truncated ? offset + take : null;
            }
        }

        return ToolResult.Ok(JsonSerializer.Serialize(new
        {
            app_id = app.Id,
            slug = app.Slug,
            name = app.Name,
            version = targetVersion,
            total_chars = totalChars,
            offset,
            truncated,
            next_offset = nextOffset,
            html = slice,
        }, AppToolHelpers.JsonOptions), vis);
    }
}
