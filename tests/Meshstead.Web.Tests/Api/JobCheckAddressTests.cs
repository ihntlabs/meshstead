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
/// job's card). The addresses stored in the job's check, as approved on its card, are listed as seen for that job's own turn: exactly
/// those addresses, normalized, as its trigger carries them. A job's run is its owner's own, so no address it fetches waits for a card
/// any more (<c>ComposedAddressSpecs</c>); the seen list is still what the run is sent with.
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
        Asked(events, turn).ShouldBeEmpty("a job's run is its owner's own: no address it fetches asks");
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
}
