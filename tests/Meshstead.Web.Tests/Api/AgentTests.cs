using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Secrets;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class AgentTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static object Jules(string id = "jules", string provider = "echo") =>
        new { id, displayName = "Jules", soul = "# Jules\nWarm and direct.", provider, model = "echo-1" };

    [Fact]
    public async Task admin_creates_agent()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });

        await using var q = f.Query();
        var agent = await q.LoadAsync<AgentDefinition>("jules");
        agent.ShouldNotBeNull();
        agent.DisplayName.ShouldBe("Jules");
        agent.Soul.ShouldContain("Warm and direct.");
        agent.Provider.ShouldBe("echo");
        agent.Model.ShouldBe("echo-1");
        (await q.Query<Meshstead.Orgs.Organization>().SingleAsync()).Id.ShouldBe(agent.OrgId);
    }

    [Fact]
    public async Task duplicate_agent_is_409()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(409); });
    }

    [Theory]
    [InlineData("Jules!")]
    [InlineData("j")]
    [InlineData("Jules")]
    [InlineData("")]
    public async Task agent_slug_validated(string id)
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules(id)).ToUrl("/api/agents"); s.StatusCodeShouldBe(400); });
    }

    [Fact]
    public async Task unknown_provider_rejected()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules(provider: "nope")).ToUrl("/api/agents"); s.StatusCodeShouldBe(400); });
        await using var q = f.Query();
        (await q.LoadAsync<AgentDefinition>("jules")).ShouldBeNull();
    }

    [Fact]
    public async Task model_the_provider_does_not_offer_is_rejected()
    {
        var setup = await f.SetupOrgAsync();
        f.Model.Models = ["fake-a", "fake-b"];
        object Carlos(string model) => new { id = "carlos", displayName = "Carlos", soul = "", provider = "fake", model };

        var rejected = await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Carlos("fake-v4.1")).ToUrl("/api/agents"); s.StatusCodeShouldBe(400); });
        var problem = await rejected.ReadAsTextAsync();
        problem.ShouldContain("fake-v4.1");
        problem.ShouldContain("fake-a, fake-b"); // says what to use instead
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("carlos")).ShouldBeNull();

        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Carlos("fake-a")).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Carlos", soul = "", provider = "fake", model = "fake-v4.1" }).ToUrl("/api/agents/carlos");
            s.StatusCodeShouldBe(400);
        });
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("carlos"))!.Model.ShouldBe("fake-a");
    }

    [Fact]
    public async Task member_cannot_edit_agent()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await f.Host.Scenario(s => { s.AsPerson(amanda.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(403); });
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(amanda.PersonId);
            s.Put.Json(new { displayName = "Hacked", soul = "evil", provider = "echo", model = "x" }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(403);
        });
        await using var q = f.Query();
        (await q.LoadAsync<AgentDefinition>("jules"))!.DisplayName.ShouldBe("Jules");
    }

    [Fact]
    public async Task admin_edits_agent()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules II", soul = "new soul", provider = "echo", model = "echo-2" }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "X", soul = "x", provider = "echo", model = "x" }).ToUrl("/api/agents/nobody");
            s.StatusCodeShouldBe(404);
        });
        await using var q = f.Query();
        var agent = (await q.LoadAsync<AgentDefinition>("jules"))!;
        agent.DisplayName.ShouldBe("Jules II");
        agent.Soul.ShouldBe("new soul");
        agent.Model.ShouldBe("echo-2");
    }

    [Fact]
    public async Task member_list_hides_soul()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });

        var asMember = await (await f.Host.Scenario(s => { s.AsPerson(amanda.PersonId); s.Get.Url("/api/agents"); })).ReadAsTextAsync();
        asMember.ShouldContain("\"id\":\"jules\"");
        asMember.ShouldContain("\"displayName\":\"Jules\"");
        asMember.ShouldNotContain("Warm and direct");
        asMember.ShouldNotContain("soul");

        var asAdmin = await (await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Get.Url("/api/agents"); })).ReadAsTextAsync();
        asAdmin.ShouldContain("Warm and direct");
    }

    private async Task<JsonElement> AgentAsDoc(Guid person, string id = "jules")
    {
        var body = await (await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/agents"); })).ReadAsTextAsync();
        return JsonDocument.Parse(body).RootElement.EnumerateArray().Single(a => a.GetProperty("id").GetString() == id).Clone();
    }

    [Fact]
    public async Task an_agent_starts_with_no_tools()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });

        await using (var q = f.Query())
        {
            var agent = (await q.LoadAsync<AgentDefinition>("jules"))!;
            agent.Tools.ShouldBeEmpty();
            agent.ContextWindow.ShouldBeNull();
        }

        var view = await AgentAsDoc(setup.PersonId);
        view.GetProperty("tools").GetArrayLength().ShouldBe(0);
        // No window set: the view leaves it out (or null). Either way it is not a number.
        (!view.TryGetProperty("contextWindow", out var window) || window.ValueKind == JsonValueKind.Null).ShouldBeTrue();
    }

    [Fact]
    public async Task a_stored_agent_with_no_tools_field_loads_with_an_empty_list()
    {
        // Agents saved before tool lists existed have no "Tools" in their document.
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });
        var store = f.Host.Services.GetRequiredService<Marten.IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            var table = $"{((Marten.DocumentStore)store).Options.DatabaseSchemaName}.mt_doc_agentdefinition";
            session.QueueSqlCommand($"update {table} set data = data - 'Tools' - 'ContextWindow'");
            await session.SaveChangesAsync();
        }
        await using var q = f.Query();
        var agent = (await q.LoadAsync<AgentDefinition>("jules"))!;
        agent.Tools.ShouldNotBeNull();
        agent.Tools.ShouldBeEmpty();
    }

    [Fact]
    public async Task an_admin_sets_an_agents_tools_and_window()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { id = "jules", displayName = "Jules", soul = "", provider = "echo", model = "echo-1",
                tools = new[] { "echo_tool", "danger_tool", "echo_tool" }, contextWindow = 64_000 }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });

        await using (var q = f.Query())
        {
            var agent = (await q.LoadAsync<AgentDefinition>("jules"))!;
            agent.Tools.ShouldBe(["danger_tool", "echo_tool"]); // distinct, ordinal order, not as given
            agent.ContextWindow.ShouldBe(64_000);
        }
        var view = await AgentAsDoc(setup.PersonId);
        view.GetProperty("tools").EnumerateArray().Select(t => t.GetString()).ShouldBe(["danger_tool", "echo_tool"]);
        view.GetProperty("contextWindow").GetInt32().ShouldBe(64_000);

        // An update replaces both, and an update that omits them clears them.
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules", soul = "", provider = "echo", model = "echo-1",
                tools = new[] { "echo_tool" }, contextWindow = 1_000 }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
        {
            var agent = (await q.LoadAsync<AgentDefinition>("jules"))!;
            agent.Tools.ShouldBe(["echo_tool"]);
            agent.ContextWindow.ShouldBe(1_000);
        }
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules", soul = "", provider = "echo", model = "echo-1" }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
        {
            var agent = (await q.LoadAsync<AgentDefinition>("jules"))!;
            agent.Tools.ShouldBeEmpty();
            agent.ContextWindow.ShouldBeNull();
        }
    }

    [Fact]
    public async Task an_unknown_tool_on_an_agent_is_rejected()
    {
        var setup = await f.SetupOrgAsync();
        var created = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { id = "jules", displayName = "Jules", soul = "", provider = "echo", model = "echo-1", tools = new[] { "echo_tool", "no_such_tool" } }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(400);
        });
        (await created.ReadAsTextAsync()).ShouldContain("There is no tool named 'no_such_tool'.");
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules")).ShouldBeNull();

        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });
        var updated = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules", soul = "", provider = "echo", model = "echo-1", tools = new[] { "no_such_tool" } }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(400);
        });
        (await updated.ReadAsTextAsync()).ShouldContain("There is no tool named 'no_such_tool'.");
        await using var q2 = f.Query();
        (await q2.LoadAsync<AgentDefinition>("jules"))!.Tools.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(999)]
    [InlineData(2_000_001)]
    public async Task a_context_window_out_of_range_is_rejected(int window)
    {
        var setup = await f.SetupOrgAsync();
        var created = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { id = "jules", displayName = "Jules", soul = "", provider = "echo", model = "echo-1", contextWindow = window }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(400);
        });
        (await created.ReadAsTextAsync()).ShouldContain("A context window is between 1,000 and 2,000,000 tokens.");

        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });
        var updated = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules", soul = "", provider = "echo", model = "echo-1", contextWindow = window }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(400);
        });
        (await updated.ReadAsTextAsync()).ShouldContain("A context window is between 1,000 and 2,000,000 tokens.");
        await using var q = f.Query();
        (await q.LoadAsync<AgentDefinition>("jules"))!.ContextWindow.ShouldBeNull();
    }

    [Theory]
    [InlineData(29)]
    [InlineData(601)]
    [InlineData(0)]
    [InlineData(-30)]
    public async Task command_seconds_outside_30_to_600_is_refused(int seconds)
    {
        var setup = await f.SetupOrgAsync();
        var created = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { id = "jules", displayName = "Jules", soul = "", provider = "echo", model = "echo-1", commandSeconds = seconds }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(400);
        });
        (await created.ReadAsTextAsync()).ShouldContain("A command may run for between 30 and 600 seconds.");
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules")).ShouldBeNull();

        // The ends of the range are allowed, and an admin sees what was set.
        foreach (var allowed in new[] { 30, 600 })
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(setup.PersonId);
                s.Post.Json(new { id = $"jules{allowed}", displayName = "Jules", soul = "", provider = "echo", model = "echo-1", commandSeconds = allowed })
                    .ToUrl("/api/agents");
                s.StatusCodeShouldBe(201);
            });
            await using var q = f.Query();
            (await q.LoadAsync<AgentDefinition>($"jules{allowed}"))!.CommandSeconds.ShouldBe(allowed);
        }
        var listed = await (await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Get.Url("/api/agents"); })).ReadAsTextAsync();
        listed.ShouldContain("\"commandSeconds\":600");

        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Post.Json(Jules()).ToUrl("/api/agents"); s.StatusCodeShouldBe(201); });
        var updated = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules", soul = "", provider = "echo", model = "echo-1", commandSeconds = seconds }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(400);
        });
        (await updated.ReadAsTextAsync()).ShouldContain("A command may run for between 30 and 600 seconds.");
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules"))!.CommandSeconds.ShouldBeNull();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules", soul = "", provider = "echo", model = "echo-1", commandSeconds = 45 }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules"))!.CommandSeconds.ShouldBe(45);
    }

    [Fact]
    public async Task an_agent_saved_before_command_seconds_loads_with_none()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { id = "jules", displayName = "Jules", soul = "", provider = "echo", model = "echo-1", commandSeconds = 120 }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });
        var store = f.Host.Services.GetRequiredService<Marten.IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            var table = $"{((Marten.DocumentStore)store).Options.DatabaseSchemaName}.mt_doc_agentdefinition";
            session.QueueSqlCommand($"update {table} set data = data - 'CommandSeconds'");
            await session.SaveChangesAsync();
        }

        await using var q = f.Query();
        var agent = (await q.LoadAsync<AgentDefinition>("jules"))!;
        agent.CommandSeconds.ShouldBeNull();
        agent.DisplayName.ShouldBe("Jules");
        // And the admin's view leaves it out.
        (await AgentAsDoc(setup.PersonId)).TryGetProperty("commandSeconds", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task members_do_not_see_an_agents_tools()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await f.CreateAgentAsync(setup.PersonId, tools: ["echo_tool"], contextWindow: 64_000);

        var asMember = await (await f.Host.Scenario(s => { s.AsPerson(amanda.PersonId); s.Get.Url("/api/agents"); })).ReadAsTextAsync();
        asMember.ShouldContain("\"id\":\"jules\"");
        asMember.ShouldNotContain("echo_tool");
        asMember.ShouldNotContain("tools");
        asMember.ShouldNotContain("contextWindow");

        var asAdmin = await AgentAsDoc(setup.PersonId);
        asAdmin.GetProperty("tools").EnumerateArray().Select(t => t.GetString()).ShouldBe(["echo_tool"]);
    }

    [Fact]
    public async Task an_admin_sets_and_clears_an_agents_role()
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { id = "jules", displayName = "Jules", soul = "", provider = "echo", model = "echo-1", role = "  Finds things out and reports them.  " }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules"))!.Role.ShouldBe("Finds things out and reports them.");
        (await AgentAsDoc(setup.PersonId)).GetProperty("role").GetString().ShouldBe("Finds things out and reports them.");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules", soul = "", provider = "echo", model = "echo-1", role = "  Reviews it.  " }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules"))!.Role.ShouldBe("Reviews it.");

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules", soul = "", provider = "echo", model = "echo-1", role = (string?)null }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules"))!.Role.ShouldBe("");
        (await AgentAsDoc(setup.PersonId)).TryGetProperty("role", out _).ShouldBeFalse();
    }

    public static TheoryData<string> BadRoles => new()
    {
        new string('r', 161),
        "a\nb",
        "a\rb",
        "a\u2028b",
        "a\u2029b",
        "a\u0007b",
        "a\u200bb",
        "a\u202eb",
    };

    [Theory]
    [MemberData(nameof(BadRoles))]
    public async Task a_role_must_be_one_short_line(string role)
    {
        const string title = "A role is one line of up to 160 characters.";
        var setup = await f.SetupOrgAsync();
        var created = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { id = "jules", displayName = "Jules", soul = "", provider = "echo", model = "echo-1", role }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(400);
        });
        (await created.ReadAsTextAsync()).Contains(title, StringComparison.Ordinal).ShouldBeTrue();
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules")).ShouldBeNull();

        await f.CreateAgentAsync(setup.PersonId);
        var updated = await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules", soul = "", provider = "echo", model = "echo-1", role }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(400);
        });
        (await updated.ReadAsTextAsync()).Contains(title, StringComparison.Ordinal).ShouldBeTrue();
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules"))!.Role.ShouldBe("");
    }

    // What the admin sends, and what is stored: the length limit is checked on the trimmed role.
    public static IEnumerable<TheoryDataRow<string, string>> AllowedRoles()
    {
        var full = new string('r', 160);
        yield return new(full, full) { TestDisplayName = "exactly 160 characters" };
        yield return new("Finds things out and reports them.", "Finds things out and reports them.") { TestDisplayName = "ordinary spaces inside" };
        yield return new($"  {full}  ", full) { TestDisplayName = "160 characters with spaces on both sides" };
    }

    [Theory]
    [MemberData(nameof(AllowedRoles))]
    public async Task a_role_that_is_one_short_line_after_trimming_is_allowed(string sent, string stored)
    {
        var setup = await f.SetupOrgAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Post.Json(new { id = "jules", displayName = "Jules", soul = "", provider = "echo", model = "echo-1", role = sent }).ToUrl("/api/agents");
            s.StatusCodeShouldBe(201);
        });
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules"))!.Role.ShouldBe(stored);

        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules", soul = "", provider = "echo", model = "echo-1", role = (string?)null }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });
        // The clear proves UpdateAgent writes the role at all: the POST left a value, and only the PUT can remove it.
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules"))!.Role.ShouldBe("");
        await f.Host.Scenario(s =>
        {
            s.AsPerson(setup.PersonId);
            s.Put.Json(new { displayName = "Jules", soul = "", provider = "echo", model = "echo-1", role = sent }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });
        await using (var q = f.Query())
            (await q.LoadAsync<AgentDefinition>("jules"))!.Role.ShouldBe(stored);
    }

    [Fact]
    public async Task an_agent_saved_before_roles_loads_with_none()
    {
        var setup = await f.SetupOrgAsync();
        await f.CreateAgentAsync(setup.PersonId, role: "Finds things out.");
        var store = f.Host.Services.GetRequiredService<Marten.IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            var table = $"{((Marten.DocumentStore)store).Options.DatabaseSchemaName}.mt_doc_agentdefinition";
            session.QueueSqlCommand($"update {table} set data = data - 'Role'");
            await session.SaveChangesAsync();
        }

        await using var q = f.Query();
        var agent = (await q.LoadAsync<AgentDefinition>("jules"))!;
        agent.Role.ShouldBe("");
        agent.DisplayName.ShouldBe("Jules");
        (await AgentAsDoc(setup.PersonId)).TryGetProperty("role", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task members_do_not_see_an_agents_role()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");
        await f.CreateAgentAsync(setup.PersonId, role: "Finds things out.");

        var asMember = await (await f.Host.Scenario(s => { s.AsPerson(amanda.PersonId); s.Get.Url("/api/agents"); })).ReadAsTextAsync();
        asMember.ShouldContain("\"id\":\"jules\"");
        asMember.ShouldNotContain("\"role\"");
        asMember.ShouldNotContain("Finds things out.");

        (await AgentAsDoc(setup.PersonId)).GetProperty("role").GetString().ShouldBe("Finds things out.");
    }

    [Fact]
    public async Task admin_lists_tools_and_members_cannot()
    {
        var setup = await f.SetupOrgAsync();
        var amanda = await f.AddPersonAsync(setup.PersonId, "Amanda");

        var listed = await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Get.Url("/api/admin/tools"); });
        var tools = JsonDocument.Parse(await listed.ReadAsTextAsync()).RootElement.EnumerateArray().ToList();
        var names = tools.Select(t => t.GetProperty("name").GetString()!).ToList();
        names.ShouldBe(names.Order(StringComparer.Ordinal).ToList());
        var echo = tools.Single(t => t.GetProperty("name").GetString() == "echo_tool");
        echo.GetProperty("effect").GetString().ShouldBe("Read");
        echo.GetProperty("description").GetString().ShouldNotBeNullOrWhiteSpace();
        tools.Single(t => t.GetProperty("name").GetString() == "danger_tool").GetProperty("effect").GetString().ShouldBe("Destructive");
        // Nobody ticks these: every agent may read an artifact, and only a turn a job's check woke is handed its output.
        tools.Where(t => t.GetProperty("automatic").GetBoolean()).Select(t => t.GetProperty("name").GetString()).ShouldBe(["artifact_read", "job_check", "react_to_message"]);
        tools.Where(t => new[] { "memory_save", "terminal", "web_fetch", "skill_view", "job_manage", "list_add", "current_time" }.Contains(t.GetProperty("name").GetString()))
            .Select(t => t.GetProperty("group").GetString()).ShouldBe(["Basics", "Jobs", "Lists", "Memory", "Skills", "Workspace", "Web"], ignoreOrder: true);
        echo.TryGetProperty("parametersSchema", out _).ShouldBeFalse(); // the picker needs name, description and effect only

        await f.Host.Scenario(s => { s.AsPerson(amanda.PersonId); s.Get.Url("/api/admin/tools"); s.StatusCodeShouldBe(403); });
    }
}

