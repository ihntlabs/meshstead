using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Orchestrates bridged external ACP CLI agent turns on <c>meshstead-node</c>:
/// enforces <see cref="NodeLimits.MaxConcurrentAcpTurns"/> concurrency, resolves <c>cwd</c>
/// (reusing <see cref="NodeWorkspaceExecutor"/> for bound roots &amp; Git worktrees), scrubs all
/// streamed content via <see cref="NodeSecretScrubber"/>, and runs the dual-surface
/// first-responder-wins permission race between <c>NodeHub</c> and <see cref="LocalApprovalQueue"/>.
/// </summary>
public sealed class NodeAcpRunner : IAsyncDisposable
{
    private const int WinnerNone = 0;
    private const int WinnerServer = 1;
    private const int WinnerLocal = 2;

    private readonly NodePolicyHolder _policyHolder;
    private readonly NodeWorkspaceExecutor? _workspaceExecutor;
    private readonly LocalApprovalQueue? _approvals;
    private readonly string? _deviceName;
    private readonly string? _ownToken;
    private readonly Action<NodeApprovalPrompt>? _onLocalPrompt;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _concurrencyGate = new(NodeLimits.MaxConcurrentAcpTurns, NodeLimits.MaxConcurrentAcpTurns);
    private readonly ConcurrentDictionary<string, ActiveTurn> _activeTurns = new(StringComparer.Ordinal);
    private readonly Func<string, IReadOnlyList<string>, string, NodePolicy, string?, NodeAcpClient>? _clientFactory;

    private NodePolicy Policy => _policyHolder.Current;

    public NodeAcpRunner(
        NodePolicy policy,
        NodeWorkspaceExecutor? workspaceExecutor = null,
        LocalApprovalQueue? approvals = null,
        string? deviceName = null,
        string? ownToken = null,
        Action<NodeApprovalPrompt>? onLocalPrompt = null,
        TimeProvider? clock = null,
        Func<string, IReadOnlyList<string>, string, NodePolicy, string?, NodeAcpClient>? clientFactory = null)
        : this(
            new NodePolicyHolder(policy),
            workspaceExecutor,
            approvals,
            deviceName,
            ownToken,
            onLocalPrompt,
            clock,
            clientFactory) { }

    public NodeAcpRunner(
        NodePolicyHolder policyHolder,
        NodeWorkspaceExecutor? workspaceExecutor = null,
        LocalApprovalQueue? approvals = null,
        string? deviceName = null,
        string? ownToken = null,
        Action<NodeApprovalPrompt>? onLocalPrompt = null,
        TimeProvider? clock = null,
        Func<string, IReadOnlyList<string>, string, NodePolicy, string?, NodeAcpClient>? clientFactory = null)
    {
        _policyHolder = policyHolder ?? throw new ArgumentNullException(nameof(policyHolder));
        _workspaceExecutor = workspaceExecutor;
        _approvals = approvals;
        _deviceName = deviceName;
        _ownToken = ownToken;
        _onLocalPrompt = onLocalPrompt;
        _clock = clock ?? TimeProvider.System;
        _clientFactory = clientFactory;
    }

    public int ActiveTurnCount => _activeTurns.Count;

    /// <summary>Routes an incoming Server -> Client <c>DeliverAcpPermissionDecision</c> frame to the matching active turn.</summary>
    public bool DeliverServerPermissionDecision(NodeAcpPermissionDecision decision)
    {
        if (decision is null || string.IsNullOrWhiteSpace(decision.CallKey) || string.IsNullOrWhiteSpace(decision.PermissionId))
            return false;

        if (!_activeTurns.TryGetValue(decision.CallKey, out var turn))
            return false;

        return turn.TryResolvePermissionFromServer(decision);
    }

    /// <summary>Cancels an active ACP turn by <paramref name="callKey"/> (triggers <c>session/cancel</c> + process-group kill).</summary>
    public bool CancelTurn(string callKey)
    {
        if (string.IsNullOrWhiteSpace(callKey))
            return false;
        if (!_activeTurns.TryGetValue(callKey, out var turn))
            return false;

        turn.Cancel();
        return true;
    }

