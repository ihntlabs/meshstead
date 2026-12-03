using System.Text.Json;
using Meshstead.Mcp;
using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools.Mcp;

/// <summary>Executes MCP stdio servers inside an isolated per-org sandbox microVM via <see cref="ISandboxClient"/>.</summary>
public interface IMcpStdioClient
{
    Task<McpSyncResult> DiscoverToolsAsync(
        OrgId org,
        string slug,
        string command,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> env,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? plainEnv = null);

    Task<McpCallResult> CallToolAsync(
        OrgId org,
        RoomId? room,
        McpServer server,
        IReadOnlyDictionary<string, string> env,
        string remoteToolName,
        string argumentsJson,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? plainEnv = null);
}

public sealed class McpStdioClient(ISandboxClient sandbox, EgressWindows egress) : IMcpStdioClient
{
    internal const string ResultPrefix = "MESHSTEAD_MCP_RESULT:";
    private const int DiscoverTimeoutSeconds = 120;
    private const int DiscoverCommandSeconds = 110;
    private const int CallTimeoutSeconds = 60;
    private const int CallCommandSeconds = 55;

    /// <summary>
    /// Self-contained Python 3 stdio JSON-RPC driver executed inside the sandbox microVM.
    /// Reads the operation spec from stdin, runs the configured command with <c>shell=False</c>,
    /// completes MCP handshake and either <c>tools/list</c> or <c>tools/call</c>, and writes one
    /// <see cref="ResultPrefix"/> JSON line before terminating the child process.
    /// </summary>
    internal const string DriverScript = """
import json, os, queue, subprocess, sys, threading, time

PREFIX = "MESHSTEAD_MCP_RESULT:"

def emit(obj):
    sys.stdout.write(PREFIX + json.dumps(obj, separators=(",", ":")) + "\n")
    sys.stdout.flush()

def main():
    raw = sys.stdin.read()
    try:
        spec = json.loads(raw)
    except Exception as exc:
        emit({"ok": False, "error": f"Invalid MCP runner payload: {exc}"})
        return 0

    cmd = spec.get("command") or ""
    args = spec.get("args") or []
    plain_env = spec.get("env") or {}
    op = spec.get("op") or ""
    init_timeout = float(spec.get("initTimeoutSeconds") or 60)
    req_timeout = float(spec.get("reqTimeoutSeconds") or 30)
    max_tools = int(spec.get("maxTools") or 100)

    child_env = {**{str(k): str(v) for k, v in plain_env.items()}, **os.environ}
    try:
        proc = subprocess.Popen(
            [cmd, *args],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env=child_env,
            text=True,
            bufsize=1,
            encoding="utf-8",
            errors="replace",
        )
    except Exception as exc:
        emit({"ok": False, "error": f"Could not start '{cmd}': {exc}"})
        return 0

    out_q = queue.Queue()
    stderr_chunks = []
    stderr_len = 0

    def read_stdout():
        try:
            for line in proc.stdout:
                out_q.put(line)
        finally:
            out_q.put(None)

    def read_stderr():
        nonlocal stderr_len
        try:
            while True:
                chunk = proc.stderr.read(4096)
                if not chunk:
                    break
                if stderr_len < 16384:
                    keep = chunk[: 16384 - stderr_len]
                    stderr_chunks.append(keep)
                    stderr_len += len(keep)
        except Exception:
            pass

    t_out = threading.Thread(target=read_stdout, daemon=True)
    t_err = threading.Thread(target=read_stderr, daemon=True)
    t_out.start()
    t_err.start()

    def stderr_tail():
        return "".join(stderr_chunks).strip()[-600:]

    def send(payload):
        line = json.dumps(payload, separators=(",", ":")) + "\n"
        proc.stdin.write(line)
        proc.stdin.flush()

    def recv_id(expected_id, timeout_s):
        deadline = time.monotonic() + timeout_s
        while True:
            rem = deadline - time.monotonic()
            if rem <= 0:
                tail = stderr_tail()
                suffix = f" ({tail})" if tail else ""
                raise RuntimeError(f"MCP server timed out waiting for response{suffix}")
            try:
                line = out_q.get(timeout=min(rem, 0.5))
            except queue.Empty:
                if proc.poll() is not None and out_q.empty():
                    tail = stderr_tail()
                    suffix = f": {tail}" if tail else ""
                    raise RuntimeError(f"MCP server exited with code {proc.returncode}{suffix}")
                continue
            if line is None:
                code = proc.poll()
                tail = stderr_tail()
                suffix = f": {tail}" if tail else ""
                raise RuntimeError(f"MCP server closed output unexpectedly (code {code}){suffix}")
            s = line.strip()
            if not s.startswith("{"):
                continue
            try:
                msg = json.loads(s)
            except Exception:
                continue
            if not isinstance(msg, dict) or msg.get("id") != expected_id:
                continue
            if "error" in msg and msg["error"] is not None:
                err = msg["error"]
                detail = err.get("message") if isinstance(err, dict) else str(err)
                raise RuntimeError(str(detail or "MCP error"))
            if "result" not in msg:
                raise RuntimeError("MCP JSON-RPC response contained no result.")
            return msg["result"]

    try:
        send({
            "jsonrpc": "2.0",
            "id": 1,
            "method": "initialize",
            "params": {
                "protocolVersion": "2025-03-26",
                "capabilities": {},
                "clientInfo": {"name": "Meshstead", "version": "1.0"},
            },
        })
        recv_id(1, init_timeout)
        send({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

        if op == "discover":
            tools = []
            cursor = None
            next_id = 2
            for _ in range(5):
                params = {"cursor": cursor} if cursor else {}
                req_id = next_id
                next_id += 1
                send({"jsonrpc": "2.0", "id": req_id, "method": "tools/list", "params": params})
                res = recv_id(req_id, req_timeout)
                batch = res.get("tools")
                if not isinstance(batch, list):
                    raise RuntimeError("MCP server returned an invalid tools/list response.")
                for item in batch:
                    tools.append(item)
                    if len(tools) >= max_tools:
                        break
                cursor = res.get("nextCursor")
                if not isinstance(cursor, str) or not cursor.strip() or len(tools) >= max_tools:
                    break
            emit({"ok": True, "tools": tools})
        elif op == "call":
            send({
                "jsonrpc": "2.0",
                "id": 2,
                "method": "tools/call",
                "params": {
                    "name": spec.get("tool") or "",
                    "arguments": spec.get("arguments") or {},
                },
            })
            res = recv_id(2, req_timeout)
            emit({"ok": True, "result": res})
        else:
            emit({"ok": False, "error": f"Unknown MCP operation '{op}'."})
    except Exception as exc:
        emit({"ok": False, "error": str(exc)})
    finally:
        try:
            if proc.stdin:
                proc.stdin.close()
        except Exception:
            pass
        if proc.poll() is None:
            try:
                proc.terminate()
                proc.wait(timeout=1.0)
            except Exception:
                try:
                    proc.kill()
                except Exception:
                    pass
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
""";

