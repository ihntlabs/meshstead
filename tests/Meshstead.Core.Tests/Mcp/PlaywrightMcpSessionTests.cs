using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Meshstead.Core.Tests.Egress;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.Options;

namespace Meshstead.Core.Tests.Mcp;

public class PlaywrightMcpSessionTests
{
    private sealed class LoopbackStubSandbox(Func<string, RunRequest, RunResult> onRun) : ISandboxClient
    {
        public int RunCount { get; private set; }
        public int OpenTcpCount { get; private set; }

        public Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct)
        {
            RunCount++;
            return Task.FromResult(onRun(workspace, request));
        }

        public async Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct)
        {
            OpenTcpCount++;
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, port, ct);
                return new NetworkStream(socket, ownsSocket: true);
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
                return !(rparen > 0 && rparen + 2 < stat.Length && stat[rparen + 2] == 'Z');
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

    private static async Task WaitUntilDeadAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsProcessAlive(pid))
                return;
            await Task.Delay(50);
        }
        IsProcessAlive(pid).ShouldBeFalse($"Expected process {pid} to exit within {timeout}.");
    }

    [Fact]
    public void curated_playwright_preset_configures_headless_chromium_and_passes_mcp_validation()
    {
        var preset = McpRegistryClient.Curated.Single(e => e.Id == "curated:playwright");
        preset.Slug.ShouldBe("playwright");
        preset.Transport.ShouldBe("stdio");

        McpRules.TryValidateCommand(preset.Command, out var command, out var cmdErr).ShouldBeTrue(cmdErr);
        command.ShouldBe("npx");
        McpRules.TryValidateArgs(preset.Args, out var args, out var argsErr).ShouldBeTrue(argsErr);

        args.ShouldContain("-y");
        args.ShouldContain("@playwright/mcp@latest");
        args.ShouldContain("--headless");
        args.ShouldContain("--no-sandbox");
        args.ShouldContain("--isolated");
        var execIdx = args.IndexOf("--executable-path");
        execIdx.ShouldBeGreaterThanOrEqualTo(0);
        (execIdx + 1).ShouldBeLessThan(args.Count);
        args[execIdx + 1].ShouldBe("/usr/bin/chromium");
    }

    [Fact]
    public async Task persistent_playwright_session_preserves_navigation_click_snapshot_and_screenshot_continuity_until_idle_eviction()
    {
        var browserPidFile = Path.Combine(Path.GetTempPath(), $"meshstead-pw-browser-{Guid.NewGuid():N}.pid");
        try
        {
            const string playwrightLikeServerPy = """
import json, os, subprocess, sys

browser_proc = subprocess.Popen(["python3", "-c", "import time; time.sleep(120)"])
with open(os.environ["BROWSER_PID_FILE"], "w") as f:
    f.write(str(browser_proc.pid))

state = {"url": "about:blank", "title": "", "clicks": 0, "cookies": []}

def render_snapshot():
    if state["clicks"] == 0:
        return f"### Page\n- Page URL: {state['url']}\n- Page Title: {state['title']}\n### Snapshot\n```yaml\n- button \"Submit\" [ref=e2]\n```"
    return f"### Page\n- Page URL: {state['url']}\n- Page Title: {state['title']}\n### Snapshot\n```yaml\n- button \"Submitted ({state['clicks']})\" [active] [ref=e3]\n```"

for line in sys.stdin:
    line = line.strip()
    if not line:
        continue
    msg = json.loads(line)
    m = msg.get("method")
    if m == "initialize":
        print("Playwright MCP starting with /usr/bin/chromium", flush=True)
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"protocolVersion":"2025-03-26","capabilities":{"tools":{"listChanged":True}},"serverInfo":{"name":"Playwright","version":"0.0.86"}}}), flush=True)
        print(json.dumps({"jsonrpc":"2.0","method":"notifications/tools/list_changed"}), flush=True)
    elif m == "tools/list":
        tools = [
            {"name":"browser_navigate","description":"Navigate to a URL","inputSchema":{"type":"object","required":["url"],"properties":{"url":{"type":"string"}}},"annotations":{"readOnlyHint":False}},
            {"name":"browser_snapshot","description":"Capture accessibility snapshot of the current page","inputSchema":{"type":"object","properties":{}},"annotations":{"readOnlyHint":True}},
            {"name":"browser_click","description":"Perform click on a web page","inputSchema":{"type":"object","required":["target"],"properties":{"target":{"type":"string"},"element":{"type":"string"}}},"annotations":{"readOnlyHint":False,"destructiveHint":True}},
            {"name":"browser_take_screenshot","description":"Take a screenshot of the current page","inputSchema":{"type":"object","properties":{}},"annotations":{"readOnlyHint":True}},
        ]
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"tools":tools}}), flush=True)
    elif m == "tools/call":
        name = msg["params"]["name"]
        args = msg["params"].get("arguments") or {}
        if name == "browser_navigate":
            state["url"] = args["url"]
            state["title"] = "Welcome"
            state["clicks"] = 0
            state["cookies"] = ["pw_session=active"]
            content = [{"type":"text","text":f"pid={os.getpid()} browser_pid={browser_proc.pid}\n" + render_snapshot()}]
        elif name == "browser_click":
            target = args.get("target", "")
            if target != "e2":
                print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"isError":True,"content":[{"type":"text","text":f"Unknown target {target}"}]}}), flush=True)
                continue
            state["clicks"] += 1
            state["title"] = f"Submitted ({state['clicks']})"
            content = [{"type":"text","text":f"pid={os.getpid()} browser_pid={browser_proc.pid}\n" + render_snapshot()}]
        elif name == "browser_snapshot":
            content = [{"type":"text","text":f"pid={os.getpid()} browser_pid={browser_proc.pid} cookies={len(state['cookies'])}\n" + render_snapshot()}]
        elif name == "browser_take_screenshot":
            content = [
                {"type":"text","text":f"screenshot url={state['url']} title={state['title']} clicks={state['clicks']} cookies={len(state['cookies'])} pid={os.getpid()} browser_pid={browser_proc.pid}"},
                {"type":"image","data":"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=","mimeType":"image/png"},
            ]
        else:
            print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"error":{"code":-32601,"message":f"Unknown tool {name}"}}), flush=True)
            continue
        print(json.dumps({"jsonrpc":"2.0","id":msg["id"],"result":{"isError":False,"content":content}}), flush=True)
""";

            var manualTime = new ManualTime();
            var options = Options.Create(new McpStdioOptions
            {
                IdleTimeout = TimeSpan.FromSeconds(30),
                ShutdownGrace = TimeSpan.FromSeconds(1),
            });
            var sandbox = new LoopbackStubSandbox((_, req) =>
                RunPythonDriverAsync(req.Stdin!, req.SecretEnvironment?.ToDictionary(kv => kv.Key, kv => kv.Value))
                    .GetAwaiter().GetResult());
            await using var client = new McpStdioClient(sandbox, new EgressWindows(new AllowAllPolicies()), options, manualTime);

            var org = new OrgId(Guid.NewGuid());
            var room = new RoomId(Guid.NewGuid());
            var plainEnv = new Dictionary<string, string> { ["BROWSER_PID_FILE"] = browserPidFile };
            var env = new Dictionary<string, string>();
            var server = new McpServer
            {
                Id = Guid.NewGuid(),
                OrgId = org.Value,
                Slug = "playwright",
                Name = "Playwright Browser",
                Transport = McpTransportKind.Stdio,
                Command = "python3",
                Args = ["-u", "-c", playwrightLikeServerPy],
                PlainEnv = plainEnv,
                Enabled = true,
            };

            // Discovery maps Playwright MCP tool annotations accurately.
            var sync = await client.DiscoverToolsAsync(org, server.Slug, server.Command!, server.Args, env, CancellationToken.None, plainEnv);
            sync.Tools.Select(t => t.ToolName).ShouldBe([
                "mcp_playwright_browser_navigate",
                "mcp_playwright_browser_snapshot",
                "mcp_playwright_browser_click",
                "mcp_playwright_browser_take_screenshot",
            ]);
            sync.Tools[0].Effect.ShouldBe(ToolEffect.Write);
            sync.Tools[1].Effect.ShouldBe(ToolEffect.Read);
            // browser_click carries the MCP spec's destructiveHint: true, but without a destructive verb maps to Write on Trusted servers.
            sync.Tools[2].DestructiveHint.ShouldBeTrue();
            sync.Tools[2].Effect.ShouldBe(ToolEffect.Write);
            sync.Tools[3].Effect.ShouldBe(ToolEffect.Read);
            var runsAfterDiscover = sandbox.RunCount;

            // Step 1: browser_navigate starts the persistent bridge once and spawns the child browser process.
            var nav = await client.CallToolAsync(org, room, server, env, "browser_navigate", """{"url":"https://app.local/form"}""", CancellationToken.None, plainEnv);
            nav.IsError.ShouldBeFalse();
            nav.Content.ShouldContain("Page Title: Welcome");
            nav.Content.ShouldContain("- button \"Submit\" [ref=e2]");
            sandbox.RunCount.ShouldBe(runsAfterDiscover + 1);
            client.ActiveSessionCount.ShouldBe(1);
            client.TryGetSessionInfo(org, room, "playwright", out _, out var pid1).ShouldBeTrue();
            var browserPid1 = int.Parse(File.ReadAllText(browserPidFile).Trim());
            IsProcessAlive(pid1).ShouldBeTrue();
            IsProcessAlive(browserPid1).ShouldBeTrue();

            // Step 2: browser_click reuses the exact same MCP server PID and mutates the page DOM/title.
            var click = await client.CallToolAsync(org, room, server, env, "browser_click", """{"element":"Submit button","target":"e2"}""", CancellationToken.None, plainEnv);
            click.IsError.ShouldBeFalse();
            click.Content.ShouldContain($"pid={pid1} browser_pid={browserPid1}");
            click.Content.ShouldContain("Page Title: Submitted (1)");
            click.Content.ShouldContain("- button \"Submitted (1)\" [active] [ref=e3]");
            sandbox.RunCount.ShouldBe(runsAfterDiscover + 1);
            sandbox.OpenTcpCount.ShouldBe(1);

            // Step 3: browser_snapshot sees the post-click state and cookies on the same persistent process.
            var snap = await client.CallToolAsync(org, room, server, env, "browser_snapshot", "{}", CancellationToken.None, plainEnv);
            snap.IsError.ShouldBeFalse();
            snap.Content.ShouldContain($"pid={pid1} browser_pid={browserPid1} cookies=1");
            snap.Content.ShouldContain("Page Title: Submitted (1)");
            sandbox.RunCount.ShouldBe(runsAfterDiscover + 1);
            sandbox.OpenTcpCount.ShouldBe(1);

            // Step 4: browser_take_screenshot preserves continuity and renders text + image/png content on the same PID.
            var shot = await client.CallToolAsync(org, room, server, env, "browser_take_screenshot", "{}", CancellationToken.None, plainEnv);
            shot.IsError.ShouldBeFalse();
            shot.Content.ShouldContain($"screenshot url=https://app.local/form title=Submitted (1) clicks=1 cookies=1 pid={pid1} browser_pid={browserPid1}");
            shot.Content.ShouldContain("[image: image/png]");
            sandbox.RunCount.ShouldBe(runsAfterDiscover + 1);
            sandbox.OpenTcpCount.ShouldBe(1);

            // Step 5: before IdleTimeout, reaper leaves the persistent browser session intact.
            manualTime.Advance(TimeSpan.FromSeconds(15));
            (await client.ReapIdleAsync()).ShouldBe(0);
            client.ActiveSessionCount.ShouldBe(1);
            IsProcessAlive(pid1).ShouldBeTrue();
            IsProcessAlive(browserPid1).ShouldBeTrue();

            // Step 6: past IdleTimeout, reaper evicts the session and kills the entire process group (MCP + child browser).
            manualTime.Advance(TimeSpan.FromSeconds(20));
            (await client.ReapIdleAsync()).ShouldBe(1);
            client.ActiveSessionCount.ShouldBe(0);
            await WaitUntilDeadAsync(pid1, TimeSpan.FromSeconds(5));
            await WaitUntilDeadAsync(browserPid1, TimeSpan.FromSeconds(5));

            // Step 7: a subsequent navigation cleanly boots a fresh persistent browser session.
            var nav2 = await client.CallToolAsync(org, room, server, env, "browser_navigate", """{"url":"https://app.local/next"}""", CancellationToken.None, plainEnv);
            nav2.IsError.ShouldBeFalse();
            client.TryGetSessionInfo(org, room, "playwright", out _, out var pid2).ShouldBeTrue();
            var browserPid2 = int.Parse(File.ReadAllText(browserPidFile).Trim());
            pid2.ShouldNotBe(pid1);
            browserPid2.ShouldNotBe(browserPid1);
            sandbox.RunCount.ShouldBe(runsAfterDiscover + 2);

            await client.EvictAsync(org, "playwright");
            client.ActiveSessionCount.ShouldBe(0);
            await WaitUntilDeadAsync(pid2, TimeSpan.FromSeconds(5));
            await WaitUntilDeadAsync(browserPid2, TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (File.Exists(browserPidFile))
                File.Delete(browserPidFile);
        }
    }
}
