using System.Globalization;
using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.Devices;
using Meshstead.Rooms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshstead.Tools.Devices;

/// <summary>
/// Runtime <see cref="ITool"/> adapter for a local application MCP tool exposed by a paired
/// personal <c>meshstead-node</c> (<c>device_mcp_&lt;serverSlug&gt;_&lt;normalizedTool&gt;</c>).
/// Enforces Wall-1 private-only eligibility, role-split approval UX, and multimodal
/// <see cref="FileOutput"/> → <see cref="PromptImageOutput"/> fallback.
/// </summary>
public sealed class DeviceMcpDynamicTool(
    NodeBridgeDevice device,
    NodeBridgeMcpServerInfo server,
    NodeBridgeMcpToolInfo spec,
    bool includeDeviceSelector = false) : ITool
{
    public ToolDefinition Definition { get; } = DeviceMcpNaming.BuildToolDefinition(server, spec, includeDeviceSelector);

    /// <summary>
    /// Resolves a <c>device_mcp_*</c> call against Wall-1 eligibility and live personal devices.
    /// </summary>
    public static async Task<(DeviceMcpDynamicTool? Tool, string? Error)> ResolveForTurnAsync(
        ToolCall call,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        var (devices, eligibilityError) = await DeviceToolRunner.CheckWall1EligibilityAsync(ctx, services, ct).ConfigureAwait(false);
        if (eligibilityError is not null || devices is null)
            return (null, eligibilityError ?? NodeAccess.PrivateRoomOnlyRefusal);

        string? requestedDevice = null;
        if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return (null, "The arguments must be a JSON object.");
                if (doc.RootElement.TryGetProperty("device", out var devEl) && devEl.ValueKind == JsonValueKind.String)
                {
                    var s = devEl.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s))
                        requestedDevice = s;
                }
            }
            catch (JsonException)
            {
                return (null, "The arguments were not valid JSON.");
            }
        }

        var matches = new List<(NodeBridgeDevice Device, NodeBridgeMcpServerInfo Server, NodeBridgeMcpToolInfo Spec)>();
        NodeBridgeDevice? matchedButPaused = null;
        NodeBridgeDevice? matchedButOff = null;

        foreach (var d in devices)
        {
            if (d.McpServers is not { Count: > 0 })
                continue;

            foreach (var srv in d.McpServers)
            {
                if (srv.Tools is not { Count: > 0 })
                    continue;

                foreach (var t in srv.Tools)
                {
                    if (!string.Equals(DeviceMcpNaming.BuildToolName(srv.Slug, t.RemoteName), call.Tool, StringComparison.Ordinal))
                        continue;

                    if (requestedDevice is not null && !MatchesDevice(d, requestedDevice))
                        continue;

                    if (d.Paused)
                    {
                        matchedButPaused ??= d;
                        continue;
                    }

                    if (string.Equals(srv.Posture, "Off", StringComparison.OrdinalIgnoreCase))
                    {
                        matchedButOff ??= d;
                        continue;
                    }

                    matches.Add((d, srv, t));
                }
            }
        }

        if (matches.Count == 0)
        {
            if (matchedButPaused is not null)
                return (null, $"Device '{matchedButPaused.Name}' is currently paused. Resume it in the chat header or Settings → Devices to use local app tools.");
            if (matchedButOff is not null)
                return (null, $"This local app MCP server is currently Off on '{matchedButOff.Name}'.");
            if (requestedDevice is not null)
                return (null, $"No online paired device matched \"{requestedDevice}\" with tool '{call.Tool}'.");
            return (null, $"Local app MCP tool '{call.Tool}' is not available on any online paired device.");
        }

        if (matches.Count > 1)
        {
            var names = string.Join(", ", matches.Select(m => $"{m.Device.Name} ({m.Device.Slug})").Distinct(StringComparer.Ordinal));
            return (null, $"Multiple paired devices expose '{call.Tool}' ({names}). Specify \"device\" with the device slug or ID.");
        }

        var chosen = matches[0];
        var multiSlugCount = devices.Count(d =>
            !d.Paused
            && d.McpServers?.Any(s =>
                string.Equals(s.Slug, chosen.Server.Slug, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(s.Posture, "Off", StringComparison.OrdinalIgnoreCase)) == true);

        return (new DeviceMcpDynamicTool(chosen.Device, chosen.Server, chosen.Spec, multiSlugCount > 1), null);
    }

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var (_, error) = await ResolveForTurnAsync(call, ctx, services, ct).ConfigureAwait(false);
        if (error is not null)
            return ApprovalNeed.Fails(error);

        // Role-split single-prompt UX:
        // - Ask/Lease: local meshstead-node owns the approval/lease dialog, so skip the server approval card.
        // - Allow + DestructiveHint: still require a server-side destructive approval card.
        if (string.Equals(server.Posture, "Allow", StringComparison.OrdinalIgnoreCase)
            && spec.DestructiveHint == true)
        {
            return new ApprovalNeed(
                $"Local app {server.Name} — {spec.RemoteName} can't be undone.",
                Scope.Person(ctx.Speaker));
        }

        return null;
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        var visibility = Visibility.Of(Scope.Person(ctx.Speaker));
        var (resolvedTool, error) = await ResolveForTurnAsync(call, ctx, services, ct).ConfigureAwait(false);
        if (error is not null || resolvedTool is null)
            return ToolResult.Fail(error ?? NodeAccess.PrivateRoomOnlyRefusal, visibility);

        var resolvedCall = new DeviceToolRunner.ResolvedDeviceCall(device, call.ArgumentsJson ?? "{}");
        var (result, invokeError, resolvedDevice) = await DeviceToolRunner.InvokeDeviceAsync(
            resolvedCall,
            call,
            ctx,
            services,
            ct).ConfigureAwait(false);

        if (invokeError is not null || result is null)
            return ToolResult.Fail(invokeError ?? NodeAccess.PrivateRoomOnlyRefusal, visibility);
        if (!result.Ok)
            return ToolResult.Fail(result.ErrorMessage ?? $"Local app tool '{call.Tool}' failed ({result.ErrorCode ?? "unknown"}).", visibility);

        var imageBytes = result.BinaryData;
        if (imageBytes is not { Length: > 0 })
            return ToolResult.Ok(result.Content, visibility);

        var artifactSettings = services.GetService<ArtifactSettings>() ?? new ArtifactSettings();
        var chatArtifacts = services.GetService<ChatArtifactStore>();
        var files = services.GetService<IArtifactFileStore>();
        if (files is null)
            return ToolResult.Fail("Artifact storage is not configured on this server.", visibility);

        var (sharedThisTurn, used) = chatArtifacts is not null
            ? await chatArtifacts.UsageAsync(ctx.Thread.Value, ctx.Turn.Value, ct).ConfigureAwait(false)
            : (0, 0L);

        var remainingBytes = artifactSettings.MaxThreadBytes - used;
        if (remainingBytes <= 0)
            return ToolResult.Fail($"This conversation has reached its {FileSizes.Text(artifactSettings.MaxThreadBytes)} shared-file limit.", visibility);

        // Multimodal image handling (Locked):
        // Emit FileOutput (inline in chat + model vision) while !server.VisionOnly && sharedThisTurn < MaxFilesPerTurn;
        // automatically fall back to PromptImageOutput (model-only vision) when MaxFilesPerTurn is reached or VisionOnly is true.
        var attachAsFile = !server.VisionOnly && sharedThisTurn < artifactSettings.MaxFilesPerTurn;
        var maxAllowed = attachAsFile
            ? Math.Min(DeviceToolRunner.MaxScreenshotBytes, Math.Min(artifactSettings.MaxFileBytes, remainingBytes))
            : Math.Min(
                DeviceToolRunner.MaxScreenshotBytes,
                Math.Min(Math.Min(artifactSettings.MaxPromptAttachmentBytes, ToolOutputChecks.MaxPromptImageBytes), remainingBytes));

        if (imageBytes.Length > maxAllowed)
        {
            return ToolResult.Fail(
                $"The image returned by {server.Name} ({FileSizes.Text(imageBytes.Length)}) exceeds the {FileSizes.Text(maxAllowed)} limit.",
                visibility);
        }

        string validatedMediaType;
        await using (var verifyStream = new MemoryStream(imageBytes, writable: false))
        {
            var (validated, validationError) = await ChatAttachmentPolicy.ValidateAsync(
                verifyStream,
                result.BinaryMediaType,
                "mcp-image",
                imageBytes.Length,
                ct).ConfigureAwait(false);
            if (validationError is not null || validated is null || !ChatAttachmentPolicy.IsImage(validated.MediaType))
            {
                return ToolResult.Fail(
                    validationError ?? $"The image returned by {server.Name} failed strict image signature validation.",
                    visibility);
            }
            validatedMediaType = validated.MediaType;
        }

        var ext = MediaTypeToExtension(validatedMediaType);
        var id = ArtifactIds.New();
        try
        {
            await using var writeStream = new MemoryStream(imageBytes, writable: false);
            var stored = await files.WriteAsync(ctx.Thread.Value, id, writeStream, maxAllowed, ct).ConfigureAwait(false);
            if (stored is null)
                return ToolResult.Fail($"The image returned by {server.Name} could not be stored within the file size limit.", visibility);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var logger = services.GetService<ILogger<DeviceMcpDynamicTool>>();
            logger?.LogWarning("device_mcp call {CallId} could not persist image for thread {ThreadId}: {Error}",
                call.CallId, ctx.Thread.Value, ex.GetType().Name);
            return ToolResult.Fail($"The image returned by {server.Name} could not be saved.", visibility);
        }

        var stem = DeviceMcpNaming.NormalizeSegment(spec.RemoteName, "output");
        var title = ArtifactTitles.Clean($"{server.Slug}-{stem}.{ext}", $"mcp-output.{ext}");
        ToolOutput output = attachAsFile
            ? new FileOutput(id, title, ext)
            : new PromptImageOutput(id, title, validatedMediaType);

        var content = string.IsNullOrWhiteSpace(result.Content)
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"Returned image '{title}' ({FileSizes.Text(imageBytes.Length)}, {validatedMediaType}) from {server.Name} on {resolvedDevice?.Name ?? device.Name}.")
            : result.Content;

        return ToolResult.Ok(content, visibility) with
        {
            Outputs = [output],
        };
    }

    private static bool MatchesDevice(NodeBridgeDevice d, string requested) =>
        (Guid.TryParse(requested, out var id) && d.DeviceId == id)
        || string.Equals(d.Slug, requested, StringComparison.OrdinalIgnoreCase)
        || string.Equals(d.Name, requested, StringComparison.OrdinalIgnoreCase);

    private static string MediaTypeToExtension(string mediaType) => mediaType switch
    {
        "image/jpeg" => "jpg",
        "image/webp" => "webp",
        "image/gif" => "gif",
        _ => "png",
    };
}
