using System.Text.Json;
using Meshstead.Agents;
using Meshstead.Turns;
using Meshstead.Web.Admin;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class AgentPlatformPromptTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<JsonElement> PromptAsync(Guid admin, string id = "jules")
    {
        var body = await (await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url($"/api/agents/{id}/platform-prompt"); })).ReadAsTextAsync();
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static (string Key, string Title, string Text)[] Blocks(JsonElement view) =>
        view.GetProperty("blocks").EnumerateArray()
            .Select(b => (b.GetProperty("key").GetString()!, b.GetProperty("title").GetString()!, b.GetProperty("text").GetString()!))
            .ToArray();

    // The whole example, with the "This turn" note spelled out here so a typo in the server's text is caught (ShouldBe is exact,
    // unlike ShouldStartWith/ShouldEndWith, which ignore case), then the "Other agents here" note for the placeholder mate.
    private static readonly string ExpectedTailExample =
        "## This turn\nYou are talking with {speaker}. Also here: {others}.\nIt is {date and time} in {zone}, {speaker}'s time zone."
        + "\n"
        // The anchor, spelled out here too (ShouldBe is exact), with the placeholders the admin page shows.
        + "This turn is about {speaker}'s message that starts: \"{the first words of their message}\" (their words, quoted). "
        + "A reply from you answers that message. Don't go back to an earlier request, answered or not, unless that message asks for it."
        + "\n\n"
        + PromptBuilder.OthersNote("{your role}", [new RoomMate("{id}", "{name}", "{role}", ["{tool}"])]);

    [Fact]
    public async Task shows_the_blocks_that_apply_to_this_agent()
    {
        var family = await f.FamilyAsync(); // jules with no tools
        var none = await PromptAsync(family.Jeff);
        none.GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("key").GetString()).ShouldBe([PlatformPrompt.CoreKey]);
        Blocks(none).ShouldBe(PlatformPrompt.For([], toolsOffered: false).Select(b => (b.Key, b.Title, b.Text)));
        none.GetProperty("tailExample").GetString().ShouldBe(ExpectedTailExample);
        // The body has exactly PlatformPromptView's keys: AdminAnswerTests walks that type for what an admin answer may not carry, so a key
        // that is on the wire and not on the type (or the reverse) would be answered unread.
        none.EnumerateObject().Select(p => p.Name).ShouldBe(
            typeof(PlatformPromptView).GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)), ignoreOrder: true);

        await f.CreateAgentAsync(family.Jeff, id: "ada", displayName: "Ada", tools: ["terminal", "share_file"]);
        var some = await PromptAsync(family.Jeff, "ada");
        some.GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("key").GetString())
            .ShouldBe([PlatformPrompt.CoreKey, PlatformPrompt.ToolsKey, PlatformPrompt.WorkspaceKey, PlatformPrompt.FilesKey, PlatformPrompt.ToolResultsKey]);
        Blocks(some).ShouldBe(PlatformPrompt.For(["terminal", "share_file"], toolsOffered: true).Select(b => (b.Key, b.Title, b.Text)));
    }

    [Fact]
    public async Task the_admin_view_says_skills_vary_by_conversation()
    {
        var w = await f.SkillWorldAsync();
        string[] tools = ["skill_view", "skill_manage", "write_file"];
        await f.CreateAgentAsync(w.Admin, id: "skilled", displayName: "Skilled", tools: tools);

        var blocks = Blocks(await PromptAsync(w.Admin, "skilled"));

        blocks.Select(b => b.Key).ShouldBe(
            [PlatformPrompt.CoreKey, PlatformPrompt.ToolsKey, PlatformPrompt.WorkspaceKey, PlatformPrompt.ToolResultsKey, PlatformPrompt.SkillsKey]);
        var skills = blocks[^1];
        (skills.Key, skills.Title).ShouldBe(("skills", "Skills"));
        skills.Text.ShouldBe(PlatformPrompt.SkillsPreview(tools));
        // The block an agent gets, with the sentence in place of the list.
        skills.Text.ShouldBe(PlatformPrompt.Skills(tools, [])!.Text.Replace("You have no skills here yet.", "Skills available here vary by conversation."));
        skills.Text.ShouldEndWith("\n\nSkills available here vary by conversation.", Case.Sensitive);

        // Control: an agent without skill_view gets no skills block, even with skill_manage.
        await f.CreateAgentAsync(w.Admin, id: "manage-only", displayName: "Manage only", tools: ["skill_manage"]);
        Blocks(await PromptAsync(w.Admin, "manage-only")).Select(b => b.Key).ShouldNotContain(PlatformPrompt.SkillsKey);
    }

    [Fact]
    public async Task the_examples_are_built_from_what_agents_are_told()
    {
        var family = await f.FamilyAsync();
        var view = await PromptAsync(family.Jeff);

        view.GetProperty("tailExample").GetString().ShouldBe(ExpectedTailExample);
        view.GetProperty("listeningExample").GetString().ShouldBe(PromptBuilder.ListeningExample);

        // The optional notes are shown as placeholders, spelled out here (ShouldBe is exact) so a typo in the server's text is caught.
        var listening = view.GetProperty("listeningExample").GetString()!;
        listening.ShouldContain(
            " You can change things on this turn. Change nothing unless this message is for you and you are taking it on, and if you take it on, say so. (when it has tools that change things)\n",
            Case.Sensitive);
        listening.ShouldContain(
            "\nThe last messages here were between {the people who wrote them}: they may be talking to each other and not to you. (only when the last messages here were all written by people, at least two of them)\n"
            + PromptBuilder.QuietRule, Case.Sensitive);
    }

    [Fact]
    public async Task the_name_line_is_the_one_the_agent_gets()
    {
        var family = await f.FamilyAsync();
        await using var q = f.Query();
        var agent = (await q.LoadAsync<AgentDefinition>("jules"))!;
        var orgName = (await q.LoadAsync<Meshstead.Orgs.Organization>(agent.OrgId))!.Name;

        var view = await PromptAsync(family.Jeff);
        view.GetProperty("nameLine").GetString().ShouldBe(PromptBuilder.NameLine(agent, orgName));
    }

    [Fact]
    public async Task another_orgs_agent_is_not_found()
    {
        var setup = await f.SetupOrgAsync();
        await f.CreateAgentAsync(setup.PersonId);
        var store = f.Host.Services.GetRequiredService<Marten.IDocumentStore>();
        await using (var session = store.LightweightSession())
        {
            session.Store(new AgentDefinition { Id = "grumpy", OrgId = Guid.NewGuid(), DisplayName = "Grumpy", Provider = "echo", Model = "m" });
            await session.SaveChangesAsync();
        }

        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Get.Url("/api/agents/grumpy/platform-prompt"); s.StatusCodeShouldBe(404); });
        await f.Host.Scenario(s => { s.AsPerson(setup.PersonId); s.Get.Url("/api/agents/nobody/platform-prompt"); s.StatusCodeShouldBe(404); });
    }

    [Fact]
    public async Task members_cannot_read_it()
    {
        var family = await f.FamilyAsync();
        await f.Host.Scenario(s => { s.AsPerson(family.Amanda); s.Get.Url("/api/agents/jules/platform-prompt"); s.StatusCodeShouldBe(403); });
    }

    [Fact]
    public async Task the_endpoint_has_no_write_verb()
    {
        var family = await f.FamilyAsync();
        var put = await f.Host.Scenario(s => { s.AsPerson(family.Jeff); s.Put.Json(new { }).ToUrl("/api/agents/jules/platform-prompt"); s.IgnoreStatusCode(); });
        ((int)put.Context.Response.StatusCode).ShouldBeOneOf(404, 405);
        var post = await f.Host.Scenario(s => { s.AsPerson(family.Jeff); s.Post.Json(new { }).ToUrl("/api/agents/jules/platform-prompt"); s.IgnoreStatusCode(); });
        ((int)post.Context.Response.StatusCode).ShouldBeOneOf(404, 405);
    }

    [Fact]
    public async Task starter_toolset_baseline_budget_stays_under_4500_tokens()
    {
        var family = await f.FamilyAsync();
        await f.CreateAgentAsync(family.Jeff, id: "starter", displayName: "Starter", tools: [.. OnboardingQuickstartEndpoint.StarterToolset]);

        var view = await PromptAsync(family.Jeff, "starter");
        var budget = view.GetProperty("budget");
        budget.GetProperty("systemPromptTokens").GetInt32().ShouldBeLessThanOrEqualTo(1_500);
        budget.GetProperty("totalBaselineTokens").GetInt32().ShouldBeLessThanOrEqualTo(4_500);
        budget.GetProperty("foldedToolCount").GetInt32().ShouldBeGreaterThan(0);
    }
}
