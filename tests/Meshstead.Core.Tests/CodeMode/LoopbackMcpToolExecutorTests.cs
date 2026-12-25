using System.Text;
using Meshstead.Agents;
using Meshstead.Devices;
using Meshstead.Orgs;
using Meshstead.Plugins;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Tools.CodeMode;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Core.Tests.CodeMode;

public sealed class LoopbackMcpToolExecutorTests
{
    private static readonly Guid OrgGuid = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid RoomGuid = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ThreadGuid = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid PersonGuid = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid OtherPersonGuid = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid DeviceGuid = Guid.Parse("66666666-6666-6666-6666-666666666666");
    private static readonly Guid TurnGuid = Guid.Parse("77777777-7777-7777-7777-777777777777");

    private static TurnContext MakeContext() =>
        new(
            new OrgId(OrgGuid),
            new RoomId(RoomGuid),
            new ThreadId(ThreadGuid),
            new PersonId(PersonGuid),
            new HashSet<PersonId> { new(PersonGuid) },
            new AgentId("acp-123456-claude"),
            ActingAgent: null,
            InitiatedBy: [Initiators.Person(new PersonId(PersonGuid))],
            Turn: new TurnId(TurnGuid));

    private static AgentDefinition MakeAgent(List<string>? loopbackTools = null, bool enableLoopback = true) => new()
    {
        Id = ExternalAgentIds.ForPersonalNode(DeviceGuid, "claude"),
        OrgId = OrgGuid,
        DisplayName = "Claude Code",
        Runtime = AgentRuntimeKind.ExternalAcp,
        OwnerPersonId = PersonGuid,
        External = new ExternalAgentConfig(
            DeviceGuid,
            "Work Laptop",
            "claude",
            "claude-code",
            LoopbackMcpTools: loopbackTools,
            EnableLoopbackMcp: enableLoopback),
    };

    private static Organization MakeOrg(List<string>? enabledPlugins = null) => new()
    {
        Id = OrgGuid,
        Name = "Test Org",
        EnabledPlugins = enabledPlugins ?? [],
    };

    private static OrgSnapshot MakeSnapshot() =>
        new(
            new OrgId(OrgGuid),
            new Dictionary<PersonId, OrgRole>
            {
                [new PersonId(PersonGuid)] = OrgRole.Member,
                [new PersonId(OtherPersonGuid)] = OrgRole.Member,
            },
            new Dictionary<RoomId, IReadOnlySet<PersonId>>
            {
                [new RoomId(RoomGuid)] = new HashSet<PersonId> { new(PersonGuid) },
            });

    [Fact]
    public void every_allowed_platform_tool_is_registered_in_real_tool_registry()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var config = new ConfigurationBuilder().Build();
        services.AddMeshsteadTools(config);

        var registeredTypes = services
            .Where(d => d.ServiceType == typeof(ITool) && d.ImplementationType is not null)
            .Select(d => d.ImplementationType!)
            .ToList();