[Collection("meshstead")]
public class ProviderFactoryTests(MeshsteadFixture f)
{
    private ProviderDirectory Directory(IReadOnlyDictionary<string, ProviderSettings> configured) =>
        new(configured, f.Host.Services.GetRequiredService<IDocumentStore>(), f.Host.Services.GetRequiredService<ISecretProtector>());

    private OpenAiCompatibleClientFactory Factory() => new(Directory(new Dictionary<string, ProviderSettings>
    {
        ["echo"] = new("echo", null, null),
        ["deepseek"] = new("openai-compatible", "https://api.deepseek.example/v1", "sk-test"),
        ["weird"] = new("carrier-pigeon", null, null),
    }));

    private static AgentDefinition Agent(string provider) =>
        new() { Id = "jules", DisplayName = "Jules", Provider = provider, Model = "m" };

    [Fact]
    public async Task factory_builds_echo_client()
    {
        var client = await Factory().CreateAsync(Agent("echo"), CancellationToken.None);
        var text = "";
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            text += update.Text;
        text.ShouldBe("echo: hi");
    }

    [Fact]
    public async Task factory_builds_openai_compatible_client()
    {
        var client = await Factory().CreateAsync(Agent("deepseek"), CancellationToken.None);
        client.GetService<ChatClientMetadata>()!.ProviderUri.ShouldBe(new Uri("https://api.deepseek.example/v1"));
    }

