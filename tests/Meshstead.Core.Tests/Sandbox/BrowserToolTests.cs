using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.Mcp;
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

    private sealed class StubStdioClient(McpCallResult reply) : IMcpStdioClient
    {
        public McpServer? LastServer { get; private set; }
        public string? LastRemoteTool { get; private set; }
        public string? LastWorkspaceKeyOverride { get; private set; }

        public Task<McpSyncResult> DiscoverToolsAsync(OrgId org, string slug, string command, IReadOnlyList<string> args,
            IReadOnlyDictionary<string, string> env, CancellationToken ct, IReadOnlyDictionary<string, string>? plainEnv = null) =>
            Task.FromResult(new McpSyncResult([]));

        public Task<McpCallResult> CallToolAsync(OrgId org, RoomId? room, McpServer server, IReadOnlyDictionary<string, string> env,
            string remoteToolName, string argumentsJson, CancellationToken ct, IReadOnlyDictionary<string, string>? plainEnv = null,
            string? workspaceKeyOverride = null)
        {
            LastServer = server;
            LastRemoteTool = remoteToolName;
            LastWorkspaceKeyOverride = workspaceKeyOverride;
            return Task.FromResult(reply);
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
