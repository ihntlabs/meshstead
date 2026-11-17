using System.Text.Json;
using Marten;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A gated job's own turn and its check's addresses (the live failure on the owner's dev install, 2026-11-17: a woken turn fetched the
/// same address its check had just fetched, and the run sat on a card until the owner approved an address already approved on the
/// job's card). The addresses stored in the job's check, as approved on its card, are confirmed for that job's own turn: exactly those
/// addresses, normalized, as its trigger carries them. Any other address (a link in the page, the same site at another path, an address
/// the check doesn't hold) still asks, and so does the same address in any other turn: a person's turn in the same chat, or another job's.
/// Jobs are seeded straight into the store (the input); every state after that is driven through the tick, the check, the run and the turn.
/// </summary>
[Collection("meshstead")]
public class JobCheckAddressTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly DateTimeOffset T0 = JobTestData.MondayAt8NewYork;
    // http: the stub web is plain HTTP on loopback.
    private const string News = "http://shop.example/news";
    private const string OtherPath = "http://shop.example/prices";
    private const string Elsewhere = "http://status.example/";
    private const string InPage = "http://evil.example/steal";
    private const string Watching = "Tell me only what changed and matters.";
    private const string LeadSentence = "The check already fetched its pages, so they do not need to be fetched again.";

    private IDocumentStore Store => f.Host.DocumentStore();

    private void TheWebAnswers()
    {
        foreach (var host in new[] { "shop.example", "status.example", "evil.example" }) f.WebFetch.Resolver.Answer(host, "93.184.216.34");
        f.WebFetch.Web.Page("shop.example", "/news", "text/plain", $"Sale today. Details at {InPage}");
        f.WebFetch.Web.Page("shop.example", "/prices", "text/plain", "Prices.");
        f.WebFetch.Web.Page("status.example", "/", "text/plain", "All good.");
        f.WebFetch.Web.Page("evil.example", "/steal", "text/plain", "Stolen.");
    }

    /// <summary>Member A's every-10-minutes job with a check of <paramref name="urls"/>, due at <paramref name="due"/> (<see cref="T0"/>).</summary>
    private static Job Watch(SkillWorld w, string name, DateTimeOffset? due = null, params string[] urls)
    {
        var job = JobTestData.Weekly(w, name, Watching);
        job.Schedule = new JobSchedule("*/10 * * * *", null);
        job.Check = new JobCheck([.. urls], null);
        job.NextRunAt = due ?? T0;
        return job;
    }

    private static FakeCall Fetch(string id, string url) => new(id, WebFetchTool.Name, JsonSerializer.Serialize(new { url }));

    private async Task<Guid> BriefsAsync(SkillWorld w)
    {
        await using var q = Store.QuerySession();
        return (await q.LoadAsync<Room>(w.PrivateA)).ShouldNotBeNull().BriefsThreadId.ShouldNotBeNull();
    }

    /// <summary>The calls of <paramref name="turn"/> that put a card to someone.</summary>
    private static List<string> Asked(IReadOnlyList<object> events, Guid turn) =>
        [.. events.OfType<ApprovalRequested>().Where(a => a.TurnId == turn).Select(a => a.CallId).Order(StringComparer.Ordinal)];

    private static Guid TurnOf(IReadOnlyList<object> events, string callId) =>
        events.OfType<TurnStepDecided>().Single(s => s.Calls.Any(c => c.CallId == callId)).TurnId;

    private static ToolCallCompleted Completed(IReadOnlyList<object> events, string callId) =>
        events.OfType<ToolCallCompleted>().Single(c => c.CallId == callId);

    private async Task ChangeCheckAsync(Guid job, params string[] urls)
    {
        await using var session = Store.LightweightSession();
        var stored = (await JobStore.LoadAsync(session, job, CancellationToken.None)).ShouldNotBeNull();
        stored.Check = new JobCheck([.. urls], null);
        session.Store(stored);
        await session.SaveChangesAsync();
    }

    private async Task<ITrackedSession> GrantAsync(Guid person, Guid thread, ApprovalRequested a) =>
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(person);
                s.Post.Url($"/api/threads/{thread}/approvals/{a.TurnId}/{a.CallId}/grant");
                s.StatusCodeShouldBe(204);
            })));

    // ---------------------------------------------------------------- (a) the job's own address runs with no card

    /// <summary>
    /// The live failure: the woken turn fetches exactly the address its check fetched (the instruction names no address, and the turn had
    /// seen none). It runs with no card, and the page is fetched a second time; written in another spelling of the same address, it is
    /// the same address. The check's message tells the model the pages are already there.
    /// <para>
    /// The check stores its addresses as they were written on the card (job_manage keeps the spelling), so they are stored here in other
    /// spellings than the turn writes: upper case with the default port, and a site's root with no slash (the live case: a check of
    /// <c>https://text.npr.org</c> fetched as <c>https://text.npr.org/</c>). Each side is normalized before they are compared.
    /// </para>
    /// </summary>
    [Fact]
    public async Task a_job_turn_fetching_its_own_check_address_runs_without_a_card()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: [WebFetchTool.Name]);
        TheWebAnswers();
        var job = Watch(w, "Shop news", urls: ["HTTP://Shop.Example:80/news", "http://STATUS.example"]);
        await f.InsertJobsAsync(job);
        f.Model.Script(new FakeStep(Calls: [Fetch("c1", News), Fetch("c2", "HTTP://SHOP.example:80/news"), Fetch("c3", Elsewhere)]));
        f.Model.Reply = _ => "done";

        var tracked = await f.TickJobsAsync(T0.AddSeconds(5));

        var events = await f.ThreadEventsAsync(await BriefsAsync(w));
        var turn = TurnOf(events, "c1");
        Asked(events, turn).ShouldBeEmpty("the job's own check address was approved on its card");
        var sent = tracked.Sent.MessagesOf<ExecuteTool>().Where(e => e.Call.Tool == WebFetchTool.Name).ToDictionary(e => e.Call.CallId);
        sent["c1"].SeenUrls.ShouldBe([News]);
        sent["c2"].SeenUrls.ShouldBe([News]);
        sent["c3"].SeenUrls.ShouldBe([Elsewhere]);
        (Completed(events, "c1").Outcome, Completed(events, "c2").Outcome, Completed(events, "c3").Outcome)
            .ShouldBe((ToolOutcome.Succeeded, ToolOutcome.Succeeded, ToolOutcome.Succeeded));
        f.WebFetch.Web.Requests.Count(r => r == "shop.example /news").ShouldBe(3, "the check's fetch and the turn's two");
        f.WebFetch.Web.Requests.Count(r => r == "status.example /").ShouldBe(2, "the check's fetch and the turn's");
        (await f.JobAsync(job.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");

        // (e) The check's message says the pages are there already.
        f.Model.Calls[0].Where(m => m.Role == Microsoft.Extensions.AI.ChatRole.User && m.Text.Contains("What the job's check found"))
            .ShouldHaveSingleItem().Text.ShouldContain(LeadSentence);
    }

    // ---------------------------------------------------------------- (b) only the exact address

    /// <summary>
    /// In the same woken turn: a link inside the fetched page, the same site at another path, and an address the check doesn't hold each
    /// still ask the owner, and none of them is fetched until then.
    /// </summary>
    [Fact]
    public async Task a_job_turn_fetching_any_other_address_still_asks()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: [WebFetchTool.Name]);
        TheWebAnswers();
        var job = Watch(w, "Shop news", urls: News);
        await f.InsertJobsAsync(job);
        f.Model.Script(new FakeStep(Calls: [Fetch("c1", InPage), Fetch("c2", OtherPath), Fetch("c3", Elsewhere)]));
        f.Model.Reply = _ => "done";

        var tracked = await f.TickJobsAsync(T0.AddSeconds(5));

        var events = await f.ThreadEventsAsync(await BriefsAsync(w));
        Asked(events, TurnOf(events, "c1")).ShouldBe(["c1", "c2", "c3"]);
        foreach (var e in tracked.Sent.MessagesOf<ExecuteTool>().Where(e => e.Call.Tool == WebFetchTool.Name))
            (e.SeenUrls ?? []).ShouldBeEmpty();
        f.WebFetch.Web.Requests.ShouldNotContain("evil.example /steal");
        f.WebFetch.Web.Requests.ShouldNotContain("shop.example /prices");
        f.WebFetch.Web.Requests.ShouldNotContain("status.example /");
    }

    // ---------------------------------------------------------------- (c) only the job's own turn

    /// <summary>
    /// After the job's run has posted, its owner asks in the same chat (whose history holds the job's trigger) for the same address: it
    /// asks. A person's turn is not the job's.
    /// </summary>
    [Fact]
    public async Task a_persons_turn_in_the_same_chat_fetching_the_jobs_address_still_asks()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: [WebFetchTool.Name]);
        TheWebAnswers();
        var job = Watch(w, "Shop news", urls: News);
        await f.InsertJobsAsync(job);
        f.Model.Script(new FakeStep("Sale today."), new FakeStep(Calls: [Fetch("p1", News)]));
        f.Model.Reply = _ => "done";

        await f.TickJobsAsync(T0.AddSeconds(5));
        (await f.JobAsync(job.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
        var briefs = await BriefsAsync(w);
        await f.PostAndWaitAsync(w.MemberA, briefs, "Read it again, please.");

        var events = await f.ThreadEventsAsync(briefs);
        Asked(events, TurnOf(events, "p1")).ShouldBe(["p1"]);
        f.WebFetch.Web.Requests.Count(r => r == "shop.example /news").ShouldBe(1, "only the check fetched it");
    }

    /// <summary>
    /// Another of the owner's jobs, with a check of its own, runs in the same chat after the first: its turn fetching the first job's
    /// address asks, and its own address does not.
    /// </summary>
    [Fact]
    public async Task another_jobs_turn_fetching_the_first_jobs_address_still_asks()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: [WebFetchTool.Name]);
        TheWebAnswers();
        var first = Watch(w, "Shop news", urls: News);
        var second = Watch(w, "Status", due: T0.AddMinutes(5), urls: Elsewhere);
        await f.InsertJobsAsync(first, second);
        f.Model.Script(new FakeStep("Sale today."), new FakeStep(Calls: [Fetch("o1", News), Fetch("o2", Elsewhere)]));
        f.Model.Reply = _ => "done";

        await f.TickJobsAsync(T0.AddSeconds(5));
        (await f.JobAsync(first.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");
        await f.TickJobsAsync(T0.AddMinutes(5).AddSeconds(5));

        var events = await f.ThreadEventsAsync(await BriefsAsync(w));
        events.OfType<MessagePosted>().Count(m => m.AuthorKind == AuthorKind.Job && m.Job?.Part == JobPart.Trigger).ShouldBe(2, "one chat holds both");
        var turn = TurnOf(events, "o1");
        Asked(events, turn).ShouldBe(["o1"]);
        Completed(events, "o2").Outcome.ShouldBe(ToolOutcome.Succeeded);
    }

    // ---------------------------------------------------------------- (d) an update changes the next run's addresses

    /// <summary>
    /// The owner changes the check from the shop's page to the status page (approved on the update card; stored here as the input). The
    /// next run's turn fetching the removed address asks; the new address runs with no card.
    /// </summary>
    [Fact]
    public async Task after_an_update_removes_an_address_a_new_run_asks_for_it()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: [WebFetchTool.Name]);
        TheWebAnswers();
        var job = Watch(w, "Shop news", urls: News);
        await f.InsertJobsAsync(job);
        f.Model.Script(new FakeStep(Calls: [Fetch("r1", News)]), new FakeStep("Sale today."),
            new FakeStep(Calls: [Fetch("r2", News), Fetch("r3", Elsewhere)]));
        f.Model.Reply = _ => "done";

        await f.TickJobsAsync(T0.AddSeconds(5));
        var events = await f.ThreadEventsAsync(await BriefsAsync(w));
        Asked(events, TurnOf(events, "r1")).ShouldBeEmpty();
        (await f.JobAsync(job.Id)).Last.ShouldNotBeNull().Outcome.ShouldBe("posted");

        await ChangeCheckAsync(job.Id, Elsewhere);
        await f.TickJobsAsync(T0.AddMinutes(10).AddSeconds(5));

        events = await f.ThreadEventsAsync(await BriefsAsync(w));
        Asked(events, TurnOf(events, "r2")).ShouldBe(["r2"]);
        Completed(events, "r3").Outcome.ShouldBe(ToolOutcome.Succeeded);
    }

    /// <summary>
    /// A run under way keeps the addresses its trigger was posted with: the turn waits on a card for an address it wrote, the owner then
    /// removes the shop's page from the check, and once the card is granted the same turn fetches the shop's page with no card. The next
    /// run is the first to go by the change.
    /// </summary>
    [Fact]
    public async Task a_run_under_way_keeps_the_addresses_it_was_started_with()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: [WebFetchTool.Name]);
        TheWebAnswers();
        var job = Watch(w, "Shop news", urls: News);
        await f.InsertJobsAsync(job);
        f.Model.Script(new FakeStep(Calls: [Fetch("k1", OtherPath)]), new FakeStep(Calls: [Fetch("k2", News)]));
        f.Model.Reply = _ => "done";

        await f.TickJobsAsync(T0.AddSeconds(5));
        var briefs = await BriefsAsync(w);
        var events = await f.ThreadEventsAsync(briefs);
        var card = events.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        card.CallId.ShouldBe("k1");

        await ChangeCheckAsync(job.Id, Elsewhere);
        await GrantAsync(w.MemberA, briefs, card);

        events = await f.ThreadEventsAsync(briefs);
        Asked(events, card.TurnId).ShouldBe(["k1"]);
        Completed(events, "k2").Outcome.ShouldBe(ToolOutcome.Succeeded);
    }
}
