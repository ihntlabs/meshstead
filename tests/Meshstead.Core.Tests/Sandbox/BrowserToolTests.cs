using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.Mcp;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Core.Tests.Sandbox;

public class BrowserToolTests
{
    [Fact]
    public void action_mapping_translates_browser_actions_to_playwright_mcp_tools()
    {
        using var navDoc = JsonDocument.Parse("""{"action":"navigate","url":"https://example.com"}""");
        BrowserTool.TryMapAction(navDoc.RootElement, out var navTool, out var navArgs, out var navErr).ShouldBeTrue();
        navErr.ShouldBeNull();
        navTool.ShouldBe("browser_navigate");
        JsonDocument.Parse(navArgs!).RootElement.GetProperty("url").GetString().ShouldBe("https://example.com");

        using var shotDoc = JsonDocument.Parse("""{"action":"screenshot","full_page":true}""");
        BrowserTool.TryMapAction(shotDoc.RootElement, out var shotTool, out var shotArgs, out _).ShouldBeTrue();
        shotTool.ShouldBe("browser_take_screenshot");
        var shotRoot = JsonDocument.Parse(shotArgs!).RootElement;
        shotRoot.GetProperty("type").GetString().ShouldBe("png");
        shotRoot.GetProperty("fullPage").GetBoolean().ShouldBeTrue();

        using var tabsDoc = JsonDocument.Parse("""{"action":"tabs","tab_action":"select","index":1}""");
        BrowserTool.TryMapAction(tabsDoc.RootElement, out var tabsTool, out var tabsArgs, out _).ShouldBeTrue();
        tabsTool.ShouldBe("browser_tabs");
        var tabsRoot = JsonDocument.Parse(tabsArgs!).RootElement;
        tabsRoot.GetProperty("action").GetString().ShouldBe("select");
        tabsRoot.GetProperty("index").GetInt32().ShouldBe(1);

        using var badDoc = JsonDocument.Parse("""{"action":"nope"}""");
        BrowserTool.TryMapAction(badDoc.RootElement, out _, out _, out var badErr).ShouldBeFalse();
        badErr.ShouldNotBeNull().ShouldContain("Unknown browser action");

        using var runCodeDoc = JsonDocument.Parse("""{"action":"run_code","code":"async (page) => 1"}""");
        BrowserTool.TryMapAction(runCodeDoc.RootElement, out var runTool, out var runArgs, out var runErr).ShouldBeTrue();
        runErr.ShouldBeNull();
        runTool.ShouldBe("browser_run_code_unsafe");
        JsonDocument.Parse(runArgs!).RootElement.GetProperty("code").GetString().ShouldBe("async (page) => 1");
    }

    [Fact]
    public async Task run_code_falls_back_to_legacy_browser_run_code_when_unsafe_tool_not_found()
    {
        var stdio = new StubStdioClient(tool => tool == "browser_run_code_unsafe"
            ? new McpCallResult(IsError: true, Content: "Tool \"browser_run_code_unsafe\" not found.")
            : new McpCallResult(IsError: false, Content: "ok"));
        var files = new InMemoryFiles();
        var services = new ServiceCollection()
            .AddSingleton<IMcpStdioClient>(stdio)
            .AddSingleton<IArtifactFileStore>(files)
            .AddSingleton(new ArtifactSettings())
            .BuildServiceProvider();

        var ctx = new TurnContext(
            new OrgId(Guid.NewGuid()),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            new PersonId(Guid.NewGuid()),
            new HashSet<PersonId>(),
            new AgentId("bill"),
            null,
            [],
            new TurnId(Guid.NewGuid()));

        var tool = new BrowserTool();
        var result = await tool.InvokeAsync(
            new ToolCall("c1", BrowserTool.Name, """{"action":"run_code","code":"async (page) => 1"}"""),
            ctx,
            services,
            CancellationToken.None);

        result.Outcome.ShouldBe(ToolOutcome.Succeeded);
        stdio.CalledTools.ShouldBe(["browser_run_code_unsafe", "browser_run_code"]);
    }

    [Fact]
    public async Task screenshot_uses_workspace_key_override_and_attaches_png_to_chat()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var stdio = new StubStdioClient(new McpCallResult(
            IsError: false,
            Content: "Screenshot taken.\n[image: image/png]",
            Images: [new McpImageContent("image/png", Convert.ToBase64String(png))]));
        var files = new InMemoryFiles();
        var services = new ServiceCollection()
            .AddSingleton<IMcpStdioClient>(stdio)
            .AddSingleton<IArtifactFileStore>(files)
            .AddSingleton(new ArtifactSettings())
            .BuildServiceProvider();

        var person = new PersonId(Guid.NewGuid());
        var ctx = new TurnContext(
            new OrgId(Guid.NewGuid()),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            person,
            new HashSet<PersonId>(),
            new AgentId("bill"),
            null,
            [],
            new TurnId(Guid.NewGuid()));

        var tool = new BrowserTool();
        var result = await tool.InvokeAsync(
            new ToolCall("c1", BrowserTool.Name, """{"action":"screenshot"}"""),
            ctx,
            services,
            CancellationToken.None);

        result.Outcome.ShouldBe(ToolOutcome.Succeeded);
        stdio.LastWorkspaceKeyOverride.ShouldBe(Workspaces.For(ctx).Key);
        stdio.LastServer?.Command.ShouldBe(BrowserTool.WrapperCommand);
        stdio.LastRemoteTool.ShouldBe("browser_take_screenshot");