        // Check every registered ITool whose Name constant or parameterless instance matches our allowlist.
        var registeredNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in registeredTypes)
        {
            if (type.GetConstructor(Type.EmptyTypes) is not null)
            {
                var tool = (ITool)Activator.CreateInstance(type)!;
                registeredNames.Add(tool.Definition.Name);
                continue;
            }

            // Tools with DI constructors expose Name / ToolName constants or are instantiated via uninitialized object + static constants.
            var nameField = type.GetField("Name", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            if (nameField?.GetRawConstantValue() is string constName)
                registeredNames.Add(constName);
        }

        // Also cover constant-holder classes (KnowledgeTools, MemoryTools, ListTools, SkillTools) whose ITool types live in ToolsServices.
        registeredNames.Add(Meshstead.Knowledge.KnowledgeTools.Search);
        registeredNames.Add(Meshstead.Knowledge.KnowledgeTools.List);
        registeredNames.Add(Meshstead.Knowledge.KnowledgeTools.Read);
        registeredNames.Add(Meshstead.Memories.MemoryTools.Save);
        registeredNames.Add(Meshstead.Memories.MemoryTools.Search);
        registeredNames.Add(Meshstead.Skills.SkillTools.View);
        registeredNames.Add(Meshstead.Tools.ListTools.Read);
        registeredNames.Add(Meshstead.Tools.ListTools.Add);
        registeredNames.Add(Meshstead.Tools.ListTools.Done);

        foreach (var allowed in LoopbackMcpToolPolicy.AllowedPlatformTools)
        {
            registeredNames.ShouldContain(allowed, $"Expected allowlisted loopback tool '{allowed}' to be registered in ToolRegistry.");
        }

        // Verify the matching ITool implementation types are actually registered in AddMeshsteadTools.
        var typeNames = registeredTypes.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var expectedType in new[]
        {
            "KnowledgeSearchTool", "KnowledgeListTool", "KnowledgeReadTool",
            "MemorySearchTool", "MemorySaveTool", "SessionSearchTool",
            "ListReadTool", "ListAddTool", "ListDoneTool",
            "BoardListTool", "ArtifactReadTool", "CurrentTimeTool",
            "SkillViewTool", "CardCommentTool", "CardCreateTool",
            "CardUpdateTool", "CardMoveTool", "RenderCardTool",
        })
        {
            typeNames.ShouldContain(expectedType);
        }
    }

    [Theory]
    [InlineData("terminal")]
    [InlineData("execute_code")]
    [InlineData("process")]
    [InlineData("read_file")]
    [InlineData("write_file")]
    [InlineData("edit_file")]
    [InlineData("list_files")]
    [InlineData("search_files")]
    [InlineData("share_file")]
    [InlineData("browser")]
    [InlineData("workspace_preview")]
    [InlineData("skill_run_script")]
    [InlineData("delegate_task")]
    [InlineData("ask_advisor")]
    [InlineData("vault_fill")]
    [InlineData("request_credentials")]
    [InlineData("ssh_key_generate")]
    [InlineData("admin_manage_agent")]
    [InlineData("admin_manage_settings")]
    [InlineData("admin_request_config")]
    [InlineData("device_status")]
    [InlineData("device_exec")]
    [InlineData("device_mcp_app_foo")]
    [InlineData("bridge_mcp_srv_bar")]
    [InlineData("bridge_ha_list_entities")]
    [InlineData("mcp_custom_tool")]
    [InlineData("memory_forget")]
    [InlineData("job_manage")]
    [InlineData("job_check")]
    [InlineData("card_dispatch")]
    [InlineData("card_assign")]
    [InlineData("list_clear")]
    [InlineData("skill_manage")]
    [InlineData("knowledge_write")]
    [InlineData("react_to_message")]
    [InlineData("scratchpad")]
    public void policy_unconditionally_denies_blocked_tools(string toolName)
    {
        var agent = MakeAgent();
        var org = MakeOrg();

        LoopbackMcpToolPolicy.IsHardBlocked(toolName).ShouldBeTrue($"Expected '{toolName}' to be hard-blocked.");
        LoopbackMcpToolPolicy.IsAllowed(toolName, agent, org).ShouldBeFalse($"Expected '{toolName}' to be denied.");
    }

    [Fact]
    public void policy_intersects_agent_loopback_tools_and_respects_enable_flag_and_plugins()
    {
        var org = MakeOrg(enabledPlugins: []);
        var defaultAgent = MakeAgent();
        var restrictedAgent = MakeAgent(loopbackTools: ["knowledge_search", "terminal", "current_time"]);
        var disabledAgent = MakeAgent(enableLoopback: false);

        LoopbackMcpToolPolicy.IsAllowed("knowledge_search", defaultAgent, org).ShouldBeTrue();
        LoopbackMcpToolPolicy.IsAllowed("render_card", defaultAgent, org).ShouldBeTrue();

        LoopbackMcpToolPolicy.IsAllowed("knowledge_search", restrictedAgent, org).ShouldBeTrue();
        LoopbackMcpToolPolicy.IsAllowed("current_time", restrictedAgent, org).ShouldBeTrue();
        LoopbackMcpToolPolicy.IsAllowed("memory_save", restrictedAgent, org).ShouldBeFalse();
        // Hard-blocked tool remains denied even if explicitly listed on the agent.
        LoopbackMcpToolPolicy.IsAllowed("terminal", restrictedAgent, org).ShouldBeFalse();

        LoopbackMcpToolPolicy.IsAllowed("knowledge_search", disabledAgent, org).ShouldBeFalse();

        var pluginCatalog = new StubPluginCatalog(new Dictionary<string, string> { ["board_list"] = "boards-plugin" });
        LoopbackMcpToolPolicy.IsAllowed("board_list", defaultAgent, org, plugins: pluginCatalog).ShouldBeFalse();

        var enabledOrg = MakeOrg(enabledPlugins: ["boards-plugin"]);
        LoopbackMcpToolPolicy.IsAllowed("board_list", defaultAgent, enabledOrg, plugins: pluginCatalog).ShouldBeTrue();
    }

    [Fact]
    public async Task executor_enforces_24_call_budget_64kib_truncation_secret_scrub_and_timeout()
    {
        var secret = "sk-live-loopback-secret-99887766";
        var largeBody = new string('x', 80 * 1024);

        var invoked = 0;
        var fakeSearch = new StubTool(
            "knowledge_search",
            "Search knowledge",
            TimeSpan.FromSeconds(10),
            (call, ctx) =>
            {
                invoked++;
                return Task.FromResult(ToolResult.Ok(
                    $"ok #{invoked} \u001b[31mred\u001b[0m \u202Ebidi sk-live-\u200Bloopback-secret-99887766",
                    Visibility.Of(Scope.Room(ctx.Room))));
            });

        var bigRead = new StubTool(
            "knowledge_read",
            "Read knowledge",
            TimeSpan.FromSeconds(10),
            (_, ctx) => Task.FromResult(ToolResult.Ok(largeBody, Visibility.Of(Scope.Room(ctx.Room)))));

        var slowList = new StubTool(
            "knowledge_list",
            "Slow list",
            TimeSpan.FromMilliseconds(50),
            async (_, ctx) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                return ToolResult.Ok("late", Visibility.Of(Scope.Room(ctx.Room)));
            });

        var (executor, provider) = BuildExecutor(
            [fakeSearch, bigRead, slowList],
            secrets: [secret]);
        await using var _ = provider;

        var ctx = MakeContext();
        var agent = MakeAgent();
        var org = MakeOrg();

        // Call #24 (callCountSoFar = 23) succeeds and is scrubbed.
        var call24 = await executor.ExecuteAsync(ctx, agent, org, "knowledge_search", "{}", callCountSoFar: 23, CancellationToken.None);
        call24.Ok.ShouldBeTrue();
        call24.IsError.ShouldBeFalse();
        call24.ScrubbedText.ShouldNotContain(secret);
        call24.ScrubbedText.ShouldNotContain("\u001b[31m");
        call24.ScrubbedText.ShouldNotContain("\u202E");
        call24.ScrubbedText.ShouldNotContain("\u200B");

        // Call #25 (callCountSoFar = 24) fails closed immediately without invoking the tool.
        var call25 = await executor.ExecuteAsync(ctx, agent, org, "knowledge_search", "{}", callCountSoFar: 24, CancellationToken.None);
        call25.Ok.ShouldBeFalse();
        call25.IsError.ShouldBeTrue();
        call25.ScrubbedText.ShouldContain("24");
        invoked.ShouldBe(1);

        // 64 KiB output truncation.
        var big = await executor.ExecuteAsync(ctx, agent, org, "knowledge_read", "{}", callCountSoFar: 0, CancellationToken.None);
        big.Ok.ShouldBeTrue();
        Encoding.UTF8.GetByteCount(big.ScrubbedText).ShouldBeLessThanOrEqualTo(LoopbackMcpToolExecutor.MaxResultBytes);
        big.ScrubbedText.ShouldEndWith(LoopbackMcpToolExecutor.TruncatedMarker);

        // Timeout enforced.
        LoopbackMcpToolExecutor.PerCallTimeout.ShouldBe(TimeSpan.FromSeconds(15));
        var timedOut = await executor.ExecuteAsync(ctx, agent, org, "knowledge_list", "{}", callCountSoFar: 0, CancellationToken.None);
        timedOut.Ok.ShouldBeFalse();
        timedOut.IsError.ShouldBeTrue();
        timedOut.ScrubbedText.ShouldContain("timed out");
    }

    [Fact]
    public async Task executor_fails_closed_on_approval_needed_and_visibility_mismatch()
    {
        var invoked = 0;
        var approvalTool = new StubTool(
            "memory_save",
            "Save memory",
            TimeSpan.FromSeconds(10),
            (_, ctx) =>
            {
                invoked++;
                return Task.FromResult(ToolResult.Ok("should not run", Visibility.Of(Scope.Room(ctx.Room))));
            },
            approvalNeeded: (_, _) => Task.FromResult<ApprovalNeed?>(new ApprovalNeed("Needs approval", Scope.Room(new RoomId(RoomGuid)))));

        var otherVisibilityTool = new StubTool(
            "list_read",
            "Read list",
            TimeSpan.FromSeconds(10),
            (_, _) => Task.FromResult(ToolResult.Ok("secret other user data", Visibility.Of(Scope.Person(new PersonId(OtherPersonGuid))))));

        var (executor, provider) = BuildExecutor([approvalTool, otherVisibilityTool]);
        await using var _ = provider;

        var ctx = MakeContext();
        var agent = MakeAgent();
        var org = MakeOrg();

        var approvalRes = await executor.ExecuteAsync(ctx, agent, org, "memory_save", "{}", callCountSoFar: 0, CancellationToken.None);
        approvalRes.Ok.ShouldBeFalse();
        approvalRes.IsError.ShouldBeTrue();
        approvalRes.ScrubbedText.ShouldContain("interactive approval");
        invoked.ShouldBe(0);

        var visRes = await executor.ExecuteAsync(ctx, agent, org, "list_read", "{}", callCountSoFar: 0, CancellationToken.None);
        visRes.Ok.ShouldBeFalse();
        visRes.IsError.ShouldBeTrue();
        visRes.ScrubbedText.ShouldNotContain("secret other user data");
    }

    [Fact]
    public async Task executor_runs_render_card_and_emits_scrubbed_ui_card_part()
    {
        var secret = "sk-live-card-secret-123456";
        var (executor, provider) = BuildExecutor([new RenderCardTool()], secrets: [secret]);
        await using var _ = provider;

        var args = $$"""
            {
              "title": "Build status",
              "blocks": [
                { "type": "callout", "tone": "info", "text": "Token leaked: {{secret}}" }
              ]
            }
            """;

        var res = await executor.ExecuteAsync(MakeContext(), MakeAgent(), MakeOrg(), "render_card", args, callCountSoFar: 0, CancellationToken.None);
        res.Ok.ShouldBeTrue();
        res.IsError.ShouldBeFalse();
        res.Parts.ShouldNotBeNull();
        res.Parts!.Count.ShouldBe(1);
        var part = res.Parts[0];
        part.Kind.ShouldBe(TurnPartKinds.UiCard);
        part.KindVersion.ShouldBe(TurnPartKinds.UiCardVersion);
        part.DataJson.ShouldNotContain(secret);
        part.DataJson.ShouldContain("Build status");
    }

    private static (LoopbackMcpToolExecutor Executor, ServiceProvider Provider) BuildExecutor(
        IEnumerable<ITool> tools,
        IReadOnlyList<string>? secrets = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<ToolCallScope>();
        services.AddSingleton<IOrgSnapshotSource>(new StaticOrgSnapshotSource(MakeSnapshot()));
        var provider = services.BuildServiceProvider();

        var registry = new ToolRegistry(tools);
        var knownSecrets = secrets is { Count: > 0 }
            ? new IKnownSecrets[] { new StaticKnownSecrets(secrets) }
            : [];
        var sanitizer = new CodeModeResultSanitizer(knownSecrets);
        var executor = new LoopbackMcpToolExecutor(
            registry,
            sanitizer,
            provider.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System);
        return (executor, provider);
    }

    private sealed class StaticOrgSnapshotSource(OrgSnapshot snapshot) : IOrgSnapshotSource
    {
        public Task<OrgSnapshot> GetAsync(OrgId orgId, CancellationToken ct) => Task.FromResult(snapshot);
    }

    private sealed class StaticKnownSecrets(IReadOnlyList<string> secrets) : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => Task.FromResult(secrets);
        public IReadOnlyList<string> ForContent(IReadOnlyList<string> raw) => raw;
    }

    private sealed class StubPluginCatalog(IReadOnlyDictionary<string, string> toolPlugins) : IPluginCatalog
    {
        public IReadOnlyList<PluginInfo> All => [];
        public bool TryGet(string pluginId, out PluginInfo? plugin) { plugin = null; return false; }
        public string? PluginOfTool(string toolName) => toolPlugins.TryGetValue(toolName, out var p) ? p : null;
        public string? PluginOfConnectionKind(string kindId) => null;
        public string? PluginOfOAuthApp(string oauthAppId) => null;
    }

    private sealed class StubTool(
        string name,
        string description,
        TimeSpan timeout,
        Func<ToolCall, TurnContext, Task<ToolResult>> invoke,
        Func<ToolCall, TurnContext, Task<ApprovalNeed?>>? approvalNeeded = null) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, description, """{"type":"object"}""", ToolEffect.Read, timeout, ToolGroups.Basics);

        public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            approvalNeeded is not null ? approvalNeeded(call, ctx) : Task.FromResult<ApprovalNeed?>(null);

        public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            invoke(call, ctx);
    }
}
