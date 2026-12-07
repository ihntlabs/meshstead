using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Knowledge;
using Meshstead.Orgs;
using Meshstead.Tools;
using Meshstead.Tools.Admin;
using Meshstead.Tools.Knowledge;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests;

[Collection("meshstead")]
public class AgentBuilderToolsTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static TurnContext TurnFor(
        Guid orgId, Guid roomId, Guid threadId, Guid speakerId, string agentId,
        IReadOnlyList<Initiator>? initiators = null, params Guid[] audience) =>
        new(new OrgId(orgId), new RoomId(roomId), new ThreadId(threadId), new PersonId(speakerId),
            audience.Length > 0 ? audience.Select(a => new PersonId(a)).ToHashSet() : [new PersonId(speakerId)],
            new AgentId(agentId), null, initiators ?? [], new TurnId(Guid.NewGuid()));

    [Fact]
    public async Task jules_to_scout_end_to_end_flow_and_non_admin_query()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();

        registry.TryGet(KnowledgeTools.Write, out var kwTool).ShouldBeTrue();
        registry.TryGet(AdminManageAgentTool.Name, out var agentTool).ShouldBeTrue();
        registry.TryGet(KnowledgeTools.Search, out var searchTool).ShouldBeTrue();

        var julesTurn = TurnFor(orgId, fam.PJ, fam.PJThread, fam.Jeff, "jules");

        // 1. Jules (for admin Jeff) creates the "scouting-america" org collection
        var createColArgs = JsonSerializer.Serialize(new
        {
            action = "create_collection",
            slug = "scouting-america",
            name = "Scouting America",
            description = "Advancement and merit badge handbook",
            scope = "org",
        });

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var need = await kwTool.ApprovalNeededAsync(new ToolCall("kw1", KnowledgeTools.Write, createColArgs), julesTurn, scope.ServiceProvider, CancellationToken.None);
            need.ShouldNotBeNull().Failure.ShouldBeNull();
            need.Target.ShouldBe(Scope.Org(new OrgId(orgId)));
            need.TurnKey.ShouldBe("knowledge-write:scouting-america");
            need.TurnLabel.ShouldNotBeNullOrWhiteSpace();
            need.StandingKey.ShouldBeNull();

            var res = await kwTool.InvokeAsync(new ToolCall("kw1", KnowledgeTools.Write, createColArgs), julesTurn, scope.ServiceProvider, CancellationToken.None);
            res.Outcome.ShouldBe(ToolOutcome.Succeeded);
        }

        // 2. Jules batch-upserts Obsidian-flavored docs into "scouting-america" (same TurnKey allows batching)
        var eagleArgs = JsonSerializer.Serialize(new
        {
            action = "upsert_doc",
            collection = "scouting-america",
            path = "advancement/eagle-rank.md",
            content = """
                ---
                title: Eagle Scout Rank Requirements
                tags:
                  - advancement
                  - eagle
                aliases:
                  - Eagle Rank
                ---
                # Eagle Scout Rank
                Complete 21 merit badges including [[merit-badges/camping]] and Citizenship in Society. #scouting
                """,
        });

        var campingArgs = JsonSerializer.Serialize(new
        {
            action = "upsert_doc",
            collection = "scouting-america",
            path = "merit-badges/camping.md",
            content = """
                # Camping Merit Badge
                Camp a total of at least 20 nights at designated Scouting campouts. #merit-badge
                """,
        });

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var need1 = await kwTool.ApprovalNeededAsync(new ToolCall("kw2", KnowledgeTools.Write, eagleArgs), julesTurn, scope.ServiceProvider, CancellationToken.None);
            need1.ShouldNotBeNull().Failure.ShouldBeNull();
            need1.TurnKey.ShouldBe("knowledge-write:scouting-america");
            need1.StandingKey.ShouldBeNull();

            var res1 = await kwTool.InvokeAsync(new ToolCall("kw2", KnowledgeTools.Write, eagleArgs), julesTurn, scope.ServiceProvider, CancellationToken.None);
            res1.Outcome.ShouldBe(ToolOutcome.Succeeded);
            using var doc1Json = JsonDocument.Parse(res1.Content);
            doc1Json.RootElement.GetProperty("path").GetString().ShouldBe("advancement/eagle-rank.md");
            doc1Json.RootElement.GetProperty("chunk_count").GetInt32().ShouldBeGreaterThan(0);
            var tags = doc1Json.RootElement.GetProperty("tags").EnumerateArray().Select(e => e.GetString()).ToList();
            tags.ShouldContain("advancement");
            tags.ShouldContain("scouting");
            var links = doc1Json.RootElement.GetProperty("links").EnumerateArray().Select(e => e.GetString()).ToList();
            links.ShouldContain("merit-badges/camping");

            var res2 = await kwTool.InvokeAsync(new ToolCall("kw3", KnowledgeTools.Write, campingArgs), julesTurn, scope.ServiceProvider, CancellationToken.None);
            res2.Outcome.ShouldBe(ToolOutcome.Succeeded);
        }

        // 3. Jules proposes creating the "scout" agent with knowledge_collections + read tools
        var createAgentArgs = JsonSerializer.Serialize(new
        {
            action = "create",
            id = "scout",
            display_name = "Scout",
            role = "Scouting America advancement guide",
            soul = "You help scouts and leaders with Scouting America requirements.",
            provider = "echo",
            model = "echo-1",
            tools = new[] { KnowledgeTools.Search, KnowledgeTools.List, KnowledgeTools.Read },
            knowledge_collections = new[] { "scouting-america" },
        });

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var need = await agentTool.ApprovalNeededAsync(new ToolCall("ag1", AdminManageAgentTool.Name, createAgentArgs), julesTurn, scope.ServiceProvider, CancellationToken.None);
            need.ShouldNotBeNull().Failure.ShouldBeNull();
            need.Target.ShouldBe(Scope.Org(new OrgId(orgId)));
            need.TurnKey.ShouldBeNull();
            need.StandingKey.ShouldBeNull();

            var res = await agentTool.InvokeAsync(new ToolCall("ag1", AdminManageAgentTool.Name, createAgentArgs), julesTurn, scope.ServiceProvider, CancellationToken.None);
            res.Outcome.ShouldBe(ToolOutcome.Succeeded);
        }

        // Verify AgentDefinition + AgentAudit persisted
        await using (var q = f.Host.DocumentStore().QuerySession())
        {
            var scout = await q.LoadAsync<AgentDefinition>("scout");
            scout.ShouldNotBeNull();
            scout.OrgId.ShouldBe(orgId);
            scout.DisplayName.ShouldBe("Scout");
            scout.Tools.ShouldBe([KnowledgeTools.List, KnowledgeTools.Read, KnowledgeTools.Search]);
            scout.KnowledgeCollectionIds.Count.ShouldBe(1);

            var audits = await q.Query<AgentAudit>().Where(a => a.OrgId == orgId && a.AgentId == "scout").ToListAsync();
            audits.Count.ShouldBe(1);
            audits[0].Kind.ShouldBe(AgentAuditKind.Created);
            audits[0].Actor.ShouldBe(fam.Jeff);
        }

        // 4. Non-admin member (Amanda) queries knowledge_search as Scout in another room
        var amandaTurn = TurnFor(orgId, fam.G, fam.GThread, fam.Amanda, "scout", audience: [fam.Amanda]);
        var searchArgs = JsonSerializer.Serialize(new { query = "Eagle Scout 21 merit badges" });

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            var searchRes = await searchTool.InvokeAsync(new ToolCall("ks1", KnowledgeTools.Search, searchArgs), amandaTurn, scope.ServiceProvider, CancellationToken.None);
            searchRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
            searchRes.Content.ShouldContain("scouting-america");
            searchRes.Content.ShouldContain("advancement/eagle-rank.md");
        }
    }

    [Fact]
    public async Task admin_manage_agent_validates_auth_args_and_updates_with_audit()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();
        registry.TryGet(AdminManageAgentTool.Name, out var agentTool).ShouldBeTrue();

        var validCreate = JsonSerializer.Serialize(new
        {
            action = "create",
            id = "planner",
            display_name = "Planner",
            provider = "echo",
            model = "echo-1",
            tools = new[] { KnowledgeTools.Search },
        });

        await using (var scope = f.Host.Services.CreateAsyncScope())
        {
            // Non-admin Amanda is rejected
            var amandaTurn = TurnFor(orgId, fam.G, fam.GThread, fam.Amanda, "jules");
            var nonAdminNeed = await agentTool.ApprovalNeededAsync(new ToolCall("a1", AdminManageAgentTool.Name, validCreate), amandaTurn, scope.ServiceProvider, CancellationToken.None);
            nonAdminNeed.ShouldNotBeNull().Failure.ShouldNotBeNull();

            // Job initiator is rejected
            var jobTurn = TurnFor(orgId, fam.PJ, fam.PJThread, fam.Jeff, "jules", [new Initiator(InitiatorKind.Job, Guid.NewGuid().ToString())]);
            var jobNeed = await agentTool.ApprovalNeededAsync(new ToolCall("a2", AdminManageAgentTool.Name, validCreate), jobTurn, scope.ServiceProvider, CancellationToken.None);
            jobNeed.ShouldNotBeNull().Failure.ShouldNotBeNull();

            // Unknown tool / unknown collection / unknown group are rejected
            var adminTurn = TurnFor(orgId, fam.PJ, fam.PJThread, fam.Jeff, "jules");
            var badTool = JsonSerializer.Serialize(new { action = "create", id = "planner", display_name = "Planner", provider = "echo", model = "echo-1", tools = new[] { "no_such_tool" } });
            (await agentTool.ApprovalNeededAsync(new ToolCall("a3", AdminManageAgentTool.Name, badTool), adminTurn, scope.ServiceProvider, CancellationToken.None))!.Failure.ShouldNotBeNull();

            var badCol = JsonSerializer.Serialize(new { action = "create", id = "planner", display_name = "Planner", provider = "echo", model = "echo-1", knowledge_collections = new[] { "missing-col" } });
            (await agentTool.ApprovalNeededAsync(new ToolCall("a4", AdminManageAgentTool.Name, badCol), adminTurn, scope.ServiceProvider, CancellationToken.None))!.Failure.ShouldNotBeNull();

            var badGroup = JsonSerializer.Serialize(new { action = "create", id = "planner", display_name = "Planner", provider = "echo", model = "echo-1", group_ids = new[] { Guid.NewGuid().ToString() } });
            (await agentTool.ApprovalNeededAsync(new ToolCall("a5", AdminManageAgentTool.Name, badGroup), adminTurn, scope.ServiceProvider, CancellationToken.None))!.Failure.ShouldNotBeNull();

            // Create succeeds
            var createRes = await agentTool.InvokeAsync(new ToolCall("a6", AdminManageAgentTool.Name, validCreate), adminTurn, scope.ServiceProvider, CancellationToken.None);
            createRes.Outcome.ShouldBe(ToolOutcome.Succeeded);

            // Update succeeds and writes AgentAuditKind.Updated
            var updateArgs = JsonSerializer.Serialize(new
            {
                action = "update",
                id = "planner",
                role = "Trip & event planner",
                tools = new[] { KnowledgeTools.Search, KnowledgeTools.Read },
            });
            var updateRes = await agentTool.InvokeAsync(new ToolCall("a7", AdminManageAgentTool.Name, updateArgs), adminTurn, scope.ServiceProvider, CancellationToken.None);
            updateRes.Outcome.ShouldBe(ToolOutcome.Succeeded);
        }

        await using var q = f.Host.DocumentStore().QuerySession();
        var planner = await q.LoadAsync<AgentDefinition>("planner");
        planner.ShouldNotBeNull();
        planner.Role.ShouldBe("Trip & event planner");
        planner.Tools.ShouldBe([KnowledgeTools.Read, KnowledgeTools.Search]);

        var audits = await q.Query<AgentAudit>().Where(a => a.OrgId == orgId && a.AgentId == "planner").OrderBy(a => a.At).ToListAsync();
        audits.Select(a => a.Kind).ShouldBe([AgentAuditKind.Created, AgentAuditKind.Updated]);
    }

    [Fact]
    public async Task knowledge_write_enforces_personal_isolation_auth_secret_guard_and_delete()
    {
        var fam = await f.FamilyAsync();
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();
        registry.TryGet(KnowledgeTools.Write, out var kwTool).ShouldBeTrue();
        registry.TryGet(KnowledgeTools.Search, out var searchTool).ShouldBeTrue();

        var amandaPrivateTurn = TurnFor(orgId, fam.PJ, fam.PJThread, fam.Amanda, "jules", audience: [fam.Amanda]);
        var sharedTurn = TurnFor(orgId, fam.G, fam.GThread, fam.Amanda, "jules", audience: [fam.Amanda, fam.Jeff]);
        var jeffTurn = TurnFor(orgId, fam.PJ, fam.PJThread, fam.Jeff, "jules", audience: [fam.Jeff]);

        await using var scope = f.Host.Services.CreateAsyncScope();

        // Non-admin Amanda cannot create an Org collection
        var orgColArgs = JsonSerializer.Serialize(new { action = "create_collection", slug = "org-only", name = "Org Only", scope = "org" });
        (await kwTool.ApprovalNeededAsync(new ToolCall("w1", KnowledgeTools.Write, orgColArgs), amandaPrivateTurn, scope.ServiceProvider, CancellationToken.None))!.Failure.ShouldNotBeNull();

        // Raw secret property is rejected
        var secretArgs = JsonSerializer.Serialize(new { action = "create_collection", slug = "amanda-notes", name = "Amanda Notes", scope = "personal", token = "raw-secret" });
        (await kwTool.ApprovalNeededAsync(new ToolCall("w2", KnowledgeTools.Write, secretArgs), amandaPrivateTurn, scope.ServiceProvider, CancellationToken.None))!.Failure.ShouldNotBeNull();

        // Amanda CAN create her Personal collection (approval target is Scope.Person(Amanda))
        var personalColArgs = JsonSerializer.Serialize(new { action = "create_collection", slug = "amanda-notes", name = "Amanda Notes", scope = "personal" });
        var pNeed = await kwTool.ApprovalNeededAsync(new ToolCall("w3", KnowledgeTools.Write, personalColArgs), amandaPrivateTurn, scope.ServiceProvider, CancellationToken.None);
        pNeed.ShouldNotBeNull().Failure.ShouldBeNull();
        pNeed.Target.ShouldBe(Scope.Person(new PersonId(fam.Amanda)));
        pNeed.TurnKey.ShouldBe("knowledge-write:amanda-notes");
        pNeed.StandingKey.ShouldBeNull();

        (await kwTool.InvokeAsync(new ToolCall("w3", KnowledgeTools.Write, personalColArgs), amandaPrivateTurn, scope.ServiceProvider, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        // Amanda writes a doc to her Personal collection
        var upsertArgs = JsonSerializer.Serialize(new
        {
            action = "upsert_doc",
            collection = "amanda-notes",
            path = "journal/secret-plan.md",
            content = "# Surprise Party\nBuy balloons and chocolate cake for Jeff's birthday.",
        });
        (await kwTool.InvokeAsync(new ToolCall("w4", KnowledgeTools.Write, upsertArgs), amandaPrivateTurn, scope.ServiceProvider, CancellationToken.None)).Outcome.ShouldBe(ToolOutcome.Succeeded);

        // In Amanda's private turn, search finds it
        var searchArgs = JsonSerializer.Serialize(new { query = "balloons chocolate cake" });
        var privateSearch = await searchTool.InvokeAsync(new ToolCall("s1", KnowledgeTools.Search, searchArgs), amandaPrivateTurn, scope.ServiceProvider, CancellationToken.None);
        privateSearch.Outcome.ShouldBe(ToolOutcome.Succeeded);
        privateSearch.Content.ShouldContain("journal/secret-plan.md");

        // In a shared room with Jeff, Amanda's Personal collection is NOT accessible
        var sharedSearch = await searchTool.InvokeAsync(new ToolCall("s2", KnowledgeTools.Search, searchArgs), sharedTurn, scope.ServiceProvider, CancellationToken.None);
        sharedSearch.Content.ShouldNotContain("journal/secret-plan.md");

        // Jeff (even as Org Admin) cannot read or write Amanda's Personal collection
        var jeffSearch = await searchTool.InvokeAsync(new ToolCall("s3", KnowledgeTools.Search, searchArgs), jeffTurn, scope.ServiceProvider, CancellationToken.None);
        jeffSearch.Content.ShouldNotContain("journal/secret-plan.md");

        var jeffWrite = JsonSerializer.Serialize(new { action = "upsert_doc", collection = "amanda-notes", path = "other.md", content = "nope" });
        (await kwTool.ApprovalNeededAsync(new ToolCall("w5", KnowledgeTools.Write, jeffWrite), jeffTurn, scope.ServiceProvider, CancellationToken.None))!.Failure.ShouldNotBeNull();

        // Amanda deletes her doc
        var deleteArgs = JsonSerializer.Serialize(new { action = "delete_doc", collection = "amanda-notes", path = "journal/secret-plan.md" });
        var delRes = await kwTool.InvokeAsync(new ToolCall("w6", KnowledgeTools.Write, deleteArgs), amandaPrivateTurn, scope.ServiceProvider, CancellationToken.None);
        delRes.Outcome.ShouldBe(ToolOutcome.Succeeded);

        var afterDelete = await searchTool.InvokeAsync(new ToolCall("s4", KnowledgeTools.Search, searchArgs), amandaPrivateTurn, scope.ServiceProvider, CancellationToken.None);
        afterDelete.Content.ShouldNotContain("journal/secret-plan.md");
    }
}
