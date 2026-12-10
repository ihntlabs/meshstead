using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Meshstead.Core.Tests.Egress;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshstead.Core.Tests.Mcp;

public class McpStdioClientTests
{
    private sealed class StubSandbox(
        Func<string, RunRequest, RunResult> onRun,
        Func<string, int, CancellationToken, Task<Stream>>? onOpenTcp = null) : ISandboxClient
    {
        public string? LastWorkspace { get; private set; }
        public RunRequest? LastRequest { get; private set; }
        public int RunCount { get; private set; }
        public int OpenTcpCount { get; private set; }

        public Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct)
        {
            RunCount++;
            LastWorkspace = workspace;
            LastRequest = request;
            return Task.FromResult(onRun(workspace, request));
        }

        public async Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct)
        {
            OpenTcpCount++;
            if (onOpenTcp is not null)
                return await onOpenTcp(workspace, port, ct);

            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex)
            {
                socket.Dispose();
                throw new PreviewPortClosedException($"Nothing is listening on port {port}: {ex.Message}");
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxStatus> StatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task StopAsync(string workspace, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> ids, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class AllowAllPolicies : IEgressPolicySource
    {
        public Task<EgressPolicy> ReadAsync(OrgId org, RoomId room, CancellationToken ct) =>
            Task.FromResult(new EgressPolicy(OrgOn: true));
    }

    private static async Task<RunResult> RunPythonDriverAsync(string stdinPayload, Dictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo("python3")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-I");
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(McpStdioClient.DriverScript);
        if (env is not null)
        {
            foreach (var (k, v) in env) psi.Environment[k] = v;
        }
        using var proc = Process.Start(psi)!;
        await proc.StandardInput.WriteAsync(stdinPayload);
        proc.StandardInput.Close();
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        return new RunResult(proc.ExitCode, stdout, stderr, RunEnd.Exited, false);
    }

    private static McpServer MakeServer(
        OrgId org,
        string slug,
        string command,
        IReadOnlyList<string> args,
        Dictionary<string, string>? plainEnv = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            OrgId = org.Value,
            Slug = slug,
            Name = slug,
            Transport = McpTransportKind.Stdio,
            Command = command,
            Args = [.. args],
            PlainEnv = plainEnv ?? new Dictionary<string, string>(),
            Enabled = true,
        };

    private static async Task WaitUntilDeadAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsProcessAlive(pid))
                return;
            await Task.Delay(50);
        }
        IsProcessAlive(pid).ShouldBeFalse($"Expected process {pid} to have exited within {timeout}.");
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        if (OperatingSystem.IsLinux())
        {
            var statPath = $"/proc/{pid}/stat";
            if (!File.Exists(statPath)) return false;
            try
            {
                var stat = File.ReadAllText(statPath);
                var rparen = stat.LastIndexOf(')');
                if (rparen > 0 && rparen + 2 < stat.Length && stat[rparen + 2] == 'Z')
                    return false;
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Fact]
    public void shell_command_fits_within_sandbox_limit()
    {
        var bytes = Encoding.UTF8.GetByteCount(McpStdioClient.BuildShellCommand());
        bytes.ShouldBeLessThanOrEqualTo(SandboxLimits.MaxCommandBytes);
    }

    [Fact]
    public async Task discover_and_call_forward_mcp_workspace_key_and_sealed_env_secrets()
    {
        var sandbox = new StubSandbox((_, req) =>
        {
            using var doc = JsonDocument.Parse(req.Stdin!);
            var op = doc.RootElement.GetProperty("op").GetString();
            if (op == "discover")
            {
                return new RunResult(0,
                    McpStdioClient.ResultPrefix + """{"ok":true,"tools":[{"name":"query_db","description":"Queries DB","inputSchema":{"type":"object","properties":{"sql":{"type":"string"}}},"annotations":{"readOnlyHint":true}}]}""",
                    "", RunEnd.Exited, false);
            }
            return new RunResult(0,
                McpStdioClient.ResultPrefix + """{"ok":true,"result":{"isError":false,"content":[{"type":"text","text":"rows=3"}]}}""",
                "", RunEnd.Exited, false);
        });

        var egress = new EgressWindows(new AllowAllPolicies());
        await using var client = new McpStdioClient(sandbox, egress);
        var org = new OrgId(Guid.NewGuid());
        var env = new Dictionary<string, string> { ["DB_TOKEN"] = "tok-123" };

        var discovered = await client.DiscoverToolsAsync(org, "my_db", "uvx", ["mcp-sqlite"], env, CancellationToken.None);
        sandbox.LastWorkspace.ShouldBe(WorkspaceKey.ForMcp(org.Value, "my_db"));
        sandbox.LastRequest!.SecretEnvironment.ShouldBe(env);
        discovered.Tools.Count.ShouldBe(1);
        discovered.Tools[0].ToolName.ShouldBe("mcp_my_db_query_db");
        discovered.Tools[0].Effect.ShouldBe(ToolEffect.Read);

        var server = MakeServer(org, "my_db", "uvx", ["mcp-sqlite"]);
        var call = await client.CallToolAsync(org, null, server, env, "query_db", """{"sql":"select 1"}""", CancellationToken.None);
        call.IsError.ShouldBeFalse();
        call.Content.ShouldBe("rows=3");
    }

    [Fact]
    public async Task python_driver_script_speaks_real_stdio_json_rpc_against_local_python_server()
    {
        const string fakeServerPy = """
import json, os, sys
for line in sys.stdin:
    line = line.strip()
    if not line:
        continue
    msg = json.loads(line)
    m = msg.get("method")
    if m == "initialize":
        print("non-json startup banner that should be skipped", flush=True)
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"protocolVersion":"2025-03-26","capabilities":{}}}), flush=True)
    elif m == "tools/list":
        cur = (msg.get("params") or {}).get("cursor")
        if not cur:
            print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"tools":[{"name":"echo_env","description":"Reads token","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":True}}],"nextCursor":"p2"}}), flush=True)
        else:
            print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"tools":[{"name":"wipe","description":"Deletes","inputSchema":{"type":"object"},"annotations":{"destructiveHint":True}}]}}), flush=True)
    elif m == "tools/call":
        name = msg["params"]["name"]
        arg = (msg["params"].get("arguments") or {}).get("msg", "")
        token = os.environ.get("TEST_MCP_SECRET", "")
        db_path = os.environ.get("SQLITE_PATH", "")
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"isError":False,"content":[{"type":"text","text":f"{name}:{arg}:{token}:{db_path}"}]}}), flush=True)
""";

        var sandbox = new StubSandbox((_, req) =>
            RunPythonDriverAsync(req.Stdin!, req.SecretEnvironment?.ToDictionary(kv => kv.Key, kv => kv.Value))
                .GetAwaiter().GetResult());
        await using var client = new McpStdioClient(sandbox, new EgressWindows(new AllowAllPolicies()));
        var org = new OrgId(Guid.NewGuid());
        var env = new Dictionary<string, string> { ["TEST_MCP_SECRET"] = "sec-val-42" };
        var plainEnv = new Dictionary<string, string> { ["SQLITE_PATH"] = "/data/app.db" };

        var sync = await client.DiscoverToolsAsync(org, "demo", "python3", ["-u", "-c", fakeServerPy], env, CancellationToken.None, plainEnv);
        sandbox.LastRequest!.SecretEnvironment.ShouldBe(env);
        sync.Tools.Select(t => t.ToolName).ShouldBe(["mcp_demo_echo_env", "mcp_demo_wipe"]);
        sync.Tools[0].Effect.ShouldBe(ToolEffect.Read);
        sync.Tools[1].Effect.ShouldBe(ToolEffect.Destructive);

        var server = MakeServer(org, "demo", "python3", ["-u", "-c", fakeServerPy], plainEnv);
        var res = await client.CallToolAsync(org, null, server, env, "echo_env", """{"msg":"hi"}""", CancellationToken.None, server.PlainEnv);
        sandbox.LastRequest!.SecretEnvironment.ShouldBe(env);
        res.IsError.ShouldBeFalse();
        res.Content.ShouldBe("echo_env:hi:sec-val-42:/data/app.db");
    }

    [Fact]
    public async Task persistent_bridge_preserves_playwright_style_state_across_calls_and_isolates_rooms()
    {
        const string statefulBrowserPy = """
import json, os, sys

state = {"url": "about:blank", "clicks": 0, "cookies": []}

for line in sys.stdin:
    line = line.strip()
    if not line:
        continue
    msg = json.loads(line)
    m = msg.get("method")
    if m == "initialize":
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"protocolVersion":"2025-03-26","capabilities":{}}}), flush=True)
    elif m == "tools/call":
        name = msg["params"]["name"]
        args = msg["params"].get("arguments") or {}
        if name == "navigate":
            state["url"] = args["url"]
            state["cookies"].append("session=abc")
            text = f"navigated:{state['url']}:pid={os.getpid()}"
        elif name == "click":
            state["clicks"] += 1
            text = f"clicked:{args.get('selector','')}:url={state['url']}:clicks={state['clicks']}:pid={os.getpid()}"
        elif name == "screenshot":
            text = f"shot:url={state['url']}:clicks={state['clicks']}:cookies={len(state['cookies'])}:pid={os.getpid()}"
        elif name == "bad_selector":
            print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"error":{"code":-32000,"message":"Selector not found"}}), flush=True)
            continue
        else:
            text = "unknown"
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"isError":False,"content":[{"type":"text","text":text}]}}), flush=True)
""";

        var sandbox = new StubSandbox((_, req) =>
            RunPythonDriverAsync(req.Stdin!, req.SecretEnvironment?.ToDictionary(kv => kv.Key, kv => kv.Value))
                .GetAwaiter().GetResult());
        await using var client = new McpStdioClient(sandbox, new EgressWindows(new AllowAllPolicies()));
        var org = new OrgId(Guid.NewGuid());
        var room1 = new RoomId(Guid.NewGuid());
        var room2 = new RoomId(Guid.NewGuid());
        var env = new Dictionary<string, string>();
        var server = MakeServer(org, "playwright", "python3", ["-u", "-c", statefulBrowserPy]);

        // Call 1: navigate starts the persistent bridge daemon once.
        var nav = await client.CallToolAsync(org, room1, server, env, "navigate", """{"url":"https://example.test/app"}""", CancellationToken.None);
        nav.IsError.ShouldBeFalse();
        nav.Content.ShouldStartWith("navigated:https://example.test/app:pid=");
        sandbox.RunCount.ShouldBe(1);
        client.ActiveSessionCount.ShouldBe(1);
        client.TryGetSessionInfo(org, room1, "playwright", out _, out var pid1).ShouldBeTrue();
        pid1.ShouldBeGreaterThan(0);

        // Call 2: click reuses the exact same MCP server process (no second RunAsync!).
        var click = await client.CallToolAsync(org, room1, server, env, "click", """{"selector":"#go"}""", CancellationToken.None);
        click.IsError.ShouldBeFalse();
        click.Content.ShouldBe($"clicked:#go:url=https://example.test/app:clicks=1:pid={pid1}");
        sandbox.RunCount.ShouldBe(1);
        sandbox.OpenTcpCount.ShouldBe(1);

        // Application-level JSON-RPC error leaves the persistent browser session alive!
        var appErr = await Should.ThrowAsync<McpClientException>(() =>
            client.CallToolAsync(org, room1, server, env, "bad_selector", "{}", CancellationToken.None));
        appErr.Message.ShouldContain("Selector not found");

        // Call 3: screenshot still hits the same process with preserved state!
        var shot = await client.CallToolAsync(org, room1, server, env, "screenshot", "{}", CancellationToken.None);
        shot.IsError.ShouldBeFalse();
        shot.Content.ShouldBe($"shot:url=https://example.test/app:clicks=1:cookies=1:pid={pid1}");
        sandbox.RunCount.ShouldBe(1);
        sandbox.OpenTcpCount.ShouldBe(1); // Reused open TCP stream across call 2, bad_selector, and call 3!

        // Different room gets its own isolated browser session without cross-room state leakage.
        var room2Shot = await client.CallToolAsync(org, room2, server, env, "screenshot", "{}", CancellationToken.None);
        room2Shot.IsError.ShouldBeFalse();
        client.TryGetSessionInfo(org, room2, "playwright", out _, out var pid2).ShouldBeTrue();
        pid2.ShouldNotBe(pid1);
        room2Shot.Content.ShouldBe($"shot:url=about:blank:clicks=0:cookies=0:pid={pid2}");
        client.ActiveSessionCount.ShouldBe(2);

        await client.EvictAsync(org, "playwright");
        client.ActiveSessionCount.ShouldBe(0);
        await WaitUntilDeadAsync(pid1, TimeSpan.FromSeconds(5));
        await WaitUntilDeadAsync(pid2, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task idle_reaper_and_config_change_evict_sessions_and_kill_entire_process_group()
    {
        var pidFile = Path.Combine(Path.GetTempPath(), $"meshstead-mcp-child-{Guid.NewGuid():N}.pid");
        try
        {
            const string serverPy = """
import json, os, subprocess, sys

child = subprocess.Popen(["python3", "-c", "import time; time.sleep(120)"])
with open(os.environ["PID_FILE"], "w") as f:
    f.write(str(child.pid))

for line in sys.stdin:
    line = line.strip()
    if not line:
        continue
    msg = json.loads(line)
    m = msg.get("method")
    if m == "initialize":
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"protocolVersion":"2025-03-26","capabilities":{}}}), flush=True)
    elif m == "tools/call":
        tag = os.environ.get("MODE_TAG", "v1")
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"isError":False,"content":[{"type":"text","text":f"{tag}:{os.getpid()}:{child.pid}"}]}}), flush=True)
""";

            var manualTime = new ManualTime();
            var options = Options.Create(new McpStdioOptions
            {
                IdleTimeout = TimeSpan.FromSeconds(30),
                ShutdownGrace = TimeSpan.FromSeconds(1),
            });
            var sandbox = new StubSandbox((_, req) =>
                RunPythonDriverAsync(req.Stdin!, req.SecretEnvironment?.ToDictionary(kv => kv.Key, kv => kv.Value))
                    .GetAwaiter().GetResult());
            await using var client = new McpStdioClient(sandbox, new EgressWindows(new AllowAllPolicies()), options, manualTime);

            var org = new OrgId(Guid.NewGuid());
            var room = new RoomId(Guid.NewGuid());
            var server = MakeServer(org, "pw_pg", "python3", ["-u", "-c", serverPy],
                new Dictionary<string, string> { ["MODE_TAG"] = "v1", ["PID_FILE"] = pidFile });

            var r1 = await client.CallToolAsync(org, room, server, new Dictionary<string, string>(), "ping", "{}", CancellationToken.None, server.PlainEnv);
            r1.Content.ShouldStartWith("v1:");
            client.TryGetSessionInfo(org, room, "pw_pg", out _, out var parentPid1).ShouldBeTrue();
            var childPid1 = int.Parse(File.ReadAllText(pidFile).Trim());
            IsProcessAlive(parentPid1).ShouldBeTrue();
            IsProcessAlive(childPid1).ShouldBeTrue();

            // Not yet expired at +15s.
            manualTime.Advance(TimeSpan.FromSeconds(15));
            (await client.ReapIdleAsync()).ShouldBe(0);
            client.ActiveSessionCount.ShouldBe(1);

            // Config change recycles old session and kills its process group.
            server.PlainEnv["MODE_TAG"] = "v2";
            var r2 = await client.CallToolAsync(org, room, server, new Dictionary<string, string>(), "ping", "{}", CancellationToken.None, server.PlainEnv);
            r2.Content.ShouldStartWith("v2:");
            client.TryGetSessionInfo(org, room, "pw_pg", out _, out var parentPid2).ShouldBeTrue();
            parentPid2.ShouldNotBe(parentPid1);
            await WaitUntilDeadAsync(parentPid1, TimeSpan.FromSeconds(5));
            await WaitUntilDeadAsync(childPid1, TimeSpan.FromSeconds(5));

            var childPid2 = int.Parse(File.ReadAllText(pidFile).Trim());
            IsProcessAlive(parentPid2).ShouldBeTrue();
            IsProcessAlive(childPid2).ShouldBeTrue();

            // Advance past IdleTimeout -> ReapIdleAsync shuts down parentPid2 AND childPid2.
            manualTime.Advance(TimeSpan.FromSeconds(35));
            (await client.ReapIdleAsync()).ShouldBe(1);
            client.ActiveSessionCount.ShouldBe(0);
            await WaitUntilDeadAsync(parentPid2, TimeSpan.FromSeconds(5));
            await WaitUntilDeadAsync(childPid2, TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (File.Exists(pidFile))
                File.Delete(pidFile);
        }
    }

    [Fact]
    public async Task hosted_idle_reaper_evicts_expired_sessions_and_disposes_on_stop()
    {
        const string echoPy = """
import json, os, sys
for line in sys.stdin:
    line = line.strip()
    if not line: continue
    msg = json.loads(line)
    if msg.get("method") == "initialize":
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"protocolVersion":"2025-03-26","capabilities":{}}}), flush=True)
    elif msg.get("method") == "tools/call":
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"isError":False,"content":[{"type":"text","text":str(os.getpid())}]}}), flush=True)
""";

        var toolServices = new ServiceCollection();
        toolServices.AddMeshsteadTools(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        toolServices.Any(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(McpStdioIdleReaper)).ShouldBeTrue();
        toolServices.Any(d => d.ServiceType == typeof(IMcpStdioClient) && d.ImplementationType == typeof(McpStdioClient)).ShouldBeTrue();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IEgressPolicySource, AllowAllPolicies>();
        services.AddSingleton<EgressWindows>();
        services.AddSingleton<ISandboxClient>(_ => new StubSandbox((_, req) =>
            RunPythonDriverAsync(req.Stdin!, req.SecretEnvironment?.ToDictionary(kv => kv.Key, kv => kv.Value))
                .GetAwaiter().GetResult()));
        services.Configure<McpStdioOptions>(o =>
        {
            o.IdleTimeout = TimeSpan.FromMilliseconds(150);
            o.ReaperInterval = TimeSpan.FromMilliseconds(40);
            o.ShutdownGrace = TimeSpan.FromSeconds(1);
        });
        services.AddSingleton<IMcpStdioClient, McpStdioClient>();
        services.AddHostedService<McpStdioIdleReaper>();

        await using var sp = services.BuildServiceProvider();
        var hosted = sp.GetServices<IHostedService>().OfType<McpStdioIdleReaper>().ShouldHaveSingleItem();
        var client = (McpStdioClient)sp.GetRequiredService<IMcpStdioClient>();
        await hosted.StartAsync(CancellationToken.None);

        try
        {
            var org = new OrgId(Guid.NewGuid());
            var room = new RoomId(Guid.NewGuid());
            var server = MakeServer(org, "hosted_demo", "python3", ["-u", "-c", echoPy]);

            var res = await client.CallToolAsync(org, room, server, new Dictionary<string, string>(), "ping", "{}", CancellationToken.None);
            var pid = int.Parse(res.Content);
            client.ActiveSessionCount.ShouldBe(1);

            await Eventually.TrueAsync(() => client.ActiveSessionCount == 0, "idle reaper evicts session");
            await WaitUntilDeadAsync(pid, TimeSpan.FromSeconds(5));
        }
        finally
        {
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task circuit_breaker_opens_after_repeated_crashes_and_recovers_via_half_open_probe()
    {
        var shouldFail = true;
        var sandbox = new StubSandbox((_, req) =>
        {
            if (shouldFail)
                return new RunResult(1, "", "fatal crash in mcp process", RunEnd.Exited, false);

            return new RunResult(0,
                McpStdioClient.ResultPrefix + """{"ok":true,"result":{"isError":false,"content":[{"type":"text","text":"recovered"}]}}""",
                "", RunEnd.Exited, false);
        });

        var manualTime = new ManualTime();
        var options = Options.Create(new McpStdioOptions
        {
            CircuitBreakerFailureThreshold = 3,
            CircuitBreakerFailureWindow = TimeSpan.FromMinutes(2),
            CircuitBreakerOpenDuration = TimeSpan.FromSeconds(30),
        });
        await using var client = new McpStdioClient(sandbox, new EgressWindows(new AllowAllPolicies()), options, manualTime);

        var org = new OrgId(Guid.NewGuid());
        var room = new RoomId(Guid.NewGuid());
        var server = MakeServer(org, "flaky_mcp", "npx", ["-y", "@example/flaky"]);
        var env = new Dictionary<string, string>();

        // 3 consecutive crashes trip the breaker.
        for (var i = 0; i < 3; i++)
        {
            await Should.ThrowAsync<McpClientException>(() =>
                client.CallToolAsync(org, room, server, env, "ping", "{}", CancellationToken.None));
        }
        sandbox.RunCount.ShouldBe(3);

        // 4th call is short-circuited immediately without invoking sandbox.RunAsync!
        var openEx = await Should.ThrowAsync<McpClientException>(() =>
            client.CallToolAsync(org, room, server, env, "ping", "{}", CancellationToken.None));
        openEx.Message.ShouldContain("temporarily paused");
        openEx.Message.ShouldContain("fatal crash in mcp process");
        sandbox.RunCount.ShouldBe(3);

        // Still open at +15s.
        manualTime.Advance(TimeSpan.FromSeconds(15));
        await Should.ThrowAsync<McpClientException>(() =>
            client.CallToolAsync(org, room, server, env, "ping", "{}", CancellationToken.None));
        sandbox.RunCount.ShouldBe(3);

        // Advance past OpenDuration (30s) -> half-open probe runs and fails -> doubles backoff to 60s.
        manualTime.Advance(TimeSpan.FromSeconds(20));
        await Should.ThrowAsync<McpClientException>(() =>
            client.CallToolAsync(org, room, server, env, "ping", "{}", CancellationToken.None));
        sandbox.RunCount.ShouldBe(4);

        // Immediate retry and retry at +35s are both blocked (60s doubled backoff).
        await Should.ThrowAsync<McpClientException>(() =>
            client.CallToolAsync(org, room, server, env, "ping", "{}", CancellationToken.None));
        sandbox.RunCount.ShouldBe(4);

        manualTime.Advance(TimeSpan.FromSeconds(35));
        await Should.ThrowAsync<McpClientException>(() =>
            client.CallToolAsync(org, room, server, env, "ping", "{}", CancellationToken.None));
        sandbox.RunCount.ShouldBe(4);

        // Advance past remaining 60s open duration with healthy server -> half-open probe succeeds and closes circuit.
        shouldFail = false;
        manualTime.Advance(TimeSpan.FromSeconds(30));
        var ok = await client.CallToolAsync(org, room, server, env, "ping", "{}", CancellationToken.None);
        ok.Content.ShouldBe("recovered");
        sandbox.RunCount.ShouldBe(5);
    }

    [Fact]
    public async Task secret_scrubbing_redacts_env_tokens_and_encodings_from_stderr_errors_and_logs()
    {
        const string longSecret = "sk-mcp-super-secret-token-98765";
        const string shortSecret = "tok9";
        const string plainPath = "/workspace/visible.db";
        var encodedHex = Convert.ToHexStringLower(Encoding.UTF8.GetBytes(longSecret));
        var encodedB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(longSecret));

        const string leakyCrashPy = """
import base64, os, sys
s = os.environ.get("API_TOKEN", "")
short_s = os.environ.get("SHORT_TOK", "")
p = os.environ.get("PLAIN_PATH", "")
hex_s = s.encode("utf-8").hex()
b64_s = base64.b64encode(s.encode("utf-8")).decode("ascii")
sys.stderr.write(f"boom raw={s} short={short_s} hex={hex_s} b64={b64_s} path={p}\n")
sys.stderr.flush()
sys.exit(2)
""";

        var logger = new RecordingLogger<McpStdioClient>();
        var sandbox = new StubSandbox((_, req) =>
            RunPythonDriverAsync(req.Stdin!, req.SecretEnvironment?.ToDictionary(kv => kv.Key, kv => kv.Value))
                .GetAwaiter().GetResult());
        await using var client = new McpStdioClient(
            sandbox,
            new EgressWindows(new AllowAllPolicies()),
            Options.Create(new McpStdioOptions()),
            TimeProvider.System,
            logger);

        var org = new OrgId(Guid.NewGuid());
        var room = new RoomId(Guid.NewGuid());
        var env = new Dictionary<string, string>
        {
            ["API_TOKEN"] = longSecret,
            ["SHORT_TOK"] = shortSecret,
        };
        var plainEnv = new Dictionary<string, string> { ["PLAIN_PATH"] = plainPath };
        var server = MakeServer(org, "leaky", "python3", ["-u", "-c", leakyCrashPy], plainEnv);

        var ex = await Should.ThrowAsync<McpClientException>(() =>
            client.CallToolAsync(org, room, server, env, "fail", "{}", CancellationToken.None, plainEnv));

        ex.Message.ShouldNotContain(longSecret);
        ex.Message.ShouldNotContain(shortSecret);
        ex.Message.ShouldNotContain(encodedHex);
        ex.Message.ShouldNotContain(encodedB64);
        ex.Message.ShouldContain(SecretForms.Removed);
        ex.Message.ShouldContain(plainPath);

        foreach (var logged in logger.Texts())
        {
            logged.ShouldNotContain(longSecret);
            logged.ShouldNotContain(shortSecret);
            logged.ShouldNotContain(encodedHex);
            logged.ShouldNotContain(encodedB64);
        }
    }

    [Fact]
    public async Task persistent_bridge_recovers_dropped_tcp_stream_rejects_bad_auth_and_serializes_concurrent_calls()
    {
        const string statefulPy = """
import json, os, sys
count = 0
for line in sys.stdin:
    line = line.strip()
    if not line: continue
    msg = json.loads(line)
    m = msg.get("method")
    if m == "initialize":
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"protocolVersion":"2025-03-26","capabilities":{}}}), flush=True)
    elif m == "tools/call":
        name = msg["params"]["name"]
        if name == "crash":
            sys.stderr.write("fatal server crash\n")
            sys.stderr.flush()
            os._exit(9)
        count += 1
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"isError":False,"content":[{"type":"text","text":f"count={count}:pid={os.getpid()}"}]}}), flush=True)
""";

        var createdStreams = new List<NetworkStream>();
        var sandbox = new StubSandbox(
            (_, req) => RunPythonDriverAsync(req.Stdin!, req.SecretEnvironment?.ToDictionary(kv => kv.Key, kv => kv.Value)).GetAwaiter().GetResult(),
            async (_, port, ct) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                await socket.ConnectAsync(IPAddress.Loopback, port, ct);
                var ns = new NetworkStream(socket, ownsSocket: true);
                lock (createdStreams) createdStreams.Add(ns);
                return ns;
            });

        var options = Options.Create(new McpStdioOptions { CircuitBreakerFailureThreshold = 3 });
        await using var client = new McpStdioClient(sandbox, new EgressWindows(new AllowAllPolicies()), options);
        var org = new OrgId(Guid.NewGuid());
        var room = new RoomId(Guid.NewGuid());
        var server = MakeServer(org, "recon", "python3", ["-u", "-c", statefulPy]);
        var env = new Dictionary<string, string>();

        // Call 1 starts bridge (count=1).
        var c1 = await client.CallToolAsync(org, room, server, env, "inc", "{}", CancellationToken.None);
        client.TryGetSessionInfo(org, room, "recon", out var port, out var pid1).ShouldBeTrue();
        c1.Content.ShouldBe($"count=1:pid={pid1}");

        // Unauthorized TCP connections (wrong auth, malformed JSON) are rejected without killing the daemon.
        using (var rogue = new TcpClient())
        {
            await rogue.ConnectAsync(IPAddress.Loopback, port);
            await using var rs = rogue.GetStream();
            using var rw = new StreamWriter(rs, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var rr = new StreamReader(rs, new UTF8Encoding(false), leaveOpen: true);
            await rw.WriteLineAsync("""{"auth":"wrong-token-value"}""");
            (await rr.ReadLineAsync()).ShouldBeNull();
        }
        using (var malformed = new TcpClient())
        {
            await malformed.ConnectAsync(IPAddress.Loopback, port);
            await using var ms = malformed.GetStream();
            using var mw = new StreamWriter(ms, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var mr = new StreamReader(ms, new UTF8Encoding(false), leaveOpen: true);
            await mw.WriteLineAsync("{not-json");
            (await mr.ReadLineAsync()).ShouldBeNull();
        }

        // Concurrent calls on the same session serialize cleanly over one bridge (no duplicate RunAsync).
        var t1 = client.CallToolAsync(org, room, server, env, "inc", "{}", CancellationToken.None);
        var t2 = client.CallToolAsync(org, room, server, env, "inc", "{}", CancellationToken.None);
        var results = await Task.WhenAll(t1, t2);
        sandbox.RunCount.ShouldBe(1);
        results.Select(r => r.Content).Order().ShouldBe([$"count=2:pid={pid1}", $"count=3:pid={pid1}"]);

        // Simulate cached transport stream dropping while the bridge daemon stays alive -> transparent redial!
        lock (createdStreams)
        {
            foreach (var s in createdStreams) s.Dispose();
        }
        var c4 = await client.CallToolAsync(org, room, server, env, "inc", "{}", CancellationToken.None);
        c4.Content.ShouldBe($"count=4:pid={pid1}");
        sandbox.RunCount.ShouldBe(1);
        sandbox.OpenTcpCount.ShouldBe(2);

        // Server crashes mid-call -> evicts dead session, surfaces stderr error, and next call restarts cleanly!
        var crashEx = await Should.ThrowAsync<McpClientException>(() =>
            client.CallToolAsync(org, room, server, env, "crash", "{}", CancellationToken.None));
        crashEx.Message.ShouldContain("fatal server crash");
        await WaitUntilDeadAsync(pid1, TimeSpan.FromSeconds(5));

        var c5 = await client.CallToolAsync(org, room, server, env, "inc", "{}", CancellationToken.None);
        client.TryGetSessionInfo(org, room, "recon", out _, out var pid2).ShouldBeTrue();
        pid2.ShouldNotBe(pid1);
        c5.Content.ShouldBe($"count=1:pid={pid2}");
        sandbox.RunCount.ShouldBe(2);
    }

    private sealed class TrackingHandshakeFailStream : Stream
    {
        public bool IsDisposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(0);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
        public override ValueTask DisposeAsync()
        {
            IsDisposed = true;
            return base.DisposeAsync();
        }
    }

    [Fact]
    public async Task timeout_on_cached_stream_does_not_replay_and_failed_handshake_disposes_stream()
    {
        var callsFile = Path.Combine(Path.GetTempPath(), $"meshstead-mcp-calls-{Guid.NewGuid():N}.log");
        try
        {
            const string slowServerPy = """
import json, os, sys, time
calls_path = os.environ["CALLS_FILE"]
for line in sys.stdin:
    line = line.strip()
    if not line: continue
    msg = json.loads(line)
    m = msg.get("method")
    if m == "initialize":
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"protocolVersion":"2025-03-26","capabilities":{}}}), flush=True)
    elif m == "tools/call":
        name = msg["params"]["name"]
        with open(calls_path, "a") as f:
            f.write(name + "\n")
        if name == "slow":
            time.sleep(1.5)
            continue
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"isError":False,"content":[{"type":"text","text":"ok:" + str(os.getpid())}]}}), flush=True)
""";

            var manualTime = new ManualTime();
            var handshakeStreams = new List<TrackingHandshakeFailStream>();
            var injectBadStream = false;

            var sandbox = new StubSandbox(
                (_, req) => RunPythonDriverAsync(req.Stdin!, req.SecretEnvironment?.ToDictionary(kv => kv.Key, kv => kv.Value)).GetAwaiter().GetResult(),
                async (_, port, ct) =>
                {
                    if (injectBadStream)
                    {
                        var bad = new TrackingHandshakeFailStream();
                        handshakeStreams.Add(bad);
                        return bad;
                    }
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    await socket.ConnectAsync(IPAddress.Loopback, port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                });

            var options = Options.Create(new McpStdioOptions { CallTimeout = TimeSpan.FromSeconds(15) });
            await using var client = new McpStdioClient(sandbox, new EgressWindows(new AllowAllPolicies()), options, manualTime);

            var org = new OrgId(Guid.NewGuid());
            var room = new RoomId(Guid.NewGuid());
            var plainEnv = new Dictionary<string, string> { ["CALLS_FILE"] = callsFile };
            var server = MakeServer(org, "timeout_demo", "python3", ["-u", "-c", slowServerPy], plainEnv);
            var env = new Dictionary<string, string>();

            // Call 1 starts bridge and caches session.
            await client.CallToolAsync(org, room, server, env, "fast", "{}", CancellationToken.None, plainEnv);
            sandbox.RunCount.ShouldBe(1);

            // Call 2 ("slow") writes to cached stream; once server receives it, advance ManualTime past CallTimeout -> NO replay!
            var slowTask = client.CallToolAsync(org, room, server, env, "slow", "{}", CancellationToken.None, plainEnv);
            await Eventually.TrueAsync(
                () => File.Exists(callsFile) && File.ReadAllLines(callsFile).Contains("slow"),
                "server received slow call");
            manualTime.Advance(TimeSpan.FromSeconds(20));

            var timeoutEx = await Should.ThrowAsync<McpClientException>(() => slowTask);
            timeoutEx.Message.ShouldContain("Timed out");
            sandbox.RunCount.ShouldBe(1);
            File.ReadAllLines(callsFile).Count(l => l == "slow").ShouldBe(1);

            // Failed handshake on a new stream disposes that stream cleanly without leaking and recovers once.
            await client.CallToolAsync(org, room, server, env, "fast", "{}", CancellationToken.None, plainEnv);
            sandbox.RunCount.ShouldBe(2);
            injectBadStream = true;
            var recovered = await client.CallToolAsync(org, room, server, env, "fast", "{}", CancellationToken.None, plainEnv);
            recovered.Content.ShouldStartWith("ok:");
            handshakeStreams.Count.ShouldBe(2);
            handshakeStreams.ShouldAllBe(s => s.IsDisposed);
            sandbox.RunCount.ShouldBe(4); // 2 prior bridges + 1 fallback kill + 1 recovered bridge
        }
        finally
        {
            if (File.Exists(callsFile))
                File.Delete(callsFile);
        }
    }

    [Fact]
    public async Task dispose_while_in_flight_call_holds_gate_does_not_throw_object_disposed_on_release()
    {
        var gate = new SemaphoreSlim(0, 1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manualTime = new ManualTime();

        var sandbox = new StubSandbox((_, _) =>
        {
            started.TrySetResult();
            gate.Wait();
            return new RunResult(0,
                McpStdioClient.ResultPrefix + """{"ok":true,"result":{"isError":false,"content":[{"type":"text","text":"done"}]}}""",
                "", RunEnd.Exited, false);
        });

        var client = new McpStdioClient(sandbox, new EgressWindows(new AllowAllPolicies()), Options.Create(new McpStdioOptions()), manualTime);
        var org = new OrgId(Guid.NewGuid());
        var room = new RoomId(Guid.NewGuid());
        var server = MakeServer(org, "inflight", "npx", ["-y", "@example/mcp"]);

        var inFlight = Task.Run(() => client.CallToolAsync(org, room, server, new Dictionary<string, string>(), "ping", "{}", CancellationToken.None));
        await started.Task;

        // Start DisposeAsync while CallToolAsync holds slot.Gate, then advance ManualTime past ShutdownRpcTimeout (5s).
        var disposeTask = client.DisposeAsync().AsTask();
        await Task.Delay(50);
        manualTime.Advance(TimeSpan.FromSeconds(10));
        await disposeTask;

        // Release in-flight call: its finally block must release slot.Gate cleanly without ObjectDisposedException.
        gate.Release();
        var res = await inFlight;
        res.Content.ShouldBe("done");
    }

    [Fact]
    public async Task call_tool_uses_workspace_key_override_when_starting_driver()
    {
        string? seenWorkspaceKey = null;
        var sandbox = new StubSandbox((wsKey, _) =>
        {
            seenWorkspaceKey = wsKey;
            return new RunResult(0,
                McpStdioClient.ResultPrefix + """{"ok":true,"result":{"isError":false,"content":[{"type":"text","text":"navigated"}]}}""",
                "", RunEnd.Exited, false);
        });

        await using var client = new McpStdioClient(sandbox, new EgressWindows(new AllowAllPolicies()), Options.Create(new McpStdioOptions()));
        var org = new OrgId(Guid.NewGuid());
        var room = new RoomId(Guid.NewGuid());
        var server = MakeServer(org, "builtin_browser", "/usr/local/bin/meshstead-browser-mcp", []);
        var customKey = WorkspaceKey.ForRoom(room.Value, "bill");

        var res = await client.CallToolAsync(
            org,
            room,
            server,
            new Dictionary<string, string>(),
            "browser_navigate",
            """{"url":"https://loc.gov"}""",
            CancellationToken.None,
            workspaceKeyOverride: customKey);

        res.Content.ShouldBe("navigated");
        seenWorkspaceKey.ShouldBe(customKey);
    }
}