        var file = result.Outputs.ShouldHaveSingleItem().ShouldBeOfType<FileOutput>();
        file.Title.ShouldBe("screenshot.png");
        file.FileExtension.ShouldBe(".png");
        files.Stored[file.ArtifactId].ShouldBe(png);
    }

    [Fact]
    public async Task share_screen_ensures_desktop_and_emits_live_screen_preview_output()
    {
        string? ranWorkspace = null;
        string? ranCommand = null;
        var sandbox = new StubSandbox((ws, req) =>
        {
            ranWorkspace = ws;
            ranCommand = req.Command;
            return new RunResult(0, """{"running":true,"display":":99","port":6080}""", "", RunEnd.Exited, false);
        });
        var services = new ServiceCollection()
            .AddSingleton<ISandboxClient>(sandbox)
            .BuildServiceProvider();

        var person = new PersonId(Guid.NewGuid());
        var ctx = new TurnContext(
            new OrgId(Guid.NewGuid()),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            person,
            new HashSet<PersonId>(),
            new AgentId("bill"),
            null,
            [],
            new TurnId(Guid.NewGuid()));

        var tool = new BrowserTool();
        var res = await tool.InvokeAsync(
            new ToolCall("c1", BrowserTool.Name, """{"action":"share_screen"}"""),
            ctx,
            services,
            CancellationToken.None);

        res.Outcome.ShouldBe(ToolOutcome.Succeeded);
        ranWorkspace.ShouldBe(Workspaces.For(ctx).Key);
        ranCommand.ShouldBe("/usr/local/bin/meshstead-screen ensure");

        var preview = res.Outputs.ShouldHaveSingleItem().ShouldBeOfType<PreviewOutput>();
        preview.Port.ShouldBe(6080);
        preview.Path.ShouldBe("/vnc.html?autoconnect=1&resize=scale&view_only=1");
        preview.Title.ShouldBe("Live Desktop Screen");
        preview.Agent.ShouldBe("bill");
    }

    private sealed class StubSandbox(Func<string, RunRequest, RunResult> onRun) : ISandboxClient
    {
        public Task<RunResult> RunAsync(string workspace, RunRequest request, CancellationToken ct) =>
            Task.FromResult(onRun(workspace, request));
        public Task<FileContent?> ReadFileAsync(string workspace, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<WriteFileResult> WriteFileAsync(string workspace, string path, WriteFileRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<FileListing?> ListAsync(string workspace, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RestoreAsync(string workspace, string checkpoint, bool replaceCopy, CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxStatus> StatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxExport?> ExportAsync(string workspace, string path, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkspaceManifest?> ManifestAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<WorkspaceUsage> UsageAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<SandboxZip> ZipAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<ListeningPorts> ListPortsAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> OpenTcpAsync(string workspace, int port, CancellationToken ct) => throw new NotSupportedException();
        public Task StopAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteWorkspaceAsync(string workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteCheckpointsAsync(string workspace, IReadOnlyList<string> checkpoints, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class StubStdioClient(Func<string, McpCallResult> onCall) : IMcpStdioClient
    {
        public StubStdioClient(McpCallResult reply) : this(_ => reply) { }

        public McpServer? LastServer { get; private set; }
        public string? LastRemoteTool { get; private set; }
        public string? LastWorkspaceKeyOverride { get; private set; }
        public List<string> CalledTools { get; } = [];

        public Task<McpSyncResult> DiscoverToolsAsync(OrgId org, string slug, string command, IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string> env, CancellationToken ct, IReadOnlyDictionary<string, string>? plainEnv = null) =>
            Task.FromResult(new McpSyncResult([]));

        public Task<McpCallResult> CallToolAsync(OrgId org, RoomId? room, McpServer server, IReadOnlyDictionary<string, string> env,
            string remoteToolName, string argumentsJson, CancellationToken ct, IReadOnlyDictionary<string, string>? plainEnv = null,
            string? workspaceKeyOverride = null, IMcpElicitationHandler? elicitationHandler = null)
        {
            LastServer = server;
            LastRemoteTool = remoteToolName;
            LastWorkspaceKeyOverride = workspaceKeyOverride;
            CalledTools.Add(remoteToolName);
            return Task.FromResult(onCall(remoteToolName));
        }
    }

    private sealed class InMemoryFiles : IArtifactFileStore
    {
        public Dictionary<string, byte[]> Stored { get; } = new(StringComparer.Ordinal);

        public async Task<StoredFile?> WriteAsync(Guid threadId, string artifactId, Stream source, long maxBytes, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            await source.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            Stored[artifactId] = bytes;
            return new StoredFile(bytes.Length, "sha256");
        }

        public Task<Stream?> OpenReadAsync(Guid threadId, string artifactId, CancellationToken ct) =>
            Task.FromResult<Stream?>(Stored.TryGetValue(artifactId, out var b) ? new MemoryStream(b, writable: false) : null);

        public Task DeleteAsync(Guid threadId, string artifactId)
        {
            Stored.Remove(artifactId);
            return Task.CompletedTask;
        }

        public Task DeleteThreadAsync(Guid threadId)
        {
            Stored.Clear();
            return Task.CompletedTask;
        }
    }
}
