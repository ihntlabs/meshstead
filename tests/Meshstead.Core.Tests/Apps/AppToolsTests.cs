using System.Text.Json;
using Meshstead.Apps;
using Meshstead.Mcp;
using Meshstead.Orgs;
using Meshstead.Secrets;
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
        toolTypes.ShouldContain(typeof(AppSqlQueryTool));
        toolTypes.ShouldContain(typeof(AppSqlExecTool));
        toolTypes.ShouldContain(typeof(AppGetBundleTool));

        ToolGroups.Apps.ShouldBe("Apps");
        McpToolSearch.SpecialtyBuiltInGroups.ShouldContain(ToolGroups.Apps);

        var clock = new FixedClock(Now);
        new AppPublishTool(clock).Definition.Group.ShouldBe(ToolGroups.Apps);
        new AppPublishTool(clock).Definition.Effect.ShouldBe(ToolEffect.Write);
        new AppListTool().Definition.Group.ShouldBe(ToolGroups.Apps);
        new AppListTool().Definition.Effect.ShouldBe(ToolEffect.Read);
        new AppListTool().Definition.Description.ShouldContain("source_workspace_path");
        new AppReadStateTool().Definition.Group.ShouldBe(ToolGroups.Apps);
        new AppReadStateTool().Definition.Effect.ShouldBe(ToolEffect.Read);
        new AppWriteStateTool(clock).Definition.Group.ShouldBe(ToolGroups.Apps);
        new AppWriteStateTool(clock).Definition.Effect.ShouldBe(ToolEffect.Write);
        new AppSqlQueryTool().Definition.Group.ShouldBe(ToolGroups.Apps);
        new AppSqlQueryTool().Definition.Effect.ShouldBe(ToolEffect.Read);
        new AppSqlExecTool().Definition.Group.ShouldBe(ToolGroups.Apps);
        new AppSqlExecTool().Definition.Effect.ShouldBe(ToolEffect.Write);
        new AppGetBundleTool().Definition.Group.ShouldBe(ToolGroups.Apps);
        new AppGetBundleTool().Definition.Effect.ShouldBe(ToolEffect.Read);
    }

    [Fact]
    public void app_publish_description_documents_limits_and_warns_against_crms_and_backends()
    {
        var desc = new AppPublishTool(new FixedClock(Now)).Definition.Description;

        desc.Length.ShouldBeLessThanOrEqualTo(ToolRegistry.MaxDescriptionChars);
        desc.ShouldContain("5 MiB");
        desc.ShouldContain("32 assets");
        desc.ShouldContain("connect-src 'none'");
        desc.ShouldContain("window.meshstead.db");
        desc.ShouldContain("256 MiB SQLite");
        desc.ShouldContain("500 MiB/250 files, <= 15 MiB/file");
        desc.ShouldContain("files.{list,upload,getDataUrl,delete}");
        desc.ShouldContain("no SVG");
        desc.ShouldContain("lists.{list,addItem,addItems}");
        desc.ShouldContain("storage");
        desc.ShouldContain("onThemeChange");
        desc.ShouldContain("--color-background-primary");
        desc.ShouldContain("--color-text-primary");
        desc.ShouldContain("--color-background-inverse");
        desc.ShouldContain("--color-border-primary");
        desc.ShouldContain("app_sql_query");
        desc.ShouldContain("app_sql_exec");
        desc.ShouldContain("app_write_state");
        desc.ShouldContain("app_get_bundle");

        var custom = new AppStorageSettings
        {
            MaxDatabaseBytes = 1024L * 1024 * 1024,
            MaxFileBytes = 25 * 1024 * 1024,
            MaxFilesPerApp = 400,
            MaxTotalFileBytesPerApp = 2L * 1024 * 1024 * 1024,
        };
        var customPublishDesc = new AppPublishTool(new FixedClock(Now), custom).Definition.Description;
        customPublishDesc.Length.ShouldBeLessThanOrEqualTo(ToolRegistry.MaxDescriptionChars);
        customPublishDesc.ShouldContain("1 GiB SQLite");
        customPublishDesc.ShouldContain("2 GiB/400 files, <= 25 MiB/file");

        var customExecDesc = new AppSqlExecTool(custom).Definition.Description;
        customExecDesc.ShouldContain("1 GiB limit");
        desc.ShouldContain("CRM");
        desc.ShouldContain("ERP");
        desc.ShouldContain("public websites");
        desc.ShouldContain("backend servers");
        desc.ShouldContain("standalone project");
    }

    private sealed class StaticSecrets(params string[] values) : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(values);
    }

    private sealed class ThrowingSecrets : IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => throw new InvalidOperationException("vault down");
    }

    [Fact]
    public async Task sql_tools_validate_arguments_and_exec_fails_closed_on_secrets()
    {
        var secret = "sk-test-secret-for-sql-exec-999999";
        var services = new ServiceCollection()
            .AddSingleton<IKnownSecrets>(new StaticSecrets(secret))
            .BuildServiceProvider();
        var query = new AppSqlQueryTool();
        var exec = new AppSqlExecTool();

        // Missing or empty sql.
        (await query.InvokeAsync(
            Call(AppSqlQueryTool.Name, new { app = "my-app", sql = "  " }),
            Ctx(), services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        // Non-array params.
        (await query.InvokeAsync(
            Call(AppSqlQueryTool.Name, new { app = "my-app", sql = "SELECT 1", @params = "bad" }),
            Ctx(), services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        // Too many params.
        (await exec.InvokeAsync(
            Call(AppSqlExecTool.Name, new { app = "my-app", sql = "SELECT 1", @params = Enumerable.Range(0, AppSqliteService.MaxParams + 1).ToArray() }),
            Ctx(), services, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Failed);

        // Secret inside sql text refused before touching DB.
        var secretInSql = await exec.InvokeAsync(
            Call(AppSqlExecTool.Name, new { app = "my-app", sql = $"INSERT INTO notes VALUES ('{secret}')" }),
            Ctx(), services, CancellationToken.None);
        secretInSql.Outcome.ShouldBe(ToolOutcome.Failed);
        secretInSql.Content.ShouldContain("secret");

        // Secret inside params refused before touching DB.
        var secretInParams = await exec.InvokeAsync(
            Call(AppSqlExecTool.Name, new { app = "my-app", sql = "INSERT INTO notes VALUES (?)", @params = new[] { secret } }),
            Ctx(), services, CancellationToken.None);
        secretInParams.Outcome.ShouldBe(ToolOutcome.Failed);
        secretInParams.Content.ShouldContain("secret");

        // Secret store failure fails closed.
        var brokenServices = new ServiceCollection()
            .AddSingleton<IKnownSecrets>(new ThrowingSecrets())
            .BuildServiceProvider();
        var unavailable = await exec.InvokeAsync(
            Call(AppSqlExecTool.Name, new { app = "my-app", sql = "INSERT INTO notes VALUES ('ok')" }),
            Ctx(), brokenServices, CancellationToken.None);
        unavailable.Outcome.ShouldBe(ToolOutcome.Failed);
        unavailable.Content.ShouldContain("secret hygiene");
    }

    [Fact]
    public async Task app_get_bundle_validates_arguments_before_touching_storage()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var tool = new AppGetBundleTool();

        (await tool.InvokeAsync(Call(AppGetBundleTool.Name, new { }), Ctx(), services, CancellationToken.None))
            .Outcome.ShouldBe(ToolOutcome.Failed);
        (await tool.InvokeAsync(Call(AppGetBundleTool.Name, new { app = "my-app", version = 0 }), Ctx(), services, CancellationToken.None))
            .Outcome.ShouldBe(ToolOutcome.Failed);
        (await tool.InvokeAsync(Call(AppGetBundleTool.Name, new { app = "my-app", offset = -1 }), Ctx(), services, CancellationToken.None))
            .Outcome.ShouldBe(ToolOutcome.Failed);
        (await tool.InvokeAsync(Call(AppGetBundleTool.Name, new { app = "my-app", maxChars = AppGetBundleTool.MaxAllowedChars + 1 }), Ctx(), services, CancellationToken.None))
            .Outcome.ShouldBe(ToolOutcome.Failed);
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
