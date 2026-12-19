using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

public readonly record struct NodeApprovalOutcome(NodeApprovalDecision Decision, int? LeaseMinutes = null, bool TimedOut = false);

public interface ILocalApprovalBroker
{
    Task<NodeApprovalDecision> RequestApprovalAsync(
        string callKey,
        string tool,
        string summary,
        string? path,
        string? detail,
        string? agentName,
        TimeSpan timeout,
        Func<NodeApprovalPrompt, Task>? onPrompted,
        CancellationToken ct);
}

/// <summary>
/// In-memory local approval queue for <c>meshstead-node run</c>, addressable from
/// <c>meshstead-node approve</c>, <c>meshstead-node status</c> over an owner-only Unix domain socket,
/// and optional zero-dependency native OS approval dialogs (<see cref="NativePromptLauncher"/>).
/// </summary>
public sealed class LocalApprovalQueue(
    TimeProvider? clock = null,
    Func<NodeApprovalPrompt, CancellationToken, Task<NodeApprovalDecision?>>? nativePromptHandler = null,
    Action<string, NodeApprovalDecision>? onResolved = null) : ILocalApprovalBroker
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Func<NodeApprovalPrompt, CancellationToken, Task<NodeApprovalDecision?>>? _nativePromptHandler = nativePromptHandler;
    private readonly Action<string, NodeApprovalDecision>? _onResolved = onResolved;

    private sealed class PendingEntry(
        NodeApprovalPrompt prompt,
        TaskCompletionSource<NodeApprovalOutcome> tcs,
        CancellationTokenSource promptCts)
    {
        public NodeApprovalPrompt Prompt { get; } = prompt;
        public TaskCompletionSource<NodeApprovalOutcome> Tcs { get; } = tcs;
        public CancellationTokenSource PromptCts { get; } = promptCts;
        public int Resolved;
    }

    private readonly ConcurrentDictionary<string, PendingEntry> _pending = new(StringComparer.Ordinal);

    public int PendingCount => _pending.Count;

    public IReadOnlyList<NodeApprovalPrompt> ListPending() =>
        _pending.Values
            .Where(e => Volatile.Read(ref e.Resolved) == 0)
            .Select(e => e.Prompt)
            .OrderBy(p => p.CreatedAt)
            .ToList();

    public bool TryResolve(string approvalId, NodeApprovalDecision decision, int? leaseMinutes = null)
    {
        if (!_pending.TryGetValue(approvalId, out var entry))
            return false;
        if (Interlocked.Exchange(ref entry.Resolved, 1) != 0)
            return false;
        _pending.TryRemove(approvalId, out _);
        try { entry.PromptCts.Cancel(); } catch { }
        var set = entry.Tcs.TrySetResult(new NodeApprovalOutcome(decision, leaseMinutes));
        if (set)
            _onResolved?.Invoke(approvalId, decision);
        return set;
    }

    public bool TryResolveNext(NodeApprovalDecision decision, out string? resolvedId)
    {
        resolvedId = null;
        var next = ListPending().FirstOrDefault();
        if (next is null) return false;
        if (!TryResolve(next.ApprovalId, decision)) return false;
        resolvedId = next.ApprovalId;
        return true;
    }

    public async Task<NodeApprovalDecision> RequestApprovalAsync(
        string callKey,
        string tool,
        string summary,
        string? path,
        string? detail,
        string? agentName,
        TimeSpan timeout,
        Func<NodeApprovalPrompt, Task>? onPrompted,
        CancellationToken ct)
    {
        var outcome = await RequestApprovalWithOutcomeAsync(
            callKey, tool, summary, path, detail, agentName, timeout, onPrompted, ct).ConfigureAwait(false);
        return outcome.Decision;
    }

    public async Task<NodeApprovalOutcome> RequestApprovalWithOutcomeAsync(
        string callKey,
        string tool,
        string summary,
        string? path,
        string? detail,
        string? agentName,
        TimeSpan timeout,
        Func<NodeApprovalPrompt, Task>? onPrompted,
        CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var id = Guid.NewGuid().ToString("N")[..8];
        var prompt = new NodeApprovalPrompt(id, callKey, tool, summary, path, detail, agentName, now, now + timeout);
        var tcs = new TaskCompletionSource<NodeApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeoutCts = new CancellationTokenSource(timeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var entry = new PendingEntry(prompt, tcs, linked);
        _pending[id] = entry;

        if (onPrompted is not null)
            await onPrompted(prompt).ConfigureAwait(false);

        if (_nativePromptHandler is not null && Volatile.Read(ref entry.Resolved) == 0)
        {
            var promptToken = linked.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    var nativeDecision = await _nativePromptHandler(prompt, promptToken).ConfigureAwait(false);
                    if (nativeDecision is { } decided)
                        TryResolve(id, decided);
                }
                catch
                {
                    // Native prompt failures fall back cleanly to foreground `meshstead-node approve`.
                }
            }, CancellationToken.None);
        }

        using var reg = linked.Token.Register(() =>
        {
            if (Interlocked.Exchange(ref entry.Resolved, 1) == 0)
            {
                _pending.TryRemove(id, out _);
                if (ct.IsCancellationRequested)
                {
                    if (tcs.TrySetCanceled(ct))
                        _onResolved?.Invoke(id, NodeApprovalDecision.Deny);
                }
                else
                {
                    if (tcs.TrySetResult(new NodeApprovalOutcome(NodeApprovalDecision.Deny, TimedOut: true)))
                        _onResolved?.Invoke(id, NodeApprovalDecision.Deny);
                }
            }
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            try { linked.Cancel(); } catch { }
            _pending.TryRemove(id, out _);
        }
    }
}

