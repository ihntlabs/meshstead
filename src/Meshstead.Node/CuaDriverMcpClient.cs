using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Meshstead.NodeProtocol;

namespace Meshstead.Node;

/// <summary>
/// Injectable line-oriented stdio transport for <see cref="CuaDriverMcpClient"/> so unit tests can
/// drive deterministic JSON-RPC 2.0 MCP exchanges without spawning a real <c>cua-driver</c> binary.
/// </summary>
public interface ICuaDriverTransport : IAsyncDisposable
{
    bool IsRunning { get; }
    string? BinaryPath { get; }
    Task EnsureStartedAsync(CancellationToken ct);
    Task WriteLineAsync(string jsonLine, CancellationToken ct);
    Task<string?> ReadLineAsync(CancellationToken ct);
    void KillAndReset();
}

/// <summary>Thrown when the <c>cua-driver</c> binary cannot be discovered or started.</summary>
public sealed class CuaDriverUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>Outcome of a single <c>tools/call</c> invocation against <c>cua-driver mcp</c>.</summary>
public sealed record CuaMcpCallResult(
    bool Ok,
    string Text,
    byte[]? ImageBytes = null,
    string? ImageMediaType = null,
    NodeToolErrorCode ErrorCode = NodeToolErrorCode.None,
    string? ErrorMessage = null);

/// <summary>Diagnostic report returned by <see cref="CuaDriverMcpClient.RunDoctorAsync"/> for <c>meshstead-node cua doctor</c>.</summary>
public sealed record CuaDoctorReport(
    bool Healthy,
    string? DriverPath,
    IReadOnlyList<string> DiscoveredTools,
    string Message);

/// <summary>
/// Production <see cref="ICuaDriverTransport"/> spawning <c>cua-driver mcp</c> over stdin/stdout pipes,
/// stripping hard-blocked secrets from the child environment and killing the entire process tree on reset.
/// </summary>
public sealed class ProcessCuaDriverTransport(
    Func<string?> resolveBinaryPath,
    Action<string>? log = null) : ICuaDriverTransport
{
    private readonly Lock _procLock = new();
    private readonly Queue<string> _recentStderr = new();
    private Process? _process;
    private string? _binaryPath;

    public bool IsRunning
    {
        get
        {
            lock (_procLock)
                return _process is { HasExited: false };
        }
    }

    public string? BinaryPath
    {
        get
        {
            lock (_procLock)
                return _binaryPath;
        }
    }

    public Task EnsureStartedAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        lock (_procLock)
        {
            if (_process is { HasExited: false })
                return Task.CompletedTask;

            CleanupProcessLocked();

            var bin = resolveBinaryPath();
            if (string.IsNullOrWhiteSpace(bin))
            {
                throw new CuaDriverUnavailableException(
                    "cua-driver binary not found. Install it from https://cua.ai/driver/install.sh (macOS/Linux) or https://cua.ai/driver/install.ps1 (Windows), or set cuaDriverPath in policy.json.");
            }

            var psi = new ProcessStartInfo
            {
                FileName = bin,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("mcp");
            NodeEnvironmentFilter.StripHardBlocked(psi.Environment);

            var proc = new Process { StartInfo = psi };
            try
            {
                if (!proc.Start())
                {
                    proc.Dispose();
                    throw new CuaDriverUnavailableException($"Failed to start '{bin} mcp'.");
                }
            }
            catch (CuaDriverUnavailableException)
            {
                throw;
            }
            catch (Exception ex)
            {
                proc.Dispose();
                throw new CuaDriverUnavailableException($"Could not start '{bin} mcp': {ex.Message}", ex);
            }

            _process = proc;
            _binaryPath = bin;
            _recentStderr.Clear();

            // Drain stderr asynchronously so the child never blocks on a full stderr pipe.
            var stderrReader = proc.StandardError;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (await stderrReader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        lock (_procLock)
                        {
                            if (_recentStderr.Count >= 10)
                                _recentStderr.Dequeue();
                            _recentStderr.Enqueue(line);
                        }
                    }
                }
                catch
                {
                    // Process exited or stream closed.
                }
            }, CancellationToken.None);

            log?.Invoke($"Started cua-driver MCP process: {bin} mcp (pid {proc.Id})");
            return Task.CompletedTask;
        }
    }

    public async Task WriteLineAsync(string jsonLine, CancellationToken ct)
    {
        StreamWriter? stdin;
        lock (_procLock)
            stdin = _process is { HasExited: false } ? _process.StandardInput : null;

        if (stdin is null)
            throw new IOException("cua-driver MCP process is not running.");

        await stdin.WriteLineAsync(jsonLine.AsMemory(), ct).ConfigureAwait(false);
        await stdin.FlushAsync(ct).ConfigureAwait(false);
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        StreamReader? stdout;
        lock (_procLock)
            stdout = _process?.StandardOutput;

        if (stdout is null)
            return null;

        return await stdout.ReadLineAsync(ct).ConfigureAwait(false);
    }

    public string GetRecentStderrSummary()
    {
        lock (_procLock)
            return _recentStderr.Count == 0 ? "" : string.Join(" | ", _recentStderr);
    }

    public void KillAndReset()
    {
        lock (_procLock)
            CleanupProcessLocked();
    }

    public ValueTask DisposeAsync()
    {
        KillAndReset();
        return ValueTask.CompletedTask;
    }

    private void CleanupProcessLocked()
    {
        var proc = _process;
        _process = null;
        if (proc is null) return;

        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }

        try { proc.Dispose(); } catch { }
    }
}

