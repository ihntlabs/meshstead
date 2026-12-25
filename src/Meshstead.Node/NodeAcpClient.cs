using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>Parsed ACP <c>session/update</c> payload.</summary>
public sealed record AcpSessionUpdate(
    string Kind,
    string? Text = null,
    string? ToolCallId = null,
    string? ToolTitle = null,
    string? ToolStatus = null,
    IReadOnlyList<NodeAcpPlanItem>? Plan = null);

/// <summary>Parsed ACP <c>session/request_permission</c> request.</summary>
public sealed record AcpPermissionRequest(
    string PermissionId,
    string ToolTitle,
    string Kind,
    IReadOnlyList<NodeAcpPermissionOption> Options);

/// <summary>Ephemeral HTTP MCP server descriptor passed into ACP <c>session/new</c> and <c>session/load</c>.</summary>
public sealed record AcpMcpServerDescriptor(
    string Name,
    string Url,
    string BearerToken);

/// <summary>Outcome of an ACP <c>session/prompt</c> call.</summary>
public sealed record AcpPromptResult(
    string StopReason,
    string? ErrorMessage = null);

/// <summary>Diagnostic report returned by <c>meshstead-node agent doctor</c>.</summary>
public sealed record NodeAcpDoctorReport(
    string Slug,
    string Preset,
    bool Healthy,
    string Message,
    string? ResolvedExecutable = null,
    string? AgentName = null,
    bool SupportsLoadSession = false);

/// <summary>
/// Pure <c>System.Text.Json</c> (zero reflection, NativeAOT-clean) newline-delimited JSON-RPC 2.0
/// client speaking the Agent Client Protocol (ACP) over <c>stdio</c> inside a <see cref="NodeProcessGroup"/>.
/// </summary>
public sealed class NodeAcpClient : IAsyncDisposable
{
    private const int ProtocolVersion = 1;
    private const int MaxStderrBytes = 8 * 1024;
    private static readonly TimeSpan CancelGracePeriod = TimeSpan.FromSeconds(3);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly NodeProcessGroup _group;
    private readonly StreamWriter _stdin;
    private readonly StreamReader _stdout;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement?>> _pendingResponses = new();
    private readonly Lock _stderrLock = new();
    private readonly StringBuilder _stderr = new();
    private readonly string? _ownToken;
    private volatile string? _turnSecret;
    private readonly CancellationTokenSource _readerCts = new();
    private readonly Task _stdoutTask;
    private readonly Task _stderrTask;

    private int _nextId;
    private volatile bool _supportsLoadSession;
    private volatile string? _agentName;
    private volatile bool _disposed;
    private sealed record ActivePromptHandlers(
        Func<AcpSessionUpdate, Task> OnUpdate,
        Func<AcpPermissionRequest, CancellationToken, Task<string?>> OnPermissionRequest,
        CancellationToken Ct);

    private volatile ActivePromptHandlers? _activeHandlers;