    [Fact]
    public async Task factory_knows_only_configured_supported_providers()
    {
        var factory = Factory();
        (await factory.HasProviderAsync("echo", CancellationToken.None)).ShouldBeTrue();
        (await factory.HasProviderAsync("deepseek", CancellationToken.None)).ShouldBeTrue();
        (await factory.HasProviderAsync("weird", CancellationToken.None)).ShouldBeFalse();
        (await factory.HasProviderAsync("nope", CancellationToken.None)).ShouldBeFalse();
        await Should.ThrowAsync<ProviderException>(() => factory.CreateAsync(Agent("nope"), CancellationToken.None));
    }

    /// <summary>Answers every request with one canned response, and records what was asked.</summary>
    private sealed class StubProvider(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private OpenAiCompatibleClientFactory Stubbed(StubProvider stub) => new(
        Directory(new Dictionary<string, ProviderSettings>
        {
            ["deepseek"] = new("openai-compatible", "https://api.deepseek.example/v1", "sk-test"),
            ["echo"] = new("echo", null, null),
        }),
        new HttpClient(stub));

    // DeepSeek's real reply to a wrong model name (2026-11-10).
    private const string WrongModelBody =
        """{"error":{"message":"The supported API model names are deepseek-flash, deepseek-v4-pro, but you passed deepseek-v4.1-flash.","type":"invalid_request_error","param":null,"code":"invalid_request_error"}}""";

    [Fact]
    public async Task provider_error_detail_comes_from_the_response_body()
    {
        var client = await Stubbed(new StubProvider(HttpStatusCode.BadRequest, WrongModelBody)).CreateAsync(Agent("deepseek"), CancellationToken.None);

        var thrown = await Should.ThrowAsync<ProviderException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])) { }
        });

        thrown.Message.ShouldContain("The supported API model names are deepseek-flash, deepseek-v4-pro");
        thrown.Message.ShouldContain("400");
        thrown.Status.ShouldBe(400);
        thrown.Decision.ShouldBe(ErrorDecision.Fail);
    }

    [Fact]
    public async Task the_sdk_does_not_retry_under_us()
    {
        // The turn's own retries are the only ones: the SDK's would stack under them and outlast the lease.
        var stub = new StubProvider(HttpStatusCode.ServiceUnavailable, """{"error":{"message":"overloaded","type":"server_error"}}""");
        var client = await Stubbed(stub).CreateAsync(Agent("deepseek"), CancellationToken.None);

        var thrown = await Should.ThrowAsync<ProviderException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")])) { }
        });

        stub.Requests.Count.ShouldBe(1);
        thrown.Decision.ShouldBe(ErrorDecision.Retry);
    }

    [Fact]
    public async Task models_are_listed_from_the_provider()
    {
        // DeepSeek's real /models shape: no "created" field.
        var stub = new StubProvider(HttpStatusCode.OK,
            """{"object":"list","data":[{"id":"deepseek-flash","object":"model","owned_by":"deepseek"},{"id":"deepseek-v4-pro","object":"model","owned_by":"deepseek"}]}""");

        var listed = await Stubbed(stub).ListModelsAsync("deepseek", CancellationToken.None);

        listed.Models.ShouldBe(["deepseek-flash", "deepseek-v4-pro"]);
        listed.Error.ShouldBeNull();
        stub.Requests.ShouldHaveSingleItem().AbsolutePath.ShouldBe("/v1/models");
    }

    [Fact]
    public async Task model_listing_failure_is_reported_not_thrown()
    {
        var listed = await Stubbed(new StubProvider(HttpStatusCode.Unauthorized,
                """{"error":{"message":"Authentication Fails, Your api key is invalid","type":"authentication_error"}}"""))
            .ListModelsAsync("deepseek", CancellationToken.None);

        listed.Models.ShouldBeNull();
        listed.Error.ShouldNotBeNull().ShouldContain("Your api key is invalid");
    }

    [Fact]
    public async Task echo_takes_any_model_name()
    {
        var listed = await Stubbed(new StubProvider(HttpStatusCode.OK, "{}")).ListModelsAsync("echo", CancellationToken.None);
        listed.Models.ShouldBeNull();
        listed.Error.ShouldBeNull();
    }
}
