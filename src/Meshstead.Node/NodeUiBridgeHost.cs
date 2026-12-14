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
    private readonly LocalApprovalQueue _approvals;
    private readonly CuaDriverMcpClient _cuaDriver;
    private readonly bool _ownsCuaDriver;

    private NodePolicyConfig _policyConfig;
    private NodeCredentials? _credentials;
    private SignalRNodeClient? _activeClient;
    private CancellationTokenSource? _sessionCts;
    private Task? _sessionTask;

    public NodeUiBridgeHost(
        NodeStorage storage,
        TextReader? input = null,
        TextWriter? output = null,
        Func<string, string, string?, CancellationToken, Task<NodePairClient.ExchangeOutcome>>? pairHandler = null,
        BridgeConnectLoop? connectLoopOverride = null,
        CuaDriverMcpClient? cuaDriverOverride = null,
        TimeProvider? clock = null)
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
    public NodePolicyHolder PolicyHolder => _policyHolder;

    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        _credentials = _storage.LoadCredentials(out var credErr);
        if (credErr is not null)
            EmitLog($"Credentials error: {credErr}");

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
        };

        _storage.SavePolicyConfig(updatedConfig);
        _policyConfig = updatedConfig;
        var nextPolicy = _storage.LoadImmutablePolicy(out var warn);
        if (warn is not null)
            EmitLog($"WARNING: {warn}");

        _policyHolder.Update(nextPolicy);
        if (nextPolicy.CuaPosture == NodeCuaPosture.Off)
            _cuaLeaseManager.Revoke("CUA policy set to Off");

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
        EmitEvent(new UiBridgeEvent("command_result", RequestId: cmd.RequestId, Ok: true, Message: "Policy updated."));
    }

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
        var executor = new NodeFileToolExecutor(
            _policyHolder,
            _approvals,
            credentials.DeviceName,
            credentials.Token,
            onLocalPrompt: prompt =>
            {
                EmitEvent(new UiBridgeEvent("approval_requested", Approval: prompt));
                EmitStatus();
            },
            cuaLeaseManager: _cuaLeaseManager,
            cuaDriver: _cuaDriver);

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
                onStateChanged: EmitStatus);
            lock (_sessionLock)
                _activeClient = client;
            loopTask = Task.Run(() => client.RunForeverAsync(cts.Token));
        }

        lock (_sessionLock)
        {
            _sessionCts = cts;
            _sessionTask = loopTask;
        }
    }

    private async Task StopSessionAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_sessionLock)
        {
            cts = _sessionCts;
            task = _sessionTask;
            _sessionCts = null;
            _sessionTask = null;
            _activeClient = null;
        }

        if (cts is not null)
        {
            try { await cts.CancelAsync().ConfigureAwait(false); } catch { }
            cts.Dispose();
        }

        if (task is not null)
        {
            try { await task.ConfigureAwait(false); } catch { }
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
                CuaLeaseExpiresAt: null);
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
                CuaLeaseExpiresAt: _cuaLeaseManager.TryGetActive(out var exp) ? exp : null);
        }

        var driverPath = CuaDriverMcpClient.DiscoverDriverPath(_policyHolder.Current.CuaDriverPath);
        EmitEvent(new UiBridgeEvent(
            "status",
            Status: status,
            Version: SignalRNodeClient.ClientVersion,
            TokenStorage: _credentials?.TokenStorage ?? _storage.LastTokenStorage,
            CuaDriverInstalled: driverPath is not null,
            CuaDriverPath: driverPath));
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
        if (_ownsCuaDriver)
            await _cuaDriver.DisposeAsync().ConfigureAwait(false);
    }
}