    /// <summary>Cancels all active ACP turns (used on daemon shutdown).</summary>
    public void CancelAll()
    {
        foreach (var kv in _activeTurns)
            kv.Value.Cancel();
    }

    /// <summary>Executes one <c>acp_turn</c> invocation, streaming scrubbed <see cref="NodeAcpStreamEvent"/> frames.</summary>
    public async Task<NodeToolResponse> ExecuteTurnAsync(
        NodeToolRequest request,
        Func<NodeAcpStreamEvent, Task> emitEvent,
        CancellationToken ct,
        Func<NodeAcpLoopbackToolCallRequest, CancellationToken, Task<NodeAcpLoopbackToolCallResult>>? invokeLoopbackTool = null)
    {
        if (Policy.Profile == NodeDeviceProfile.LanBridge)
            return Error(request.CallKey, NodeToolErrorCode.PolicyOff, "ACP bridged agents are disabled in LanBridge profile.");

        AcpTurnStartArgs? args;
        try
        {
            args = JsonSerializer.Deserialize(request.ArgumentsJson, NodeProtocolJsonContext.Default.AcpTurnStartArgs);
        }
        catch (JsonException)
        {
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "Invalid acp_turn arguments.");
        }

        if (args is null || string.IsNullOrWhiteSpace(args.AgentSlug))
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, "agentSlug is required for acp_turn.");

        var policy = Policy;
        if (!policy.TryGetAcpAgent(args.AgentSlug, out var agentConfig) || agentConfig is null)
            return Error(request.CallKey, NodeToolErrorCode.NotFound, $"ACP agent '{args.AgentSlug}' is not configured on this node.");

        if (!NodeAcpPresets.TryResolveCommand(agentConfig, out var command, out var cmdArgs, out var resolveErr))
            return Error(request.CallKey, NodeToolErrorCode.InvalidArgs, resolveErr ?? "Invalid ACP agent command configuration.");

        var executable = NodeMcpDoctor.FindExecutableOnPath(command);
        if (executable is null)
            return Error(request.CallKey, NodeToolErrorCode.NotFound, $"ACP agent executable '{command}' was not found on PATH.");

        if (!await _concurrencyGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return Error(
                request.CallKey,
                NodeToolErrorCode.ProcessFailed,
                $"This node already has {NodeLimits.MaxConcurrentAcpTurns} concurrent ACP agent turn(s) running.");
        }

        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var activeTurn = new ActiveTurn(request.CallKey, agentConfig.DisplayName, _approvals, turnCts, args.AutoApproveAll);
        _activeTurns[request.CallKey] = activeTurn;

        string? turnSecret = null;
        try
        {
            var cwdRes = await ResolveWorkingDirectoryAsync(args, agentConfig, policy, turnCts.Token).ConfigureAwait(false);
            if (!cwdRes.Ok)
                return Error(request.CallKey, cwdRes.ErrorCode, cwdRes.Error!);

            var canonicalCwd = NodePolicy.CanonicalizePath(cwdRes.Directory, policy.HomeDir);
            if (policy.IsPathInNodeConfigDir(canonicalCwd))
                return Error(request.CallKey, NodeToolErrorCode.PathDenied, "ACP agents can never run inside the meshstead-node config directory.");

            await using var client = _clientFactory is not null
                ? _clientFactory(executable, cmdArgs, canonicalCwd, policy, _ownToken)
                : NodeAcpClient.Start(executable, cmdArgs, canonicalCwd, policy, _ownToken);

            var timeoutSeconds = Math.Clamp(
                request.TimeoutSeconds > 0 ? request.TimeoutSeconds : NodeLimits.MaxExecTimeoutSeconds,
                15,
                1800);
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(turnCts.Token, timeoutCts.Token);

            await using var loopbackServer = args.LoopbackTools is { Count: > 0 } && invokeLoopbackTool is not null
                ? NodeAcpLoopbackMcpServer.Start(request.CallKey, args.LoopbackTools, invokeLoopbackTool, linked.Token)
                : null;
            IReadOnlyList<AcpMcpServerDescriptor>? mcpServers = loopbackServer is not null
                ? [new AcpMcpServerDescriptor("meshstead", loopbackServer.Url, loopbackServer.BearerToken)]
                : null;
            if (loopbackServer is not null)
            {
                turnSecret = loopbackServer.BearerToken;
                client.SetTurnSecret(turnSecret);
            }

            string ScrubTurn(string text) => NodeSecretScrubber.Scrub(text, _ownToken, turnSecret);

            await client.InitializeAsync(linked.Token).ConfigureAwait(false);

            var reCreatedSession = false;
            string sessionId;
            if (!string.IsNullOrWhiteSpace(args.ExistingSessionId) && client.SupportsLoadSession)
            {
                var loaded = await client.TryLoadSessionAsync(args.ExistingSessionId, canonicalCwd, linked.Token, mcpServers).ConfigureAwait(false);
                if (loaded)
                {
                    sessionId = args.ExistingSessionId!;
                }
                else
                {
                    sessionId = await client.NewSessionAsync(canonicalCwd, linked.Token, mcpServers).ConfigureAwait(false);
                    reCreatedSession = true;
                }
            }
            else
            {
                sessionId = await client.NewSessionAsync(canonicalCwd, linked.Token, mcpServers).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(args.ExistingSessionId))
                    reCreatedSession = true;
            }

            var promptText = args.PromptText ?? "";
            if (reCreatedSession && !string.IsNullOrWhiteSpace(args.FallbackHistorySummary))
            {
                promptText = $"{args.FallbackHistorySummary.Trim()}\n\n{promptText}";
            }

            var seq = 0;
            var replyLock = new Lock();
            var finalTextBuilder = new StringBuilder();
            var finalTextBytes = 0;
            var replyTruncated = false;

            async Task EmitChunkedTextAsync(string kind, string rawText)
            {
                var scrubbed = ScrubTurn(rawText);
                if (scrubbed.Length == 0)
                    return;

                foreach (var chunk in SplitUtf8Chunks(scrubbed, NodeLimits.MaxAcpEventTextBytes))
                {
                    await emitEvent(new NodeAcpStreamEvent(
                        request.CallKey,
                        Interlocked.Increment(ref seq),
                        kind,
                        Text: chunk)).ConfigureAwait(false);
                }
            }

            async Task OnUpdateAsync(AcpSessionUpdate update)
            {
                switch (update.Kind)
                {
                    case NodeAcpEventKinds.TextDelta when update.Text is not null:
                    {
                        var scrubbed = ScrubTurn(update.Text);
                        if (scrubbed.Length == 0) return;

                        lock (replyLock)
                        {
                            if (finalTextBytes < NodeLimits.MaxAcpReplyBytes)
                            {
                                var remaining = NodeLimits.MaxAcpReplyBytes - finalTextBytes;
                                var capped = TruncateUtf8Safe(scrubbed, remaining, out var wasCut);
                                finalTextBuilder.Append(capped);
                                finalTextBytes += Encoding.UTF8.GetByteCount(capped);
                                if (wasCut) replyTruncated = true;
                            }
                            else
                            {
                                replyTruncated = true;
                            }
                        }

                        foreach (var chunk in SplitUtf8Chunks(scrubbed, NodeLimits.MaxAcpEventTextBytes))
                        {
                            await emitEvent(new NodeAcpStreamEvent(
                                request.CallKey,
                                Interlocked.Increment(ref seq),
                                NodeAcpEventKinds.TextDelta,
                                Text: chunk)).ConfigureAwait(false);
                        }
                        break;
                    }
                    case NodeAcpEventKinds.ThoughtDelta when update.Text is not null:
                        await EmitChunkedTextAsync(NodeAcpEventKinds.ThoughtDelta, update.Text).ConfigureAwait(false);
                        break;

                    case NodeAcpEventKinds.Plan when update.Plan is not null:
                    {
                        var scrubbedPlan = update.Plan
                            .Select(p => new NodeAcpPlanItem(
                                TruncateUtf8Safe(ScrubTurn(p.Content), 4096, out _),
                                p.Status))
                            .ToList();
                        await emitEvent(new NodeAcpStreamEvent(
                            request.CallKey,
                            Interlocked.Increment(ref seq),
                            NodeAcpEventKinds.Plan,
                            Plan: scrubbedPlan)).ConfigureAwait(false);
                        break;
                    }
                    case NodeAcpEventKinds.ToolStarted:
                    case NodeAcpEventKinds.ToolUpdated:
                    {
                        var title = update.ToolTitle is null ? null : TruncateUtf8Safe(ScrubTurn(update.ToolTitle), 2048, out _);
                        var status = update.ToolStatus is null ? null : TruncateUtf8Safe(ScrubTurn(update.ToolStatus), 128, out _);
                        await emitEvent(new NodeAcpStreamEvent(
                            request.CallKey,
                            Interlocked.Increment(ref seq),
                            update.Kind,
                            ToolCallId: update.ToolCallId,
                            ToolTitle: title,
                            ToolStatus: status)).ConfigureAwait(false);
                        break;
                    }
                }
            }

            async Task<string?> OnPermissionRequestAsync(AcpPermissionRequest permReq, CancellationToken promptCt)
            {
                // Auto-approve immediately when turn-level YOLO/allow-all is already active.
                if (activeTurn.TurnAutoApproveAll)
                {
                    return SelectOptionId(permReq.Options, granted: true, mode: "turn");
                }

                var scrubbedPrompt = new NodeAcpPermissionPrompt(
                    permReq.PermissionId,
                    TruncateUtf8Safe(ScrubTurn(permReq.ToolTitle), 4096, out _),
                    TruncateUtf8Safe(ScrubTurn(permReq.Kind), 64, out _),
                    permReq.Options
                        .Select(o => new NodeAcpPermissionOption(o.OptionId, TruncateUtf8Safe(ScrubTurn(o.Name), 256, out _), o.Kind))
                        .ToList());

                var race = activeTurn.RegisterPermission(scrubbedPrompt);
                try
                {
                    // Surface B: Local Approval Queue (Tauri tray + `meshstead-node approve`)
                    if (_approvals is not null)
                    {
                        var localTimeout = TimeSpan.FromSeconds(Math.Clamp(policy.ApprovalTimeoutSeconds, 15, 300));
                        var localToken = race.LocalCts.Token;
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                var outcome = await _approvals.RequestApprovalWithOutcomeAsync(
                                    callKey: request.CallKey,
                                    tool: $"acp:{scrubbedPrompt.Kind}",
                                    summary: $"{agentConfig.DisplayName}: {scrubbedPrompt.ToolTitle}",
                                    path: canonicalCwd,
                                    detail: $"Permission ID: {scrubbedPrompt.PermissionId} (device: {_deviceName ?? "local"})",
                                    agentName: agentConfig.DisplayName,
                                    timeout: localTimeout,
                                    onPrompted: p =>
                                    {
                                        race.SetLocalApprovalId(p.ApprovalId);
                                        _onLocalPrompt?.Invoke(p);
                                        return Task.CompletedTask;
                                    },
                                    ct: localToken).ConfigureAwait(false);

                                if (outcome.TimedOut)
                                    return; // Never let local timeout override an active Web/Mobile approval prompt.

                                var granted = outcome.Decision == NodeApprovalDecision.AllowOnce;
                                var localMode = granted ? "once" : "deny";
                                if (race.TryWinLocal(granted, localMode))
                                {
                                    // Local won: notify core immediately so Web/Telegram/Discord cards resolve.
                                    try
                                    {
                                        await emitEvent(new NodeAcpStreamEvent(
                                            request.CallKey,
                                            Interlocked.Increment(ref seq),
                                            NodeAcpEventKinds.PermissionResolvedLocally,
                                            Permission: scrubbedPrompt,
                                            LocallyGranted: granted,
                                            LocalMode: localMode)).ConfigureAwait(false);
                                    }
                                    catch
                                    {
                                        // Best effort if socket momentarily disconnected.
                                    }
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                // Cancelled because server won or turn was cancelled.
                            }
                            catch (ObjectDisposedException)
                            {
                                // Turn tore down before local queue exited.
                            }
                        }, CancellationToken.None);
                    }

                    // Surface A: NodeHub -> Web PWA / Push / Telegram / Discord Approval Card
                    await emitEvent(new NodeAcpStreamEvent(
                        request.CallKey,
                        Interlocked.Increment(ref seq),
                        NodeAcpEventKinds.PermissionRequest,
                        Permission: scrubbedPrompt)).ConfigureAwait(false);

                    // Block until whichever surface wins first (or the turn is cancelled).
                    PermissionRaceOutcome winner;
                    try
                    {
                        winner = await race.Tcs.Task.WaitAsync(promptCt).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        race.CancelLocal();
                        return null;
                    }

                    if (winner.Granted && string.Equals(winner.Mode, "turn", StringComparison.OrdinalIgnoreCase))
                        activeTurn.TurnAutoApproveAll = true;

                    return SelectOptionId(permReq.Options, winner.Granted, winner.Mode);
                }
                finally
                {
                    race.CancelLocal();
                    activeTurn.RemovePermission(scrubbedPrompt.PermissionId);
                }
            }

            var promptResult = await client.PromptAsync(
                sessionId,
                promptText,
                OnUpdateAsync,
                OnPermissionRequestAsync,
                linked.Token).ConfigureAwait(false);

            string finalText;
            lock (replyLock)
                finalText = ScrubTurn(finalTextBuilder.ToString());

            var reply = new AcpTurnReply(
                sessionId,
                finalText,
                promptResult.StopReason,
                reCreatedSession);
            var json = JsonSerializer.Serialize(reply, NodeProtocolJsonContext.Default.AcpTurnReply);

            return new NodeToolResponse(
                request.CallKey,
                Ok: true,
                Content: json,
                Truncated: replyTruncated);
        }
        catch (OperationCanceledException)
        {
            return Error(request.CallKey, NodeToolErrorCode.Cancelled, "ACP turn was cancelled and its process group was terminated.");
        }
        catch (UnauthorizedAccessException ex)
        {
            return Error(request.CallKey, NodeToolErrorCode.PathDenied, NodeSecretScrubber.Scrub(ex.Message, _ownToken, turnSecret));
        }
        catch (Exception ex)
        {
            return Error(request.CallKey, NodeToolErrorCode.InternalError, NodeSecretScrubber.Scrub($"ACP turn failed: {ex.Message}", _ownToken, turnSecret));
        }
        finally
        {
            _activeTurns.TryRemove(request.CallKey, out _);
            activeTurn.Dispose();
            _concurrencyGate.Release();
        }
    }

    private async Task<(bool Ok, string Directory, NodeToolErrorCode ErrorCode, string? Error)> ResolveWorkingDirectoryAsync(
        AcpTurnStartArgs args,
        LocalAcpAgentConfig agentConfig,
        NodePolicy policy,
        CancellationToken ct)
    {
        var workspaceKey = !string.IsNullOrWhiteSpace(args.WorkspaceKey)
            ? args.WorkspaceKey.Trim()
            : $"acp-{args.ThreadId:N}";

        // 1. Bound workspace root from core (supports Direct and Worktree via NodeWorkspaceExecutor).
        if (!string.IsNullOrWhiteSpace(args.BoundRootAlias))
        {
            if (_workspaceExecutor is not null)
            {
                var res = await _workspaceExecutor.ResolveTargetDirectoryAsync(
                    workspaceKey, args.BoundRootAlias, args.BoundMode, args.WorktreeBranch, ct).ConfigureAwait(false);
                return res;
            }

            if (args.BoundMode is WsTargetMode.Worktree or WsTargetMode.Clone || policy.CloneOnly)
                return (false, "", NodeToolErrorCode.PolicyOff, "Isolated workspace resolution requires NodeWorkspaceExecutor.");

            if (!policy.TryResolveWorkspaceRoot(args.BoundRootAlias, out var boundDir, out _, out var boundErr))
                return (false, "", NodeToolErrorCode.PathDenied, boundErr);

            return (true, boundDir, NodeToolErrorCode.None, null);
        }

        // 2. Agent's configured DefaultRootAlias.
        if (!string.IsNullOrWhiteSpace(agentConfig.DefaultRootAlias))
        {
            if (_workspaceExecutor is not null)
            {
                var defaultMode = policy.CloneOnly ? WsTargetMode.Clone : WsTargetMode.Direct;
                var res = await _workspaceExecutor.ResolveTargetDirectoryAsync(
                    workspaceKey, agentConfig.DefaultRootAlias, defaultMode, null, ct).ConfigureAwait(false);
                return res;
            }

            if (policy.CloneOnly)
                return (false, "", NodeToolErrorCode.PolicyOff, "Isolated clone resolution requires NodeWorkspaceExecutor.");

            if (!policy.TryResolveWorkspaceRoot(agentConfig.DefaultRootAlias, out var defaultDir, out _, out var defaultErr))
                return (false, "", NodeToolErrorCode.PathDenied, defaultErr);

            return (true, defaultDir, NodeToolErrorCode.None, null);
        }

        // 3. Fallback per-agent scratch workspace under ~/.cache/meshstead-node/workspaces/<slug>.
        var fallback = GetDefaultWorkspaceDir(policy, agentConfig.Slug);
        var canonicalFallback = NodePolicy.CanonicalizePath(fallback, policy.HomeDir);
        if (policy.IsPathInNodeConfigDir(canonicalFallback))
            return (false, "", NodeToolErrorCode.PathDenied, "Default ACP workspace directory resolved inside meshstead-node config directory.");

        Directory.CreateDirectory(canonicalFallback);
        return (true, canonicalFallback, NodeToolErrorCode.None, null);
    }

    internal static string GetDefaultWorkspaceDir(NodePolicy policy, string slug)
    {
        var safeSlug = NodeAcpSlug.TryNormalize(slug, out var normalized) ? normalized : "default";
        string cacheBase;
        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            cacheBase = string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(policy.HomeDir, "AppData", "Local")
                : localAppData;
        }
        else
        {
            var xdgCache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            cacheBase = !string.IsNullOrWhiteSpace(xdgCache) && Path.IsPathFullyQualified(xdgCache)
                ? xdgCache
                : Path.Combine(policy.HomeDir, ".cache");
        }

        return Path.Combine(cacheBase, "meshstead-node", "workspaces", safeSlug);
    }

    internal static string? SelectOptionId(IReadOnlyList<NodeAcpPermissionOption> options, bool granted, string mode)
    {
        if (options.Count == 0)
            return null;

        if (granted)
        {
            var preferredKind = string.Equals(mode, "turn", StringComparison.OrdinalIgnoreCase)
                ? "allow_always"
                : "allow_once";
            foreach (var opt in options)
            {
                if (string.Equals(opt.Kind, preferredKind, StringComparison.OrdinalIgnoreCase))
                    return opt.OptionId;
            }
            foreach (var opt in options)
            {
                if (opt.Kind.StartsWith("allow", StringComparison.OrdinalIgnoreCase))
                    return opt.OptionId;
            }
            return options[0].OptionId;
        }

        foreach (var opt in options)
        {
            if (string.Equals(opt.Kind, "reject_once", StringComparison.OrdinalIgnoreCase))
                return opt.OptionId;
        }
        foreach (var opt in options)
        {
            if (opt.Kind.StartsWith("reject", StringComparison.OrdinalIgnoreCase))
                return opt.OptionId;
        }
        return null; // Signals JSON-RPC { outcome: { outcome: "cancelled" } }.
    }

    private static List<string> SplitUtf8Chunks(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            return [text];

        var chunks = new List<string>();
        var remaining = text.AsMemory();
        while (!remaining.IsEmpty)
        {
            var slice = TruncateUtf8Safe(remaining.Span, maxBytes, out _);
            chunks.Add(slice);
            remaining = remaining[slice.Length..];
        }
        return chunks;
    }

    private static string TruncateUtf8Safe(string text, int maxBytes, out bool truncated) =>
        TruncateUtf8Safe(text.AsSpan(), maxBytes, out truncated);

    private static string TruncateUtf8Safe(ReadOnlySpan<char> text, int maxBytes, out bool truncated)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            truncated = false;
            return text.ToString();
        }

        var bytes = 0;
        var chars = 0;
        while (chars < text.Length)
        {
            var runeLen = char.IsHighSurrogate(text[chars]) && chars + 1 < text.Length && char.IsLowSurrogate(text[chars + 1]) ? 2 : 1;
            var utf8Len = Encoding.UTF8.GetByteCount(text.Slice(chars, runeLen));
            if (bytes + utf8Len > maxBytes)
                break;
            bytes += utf8Len;
            chars += runeLen;
        }

        truncated = true;
        return text[..chars].ToString();
    }

    private static NodeToolResponse Error(string callKey, NodeToolErrorCode code, string message) =>
        new(callKey, Ok: false, Content: "", ErrorCode: code, ErrorMessage: message);

    public ValueTask DisposeAsync()
    {
        CancelAll();
        return ValueTask.CompletedTask;
    }

    private readonly record struct PermissionRaceOutcome(bool Granted, string Mode);

    private sealed class PermissionRace(LocalApprovalQueue? approvals)
    {
        private int _winner;
        private string? _localApprovalId;

        public TaskCompletionSource<PermissionRaceOutcome> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource LocalCts { get; } = new();

        public void SetLocalApprovalId(string approvalId)
        {
            Volatile.Write(ref _localApprovalId, approvalId);
            // If server already won before onPrompted fired, dismiss immediately.
            if (Volatile.Read(ref _winner) == WinnerServer && approvals is not null)
                approvals.TryResolve(approvalId, NodeApprovalDecision.Deny);
        }

        public bool TryWinServer(bool granted, string mode)
        {
            if (Interlocked.CompareExchange(ref _winner, WinnerServer, WinnerNone) != WinnerNone)
                return false;

            var localId = Volatile.Read(ref _localApprovalId);
            if (localId is not null && approvals is not null)
                approvals.TryResolve(localId, granted ? NodeApprovalDecision.AllowOnce : NodeApprovalDecision.Deny);

            try { LocalCts.Cancel(); } catch { }
            Tcs.TrySetResult(new PermissionRaceOutcome(granted, mode));
            return true;
        }

        public bool TryWinLocal(bool granted, string mode)
        {
            if (Interlocked.CompareExchange(ref _winner, WinnerLocal, WinnerNone) != WinnerNone)
                return false;

            Tcs.TrySetResult(new PermissionRaceOutcome(granted, mode));
            return true;
        }

        public void CancelLocal()
        {
            var localId = Volatile.Read(ref _localApprovalId);
            if (localId is not null && approvals is not null)
                approvals.TryResolve(localId, NodeApprovalDecision.Deny);
            try { LocalCts.Cancel(); } catch { }
        }
    }

    private sealed class ActiveTurn(
        string callKey,
        string agentDisplayName,
        LocalApprovalQueue? approvals,
        CancellationTokenSource cts,
        bool autoApproveAll) : IDisposable
    {
        private readonly ConcurrentDictionary<string, PermissionRace> _permissions = new(StringComparer.Ordinal);
        private volatile bool _turnAutoApproveAll = autoApproveAll;

        public string CallKey { get; } = callKey;
        public string AgentDisplayName { get; } = agentDisplayName;
        public bool TurnAutoApproveAll
        {
            get => _turnAutoApproveAll;
            set => _turnAutoApproveAll = value;
        }

        public PermissionRace RegisterPermission(NodeAcpPermissionPrompt prompt)
        {
            var race = new PermissionRace(approvals);
            _permissions[prompt.PermissionId] = race;
            return race;
        }

        public void RemovePermission(string permissionId) => _permissions.TryRemove(permissionId, out _);

        public bool TryResolvePermissionFromServer(NodeAcpPermissionDecision decision)
        {
            if (!_permissions.TryGetValue(decision.PermissionId, out var race))
                return false;

            var mode = string.IsNullOrWhiteSpace(decision.Mode)
                ? (decision.Granted ? "once" : "deny")
                : decision.Mode.Trim().ToLowerInvariant();
            if (decision.Granted && mode == "turn")
                _turnAutoApproveAll = true;
            return race.TryWinServer(decision.Granted, mode);
        }

        public void Cancel()
        {
            try { cts.Cancel(); } catch { }
            foreach (var kv in _permissions)
                kv.Value.CancelLocal();
        }

        public void Dispose()
        {
            foreach (var kv in _permissions)
                kv.Value.CancelLocal();
            _permissions.Clear();
        }
    }
}