    public async Task<McpSyncResult> DiscoverToolsAsync(
        OrgId org,
        string slug,
        string command,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> env,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? plainEnv = null)
    {
        var payload = JsonSerializer.Serialize(new
        {
            op = "discover",
            command,
            args,
            env = plainEnv is { Count: > 0 } ? plainEnv : null,
            initTimeoutSeconds = 90,
            reqTimeoutSeconds = 30,
            maxTools = McpRules.MaxToolsPerServer,
        });

        using var doc = await ExecuteDriverAsync(
            org, room: null, slug, payload, env,
            DiscoverTimeoutSeconds, DiscoverCommandSeconds, ct);

        if (!doc.RootElement.TryGetProperty("tools", out var toolsEl) || toolsEl.ValueKind != JsonValueKind.Array)
            throw new McpClientException("The MCP server returned an invalid tools/list response.");

        var specs = new List<McpToolSpec>();
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in toolsEl.EnumerateArray())
        {
            if (specs.Count >= McpRules.MaxToolsPerServer) break;
            if (McpJsonRpc.TryParseToolSpec(slug, item, usedNames) is { } spec)
                specs.Add(spec);
        }
        return new McpSyncResult(specs);
    }

    public async Task<McpCallResult> CallToolAsync(
        OrgId org,
        RoomId? room,
        McpServer server,
        IReadOnlyDictionary<string, string> env,
        string remoteToolName,
        string argumentsJson,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? plainEnv = null)
    {
        if (string.IsNullOrWhiteSpace(server.Command))
            throw new McpClientException("MCP stdio server has no command configured.");

        using var argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        if (argsDoc.RootElement.ValueKind != JsonValueKind.Object)
            throw new McpClientException("Tool arguments must be a JSON object.");

        var effectivePlain = plainEnv ?? server.PlainEnv;
        var payload = JsonSerializer.Serialize(new
        {
            op = "call",
            command = server.Command,
            args = server.Args ?? [],
            env = effectivePlain is { Count: > 0 } ? effectivePlain : null,
            tool = remoteToolName,
            arguments = argsDoc.RootElement,
            initTimeoutSeconds = 40,
            reqTimeoutSeconds = 45,
        });

        using var doc = await ExecuteDriverAsync(
            org, room, server.Slug, payload, env,
            CallTimeoutSeconds, CallCommandSeconds, ct);

        if (!doc.RootElement.TryGetProperty("result", out var resEl) || resEl.ValueKind != JsonValueKind.Object)
            throw new McpClientException("The MCP server returned an invalid tools/call response.");

        var isError = resEl.TryGetProperty("isError", out var errProp)
            && errProp.ValueKind == JsonValueKind.True;
        return new McpCallResult(isError, McpJsonRpc.ExtractContentText(resEl));
    }

    private async Task<JsonDocument> ExecuteDriverAsync(
        OrgId org,
        RoomId? room,
        string slug,
        string payloadJson,
        IReadOnlyDictionary<string, string> env,
        int timeoutSeconds,
        int commandSeconds,
        CancellationToken ct)
    {
        var wsKey = WorkspaceKey.ForMcp(org.Value, slug);
        using var window = room is { } r
            ? await egress.OpenAsync(wsKey, org, r, ct)
            : await egress.OpenForOrgAsync(wsKey, org, ct);

        var shellCmd = BuildShellCommand();
        var request = new RunRequest(
            shellCmd,
            payloadJson,
            timeoutSeconds,
            CommandSeconds: commandSeconds,
            SecretEnvironment: env.Count > 0 ? env : null);

        RunResult run;
        try
        {
            run = await sandbox.RunAsync(wsKey, request, ct);
        }
        catch (SandboxUnavailableException ex)
        {
            throw new McpClientException(ex.Message);
        }

        return ParseDriverOutput(run);
    }

    internal static string BuildShellCommand() =>
        $"python3 -I -u -c '{DriverScript.Replace("'", "'\"'\"'")}'";

    internal static JsonDocument ParseDriverOutput(RunResult run)
    {
        if (!string.IsNullOrEmpty(run.Stdout))
        {
            foreach (var rawLine in run.Stdout.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (!line.StartsWith(ResultPrefix, StringComparison.Ordinal)) continue;
                var json = line[ResultPrefix.Length..];
                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(json);
                }
                catch (JsonException)
                {
                    throw new McpClientException("The MCP sandbox runner returned malformed JSON.");
                }

                if (doc.RootElement.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True)
                    return doc;

                var err = doc.RootElement.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
                    ? errProp.GetString()
                    : null;
                doc.Dispose();
                throw new McpClientException(string.IsNullOrWhiteSpace(err) ? "The MCP stdio server failed." : err);
            }
        }

        if (run.TimedOut)
            throw new McpClientException("Timed out waiting for the MCP stdio server inside the sandbox.");

        var stderr = (run.Stderr ?? "").Trim();
        if (stderr.Length > 400) stderr = stderr[^400..];
        throw new McpClientException(string.IsNullOrEmpty(stderr)
            ? $"The MCP sandbox runner exited unexpectedly ({run.End}, code {run.ExitCode})."
            : $"The MCP sandbox runner failed: {stderr}");
    }
}
