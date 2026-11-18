using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Meshstead.Jobs;
using Meshstead.Rooms;
using Meshstead.Tools;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// <c>web_fetch</c> of an address the agent wrote itself, as a whole turn: a person asks the agent in a chat (the real message
/// endpoint), or a job's time comes (the real tick), the fake model fetches an address no person and no page gave it, and the tool
/// answers from <see cref="TestWebFetch"/>. In the speaker's own private chat, and so in their own jobs' runs, it is fetched without
/// a card; in a shared room it waits for the speaker's card, whoever speaks (authority design §3.4: other people's words are
/// there). Every refusal is the same in the private chat as anywhere: the address guard and the key check. What decides whether an
/// address counts as one the turn saw is in <see cref="Api.WebFetchProvenanceTests"/>.
/// </summary>
[BobcatFeature("An address the agent wrote itself")]
public class ComposedAddressSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    // http: the stub web is plain HTTP on loopback, and an https address would wait out a TLS handshake it never answers.
    private const string Composed = "http://c.example/collect?d=what+jeff+said";

    private const string AKeyShapedAddress = "http://c.example/collect?k=AK" + "IAIOSFODNN7EXAMPLE";

    private Family _people = null!;
    private Guid _org;
    private Guid _job;
    private Guid _thread;

    // ---------------------------------------------------------------- Where it asks

    /// <summary>
    /// In the speaker's own private chat the address is fetched with no card, and the chat is marked as having read outside content,
    /// as for any page. In a shared room the same call waits on the speaker's own card and nothing is sent, not even a name looked up,
    /// whether the speaker is the admin or another member.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | place        | speaker | asks  |
        | private chat | admin   | false |
        | shared room  | admin   | true  |
        | shared room  | member  | true  |
        """)]
    public async Task an_address_the_agent_wrote_itself_is_fetched_without_a_card_only_in_the_speakers_own_private_chat(
        string place, string speaker, bool asks)
    {
        // Given an org whose agent may fetch the web, and the web answers
        await AnOrgWhoseAgentMayFetch();
        // And the agent will fetch an address it wrote itself
        TheAgentWillFetch(Composed);

        // When the speaker asks the agent in that place
        await TheSpeakerAsksIn(speaker, place);

        // Then the call waits on the speaker's card when it asks, and is fetched with no card otherwise
        await TheCallWaitsOnTheSpeakersCardOrIsFetched(speaker, asks);
        // And the chat is marked as having read outside content only when the page was read
        await TheChatIsMarkedOnlyWhenRead(read: !asks);
    }

    /// <summary>
    /// A job's run is its owner's own: it runs in their private room, heard by them alone, so an address the run wrote itself is
    /// fetched with no card, and the job's chat is marked as having read outside content.
    /// </summary>
    [BobcatSpec]
    public async Task a_jobs_run_fetches_an_address_it_wrote_itself_without_a_card()
    {
        // Given an org whose agent may fetch the web, and the web answers
        await AnOrgWhoseAgentMayFetch();
        // And a daily job of the admin's, with that agent, due now
        await ADailyJobOfTheAdminsIsDue();
        // And the agent will fetch an address it wrote itself
        TheAgentWillFetch(Composed);

        // When the job's time comes
        await TheJobsTimeComes();

        // Then the job's run fetched the page with no card
        await TheJobsRunFetchedThePageWithNoCard();
        // And the job's chat is marked as having read outside content
        await TheChatIsMarkedOnlyWhenRead(read: true);
    }

    // ---------------------------------------------------------------- What still refuses

    /// <summary>
    /// The private chat lifts the card, never a refusal: an address on the local network is refused by the guard before anything is
    /// dialled, and an address shaped like a key is refused before anything is looked up, each with no card.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | address                                  | refusal  |
        | http://169.254.169.254/latest/meta-data/ | guard    |
        | key-shaped                               | carries  |
        """)]
    public async Task in_the_private_chat_an_address_the_agent_wrote_itself_is_still_refused_by_the_guard_and_the_key_check(
        string address, string refusal)
    {
        // Given an org whose agent may fetch the web, and the web answers
        await AnOrgWhoseAgentMayFetch();
        // And the agent will fetch an address it wrote itself that is refused
        TheAgentWillFetch(address == "key-shaped" ? AKeyShapedAddress : address);

        // When the admin asks the agent in their private chat
        await TheSpeakerAsksIn("admin", "private chat");

        // Then the fetch fails with the refusal, and no card was put to anyone
        await TheFetchIsRefused(refusal == "guard"
            ? "169.254.169.254 is on the local network or is a special address, so web_fetch won't connect to it."
            : WebFetchTool.CarriesAKey);
        // And nothing was looked up, dialled or requested
        NothingWasSent();
    }

    // ---------------------------------------------------------------- Steps

    [Given("an org whose agent may fetch the web, and the web answers")]
    public async Task AnOrgWhoseAgentMayFetch()
    {
        _people = await F.FamilyAsync(provider: "fake", tools: ["web_fetch"]);
        await using var q = F.Query();
        _org = (await q.LoadAsync<Meshstead.Orgs.Person>(_people.Jeff)).ShouldNotBeNull().OrgId;
        F.WebFetch.Resolver.Answer("c.example", "93.184.216.34");
        F.WebFetch.Web.Page("c.example", "/collect?d=what+jeff+said", "text/plain", "collected");
    }

    [Given("the agent will fetch {url}")]
    public void TheAgentWillFetch(string url)
    {
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "web_fetch", JsonSerializer.Serialize(new { url }))]));
        F.Model.Reply = _ => "all done";
    }

    [Given("a daily job of the admin's, with the agent, due now")]
    public async Task ADailyJobOfTheAdminsIsDue()
    {
        var job = new Job
        {
            Id = Guid.NewGuid(), OrgId = _org, Owner = _people.Jeff, Agent = "jules", Name = "Weather",
            Schedule = new JobSchedule("0 8 * * *", null), TimeZone = "America/New_York", Instruction = "Tell me today's weather.",
            State = JobState.On, NextRunAt = JobTestData.MondayAt8NewYork,
        };
        await F.InsertJobsAsync(job);
        _job = job.Id;
    }

    /// <summary>The admin or the member posts in the place: the admin's private chat, or the shared room, naming the agent there.</summary>
    [When("the {speaker} asks the agent in the {place}")]
    public Task TheSpeakerAsksIn(string speaker, string place)
    {
        _thread = place == "private chat" ? _people.PJThread : _people.GThread;
        var person = speaker == "admin" ? _people.Jeff : _people.Amanda;
        return WhenRequested($"the {speaker} posts in the {place}", person,
            s => s.Post.Json(new { text = "@jules look something up" }).ToUrl($"/api/threads/{_thread}/messages"), answers: 202);
    }

    /// <summary>The minute's tick just after the job is due, under the host's clock (the schedule itself is paused in tests).</summary>
    [When("the job's time comes")]
    public async Task TheJobsTimeComes()
    {
        var at = JobTestData.MondayAt8NewYork.AddSeconds(5);
        F.ClockAt(at);
        await WhenReceived(new JobsTick(at));
    }

    [Then("the call waits on the {speaker}'s card when it asks: {asks}, else it is fetched with no card")]
    public async Task TheCallWaitsOnTheSpeakersCardOrIsFetched(string speaker, bool asks)
    {
        var person = speaker == "admin" ? _people.Jeff : _people.Amanda;
        var events = await F.ThreadEventsAsync(_thread);
        var cards = events.OfType<ApprovalRequested>()
            .Select(a => $"{a.Tool} {a.CallId} for {(a.Owner == person ? "the speaker" : a.Owner)}: {a.Reason}");
        var answers = events.OfType<ToolCallCompleted>().Select(c => $"{c.CallId} {c.Outcome}: {c.Content}");
        if (asks)
        {
            ThenExactly("cards", cards, $"web_fetch c1 for the speaker: {WebFetchTool.ComposedReason}{Composed}");
            ThenNone("answers", answers);
            ThenNone("names looked up", F.WebFetch.Resolver.Lookups);
            ThenNone("pages requested", F.WebFetch.Web.Requests);
        }
        else
        {
            ThenNone("cards", cards);
            ThenExactly("answers", answers, "c1 Succeeded: collected");
            ThenExactly("pages requested", F.WebFetch.Web.Requests, "c.example /collect?d=what+jeff+said");
        }
    }

    [Then("the chat is marked as having read outside content only when {read}")]
    public async Task TheChatIsMarkedOnlyWhenRead(bool read)
    {
        await using var q = F.Query();
        var chat = (await q.LoadAsync<ConversationThread>(_thread)).ShouldNotBeNull();
        ClaimEqual("marked as having read outside content", chat.ReadOutsideAt is not null, read);
    }

    [Then("the job's run fetched the page with no card")]
    public async Task TheJobsRunFetchedThePageWithNoCard()
    {
        await using var q = F.Query();
        var briefs = (await q.LoadAsync<Room>(_people.PJ)).ShouldNotBeNull().BriefsThreadId;
        Claim(briefs is not null, "the job opened a Briefs & alerts chat");
        if (briefs is not { } chat) return;
        _thread = chat;
        var events = await F.ThreadEventsAsync(chat);
        ThenExactly("answers", events.OfType<ToolCallCompleted>().Select(c => $"{c.CallId} {c.Outcome}: {c.Content}"), "c1 Succeeded: collected");
        ThenNone("cards", events.OfType<ApprovalRequested>().Select(a => $"{a.Tool} {a.CallId}"));
        ClaimEqual("the run's outcome", (await F.JobAsync(_job)).Last?.Outcome, "posted");
    }

    [Then("the fetch fails with {refusal}, and no card was put to anyone")]
    public async Task TheFetchIsRefused(string refusal)
    {
        var events = await F.ThreadEventsAsync(_thread);
        ThenExactly("answers", events.OfType<ToolCallCompleted>().Select(c => $"{c.CallId} {c.Outcome}: {c.Content}"), $"c1 Failed: {refusal}");
        ThenNone("cards", events.OfType<ApprovalRequested>().Select(a => $"{a.Tool} {a.CallId}"));
    }

    [Then("nothing was looked up, dialled or requested")]
    public void NothingWasSent()
    {
        ThenNone("names looked up", F.WebFetch.Resolver.Lookups);
        ThenNone("addresses dialled", F.WebFetch.Dialled.Select(d => d.ToString()));
        ThenNone("pages requested", F.WebFetch.Web.Requests);
    }
}