/// <summary>
/// Zero-dependency, NativeAOT JSON-RPC 2.0 stdio MCP client wrapping <c>cua-driver mcp</c>.
/// Performs lazy <c>initialize</c> + <c>notifications/initialized</c> + <c>tools/list</c>, caches
/// upstream tool names, enforces a strict per-call timeout (<see cref="NodeLimits.CuaCallTimeoutSeconds"/>),
/// resets hung/broken subprocesses cleanly, and validates returned PNG images.
/// </summary>
public sealed class CuaDriverMcpClient : IAsyncDisposable
{
    public const string McpProtocolVersion = "2024-11-05";

    private readonly ICuaDriverTransport _transport;
    private readonly TimeSpan _callTimeout;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _callLock = new(1, 1);

    private bool _initialized;
    private int _nextId;
    private List<string> _discoveredTools = [];
    private Dictionary<string, HashSet<string>> _toolSchemaProperties = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, HashSet<string>> _toolRequiredProperties = new(StringComparer.OrdinalIgnoreCase);

    public CuaDriverMcpClient(
        NodePolicy policy,
        ICuaDriverTransport? transport = null,
        TimeSpan? callTimeout = null,
        TimeProvider? clock = null,
        Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _transport = transport ?? new ProcessCuaDriverTransport(() => DiscoverDriverPath(policy.CuaDriverPath), log);
        _callTimeout = callTimeout ?? TimeSpan.FromSeconds(NodeLimits.CuaCallTimeoutSeconds);
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Returns true when <paramref name="canonicalToolName"/> is already initialized and its cached inputSchema marks <paramref name="propertyName"/> as required.</summary>
    public bool ToolRequiresProperty(string canonicalToolName, string propertyName)
    {
        if (!_initialized || string.IsNullOrWhiteSpace(propertyName))
            return false;

        var resolved = ResolveToolName(canonicalToolName);
        return _toolRequiredProperties.TryGetValue(resolved, out var req) && req.Contains(propertyName);
    }

    /// <summary>Ensures the MCP session is initialized and returns true when <paramref name="canonicalToolName"/> (or a known alias) is advertised.</summary>
    public async Task<bool> SupportsToolAsync(string canonicalToolName, CancellationToken ct)
    {
        await _callLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeoutCts = new CancellationTokenSource(_callTimeout, _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            await EnsureInitializedLockedAsync(linked.Token).ConfigureAwait(false);
            if (!_initialized)
                return false;

            var candidates = canonicalToolName switch
            {
                "list_windows" => new[] { "list_windows", "windows_list", "get_windows" },
                "get_window_state" or "capture" => ["get_window_state", "capture_window", "capture", "window_state"],
                _ => [canonicalToolName],
            };
            return candidates.Any(c => _discoveredTools.Any(d => string.Equals(d, c, StringComparison.OrdinalIgnoreCase)));
        }
        catch
        {
            return false;
        }
        finally
        {
            _callLock.Release();
        }
    }

    /// <summary>
    /// Discovers the <c>cua-driver</c> binary in strict priority order:
    /// <c>policy.CuaDriverPath</c>, else <c>PATH</c>, else <c>~/.local/bin</c>, <c>~/.cua/bin</c>,
    /// and <c>%LOCALAPPDATA%\cua\bin</c>.
    /// </summary>
    public static string? DiscoverDriverPath(string? configuredPath)
    {
        var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");

        return DiscoverDriverPath(
            configuredPath,
            isWindows: OperatingSystem.IsWindows(),
            pathEnv: Environment.GetEnvironmentVariable("PATH"),
            homeDir: homeDir,
            localAppData: localAppData,
            fileExists: File.Exists);
    }

    internal static string? DiscoverDriverPath(
        string? configuredPath,
        bool isWindows,
        string? pathEnv,
        string? homeDir,
        string? localAppData,
        Func<string, bool> fileExists)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var trimmed = configuredPath.Trim();
            if ((trimmed == "~" || trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
                && !string.IsNullOrWhiteSpace(homeDir))
            {
                trimmed = trimmed.Length == 1 ? homeDir : Path.Combine(homeDir, trimmed[2..]);
            }
            return fileExists(trimmed) ? trimmed : null;
        }

        string[] binaryNames = isWindows ? ["cua-driver.exe", "cua-driver"] : ["cua-driver"];

        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            var sep = isWindows ? ';' : Path.PathSeparator;
            foreach (var rawDir in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries))
            {
                var dir = rawDir.Trim().Trim('"');
                if (string.IsNullOrEmpty(dir)) continue;
                foreach (var name in binaryNames)
                {
                    var candidate = Path.Combine(dir, name);
                    if (fileExists(candidate))
                        return candidate;
                }
            }
        }

        var fallbackDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(homeDir))
        {
            fallbackDirs.Add(Path.Combine(homeDir, ".local", "bin"));
            fallbackDirs.Add(Path.Combine(homeDir, ".cua", "bin"));
        }

        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            fallbackDirs.Add(Path.Combine(localAppData, "Programs", "Cua", "cua-driver", "bin"));
            fallbackDirs.Add(Path.Combine(localAppData, "cua", "bin"));
        }

        foreach (var dir in fallbackDirs)
        {
            foreach (var name in binaryNames)
            {
                var candidate = Path.Combine(dir, name);
                if (fileExists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves a canonical Meshstead CUA tool name against the upstream tool list cached from
    /// <c>tools/list</c> (handling <c>type_text</c>/<c>type</c>, <c>press_key</c>/<c>key</c>, etc.).
    /// </summary>
    public string ResolveToolName(string canonicalName)
    {
        var candidates = canonicalName.ToLowerInvariant() switch
        {
            "list_windows" => new[] { "list_windows", "windows_list", "get_windows" },
            "get_window_state" or "capture" => ["get_window_state", "capture_window", "capture", "window_state"],
            "click" => ["click", "left_click"],
            "double_click" => ["double_click"],
            "right_click" => ["right_click"],
            "type" or "type_text" => ["type_text", "type"],
            "press_key" or "key" => ["press_key", "key"],
            "hotkey" => ["hotkey", "key_combo"],
            "scroll" => ["scroll"],
            _ => [canonicalName],
        };

        foreach (var candidate in candidates)
        {
            foreach (var discovered in _discoveredTools)
            {
                if (string.Equals(discovered, candidate, StringComparison.OrdinalIgnoreCase))
                    return discovered;
            }
        }

        return candidates[0];
    }

    /// <summary>Executes an MCP <c>tools/call</c> request against <c>cua-driver</c> with strict timeout and reset semantics.</summary>
    public async Task<CuaMcpCallResult> CallToolAsync(string canonicalToolName, JsonElement arguments, CancellationToken ct)
    {
        await _callLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeoutCts = new CancellationTokenSource(_callTimeout, _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            try
            {
                await EnsureInitializedLockedAsync(linked.Token).ConfigureAwait(false);

                var resolvedName = ResolveToolName(canonicalToolName);
                var adaptedArgs = AdaptArgumentsLocked(resolvedName, arguments);
                var reqId = ++_nextId;
                var req = new McpToolCallRequest(
                    "2.0",
                    reqId,
                    "tools/call",
                    new McpToolCallParams(resolvedName, adaptedArgs));
                var reqJson = JsonSerializer.Serialize(req, NodeProtocolJsonContext.Default.McpToolCallRequest);

                await _transport.WriteLineAsync(reqJson, linked.Token).ConfigureAwait(false);
                var resp = await ReadResponseLockedAsync(reqId, linked.Token).ConfigureAwait(false);

                if (resp.Error is { } err)
                {
                    return new CuaMcpCallResult(
                        Ok: false,
                        Text: "",
                        ErrorCode: NodeToolErrorCode.ProcessFailed,
                        ErrorMessage: $"cua-driver error ({err.Code}): {err.Message}");
                }

                if (resp.Result is not { } resultElem)
                {
                    return new CuaMcpCallResult(Ok: true, Text: "");
                }

                var parsed = JsonSerializer.Deserialize(resultElem, NodeProtocolJsonContext.Default.McpToolCallResult);
                if (parsed is null)
                    return new CuaMcpCallResult(Ok: true, Text: resultElem.GetRawText());

                return ParseToolCallResult(parsed);
            }
            catch (CuaDriverUnavailableException ex)
            {
                ResetLocked();
                return new CuaMcpCallResult(
                    Ok: false,
                    Text: "",
                    ErrorCode: NodeToolErrorCode.DriverUnavailable,
                    ErrorMessage: ex.Message);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                ResetLocked();
                return new CuaMcpCallResult(
                    Ok: false,
                    Text: "",
                    ErrorCode: NodeToolErrorCode.TimedOut,
                    ErrorMessage: string.Create(
                        CultureInfo.InvariantCulture,
                        $"cua-driver call '{canonicalToolName}' timed out after {(int)Math.Ceiling(_callTimeout.TotalSeconds)} seconds; driver process was restarted."));
            }
            catch (OperationCanceledException)
            {
                ResetLocked();
                throw;
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or JsonException or InvalidOperationException)
            {
                var stderrDetail = _transport is ProcessCuaDriverTransport pt ? pt.GetRecentStderrSummary() : "";
                ResetLocked();
                var suffix = string.IsNullOrWhiteSpace(stderrDetail) ? "" : $" ({stderrDetail})";
                return new CuaMcpCallResult(
                    Ok: false,
                    Text: "",
                    ErrorCode: NodeToolErrorCode.ProcessFailed,
                    ErrorMessage: $"cua-driver communication failed: {ex.Message}{suffix}");
            }
        }
        finally
        {
            _callLock.Release();
        }
    }

    /// <summary>Probes <c>cua-driver mcp</c> (<c>initialize</c> + <c>tools/list</c>) for <c>meshstead-node cua doctor</c>.</summary>
    public async Task<CuaDoctorReport> RunDoctorAsync(CancellationToken ct)
    {
        await _callLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeoutCts = new CancellationTokenSource(_callTimeout, _clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            try
            {
                await EnsureInitializedLockedAsync(linked.Token).ConfigureAwait(false);
                var tools = _discoveredTools.ToList();
                var path = _transport.BinaryPath;
                return new CuaDoctorReport(
                    Healthy: true,
                    DriverPath: path,
                    DiscoveredTools: tools,
                    Message: $"cua-driver MCP responded cleanly ({tools.Count} tool(s) discovered).");
            }
            catch (CuaDriverUnavailableException ex)
            {
                ResetLocked();
                return new CuaDoctorReport(false, null, [], ex.Message);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                var path = _transport.BinaryPath;
                ResetLocked();
                return new CuaDoctorReport(
                    false,
                    path,
                    [],
                    $"cua-driver MCP handshake timed out after {(int)Math.Ceiling(_callTimeout.TotalSeconds)}s.");
            }
            catch (Exception ex)
            {
                var path = _transport.BinaryPath;
                var stderrDetail = _transport is ProcessCuaDriverTransport pt ? pt.GetRecentStderrSummary() : "";
                ResetLocked();
                var suffix = string.IsNullOrWhiteSpace(stderrDetail) ? "" : $" ({stderrDetail})";
                return new CuaDoctorReport(false, path, [], $"cua-driver probe failed: {ex.Message}{suffix}");
            }
        }
        finally
        {
            _callLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _callLock.WaitAsync().ConfigureAwait(false);
        try
        {
            ResetLocked();
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _callLock.Release();
            _callLock.Dispose();
        }
    }

    private async Task EnsureInitializedLockedAsync(CancellationToken ct)
    {
        if (_initialized && _transport.IsRunning)
            return;

        if (!_transport.IsRunning)
        {
            _initialized = false;
            _discoveredTools = [];
        }

        await _transport.EnsureStartedAsync(ct).ConfigureAwait(false);

        // 1. initialize
        var initId = ++_nextId;
        var initReq = new McpInitializeRequest(
            "2.0",
            initId,
            "initialize",
            new McpInitializeParams(
                McpProtocolVersion,
                new McpClientCapabilities(),
                new McpClientInfo("meshstead-node", SignalRNodeClient.ClientVersion)));
        var initJson = JsonSerializer.Serialize(initReq, NodeProtocolJsonContext.Default.McpInitializeRequest);
        await _transport.WriteLineAsync(initJson, ct).ConfigureAwait(false);
        var initResp = await ReadResponseLockedAsync(initId, ct).ConfigureAwait(false);
        if (initResp.Error is { } initErr)
            throw new InvalidOperationException($"MCP initialize failed ({initErr.Code}): {initErr.Message}");

        // 2. notifications/initialized
        var notif = new McpNotification("2.0", "notifications/initialized");
        var notifJson = JsonSerializer.Serialize(notif, NodeProtocolJsonContext.Default.McpNotification);
        await _transport.WriteLineAsync(notifJson, ct).ConfigureAwait(false);

        // 3. tools/list
        var listId = ++_nextId;
        var listReq = new McpSimpleRequest("2.0", listId, "tools/list");
        var listJson = JsonSerializer.Serialize(listReq, NodeProtocolJsonContext.Default.McpSimpleRequest);
        await _transport.WriteLineAsync(listJson, ct).ConfigureAwait(false);
        var listResp = await ReadResponseLockedAsync(listId, ct).ConfigureAwait(false);
        if (listResp.Error is { } listErr)
            throw new InvalidOperationException($"MCP tools/list failed ({listErr.Code}): {listErr.Message}");

        var tools = new List<string>();
        var schemaProps = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var schemaRequired = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        if (listResp.Result is { } listResultElem)
        {
            var parsed = JsonSerializer.Deserialize(listResultElem, NodeProtocolJsonContext.Default.McpToolsListResult);
            if (parsed?.Tools is { Count: > 0 })
            {
                foreach (var tool in parsed.Tools)
                {
                    if (string.IsNullOrWhiteSpace(tool.Name)) continue;
                    var toolName = tool.Name.Trim();
                    tools.Add(toolName);
                    if (tool.InputSchema is { ValueKind: JsonValueKind.Object } schema)
                    {
                        if (schema.TryGetProperty("properties", out var propsObj) && propsObj.ValueKind == JsonValueKind.Object)
                        {
                            var propSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var p in propsObj.EnumerateObject())
                                propSet.Add(p.Name);
                            schemaProps[toolName] = propSet;
                        }
                        if (schema.TryGetProperty("required", out var reqArr) && reqArr.ValueKind == JsonValueKind.Array)
                        {
                            var reqSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var r in reqArr.EnumerateArray())
                            {
                                if (r.ValueKind == JsonValueKind.String && r.GetString() is { Length: > 0 } reqName)
                                    reqSet.Add(reqName);
                            }
                            schemaRequired[toolName] = reqSet;
                        }
                    }
                }
            }
        }

        _discoveredTools = tools;
        _toolSchemaProperties = schemaProps;
        _toolRequiredProperties = schemaRequired;
        _initialized = true;
    }

    private async Task<McpJsonRpcResponse> ReadResponseLockedAsync(int expectedId, CancellationToken ct)
    {
        // Guard against runaway notification floods with a generous per-call read limit.
        for (var i = 0; i < 256; i++)
        {
            var line = await _transport.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
                throw new EndOfStreamException("cua-driver MCP stdout closed unexpectedly (broken pipe).");

            if (string.IsNullOrWhiteSpace(line))
                continue;

            McpJsonRpcResponse? msg;
            try
            {
                msg = JsonSerializer.Deserialize(line, NodeProtocolJsonContext.Default.McpJsonRpcResponse);
            }
            catch (JsonException)
            {
                // Ignore non-JSON log noise if a driver ever emits stray lines on stdout.
                continue;
            }

            if (msg is null)
                continue;

            // Skip unsolicited JSON-RPC notifications (no id) or responses for other ids.
            if (msg.Id is null || msg.Id != expectedId)
                continue;

            return msg;
        }

        throw new InvalidOperationException("cua-driver emitted too many frames without responding to the JSON-RPC request.");
    }

    private static CuaMcpCallResult ParseToolCallResult(McpToolCallResult result)
    {
        var textParts = new List<string>();
        byte[]? imageBytes = null;
        string? imageMediaType = null;

        if (result.Content is { Count: > 0 })
        {
            foreach (var item in result.Content)
            {
                if (item is null) continue;
                var type = item.Type?.Trim().ToLowerInvariant();
                if (type == "text" && item.Text is not null)
                {
                    textParts.Add(item.Text);
                }
                else if (type == "image" && !string.IsNullOrWhiteSpace(item.Data) && imageBytes is null)
                {
                    var b64 = item.Data.Trim();
                    var maxB64Len = ((NodeLimits.MaxScreenshotBytes + 2) / 3) * 4 + 64;
                    if (b64.Length > maxB64Len)
                    {
                        return new CuaMcpCallResult(
                            Ok: false,
                            Text: "",
                            ErrorCode: NodeToolErrorCode.TooLarge,
                            ErrorMessage: string.Create(
                                CultureInfo.InvariantCulture,
                                $"CUA capture image exceeds the {NodeLimits.MaxScreenshotBytes} byte limit."));
                    }

                    byte[] decoded;
                    try
                    {
                        decoded = Convert.FromBase64String(b64);
                    }
                    catch (FormatException)
                    {
                        return new CuaMcpCallResult(
                            Ok: false,
                            Text: "",
                            ErrorCode: NodeToolErrorCode.BinaryFile,
                            ErrorMessage: "cua-driver returned invalid Base64 image data.");
                    }

                    if (decoded.Length > NodeLimits.MaxScreenshotBytes)
                    {
                        return new CuaMcpCallResult(
                            Ok: false,
                            Text: "",
                            ErrorCode: NodeToolErrorCode.TooLarge,
                            ErrorMessage: string.Create(
                                CultureInfo.InvariantCulture,
                                $"CUA capture image ({decoded.Length} bytes) exceeds the {NodeLimits.MaxScreenshotBytes} byte limit."));
                    }

                    if (!NodeScreenshotRunner.HasValidPngSignature(decoded))
                    {
                        return new CuaMcpCallResult(
                            Ok: false,
                            Text: "",
                            ErrorCode: NodeToolErrorCode.BinaryFile,
                            ErrorMessage: "cua-driver image payload did not contain a valid PNG signature.");
                    }

                    imageBytes = decoded;
                    imageMediaType = "image/png";
                }
            }
        }

        var combinedText = string.Join("\n", textParts);
        if (result.IsError == true)
        {
            return new CuaMcpCallResult(
                Ok: false,
                Text: "",
                ErrorCode: NodeToolErrorCode.ProcessFailed,
                ErrorMessage: string.IsNullOrWhiteSpace(combinedText) ? "cua-driver reported tool failure." : combinedText);
        }

        return new CuaMcpCallResult(
            Ok: true,
            Text: combinedText,
            ImageBytes: imageBytes,
            ImageMediaType: imageMediaType);
    }

    private JsonElement AdaptArgumentsLocked(string resolvedToolName, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object
            || !_toolSchemaProperties.TryGetValue(resolvedToolName, out var allowedProps)
            || allowedProps.Count == 0)
        {
            return arguments;
        }

        var wrapWindowTarget = allowedProps.Contains("target")
            && !allowedProps.Contains("window_id")
            && !arguments.TryGetProperty("target", out _);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();

            if (wrapWindowTarget)
            {
                var hasPid = arguments.TryGetProperty("pid", out var pidEl) && pidEl.ValueKind == JsonValueKind.Number;
                var hasWin = arguments.TryGetProperty("window_id", out var winEl) && winEl.ValueKind != JsonValueKind.Null;
                if (hasPid || hasWin)
                {
                    writer.WritePropertyName("target");
                    writer.WriteStartObject();
                    writer.WriteString("kind", "window");
                    if (hasPid)
                    {
                        writer.WritePropertyName("pid");
                        pidEl.WriteTo(writer);
                    }
                    if (hasWin)
                    {
                        writer.WritePropertyName("window_id");
                        winEl.WriteTo(writer);
                    }
                    writer.WriteEndObject();
                }
                else if (_toolRequiredProperties.TryGetValue(resolvedToolName, out var req) && req.Contains("target"))
                {
                    writer.WritePropertyName("target");
                    writer.WriteStartObject();
                    writer.WriteString("kind", "desktop");
                    writer.WriteString("display_id", "primary");
                    writer.WriteEndObject();
                }
            }

            foreach (var prop in arguments.EnumerateObject())
            {
                if (wrapWindowTarget && (string.Equals(prop.Name, "pid", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "window_id", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!allowedProps.Contains(prop.Name))
                    continue;

                writer.WritePropertyName(prop.Name);
                prop.Value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    private void ResetLocked()
    {
        _initialized = false;
        _discoveredTools = [];
        _toolSchemaProperties = new(StringComparer.OrdinalIgnoreCase);
        _toolRequiredProperties = new(StringComparer.OrdinalIgnoreCase);
        _transport.KillAndReset();
    }
}