    private NodeAcpClient(NodeProcessGroup group, string? ownToken)
    {
        _group = group;
        _ownToken = ownToken;
        _stdin = new StreamWriter(group.Process.StandardInput.BaseStream, Utf8NoBom, bufferSize: 4096, leaveOpen: true)
        {
            NewLine = "\n",
            AutoFlush = true,
        };
        _stdout = new StreamReader(group.Process.StandardOutput.BaseStream, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
        _stdoutTask = Task.Run(() => ReadStdoutLoopAsync(_readerCts.Token));
        _stderrTask = Task.Run(() => DrainStderrLoopAsync(group.Process.StandardError, _readerCts.Token));
    }

    public int ProcessId => _group.ProcessId;
    public bool SupportsLoadSession => _supportsLoadSession;
    public string? AgentName => _agentName;

    /// <summary>Registers a per-turn secret (e.g. ephemeral loopback MCP bearer token) to scrub from diagnostics/errors.</summary>
    public void SetTurnSecret(string? secret) => _turnSecret = secret;

    public string GetRecentStderrSummary()
    {
        lock (_stderrLock)
        {
            if (_stderr.Length == 0) return "";
            var raw = _stderr.ToString().Trim();
            return NodeSecretScrubber.Scrub(raw, _ownToken, _turnSecret);
        }
    }

    /// <summary>
    /// Spawns an ACP agent process inside a <see cref="NodeProcessGroup"/> after verifying
    /// <paramref name="workingDirectory"/> is not inside <c>~/.config/meshstead-node</c> (or <c>policy.ConfigDir</c>)
    /// and filtering the environment via <see cref="NodeEnvironmentFilter.BuildFromCurrentProcessForPosture"/>.
    /// </summary>
    public static NodeAcpClient Start(
        string executable,
        IReadOnlyList<string> args,
        string workingDirectory,
        NodePolicy policy,
        string? ownToken = null,
        IReadOnlyDictionary<string, string>? environmentOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(policy);

        var canonicalCwd = NodePolicy.CanonicalizePath(workingDirectory, policy.HomeDir);
        if (policy.IsPathInNodeConfigDir(canonicalCwd))
        {
            throw new UnauthorizedAccessException(
                "ACP agents can never run inside the meshstead-node config directory.");
        }

        if (!Directory.Exists(canonicalCwd))
            throw new DirectoryNotFoundException($"ACP working directory does not exist: '{canonicalCwd}'.");

        var env = environmentOverride is not null
            ? new Dictionary<string, string>(environmentOverride, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : NodeEnvironmentFilter.BuildFromCurrentProcessForPosture(
                policy.WorkspacePosture,
                policy.AllowSshAuthSock,
                policy.AllowedEnv);

        // Belt-and-suspenders: guarantee MESHSTEAD_NODE_* is never present even if a test passed an override.
        var blocked = env.Keys.Where(NodeEnvironmentFilter.IsHardBlocked).ToList();
        foreach (var key in blocked)
            env.Remove(key);

        var group = NodeProcessGroup.StartExecutable(executable, args, canonicalCwd, env, keepStdinOpen: true);
        return new NodeAcpClient(group, ownToken);
    }

    /// <summary>Performs ACP <c>initialize</c> handshake (protocolVersion 1, fs/terminal disabled).</summary>
    public async Task InitializeAsync(CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var json = BuildJsonRpcRequest(id, "initialize", w =>
        {
            w.WriteNumber("protocolVersion", ProtocolVersion);
            w.WritePropertyName("clientCapabilities");
            w.WriteStartObject();
            w.WritePropertyName("fs");
            w.WriteStartObject();
            w.WriteBoolean("readTextFile", false);
            w.WriteBoolean("writeTextFile", false);
            w.WriteEndObject();
            w.WriteBoolean("terminal", false);
            w.WriteEndObject();
            w.WritePropertyName("clientInfo");
            w.WriteStartObject();
            w.WriteString("name", "meshstead-node");
            w.WriteString("version", SignalRNodeClient.ClientVersion);
            w.WriteEndObject();
        });

        var result = await SendRequestAsync(id, json, ct).ConfigureAwait(false);
        if (result is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("agentCapabilities", out var caps) && caps.ValueKind == JsonValueKind.Object
                && caps.TryGetProperty("loadSession", out var loadSession) && loadSession.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _supportsLoadSession = loadSession.GetBoolean();
            }

            if (obj.TryGetProperty("agentInfo", out var info) && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
            {
                _agentName = nameEl.GetString();
            }
        }
    }

    /// <summary>
    /// Attempts ACP <c>session/load</c>. Returns <c>false</c> on JSON-RPC error or unsupported capability
    /// so the caller can cleanly fall back to <see cref="NewSessionAsync"/>.
    /// </summary>
    public async Task<bool> TryLoadSessionAsync(
        string sessionId,
        string cwd,
        CancellationToken ct,
        IReadOnlyList<AcpMcpServerDescriptor>? mcpServers = null)
    {
        if (!_supportsLoadSession || string.IsNullOrWhiteSpace(sessionId))
            return false;

        var id = Interlocked.Increment(ref _nextId);
        var json = BuildJsonRpcRequest(id, "session/load", w =>
        {
            w.WriteString("sessionId", sessionId);
            w.WriteString("cwd", cwd);
            WriteMcpServers(w, mcpServers);
        });

        try
        {
            await SendRequestAsync(id, json, ct).ConfigureAwait(false);
            return true;
        }
        catch (AcpJsonRpcException)
        {
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Creates a fresh ACP session (<c>session/new</c>) and returns its <c>sessionId</c>.</summary>
    public async Task<string> NewSessionAsync(
        string cwd,
        CancellationToken ct,
        IReadOnlyList<AcpMcpServerDescriptor>? mcpServers = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var json = BuildJsonRpcRequest(id, "session/new", w =>
        {
            w.WriteString("cwd", cwd);
            WriteMcpServers(w, mcpServers);
        });

        var result = await SendRequestAsync(id, json, ct).ConfigureAwait(false);
        if (result is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty("sessionId", out var sidEl)
            && sidEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(sidEl.GetString()))
        {
            return sidEl.GetString()!;
        }

        throw new InvalidOperationException("ACP agent did not return a valid sessionId from session/new.");
    }

    private static void WriteMcpServers(Utf8JsonWriter w, IReadOnlyList<AcpMcpServerDescriptor>? mcpServers)
    {
        w.WritePropertyName("mcpServers");
        w.WriteStartArray();
        if (mcpServers is { Count: > 0 })
        {
            foreach (var server in mcpServers)
            {
                w.WriteStartObject();
                w.WriteString("name", server.Name);
                w.WriteString("type", "http");
                w.WriteString("url", server.Url);
                w.WritePropertyName("headers");
                w.WriteStartArray();
                w.WriteStartObject();
                w.WriteString("name", "Authorization");
                w.WriteString("value", "Bearer " + server.BearerToken);
                w.WriteEndObject();
                w.WriteEndArray();
                w.WriteEndObject();
            }
        }
        w.WriteEndArray();
    }

    /// <summary>
    /// Runs ACP <c>session/prompt</c>, multiplexing incoming <c>session/update</c> notifications and
    /// <c>session/request_permission</c> requests until the prompt response returns.
    /// On cancellation, sends <c>session/cancel</c>, waits up to 3 seconds grace, and kills the process group.
    /// </summary>
    public async Task<AcpPromptResult> PromptAsync(
        string sessionId,
        string promptText,
        Func<AcpSessionUpdate, Task> onUpdate,
        Func<AcpPermissionRequest, CancellationToken, Task<string?>> onPermissionRequest,
        CancellationToken ct)
    {
        _activeHandlers = new ActivePromptHandlers(onUpdate, onPermissionRequest, ct);

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingResponses[id] = tcs;

        try
        {
            var json = BuildJsonRpcRequest(id, "session/prompt", w =>
            {
                w.WriteString("sessionId", sessionId);
                w.WritePropertyName("prompt");
                w.WriteStartArray();
                w.WriteStartObject();
                w.WriteString("type", "text");
                w.WriteString("text", promptText);
                w.WriteEndObject();
                w.WriteEndArray();
            });

            await WriteLineAsync(json, ct).ConfigureAwait(false);

            JsonElement? result;
            try
            {
                result = await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await SendCancelAndKillAsync(sessionId, tcs).ConfigureAwait(false);
                throw;
            }

            var stopReason = "end_turn";
            if (result is { ValueKind: JsonValueKind.Object } obj
                && obj.TryGetProperty("stopReason", out var srEl)
                && srEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(srEl.GetString()))
            {
                stopReason = srEl.GetString()!;
            }

            return new AcpPromptResult(stopReason);
        }
        finally
        {
            _pendingResponses.TryRemove(id, out _);
            _activeHandlers = null;
        }
    }

    /// <summary>Sends best-effort ACP <c>session/cancel</c> notification.</summary>
    public async Task SendSessionCancelAsync(string sessionId, CancellationToken ct = default)
    {
        var json = BuildJsonRpcNotification("session/cancel", w =>
        {
            w.WriteString("sessionId", sessionId);
        });
        try
        {
            await WriteLineAsync(json, ct).ConfigureAwait(false);
        }
        catch
        {
            // Process may already have exited.
        }
    }

    private async Task SendCancelAndKillAsync(string sessionId, TaskCompletionSource<JsonElement?> promptTcs)
    {
        using var graceCts = new CancellationTokenSource(CancelGracePeriod);
        try
        {
            await SendSessionCancelAsync(sessionId, graceCts.Token).ConfigureAwait(false);
            await promptTcs.Task.WaitAsync(graceCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Grace expired or process errored — tear down entire process group.
        }
        finally
        {
            _group.Kill();
        }
    }

    public void Kill() => _group.Kill();

    private async Task<JsonElement?> SendRequestAsync(int id, string json, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingResponses[id] = tcs;
        try
        {
            await WriteLineAsync(json, ct).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _pendingResponses.TryRemove(id, out _);
        }
    }

    private async Task WriteLineAsync(string json, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stdin.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
            await _stdin.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await _stdout.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    // Ignore non-JSON log noise emitted on stdout.
                    continue;
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        continue;

                    var hasMethod = root.TryGetProperty("method", out var methodEl) && methodEl.ValueKind == JsonValueKind.String;
                    var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind is JsonValueKind.Number or JsonValueKind.String;

                    if (hasMethod && hasId)
                    {
                        // Server -> Client JSON-RPC request (e.g. session/request_permission).
                        var method = methodEl.GetString()!;
                        var rawId = idEl.GetRawText();
                        var paramsClone = root.TryGetProperty("params", out var paramsEl) ? paramsEl.Clone() : (JsonElement?)null;
                        _ = Task.Run(() => HandleServerRequestAsync(rawId, method, paramsClone), CancellationToken.None);
                    }
                    else if (hasMethod)
                    {
                        // Notification (e.g. session/update).
                        var method = methodEl.GetString()!;
                        if (string.Equals(method, "session/update", StringComparison.Ordinal)
                            && root.TryGetProperty("params", out var paramsEl))
                        {
                            var update = ParseSessionUpdate(paramsEl);
                            var handler = _activeHandlers?.OnUpdate;
                            if (update is not null && handler is not null)
                            {
                                try { await handler(update).ConfigureAwait(false); }
                                catch { /* Keep reading stdout even if observer throws. */ }
                            }
                        }
                    }
                    else if (hasId && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var respId))
                    {
                        if (_pendingResponses.TryRemove(respId, out var tcs))
                        {
                            if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
                            {
                                var code = errEl.TryGetProperty("code", out var cEl) && cEl.TryGetInt32(out var c) ? c : -32000;
                                var msg = errEl.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String
                                    ? mEl.GetString() ?? "ACP error"
                                    : "ACP error";
                                tcs.TrySetException(new AcpJsonRpcException(code, NodeSecretScrubber.Scrub(msg, _ownToken, _turnSecret)));
                            }
                            else if (root.TryGetProperty("result", out var resEl))
                            {
                                tcs.TrySetResult(resEl.Clone());
                            }
                            else
                            {
                                tcs.TrySetResult(null);
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal dispose.
        }
        catch (Exception ex)
        {
            FailAllPending(new IOException($"ACP stdout reader failed: {ex.Message}", ex));
            return;
        }

        var stderrSummary = GetRecentStderrSummary();
        var suffix = string.IsNullOrWhiteSpace(stderrSummary) ? "" : $" ({stderrSummary})";
        FailAllPending(new EndOfStreamException($"ACP agent stdout closed unexpectedly{suffix}."));
    }

    private async Task HandleServerRequestAsync(string rawIdJson, string method, JsonElement? paramsEl)
    {
        if (!string.Equals(method, "session/request_permission", StringComparison.Ordinal))
        {
            var errJson = BuildJsonRpcError(rawIdJson, -32601, $"Unsupported ACP client method '{method}'.");
            try { await WriteLineAsync(errJson, CancellationToken.None).ConfigureAwait(false); } catch { }
            return;
        }

        var req = paramsEl is { ValueKind: JsonValueKind.Object } obj ? ParsePermissionRequest(obj) : null;
        if (req is null)
        {
            var errJson = BuildJsonRpcError(rawIdJson, -32602, "Invalid session/request_permission params.");
            try { await WriteLineAsync(errJson, CancellationToken.None).ConfigureAwait(false); } catch { }
            return;
        }

        string? selectedOptionId = null;
        var active = _activeHandlers;
        if (active is not null)
        {
            try
            {
                selectedOptionId = await active.OnPermissionRequest(req, active.Ct).ConfigureAwait(false);
            }
            catch
            {
                selectedOptionId = null;
            }
        }

        var responseJson = BuildJsonRpcResult(rawIdJson, w =>
        {
            w.WritePropertyName("outcome");
            w.WriteStartObject();
            if (!string.IsNullOrWhiteSpace(selectedOptionId))
            {
                w.WriteString("outcome", "selected");
                w.WriteString("optionId", selectedOptionId);
            }
            else
            {
                w.WriteString("outcome", "cancelled");
            }
            w.WriteEndObject();
        });

        try
        {
            await WriteLineAsync(responseJson, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Agent process may already have exited.
        }
    }

    private async Task DrainStderrLoopAsync(StreamReader reader, CancellationToken ct)
    {
        var buf = new char[1024];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var n = await reader.ReadAsync(buf.AsMemory(), ct).ConfigureAwait(false);
                if (n == 0) break;
                lock (_stderrLock)
                {
                    _stderr.Append(buf, 0, n);
                    if (_stderr.Length > MaxStderrBytes)
                        _stderr.Remove(0, _stderr.Length - MaxStderrBytes);
                }
            }
        }
        catch
        {
            // Ignore stream close on teardown.
        }
    }

    private void FailAllPending(Exception ex)
    {
        foreach (var kv in _pendingResponses)
        {
            if (_pendingResponses.TryRemove(kv.Key, out var tcs))
                tcs.TrySetException(ex);
        }
    }

    internal static AcpSessionUpdate? ParseSessionUpdate(JsonElement paramsEl)
    {
        if (paramsEl.ValueKind != JsonValueKind.Object)
            return null;

        if (!paramsEl.TryGetProperty("update", out var updateEl) || updateEl.ValueKind != JsonValueKind.Object)
            return null;

        var sessionUpdate = updateEl.TryGetProperty("sessionUpdate", out var suEl) && suEl.ValueKind == JsonValueKind.String
            ? suEl.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(sessionUpdate))
            return null;

        switch (sessionUpdate)
        {
            case "agent_message_chunk":
            {
                var text = ExtractContentText(updateEl);
                return text is null ? null : new AcpSessionUpdate(NodeAcpEventKinds.TextDelta, Text: text);
            }
            case "agent_thought_chunk":
            {
                var text = ExtractContentText(updateEl);
                return text is null ? null : new AcpSessionUpdate(NodeAcpEventKinds.ThoughtDelta, Text: text);
            }
            case "plan":
            {
                var items = new List<NodeAcpPlanItem>();
                if (updateEl.TryGetProperty("entries", out var entriesEl) && entriesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in entriesEl.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.Object) continue;
                        var content = entry.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String
                            ? cEl.GetString() ?? ""
                            : "";
                        var status = entry.TryGetProperty("status", out var sEl) && sEl.ValueKind == JsonValueKind.String
                            ? sEl.GetString() ?? "pending"
                            : "pending";
                        items.Add(new NodeAcpPlanItem(content, NormalizePlanStatus(status)));
                    }
                }
                return new AcpSessionUpdate(NodeAcpEventKinds.Plan, Plan: items);
            }
            case "tool_call":
            {
                var callId = GetString(updateEl, "toolCallId") ?? "";
                var title = GetString(updateEl, "title") ?? GetString(updateEl, "kind") ?? "tool";
                var status = GetString(updateEl, "status") ?? "pending";
                return new AcpSessionUpdate(NodeAcpEventKinds.ToolStarted, ToolCallId: callId, ToolTitle: title, ToolStatus: status);
            }
            case "tool_call_update":
            {
                var callId = GetString(updateEl, "toolCallId") ?? "";
                var title = GetString(updateEl, "title");
                var status = GetString(updateEl, "status") ?? "in_progress";
                return new AcpSessionUpdate(NodeAcpEventKinds.ToolUpdated, ToolCallId: callId, ToolTitle: title, ToolStatus: status);
            }
            default:
                return null;
        }
    }

    internal static AcpPermissionRequest? ParsePermissionRequest(JsonElement paramsEl)
    {
        var permissionId = $"perm-{Guid.NewGuid():N}"[..17];
        var toolTitle = "Agent action";
        var kind = "execute";

        if (paramsEl.TryGetProperty("toolCall", out var tcEl) && tcEl.ValueKind == JsonValueKind.Object)
        {
            toolTitle = GetString(tcEl, "title") ?? GetString(tcEl, "name") ?? toolTitle;
            kind = GetString(tcEl, "kind") ?? kind;
        }
        else
        {
            toolTitle = GetString(paramsEl, "title") ?? toolTitle;
            kind = GetString(paramsEl, "kind") ?? kind;
        }

        var options = new List<NodeAcpPermissionOption>();
        if (paramsEl.TryGetProperty("options", out var optsEl) && optsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var opt in optsEl.EnumerateArray())
            {
                if (opt.ValueKind != JsonValueKind.Object) continue;
                var optId = GetString(opt, "optionId");
                if (string.IsNullOrWhiteSpace(optId)) continue;
                var optName = GetString(opt, "name") ?? optId;
                var optKind = GetString(opt, "kind") ?? "allow_once";
                options.Add(new NodeAcpPermissionOption(optId, optName, optKind));
            }
        }

        return new AcpPermissionRequest(permissionId, toolTitle, kind, options);
    }

    private static string? ExtractContentText(JsonElement updateEl)
    {
        if (!updateEl.TryGetProperty("content", out var contentEl))
            return null;

        if (contentEl.ValueKind == JsonValueKind.Object)
            return GetString(contentEl, "text");

        if (contentEl.ValueKind == JsonValueKind.String)
            return contentEl.GetString();

        return null;
    }

    private static string NormalizePlanStatus(string status) => status.Trim().ToLowerInvariant() switch
    {
        "completed" or "done" => "completed",
        "in_progress" or "active" => "in_progress",
        _ => "pending",
    };

    private static string? GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static string BuildJsonRpcRequest(int id, string method, Action<Utf8JsonWriter> writeParams)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteNumber("id", id);
            w.WriteString("method", method);
            w.WritePropertyName("params");
            w.WriteStartObject();
            writeParams(w);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Utf8NoBom.GetString(buffer.WrittenSpan);
    }

