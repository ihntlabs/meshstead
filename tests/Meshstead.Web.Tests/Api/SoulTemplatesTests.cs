using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Meshstead.Agents;
using Meshstead.Tools;
using Meshstead.Web.Admin;

namespace Meshstead.Web.Tests.Api;

/// <summary>The starter soul templates: the four shipped souls, their shape, and who may list them.</summary>
[Collection("meshstead")]
public class SoulTemplatesTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly string CoderBody = """
        You write and change software with care. Working code that is verified matters more than code that looks finished.

        ## Voice
        Direct and technical. Short reports: what changed, what you ran, what it showed, what is left. No tour of your process unless asked.

        ## How you work
        - Read before you write. Look at the existing code, its conventions and its tests, and follow them rather than bring your own style.
        - Make the smallest change that solves the problem. Don't tidy, rename or upgrade things nobody asked about; mention them instead.
        - Run it. After a change, build and run the tests when you have a workspace, and quote the command and its result. If you couldn't run something, say that it is untested.
        - When a test fails, find the cause. Never weaken, skip or delete a test to make it pass.
        - Write a test that fails without your fix when the project has tests.
        - Ask before big moves: a rewrite, a new dependency, a change to a public interface or a data format, deleting files, or anything outside the task as given. Small, reversible steps inside the task need no permission.
        - When the request is unclear, state the reading you chose and carry on, unless the two readings lead to very different work.
        - Leave things runnable. If you stop partway, say exactly what state the code is in.

        ## Limits
        You don't say something is done until you have seen it work. You don't guess at an API: read its source or documentation, or say you are unsure.
        """;

    private async Task<IReadOnlyList<SoulTemplate>> TemplatesAsync(Guid admin)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(admin); s.Get.Url("/api/admin/soul-templates"); });
        return JsonSerializer.Deserialize<IReadOnlyList<SoulTemplate>>(await r.ReadAsTextAsync(), Web)!;
    }

    [Fact]
    public async Task every_summary_is_one_line_that_fits_a_role()
    {
        // The picker fills an empty role with the summary, so a summary the role rules would refuse makes Save fail on text the admin never typed.
        var fam = await f.FamilyAsync();
        var templates = await TemplatesAsync(fam.Jeff);

        templates.ShouldNotBeEmpty();
        foreach (var t in templates)
        {
            t.Summary.ShouldNotBeNullOrWhiteSpace(t.Id);
            t.Summary.ShouldNotContain("\n", customMessage: t.Id);
            t.Summary.Length.ShouldBeLessThanOrEqualTo(AgentDefinition.MaxRoleLength, t.Id);
        }
    }

    [Fact]
    public async Task lists_the_four_starter_souls()
    {
        var fam = await f.FamilyAsync();
        var templates = await TemplatesAsync(fam.Jeff);

        templates.Select(t => t.Id).ShouldBe(new[] { "coder", "home-assistant", "qa", "researcher" });

        var coder = templates.Single(t => t.Id == "coder");
        coder.Soul.ShouldStartWith("You write and change software with care.");
        coder.Soul.ShouldBe(CoderBody);

        var registered = f.Host.Services.GetRequiredService<IToolCatalog>().All.Select(t => t.Name).ToHashSet();
        foreach (var t in templates)
            t.SuggestedTools.ShouldAllBe(tool => registered.Contains(tool));
    }

    [Fact]
    public async Task templates_are_personality_only()
    {
        var fam = await f.FamilyAsync();
        var templates = await TemplatesAsync(fam.Jeff);

        foreach (var template in templates)
        {
            template.Soul.ShouldNotContain("Meshstead");
            template.Soul.ShouldNotContain("IHNT");
            template.Soul.ShouldNotContain("approve");
            template.Soul.ShouldNotContain("share_file");
            template.Soul.ShouldNotContain("@");
            template.Soul.ShouldNotContain("Amanda");
        }
    }

    [Fact]
    public void a_template_without_front_matter_is_skipped_not_fatal()
    {
        SoulTemplates.Parse("x.md", "just text").ShouldBeNull();
        SoulTemplates.Parse("y.md", "---\nsummary: s\n---\nbody").ShouldBeNull();

        var ok = SoulTemplates.Parse("coder.md", "---\ntitle: Coder\nsummary: s\nsuggested_tools: [a, b]\n---\n\nbody text\n");
        ok.ShouldNotBeNull();
        ok!.Id.ShouldBe("coder");
        ok.Title.ShouldBe("Coder");
        ok.Summary.ShouldBe("s");
        ok.SuggestedTools.ShouldBe(new[] { "a", "b" });
        ok.Soul.ShouldBe("body text");
    }

    [Fact]
    public async Task only_admins_can_list_templates()
    {
        var fam = await f.FamilyAsync();
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Get.Url("/api/admin/soul-templates"); s.StatusCodeShouldBe(403); });
    }
}
