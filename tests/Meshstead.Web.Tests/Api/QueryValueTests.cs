using System.Text.Json;
using Alba;
using Marten;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Web.Lifecycle;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A query value that does not parse is a 400 ProblemDetails naming the parameter, not a silent default
/// (<c>RejectUnparseableQueryValues</c>). One row per typed query parameter the API reads: <c>last</c> and <c>days</c> (int),
/// <c>hidden</c>, <c>workspace</c> and <c>clearWorkspace</c> (bool). A missing value still takes its default, and a valid one is still read.
/// The delete row matters most: a mistyped <c>clearWorkspace</c> must not run the delete with the default.
/// </summary>
[Collection("meshstead")]
public class QueryValueTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    private sealed record Answer(int Status, string? ContentType, string Body);

    private async Task<Answer> AskAsync(Guid person, string method, string url)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            if (method == "DELETE") s.Delete.Url(url); else s.Get.Url(url);
            s.IgnoreStatusCode();
        });
        return new Answer(r.Context.Response.StatusCode, r.Context.Response.ContentType, await r.ReadAsTextAsync());
    }

    /// <summary>The 400 Wolverine writes for an unparseable query value: a problem document naming the parameter, the value and the type.</summary>
    private static void ShouldBeBadQuery(Answer a, string parameter, string value, string type)
    {
        a.Status.ShouldBe(400);
        a.ContentType.ShouldNotBeNull().ShouldStartWith("application/problem+json");
        using var json = JsonDocument.Parse(a.Body);
        var root = json.RootElement;
        root.GetProperty("status").GetInt32().ShouldBe(400);
        root.GetProperty("title").GetString().ShouldBe("Invalid query string value");
        root.GetProperty("parameter").GetString().ShouldBe(parameter);
        root.GetProperty("detail").GetString().ShouldBe($"Query string parameter '{parameter}' has the value '{value}' which cannot be parsed to the expected type {type}");
    }

    // ---- last (int): GET /api/threads/{id}/messages

    [Fact]
    public async Task an_unparseable_last_is_a_400_not_the_default_of_a_hundred()
    {
        var fam = await f.FamilyAsync();
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "one");

        ShouldBeBadQuery(await AskAsync(fam.Jeff, "GET", $"/api/threads/{fam.GThread}/messages?last=abc"), "last", "abc", "int");
    }

    [Fact]
    public async Task last_missing_is_the_default_and_last_valid_is_read()
    {
        var fam = await f.FamilyAsync();
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "one");
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "two");

        (await f.MessagesAsync(fam.Jeff, fam.GThread)).Texts().ShouldBe(["one", "two"]);
        (await f.MessagesAsync(fam.Jeff, fam.GThread, last: 1)).Texts().ShouldBe(["two"]);
    }

    // ---- days (int): GET /api/admin/usage

    [Fact]
    public async Task an_unparseable_days_is_a_400_not_the_default_of_thirty()
    {
        var fam = await f.FamilyAsync();

        ShouldBeBadQuery(await AskAsync(fam.Jeff, "GET", "/api/admin/usage?days=x"), "days", "x", "int");
    }

    /// <summary>Only that the route still answers; the window itself is pinned in <c>UsageTests</c> (days=1, 30, 100).</summary>
    [Fact]
    public async Task days_missing_or_valid_still_answers_200()
    {
        var fam = await f.FamilyAsync();

        (await AskAsync(fam.Jeff, "GET", "/api/admin/usage")).Status.ShouldBe(200);
        (await AskAsync(fam.Jeff, "GET", "/api/admin/usage?days=7")).Status.ShouldBe(200);
    }

    // ---- days (int): GET /api/agents/{id}/skills/changes

    [Fact]
    public async Task an_unparseable_skill_changes_days_is_a_400_not_the_default_of_seven()
    {
        var fam = await f.FamilyAsync();

        ShouldBeBadQuery(await AskAsync(fam.Jeff, "GET", "/api/agents/jules/skills/changes?days=x"), "days", "x", "int");
        // Control: missing or valid, the route answers (the window itself is pinned in SkillPagesTests).
        (await AskAsync(fam.Jeff, "GET", "/api/agents/jules/skills/changes")).Status.ShouldBe(200);
        (await AskAsync(fam.Jeff, "GET", "/api/agents/jules/skills/changes?days=30")).Status.ShouldBe(200);
    }

    // ---- hidden (bool): GET /api/rooms/{id}/threads

    [Fact]
    public async Task an_unparseable_hidden_is_a_400_not_the_visible_list()
    {
        var fam = await f.FamilyAsync();

        ShouldBeBadQuery(await AskAsync(fam.Jeff, "GET", $"/api/rooms/{fam.PJ}/threads?hidden=maybe"), "hidden", "maybe", "bool");
    }

    /// <summary>Wolverine reads <c>?hidden=</c> as no value, so it is the default and not a 400 (the plan expected a 400; observed 200).</summary>
    [Fact]
    public async Task an_empty_hidden_is_no_value_and_takes_the_default()
    {
        var fam = await f.FamilyAsync();

        (await IdsAsync(fam.Jeff, $"/api/rooms/{fam.PJ}/threads?hidden=")).ShouldBe([fam.PJThread]);
    }

    [Fact]
    public async Task hidden_missing_lists_the_visible_chats_and_hidden_valid_is_read()
    {
        var fam = await f.FamilyAsync();
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Url($"/api/threads/{fam.PJThread}/hidden"); s.StatusCodeShouldBe(204); });

        (await IdsAsync(fam.Jeff, $"/api/rooms/{fam.PJ}/threads")).ShouldBeEmpty();
        (await IdsAsync(fam.Jeff, $"/api/rooms/{fam.PJ}/threads?hidden=true")).ShouldBe([fam.PJThread]);
    }

    private async Task<List<Guid>> IdsAsync(Guid person, string url)
    {
        var a = await AskAsync(person, "GET", url);
        a.Status.ShouldBe(200);
        using var json = JsonDocument.Parse(a.Body);
        return [.. json.RootElement.EnumerateArray().Select(t => t.GetProperty("id").GetGuid())];
    }

    // ---- workspace (bool): the zip of a room (default true), the zip of a chat and the "what would be lost" counts (default false)

    [Theory]
    [InlineData("/api/rooms/{room}/download")]
    [InlineData("/api/threads/{thread}/download")]
    [InlineData("/api/threads/{thread}/loss")]
    public async Task an_unparseable_workspace_is_a_400_on_every_route_that_reads_it(string route)
    {
        var fam = await f.FamilyAsync();
        var url = route.Replace("{room}", fam.PJ.ToString()).Replace("{thread}", fam.PJThread.ToString());

        ShouldBeBadQuery(await AskAsync(fam.Jeff, "GET", url + "?workspace=x"), "workspace", "x", "bool");
    }

    [Fact]
    public async Task workspace_missing_on_a_room_zip_is_true_and_workspace_false_is_read()
    {
        var fam = await f.FamilyAsync();
        f.Sandbox.Usage[WorkspaceKey.ForRoom(fam.G, "jules")] = new WorkspaceUsage(900, 3L * 1_073_741_824, false); // too large: the zip says so when it is asked for

        (await ZipEntriesAsync(fam.Jeff, $"/api/rooms/{fam.G}/download")).ShouldContain("WORKSPACE-NOT-INCLUDED.txt");
        (await ZipEntriesAsync(fam.Jeff, $"/api/rooms/{fam.G}/download?workspace=false")).ShouldNotContain("WORKSPACE-NOT-INCLUDED.txt");
    }

    private async Task<List<string>> ZipEntriesAsync(Guid person, string url)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url(url); s.StatusCodeShouldBe(200); });
        var body = r.Context.Response.Body;
        if (body.CanSeek) body.Position = 0;
        using var copy = new MemoryStream();
        await body.CopyToAsync(copy);
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(copy.ToArray()), System.IO.Compression.ZipArchiveMode.Read);
        return [.. archive.Entries.Select(e => e.FullName)];
    }

    // ---- clearWorkspace (bool): DELETE /api/threads/{id}

    [Fact]
    public async Task an_unparseable_clearWorkspace_is_a_400_and_the_chat_is_not_deleted()
    {
        var fam = await f.FamilyAsync();

        ShouldBeBadQuery(await AskAsync(fam.Jeff, "DELETE", $"/api/threads/{fam.PJThread}?clearWorkspace=yes-please"), "clearWorkspace", "yes-please", "bool");

        await using var q = f.Query();
        (await q.LoadAsync<ThreadDeletion>(fam.PJThread)).ShouldBeNull();
        (await IdsAsync(fam.Jeff, $"/api/rooms/{fam.PJ}/threads")).ShouldBe([fam.PJThread]);
    }

    /// <summary>Only that the delete is still accepted (202); what <c>clearWorkspace</c> true and false do is pinned in <c>ChatDeleteTests</c>.</summary>
    [Fact]
    public async Task clearWorkspace_missing_still_accepts_the_delete()
    {
        var fam = await f.FamilyAsync();

        IScenarioResult? result = null;
        await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            result = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Delete.Url($"/api/threads/{fam.PJThread}"); s.IgnoreStatusCode(); })));

        result!.Context.Response.StatusCode.ShouldBe(202);
    }
}
