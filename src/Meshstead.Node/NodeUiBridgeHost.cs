using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Long-lived NDJSON stdio host (<c>meshstead-node run --ui-bridge</c>) for desktop tray/GUI apps.
/// Suppresses legacy OS popups (<c>MessageBox</c>/<c>osascript</c>), starts cleanly even while unpaired,
/// supports live <c>policy.json</c> hot-reload, and exits cleanly when <c>stdin</c> reaches EOF.
/// </summary>
public sealed class NodeUiBridgeHost : IAsyncDisposable
{
    public delegate Task BridgeConnectLoop(
        NodeCredentials credentials,
        NodePolicyHolder policyHolder,
        NodeFileToolExecutor executor,
        NodeCuaLeaseManager cuaLeaseManager,
        Action onStateChanged,
        Action<SignalRNodeClient> registerClient,
        CancellationToken ct);

    private readonly NodeStorage _storage;
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly Func<string, string, string?, CancellationToken, Task<NodePairClient.ExchangeOutcome>> _pairHandler;
    private readonly BridgeConnectLoop? _connectLoopOverride;
    private readonly CuaDriverMcpClient? _cuaDriverOverride;
    private readonly TimeProvider _clock;

    private readonly Lock _writeLock = new();
    private readonly Lock _sessionLock = new();
    private readonly NodePolicyHolder _policyHolder;
    private readonly NodeCuaLeaseManager _cuaLeaseManager;
    private readonly NodeMcpLeaseManager _mcpLeaseManager;
    private readonly NodeMcpManager _mcpManager;
    private readonly LocalApprovalQueue _approvals;
    private readonly CuaDriverMcpClient _cuaDriver;
    private readonly bool _ownsCuaDriver;

    private NodePolicyConfig _policyConfig;
    private NodeCredentials? _credentials;
    private SignalRNodeClient? _activeClient;
    private NodeWorkspaceExecutor? _workspaceExecutor;
    private NodeAcpRunner? _acpRunner;
    private CancellationTokenSource? _sessionCts;
    private Task? _sessionTask;

    public NodeUiBridgeHost(
        NodeStorage storage,
        TextReader? input = null,
        TextWriter? output = null,
        Func<string, string, string?, CancellationToken, Task<NodePairClient.ExchangeOutcome>>? pairHandler = null,
        BridgeConnectLoop? connectLoopOverride = null,
        CuaDriverMcpClient? cuaDriverOverride = null,
        TimeProvider? clock = null,
        Func<LocalMcpServerConfig, NodeMcpClient>? mcpClientFactory = null)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _input = input ?? Console.In;
        _output = output ?? Console.Out;
        _pairHandler = pairHandler ?? NodePairClient.ExchangeAsync;
        _connectLoopOverride = connectLoopOverride;
        _cuaDriverOverride = cuaDriverOverride;
        _clock = clock ?? TimeProvider.System;

        _storage.EnsureConfigDir();
        _policyConfig = _storage.LoadPolicyConfig(out _);
        var initialPolicy = _storage.LoadImmutablePolicy(out var policyWarn);
        if (policyWarn is not null)
            EmitLog($"WARNING: {policyWarn} Running fail-closed.");

        _policyHolder = new NodePolicyHolder(initialPolicy);
        _cuaLeaseManager = new NodeCuaLeaseManager(_clock);
        _mcpLeaseManager = new NodeMcpLeaseManager(_clock);
        _mcpManager = new NodeMcpManager(_policyHolder, clientFactory: mcpClientFactory, clock: _clock, log: EmitLog);
        _approvals = new LocalApprovalQueue(
            _clock,
            nativePromptHandler: null,
            onResolved: (id, decision) =>
            {
                EmitEvent(new UiBridgeEvent("approval_resolved", ApprovalId: id, Decision: decision));
                EmitStatus();
            });