/// <summary>
/// Owner-only Unix domain socket IPC server (<c>0600</c>) enabling <c>meshstead-node status</c>
/// and <c>meshstead-node approve</c> to interact with a running <c>meshstead-node run</c> process.
/// </summary>
public sealed class LocalControlServer : IAsyncDisposable
{
    private readonly string _socketPath;
    private readonly Func<NodeDaemonStatus> _getStatus;
    private readonly LocalApprovalQueue _approvals;
    private readonly NodeCuaLeaseManager? _cuaLeaseManager;
    private readonly NodeMcpLeaseManager? _mcpLeaseManager;
    private Socket? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public LocalControlServer(
        string socketPath,
        Func<NodeDaemonStatus> getStatus,
        LocalApprovalQueue approvals,
        NodeCuaLeaseManager? cuaLeaseManager = null,
        NodeMcpLeaseManager? mcpLeaseManager = null)
    {
        _socketPath = socketPath;
        _getStatus = getStatus;
        _approvals = approvals;
        _cuaLeaseManager = cuaLeaseManager;
        _mcpLeaseManager = mcpLeaseManager;
    }

    public void Start()
    {
        if (File.Exists(_socketPath))
        {
            try { File.Delete(_socketPath); } catch { }
        }

        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _listener.Listen(8);

        _cts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                await using var stream = new NetworkStream(client, ownsSocket: false);
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line)) return;

                var cmd = JsonSerializer.Deserialize(line, NodeProtocolJsonContext.Default.NodeControlCommand);
                var reply = Dispatch(cmd);
                var replyJson = JsonSerializer.Serialize(reply, NodeProtocolJsonContext.Default.NodeControlReply);
                await writer.WriteLineAsync(replyJson.AsMemory(), ct).ConfigureAwait(false);
            }
            catch
            {
                // Ignore malformed or disconnected local IPC peer.
            }
        }
    }

    private NodeControlReply Dispatch(NodeControlCommand? cmd)
    {
        if (cmd is null)
            return new NodeControlReply(false, "Invalid control command.");

        return cmd.Action switch
        {
            "status" => new NodeControlReply(true, Status: _getStatus(), PendingApprovals: _approvals.ListPending()),
            "list-approvals" => new NodeControlReply(true, PendingApprovals: _approvals.ListPending()),
            "decide" => Decide(cmd),
            "revoke-cua" => RevokeCua(),
            "revoke-mcp" => RevokeMcp(cmd.ApprovalId),
            _ => new NodeControlReply(false, $"Unknown action '{cmd.Action}'."),
        };
    }

    private NodeControlReply RevokeCua()
    {
        if (_cuaLeaseManager is null)
            return new NodeControlReply(true, "No active CUA desktop control lease.");

        var revoked = _cuaLeaseManager.Revoke("Revoked locally via meshstead-node cua revoke");
        return new NodeControlReply(
            true,
            revoked ? "Active CUA desktop control lease revoked." : "No active CUA desktop control lease.");
    }

    private NodeControlReply RevokeMcp(string? slug)
    {
        if (_mcpLeaseManager is null)
            return new NodeControlReply(true, "No active local MCP leases.");

        if (string.IsNullOrWhiteSpace(slug))
        {
            var count = _mcpLeaseManager.RevokeAll("Revoked locally via meshstead-node mcp revoke");
            return new NodeControlReply(true, count > 0 ? $"Revoked {count} local MCP lease(s)." : "No active local MCP leases.");
        }

        var revoked = _mcpLeaseManager.Revoke(slug.Trim(), "Revoked locally via meshstead-node mcp revoke");
        return new NodeControlReply(
            true,
            revoked ? $"Active MCP lease for '{slug.Trim()}' revoked." : $"No active MCP lease for '{slug.Trim()}'.");
    }

    private NodeControlReply Decide(NodeControlCommand cmd)
    {
        var decision = cmd.Decision ?? NodeApprovalDecision.AllowOnce;
        if (string.IsNullOrWhiteSpace(cmd.ApprovalId))
        {
            return _approvals.TryResolveNext(decision, out var id)
                ? new NodeControlReply(true, $"Approval {id}: {decision}.")
                : new NodeControlReply(false, "No pending approvals.");
        }

        return _approvals.TryResolve(cmd.ApprovalId, decision)
            ? new NodeControlReply(true, $"Approval {cmd.ApprovalId}: {decision}.")
            : new NodeControlReply(false, $"No pending approval with id '{cmd.ApprovalId}'.");
    }

    public static async Task<NodeControlReply?> SendCommandAsync(string socketPath, NodeControlCommand cmd, CancellationToken ct = default)
    {
        if (!File.Exists(socketPath))
            return null;

        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct).ConfigureAwait(false);
            await using var stream = new NetworkStream(socket, ownsSocket: false);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);

            var line = JsonSerializer.Serialize(cmd, NodeProtocolJsonContext.Default.NodeControlCommand);
            await writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            var replyLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(replyLine)) return null;
            return JsonSerializer.Deserialize(replyLine, NodeProtocolJsonContext.Default.NodeControlReply);
        }
        catch
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts is not null)
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _cts.Dispose();
        }
        try { _listener?.Dispose(); } catch { }
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }
        try { if (File.Exists(_socketPath)) File.Delete(_socketPath); } catch { }
    }
}