    private static string BuildJsonRpcNotification(string method, Action<Utf8JsonWriter> writeParams)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteString("method", method);
            w.WritePropertyName("params");
            w.WriteStartObject();
            writeParams(w);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Utf8NoBom.GetString(buffer.WrittenSpan);
    }

    private static string BuildJsonRpcResult(string rawIdJson, Action<Utf8JsonWriter> writeResult)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            w.WriteRawValue(rawIdJson, skipInputValidation: true);
            w.WritePropertyName("result");
            w.WriteStartObject();
            writeResult(w);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Utf8NoBom.GetString(buffer.WrittenSpan);
    }

    private static string BuildJsonRpcError(string rawIdJson, int code, string message)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            w.WriteRawValue(rawIdJson, skipInputValidation: true);
            w.WritePropertyName("error");
            w.WriteStartObject();
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Utf8NoBom.GetString(buffer.WrittenSpan);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try { await _readerCts.CancelAsync().ConfigureAwait(false); } catch { }
        _group.Kill();

        try { _stdin.Dispose(); } catch { }
        try { _stdout.Dispose(); } catch { }

        try { await Task.WhenAll(_stdoutTask, _stderrTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }

        _group.Dispose();
        _readerCts.Dispose();
        _writeLock.Dispose();
    }
}

