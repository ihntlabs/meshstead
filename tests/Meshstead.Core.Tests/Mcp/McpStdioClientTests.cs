using System.Diagnostics;
using System.Text.Json;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;

namespace Meshstead.Core.Tests.Mcp;

public class McpStdioClientTests
{
    private sealed class StubSandbox(Func<string, RunRequest, RunResult> onRun) : ISandboxClient
    {
        public string? LastWorkspace { get; private set; }
        public RunRequest? LastRequest { get; private set; }

        public Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct)
        {
            LastWorkspace = workspace;
            LastRequest = request;
            return Task.FromResult(onRun(workspace, request));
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
        var client = new McpStdioClient(sandbox, egress);
        var org = new OrgId(Guid.NewGuid());
        var env = new Dictionary<string, string> { ["DB_TOKEN"] = "tok-123" };

        var discovered = await client.DiscoverToolsAsync(org, "my_db", "uvx", ["mcp-sqlite"], env, CancellationToken.None);
        sandbox.LastWorkspace.ShouldBe(WorkspaceKey.ForMcp(org.Value, "my_db"));
        sandbox.LastRequest!.SecretEnvironment.ShouldBe(env);
        discovered.Tools.Count.ShouldBe(1);
        discovered.Tools[0].ToolName.ShouldBe("mcp_my_db_query_db");
        discovered.Tools[0].Effect.ShouldBe(ToolEffect.Read);

        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = org.Value,
            Slug = "my_db",
            Name = "SQLite",
            Transport = McpTransportKind.Stdio,
            Command = "uvx",
            Args = ["mcp-sqlite"],
            Enabled = true,
        };
        var call = await client.CallToolAsync(org, null, server, env, "query_db", """{"sql":"select 1"}""", CancellationToken.None);
        call.IsError.ShouldBeFalse();
        call.Content.ShouldBe("rows=3");
    }

    [Fact]
    public async Task python_driver_script_speaks_real_stdio_json_rpc_against_local_python_server()
    {
        // Spin up a tiny mock MCP stdio server script inside python3 and drive it with the real DriverScript.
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

        async Task<RunResult> RunPythonDriverAsync(string stdinPayload, Dictionary<string, string>? env = null)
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

        var sandbox = new StubSandbox((_, req) =>
            RunPythonDriverAsync(req.Stdin!, req.SecretEnvironment?.ToDictionary(kv => kv.Key, kv => kv.Value))
                .GetAwaiter().GetResult());
        var client = new McpStdioClient(sandbox, new EgressWindows(new AllowAllPolicies()));
        var org = new OrgId(Guid.NewGuid());
        var env = new Dictionary<string, string> { ["TEST_MCP_SECRET"] = "sec-val-42" };
        var plainEnv = new Dictionary<string, string> { ["SQLITE_PATH"] = "/data/app.db" };

        var sync = await client.DiscoverToolsAsync(org, "demo", "python3", ["-u", "-c", fakeServerPy], env, CancellationToken.None, plainEnv);
        sandbox.LastRequest!.SecretEnvironment.ShouldBe(env);
        sync.Tools.Select(t => t.ToolName).ShouldBe(["mcp_demo_echo_env", "mcp_demo_wipe"]);
        sync.Tools[0].Effect.ShouldBe(ToolEffect.Read);
        sync.Tools[1].Effect.ShouldBe(ToolEffect.Destructive);

        var server = new McpServer
        {
            Id = Guid.NewGuid(),
            OrgId = org.Value,
            Slug = "demo",
            Name = "Demo",
            Transport = McpTransportKind.Stdio,
            Command = "python3",
            Args = ["-u", "-c", fakeServerPy],
            PlainEnv = new Dictionary<string, string>(plainEnv),
            Enabled = true,
        };
        var res = await client.CallToolAsync(org, null, server, env, "echo_env", """{"msg":"hi"}""", CancellationToken.None, server.PlainEnv);
        sandbox.LastRequest!.SecretEnvironment.ShouldBe(env);
        res.IsError.ShouldBeFalse();
        res.Content.ShouldBe("echo_env:hi:sec-val-42:/data/app.db");
    }
}
