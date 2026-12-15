using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Executes <c>device_mcp_*</c> tool calls locally under per-server
/// <see cref="NodeLocalMcpPosture"/> (<c>Off</c>/<c>Ask</c>/<c>Lease</c>/<c>Allow</c>),
/// <see cref="NodeMcpLeaseManager"/>, <see cref="ILocalApprovalBroker"/>,
/// <see cref="NodeMcpManager"/>, and <see cref="NodeSecretScrubber"/>.
/// </summary>
public sealed class NodeMcpRunner(
    ILocalApprovalBroker approvals,
    NodeMcpLeaseManager leaseManager,
    NodeMcpManager mcpManager,
    string? ownToken = null,
    Action<NodeApprovalPrompt>? onLocalPrompt = null,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _leasePromptLock = new(1, 1);

    public async Task<NodeToolResponse> ExecuteAsync(
        NodeToolRequest request,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        if (!mcpManager.TryResolveTool(request.Tool, out var server, out var client, out var tool)
            || server is null || client is null || tool is null)
        {
            if (mcpManager.TryGetConfiguredServerForTool(request.Tool, out var configured)
                && configured is { Posture: NodeLocalMcpPosture.Off })
            {
                return Error(
                    request.CallKey,
                    NodeToolErrorCode.PolicyOff,
                    $"Local app '{configured.Name}' ({configured.Slug}) is disabled (posture: Off).");
            }
            return Error(request.CallKey, NodeToolErrorCode.NotFound, $"Local MCP tool '{request.Tool}' is not available on this device.");
        }

        if (server.Posture == NodeLocalMcpPosture.Off)
        {
            return Error(
                request.CallKey,
                NodeToolErrorCode.PolicyOff,
                $"Local app '{server.Name}' ({server.Slug}) is disabled (posture: Off).");
        }

        var authError = await AuthorizeExecutionAsync(request, server, tool, onStatus, ct).ConfigureAwait(false);
        if (authError is not null)
            return authError;

        var strippedArgsJson = StripDeviceSelector(request.ArgumentsJson);
        JsonDocument? argsDoc = null;
        try
        {
            argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(strippedArgsJson) ? "{}" : strippedArgsJson);
            if (argsDoc.RootElement.ValueKind != JsonValueKind.Object)
                return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Tool arguments must be a JSON object.");

            var timeoutSecs = Math.Clamp(
                request.TimeoutSeconds > 0 ? request.TimeoutSeconds : NodeLimits.McpCallTimeoutSeconds,
                5,
                NodeLimits.McpCallTimeoutSeconds * 2);
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSecs), _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var result = await client.CallToolAsync(tool.RemoteName, argsDoc.RootElement, linked.Token).ConfigureAwait(false);
            if (!result.Ok)
            {
                return Error(
                    request.CallKey,
                    result.ErrorCode == NodeToolErrorCode.None ? NodeToolErrorCode.ProcessFailed : result.ErrorCode,
                    NodeSecretScrubber.Scrub(result.ErrorMessage ?? $"{server.Name} tool '{tool.RemoteName}' failed.", ownToken, server.AuthToken));
            }

            var scrubbedText = NodeSecretScrubber.Scrub(result.Text, ownToken, server.AuthToken);

            if (result.ImageBytes is { Length: > 0 })
            {
                if (!ImageMagicBytes.IsValidImage(result.ImageBytes, result.ImageMediaType))
                {
                    return Error(
                        request.CallKey,
                        NodeToolErrorCode.BinaryFile,
                        $"{server.Name} returned an image whose bytes failed strict image signature validation.");
                }

                return new NodeToolResponse(
                    request.CallKey,
                    Ok: true,
                    Content: scrubbedText,
                    HasBinary: true,
                    BinaryMediaType: result.ImageMediaType ?? "image/png",
                    BinaryLength: result.ImageBytes.Length)
                {
                    BinaryData = result.ImageBytes,
                };
            }

            return new NodeToolResponse(request.CallKey, Ok: true, Content: scrubbedText);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Error(request.CallKey, NodeToolErrorCode.Cancelled, "Local MCP tool execution was cancelled.");
        }
        catch (OperationCanceledException)
        {
            return Error(request.CallKey, NodeToolErrorCode.TimedOut, $"Local app '{server.Name}' timed out executing '{tool.RemoteName}'.");
        }
        catch (JsonException)
        {
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "The arguments were not valid JSON.");
        }
        catch (Exception ex)
        {
            return Error(
                request.CallKey,
                NodeToolErrorCode.ProcessFailed,
                NodeSecretScrubber.Scrub(ex.Message, ownToken, server.AuthToken));
        }
        finally
        {
            argsDoc?.Dispose();
        }
    }

    private async Task<NodeToolResponse?> AuthorizeExecutionAsync(
        NodeToolRequest request,
        LocalMcpServerConfig server,
        NodeAdvertisedMcpTool tool,
        Func<NodeToolStatusUpdate, Task>? onStatus,
        CancellationToken ct)
    {
        if (server.Posture == NodeLocalMcpPosture.Allow)
            return null;

        if (server.Posture == NodeLocalMcpPosture.Lease)
        {
            if (leaseManager.TryGetActive(server.Slug, out _))
                return null;

            await _leasePromptLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (leaseManager.TryGetActive(server.Slug, out _))
                    return null;

                var minutes = Math.Clamp(server.LeaseMinutes, NodeLimits.MinCuaLeaseMinutes, NodeLimits.MaxCuaLeaseMinutes);
                var summary = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Allow {server.Name} ({server.Slug}) MCP control for {minutes} minutes? (First call: {tool.RemoteName})");
                var detail = BuildApprovalDetail(request, server, tool);
                var approvalTimeout = TimeSpan.FromSeconds(NodeLimits.DefaultApprovalTimeoutSeconds);

                var decision = await approvals.RequestApprovalAsync(
                    request.CallKey,
                    request.Tool,
                    summary,
                    path: server.Slug,
                    detail: detail,
                    agentName: request.AgentName,
                    timeout: approvalTimeout,
                    onPrompted: async prompt =>
                    {
                        onLocalPrompt?.Invoke(prompt);
                        if (onStatus is not null)
                            await onStatus(new NodeToolStatusUpdate(request.CallKey, "awaiting_approval", summary, prompt.ApprovalId)).ConfigureAwait(false);
                    },
                    ct).ConfigureAwait(false);

                if (onStatus is not null)
                    await onStatus(new NodeToolStatusUpdate(request.CallKey, "running", summary)).ConfigureAwait(false);

                if (decision != NodeApprovalDecision.AllowOnce)
                {
                    return Error(
                        request.CallKey,
                        NodeToolErrorCode.ApprovalDenied,
                        $"Local {server.Name} lease approval was denied by the user.");
                }

                leaseManager.Grant(server.Slug, TimeSpan.FromMinutes(minutes), request.AgentName, $"Lease for {tool.RemoteName}");
                return null;
            }
            finally
            {
                _leasePromptLock.Release();
            }
        }

        // Posture == Ask: prompt per call.
        var askSummary = $"Allow {server.Name} to run '{tool.RemoteName}'?";
        var askDetail = BuildApprovalDetail(request, server, tool);
        var askTimeout = TimeSpan.FromSeconds(NodeLimits.DefaultApprovalTimeoutSeconds);

        var askDecision = await approvals.RequestApprovalAsync(
            request.CallKey,
            request.Tool,
            askSummary,
            path: server.Slug,
            detail: askDetail,
            agentName: request.AgentName,
            timeout: askTimeout,
            onPrompted: async prompt =>
            {
                onLocalPrompt?.Invoke(prompt);
                if (onStatus is not null)
                    await onStatus(new NodeToolStatusUpdate(request.CallKey, "awaiting_approval", askSummary, prompt.ApprovalId)).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        if (onStatus is not null)
            await onStatus(new NodeToolStatusUpdate(request.CallKey, "running", askSummary)).ConfigureAwait(false);

        if (askDecision != NodeApprovalDecision.AllowOnce)
        {
            return Error(
                request.CallKey,
                NodeToolErrorCode.ApprovalDenied,
                $"Local {server.Name} tool '{tool.RemoteName}' was denied by the user.");
        }

        return null;
    }

    private string BuildApprovalDetail(NodeToolRequest request, LocalMcpServerConfig server, NodeAdvertisedMcpTool tool)
    {
        var argsPreview = string.IsNullOrWhiteSpace(request.ArgumentsJson) ? "{}" : request.ArgumentsJson.Trim();
        if (argsPreview.Length > 400)
            argsPreview = argsPreview[..400] + "…";
        return NodeSecretScrubber.Scrub($"Server: {server.Name} ({server.Slug})\nTool: {tool.RemoteName}\nArgs: {argsPreview}", ownToken, server.AuthToken);
    }

    private static string StripDeviceSelector(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
            return "{}";
        try
        {
            var node = JsonNode.Parse(argumentsJson);
            if (node is JsonObject obj && obj.ContainsKey("device"))
            {
                obj.Remove("device");
                return obj.ToJsonString();
            }
        }
        catch (JsonException)
        {
            // Let JsonDocument.Parse report the exact error.
        }
        return argumentsJson;
    }

    private static NodeToolResponse Error(string callKey, NodeToolErrorCode code, string message) =>
        new(callKey, Ok: false, Content: "", ErrorCode: code, ErrorMessage: message);
}