/// <summary>Represents a JSON-RPC 2.0 error returned by an ACP agent.</summary>
public sealed class AcpJsonRpcException(int code, string message) : Exception($"ACP JSON-RPC error {code}: {message}")
{
    public int Code { get; } = code;
}

/// <summary>Diagnostic probe verifying an ACP agent binary and its 5-second <c>initialize</c> handshake.</summary>
public static class NodeAcpDoctor
{
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(5);

    public static async Task<NodeAcpDoctorReport> RunAsync(
        LocalAcpAgentConfig config,
        NodePolicy policy,
        TimeSpan? handshakeTimeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(policy);

        if (!NodeAcpPresets.TryResolveCommand(config, out var command, out var args, out var resolveErr))
            return new NodeAcpDoctorReport(config.Slug, config.Preset, false, resolveErr ?? "Invalid ACP agent config.");

        var exe = NodeMcpDoctor.FindExecutableOnPath(command);
        if (exe is null)
            return new NodeAcpDoctorReport(config.Slug, config.Preset, false, $"Executable '{command}' was not found on PATH.");

        var cwd = ResolveDoctorCwd(config, policy);
        var timeout = handshakeTimeout ?? DefaultHandshakeTimeout;
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        try
        {
            await using var client = NodeAcpClient.Start(exe, args, cwd, policy);
            await client.InitializeAsync(linked.Token).ConfigureAwait(false);
            var label = string.IsNullOrWhiteSpace(client.AgentName) ? config.DisplayName : client.AgentName;
            return new NodeAcpDoctorReport(
                config.Slug,
                config.Preset,
                Healthy: true,
                Message: $"Handshake OK ({label}, loadSession={client.SupportsLoadSession}).",
                ResolvedExecutable: exe,
                AgentName: client.AgentName,
                SupportsLoadSession: client.SupportsLoadSession);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return new NodeAcpDoctorReport(
                config.Slug,
                config.Preset,
                Healthy: false,
                Message: $"Timed out after {timeout.TotalSeconds:0.#}s waiting for ACP initialize response.",
                ResolvedExecutable: exe);
        }
        catch (Exception ex)
        {
            return new NodeAcpDoctorReport(
                config.Slug,
                config.Preset,
                Healthy: false,
                Message: NodeSecretScrubber.Scrub($"ACP initialize failed: {ex.Message}"),
                ResolvedExecutable: exe);
        }
    }

    private static string ResolveDoctorCwd(LocalAcpAgentConfig config, NodePolicy policy)
    {
        if (!string.IsNullOrWhiteSpace(config.DefaultRootAlias)
            && policy.TryResolveWorkspaceRoot(config.DefaultRootAlias, out var rootPath, out _, out _)
            && !policy.IsPathInNodeConfigDir(rootPath))
        {
            return rootPath;
        }

        var cacheDir = NodeAcpRunner.GetDefaultWorkspaceDir(policy, config.Slug);
        Directory.CreateDirectory(cacheDir);
        return cacheDir;
    }
}
