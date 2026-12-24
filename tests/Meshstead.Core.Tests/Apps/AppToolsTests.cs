using System.Text.Json;
using Meshstead.Apps;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Tools.Apps;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Meshstead.Core.Tests.Apps;

/// <summary>
/// DB-less contract tests for the Meshstead Apps agent tools (registration, deferral,
/// description limits/anti-patterns, unattended refusal, and argument validation).
/// Full Marten/Postgres integration tests live in <c>Meshstead.Web.Tests/Apps/AppToolsIntegrationTests.cs</c>.
/// </summary>
public class AppToolsTests
{
    private static readonly OrgId OrgA = new(Guid.NewGuid());
    private static readonly PersonId Owner = new(Guid.NewGuid());
    private static readonly RoomId PrivateRoom = new(Guid.NewGuid());
    private static readonly ThreadId Thread = new(Guid.NewGuid());
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 17, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static TurnContext Ctx(IReadOnlyList<Initiator>? initiatedBy = null) => new(
        OrgA,
        PrivateRoom,
        Thread,
        Owner,
        new HashSet<PersonId> { Owner },
        new AgentId("helper"),
        null,
        initiatedBy ?? [new Initiator(InitiatorKind.Person, Owner.ToString())],
        new TurnId(Guid.NewGuid()));

    private static ToolCall Call(string tool, object args) =>
        new("call-1", tool, JsonSerializer.Serialize(args));

    [Fact]
    public void app_tools_are_registered_in_apps_group_and_deferred_by_default()
    {
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection().AddMeshsteadTools(config);
        var toolTypes = services.Where(d => d.ServiceType == typeof(ITool)).Select(d => d.ImplementationType).ToList();

        toolTypes.ShouldContain(typeof(AppPublishTool));
        toolTypes.ShouldContain(typeof(AppListTool));
        toolTypes.ShouldContain(typeof(AppReadStateTool));
        toolTypes.ShouldContain(typeof(AppWriteStateTool));

        ToolGroups.Apps.ShouldBe("Apps");
        McpToolSearch.SpecialtyBuiltInGroups.ShouldContain(ToolGroups.Apps);

        var clock = new FixedClock(Now);
        new AppPublishTool(clock).Definition.Group.ShouldBe(ToolGroups.Apps);
        new AppPublishTool(clock).Definition.Effect.ShouldBe(ToolEffect.Write);
        new AppListTool().Definition.Group.ShouldBe(ToolGroups.Apps);
        new AppListTool().Definition.Effect.ShouldBe(ToolEffect.Read);
        new AppReadStateTool().Definition.Group.ShouldBe(ToolGroups.Apps);
        new AppReadStateTool().Definition.Effect.ShouldBe(ToolEffect.Read);
        new AppWriteStateTool(clock).Definition.Group.ShouldBe(ToolGroups.Apps);
        new AppWriteStateTool(clock).Definition.Effect.ShouldBe(ToolEffect.Write);
    }

    [Fact]
    public void app_publish_description_documents_limits_and_warns_against_crms_and_backends()
    {
        var desc = new AppPublishTool(new FixedClock(Now)).Definition.Description;

        desc.ShouldContain("2 MiB");
        desc.ShouldContain("inline CSS/JS");
        desc.ShouldContain("connect-src 'none'");
        desc.ShouldContain("no external CDNs");
        desc.ShouldContain("window.meshstead.storage");
        desc.ShouldContain("200 keys");
        desc.ShouldContain("64 KiB");
        desc.ShouldContain("no SQL");
        desc.ShouldContain("app_write_state");
        desc.ShouldContain("CRM");
        desc.ShouldContain("ERP");
        desc.ShouldContain("backend server");
        desc.ShouldContain("standalone project");
    }

    [Fact]
    public async Task app_publish_refuses_unattended_initiators_before_touching_storage()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var tool = new AppPublishTool(new FixedClock(Now));

        var result = await tool.InvokeAsync(
            Call(AppPublishTool.Name, new
            {
                name = "Scheduled App",
                scope = "personal",
                html = "<!doctype html><html><body>hi</body></html>",
            }),
            Ctx(initiatedBy: [new Initiator(InitiatorKind.Job, Guid.NewGuid().ToString())]),
            services,
            CancellationToken.None);

        result.Outcome.ShouldBe(ToolOutcome.Failed);
        result.Content.ShouldContain("Unattended");
        result.Content.ShouldContain("app_write_state");
    }

    [Fact]
    public async Task app_publish_validates_arguments_before_touching_storage()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var tool = new AppPublishTool(new FixedClock(Now));
        var html = "<!doctype html><html><body>hi</body></html>";

        // Both path and html supplied.
        (await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "X", scope = "personal", html, path = "index.html" }),
            Ctx(), services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        // Neither path nor html supplied.
        (await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "X", scope = "personal" }),
            Ctx(), services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        // Invalid scope.
        (await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "X", scope = "public", html }),
            Ctx(), services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        // Path traversal rejected.
        (await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "X", scope = "personal", path = "../secret.html" }),
            Ctx(), services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        // Invalid slug.
        (await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "X", slug = "a", scope = "personal", html }),
            Ctx(), services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        // Summary too long.
        (await tool.InvokeAsync(
            Call(AppPublishTool.Name, new { name = "X", scope = "personal", summary = new string('s', AppPublishTool.MaxSummaryLength + 1), html }),
            Ctx(), services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);
    }

    [Fact]
    public async Task state_tools_validate_key_and_value_size_before_touching_storage()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var read = new AppReadStateTool();
        var write = new AppWriteStateTool(new FixedClock(Now));

        (await read.InvokeAsync(
            Call(AppReadStateTool.Name, new { app = "my-app", key = "bad key!" }),
            Ctx(), services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        (await write.InvokeAsync(
            Call(AppWriteStateTool.Name, new { app = "my-app", key = "bad/key", value = 1 }),
            Ctx(), services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        (await write.InvokeAsync(
            Call(AppWriteStateTool.Name, new { app = "my-app", key = "ok" }),
            Ctx(), services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        var huge = new string('x', AppStateDocument.MaxValueBytes + 1);
        var tooBig = await write.InvokeAsync(
            Call(AppWriteStateTool.Name, new { app = "my-app", key = "big", value = huge }),
            Ctx(), services, CancellationToken.None);
        tooBig.Outcome.ShouldBe(ToolOutcome.Failed);
        tooBig.Content.ShouldContain("64 KiB");
    }
}
