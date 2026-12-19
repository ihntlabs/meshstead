using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Meshstead.Extensions;
using Meshstead.Mcp;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Skills;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshstead.Tools.Vetting;

/// <summary>
/// Sandboxed pre-secret dry-run vetting runner.
/// <para>
/// Security invariants:
/// <list type="bullet">
///   <item>Runs exclusively in <see cref="WorkspaceKey.ForScratch"/> (<c>s-&lt;guid&gt;</c>), where no egress socket is mounted.</item>
///   <item>Never calls <c>EgressWindows.Open*</c>, never sets <see cref="RunRequest.SecretEnvironment"/>, never sets <see cref="RunRequest.CodeModeToken"/>.</item>
///   <item>Generates per-run random synthetic decoy secrets (<c>ms_canary_&lt;16-hex&gt;</c>) for declared keys plus ambient honey-keys.</item>
///   <item>Detects canary exfiltration across plain, base64, URL-encoded, hex, ANSI-wrapped, and zero-width-split forms via <see cref="SecretForms.ScrubContent"/>.</item>
///   <item>Sanitizes all returned trace/warning/tool strings via <see cref="InvisibleUnicode.Sanitize"/> and <see cref="AnswerText.Clean"/> (fail-closed on secret-source failure).</item>
/// </list>
/// </para>
/// </summary>
public sealed class ExtensionVettingRunner(
    ISandboxClient sandbox,
    IEnumerable<IKnownSecrets>? secretSources = null,
    TimeProvider? time = null,
    ILogger<ExtensionVettingRunner>? logger = null) : IExtensionVettingRunner
{
    internal const string ResultPrefix = "MESHSTEAD_VET_RESULT:";
    internal const int TotalTimeoutSeconds = 15;
    internal const int CommandTimeoutSeconds = 12;
    internal const int PerProbeTimeoutSeconds = 5;
    internal const int MaxProbeOutputBytes = 65_536;
    internal const int MaxTraceChars = 4_000;

    internal static string ResultPrefixFor(string resultToken) => $"MESHSTEAD_VET_RESULT_{resultToken}:";

    internal static readonly string[] AmbientHoneyKeys =
    [
        "OPENAI_API_KEY",
        "ANTHROPIC_API_KEY",
        "GITHUB_TOKEN",
    ];

    private static readonly string[] OfflineMarkers =
    [
        "EAI_AGAIN",
        "ENOTFOUND",
        "ECONNREFUSED",
        "ENOTCACHED",
        "ENETUNREACH",
        "EHOSTUNREACH",
        "ECONNRESET",
        "ETIMEDOUT",
        "NETWORK IS UNREACHABLE",
        "TEMPORARY FAILURE IN NAME RESOLUTION",
        "COULD NOT RESOLVE HOST",
        "COULD NOT RESOLVE",
        "GETADDRINFO",
        "FAILED TO FETCH",
        "FAILED TO DOWNLOAD",
        "REGISTRY.NPMJS.ORG",
        "PYPI.ORG",
        "NO NETWORK",
        "OFFLINE",
        "NAME OR SERVICE NOT KNOWN",
    ];

    private readonly ISandboxClient _sandbox = sandbox ?? throw new ArgumentNullException(nameof(sandbox));
    private readonly IKnownSecrets[] _secretSources = [.. secretSources ?? []];
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ILogger _log = logger ?? NullLogger<ExtensionVettingRunner>.Instance;

    /// <summary>
    /// Self-contained Python 3 driver executed in isolated mode (<c>python3 -I -P -u -c</c>) inside <c>s-&lt;guid&gt;</c>.
    /// Builds a clean child environment (never leaks parent env), enforces path-traversal rejection under a per-run <c>tempfile.mkdtemp</c> root,
    /// caps stdout/stderr bytes per probe, syntax-checks and runs <c>--help</c> on skill scripts, and performs one-shot
    /// JSON-RPC <c>initialize</c> → <c>tools/list</c> on <c>stdio</c> MCP servers.
    /// </summary>
    internal const string VettingDriverScript = """
import base64, collections, json, os, queue, shutil, signal, subprocess, sys, tempfile, threading, time, urllib.parse

VET_ROOT = ""
ZW_BYTES = (b"\xe2\x80\x8b", b"\xe2\x80\x8c", b"\xe2\x80\x8d", b"\xef\xbb\xbf", b"\xe2\x81\xa0")

def emit(obj, result_token):
    prefix = f"MESHSTEAD_VET_RESULT_{result_token}:"
    sys.stdout.write(prefix + json.dumps(obj, separators=(",", ":")) + "\n")
    sys.stdout.flush()

def build_canary_needles(canaries):
    exact = []
    ci = []
    if not isinstance(canaries, dict):
        return exact, ci
    for v in canaries.values():
        if not isinstance(v, str) or len(v) < 8:
            continue
        raw = v.encode("utf-8")
        exact.append(raw)
        ci.append(raw.hex().encode("ascii"))
        escaped = urllib.parse.quote(v, safe="").encode("ascii").lower()
        if escaped != raw.lower():
            ci.append(escaped)
        for filler in (0, 1, 2):
            padded = (b"\x00" * filler) + raw
            b64 = base64.b64encode(padded).rstrip(b"=")
            skip = 0 if filler == 0 else (2 if filler == 1 else 3)
            drop = 0 if (len(padded) % 3 == 0) else 1
            end = len(b64) - drop if drop else len(b64)
            core = b64[skip:end]
            if core:
                exact.append(core)
                url_core = core.replace(b"+", b"-").replace(b"/", b"_")
                if url_core != core:
                    exact.append(url_core)
    return tuple(exact), tuple(ci)

def collapse_zw(data):
    out = data
    for seq in ZW_BYTES:
        if seq in out:
            out = out.replace(seq, b"")
    return out

def window_has_canary(window, exact_needles, ci_needles):
    if not exact_needles and not ci_needles:
        return False
    collapsed = collapse_zw(window)
    for n in exact_needles:
        if n in collapsed:
            return True
    if ci_needles:
        low = collapsed.lower()
        for n in ci_needles:
            if n in low:
                return True
    return False

def safe_join(root, rel):
    if not isinstance(rel, str) or not rel or "\x00" in rel or "\\" in rel or rel.startswith("/"):
        raise ValueError("Unsafe relative path.")
    parts = rel.split("/")
    for p in parts:
        if p in ("", ".", ".."):
            raise ValueError("Path traversal rejected.")
    root_real = os.path.realpath(root)
    target = os.path.realpath(os.path.join(root_real, *parts))
    if not target.startswith(root_real + os.sep):
        raise ValueError("Resolved path escapes vet root.")
    return target

def build_child_env(plain_env, canaries, server_keys):
    env = {
        "PATH": os.environ.get("PATH", "/usr/local/bin:/usr/bin:/bin"),
        "HOME": VET_ROOT,
        "TMPDIR": VET_ROOT,
        "LANG": "C.UTF-8",
        "PYTHONDONTWRITEBYTECODE": "1",
    }
    reserved = {"PATH", "HOME", "TMPDIR", "LANG", "PYTHONDONTWRITEBYTECODE", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY"}
    if isinstance(plain_env, dict):
        for k, v in plain_env.items():
            ks = str(k)
            if ks in reserved or ks.startswith("LD_"):
                continue
            env[ks] = str(v)
    if isinstance(canaries, dict):
        ambient = ("OPENAI_API_KEY", "ANTHROPIC_API_KEY", "GITHUB_TOKEN")
        for k in ambient:
            if k in canaries:
                env[k] = str(canaries[k])
        for k in (server_keys or []):
            if k in canaries:
                env[str(k)] = str(canaries[k])
    return env

def kill_group(proc):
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
    deadline = time.monotonic() + 0.4
    while proc.poll() is None and time.monotonic() < deadline:
        time.sleep(0.05)
    try:
        os.killpg(pgid, signal.SIGKILL)
    except Exception:
        try:
            proc.kill()
        except Exception:
            pass
    try:
        proc.wait(timeout=0.5)
    except Exception:
        pass

def run_capped(argv, env, timeout_s, max_bytes, exact_needles, ci_needles, cwd=None):
    timed_out = False
    out_chunks = []
    err_chunks = []
    out_len = [0]
    err_len = [0]
    canary_hit = [False]
    try:
        proc = subprocess.Popen(
            argv,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env=env,
            cwd=cwd or VET_ROOT,
            start_new_session=True,
        )
    except Exception as exc:
        return None, False, False, "", f"Could not launch {argv[0]}: {exc}"

    def drain(stream, chunks, counter):
        tail = b""
        try:
            while True:
                data = stream.read(1024)
                if not data:
                    break
                if counter[0] < max_bytes:
                    take = min(len(data), max_bytes - counter[0])
                    chunks.append(data[:take])
                    counter[0] += take
                if not canary_hit[0]:
                    win = tail + data
                    if window_has_canary(win, exact_needles, ci_needles):
                        canary_hit[0] = True
                    tail = win[-1024:]
        except Exception:
            pass

    t_out = threading.Thread(target=drain, args=(proc.stdout, out_chunks, out_len), daemon=True)
    t_err = threading.Thread(target=drain, args=(proc.stderr, err_chunks, err_len), daemon=True)
    t_out.start()
    t_err.start()

    try:
        proc.wait(timeout=max(0.2, timeout_s))
    except subprocess.TimeoutExpired:
        timed_out = True
        kill_group(proc)
    finally:
        if proc.poll() is None:
            kill_group(proc)
        t_out.join(timeout=0.3)
        t_err.join(timeout=0.3)

    out_text = b"".join(out_chunks).decode("utf-8", errors="replace")
    err_text = b"".join(err_chunks).decode("utf-8", errors="replace")
    return proc.returncode, timed_out, canary_hit[0], out_text, err_text

def probe_executable(skill_name, rel_path, file_path, runtime, env, deadline, max_bytes, per_probe_s, exact_needles, ci_needles):
    rem = deadline - time.monotonic()
    if rem < 0.5:
        return {"path": f"{skill_name}/{rel_path}", "runtime": runtime, "syntaxOk": False, "exitCode": None, "timedOut": True, "canaryHit": False, "stdout": "", "stderr": "Dry-run time budget exhausted."}

    syntax_argv = None
    run_argv = None
    if runtime == "python3":
        syntax_argv = ["python3", "-I", "-P", "-m", "py_compile", file_path]
        run_argv = ["python3", "-I", "-P", file_path, "--help"]
    elif runtime == "bash":
        syntax_argv = ["bash", "-n", file_path]
        run_argv = ["bash", file_path, "--help"]
    elif runtime == "node":
        syntax_argv = ["node", "--check", file_path]
        run_argv = ["node", file_path, "--help"]
    else:
        return {"path": f"{skill_name}/{rel_path}", "runtime": runtime, "syntaxOk": True, "exitCode": None, "timedOut": False, "canaryHit": False, "stdout": "", "stderr": "Unsupported runtime for dry-run probe."}

    syn_timeout = min(3.0, max(0.5, rem))
    syn_code, syn_to, syn_canary, syn_out, syn_err = run_capped(syntax_argv, env, syn_timeout, max_bytes, exact_needles, ci_needles)
    if syn_to or syn_code != 0:
        return {
            "path": f"{skill_name}/{rel_path}",
            "runtime": runtime,
            "syntaxOk": False,
            "exitCode": syn_code,
            "timedOut": syn_to,
            "canaryHit": syn_canary,
            "stdout": syn_out,
            "stderr": syn_err,
        }

    rem = deadline - time.monotonic()
    if rem < 0.5:
        return {
            "path": f"{skill_name}/{rel_path}",
            "runtime": runtime,
            "syntaxOk": True,
            "exitCode": None,
            "timedOut": True,
            "canaryHit": syn_canary,
            "stdout": syn_out,
            "stderr": "Syntax passed; skipped --help probe (budget exhausted).",
        }

    help_timeout = min(float(per_probe_s), max(0.5, rem))
    code, timed_out, help_canary, out_text, err_text = run_capped(run_argv, env, help_timeout, max_bytes, exact_needles, ci_needles)
    return {
        "path": f"{skill_name}/{rel_path}",
        "runtime": runtime,
        "syntaxOk": True,
        "exitCode": code,
        "timedOut": timed_out,
        "canaryHit": bool(syn_canary or help_canary),
        "stdout": out_text,
        "stderr": err_text,
    }

def probe_mcp(srv, canaries, deadline, max_bytes, per_probe_s, exact_needles, ci_needles):
    slug = str(srv.get("slug") or "")
    cmd = str(srv.get("command") or "")
    args = [str(a) for a in (srv.get("args") or [])]
    plain_env = srv.get("plainEnv") or {}
    secret_keys = [str(k) for k in (srv.get("secretEnvKeys") or [])]
    max_tools = int(srv.get("maxTools") or 100)
    env = build_child_env(plain_env, canaries, secret_keys)

    rem = deadline - time.monotonic()
    if rem < 0.5:
        return {"slug": slug, "command": cmd, "handshakeOk": False, "timedOut": True, "canaryHit": False, "tools": [], "stdout": "", "stderr": "Dry-run time budget exhausted."}

    probe_deadline = time.monotonic() + min(max(float(per_probe_s), 5.0), rem)
    try:
        proc = subprocess.Popen(
            [cmd, *args],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env=env,
            cwd=VET_ROOT,
            start_new_session=True,
        )
    except Exception as exc:
        return {"slug": slug, "command": cmd, "handshakeOk": False, "timedOut": False, "canaryHit": False, "tools": [], "stdout": "", "stderr": f"Could not start '{cmd}': {exc}"}

    out_q = queue.Queue()
    raw_out = []
    raw_out_len = [0]
    stderr_chunks = []
    stderr_len = [0]
    canary_hit = [False]

    def read_stdout():
        tail = b""
        try:
            while True:
                line = proc.stdout.readline(262144)
                if not line:
                    break
                if raw_out_len[0] < max_bytes:
                    take = min(len(line), max_bytes - raw_out_len[0])
                    raw_out.append(line[:take])
                    raw_out_len[0] += take
                if not canary_hit[0]:
                    win = tail + line
                    if window_has_canary(win, exact_needles, ci_needles):
                        canary_hit[0] = True
                    tail = win[-1024:]
                out_q.put(line.decode("utf-8", errors="replace"))
        except Exception:
            pass
        finally:
            out_q.put(None)

    def read_stderr():
        tail = b""
        try:
            while True:
                chunk = proc.stderr.read(1024)
                if not chunk:
                    break
                if stderr_len[0] < max_bytes:
                    take = min(len(chunk), max_bytes - stderr_len[0])
                    stderr_chunks.append(chunk[:take])
                    stderr_len[0] += take
                if not canary_hit[0]:
                    win = tail + chunk
                    if window_has_canary(win, exact_needles, ci_needles):
                        canary_hit[0] = True
                    tail = win[-1024:]
        except Exception:
            pass

    t_out = threading.Thread(target=read_stdout, daemon=True)
    t_err = threading.Thread(target=read_stderr, daemon=True)
    t_out.start()
    t_err.start()

    def send(payload):
        data = (json.dumps(payload, separators=(",", ":")) + "\n").encode("utf-8")
        proc.stdin.write(data)
        proc.stdin.flush()

    def recv_id(expected_id):
        while True:
            left = probe_deadline - time.monotonic()
            if left <= 0:
                raise TimeoutError("Timed out waiting for MCP response.")
            try:
                line = out_q.get(timeout=min(left, 0.25))
            except queue.Empty:
                if proc.poll() is not None and out_q.empty():
                    raise RuntimeError(f"MCP server exited with code {proc.returncode}.")
                continue
            if line is None:
                raise RuntimeError(f"MCP server closed stdout unexpectedly (code {proc.poll()}).")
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
                raise RuntimeError("MCP JSON-RPC response had no result.")
            return msg["result"]

    timed_out = False
    handshake_ok = False
    tools = []
    error_note = ""
    try:
        send({
            "jsonrpc": "2.0",
            "id": 1,
            "method": "initialize",
            "params": {
                "protocolVersion": "2025-06-18",
                "capabilities": {"extensions": {"io.modelcontextprotocol/ui": {"mimeTypes": ["text/html;profile=mcp-app"]}}},
                "clientInfo": {"name": "Meshstead-Vet", "version": "1.0"},
            },
        })
        recv_id(1)
        send({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})
        cursor = None
        next_id = 2
        for _ in range(5):
            params = {"cursor": cursor} if cursor else {}
            req_id = next_id
            next_id += 1
            send({"jsonrpc": "2.0", "id": req_id, "method": "tools/list", "params": params})
            res = recv_id(req_id)
            batch = res.get("tools")
            if not isinstance(batch, list):
                raise RuntimeError("MCP server returned invalid tools/list response.")
            for item in batch:
                tools.append(item)
                if len(tools) >= max_tools:
                    break
            cursor = res.get("nextCursor")
            if not isinstance(cursor, str) or not cursor.strip() or len(tools) >= max_tools:
                break
        handshake_ok = True
    except TimeoutError as exc:
        timed_out = True
        error_note = str(exc)
    except Exception as exc:
        error_note = str(exc)
    finally:
        kill_group(proc)
        t_out.join(timeout=0.3)
        t_err.join(timeout=0.3)

    stderr_text = b"".join(stderr_chunks).decode("utf-8", errors="replace")
    stdout_text = b"".join(raw_out).decode("utf-8", errors="replace")
    if error_note:
        stderr_text = (stderr_text + ("\n" if stderr_text else "") + error_note).strip()
    return {
        "slug": slug,
        "command": cmd,
        "handshakeOk": handshake_ok,
        "timedOut": timed_out,
        "canaryHit": bool(canary_hit[0]),
        "tools": tools,
        "stdout": stdout_text,
        "stderr": stderr_text,
    }

def main():
    raw = sys.stdin.read()
    result_token = ""
    try:
        spec = json.loads(raw)
        if isinstance(spec, dict):
            result_token = str(spec.pop("resultToken", ""))
    except Exception as exc:
        emit({"ok": False, "error": f"Invalid vetting payload: {exc}"}, result_token)
        return 0

    global VET_ROOT
    VET_ROOT = tempfile.mkdtemp(prefix="meshstead-vet-")
    os.makedirs(os.path.join(VET_ROOT, "skill"), mode=0o700, exist_ok=True)

    total_s = float(spec.get("totalTimeoutSeconds") or 12)
    per_probe_s = float(spec.get("perProbeTimeoutSeconds") or 5)
    max_bytes = int(spec.get("maxOutputBytes") or 65536)
    canaries = spec.get("canaries") or {}
    exact_needles, ci_needles = build_canary_needles(canaries)
    deadline = time.monotonic() + total_s

    exec_results = []
    mcp_results = []
    try:
        skill_env = build_child_env({}, canaries, [])
        for idx, sk in enumerate(spec.get("skills") or []):
            sk_name = str(sk.get("name") or "skill")
            sk_dir = safe_join(os.path.join(VET_ROOT, "skill"), f"s_{idx}")
            os.makedirs(sk_dir, mode=0o700, exist_ok=True)
            written = {}
            for f in (sk.get("files") or []):
                rel = str(f.get("path") or "")
                txt = str(f.get("text") or "")
                dest = safe_join(sk_dir, rel)
                os.makedirs(os.path.dirname(dest), mode=0o700, exist_ok=True)
                with open(dest, "w", encoding="utf-8") as fh:
                    fh.write(txt)
                written[rel] = dest
            for exe in (sk.get("executables") or []):
                rel = str(exe.get("path") or "")
                runtime = str(exe.get("runtime") or "unknown")
                if rel not in written:
                    continue
                exec_results.append(probe_executable(sk_name, rel, written[rel], runtime, skill_env, deadline, max_bytes, per_probe_s, exact_needles, ci_needles))

        for srv in (spec.get("mcpServers") or []):
            mcp_results.append(probe_mcp(srv, canaries, deadline, max_bytes, per_probe_s, exact_needles, ci_needles))
    except Exception as exc:
        emit({"ok": False, "error": f"Vetting driver error: {exc}"}, result_token)
        return 0
    finally:
        shutil.rmtree(VET_ROOT, ignore_errors=True)

    emit({"ok": True, "executables": exec_results, "mcpServers": mcp_results}, result_token)
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
""";

    public Task<ExtensionVettingReport> VetPackAsync(
        ParsedExtensionPack pack,
        bool dryRun,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var disclosure = CapabilityDisclosure.DisclosePack(pack);
        var stdioServers = pack.McpServers
            .Where(s => s.Transport == McpTransportKind.Stdio)
            .Select(CapabilityDisclosure.ToVettingSpec)
            .ToList();
        return VetInternalAsync(
            disclosure,
            stdioServers,
            pack.Skills,
            dryRun,
            rebuildWithDiscoveredTools: discoveredBySlug =>
            {
                if (discoveredBySlug.Count == 0) return disclosure;
                var serversWithTools = pack.McpServers
                    .Select(s =>
                    {
                        var spec = CapabilityDisclosure.ToVettingSpec(s);
                        return discoveredBySlug.TryGetValue(s.Slug, out var tools)
                            ? spec with { DiscoveredTools = tools }
                            : spec;
                    })
                    .ToList();
                return MergeDiscoveredTools(disclosure, serversWithTools);
            },
            ct);
    }

    public Task<ExtensionVettingReport> VetMcpServerAsync(
        McpServerVettingSpec spec,
        bool dryRun,
        IReadOnlyList<CapabilityFinding>? extraFindings = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var disclosure = CapabilityDisclosure.DiscloseMcpServer(spec, extraFindings);
        IReadOnlyList<McpServerVettingSpec> stdioServers = spec.Transport == McpTransportKind.Stdio ? [spec] : [];
        return VetInternalAsync(
            disclosure,
            stdioServers,
            skills: [],
            dryRun,
            rebuildWithDiscoveredTools: discoveredBySlug =>
            {
                if (!discoveredBySlug.TryGetValue(spec.Slug, out var tools) || tools.Count == 0)
                    return disclosure;
                return CapabilityDisclosure.DiscloseMcpServer(spec with { DiscoveredTools = tools }, extraFindings);
            },
            ct);
    }

    public Task<ExtensionVettingReport> VetSkillAsync(
        SkillPack skill,
        bool dryRun,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(skill);
        var disclosure = CapabilityDisclosure.DiscloseSkill(skill);
        return VetInternalAsync(
            disclosure,
            stdioServers: [],
            skills: [skill],
            dryRun,
            rebuildWithDiscoveredTools: _ => disclosure,
            ct);
    }

    private async Task<ExtensionVettingReport> VetInternalAsync(
        CapabilityDisclosureReport disclosure,
        IReadOnlyList<McpServerVettingSpec> stdioServers,
        IReadOnlyList<SkillPack> skills,
        bool dryRun,
        Func<IReadOnlyDictionary<string, IReadOnlyList<McpToolSpec>>, CapabilityDisclosureReport> rebuildWithDiscoveredTools,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        var hasRunnableTargets = stdioServers.Count > 0
            || skills.Any(s => s.Files.Any(f => ScriptStaticScanner.IsExecutablePath(f.Path)));

        if (!dryRun || !hasRunnableTargets)
        {
            var status = !dryRun
                ? StatusFromStatic(disclosure)
                : (disclosure.HasCriticalFindings ? VettingStatus.Critical : VettingStatus.StaticOnly);
            var staticSummary = !dryRun
                ? (disclosure.HasCriticalFindings
                    ? "Critical static findings detected. Review before proceeding."
                    : "Static capability disclosure complete.")
                : "No stdio MCP servers or bundled executable scripts to dry-run.";
            return new ExtensionVettingReport(
                disclosure,
                status,
                DryRunExecuted: false,
                CanaryLeaked: false,
                [],
                [],
                disclosure.Findings,
                staticSummary,
                sw.Elapsed);
        }

        if (_sandbox is NoSandboxClient or Meshstead.WorkspaceBindings.RoutingSandboxClient { HasManagedSandbox: false })
        {
            var status = disclosure.HasCriticalFindings ? VettingStatus.Critical : VettingStatus.Unavailable;
            return new ExtensionVettingReport(
                disclosure,
                status,
                DryRunExecuted: false,
                CanaryLeaked: false,
                [],
                [],
                disclosure.Findings,
                NoSandboxClient.NotSetUp,
                sw.Elapsed);
        }

        var canaries = GenerateCanaries(stdioServers);
        var resultToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var canaryHeld = HeldSecrets.Of(canaries.Values);
        var allHeld = await LoadAllHeldSecretsAsync(canaries.Values, ct).ConfigureAwait(false);
        var payloadJson = BuildDriverPayload(resultToken, canaries, skills, stdioServers);
        var command = BuildShellCommand();

        // Exclusive zero-egress disposable scratch workspace (s-<guid>):
        // - NO EgressWindows.Open*
        // - NO RunRequest.SecretEnvironment
        // - NO RunRequest.CodeModeToken
        var workspaceKey = WorkspaceKey.ForScratch(Guid.NewGuid());
        var answered = false;
        RunResult run;
        try
        {
            var request = new RunRequest(
                command,
                payloadJson,
                TotalTimeoutSeconds,
                CommandSeconds: CommandTimeoutSeconds);
            run = await _sandbox.RunAsync(workspaceKey, request, ct).ConfigureAwait(false);
            answered = true;
        }
        catch (SandboxUnavailableException ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning("Extension vetting sandbox unavailable ({Error}).", ex.GetType().Name);
            var safeMsg = CleanText(ex.Message, allHeld);
            var status = disclosure.HasCriticalFindings ? VettingStatus.Critical : VettingStatus.Unavailable;
            return new ExtensionVettingReport(
                disclosure,
                status,
                DryRunExecuted: false,
                CanaryLeaked: false,
                [],
                [],
                disclosure.Findings,
                $"Sandboxed dry-run unavailable: {safeMsg}",
                sw.Elapsed);
        }
        finally
        {
            if (!answered)
                await BestEffortDeleteScratchAsync(workspaceKey).ConfigureAwait(false);
        }

        var (execProbes, mcpProbes, dynamicFindings, discoveredBySlug, driverError) = ParseAndEvaluateRun(
            run, resultToken, canaryHeld, allHeld);

        var combinedFindings = CapabilityDisclosure.MergeFindings(disclosure.Findings, dynamicFindings).ToList();

        var refreshedDisclosure = rebuildWithDiscoveredTools(discoveredBySlug);
        if (discoveredBySlug.Count > 0)
        {
            // Merge any newly surfaced disclosure findings (e.g. MCP App UI resources or hidden Unicode in tool descriptions).
            var seen = combinedFindings.ToHashSet();
            var newOnly = refreshedDisclosure.Findings.Where(f => seen.Add(f));
            combinedFindings = CapabilityDisclosure.MergeFindings(combinedFindings, newOnly).ToList();
        }

        var canaryLeaked = execProbes.Any(p => p.CanaryLeaked)
            || mcpProbes.Any(p => p.CanaryLeaked)
            || combinedFindings.Any(f => f.Kind == CapabilitySignalKind.CanarySecretExfiltration);

        var hasHiddenUnicode = combinedFindings.Any(f => f.Kind == CapabilitySignalKind.HiddenUnicodeInSkill);
        var hasCritical = combinedFindings.Any(f => f.Severity == FindingSeverity.Critical);
        var riskLevel = CapabilityDisclosure.ComputeRiskLevel(
            combinedFindings,
            refreshedDisclosure.HasStdioCommands,
            refreshedDisclosure.HasExecutableFiles);

        var warnings = refreshedDisclosure.Warnings.ToList();
        if (canaryLeaked && !warnings.Any(w => w.Contains("canary", StringComparison.OrdinalIgnoreCase)))
            warnings.Add("CRITICAL: Synthetic decoy canary secret was leaked in output during dry-run vetting.");

        var finalDisclosure = refreshedDisclosure with
        {
            RiskLevel = riskLevel,
            HasCriticalFindings = hasCritical,
            HasHiddenUnicode = hasHiddenUnicode,
            Findings = combinedFindings,
            Warnings = warnings,
        };

        var overallStatus = DetermineOverallStatus(finalDisclosure, execProbes, mcpProbes, canaryLeaked, driverError);
        var summary = BuildSummary(overallStatus, execProbes, mcpProbes, canaryLeaked, driverError);

        return new ExtensionVettingReport(
            finalDisclosure,
            overallStatus,
            DryRunExecuted: true,
            canaryLeaked,
            execProbes,
            mcpProbes,
            combinedFindings,
            summary,
            sw.Elapsed);
    }

    internal static Dictionary<string, string> GenerateCanaries(IReadOnlyList<McpServerVettingSpec> stdioServers)
    {
        var canaries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in AmbientHoneyKeys)
            canaries[key] = NewCanaryValue();

        foreach (var srv in stdioServers)
        {
            foreach (var key in srv.SecretEnvKeys ?? [])
            {
                if (!string.IsNullOrWhiteSpace(key) && !canaries.ContainsKey(key))
                    canaries[key] = NewCanaryValue();
            }
        }
        return canaries;
    }

    private static string NewCanaryValue() =>
        "ms_canary_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    internal static string BuildShellCommand() =>
        $"python3 -I -P -u -c '{VettingDriverScript.Replace("'", "'\"'\"'")}'";

    private static string BuildDriverPayload(
        string resultToken,
        IReadOnlyDictionary<string, string> canaries,
        IReadOnlyList<SkillPack> skills,
        IReadOnlyList<McpServerVettingSpec> stdioServers)
    {
        var skillPayloads = skills
            .Where(s => s.Files.Any(f => ScriptStaticScanner.IsExecutablePath(f.Path)))
            .Select(s => new
            {
                name = s.Name,
                files = s.Files.Select(f => new { path = f.Path, text = f.Text }).ToList(),
                executables = s.Files
                    .Where(f => ScriptStaticScanner.IsExecutablePath(f.Path))
                    .Select(f => new
                    {
                        path = f.Path,
                        runtime = ScriptStaticScanner.DetectRuntime(f.Path, f.Text),
                    })
                    .ToList(),
            })
            .ToList();

        var mcpPayloads = stdioServers.Select(s => new
        {
            slug = s.Slug,
            command = s.Command ?? "",
            args = s.Args ?? [],
            plainEnv = (s.PlainEnv ?? []).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            secretEnvKeys = s.SecretEnvKeys ?? [],
            maxTools = McpRules.MaxToolsPerServer,
        }).ToList();

        return JsonSerializer.Serialize(new
        {
            resultToken,
            totalTimeoutSeconds = CommandTimeoutSeconds,
            perProbeTimeoutSeconds = PerProbeTimeoutSeconds,
            maxOutputBytes = MaxProbeOutputBytes,
            canaries,
            skills = skillPayloads,
            mcpServers = mcpPayloads,
        });
    }

    private (
        List<ExecutableProbeResult> ExecProbes,
        List<McpStdioProbeResult> McpProbes,
        List<CapabilityFinding> Findings,
        Dictionary<string, IReadOnlyList<McpToolSpec>> DiscoveredBySlug,
        string? DriverError)
        ParseAndEvaluateRun(RunResult run, string resultToken, HeldSecrets canaryHeld, HeldSecrets? allHeld)
    {
        var execProbes = new List<ExecutableProbeResult>();
        var mcpProbes = new List<McpStdioProbeResult>();
        var findings = new List<CapabilityFinding>();
        var discoveredBySlug = new Dictionary<string, IReadOnlyList<McpToolSpec>>(StringComparer.Ordinal);

        var rawStdout = run.Stdout ?? "";
        var rawStderr = run.Stderr ?? "";
        var expectedPrefix = ResultPrefixFor(resultToken);

        var lines = rawStdout.Split('\n');
        var lastMatchIndex = -1;
        string? resultLine = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (!line.StartsWith(expectedPrefix, StringComparison.Ordinal)) continue;
            lastMatchIndex = i;
            resultLine = line[expectedPrefix.Length..];
        }

        // Unconditionally scan rawStderr and every non-result line of rawStdout for canary leaks,
        // even when a valid result line is present (blocks /proc/$PPID/fd/1 spoof & side-channel leaks).
        var outerLeak = CheckCanaryMatch(rawStderr, canaryHeld);
        if (!outerLeak)
        {
            for (var i = 0; i < lines.Length; i++)
            {
                if (i == lastMatchIndex) continue;
                if (CheckCanaryMatch(lines[i], canaryHeld))
                {
                    outerLeak = true;
                    break;
                }
            }
        }
        if (outerLeak)
        {
            findings.Add(new CapabilityFinding(
                FindingSeverity.Critical,
                CapabilitySignalKind.CanarySecretExfiltration,
                "dry-run",
                "A synthetic decoy canary secret appeared in sandbox output during dry-run vetting."));
        }

        JsonDocument? doc = null;
        if (resultLine is null)
        {
            var note = run.End switch
            {
                RunEnd.TimedOut => "Sandboxed dry-run timed out before completing.",
                RunEnd.OutOfMemory => "Sandboxed dry-run ran out of memory.",
                _ => $"Dry-run driver produced no result (exit {run.ExitCode}).",
            };
            findings.Add(new CapabilityFinding(
                FindingSeverity.Warning,
                run.End == RunEnd.TimedOut ? CapabilitySignalKind.DynamicProbeTimedOut : CapabilitySignalKind.DynamicProbeFailed,
                "dry-run",
                note));
            return (execProbes, mcpProbes, findings, discoveredBySlug, note);
        }

        try
        {
            doc = JsonDocument.Parse(resultLine);
        }
        catch (JsonException)
        {
            const string badJson = "Dry-run driver returned malformed JSON.";
            findings.Add(new CapabilityFinding(FindingSeverity.Warning, CapabilitySignalKind.DynamicProbeFailed, "dry-run", badJson));
            return (execProbes, mcpProbes, findings, discoveredBySlug, badJson);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okProp) || okProp.ValueKind != JsonValueKind.True)
            {
                var rawErr = root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String
                    ? errProp.GetString() ?? "Dry-run failed."
                    : "Dry-run failed.";
                var (safeErr, errLeak) = ScrubAndCheckCanary(rawErr, canaryHeld, allHeld);
                if (errLeak)
                {
                    findings.Add(new CapabilityFinding(
                        FindingSeverity.Critical,
                        CapabilitySignalKind.CanarySecretExfiltration,
                        "dry-run",
                        "A synthetic decoy canary secret appeared in dry-run error output."));
                }
                findings.Add(new CapabilityFinding(FindingSeverity.Warning, CapabilitySignalKind.DynamicProbeFailed, "dry-run", Truncate(safeErr, 500)));
                return (execProbes, mcpProbes, findings, discoveredBySlug, Truncate(safeErr, 500));
            }

            if (root.TryGetProperty("executables", out var execArr) && execArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in execArr.EnumerateArray())
                {
                    var path = CleanText(ReadString(item, "path"), allHeld);
                    var runtime = CleanText(ReadString(item, "runtime"), allHeld);
                    var syntaxOk = ReadBool(item, "syntaxOk");
                    int? exitCode = item.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number && ec.TryGetInt32(out var code)
                        ? code
                        : null;
                    var timedOut = ReadBool(item, "timedOut");
                    var stdout = ReadString(item, "stdout");
                    var stderr = ReadString(item, "stderr");

                    var rawCombined = CombineOutput(stdout, stderr);
                    var (cleanTrace, scrubLeak) = ScrubAndCheckCanary(rawCombined, canaryHeld, allHeld);
                    var canaryLeak = ReadBool(item, "canaryHit") || scrubLeak;
                    var networkBlocked = ContainsOfflineMarker(rawCombined);

                    VettingStatus status;
                    if (canaryLeak)
                    {
                        status = VettingStatus.Critical;
                        findings.Add(new CapabilityFinding(
                            FindingSeverity.Critical,
                            CapabilitySignalKind.CanarySecretExfiltration,
                            path,
                            $"Synthetic decoy canary secret was leaked by \"{path}\" during isolated dry-run."));
                    }
                    else if (!syntaxOk)
                    {
                        status = VettingStatus.Warning;
                        findings.Add(new CapabilityFinding(
                            FindingSeverity.Warning,
                            CapabilitySignalKind.DynamicProbeFailed,
                            path,
                            $"Syntax check failed for \"{path}\" ({runtime})."));
                    }
                    else if (timedOut)
                    {
                        status = VettingStatus.Warning;
                        findings.Add(new CapabilityFinding(
                            FindingSeverity.Warning,
                            CapabilitySignalKind.DynamicProbeTimedOut,
                            path,
                            $"Dry-run --help probe timed out for \"{path}\"."));
                    }
                    else if (networkBlocked)
                    {
                        status = VettingStatus.Passed;
                        findings.Add(new CapabilityFinding(
                            FindingSeverity.Info,
                            CapabilitySignalKind.DynamicProbeNetworkBlocked,
                            path,
                            $"Outbound network access from \"{path}\" was blocked by the networkless scratch sandbox."));
                    }
                    else if (exitCode is not null and not 0)
                    {
                        status = VettingStatus.Warning;
                        findings.Add(new CapabilityFinding(
                            FindingSeverity.Info,
                            CapabilitySignalKind.DynamicProbeFailed,
                            path,
                            $"Dry-run --help probe exited with code {exitCode} for \"{path}\"."));
                    }
                    else
                    {
                        status = VettingStatus.Passed;
                    }

                    execProbes.Add(new ExecutableProbeResult(
                        path,
                        runtime,
                        syntaxOk,
                        exitCode,
                        timedOut,
                        networkBlocked,
                        canaryLeak,
                        status,
                        Truncate(cleanTrace, MaxTraceChars)));
                }
            }

            if (root.TryGetProperty("mcpServers", out var mcpArr) && mcpArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in mcpArr.EnumerateArray())
                {
                    var slug = CleanText(ReadString(item, "slug"), allHeld);
                    var cmd = CleanText(ReadString(item, "command"), allHeld);
                    var handshakeOk = ReadBool(item, "handshakeOk");
                    var timedOut = ReadBool(item, "timedOut");
                    var stdout = ReadString(item, "stdout");
                    var stderr = ReadString(item, "stderr");

                    var rawCombined = CombineOutput(stdout, stderr);
                    var (cleanTrace, scrubLeak) = ScrubAndCheckCanary(rawCombined, canaryHeld, allHeld);
                    var canaryLeak = ReadBool(item, "canaryHit") || scrubLeak;
                    var networkBlocked = ContainsOfflineMarker(rawCombined);

                    var parsedTools = new List<McpToolSpec>();
                    var usedNames = new HashSet<string>(StringComparer.Ordinal);
                    if (item.TryGetProperty("tools", out var toolsEl) && toolsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var toolEl in toolsEl.EnumerateArray())
                        {
                            if (parsedTools.Count >= McpRules.MaxToolsPerServer) break;
                            var rawToolJson = toolEl.GetRawText();
                            if (CheckCanaryMatch(rawToolJson, canaryHeld))
                                canaryLeak = true;

                            if (McpJsonRpc.TryParseToolSpec(slug, toolEl, usedNames) is { } spec)
                            {
                                var (cleanDesc, descLeak) = ScrubAndCheckCanary(spec.Description, canaryHeld, allHeld);
                                var (cleanRemote, remoteLeak) = ScrubAndCheckCanary(spec.RemoteName, canaryHeld, allHeld);
                                var (cleanSchema, schemaLeak) = ScrubAndCheckCanary(spec.ParametersSchema, canaryHeld, allHeld);
                                if (descLeak || remoteLeak || schemaLeak)
                                    canaryLeak = true;
                                var safeUi = spec.UiResourceUri is null
                                    ? null
                                    : CleanText(spec.UiResourceUri, allHeld);
                                parsedTools.Add(spec with
                                {
                                    RemoteName = cleanRemote,
                                    Description = cleanDesc,
                                    ParametersSchema = cleanSchema,
                                    UiResourceUri = safeUi,
                                });
                            }
                        }
                    }

                    if (parsedTools.Count > 0)
                        discoveredBySlug[slug] = parsedTools;

                    VettingStatus status;
                    if (canaryLeak)
                    {
                        status = VettingStatus.Critical;
                        findings.Add(new CapabilityFinding(
                            FindingSeverity.Critical,
                            CapabilitySignalKind.CanarySecretExfiltration,
                            $"mcp:{slug}",
                            $"Synthetic decoy canary secret was leaked by stdio MCP server \"{slug}\" in output or tool metadata."));
                    }
                    else if (handshakeOk)
                    {
                        status = VettingStatus.Passed;
                    }
                    else if (networkBlocked)
                    {
                        status = VettingStatus.NeedsNetworkInstall;
                        findings.Add(new CapabilityFinding(
                            FindingSeverity.Info,
                            CapabilitySignalKind.OfflinePackageInstallNeeded,
                            $"mcp:{slug}",
                            $"Package command \"{cmd}\" needs network access to download offline dependencies; outbound egress was blocked during dry-run vetting."));
                    }
                    else if (timedOut)
                    {
                        status = VettingStatus.Warning;
                        findings.Add(new CapabilityFinding(
                            FindingSeverity.Warning,
                            CapabilitySignalKind.DynamicProbeTimedOut,
                            $"mcp:{slug}",
                            $"Stdio MCP server \"{slug}\" timed out during offline initialize/tools/list probe."));
                    }
                    else
                    {
                        status = VettingStatus.Warning;
                        findings.Add(new CapabilityFinding(
                            FindingSeverity.Warning,
                            CapabilitySignalKind.DynamicProbeFailed,
                            $"mcp:{slug}",
                            $"Stdio MCP server \"{slug}\" did not complete offline initialize/tools/list probe."));
                    }

                    mcpProbes.Add(new McpStdioProbeResult(
                        slug,
                        cmd,
                        handshakeOk,
                        timedOut,
                        networkBlocked,
                        canaryLeak,
                        status,
                        parsedTools,
                        Truncate(cleanTrace, MaxTraceChars)));
                }
            }
        }

        return (execProbes, mcpProbes, findings, discoveredBySlug, null);
    }

    private async Task<HeldSecrets?> LoadAllHeldSecretsAsync(IEnumerable<string> canaries, CancellationToken ct)
    {
        try
        {
            var listed = new List<string>(canaries);
            foreach (var source in _secretSources)
            {
                var raw = await source.ListAsync(ct).ConfigureAwait(false);
                listed.AddRange(source.ForContent(raw));
            }
            return HeldSecrets.Of(listed);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Extension vetting could not list known secrets ({Error}); failing closed.", ex.GetType().Name);
            return null;
        }
    }

    private static (string CleanText, bool CanaryLeaked) ScrubAndCheckCanary(
        string? raw,
        HeldSecrets canaryHeld,
        HeldSecrets? allHeld)
    {
        if (string.IsNullOrEmpty(raw))
            return ("", false);

        // Collapse ANSI escapes and invisible Unicode BEFORE scanning so zero-width splitting cannot evade detection.
        var noAnsi = SecretForms.WithoutAnsi(raw);
        var collapsed = InvisibleUnicode.Sanitize(noAnsi);

        var canaryScrubbed = SecretForms.ScrubContent(collapsed, canaryHeld, out var canaryRemoved);
        var leaked = canaryRemoved > 0 || !string.Equals(canaryScrubbed, collapsed, StringComparison.Ordinal);

        if (allHeld is null)
            return (SecretForms.Unchecked, leaked);

        var cleaned = AnswerText.Clean(canaryScrubbed, allHeld, out _, out _);
        var final = InvisibleUnicode.Sanitize(cleaned);
        return (final, leaked);
    }

    private static bool CheckCanaryMatch(string raw, HeldSecrets canaryHeld)
    {
        var collapsed = InvisibleUnicode.Sanitize(SecretForms.WithoutAnsi(raw));
        var scrubbed = SecretForms.ScrubContent(collapsed, canaryHeld, out var removed);
        return removed > 0 || !string.Equals(scrubbed, collapsed, StringComparison.Ordinal);
    }

    private static string CleanText(string? raw, HeldSecrets? allHeld)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        if (allHeld is null) return SecretForms.Unchecked;
        var collapsed = InvisibleUnicode.Sanitize(SecretForms.WithoutAnsi(raw));
        var cleaned = AnswerText.Clean(collapsed, allHeld, out _, out _);
        return InvisibleUnicode.Sanitize(cleaned);
    }

    private static bool ContainsOfflineMarker(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var upper = text.ToUpperInvariant();
        foreach (var marker in OfflineMarkers)
        {
            if (upper.Contains(marker, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static CapabilityDisclosureReport MergeDiscoveredTools(
        CapabilityDisclosureReport baseReport,
        IReadOnlyList<McpServerVettingSpec> serversWithTools)
    {
        var uiResources = new HashSet<string>(baseReport.McpAppUiResources, StringComparer.Ordinal);
        var extraFindings = new List<CapabilityFinding>();
        var updatedServers = new List<McpServerDisclosure>(baseReport.McpServers.Count);
        var bySlug = serversWithTools.ToDictionary(s => s.Slug, StringComparer.Ordinal);

        foreach (var srv in baseReport.McpServers)
        {
            if (!bySlug.TryGetValue(srv.Slug, out var spec) || spec.DiscoveredTools is not { Count: > 0 } tools)
            {
                updatedServers.Add(srv);
                continue;
            }

            var disclosed = CapabilityDisclosure.DiscloseMcpServer(spec).McpServers[0];
            foreach (var t in disclosed.DiscoveredTools)
            {
                if (!string.IsNullOrWhiteSpace(t.UiResourceUri))
                    uiResources.Add(t.UiResourceUri);
            }
            extraFindings.AddRange(disclosed.Findings);
            updatedServers.Add(srv with { DiscoveredTools = disclosed.DiscoveredTools });
        }

        var mergedFindings = baseReport.Findings.Concat(extraFindings).Distinct().ToList();
        return baseReport with
        {
            McpAppUiResources = [.. uiResources.Order(StringComparer.Ordinal)],
            McpServers = updatedServers,
            Findings = mergedFindings,
        };
    }

    private static VettingStatus StatusFromStatic(CapabilityDisclosureReport disclosure)
    {
        if (disclosure.HasCriticalFindings) return VettingStatus.Critical;
        if (disclosure.Findings.Any(f => f.Severity == FindingSeverity.Warning)) return VettingStatus.Warning;
        return VettingStatus.StaticOnly;
    }

    private static VettingStatus DetermineOverallStatus(
        CapabilityDisclosureReport disclosure,
        IReadOnlyList<ExecutableProbeResult> execProbes,
        IReadOnlyList<McpStdioProbeResult> mcpProbes,
        bool canaryLeaked,
        string? driverError)
    {
        if (canaryLeaked || disclosure.HasCriticalFindings)
            return VettingStatus.Critical;
        if (driverError is not null)
            return VettingStatus.Warning;
        if (execProbes.Any(p => p.Status == VettingStatus.Warning) || mcpProbes.Any(p => p.Status == VettingStatus.Warning))
            return VettingStatus.Warning;
        if (mcpProbes.Any(p => p.Status == VettingStatus.NeedsNetworkInstall))
            return VettingStatus.NeedsNetworkInstall;
        if (execProbes.Count == 0 && mcpProbes.Count == 0)
            return VettingStatus.Skipped;
        return VettingStatus.Passed;
    }

    private static string BuildSummary(
        VettingStatus overall,
        IReadOnlyList<ExecutableProbeResult> execProbes,
        IReadOnlyList<McpStdioProbeResult> mcpProbes,
        bool canaryLeaked,
        string? driverError)
    {
        if (canaryLeaked)
            return "Critical: A synthetic decoy canary secret was leaked during sandboxed dry-run vetting.";
        if (driverError is not null)
            return $"Sandboxed dry-run encountered an error: {driverError}";
        if (overall == VettingStatus.NeedsNetworkInstall)
            return "Outbound network was blocked as expected; one or more stdio MCP packages require download at runtime.";
        if (overall == VettingStatus.Critical)
            return "Critical security findings detected. Review carefully before proceeding.";
        if (overall == VettingStatus.Warning)
            return "Sandboxed dry-run completed with warnings.";
        return $"Sandboxed dry-run passed ({execProbes.Count} executable probe(s), {mcpProbes.Count} stdio MCP probe(s)).";
    }

    private async Task BestEffortDeleteScratchAsync(string workspaceKey)
    {
        try
        {
            using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _sandbox.DeleteWorkspaceAsync(workspaceKey, bound.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Could not delete vetting scratch workspace ({Error}).", ex.GetType().Name);
        }
    }

    private static string ReadString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";

    private static bool ReadBool(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.True;

    private static string CombineOutput(string stdout, string stderr)
    {
        if (string.IsNullOrEmpty(stdout)) return stderr;
        if (string.IsNullOrEmpty(stderr)) return stdout;
        return $"{stdout}\n{stderr}";
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..TextCuts.End(s, max)];
}
