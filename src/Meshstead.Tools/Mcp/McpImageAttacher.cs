using Meshstead.Artifacts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Mcp;

/// <summary>
/// Persists returned MCP <see cref="McpImageContent"/> blocks to <see cref="IArtifactFileStore"/> and emits
/// <see cref="FileOutput"/> parts so screenshots and images render inline in chat automatically.
/// </summary>
internal static class McpImageAttacher
{
    public static async Task<ToolResult> ToToolResultAsync(
        McpCallResult result,
        string remoteToolName,
        TurnContext ctx,
        IServiceProvider services,
        Visibility visibility,
        CancellationToken ct)
    {
        if (result.IsError)
            return ToolResult.Fail(result.Content, visibility);

        if (result.Images is not { Count: > 0 })
            return ToolResult.Ok(result.Content, visibility);

        var files = services.GetService<IArtifactFileStore>();
        if (files is null)
            return ToolResult.Ok(result.Content, visibility);

        var settings = services.GetService<ArtifactSettings>() ?? new ArtifactSettings();
        var chatArtifacts = services.GetService<ChatArtifactStore>();
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Meshstead.Tools.Mcp.ImageAttacher");
        var (sharedThisTurn, used) = chatArtifacts is not null
            ? await chatArtifacts.UsageAsync(ctx.Thread.Value, ctx.Turn.Value, ct)
            : (0, 0L);

        var remainingFiles = Math.Max(0, settings.MaxFilesPerTurn - sharedThisTurn);
        var remainingBytes = Math.Max(0, settings.MaxThreadBytes - used);

        var outputs = new List<ToolOutput>();
        for (var i = 0; i < result.Images.Count && remainingFiles > 0 && remainingBytes > 0; i++)
        {
            var img = result.Images[i];
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(img.Base64Data);
            }
            catch (FormatException)
            {
                continue;
            }

            var maxAllowed = Math.Min(settings.MaxFileBytes, remainingBytes);
            if (bytes.Length == 0 || bytes.Length > maxAllowed)
                continue;

            var ext = ExtensionForMime(img.MimeType);
            var id = ArtifactIds.New();
            try
            {
                await using var ms = new MemoryStream(bytes, writable: false);
                var stored = await files.WriteAsync(ctx.Thread.Value, id, ms, maxAllowed, ct);
                if (stored is null) continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning("Could not persist MCP image output for thread {ThreadId}: {Error}", ctx.Thread.Value, ex.GetType().Name);
                continue;
            }

            var baseName = remoteToolName.Contains("screenshot", StringComparison.OrdinalIgnoreCase)
                ? "screenshot"
                : remoteToolName;
            var title = ArtifactTitles.Clean(null, i == 0 ? $"{baseName}{ext}" : $"{baseName}-{i + 1}{ext}");
            outputs.Add(new FileOutput(id, title, ext));
            remainingFiles--;
            remainingBytes -= bytes.Length;
        }

        if (outputs.Count == 0)
            return ToolResult.Ok(result.Content, visibility);

        var content = $"{result.Content}\n[Attached {outputs.Count} image(s) in chat — they render automatically; do not link them.]";
        return ToolResult.Ok(content, visibility) with { Outputs = outputs };
    }

    private static string ExtensionForMime(string mime) =>
        mime.Split(';', 2)[0].Trim().ToLowerInvariant() switch
        {
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            _ => ".png",
        };
}
