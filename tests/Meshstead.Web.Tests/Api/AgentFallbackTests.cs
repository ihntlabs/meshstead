using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Meshstead.Agents;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class AgentFallbackTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Repeat = "A backup can't repeat the agent's own model or another backup.";

    private async Task<JsonElement> AgentAsDoc(Guid person, string id = "jules")
    {
        var body = await (await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/agents"); })).ReadAsTextAsync();
        return JsonDocument.Parse(body).RootElement.EnumerateArray().Single(a => a.GetProperty("id").GetString() == id).Clone();
    }

    private async Task<string> PutAsync(Guid person, int status, string provider, string model, object[]? fallbacks, object? modelRouting = null, object? escalationModel = null, bool clearEscalationModel = false)
    {
        var body = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Put.Json(new { displayName = "Jules", soul = "", provider, model, fallbacks, modelRouting, escalationModel, clearEscalationModel }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(status);
        });
        return await body.ReadAsTextAsync();
    }

    [Fact]
    public async Task an_admin_saves_two_backups_and_reads_them_back()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await f.CreateAgentAsync(setup.PersonId);

        await PutAsync(setup.PersonId, 204, "echo", "m", [new { provider = "fake", model = " b1 " }, new { provider = "echo", model = "b2" }]);

        var doc = await AgentAsDoc(setup.PersonId);
        doc.GetProperty("fallbacks").EnumerateArray().Select(e => (e.GetProperty("provider").GetString(), e.GetProperty("model").GetString()))
            .ShouldBe([("fake", "b1"), ("echo", "b2")]);
        var asMember = await (await f.Host.Scenario(s => { s.AsPerson(amanda.PersonId); s.Get.Url("/api/agents"); })).ReadAsTextAsync();
        asMember.ShouldNotContain("fallbacks");
    }

    [Fact]
    public async Task a_third_backup_or_a_repeat_is_refused()
    {
        var setup = await f.SetupOrgAsync();
        await f.CreateAgentAsync(setup.PersonId);

        (await PutAsync(setup.PersonId, 400, "echo", "m", [new { provider = "echo", model = "a" }, new { provider = "echo", model = "b" }, new { provider = "echo", model = "c" }]))
            .ShouldContain("An agent has at most two backups.");
        (await PutAsync(setup.PersonId, 400, "echo", "m", [new { provider = "ECHO", model = "m" }]))
            .ShouldContain(Repeat);

        await PutAsync(setup.PersonId, 204, "echo", "m", [new { provider = "echo", model = "b" }]);
        // Promoting the saved backup to primary, and saying nothing of the list, repeats it.
        (await PutAsync(setup.PersonId, 400, "echo", "b", null)).ShouldContain(Repeat);
    }

    [Fact]
    public async Task an_agent_saved_before_backups_loads_with_none()
    {
        var setup = await f.SetupOrgAsync();
        await f.CreateAgentAsync(setup.PersonId);
        await PutAsync(setup.PersonId, 204, "echo", "m", [new { provider = "echo", model = "b" }]);
        var store = f.Host.Services.GetRequiredService<Marten.IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            var table = $"{((Marten.DocumentStore)store).Options.DatabaseSchemaName}.mt_doc_agentdefinition";
            session.QueueSqlCommand($"update {table} set data = data - 'Fallbacks'");
            await session.SaveChangesAsync();
        }

        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules"))!.Fallbacks.ShouldBeEmpty();
        (await AgentAsDoc(setup.PersonId)).GetProperty("fallbacks").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task admin_saves_model_routing_and_member_cannot_see_it()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await f.CreateAgentAsync(setup.PersonId);

        var routing = new
        {
            enabled = true,
            escalateOnHighEffort = true,
            escalateOnDoomLoop = false,
            escalateOnVerificationFailure = true,
            escalateOnContextOverflow = true,
        };
        await PutAsync(setup.PersonId, 204, "echo", "m", [new { provider = "fake", model = "b1" }], routing, escalationModel: new { provider = "fake", model = "esc1" });

        var doc = await AgentAsDoc(setup.PersonId);
        var mr = doc.GetProperty("modelRouting");
        mr.GetProperty("enabled").GetBoolean().ShouldBeTrue();
        mr.GetProperty("escalateOnHighEffort").GetBoolean().ShouldBeTrue();
        mr.GetProperty("escalateOnDoomLoop").GetBoolean().ShouldBeFalse();
        mr.GetProperty("escalateOnVerificationFailure").GetBoolean().ShouldBeTrue();
        mr.GetProperty("escalateOnContextOverflow").GetBoolean().ShouldBeTrue();

        var asMember = await (await f.Host.Scenario(s => { s.AsPerson(amanda.PersonId); s.Get.Url("/api/agents"); })).ReadAsTextAsync();
        asMember.ShouldNotContain("modelRouting");

        // Disabling normalizes ModelRouting to null.
        await PutAsync(setup.PersonId, 204, "echo", "m", [new { provider = "fake", model = "b1" }], new { enabled = false });
        (await AgentAsDoc(setup.PersonId)).TryGetProperty("modelRouting", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task model_routing_requires_fallbacks_and_at_least_one_trigger()
    {
        var setup = await f.SetupOrgAsync();
        await f.CreateAgentAsync(setup.PersonId);

        (await PutAsync(setup.PersonId, 400, "echo", "m", [], new { enabled = true }))
            .ShouldContain("requires an escalation model");

        (await PutAsync(setup.PersonId, 400, "echo", "m", [], new
        {
            enabled = true,
            escalateOnHighEffort = false,
            escalateOnDoomLoop = false,
            escalateOnVerificationFailure = false,
            escalateOnContextOverflow = false,
            escalateOnComplexTask = false,
        }, escalationModel: new { provider = "fake", model = "esc1" })).ShouldContain("at least one escalation trigger");

        // Clearing escalationModel while routing is enabled is refused.
        await PutAsync(setup.PersonId, 204, "echo", "m", [], new { enabled = true }, escalationModel: new { provider = "fake", model = "esc1" });
        (await PutAsync(setup.PersonId, 400, "echo", "m", [], null, clearEscalationModel: true))
            .ShouldContain("requires an escalation model");
    }

    [Fact]
    public async Task legacy_agent_without_model_routing_loads_disabled()
    {
        var setup = await f.SetupOrgAsync();
        await f.CreateAgentAsync(setup.PersonId);
        var store = f.Host.Services.GetRequiredService<Marten.IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            var table = $"{((Marten.DocumentStore)store).Options.DatabaseSchemaName}.mt_doc_agentdefinition";
            session.QueueSqlCommand($"update {table} set data = data - 'ModelRouting'");
            await session.SaveChangesAsync();
        }

        await using (var q = f.Query())
        {
            var loaded = (await q.LoadAsync<AgentDefinition>("jules")).ShouldNotBeNull();
            loaded.ModelRouting.ShouldBeNull();
            loaded.EffectiveModelRouting.Enabled.ShouldBeFalse();
        }
    }
}