        if (_cuaDriverOverride is not null)
        {
            _cuaDriver = _cuaDriverOverride;
            _ownsCuaDriver = false;
        }
        else
        {
            _cuaDriver = new CuaDriverMcpClient(_policyHolder, clock: _clock, log: EmitLog);
            _ownsCuaDriver = true;
        }
    }

    public LocalApprovalQueue Approvals => _approvals;
    public NodeCuaLeaseManager CuaLeaseManager => _cuaLeaseManager;
    public NodeMcpLeaseManager McpLeaseManager => _mcpLeaseManager;
    public NodeMcpManager McpManager => _mcpManager;
    public NodePolicyHolder PolicyHolder => _policyHolder;

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        _credentials = _storage.LoadCredentials(out var credErr);
        if (credErr is not null)
            EmitLog($"Credentials error: {credErr}");

        try
        {
            await _mcpManager.DiscoverAllAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex)
        {
            EmitLog($"Local MCP startup discovery error: {ex.Message}");
        }

        if (_credentials is not null)
            StartSession(_credentials);

        EmitStatus();
        EmitPolicy();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await _input.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    break; // Parent UI exited / closed stdin -> clean shutdown.

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                UiBridgeCommand? cmd;
                try
                {
                    cmd = JsonSerializer.Deserialize(line, NodeProtocolJsonContext.Default.UiBridgeCommand);
                }
                catch (JsonException ex)
                {
                    EmitEvent(new UiBridgeEvent("command_result", Ok: false, Message: $"Invalid JSON command: {ex.Message}"));
                    continue;
                }

                if (cmd is null || string.IsNullOrWhiteSpace(cmd.Type))
                {
                    EmitEvent(new UiBridgeEvent("command_result", Ok: false, Message: "Command 'type' is required."));
                    continue;
                }

                if (string.Equals(cmd.Type, "shutdown", StringComparison.OrdinalIgnoreCase))
                {
                    EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: true, Message: "Shutting down."));
                    break;
                }

                await HandleCommandAsync(cmd, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        finally
        {
            await StopSessionAsync().ConfigureAwait(false);
            _cuaLeaseManager.Revoke("UI bridge stopped");
            _mcpLeaseManager.RevokeAll("UI bridge stopped");
        }

        return 0;
    }

    private async Task HandleCommandAsync(UiBridgeCommand cmd, CancellationToken ct)
    {
        switch (cmd.Type.Trim().ToLowerInvariant())
        {
            case "get_state":
                EmitStatus();
                EmitPolicy();
                EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: true));
                break;

            case "pair":
                await HandlePairAsync(cmd, ct).ConfigureAwait(false);
                break;

            case "unpair":
                await HandleUnpairAsync(cmd).ConfigureAwait(false);
                break;

            case "update_policy":
                await HandleUpdatePolicyAsync(cmd, ct).ConfigureAwait(false);
                break;

            case "decide":
                HandleDecide(cmd);
                break;

            case "revoke_cua":
                var wasActive = _cuaLeaseManager.Revoke("Revoked from Meshstead Node UI");
                EmitStatus();
                EmitEvent(new UiBridgeEvent(
                    "command_result",
                    RequestId: cmd.RequestId,
                    Ok: true,
                    Message: wasActive ? "CUA control lease revoked." : "No active CUA lease."));
                break;

            case "cua_doctor":
                var driverPath = CuaDriverMcpClient.DiscoverDriverPath(_policyHolder.Current.CuaDriverPath);
                if (driverPath is null)
                {
                    EmitEvent(new UiBridgeEvent(
                        "cua_doctor",
                        RequestId: cmd.RequestId,
                        Ok: false,
                        CuaDriverInstalled: false,
                        CuaDriverPath: null,
                        Message: "cua-driver is not installed yet."));
                    EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: true));
                }
                else
                {
                    var report = await _cuaDriver.RunDoctorAsync(ct).ConfigureAwait(false);
                    EmitEvent(new UiBridgeEvent(
                        "cua_doctor",
                        RequestId: cmd.RequestId,
                        Ok: report.Healthy,
                        CuaDriverInstalled: true,
                        CuaDriverPath: report.DriverPath ?? driverPath,
                        DoctorTools: report.DiscoveredTools,
                        Message: report.Message));
                    EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: report.Healthy, Message: report.Message));
                }
                break;

            case "mcp_presets":
                EmitEvent(new UiBridgeEvent(
                    "mcp_presets",
                    RequestId: cmd.RequestId,
                    Ok: true,
                    McpPresets: LocalMcpPresets.All));
                EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: true));
                break;

            case "add_mcp_server":
                await HandleAddMcpServerAsync(cmd, ct).ConfigureAwait(false);
                break;

            case "remove_mcp_server":
                await HandleRemoveMcpServerAsync(cmd, ct).ConfigureAwait(false);
                break;

            case "mcp_doctor":
                await HandleMcpDoctorAsync(cmd, ct).ConfigureAwait(false);
                break;

            case "revoke_mcp_lease":
                HandleRevokeMcpLease(cmd);
                break;

            case "refresh_mcp_tools":
                await HandleRefreshMcpToolsAsync(cmd, ct).ConfigureAwait(false);
                break;

            case "reconnect":
                if (_credentials is null)
                {
                    EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: "Device is not paired."));
                }
                else
                {
                    await StopSessionAsync().ConfigureAwait(false);
                    StartSession(_credentials);
                    EmitStatus();
                    EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: true, Message: "Reconnecting."));
                }
                break;

            default:
                EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: $"Unknown command '{cmd.Type}'."));
                break;
        }
    }

    private async Task HandlePairAsync(UiBridgeCommand cmd, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cmd.ServerUrl) || string.IsNullOrWhiteSpace(cmd.Code))
        {
            EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: "Server URL and pairing code are required."));
            return;
        }

        var outcome = await _pairHandler(cmd.ServerUrl, cmd.Code, cmd.DeviceName, ct).ConfigureAwait(false);
        if (!outcome.Ok || outcome.Credentials is null)
        {
            EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: outcome.Error ?? "Pairing failed."));
            return;
        }

        await StopSessionAsync().ConfigureAwait(false);
        _storage.SaveCredentials(outcome.Credentials);
        if (!File.Exists(_storage.PolicyPath))
            _storage.SavePolicyConfig(_policyConfig);

        _credentials = outcome.Credentials;
        StartSession(_credentials);
        EmitStatus();
        EmitEvent(new UiBridgeEvent(
            "command_result",
            RequestId: cmd.RequestId,
            Ok: true,
            Message: $"Paired as '{outcome.Credentials.DeviceName}'."));
    }

    private async Task HandleUnpairAsync(UiBridgeCommand cmd)
    {
        await StopSessionAsync().ConfigureAwait(false);
        _cuaLeaseManager.Revoke("Device unpaired");
        _mcpLeaseManager.RevokeAll("Device unpaired");
        _credentials = null;

        if (!_storage.DeleteCredentials(out var err))
        {
            EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: err ?? "Could not delete local credentials."));
            return;
        }

        EmitStatus();
        EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: true, Message: "Unpaired local device."));
    }

    private async Task HandleUpdatePolicyAsync(UiBridgeCommand cmd, CancellationToken ct)
    {
        if (cmd.Policy is null)
        {
            EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: "Policy payload is required."));
            return;
        }

        var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var normalizedRoots = new List<string>();
        foreach (var rawRoot in cmd.Policy.AllowInRoots ?? [])
        {
            if (string.IsNullOrWhiteSpace(rawRoot)) continue;
            if (!NodePolicy.TryValidateAllowedRoot(rawRoot, homeDir, out var canonical, out var rootErr))
            {
                EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: rootErr));
                return;
            }
            if (!normalizedRoots.Contains(canonical, StringComparer.OrdinalIgnoreCase))
                normalizedRoots.Add(canonical);
        }

        var updatedConfig = new NodePolicyConfig
        {
            Profile = _policyConfig.Profile,
            Files = cmd.Policy.Files,
            Shell = cmd.Policy.Shell,
            Screen = cmd.Policy.Screen,
            Cua = cmd.Policy.Cua,
            CuaLeaseMinutes = Math.Clamp(
                cmd.Policy.CuaLeaseMinutes <= 0 ? NodeLimits.DefaultCuaLeaseMinutes : cmd.Policy.CuaLeaseMinutes,
                NodeLimits.MinCuaLeaseMinutes,
                NodeLimits.MaxCuaLeaseMinutes),
            CuaAllowedApps = [.. (cmd.Policy.CuaAllowedApps ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)],
            CuaDeniedApps = [.. (cmd.Policy.CuaDeniedApps ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)],
            CuaDriverPath = string.IsNullOrWhiteSpace(cmd.Policy.CuaDriverPath) ? null : cmd.Policy.CuaDriverPath.Trim(),
            AllowInRoots = normalizedRoots,
            ExtraDenyPaths = [.. (cmd.Policy.ExtraDenyPaths ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())],
            ExtraAskPaths = [.. (cmd.Policy.ExtraAskPaths ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())],
            AllowedEnv = [.. (cmd.Policy.AllowedEnv ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())],
            NativePrompts = cmd.Policy.NativePrompts,
            ApprovalTimeoutSeconds = Math.Clamp(
                cmd.Policy.ApprovalTimeoutSeconds <= 0 ? NodeLimits.DefaultApprovalTimeoutSeconds : cmd.Policy.ApprovalTimeoutSeconds,
                15,
                300),
            LocalMcpServers = cmd.Policy.LocalMcpServers is { Count: > 0 }
                ? cmd.Policy.LocalMcpServers
                : _policyConfig.LocalMcpServers,
            LanBridge = _policyConfig.LanBridge,
            WorkspacePosture = _policyConfig.WorkspacePosture,
            WorkspaceRoots = [.. _policyConfig.WorkspaceRoots],
            AllowGitWorktrees = _policyConfig.AllowGitWorktrees,
            AllowGitClones = _policyConfig.AllowGitClones,
            CloneOnly = _policyConfig.CloneOnly,
            AllowSshAuthSock = _policyConfig.AllowSshAuthSock,
            AcpAgents = [.. _policyConfig.AcpAgents],
        };

        await ApplyAndPublishPolicyAsync(updatedConfig, ct).ConfigureAwait(false);
        EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: true, Message: "Policy updated."));
    }

    private async Task ApplyAndPublishPolicyAsync(NodePolicyConfig updatedConfig, CancellationToken ct)
    {
        _storage.SavePolicyConfig(updatedConfig);
        _policyConfig = updatedConfig;
        var nextPolicy = _storage.LoadImmutablePolicy(out var warn);
        if (warn is not null)
            EmitLog($"WARNING: {warn}");

        _policyHolder.Update(nextPolicy);
        if (nextPolicy.CuaPosture == NodeCuaPosture.Off)
            _cuaLeaseManager.Revoke("CUA policy set to Off");

        foreach (var srv in nextPolicy.LocalMcpServers)
        {
            if (srv.Posture == NodeLocalMcpPosture.Off)
                _mcpLeaseManager.Revoke(srv.Slug, "Local MCP posture set to Off");
        }

        await _mcpManager.RefreshAsync(slug: null, ct).ConfigureAwait(false);

        SignalRNodeClient? client;
        lock (_sessionLock)
            client = _activeClient;

        if (client is not null)
        {
            try { await client.SendHelloUpdateAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) { EmitLog($"Could not push live posture update: {ex.Message}"); }
        }

        EmitPolicy();
        EmitStatus();
    }

    private async Task HandleAddMcpServerAsync(UiBridgeCommand cmd, CancellationToken ct)
    {
        LocalMcpServerConfig? candidate = null;
        if (!string.IsNullOrWhiteSpace(cmd.PresetId))
        {
            var preset = LocalMcpPresets.Find(cmd.PresetId);
            if (preset is null)
            {
                EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: $"Unknown MCP preset '{cmd.PresetId}'."));
                return;
            }
            candidate = preset.ToConfig(cmd.Slug);
            if (cmd.McpServer is not null)
            {
                if (!string.IsNullOrWhiteSpace(cmd.McpServer.Name)) candidate.Name = cmd.McpServer.Name.Trim();
                if (!string.IsNullOrWhiteSpace(cmd.McpServer.Command)) candidate.Command = cmd.McpServer.Command.Trim();
                if (cmd.McpServer.Args is { Count: > 0 }) candidate.Args = [.. cmd.McpServer.Args];
                if (!string.IsNullOrWhiteSpace(cmd.McpServer.Url)) candidate.Url = cmd.McpServer.Url.Trim();
                if (cmd.McpServer.Env is { Count: > 0 }) candidate.Env = new Dictionary<string, string>(cmd.McpServer.Env, StringComparer.Ordinal);
                candidate.Posture = cmd.McpServer.Posture;
                candidate.LeaseMinutes = cmd.McpServer.LeaseMinutes;
                candidate.VisionOnly = cmd.McpServer.VisionOnly;
            }
        }
        else if (cmd.McpServer is not null)
        {
            candidate = cmd.McpServer;
        }

        if (candidate is null || string.IsNullOrWhiteSpace(candidate.Slug))
        {
            EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: "A presetId or mcpServer with a slug is required."));
            return;
        }

        var slug = candidate.Slug.Trim().ToLowerInvariant();
        if (candidate.Transport == NodeLocalMcpTransport.Http
            && !NodePolicy.TryValidateLocalMcpHttpUrl(candidate.Url, allowLan: false, out _, out var urlErr))
        {
            EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: urlErr));
            return;
        }

        if (candidate.Transport == NodeLocalMcpTransport.Stdio && string.IsNullOrWhiteSpace(candidate.Command))
        {
            EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: $"MCP server '{slug}' requires a command."));
            return;
        }

        var nextList = _policyConfig.LocalMcpServers
            .Where(s => !string.Equals(s.Slug, slug, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (nextList.Count >= NodeLimits.MaxMcpServersPerNode)
        {
            EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: $"Maximum of {NodeLimits.MaxMcpServersPerNode} local MCP servers reached."));
            return;
        }

        candidate.Slug = slug;
        if (string.IsNullOrWhiteSpace(candidate.Name))
            candidate.Name = slug;
        nextList.Add(candidate);

        var updated = ClonePolicyConfig(_policyConfig, nextList);
        await ApplyAndPublishPolicyAsync(updated, ct).ConfigureAwait(false);
        EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: true, Slug: slug, Message: $"Added local app '{candidate.Name}'."));
    }

    private async Task HandleRemoveMcpServerAsync(UiBridgeCommand cmd, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cmd.Slug))
        {
            EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: "slug is required."));
            return;
        }

        var slug = cmd.Slug.Trim();
        var nextList = _policyConfig.LocalMcpServers
            .Where(s => !string.Equals(s.Slug, slug, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (nextList.Count == _policyConfig.LocalMcpServers.Count)
        {
            EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: $"Local MCP server '{slug}' not found."));
            return;
        }

        _mcpLeaseManager.Revoke(slug, "Removed from local MCP servers");
        var updated = ClonePolicyConfig(_policyConfig, nextList);
        await ApplyAndPublishPolicyAsync(updated, ct).ConfigureAwait(false);
        EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: true, Slug: slug, Message: $"Removed local app '{slug}'."));
    }

    private async Task HandleMcpDoctorAsync(UiBridgeCommand cmd, CancellationToken ct)
    {
        var targets = string.IsNullOrWhiteSpace(cmd.Slug)
            ? _policyHolder.Current.LocalMcpServers.ToList()
            : _policyHolder.Current.LocalMcpServers
                .Where(s => string.Equals(s.Slug, cmd.Slug.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();

        if (targets.Count == 0)
        {
            EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: "No matching local MCP server configured."));
            return;
        }

        var allOk = true;
        var messages = new List<string>();
        foreach (var srv in targets)
        {
            var report = await NodeMcpDoctor.RunAsync(srv, _mcpManager, ct).ConfigureAwait(false);
            if (!report.Healthy)
                allOk = false;
            messages.Add(report.Message);
            EmitEvent(new UiBridgeEvent(
                "mcp_doctor",
                RequestId: cmd.RequestId,
                Ok: report.Healthy,
                Slug: report.Slug,
                Message: report.Message,
                DoctorChecks: report.Checks,
                DoctorTools: report.DiscoveredTools));
        }

        EmitStatus();
        EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: allOk, Message: string.Join(" | ", messages)));
    }

    private void HandleRevokeMcpLease(UiBridgeCommand cmd)
    {
        var count = string.IsNullOrWhiteSpace(cmd.Slug)
            ? _mcpLeaseManager.RevokeAll("Revoked from Meshstead Node UI")
            : (_mcpLeaseManager.Revoke(cmd.Slug.Trim(), "Revoked from Meshstead Node UI") ? 1 : 0);
        EmitStatus();
        EmitEvent(new UiBridgeEvent(
            "command_result",
            RequestId: cmd.RequestId,
            Ok: true,
            Slug: cmd.Slug,
            Message: count > 0 ? "Local MCP lease revoked." : "No active local MCP lease."));
    }

    private async Task HandleRefreshMcpToolsAsync(UiBridgeCommand cmd, CancellationToken ct)
    {
        await _mcpManager.RefreshAsync(cmd.Slug, ct).ConfigureAwait(false);
        SignalRNodeClient? client;
        lock (_sessionLock)
            client = _activeClient;
        if (client is not null)
        {
            try { await client.SendHelloUpdateAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) { EmitLog($"Could not push live MCP tool refresh: {ex.Message}"); }
        }
        EmitStatus();
        EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: true, Slug: cmd.Slug, Message: "Local MCP tools refreshed."));
    }

    private static NodePolicyConfig ClonePolicyConfig(NodePolicyConfig src, List<LocalMcpServerConfig> mcpServers) => new()
    {
        Profile = src.Profile,
        Files = src.Files,
        Shell = src.Shell,
        Screen = src.Screen,
        Cua = src.Cua,
        CuaLeaseMinutes = src.CuaLeaseMinutes,
        CuaAllowedApps = [.. src.CuaAllowedApps],
        CuaDeniedApps = [.. src.CuaDeniedApps],
        CuaDriverPath = src.CuaDriverPath,
        AllowInRoots = [.. src.AllowInRoots],
        ExtraDenyPaths = [.. src.ExtraDenyPaths],
        ExtraAskPaths = [.. src.ExtraAskPaths],
        AllowedEnv = [.. src.AllowedEnv],
        NativePrompts = src.NativePrompts,
        ApprovalTimeoutSeconds = src.ApprovalTimeoutSeconds,
        LocalMcpServers = mcpServers,
        LanBridge = src.LanBridge,
        WorkspacePosture = src.WorkspacePosture,
        WorkspaceRoots = [.. src.WorkspaceRoots],
        AllowGitWorktrees = src.AllowGitWorktrees,
        AllowGitClones = src.AllowGitClones,
        CloneOnly = src.CloneOnly,
        AllowSshAuthSock = src.AllowSshAuthSock,
        AcpAgents = [.. src.AcpAgents],
    };

    private void HandleDecide(UiBridgeCommand cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.ApprovalId) || cmd.Decision is not { } decision)
        {
            EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: false, Message: "approvalId and decision are required."));
            return;
        }

        var ok = _approvals.TryResolve(cmd.ApprovalId.Trim(), decision, cmd.LeaseMinutes);
        EmitEvent(new UiBridgeEvent(
            "command_result",
            RequestId: cmd.RequestId,
            Ok: ok,
            Message: ok ? "Decision recorded." : $"No pending approval '{cmd.ApprovalId}'."));
    }

    private void StartSession(NodeCredentials credentials)
    {
        var cts = new CancellationTokenSource();
        Action<NodeApprovalPrompt> emitPrompt = prompt =>
        {
            EmitEvent(new UiBridgeEvent("approval_requested", Approval: prompt));
            EmitStatus();
        };

        var workspaceExecutor = new NodeWorkspaceExecutor(
            _policyHolder,
            ownToken: credentials.Token,
            clock: _clock);
        var acpRunner = new NodeAcpRunner(
            _policyHolder,
            workspaceExecutor: workspaceExecutor,
            approvals: _approvals,
            deviceName: credentials.DeviceName,
            ownToken: credentials.Token,
            onLocalPrompt: emitPrompt,
            clock: _clock);

        var executor = new NodeFileToolExecutor(
            _policyHolder,
            _approvals,
            credentials.DeviceName,
            credentials.Token,
            onLocalPrompt: emitPrompt,
            cuaLeaseManager: _cuaLeaseManager,
            cuaDriver: _cuaDriver,
            mcpLeaseManager: _mcpLeaseManager,
            mcpManager: _mcpManager);

        Task loopTask;
        if (_connectLoopOverride is not null)
        {
            loopTask = Task.Run(() => _connectLoopOverride(
                credentials,
                _policyHolder,
                executor,
                _cuaLeaseManager,
                EmitStatus,
                client =>
                {
                    lock (_sessionLock)
                        _activeClient = client;
                },
                cts.Token));
        }
        else
        {
            var client = new SignalRNodeClient(
                credentials,
                _policyHolder,
                executor,
                log: EmitLog,
                clock: _clock,
                cuaLeaseManager: _cuaLeaseManager,
                onStateChanged: EmitStatus,
                mcpLeaseManager: _mcpLeaseManager,
                mcpManager: _mcpManager,
                workspaceExecutor: workspaceExecutor,
                acpRunner: acpRunner);
            lock (_sessionLock)
                _activeClient = client;
            loopTask = Task.Run(() => client.RunForeverAsync(cts.Token));
        }

        lock (_sessionLock)
        {
            _workspaceExecutor = workspaceExecutor;
            _acpRunner = acpRunner;
            _sessionCts = cts;
            _sessionTask = loopTask;
        }
    }

    private async Task StopSessionAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        NodeAcpRunner? acpRunner;
        NodeWorkspaceExecutor? workspaceExecutor;
        lock (_sessionLock)
        {
            cts = _sessionCts;
            task = _sessionTask;
            acpRunner = _acpRunner;
            workspaceExecutor = _workspaceExecutor;
            _sessionCts = null;
            _sessionTask = null;
            _activeClient = null;
            _acpRunner = null;
            _workspaceExecutor = null;
        }

        acpRunner?.CancelAll();

        if (cts is not null)
        {
            try { await cts.CancelAsync().ConfigureAwait(false); } catch { }
            cts.Dispose();
        }

        if (task is not null)
        {
            try { await task.ConfigureAwait(false); } catch { }
        }

        if (acpRunner is not null)
        {
            try { await acpRunner.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (workspaceExecutor is not null)
        {
            try { await workspaceExecutor.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    private void EmitStatus()
    {
        SignalRNodeClient? client;
        lock (_sessionLock)
            client = _activeClient;

        NodeDaemonStatus status;
        if (_credentials is null)
        {
            status = new NodeDaemonStatus(
                Connected: false,
                ServerUrl: null,
                DeviceId: null,
                DeviceName: null,
                State: "unpaired",
                Posture: _policyHolder.Current.ToPosture(),
                PendingApprovals: _approvals.PendingCount,
                ConnectedSince: null,
                LastError: null,
                CuaLeaseExpiresAt: null,
                McpLeaseExpiries: _mcpLeaseManager.GetActiveExpiries(),
                Profile: _policyHolder.Current.Profile);
        }
        else if (client is not null)
        {
            status = client.GetStatus(_approvals.PendingCount);
        }
        else
        {
            status = new NodeDaemonStatus(
                Connected: false,
                ServerUrl: _credentials.ServerUrl,
                DeviceId: _credentials.DeviceId,
                DeviceName: _credentials.DeviceName,
                State: "connecting",
                Posture: _policyHolder.Current.ToPosture(),
                PendingApprovals: _approvals.PendingCount,
                ConnectedSince: null,
                LastError: null,
                CuaLeaseExpiresAt: _cuaLeaseManager.TryGetActive(out var exp) ? exp : null,
                McpLeaseExpiries: _mcpLeaseManager.GetActiveExpiries(),
                Profile: _policyHolder.Current.Profile);
        }

        var driverPath = CuaDriverMcpClient.DiscoverDriverPath(_policyHolder.Current.CuaDriverPath);
        EmitEvent(new UiBridgeEvent(
            "status",
            Status: status,
            Version: SignalRNodeClient.ClientVersion,
            TokenStorage: _credentials?.TokenStorage ?? _storage.LastTokenStorage,
            CuaDriverInstalled: driverPath is not null,
            CuaDriverPath: driverPath,
            McpServers: _mcpManager.GetAdvertisedServers()));
    }

    private void EmitPolicy() =>
        EmitEvent(new UiBridgeEvent("policy", Policy: _policyConfig));

    private void EmitLog(string message) =>
        EmitEvent(new UiBridgeEvent("log", Message: message));

    private void EmitEvent(UiBridgeEvent ev)
    {
        var json = JsonSerializer.Serialize(ev, NodeProtocolJsonContext.Default.UiBridgeEvent);
        lock (_writeLock)
        {
            _output.WriteLine(json);
            _output.Flush();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopSessionAsync().ConfigureAwait(false);
        await _mcpManager.DisposeAsync().ConfigureAwait(false);
        if (_ownsCuaDriver)
            await _cuaDriver.DisposeAsync().ConfigureAwait(false);
    }
}
