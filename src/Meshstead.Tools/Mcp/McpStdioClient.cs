using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meshstead.Mcp;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshstead.Tools.Mcp;

/// <summary>Executes MCP stdio servers inside an isolated per-org sandbox via <see cref="ISandboxClient"/>.</summary>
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
        IReadOnlyDictionary<string, string>? plainEnv = null,
        string? workspaceKeyOverride = null,
        IMcpElicitationHandler? elicitationHandler = null);

    Task<McpResourceResult?> ReadResourceAsync(
        OrgId org,
        RoomId? room,
        McpServer server,
        IReadOnlyDictionary<string, string> env,
        string resourceUri,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? plainEnv = null) =>
        Task.FromResult<McpResourceResult?>(null);

    /// <summary>Evicts and cleanly shuts down any pooled persistent sessions for the given org and server slug.</summary>
    Task EvictAsync(OrgId org, string slug, CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>
/// Persistent pooled/keyed <c>stdio</c> MCP runner over <see cref="ISandboxClient"/>.
/// Keeps stateful MCP servers (such as <c>@playwright/mcp</c>) alive across tool calls via a detached process-group
/// stdio-to-loopback-TCP bridge inside the sandbox, with configurable idle reaping, a reconnect circuit breaker,
/// and secret scrubbing on stderr/logs/diagnostics.
/// </summary>
public sealed class McpStdioClient : IMcpStdioClient, IAsyncDisposable
{
    internal const string ResultPrefix = "MESHSTEAD_MCP_RESULT:";
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan ShutdownRpcTimeout = TimeSpan.FromSeconds(5);

    private readonly ISandboxClient _sandbox;
    private readonly EgressWindows _egress;
    private readonly McpStdioOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<McpStdioClient> _log;
    private readonly IMcpHealthTracker _breaker;
    private readonly ConcurrentDictionary<SessionKey, SessionSlot> _sessions = new();
    private int _disposed;

    public McpStdioClient(
        ISandboxClient sandbox,
        EgressWindows egress,
        IOptions<McpStdioOptions>? options = null,
        TimeProvider? time = null,
        ILogger<McpStdioClient>? logger = null,
        IMcpHealthTracker? health = null)
    {
        _sandbox = sandbox;
        _egress = egress;
        _options = options?.Value ?? new McpStdioOptions();
        _time = time ?? TimeProvider.System;
        _log = logger ?? NullLogger<McpStdioClient>.Instance;
        _breaker = health ?? new McpHealthTracker(_options, _time);
    }

    internal int ActiveSessionCount => _sessions.Count;

    internal bool TryGetSessionInfo(OrgId org, RoomId? room, string slug, out int port, out int pid)
    {
        var key = new SessionKey(org.Value, room?.Value, slug);
        if (_sessions.TryGetValue(key, out var slot) && slot.Live is { } live)
        {
            port = live.Port;
            pid = live.RemotePid;
            return true;
        }
        port = 0;
        pid = 0;
        return false;
    }

    /// <summary>
    /// Self-contained Python 3 stdio JSON-RPC driver executed inside the sandbox.
    /// Supports both one-shot operations (<c>discover</c>, legacy <c>call</c>) and persistent bridge mode
    /// (<c>bridge: true</c>), which spawns a detached process-group daemon holding the MCP server alive across
    /// calls over an authenticated loopback TCP socket with an internal idle watchdog.
    /// </summary>
    internal const string DriverScript = """"
import collections, json, os, queue, signal, subprocess, sys, threading, time

PREFIX = "MESHSTEAD_MCP_RESULT:"

DAEMON_SRC = """
import collections, hmac, json, os, queue, signal, socket, subprocess, sys, threading, time

def bind_loopback():
    reserved = {3128, 8090}
    held = []
    try:
        while True:
            s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            s.bind(("127.0.0.1", 0))
            port = s.getsockname()[1]
            if port not in reserved:
                s.listen(4)
                return s, port
            held.append(s)
    finally:
        for h in held:
            try:
                h.close()
            except Exception:
                pass

def send_conn(conn, obj):
    data = (json.dumps(obj, separators=(",", ":")) + "\\n").encode("utf-8")
    prev = conn.gettimeout()
    try:
        conn.settimeout(10.0)
        conn.sendall(data)
    finally:
        conn.settimeout(prev)

def main():
    w_fd = int(sys.argv[1])
    ready_pipe = os.fdopen(w_fd, "w", encoding="utf-8", errors="replace")
    raw = sys.stdin.read()
    try:
        sys.stdin.close()
    except Exception:
        pass

    def fail_ready(msg):
        try:
            ready_pipe.write(json.dumps({"ok": False, "error": msg}, separators=(",", ":")) + "\\n")
            ready_pipe.flush()
        except Exception:
            pass
        try:
            ready_pipe.close()
        except Exception:
            pass

    try:
        spec = json.loads(raw)
    except Exception as exc:
        fail_ready(f"Invalid MCP bridge payload: {exc}")
        return 0

    cmd = spec.get("command") or ""
    args = spec.get("args") or []
    auth_token = spec.get("authToken") or ""
    if not isinstance(auth_token, str) or len(auth_token) < 16:
        fail_ready("Invalid MCP bridge auth token.")
        return 0

    init_timeout = float(spec.get("initTimeoutSeconds") or 60)
    req_timeout = float(spec.get("reqTimeoutSeconds") or 45)
    idle_timeout = float(spec.get("idleTimeoutSeconds") or 600)
    shutdown_grace = float(spec.get("shutdownGraceSeconds") or 3.0)
    max_tools = int(spec.get("maxTools") or 100)

    try:
        proc = subprocess.Popen(
            [cmd, *args],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            start_new_session=True,
            text=True,
            bufsize=1,
            encoding="utf-8",
            errors="replace",
        )
    except Exception as exc:
        fail_ready(f"Could not start '{cmd}': {exc}")
        return 0

    out_q = queue.Queue()
    stderr_buf = collections.deque()
    stderr_chars = 0
    stderr_lock = threading.Lock()

    def read_stdout():
        try:
            for line in proc.stdout:
                out_q.put(line)
        finally:
            out_q.put(None)

    def read_stderr():
        nonlocal stderr_chars
        try:
            while True:
                chunk = proc.stderr.read(4096)
                if not chunk:
                    break
                with stderr_lock:
                    stderr_buf.append(chunk)
                    stderr_chars += len(chunk)
                    while stderr_chars > 16384 and len(stderr_buf) > 1:
                        dropped = stderr_buf.popleft()
                        stderr_chars -= len(dropped)
        except Exception:
            pass

    t_out = threading.Thread(target=read_stdout, daemon=True)
    t_err = threading.Thread(target=read_stderr, daemon=True)
    t_out.start()
    t_err.start()

    def stderr_tail(drain=False):
        if drain:
            try:
                proc.wait(timeout=0.3)
            except Exception:
                pass
            try:
                t_err.join(timeout=0.3)
            except Exception:
                pass
        with stderr_lock:
            return "".join(stderr_buf).strip()[-600:]

    def kill_child_group():
        pgid = proc.pid
        try:
            os.killpg(pgid, signal.SIGTERM)
        except Exception:
            try:
                proc.terminate()
            except Exception:
                pass
        try:
            if proc.stdin:
                proc.stdin.close()
        except Exception:
            pass
        deadline = time.monotonic() + shutdown_grace
        while proc.poll() is None and time.monotonic() < deadline:
            time.sleep(0.05)
        try:
            os.killpg(pgid, signal.SIGKILL)
        except Exception:
            if proc.poll() is None:
                try:
                    proc.kill()
                except Exception:
                    pass
        try:
            proc.wait(timeout=1.0)
        except Exception:
            pass

    def send_rpc(payload):
        line = json.dumps(payload, separators=(",", ":")) + "\\n"
        try:
            proc.stdin.write(line)
            proc.stdin.flush()
        except BrokenPipeError:
            tail = stderr_tail(drain=True)
            suffix = f": {tail}" if tail else ""
            raise RuntimeError(f"MCP server exited with code {proc.poll()}{suffix}")

    stop_flag = False

    def read_conn_line(conn, timeout_s):
        buf = bytearray()
        deadline = time.monotonic() + timeout_s
        conn.settimeout(0.5)
        while not stop_flag:
            nl = buf.find(b"\\n")
            if nl != -1:
                line = bytes(buf[:nl]).decode("utf-8", errors="replace").strip()
                del buf[:nl + 1]
                return line
            if proc.poll() is not None:
                return None
            if time.monotonic() >= deadline:
                return None
            try:
                chunk = conn.recv(65536)
            except TimeoutError:
                continue
            except OSError:
                return None
            if not chunk:
                return None
            buf.extend(chunk)
            if len(buf) > 4_194_304:
                return None
        return None

    def recv_id(expected_id, timeout_s, conn=None, allow_elicitation=False):
        deadline = time.monotonic() + timeout_s
        while True:
            rem = deadline - time.monotonic()
            if rem <= 0:
                tail = stderr_tail()
                suffix = f" ({tail})" if tail else ""
                raise TimeoutError(f"MCP server timed out waiting for response{suffix}")
            try:
                line = out_q.get(timeout=min(rem, 0.5))
            except queue.Empty:
                if proc.poll() is not None and out_q.empty():
                    tail = stderr_tail(drain=True)
                    suffix = f": {tail}" if tail else ""
                    raise RuntimeError(f"MCP server exited with code {proc.returncode}{suffix}")
                continue
            if line is None:
                code = proc.poll()
                tail = stderr_tail(drain=True)
                suffix = f": {tail}" if tail else ""
                raise RuntimeError(f"MCP server closed output unexpectedly (code {code}){suffix}")
            s = line.strip()
            if not s.startswith("{"):
                continue
            try:
                msg = json.loads(s)
            except Exception:
                continue
            if not isinstance(msg, dict):
                continue
            if "method" in msg and "id" in msg and msg["id"] is not None:
                if msg.get("method") == "elicitation/create" and conn is not None and allow_elicitation:
                    saved_rem = max(deadline - time.monotonic(), 1.0)
                    send_conn(conn, {"event": "elicitation", "id": msg["id"], "params": msg.get("params")})
                    reply_line = read_conn_line(conn, 135.0)
                    if not reply_line:
                        send_rpc({"jsonrpc": "2.0", "id": msg["id"], "result": {"action": "cancel"}})
                        raise ValueError("MCP client disconnected during elicitation.")
                    reply = json.loads(reply_line)
                    rop_reply = reply.get("op")
                    if rop_reply == "elicitation_response":
                        send_rpc({"jsonrpc": "2.0", "id": msg["id"], "result": reply.get("result") or {"action": "cancel"}})
                    else:
                        send_rpc({"jsonrpc": "2.0", "id": msg["id"], "error": {"code": int(reply.get("code") or -32602), "message": str(reply.get("message") or "Invalid params")}})
                    deadline = time.monotonic() + saved_rem
                    continue
                send_rpc({"jsonrpc": "2.0", "id": msg["id"], "error": {"code": -32601, "message": "Method not found"}})
                continue
            if msg.get("id") != expected_id:
                continue
            if "error" in msg and msg["error"] is not None:
                err = msg["error"]
                detail = err.get("message") if isinstance(err, dict) else str(err)
                raise ValueError(str(detail or "MCP error"))
            if "result" not in msg:
                raise ValueError("MCP JSON-RPC response contained no result.")
            return msg["result"]

    server_sock = None
    next_id = 1
    allow_elicitation = bool(spec.get("allowElicitation"))
    try:
        server_sock, port = bind_loopback()
        init_id = next_id
        next_id += 1
        ui_ext = {"io.modelcontextprotocol/ui": {"mimeTypes": ["text/html;profile=mcp-app"]}}
        caps = {"elicitation": {}, "extensions": ui_ext} if allow_elicitation else {"extensions": ui_ext}
        send_rpc({
            "jsonrpc": "2.0",
            "id": init_id,
            "method": "initialize",
            "params": {
                "protocolVersion": "2025-06-18",
                "capabilities": caps,
                "clientInfo": {"name": "Meshstead", "version": "1.0"},
            },
        })
        recv_id(init_id, init_timeout)
        send_rpc({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

        ready_payload = {"ok": True, "mode": "bridge", "port": port, "pid": proc.pid}
        if spec.get("op") == "call" and spec.get("tool"):
            call_id = next_id
            next_id += 1
            send_rpc({
                "jsonrpc": "2.0",
                "id": call_id,
                "method": "tools/call",
                "params": {
                    "name": spec.get("tool") or "",
                    "arguments": spec.get("arguments") or {},
                },
            })
            ready_payload["result"] = recv_id(call_id, req_timeout)
        elif spec.get("op") == "read_resource" and spec.get("uri"):
            rid = next_id
            next_id += 1
            send_rpc({
                "jsonrpc": "2.0",
                "id": rid,
                "method": "resources/read",
                "params": {"uri": spec.get("uri") or ""},
            })
            ready_payload["result"] = recv_id(rid, req_timeout)

        ready_pipe.write(json.dumps(ready_payload, separators=(",", ":")) + "\\n")
        ready_pipe.flush()
        ready_pipe.close()
    except Exception as exc:
        kill_child_group()
        if server_sock is not None:
            try:
                server_sock.close()
            except Exception:
                pass
        fail_ready(str(exc))
        return 0

    def handle_sig(_signum, _frame):
        nonlocal stop_flag
        stop_flag = True

    signal.signal(signal.SIGTERM, handle_sig)
    signal.signal(signal.SIGINT, handle_sig)

    last_activity = time.monotonic()
    server_sock.settimeout(1.0)

    try:
        while not stop_flag:
            if proc.poll() is not None:
                break
            if time.monotonic() - last_activity > idle_timeout:
                break
            try:
                conn, _ = server_sock.accept()
            except TimeoutError:
                continue
            except OSError:
                break

            try:
                conn.settimeout(1.0)
                buf = bytearray()
                authenticated = False
                auth_deadline = time.monotonic() + 5.0
                while not stop_flag:
                    line_bytes = None
                    while True:
                        nl = buf.find(b"\\n")
                        if nl != -1:
                            line_bytes = bytes(buf[:nl])
                            del buf[:nl + 1]
                            break
                        if not authenticated and time.monotonic() > auth_deadline:
                            line_bytes = None
                            break
                        if time.monotonic() - last_activity > idle_timeout:
                            stop_flag = True
                            break
                        if proc.poll() is not None and authenticated:
                            break
                        try:
                            chunk = conn.recv(65536)
                        except TimeoutError:
                            continue
                        if not chunk:
                            line_bytes = None
                            break
                        buf.extend(chunk)
                        if len(buf) > 4_194_304:
                            raise RuntimeError("Request line too large.")

                    if stop_flag or line_bytes is None:
                        if proc.poll() is not None and authenticated and not stop_flag:
                            tail = stderr_tail(drain=True)
                            suffix = f": {tail}" if tail else ""
                            send_conn(conn, {"ok": False, "error": f"MCP server exited with code {proc.returncode}{suffix}", "dead": True})
                            stop_flag = True
                        break

                    last_activity = time.monotonic()
                    req_text = line_bytes.decode("utf-8", errors="replace").strip()
                    if not req_text:
                        continue
                    req = json.loads(req_text)
                    if not isinstance(req, dict):
                        continue

                    if not authenticated:
                        provided = req.get("auth") or ""
                        if not isinstance(provided, str) or not hmac.compare_digest(provided, auth_token):
                            break
                        authenticated = True
                        send_conn(conn, {"ok": True, "auth": True})
                        continue

                    rop = req.get("op") or ""
                    if rop == "shutdown":
                        send_conn(conn, {"ok": True})
                        stop_flag = True
                        break

                    if proc.poll() is not None:
                        tail = stderr_tail(drain=True)
                        suffix = f": {tail}" if tail else ""
                        send_conn(conn, {"ok": False, "error": f"MCP server exited with code {proc.returncode}{suffix}", "dead": True})
                        stop_flag = True
                        break

                    if rop == "ping":
                        send_conn(conn, {"ok": True, "pid": proc.pid})
                        continue

                    if rop == "call":
                        try:
                            t_out = float(req.get("reqTimeoutSeconds") or req_timeout)
                            cid = next_id
                            next_id += 1
                            send_rpc({
                                "jsonrpc": "2.0",
                                "id": cid,
                                "method": "tools/call",
                                "params": {
                                    "name": req.get("tool") or "",
                                    "arguments": req.get("arguments") or {},
                                },
                            })
                            res = recv_id(cid, t_out, conn=conn, allow_elicitation=allow_elicitation)
                            last_activity = time.monotonic()
                            send_conn(conn, {"ok": True, "result": res})
                        except ValueError as exc:
                            is_dead = proc.poll() is not None
                            send_conn(conn, {"ok": False, "error": str(exc), "dead": is_dead})
                            if is_dead:
                                stop_flag = True
                                break
                    elif rop == "read_resource":
                        try:
                            t_out = float(req.get("reqTimeoutSeconds") or req_timeout)
                            rid = next_id
                            next_id += 1
                            send_rpc({
                                "jsonrpc": "2.0",
                                "id": rid,
                                "method": "resources/read",
                                "params": {"uri": req.get("uri") or ""},
                            })
                            res = recv_id(rid, t_out)
                            last_activity = time.monotonic()
                            send_conn(conn, {"ok": True, "result": res})
                        except ValueError as exc:
                            is_dead = proc.poll() is not None
                            send_conn(conn, {"ok": False, "error": str(exc), "dead": is_dead})
                            if is_dead:
                                stop_flag = True
                                break
                    elif rop == "discover":
                        try:
                            t_out = float(req.get("reqTimeoutSeconds") or req_timeout)
                            tools = []
                            cursor = None
                            for _ in range(5):
                                params = {"cursor": cursor} if cursor else {}
                                lid = next_id
                                next_id += 1
                                send_rpc({"jsonrpc": "2.0", "id": lid, "method": "tools/list", "params": params})
                                res = recv_id(lid, t_out)
                                batch = res.get("tools")
                                if not isinstance(batch, list):
                                    raise ValueError("MCP server returned an invalid tools/list response.")
                                for item in batch:
                                    tools.append(item)
                                    if len(tools) >= max_tools:
                                        break
                                cursor = res.get("nextCursor")
                                if not isinstance(cursor, str) or not cursor.strip() or len(tools) >= max_tools:
                                    break
                            last_activity = time.monotonic()
                            send_conn(conn, {"ok": True, "tools": tools})
                        except ValueError as exc:
                            is_dead = proc.poll() is not None
                            send_conn(conn, {"ok": False, "error": str(exc), "dead": is_dead})
                            if is_dead:
                                stop_flag = True
                                break
                    else:
                        send_conn(conn, {"ok": False, "error": f"Unknown MCP operation '{rop}'.", "dead": False})
            except TimeoutError as exc:
                if authenticated:
                    try:
                        send_conn(conn, {"ok": False, "error": str(exc), "dead": True})
                    except Exception:
                        pass
                    stop_flag = True
            except ValueError as exc:
                if authenticated:
                    is_dead = proc.poll() is not None
                    try:
                        send_conn(conn, {"ok": False, "error": str(exc), "dead": is_dead})
                    except Exception:
                        pass
                    if is_dead:
                        stop_flag = True
            except Exception as exc:
                if authenticated:
                    try:
                        send_conn(conn, {"ok": False, "error": str(exc), "dead": True})
                    except Exception:
                        pass
                    stop_flag = True
            finally:
                try:
                    conn.close()
                except Exception:
                    pass
    finally:
        kill_child_group()
        try:
            server_sock.close()
        except Exception:
            pass
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
"""

def emit(obj):
    sys.stdout.write(PREFIX + json.dumps(obj, separators=(",", ":")) + "\n")
    sys.stdout.flush()

def run_bridge_launcher(spec, child_env):
    r_fd, w_fd = os.pipe()
    try:
        daemon = subprocess.Popen(
            [sys.executable, "-I", "-u", "-c", DAEMON_SRC, str(w_fd)],
            stdin=subprocess.PIPE,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            env=child_env,
            start_new_session=True,
            close_fds=True,
            pass_fds=(w_fd,),
            text=True,
            encoding="utf-8",
            errors="replace",
        )
    except Exception as exc:
        os.close(r_fd)
        os.close(w_fd)
        emit({"ok": False, "error": f"Could not launch MCP bridge: {exc}"})
        return 0
    os.close(w_fd)
    try:
        daemon.stdin.write(json.dumps(spec, separators=(",", ":")))
        daemon.stdin.close()
    except Exception:
        pass
    with os.fdopen(r_fd, "r", encoding="utf-8", errors="replace") as pipe_r:
        line = pipe_r.readline().strip()
    if not line:
        code = daemon.poll()
        emit({"ok": False, "error": f"MCP bridge exited before becoming ready (code {code})."})
        return 0
    sys.stdout.write(PREFIX + line + "\n")
    sys.stdout.flush()
    return 0

def main():
    raw = sys.stdin.read()
    try:
        spec = json.loads(raw)
    except Exception as exc:
        emit({"ok": False, "error": f"Invalid MCP runner payload: {exc}"})
        return 0

    plain_env = spec.get("env") or {}
    child_env = {**{str(k): str(v) for k, v in plain_env.items()}, **os.environ}

    if spec.get("bridge"):
        return run_bridge_launcher(spec, child_env)

    cmd = spec.get("command") or ""
    args = spec.get("args") or []
    op = spec.get("op") or ""
    init_timeout = float(spec.get("initTimeoutSeconds") or 60)
    req_timeout = float(spec.get("reqTimeoutSeconds") or 30)
    max_tools = int(spec.get("maxTools") or 100)

    try:
        proc = subprocess.Popen(
            [cmd, *args],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env=child_env,
            start_new_session=True,
            text=True,
            bufsize=1,
            encoding="utf-8",
            errors="replace",
        )
    except Exception as exc:
        emit({"ok": False, "error": f"Could not start '{cmd}': {exc}"})
        return 0

    out_q = queue.Queue()
    stderr_buf = collections.deque()
    stderr_chars = 0

    def read_stdout():
        try:
            for line in proc.stdout:
                out_q.put(line)
        finally:
            out_q.put(None)

    def read_stderr():
        nonlocal stderr_chars
        try:
            while True:
                chunk = proc.stderr.read(4096)
                if not chunk:
                    break
                stderr_buf.append(chunk)
                stderr_chars += len(chunk)
                while stderr_chars > 16384 and len(stderr_buf) > 1:
                    stderr_chars -= len(stderr_buf.popleft())
        except Exception:
            pass

    t_out = threading.Thread(target=read_stdout, daemon=True)
    t_err = threading.Thread(target=read_stderr, daemon=True)
    t_out.start()
    t_err.start()

    def stderr_tail(drain=False):
        if drain:
            try:
                proc.wait(timeout=0.3)
            except Exception:
                pass
            try:
                t_err.join(timeout=0.3)
            except Exception:
                pass
        return "".join(stderr_buf).strip()[-600:]

    def send(payload):
        line = json.dumps(payload, separators=(",", ":")) + "\n"
        try:
            proc.stdin.write(line)
            proc.stdin.flush()
        except BrokenPipeError:
            tail = stderr_tail(drain=True)
            suffix = f": {tail}" if tail else ""
            raise RuntimeError(f"MCP server exited with code {proc.poll()}{suffix}")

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
                    tail = stderr_tail(drain=True)
                    suffix = f": {tail}" if tail else ""
                    raise RuntimeError(f"MCP server exited with code {proc.returncode}{suffix}")
                continue
            if line is None:
                code = proc.poll()
                tail = stderr_tail(drain=True)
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
                "protocolVersion": "2025-06-18",
                "capabilities": {"extensions": {"io.modelcontextprotocol/ui": {"mimeTypes": ["text/html;profile=mcp-app"]}}},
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
        elif op == "read_resource":
            send({
                "jsonrpc": "2.0",
                "id": 2,
                "method": "resources/read",
                "params": {"uri": spec.get("uri") or ""},
            })
            res = recv_id(2, req_timeout)
            emit({"ok": True, "result": res})
        else:
            emit({"ok": False, "error": f"Unknown MCP operation '{op}'."})
    except Exception as exc:
        emit({"ok": False, "error": str(exc)})
    finally:
        pgid = proc.pid
        try:
            os.killpg(pgid, signal.SIGTERM)
        except Exception:
            pass
        try:
            if proc.stdin:
                proc.stdin.close()
        except Exception:
            pass
        try:
            proc.wait(timeout=1.0)
        except Exception:
            pass
        try:
            os.killpg(pgid, signal.SIGKILL)
        except Exception:
            try:
                proc.kill()
            except Exception:
                pass
        try:
            proc.wait(timeout=1.0)
        except Exception:
            pass
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
"""";

    public async Task<McpSyncResult> DiscoverToolsAsync(
        OrgId org,
        string slug,
        string command,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> env,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? plainEnv = null)
    {
        var scrubber = new McpSecretScrubber(env);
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

        var timeoutSeconds = Math.Clamp((int)Math.Ceiling(_options.DiscoverTimeout.TotalSeconds), 10, SandboxLimits.MaxTimeoutSeconds);
        var commandSeconds = Math.Max(5, timeoutSeconds - 10);

        using var doc = await ExecuteDriverAsync(
            org, room: null, slug, payload, env, scrubber,
            timeoutSeconds, commandSeconds, ct);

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
        IReadOnlyDictionary<string, string>? plainEnv = null,
        string? workspaceKeyOverride = null,
        IMcpElicitationHandler? elicitationHandler = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(server.Command))
            throw new McpClientException("MCP stdio server has no command configured.");

        using var argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        if (argsDoc.RootElement.ValueKind != JsonValueKind.Object)
            throw new McpClientException("Tool arguments must be a JSON object.");

        var effectivePlain = plainEnv ?? server.PlainEnv;
        var args = server.Args ?? [];
        var allowElicitation = elicitationHandler is not null;
        var configFingerprint = ComputeConfigFingerprint(server.Command, args, effectivePlain, env, allowElicitation);

        var hasWsOverride = !string.IsNullOrWhiteSpace(workspaceKeyOverride);
        var sessionSlug = hasWsOverride ? $"{server.Slug}@{workspaceKeyOverride}" : server.Slug;
        var sessionKey = new SessionKey(org.Value, room?.Value, sessionSlug);
        var breakerKey = BreakerKey(sessionKey);
        var wsKey = hasWsOverride ? workspaceKeyOverride! : WorkspaceKey.ForMcp(org.Value, server.Slug);

        SessionSlot slot;
        while (true)
        {
            slot = _sessions.GetOrAdd(sessionKey, static _ => new SessionSlot());
            await slot.Gate.WaitAsync(ct);
            if (!slot.Removed)
                break;
            slot.Gate.Release();
        }
        var enteredBreaker = false;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (slot.Live is { } existing && !string.Equals(existing.ConfigFingerprint, configFingerprint, StringComparison.Ordinal))
            {
                _log.LogInformation("MCP stdio server {Slug} in org {OrgId} config changed; recycling session.", server.Slug, org.Value);
                slot.Live = null;
                await ShutdownSessionAsync(existing, new McpSecretScrubber(env, existing.AuthToken), ct);
            }

            if (slot.Live is { } live)
            {
                var liveScrubber = new McpSecretScrubber(env, live.AuthToken);
                using var window = await OpenWindowAsync(wsKey, org, room, ct);
                var (outcome, result, deadError) = await TryCallOverLiveSessionAsync(
                    live, remoteToolName, argsDoc.RootElement, liveScrubber, ct, elicitationHandler);

                switch (outcome)
                {
                    case LiveCallOutcome.Success:
                        live.LastUsedAt = _time.GetUtcNow();
                        _breaker.RecordSuccess(breakerKey, org, server.Slug);
                        return result!;

                    case LiveCallOutcome.ServerErrorAlive:
                        live.LastUsedAt = _time.GetUtcNow();
                        _breaker.RecordSuccess(breakerKey, org, server.Slug);
                        throw new McpClientException(deadError!);

                    case LiveCallOutcome.ServerDiedDuringCall:
                        slot.Live = null;
                        await ShutdownSessionAsync(live, liveScrubber, CancellationToken.None);
                        _breaker.RecordFailure(breakerKey, org, server.Slug, deadError!);
                        _log.LogWarning("MCP stdio server {Slug} in org {OrgId} died during tool call: {Reason}",
                            server.Slug, org.Value, deadError);
                        throw new McpClientException(deadError!);

                    case LiveCallOutcome.TransportLostBeforeCall:
                        slot.Live = null;
                        await ShutdownSessionAsync(live, liveScrubber, CancellationToken.None);
                        _breaker.RecordFailure(breakerKey, org, server.Slug, deadError ?? "MCP stdio session disconnected unexpectedly.");
                        _log.LogWarning("MCP stdio session {Slug} in org {OrgId} disconnected before call; attempting reconnect.",
                            server.Slug, org.Value);
                        break;
                }
            }

            if (!_breaker.TryEnter(breakerKey, org, server.Slug, out var breakerError))
            {
                _log.LogWarning("MCP stdio circuit breaker open for {Slug} in org {OrgId}", server.Slug, org.Value);
                throw new McpClientException(breakerError!);
            }
            enteredBreaker = true;

            var authToken = GenerateAuthToken();
            var scrubber = new McpSecretScrubber(env, authToken);

            var idleSeconds = _options.IdleTimeout > TimeSpan.Zero
                ? Math.Max(10, (int)Math.Ceiling(_options.IdleTimeout.TotalSeconds) + 30)
                : 630;
            var callTimeoutSeconds = Math.Clamp((int)Math.Ceiling(_options.CallTimeout.TotalSeconds), 10, SandboxLimits.MaxTimeoutSeconds);
            var commandSeconds = Math.Max(5, callTimeoutSeconds - 5);
            var reqTimeoutSeconds = Math.Max(5, commandSeconds - 10);
            var initTimeoutSeconds = Math.Max(5, commandSeconds - 10);
            var shutdownGraceSeconds = Math.Clamp(_options.ShutdownGrace.TotalSeconds, 0.2, 10.0);

            var payload = JsonSerializer.Serialize(new
            {
                op = allowElicitation ? "start" : "call",
                bridge = true,
                allowElicitation,
                command = server.Command,
                args,
                env = effectivePlain is { Count: > 0 } ? effectivePlain : null,
                tool = allowElicitation ? null : remoteToolName,
                arguments = allowElicitation ? (object?)null : argsDoc.RootElement,
                authToken,
                idleTimeoutSeconds = idleSeconds,
                initTimeoutSeconds,
                reqTimeoutSeconds,
                shutdownGraceSeconds,
            });

            JsonDocument doc;
            try
            {
                doc = await ExecuteDriverAsync(
                    org, room, server.Slug, payload, env, scrubber,
                    callTimeoutSeconds, commandSeconds, ct, wsKey);
            }
            catch (McpClientException ex)
            {
                _breaker.RecordFailure(breakerKey, org, server.Slug, ex.Message);
                enteredBreaker = false;
                _log.LogWarning("MCP stdio server {Slug} in org {OrgId} failed on startup/call: {Error}",
                    server.Slug, org.Value, ex.Message);
                throw;
            }
            catch (Exception)
            {
                if (enteredBreaker) _breaker.ReleaseProbe(breakerKey);
                enteredBreaker = false;
                throw;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("mode", out var modeProp)
                    && modeProp.ValueKind == JsonValueKind.String
                    && string.Equals(modeProp.GetString(), "bridge", StringComparison.Ordinal)
                    && root.TryGetProperty("port", out var portProp)
                    && portProp.TryGetInt32(out var port)
                    && port is >= 1 and <= 65535)
                {
                    var pid = root.TryGetProperty("pid", out var pidProp) && pidProp.TryGetInt32(out var p) ? p : 0;
                    slot.Live = new LiveSession(wsKey, port, authToken, pid, configFingerprint, _time.GetUtcNow());
                    _log.LogInformation("Started persistent MCP stdio session for {Slug} in org {OrgId} on loopback port {Port} (pid {Pid}).",
                        server.Slug, org.Value, port, pid);
                }

                if (allowElicitation && slot.Live is { } startedLive)
                {
                    using var window = await OpenWindowAsync(wsKey, org, room, ct);
                    var (outcome, result, err) = await TryCallOverLiveSessionAsync(
                        startedLive, remoteToolName, argsDoc.RootElement, scrubber, ct, elicitationHandler);
                    switch (outcome)
                    {
                        case LiveCallOutcome.Success:
                            startedLive.LastUsedAt = _time.GetUtcNow();
                            _breaker.RecordSuccess(breakerKey, org, server.Slug);
                            enteredBreaker = false;
                            return result!;
                        case LiveCallOutcome.ServerErrorAlive:
                            startedLive.LastUsedAt = _time.GetUtcNow();
                            _breaker.RecordSuccess(breakerKey, org, server.Slug);
                            enteredBreaker = false;
                            throw new McpClientException(err!);
                        default:
                            slot.Live = null;
                            await ShutdownSessionAsync(startedLive, scrubber, CancellationToken.None);
                            _breaker.RecordFailure(breakerKey, org, server.Slug, err ?? "MCP stdio session failed.");
                            enteredBreaker = false;
                            throw new McpClientException(err ?? "MCP stdio session failed.");
                    }
                }

                if (!root.TryGetProperty("result", out var resEl) || resEl.ValueKind != JsonValueKind.Object)
                {
                    const string invalidMsg = "The MCP server returned an invalid tools/call response.";
                    _breaker.RecordFailure(breakerKey, org, server.Slug, invalidMsg);
                    enteredBreaker = false;
                    throw new McpClientException(invalidMsg);
                }

                _breaker.RecordSuccess(breakerKey, org, server.Slug);
                enteredBreaker = false;
                return ParseCallResult(resEl);
            }
        }
        finally
        {
            if (enteredBreaker)
                _breaker.ReleaseProbe(breakerKey);
            slot.Gate.Release();
        }
    }

    public async Task<McpResourceResult?> ReadResourceAsync(
        OrgId org,
        RoomId? room,
        McpServer server,
        IReadOnlyDictionary<string, string> env,
        string resourceUri,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? plainEnv = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!McpRules.TryNormalizeUiResourceUri(resourceUri, out var normalizedUri))
            return null;
        if (string.IsNullOrWhiteSpace(server.Command))
            throw new McpClientException("MCP stdio server has no command configured.");

        var effectivePlain = plainEnv ?? server.PlainEnv;
        var args = server.Args ?? [];
        var fpNoElicit = ComputeConfigFingerprint(server.Command, args, effectivePlain, env, allowElicitation: false);
        var fpWithElicit = ComputeConfigFingerprint(server.Command, args, effectivePlain, env, allowElicitation: true);

        var sessionKey = new SessionKey(org.Value, room?.Value, server.Slug);
        var breakerKey = BreakerKey(sessionKey);
        var wsKey = WorkspaceKey.ForMcp(org.Value, server.Slug);

        SessionSlot slot;
        while (true)
        {
            slot = _sessions.GetOrAdd(sessionKey, static _ => new SessionSlot());
            await slot.Gate.WaitAsync(ct);
            if (!slot.Removed)
                break;
            slot.Gate.Release();
        }
        var enteredBreaker = false;
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (slot.Live is { } existing
                && !string.Equals(existing.ConfigFingerprint, fpNoElicit, StringComparison.Ordinal)
                && !string.Equals(existing.ConfigFingerprint, fpWithElicit, StringComparison.Ordinal))
            {
                _log.LogInformation("MCP stdio server {Slug} in org {OrgId} config changed; recycling session.", server.Slug, org.Value);
                slot.Live = null;
                await ShutdownSessionAsync(existing, new McpSecretScrubber(env, existing.AuthToken), ct);
            }

            if (slot.Live is { } live)
            {
                var liveScrubber = new McpSecretScrubber(env, live.AuthToken);
                using var window = await OpenWindowAsync(wsKey, org, room, ct);
                var (outcome, result, deadError) = await TryReadResourceOverLiveSessionAsync(
                    live, normalizedUri, liveScrubber, ct);

                switch (outcome)
                {
                    case LiveCallOutcome.Success:
                        live.LastUsedAt = _time.GetUtcNow();
                        _breaker.RecordSuccess(breakerKey, org, server.Slug);
                        return result;

                    case LiveCallOutcome.ServerErrorAlive:
                        live.LastUsedAt = _time.GetUtcNow();
                        _breaker.RecordSuccess(breakerKey, org, server.Slug);
                        throw new McpClientException(deadError!);

                    case LiveCallOutcome.ServerDiedDuringCall:
                        slot.Live = null;
                        await ShutdownSessionAsync(live, liveScrubber, CancellationToken.None);
                        _breaker.RecordFailure(breakerKey, org, server.Slug, deadError!);
                        throw new McpClientException(deadError!);

                    case LiveCallOutcome.TransportLostBeforeCall:
                        slot.Live = null;
                        await ShutdownSessionAsync(live, liveScrubber, CancellationToken.None);
                        _breaker.RecordFailure(breakerKey, org, server.Slug, deadError ?? "MCP stdio session disconnected unexpectedly.");
                        break;
                }
            }

            if (!_breaker.TryEnter(breakerKey, org, server.Slug, out var breakerError))
                throw new McpClientException(breakerError!);
            enteredBreaker = true;

            var authToken = GenerateAuthToken();
            var scrubber = new McpSecretScrubber(env, authToken);

            var idleSeconds = _options.IdleTimeout > TimeSpan.Zero
                ? Math.Max(10, (int)Math.Ceiling(_options.IdleTimeout.TotalSeconds) + 30)
                : 630;
            var callTimeoutSeconds = Math.Clamp((int)Math.Ceiling(_options.CallTimeout.TotalSeconds), 10, SandboxLimits.MaxTimeoutSeconds);
            var commandSeconds = Math.Max(5, callTimeoutSeconds - 5);
            var reqTimeoutSeconds = Math.Max(5, commandSeconds - 10);
            var initTimeoutSeconds = Math.Max(5, commandSeconds - 10);
            var shutdownGraceSeconds = Math.Clamp(_options.ShutdownGrace.TotalSeconds, 0.2, 10.0);

            var payload = JsonSerializer.Serialize(new
            {
                op = "read_resource",
                bridge = true,
                allowElicitation = false,
                command = server.Command,
                args,
                env = effectivePlain is { Count: > 0 } ? effectivePlain : null,
                uri = normalizedUri,
                authToken,
                idleTimeoutSeconds = idleSeconds,
                initTimeoutSeconds,
                reqTimeoutSeconds,
                shutdownGraceSeconds,
            });

            JsonDocument doc;
            try
            {
                doc = await ExecuteDriverAsync(
                    org, room, server.Slug, payload, env, scrubber,
                    callTimeoutSeconds, commandSeconds, ct, wsKey);
            }
            catch (McpClientException ex)
            {
                _breaker.RecordFailure(breakerKey, org, server.Slug, ex.Message);
                enteredBreaker = false;
                throw;
            }
            catch (Exception)
            {
                if (enteredBreaker) _breaker.ReleaseProbe(breakerKey);
                enteredBreaker = false;
                throw;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.TryGetProperty("mode", out var modeProp)
                    && modeProp.ValueKind == JsonValueKind.String
                    && string.Equals(modeProp.GetString(), "bridge", StringComparison.Ordinal)
                    && root.TryGetProperty("port", out var portProp)
                    && portProp.TryGetInt32(out var port)
                    && port is >= 1 and <= 65535)
                {
                    var pid = root.TryGetProperty("pid", out var pidProp) && pidProp.TryGetInt32(out var p) ? p : 0;
                    slot.Live = new LiveSession(wsKey, port, authToken, pid, fpNoElicit, _time.GetUtcNow());
                }

                if (!root.TryGetProperty("result", out var resEl) || resEl.ValueKind != JsonValueKind.Object)
                {
                    const string invalidMsg = "The MCP server returned an invalid resources/read response.";
                    _breaker.RecordFailure(breakerKey, org, server.Slug, invalidMsg);
                    enteredBreaker = false;
                    throw new McpClientException(invalidMsg);
                }

                _breaker.RecordSuccess(breakerKey, org, server.Slug);
                enteredBreaker = false;
                return McpJsonRpc.TryParseResourceResult(resEl, normalizedUri);
            }
        }
        finally
        {
            if (enteredBreaker)
                _breaker.ReleaseProbe(breakerKey);
            slot.Gate.Release();
        }
    }

    public async Task EvictAsync(OrgId org, string slug, CancellationToken ct = default)
    {
        var slugPrefix = slug + "@";
        var targets = _sessions.Keys
            .Where(k => k.OrgId == org.Value && (string.Equals(k.Slug, slug, StringComparison.Ordinal) || k.Slug.StartsWith(slugPrefix, StringComparison.Ordinal)))
            .ToList();

        foreach (var key in targets)
        {
            if (!_sessions.TryGetValue(key, out var slot))
                continue;

            await slot.Gate.WaitAsync(ct);
            try
            {
                if (slot.Removed) continue;
                slot.Removed = true;
                _sessions.TryRemove(key, out _);
                if (slot.Live is { } live)
                {
                    slot.Live = null;
                    await ShutdownSessionAsync(live, new McpSecretScrubber(null, live.AuthToken), ct);
                }
            }
            finally
            {
                slot.Gate.Release();
            }
        }

        _breaker.ResetServer(org, slug);
    }

    internal async Task<int> ReapIdleAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return 0;

        var idleTtl = _options.IdleTimeout;
        if (idleTtl <= TimeSpan.Zero)
            return 0;

        var now = _time.GetUtcNow();
        var reaped = 0;

        foreach (var (key, slot) in _sessions.ToArray())
        {
            if (ct.IsCancellationRequested)
                break;

            if (!slot.Gate.Wait(0))
                continue;

            try
            {
                if (!slot.Removed && slot.Live is { } live && now - live.LastUsedAt >= idleTtl)
                {
                    slot.Removed = true;
                    slot.Live = null;
                    _sessions.TryRemove(key, out _);
                    await ShutdownSessionAsync(live, new McpSecretScrubber(null, live.AuthToken), ct);
                    reaped++;
                    _log.LogInformation("Evicted idle MCP stdio session {Slug} in org {OrgId} after {IdleSeconds:0.#}s.",
                        key.Slug, key.OrgId, (now - live.LastUsedAt).TotalSeconds);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning("Failed to reap idle MCP stdio session {Slug} in org {OrgId}: {ExceptionType}",
                    key.Slug, key.OrgId, ex.GetType().Name);
            }
            finally
            {
                slot.Gate.Release();
            }
        }

        return reaped;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var entries = _sessions.ToArray();
        _sessions.Clear();

        var shutdownTasks = entries.Select(async pair =>
        {
            var (_, slot) = pair;
            var acquired = false;
            try
            {
                using var bound = new CancellationTokenSource(ShutdownRpcTimeout);
                await slot.Gate.WaitAsync(bound.Token);
                acquired = true;
                try
                {
                    slot.Removed = true;
                    if (slot.Live is { } live)
                    {
                        slot.Live = null;
                        await ShutdownSessionAsync(live, new McpSecretScrubber(null, live.AuthToken), bound.Token);
                    }
                }
                finally
                {
                    slot.Gate.Release();
                }
            }
            catch (Exception)
            {
                // If an in-flight call still holds slot.Gate past ShutdownRpcTimeout, leave its transport and gate intact
                // so its finally block can release cleanly without ObjectDisposedException.
            }
            finally
            {
                if (acquired)
                    slot.Gate.Dispose();
            }
        });

        await Task.WhenAll(shutdownTasks);
    }

    private enum LiveCallOutcome
    {
        Success,
        ServerErrorAlive,
        ServerDiedDuringCall,
        TransportLostBeforeCall,
    }

    private async Task<(LiveCallOutcome Outcome, McpCallResult? Result, string? Error)> TryCallOverLiveSessionAsync(
        LiveSession session,
        string remoteToolName,
        JsonElement arguments,
        McpSecretScrubber scrubber,
        CancellationToken ct,
        IMcpElicitationHandler? elicitationHandler = null)
    {
        var reqTimeoutSeconds = Math.Clamp((int)Math.Ceiling(_options.CallTimeout.TotalSeconds) - 10, 5, SandboxLimits.MaxTimeoutSeconds);
        var reqJson = JsonSerializer.Serialize(new
        {
            op = "call",
            tool = remoteToolName,
            arguments,
            reqTimeoutSeconds,
        });

        var hadExistingStream = session.HasOpenStream;
        if (!hadExistingStream)
        {
            var connected = await EnsureSessionStreamAsync(session, scrubber, ct);
            if (!connected.Ok)
                return (LiveCallOutcome.TransportLostBeforeCall, null, connected.Error);
        }

        string? responseLine;
        try
        {
            responseLine = await SendAndReceiveInteractiveAsync(session, reqJson, TimeSpan.FromSeconds(reqTimeoutSeconds + 5), elicitationHandler, ct);
            if (responseLine is null && hadExistingStream)
                throw new IOException("Cached MCP stdio stream reached EOF.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await session.CloseTransportAsync();
            throw;
        }
        catch (OperationCanceledException)
        {
            return (LiveCallOutcome.ServerDiedDuringCall, null, "Timed out waiting for the MCP stdio server.");
        }
        catch (Exception ex) when (hadExistingStream && ex is IOException or SocketException or WebSocketException or ObjectDisposedException)
        {
            // Cached transport dropped while idle; redial once before declaring the bridge dead.
            await session.CloseTransportAsync();
            var reconnected = await EnsureSessionStreamAsync(session, scrubber, ct);
            if (!reconnected.Ok)
                return (LiveCallOutcome.TransportLostBeforeCall, null, reconnected.Error);

            try
            {
                responseLine = await SendAndReceiveInteractiveAsync(session, reqJson, TimeSpan.FromSeconds(reqTimeoutSeconds + 5), elicitationHandler, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await session.CloseTransportAsync();
                throw;
            }
            catch (OperationCanceledException)
            {
                return (LiveCallOutcome.ServerDiedDuringCall, null, "Timed out waiting for the MCP stdio server.");
            }
            catch (Exception ex2)
            {
                return (LiveCallOutcome.ServerDiedDuringCall, null, scrubber.Scrub($"MCP stdio session failed: {ex2.Message}"));
            }
        }
        catch (Exception ex)
        {
            var reason = scrubber.Scrub(ex.Message);
            return (LiveCallOutcome.ServerDiedDuringCall,
                null, string.IsNullOrWhiteSpace(reason) ? "MCP stdio session closed unexpectedly." : reason);
        }

        if (responseLine is null)
            return (LiveCallOutcome.ServerDiedDuringCall, null, "MCP stdio session closed unexpectedly.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(responseLine);
        }
        catch (JsonException)
        {
            return (LiveCallOutcome.ServerDiedDuringCall, null, "The MCP sandbox bridge returned malformed JSON.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True)
            {
                if (!root.TryGetProperty("result", out var resEl) || resEl.ValueKind != JsonValueKind.Object)
                    return (LiveCallOutcome.ServerErrorAlive, null, "The MCP server returned an invalid tools/call response.");
                return (LiveCallOutcome.Success, ParseCallResult(resEl), null);
            }

            var err = root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
                ? McpTextSanitizer.Sanitize(scrubber.Scrub(errProp.GetString()))
                : "The MCP stdio server failed.";
            var isDead = root.TryGetProperty("dead", out var deadProp) && deadProp.ValueKind == JsonValueKind.True;
            return (isDead ? LiveCallOutcome.ServerDiedDuringCall : LiveCallOutcome.ServerErrorAlive,
                null, string.IsNullOrWhiteSpace(err) ? "The MCP stdio server failed." : err);
        }
    }

    private async Task<(LiveCallOutcome Outcome, McpResourceResult? Result, string? Error)> TryReadResourceOverLiveSessionAsync(
        LiveSession session,
        string resourceUri,
        McpSecretScrubber scrubber,
        CancellationToken ct)
    {
        var reqTimeoutSeconds = Math.Clamp((int)Math.Ceiling(_options.CallTimeout.TotalSeconds) - 10, 5, SandboxLimits.MaxTimeoutSeconds);
        var reqJson = JsonSerializer.Serialize(new
        {
            op = "read_resource",
            uri = resourceUri,
            reqTimeoutSeconds,
        });

        var hadExistingStream = session.HasOpenStream;
        if (!hadExistingStream)
        {
            var connected = await EnsureSessionStreamAsync(session, scrubber, ct);
            if (!connected.Ok)
                return (LiveCallOutcome.TransportLostBeforeCall, null, connected.Error);
        }

        string? responseLine;
        try
        {
            responseLine = await SendAndReceiveInteractiveAsync(session, reqJson, TimeSpan.FromSeconds(reqTimeoutSeconds + 5), elicitationHandler: null, ct);
            if (responseLine is null && hadExistingStream)
                throw new IOException("Cached MCP stdio stream reached EOF.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await session.CloseTransportAsync();
            throw;
        }
        catch (OperationCanceledException)
        {
            return (LiveCallOutcome.ServerDiedDuringCall, null, "Timed out waiting for the MCP stdio server.");
        }
        catch (Exception ex) when (hadExistingStream && ex is IOException or SocketException or WebSocketException or ObjectDisposedException)
        {
            await session.CloseTransportAsync();
            var reconnected = await EnsureSessionStreamAsync(session, scrubber, ct);
            if (!reconnected.Ok)
                return (LiveCallOutcome.TransportLostBeforeCall, null, reconnected.Error);

            try
            {
                responseLine = await SendAndReceiveInteractiveAsync(session, reqJson, TimeSpan.FromSeconds(reqTimeoutSeconds + 5), elicitationHandler: null, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await session.CloseTransportAsync();
                throw;
            }
            catch (OperationCanceledException)
            {
                return (LiveCallOutcome.ServerDiedDuringCall, null, "Timed out waiting for the MCP stdio server.");
            }
            catch (Exception ex2)
            {
                return (LiveCallOutcome.ServerDiedDuringCall, null, scrubber.Scrub($"MCP stdio session failed: {ex2.Message}"));
            }
        }
        catch (Exception ex)
        {
            var reason = scrubber.Scrub(ex.Message);
            return (LiveCallOutcome.ServerDiedDuringCall,
                null, string.IsNullOrWhiteSpace(reason) ? "MCP stdio session closed unexpectedly." : reason);
        }

        if (responseLine is null)
            return (LiveCallOutcome.ServerDiedDuringCall, null, "MCP stdio session closed unexpectedly.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(responseLine);
        }
        catch (JsonException)
        {
            return (LiveCallOutcome.ServerDiedDuringCall, null, "The MCP sandbox bridge returned malformed JSON.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True)
            {
                if (!root.TryGetProperty("result", out var resEl) || resEl.ValueKind != JsonValueKind.Object)
                    return (LiveCallOutcome.ServerErrorAlive, null, "The MCP server returned an invalid resources/read response.");
                return (LiveCallOutcome.Success, McpJsonRpc.TryParseResourceResult(resEl, resourceUri), null);
            }

            var err = root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
                ? McpTextSanitizer.Sanitize(scrubber.Scrub(errProp.GetString()))
                : "The MCP stdio server failed.";
            var isDead = root.TryGetProperty("dead", out var deadProp) && deadProp.ValueKind == JsonValueKind.True;
            return (isDead ? LiveCallOutcome.ServerDiedDuringCall : LiveCallOutcome.ServerErrorAlive,
                null, string.IsNullOrWhiteSpace(err) ? "The MCP stdio server failed." : err);
        }
    }

    private async Task<(bool Ok, string? Error)> EnsureSessionStreamAsync(
        LiveSession session,
        McpSecretScrubber scrubber,
        CancellationToken ct)
    {
        Stream? stream = null;
        StreamReader? reader = null;
        StreamWriter? writer = null;
        try
        {
            stream = await _sandbox.OpenTcpAsync(session.WorkspaceKey, session.Port, ct);
            reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 16 * 1024, leaveOpen: true);
            writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 4096, leaveOpen: true) { NewLine = "\n", AutoFlush = true };

            var authJson = JsonSerializer.Serialize(new { auth = session.AuthToken });
            using var authTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), _time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, authTimeout.Token);

            await writer.WriteLineAsync(authJson.AsMemory(), linked.Token);
            var ackLine = await reader.ReadLineAsync(linked.Token);
            if (string.IsNullOrWhiteSpace(ackLine))
            {
                await DisposeTransportAsync(stream, reader, writer);
                return (false, "MCP stdio bridge closed during handshake.");
            }

            using var ackDoc = JsonDocument.Parse(ackLine);
            if (!ackDoc.RootElement.TryGetProperty("ok", out var okProp) || okProp.ValueKind != JsonValueKind.True)
            {
                await DisposeTransportAsync(stream, reader, writer);
                return (false, "MCP stdio bridge rejected handshake.");
            }

            session.AttachTransport(stream, reader, writer);
            stream = null;
            reader = null;
            writer = null;
            return (true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await DisposeTransportAsync(stream, reader, writer);
            throw;
        }
        catch (Exception ex) when (ex is SandboxUnavailableException or PreviewPortClosedException or IOException or SocketException or WebSocketException or JsonException or OperationCanceledException)
        {
            await DisposeTransportAsync(stream, reader, writer);
            return (false, scrubber.Scrub(ex.Message));
        }
        catch
        {
            await DisposeTransportAsync(stream, reader, writer);
            throw;
        }
    }

    private async Task<string?> SendAndReceiveInteractiveAsync(
        LiveSession session,
        string requestJson,
        TimeSpan timeout,
        IMcpElicitationHandler? elicitationHandler,
        CancellationToken ct)
    {
        using (var writeDeadline = new CancellationTokenSource(timeout, _time))
        using (var writeLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, writeDeadline.Token))
        {
            await session.Writer!.WriteLineAsync(requestJson.AsMemory(), writeLinked.Token);
        }

        var remaining = timeout;
        while (true)
        {
            var readStarted = _time.GetUtcNow();
            string? line;
            using (var readDeadline = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMilliseconds(1), _time))
            using (var readLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, readDeadline.Token))
            {
                line = await session.Reader!.ReadLineAsync(readLinked.Token);
            }

            if (line is null)
                return null;

            var elapsed = _time.GetUtcNow() - readStarted;
            if (elapsed > TimeSpan.Zero)
                remaining = remaining > elapsed ? remaining - elapsed : TimeSpan.FromSeconds(1);

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("event", out var evProp)
                && evProp.ValueKind == JsonValueKind.String
                && string.Equals(evProp.GetString(), "elicitation", StringComparison.Ordinal)
                && root.TryGetProperty("id", out var idProp))
            {
                string replyJson;
                var hasParams = root.TryGetProperty("params", out var paramsEl);
                string? err = null;
                if (elicitationHandler is null)
                {
                    replyJson = JsonSerializer.Serialize(new
                    {
                        op = "elicitation_error",
                        id = idProp,
                        code = -32601,
                        message = "Method not found",
                    });
                }
                else if (!hasParams || !McpElicitationSchemaValidator.TryParseRequest(paramsEl, out var message, out var schema, out err))
                {
                    replyJson = JsonSerializer.Serialize(new
                    {
                        op = "elicitation_error",
                        id = idProp,
                        code = -32602,
                        message = err ?? "Invalid elicitation params.",
                    });
                }
                else
                {
                    var resolution = await elicitationHandler.RequestAsync(message, schema!, ct);
                    var actionStr = resolution.Action switch
                    {
                        McpElicitationAction.Accept => "accept",
                        McpElicitationAction.Decline => "decline",
                        _ => "cancel",
                    };
                    object resultObj = resolution.Action == McpElicitationAction.Accept && resolution.Content is not null
                        ? new { action = actionStr, content = resolution.Content }
                        : new { action = actionStr };
                    replyJson = JsonSerializer.Serialize(new
                    {
                        op = "elicitation_response",
                        id = idProp,
                        result = resultObj,
                    });
                }

                await session.Writer!.WriteLineAsync(replyJson.AsMemory(), ct);
                continue;
            }

            return line;
        }
    }

    private async Task ShutdownSessionAsync(LiveSession session, McpSecretScrubber scrubber, CancellationToken ct)
    {
        using var bound = new CancellationTokenSource(ShutdownRpcTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, bound.Token);
        var rpcShutdownOk = false;

        try
        {
            if (!session.HasOpenStream)
            {
                var connected = await EnsureSessionStreamAsync(session, scrubber, linked.Token);
                if (!connected.Ok)
                    goto FallbackKill;
            }

            await session.Writer!.WriteLineAsync("""{"op":"shutdown"}""".AsMemory(), linked.Token);
            _ = await session.Reader!.ReadLineAsync(linked.Token);
            rpcShutdownOk = true;
        }
        catch (Exception)
        {
            // Fall back below if PID is known.
        }
        finally
        {
            await session.CloseTransportAsync();
        }

    FallbackKill:
        if (!rpcShutdownOk && session.RemotePid > 0)
        {
            try
            {
                var pid = session.RemotePid;
                var cmd = $"kill -TERM -{pid} 2>/dev/null || kill -TERM {pid} 2>/dev/null || true; sleep 0.2; kill -KILL -{pid} 2>/dev/null || kill -KILL {pid} 2>/dev/null || true";
                await _sandbox.RunAsync(session.WorkspaceKey, new RunRequest(cmd, null, 10, CommandSeconds: 5), bound.Token);
            }
            catch (Exception)
            {
                // Best-effort process group cleanup; daemon also carries its own idle watchdog.
            }
        }
    }

    private async Task<EgressWindow> OpenWindowAsync(string wsKey, OrgId org, RoomId? room, CancellationToken ct) =>
        room is { } r
            ? await _egress.OpenAsync(wsKey, org, r, ct)
            : await _egress.OpenForOrgAsync(wsKey, org, ct);

    private async Task<JsonDocument> ExecuteDriverAsync(
        OrgId org,
        RoomId? room,
        string slug,
        string payloadJson,
        IReadOnlyDictionary<string, string> env,
        McpSecretScrubber scrubber,
        int timeoutSeconds,
        int commandSeconds,
        CancellationToken ct,
        string? workspaceKeyOverride = null)
    {
        var wsKey = !string.IsNullOrWhiteSpace(workspaceKeyOverride)
            ? workspaceKeyOverride
            : WorkspaceKey.ForMcp(org.Value, slug);
        using var window = await OpenWindowAsync(wsKey, org, room, ct);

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
            run = await _sandbox.RunAsync(wsKey, request, ct);
        }
        catch (SandboxUnavailableException ex)
        {
            throw new McpClientException(scrubber.Scrub(ex.Message));
        }

        return ParseDriverOutput(run, scrubber);
    }

    internal static string BuildShellCommand() =>
        $"python3 -I -u -c '{DriverScript.Replace("'", "'\"'\"'")}'";

    internal static JsonDocument ParseDriverOutput(RunResult run, McpSecretScrubber? scrubber = null)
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
                var scrubbedErr = McpTextSanitizer.Sanitize(scrubber is not null ? scrubber.Scrub(err) : err);
                throw new McpClientException(string.IsNullOrWhiteSpace(scrubbedErr) ? "The MCP stdio server failed." : scrubbedErr);
            }
        }

        if (run.TimedOut)
            throw new McpClientException("Timed out waiting for the MCP stdio server inside the sandbox.");

        var stderr = (run.Stderr ?? "").Trim();
        if (scrubber is not null)
            stderr = scrubber.Scrub(stderr);
        if (stderr.Length > 400) stderr = stderr[^400..];
        throw new McpClientException(string.IsNullOrEmpty(stderr)
            ? $"The MCP sandbox runner exited unexpectedly ({run.End}, code {run.ExitCode})."
            : $"The MCP sandbox runner failed: {stderr}");
    }

    private static McpCallResult ParseCallResult(JsonElement resEl)
    {
        var isError = resEl.TryGetProperty("isError", out var errProp)
            && errProp.ValueKind == JsonValueKind.True;
        var payload = McpJsonRpc.ExtractCallPayload(resEl);
        return new McpCallResult(
            isError,
            payload.Text,
            payload.Images.Count > 0 ? payload.Images : null,
            payload.StructuredContentJson,
            payload.CardJsons.Count > 0 ? payload.CardJsons : null);
    }

    private static string GenerateAuthToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static string BreakerKey(SessionKey k) => $"{k.OrgId:N}:{(k.RoomId?.ToString("N") ?? "org")}:{k.Slug}";

    private static string ComputeConfigFingerprint(
        string command,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string>? plainEnv,
        IReadOnlyDictionary<string, string>? secretEnv,
        bool allowElicitation)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        void AppendString(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            Span<byte> len = stackalloc byte[4];
            BitConverter.TryWriteBytes(len, bytes.Length);
            hash.AppendData(len);
            hash.AppendData(bytes);
        }

        void AppendMap(IReadOnlyDictionary<string, string>? map)
        {
            if (map is null || map.Count == 0)
            {
                AppendString("#0");
                return;
            }
            AppendString($"#{map.Count}");
            foreach (var (k, v) in map.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                AppendString(k);
                AppendString(v);
            }
        }

        AppendString(DriverScript);
        AppendString(allowElicitation ? "elicit:1" : "elicit:0");
        AppendString(command);
        AppendString($"args:{args.Count}");
        foreach (var a in args) AppendString(a);
        AppendMap(plainEnv);
        AppendMap(secretEnv);

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task DisposeTransportAsync(Stream? stream, StreamReader? reader, StreamWriter? writer)
    {
        try { writer?.Dispose(); } catch { }
        try { reader?.Dispose(); } catch { }
        if (stream is not null)
        {
            try { await stream.DisposeAsync(); } catch { }
        }
    }

    private readonly record struct SessionKey(Guid OrgId, Guid? RoomId, string Slug);

    private sealed class SessionSlot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public LiveSession? Live { get; set; }
        public bool Removed { get; set; }
    }

    private sealed class LiveSession(
        string workspaceKey,
        int port,
        string authToken,
        int remotePid,
        string configFingerprint,
        DateTimeOffset lastUsedAt)
    {
        public string WorkspaceKey { get; } = workspaceKey;
        public int Port { get; } = port;
        public string AuthToken { get; } = authToken;
        public int RemotePid { get; } = remotePid;
        public string ConfigFingerprint { get; } = configFingerprint;
        public DateTimeOffset LastUsedAt { get; set; } = lastUsedAt;

        public Stream? Stream { get; private set; }
        public StreamReader? Reader { get; private set; }
        public StreamWriter? Writer { get; private set; }
        public bool HasOpenStream => Stream is not null && Reader is not null && Writer is not null;

        public void AttachTransport(Stream stream, StreamReader reader, StreamWriter writer)
        {
            Stream = stream;
            Reader = reader;
            Writer = writer;
        }

        public async Task CloseTransportAsync()
        {
            var s = Stream;
            var r = Reader;
            var w = Writer;
            Stream = null;
            Reader = null;
            Writer = null;
            await DisposeTransportAsync(s, r, w);
        }
    }
}
