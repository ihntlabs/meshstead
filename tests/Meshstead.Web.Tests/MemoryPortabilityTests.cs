using System.Text;
using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Agents;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Web.Memories;
using Wolverine.Tracking;
using static Meshstead.Web.Tests.ListTestData;

namespace Meshstead.Web.Tests;

[Collection("meshstead")]
public class MemoryPortabilityTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task preview_plans_counts_truncates_at_200_and_writes_nothing()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        await SeedMemoryAsync(org, fam.Jeff, "Existing fact", "jules", allAgents: true);

        var lines = new List<string> { "- existing fact", $"- {new string('a', MemoryStore.MaxChars + 5)}" };
        for (var i = 0; i < 205; i++)
            lines.Add($"- Imported line {i}");

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new MemoryImportRequest(string.Join('\n', lines), "markdown", AllAgents: true))
                .ToUrl("/api/me/memories/import/preview");
            s.StatusCodeShouldBe(200);
        });

        var preview = res.ReadAsJson<MemoryImportPreviewView>()!;
        preview.TotalCount.ShouldBe(207);
        preview.AddCount.ShouldBe(205);
        preview.DuplicateCount.ShouldBe(1);
        preview.TooLongCount.ShouldBe(1);
        preview.OverLimitCount.ShouldBe(0);
        preview.RemainingCapacity.ShouldBe(MemoryStore.MaxPerScope - 1);
        preview.Truncated.ShouldBeTrue();
        preview.Items.Count.ShouldBe(200);

        await using var q = f.Query();
        (await q.Query<Memory>().CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task preview_and_import_validate_payload_size_json_and_agent_access()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);

        var oversized = new string('x', (512 * 1024) + 10);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new MemoryImportRequest(oversized, "text", AllAgents: true))
                .ToUrl("/api/me/memories/import/preview");
            s.StatusCodeShouldBe(400);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new MemoryImportRequest("{bad-json", "json", AllAgents: true))
                .ToUrl("/api/me/memories/import/preview");
            s.StatusCodeShouldBe(400);
        });

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Post.Json(new MemoryImportRequest("- Fact", "markdown", AllAgents: false, AgentId: "missing-agent"))
                .ToUrl("/api/me/memories/import");
            s.StatusCodeShouldBe(400);
        });

        // Group-restricted agent cannot be targeted by a non-member.
        var restrictedGroupId = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new OrgGroup { Id = restrictedGroupId, OrgId = org, Name = "SecretOps", Members = [fam.Jeff] });
            s.Store(new AgentDefinition { Id = "secret-agent", OrgId = org, DisplayName = "Secret Agent", GroupIds = [restrictedGroupId] });
            await s.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new MemoryImportRequest("- Fact", "markdown", AllAgents: false, AgentId: "secret-agent"))
                .ToUrl("/api/me/memories/import");
            s.StatusCodeShouldBe(403);
        });
    }

    [Fact]
    public async Task import_persists_memories_and_queues_scrubbed_external_syncs()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new ExternalMemoryConfig
            {
                OrgId = org,
                ProviderKind = ExternalMemoryProviderKind.Hindsight,
                BaseUrl = "http://127.0.0.1:1/unused",
                BankPrefix = "team",
                Mode = ExternalMemoryMode.Augment,
            });
            await s.SaveChangesAsync();
        }

        MemoryImportResultView? result = null;
        var session = await f.Host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .Timeout(TimeSpan.FromSeconds(15))
            .ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                var res = await f.Host.Scenario(s =>
                {
                    s.AsPerson(fam.Jeff);
                    s.Post.Json(new MemoryImportRequest(
                        """
                        - Jeff likes dark roast coffee
                        - My key is sk-test1234567890abcdefghijklmnop
                        """,
                        "markdown",
                        AllAgents: false,
                        AgentId: "jules"))
                        .ToUrl("/api/me/memories/import");
                    s.StatusCodeShouldBe(200);
                });
                result = res.ReadAsJson<MemoryImportResultView>()!;
            }));

        result.ShouldNotBeNull();
        result.AddedCount.ShouldBe(2);
        result.AddedMemories.ShouldAllBe(m => !m.AllAgents && m.Agent == "jules");

        var sent = session.Sent.MessagesOf<SyncExternalMemory>().ToList();
        sent.Count.ShouldBe(1);
        sent[0].Text.ShouldBe("Jeff likes dark roast coffee");
        sent[0].AgentId.ShouldBe("jules");
        sent[0].ScopeKey.ShouldBe(ExternalMemoryScopeKey.ForPrivate(org, fam.Jeff, "team"));

        await using var q = f.Query();
        var stored = await q.Query<Memory>().Where(m => m.OrgId == org).ToListAsync();
        stored.Count.ShouldBe(2);
        stored.ShouldAllBe(m => m.Scope == Scope.Person(new PersonId(fam.Jeff)).ToString());
    }

    [Fact]
    public async Task export_returns_json_and_grouped_markdown_scoped_to_caller()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        await SeedMemoryAsync(org, fam.Jeff, "Jeff shared note", "jules", allAgents: true);
        await SeedMemoryAsync(org, fam.Jeff, "Jeff jules note", "jules", allAgents: false);
        await SeedMemoryAsync(org, fam.Amanda, "Amanda private note", "jules", allAgents: true);

        var jsonRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/me/memories/export?format=json");
            s.StatusCodeShouldBe(200);
        });
        jsonRes.Context.Response.Headers.ContentDisposition.ToString().ShouldContain("meshstead-memories.json");
        using (var doc = JsonDocument.Parse(jsonRes.ReadAsText()))
        {
            doc.RootElement.GetProperty("version").GetInt32().ShouldBe(1);
            var memories = doc.RootElement.GetProperty("memories");
            memories.GetArrayLength().ShouldBe(2);
            var texts = memories.EnumerateArray().Select(e => e.GetProperty("text").GetString()).ToList();
            texts.ShouldContain("Jeff shared note");
            texts.ShouldContain("Jeff jules note");
            texts.ShouldNotContain("Amanda private note");
        }

        var mdRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/me/memories/export?format=markdown");
            s.StatusCodeShouldBe(200);
        });
        mdRes.Context.Response.Headers.ContentDisposition.ToString().ShouldContain("meshstead-memories.md");
        var md = mdRes.ReadAsText();
        md.ShouldContain("## All Agents");
        md.ShouldContain("- Jeff shared note");
        md.ShouldContain("## Jules");
        md.ShouldContain("- Jeff jules note");
        md.ShouldNotContain("Amanda private note");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/me/memories/export?format=xml");
            s.StatusCodeShouldBe(400);
        });
    }

    [Fact]
    public async Task json_export_with_learned_round_trips_with_include_learned_toggle()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        await SeedMemoryAsync(org, fam.Jeff, "Pinned note", "jules", allAgents: true);
        var pjMsg = await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "I prefer dark roast.");
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Insert(new LearnedMemory
            {
                Id = Guid.NewGuid(),
                OrgId = org,
                Agent = "jules",
                Home = $"person:{fam.Jeff}",
                ThreadId = fam.PJThread,
                Text = "Jeff prefers dark roast.",
                Sources = [pjMsg],
                About = fam.Jeff,
                At = f.Clock.GetUtcNow(),
            });
            await s.SaveChangesAsync();
        }

        var exportedJson = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url("/api/me/memories/export?format=json&includeLearned=true");
            s.StatusCodeShouldBe(200);
        })).ReadAsText();

        // Preview as Amanda with IncludeLearned = true parses both pinned + learned items.
        var withLearned = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new MemoryImportRequest(exportedJson, "json", AllAgents: true, IncludeLearned: true))
                .ToUrl("/api/me/memories/import/preview");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<MemoryImportPreviewView>()!;
        withLearned.Items.Select(i => i.Text).ShouldBe(["Pinned note", "Jeff prefers dark roast."]);

        // Preview as Amanda with IncludeLearned = false skips learnedMemories.
        var withoutLearned = (await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Json(new MemoryImportRequest(exportedJson, "json", AllAgents: true, IncludeLearned: false))
                .ToUrl("/api/me/memories/import/preview");
            s.StatusCodeShouldBe(200);
        })).ReadAsJson<MemoryImportPreviewView>()!;
        withoutLearned.Items.Select(i => i.Text).ShouldBe(["Pinned note"]);
    }

    private async Task SeedMemoryAsync(Guid orgId, Guid personId, string text, string agent, bool allAgents)
    {
        await using var s = f.Host.DocumentStore().LightweightSession();
        s.Store(new Memory
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            Scope = Scope.Person(new PersonId(personId)).ToString(),
            Text = text,
            SavedBy = personId,
            Agent = agent,
            AllAgents = allAgents,
            At = DateTimeOffset.UtcNow,
        });
        await s.SaveChangesAsync();
    }
}
