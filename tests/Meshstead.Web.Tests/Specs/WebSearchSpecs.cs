using System.Net;
using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Jobs;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Tools;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// <c>web_search</c>, as a whole turn: a member asks the agent in a chat (the real message endpoint), or a job's time comes (the
/// real tick), the fake model calls the tool, and the tool answers from <see cref="TestSearch"/> serving a search service's answer.
/// Each rule is proved through the real endpoint or message, the real handlers and the real Marten store: a search uses its own
/// org's setting and no other; the tool is offered only once the org has set search up; only a search that succeeded marks the chat
/// and the reply as having read outside content; and a scheduled job searches as any turn does. The other <c>web_search</c> rules are
/// in <see cref="Api.WebSearchTests"/>. The keys are made up and shaped like no well-known key.
/// </summary>
[BobcatFeature("A web search")]
public class WebSearchSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private const string Query = "graphics card deals";

    /// <summary>Shaped like a well-known access key, so the tool refuses to send it. Split so no scanner reads it as a key.</summary>
    private const string KeyShapedQuery = "find AK" + "IAIOSFODNN7EXAMPLE";

    /// <summary>The org's own Brave key: a test key, not a real one.</summary>
    private const string OwnKey = "wx7-PLAIN-search-888999000111";

    /// <summary>Another org's Brave key: a test key, not a real one, shaped like none.</summary>
    private const string OtherOrgsKey = "vr4-PLAIN-other-444555666777";

    private const string NotSetUp = "Web search isn't set up on this server. An admin can set it up on the Providers page.";

    /// <summary>What <c>job_manage</c>'s answer ends with when it set a plain job up with no card (<c>JobManageTool.Notice</c>).</summary>
    private const string SetUpNotice =
        "Tell the person: \"Set up Deals: Every day at 8:00 · America/New_York. It does: Search for graphics card deals. You can pause or delete it on the Jobs page.\"";

    /// <summary>The one hit in <see cref="TestSearch.SearxngFixture"/>, as the tool words it.</summary>
    private const string SearxngHit = "1. From the server\nhttp://a.example/post\nIts extract.";

    private Family _people = null!;
    private Guid _org;
    private Guid _job;
    private Task? _settingSaved;

    private ISecretProtector Protector => F.Host.Services.GetRequiredService<ISecretProtector>();

    // ---------------------------------------------------------------- Whose setting

    /// <summary>
    /// With no search setting of its own, the org cannot search, although another org has a setting and a key: a search call for it
    /// (one that arrives after search was turned off: a turn is not offered the tool then) is answered "not set up", reads nothing
    /// from outside, and sends nothing, so neither the other org's service nor its key is ever used.
    /// </summary>
    [BobcatSpec]
    public async Task an_org_with_no_search_setting_of_its_own_cannot_search_with_another_orgs()
    {
        // Given an org with no search setting, whose agent may search
        await AnOrgWhoseAgentMaySearch();
        // And another org that searches with Brave under a key of its own, whose service answers
        await AnotherOrgSearchesWithAKeyOfItsOwn();
        F.Search.Serve(TestSearch.BraveFixture);

        // When a search call for the org's private chat arrives
        await WhenReceived(SearchCallInThePrivateChat(Query));

        // Then the search says it is not set up, and has read nothing from outside
        TheCallAnswers($"Failed: {NotSetUp} (outside: False)");
        // And nothing was sent anywhere
        NoRequestReachedASearchService();
    }

    /// <summary>
    /// With a setting of its own, the org searches its own service: the one request goes to the org's SearXNG server, and carries
    /// no key at all, never the other org's.
    /// </summary>
    [BobcatSpec]
    public async Task an_org_with_its_own_search_setting_searches_its_own_service_and_never_with_another_orgs_key()
    {
        // Given an org that searches with its own SearXNG server, whose agent may search
        await AnOrgWhoseAgentMaySearch();
        // And another org that searches with Brave under a key of its own, set up first
        await AnotherOrgSearchesWithAKeyOfItsOwn();
        await TheOrgSearchesWithSearxngAt("http://own-searxng:8080");
        F.Search.Serve(TestSearch.SearxngFixture);
        TheAgentWillSearchFor(Query);

        // When the admin asks the agent in their private chat
        await TheAdminAsksInTheirPrivateChat("Find me some deals.");

        // Then the search answers with the server's one hit
        await TheSearchAnswers($"c1 Succeeded: {SearxngHit}");
        // And the one request went to the org's own server, with no key in it
        TheOneRequestWentToWithNoKey("http://own-searxng:8080/search?q=graphics%20card%20deals&format=json");
    }

    // ---------------------------------------------------------------- Offered only once set up

    /// <summary>
    /// Until an admin chooses a search service, an agent with <c>web_search</c> ticked is not offered it: the model is never told of
    /// a tool that could only answer "not set up". Another org's setting does not count. The agent's other tools are offered as ever.
    /// </summary>
    [BobcatSpec]
    public async Task web_search_is_not_offered_while_the_org_has_not_set_search_up()
    {
        // Given an org with no search setting, whose agent may search
        await AnOrgWhoseAgentMaySearch();
        // And another org that searches with Brave under a key of its own
        await AnotherOrgSearchesWithAKeyOfItsOwn();
        TheAgentWillAnswerPlainly();

        // When the admin asks the agent in their private chat
        await TheAdminAsksInTheirPrivateChat("Find me some deals.");

        // Then the model was offered the agent's other tools, and never web_search
        TheModelWasOffered(["call 1: web_fetch, no web_search"]);
    }

    /// <summary>
    /// The offer is worked out at every step: once an admin saves a search setting, even while the agent is answering, its next step
    /// is offered <c>web_search</c>.
    /// </summary>
    [BobcatSpec]
    public async Task web_search_is_offered_from_the_next_step_once_an_admin_sets_search_up()
    {
        // Given an org with no search setting, whose agent may search
        await AnOrgWhoseAgentMaySearch();
        // And the agent will write something down first, then answer
        TheAgentWillWriteFirst();
        // And an admin sets search up with Brave while the agent works on its first step
        AnAdminSetsSearchUpDuringTheFirstStep();

        // When the admin asks the agent in their private chat
        await TheAdminAsksInTheirPrivateChat("Write it down, then look for deals.");

        // Then the first step was not offered web_search, and the next one was
        await TheSettingWasSavedDuringTheFirstStep();
        TheModelWasOffered(["call 1: web_fetch, no web_search", "call 2: web_fetch, web_search"]);
    }

    // ---------------------------------------------------------------- What a search means for the rest of the turn

    /// <summary>
    /// Only a search that succeeded has read outside content: its answer is marked, the chat is marked at it (and never cleared), and a
    /// job set up later in the same reply waits on its card ("look it up, then do that every morning": one card). A search that read
    /// nothing marks nothing, so the same job is set up at once, as in any chat that read nothing: one tried while search was not set up (the tool is not offered, and a call of it is refused before anything runs),
    /// a query refused for carrying a key, and one whose service did not answer. Each row says what it arranges and what it expects,
    /// down to how many requests reached the service.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | setUp | serviceDown | queryCarriesAKey | outcome   | requests | marked |
        | true  | false       | false            | Succeeded | 1        | true   |
        | false | false       | false            | Refused   | 0        | false  |
        | true  | false       | true             | Failed    | 0        | false  |
        | true  | true        | false            | Failed    | 1        | false  |
        """)]
    public async Task only_a_search_that_succeeded_marks_the_chat_and_the_reply_as_having_read_outside_content(
        bool setUp, bool serviceDown, bool queryCarriesAKey, ToolOutcome outcome, int requests, bool marked)
    {
        // Given an org whose agent may search, with the search set up or not, and its service up or down
        await AnOrgWhoseAgentMaySearch();
        if (setUp) await TheOrgSearchesWithBrave();
        if (serviceDown) TheSearchServiceIsDown();
        // And the agent will search, then set up a job in the same reply
        TheAgentWillSearchFor(queryCarriesAKey ? KeyShapedQuery : Query);
        TheAgentWillThenSetUpAJob();
        // And a private chat that has read nothing from outside
        await TheChatHasReadNothingFromOutside();

        // When the admin asks the agent in their private chat
        await TheAdminAsksInTheirPrivateChat("Look it up and set up a daily search.");

        // Then the search's answer is marked as from outside only when it succeeded, and so is the chat, at that answer
        await TheSearchAnswersMarked(outcome, marked);
        await TheChatIsMarkedAtTheSearchsAnswerOnlyWhen(marked);
        // And the job in the same reply is asked on its card after a search that succeeded, and set up at once otherwise
        await TheJobIsAskedOnItsCardOrSetUpAtOnce(carded: marked);
        // And as many requests reached the search service as the answer needed
        TheSearchServiceWasAsked(requests);
    }

    // ---------------------------------------------------------------- Jobs

    /// <summary>
    /// A scheduled job's turn is offered <c>web_search</c> as any turn is, with no switch of its own: the job searches, asks nobody,
    /// and posts its reply in Briefs &amp; alerts.
    /// </summary>
    [BobcatSpec]
    public async Task a_scheduled_job_searches_and_posts_its_reply_with_no_card()
    {
        // Given an org that searches with Brave, whose agent may search
        await AnOrgWhoseAgentMaySearch();
        await TheOrgSearchesWithBrave();
        // And a daily job of the admin's, with that agent, due now
        await ADailyJobOfTheAdminsIsDue();
        TheAgentWillSearchFor(Query);

        // When the job's time comes
        await TheJobsTimeComes();

        // Then the job's turn was offered web_search at each step, and the search answered with its hits
        TheModelWasOffered(["call 1: web_fetch, web_search", "call 2: web_fetch, web_search"]);
        await TheJobsSearchSucceededWithNoCard();
        // And the job posted its reply
        await TheJobPosted();
    }

    // ---------------------------------------------------------------- Steps

    [Given("an org whose agent may search the web")]
    public async Task AnOrgWhoseAgentMaySearch()
    {
        _people = await F.FamilyAsync(provider: "fake", tools: ["web_search", "web_fetch", "write_tool", JobTools.Manage]);
        await using var q = F.Query();
        _org = (await q.LoadAsync<Meshstead.Orgs.Person>(_people.Jeff)).ShouldNotBeNull().OrgId;
    }

    [Given("another org searches with Brave under a key of its own")]
    public Task AnotherOrgSearchesWithAKeyOfItsOwn() =>
        StoreSettingAsync(new SearchSetting { Id = Guid.NewGuid(), Kind = SearchSetting.Brave, ProtectedKey = Protector.Protect(OtherOrgsKey) });

    [Given("the org searches with the SearXNG server at {url}")]
    public Task TheOrgSearchesWithSearxngAt(string url) =>
        StoreSettingAsync(new SearchSetting { Id = _org, Kind = SearchSetting.Searxng, Url = url });

    [Given("the org searches with Brave")]
    public Task TheOrgSearchesWithBrave() =>
        StoreSettingAsync(new SearchSetting { Id = _org, Kind = SearchSetting.Brave, ProtectedKey = Protector.Protect(OwnKey) });

    /// <summary>The model's first call waits until the setting is stored, so the step was offered its tools before it existed.</summary>
    [Given("an admin sets search up with Brave while the agent works on its first step")]
    public void AnAdminSetsSearchUpDuringTheFirstStep()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        F.Model.HoldCall(1, reached, release);
        _settingSaved = Task.Run(async () =>
        {
            try
            {
                await reached.Task.WaitAsync(TurnTestData.TrackingTimeout);
                await TheOrgSearchesWithBrave();
            }
            finally
            {
                release.TrySetResult();
            }
        });
    }

    [Given("the search service is down")]
    public void TheSearchServiceIsDown() => F.Search.Status(HttpStatusCode.ServiceUnavailable);

    [Given("the agent will search for {query}")]
    public void TheAgentWillSearchFor(string query)
    {
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "web_search", JsonSerializer.Serialize(new { query }))]));
        F.Model.Reply = _ => "all done";
    }

    [Given("the agent will then set up a daily job")]
    public void TheAgentWillThenSetUpAJob() =>
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c2", JobTools.Manage, JsonSerializer.Serialize(new
        {
            action = "create", name = "Deals", cron = "0 8 * * *", once = (string?)null, instruction = "Search for graphics card deals.",
        }))]));

    [Given("the agent will answer with no tool")]
    public void TheAgentWillAnswerPlainly() => F.Model.Reply = _ => "all done";

    [Given("the agent will write something down first, then answer")]
    public void TheAgentWillWriteFirst()
    {
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "write_tool", "{}")]));
        F.Model.Reply = _ => "all done";
    }

    [Given("the private chat has read nothing from outside")]
    public async Task TheChatHasReadNothingFromOutside()
    {
        var chat = await ChatAsync(_people.PJThread);
        ClaimEqual("outside tracked", chat.OutsideTracked, true);
        ClaimEqual<DateTimeOffset?>("read outside at", chat.ReadOutsideAt, null);
    }

    [Given("a daily job of the admin's, with the agent, due now")]
    public async Task ADailyJobOfTheAdminsIsDue()
    {
        var job = new Job
        {
            Id = Guid.NewGuid(), OrgId = _org, Owner = _people.Jeff, Agent = "jules", Name = "Deals",
            Schedule = new JobSchedule("0 8 * * *", null), TimeZone = "America/New_York", Instruction = "Search for graphics card deals.",
            State = JobState.On, NextRunAt = JobTestData.MondayAt8NewYork,
        };
        await F.InsertJobsAsync(job);
        _job = job.Id;
    }

    [When("the admin asks the agent in their private chat: {text}")]
    public Task TheAdminAsksInTheirPrivateChat(string text) =>
        WhenRequested("the admin posts in their private chat", _people.Jeff,
            s => s.Post.Json(new { text }).ToUrl($"/api/threads/{_people.PJThread}/messages"), answers: 202);

    /// <summary>The minute's tick just after the job is due, under the host's clock (the schedule itself is paused in tests).</summary>
    [When("the job's time comes")]
    public async Task TheJobsTimeComes()
    {
        var at = JobTestData.MondayAt8NewYork.AddSeconds(5);
        F.ClockAt(at);
        await WhenReceived(new JobsTick(at));
    }

    /// <summary>The tool's answers in the chat the request posted in, as "call outcome: content", all of them.</summary>
    [Then("the search answers {answer}")]
    public async Task TheSearchAnswers(string answer)
    {
        var answers = await AnswersAsync();
        ThenExactly("tool answers", answers.Select(a => $"{a.CallId} {a.Outcome}: {a.Content}"), answer);
    }

    /// <summary>The answer the last message act cascaded, as "outcome: content (outside: true or false)".</summary>
    [Then("the call answers {answer}")]
    public void TheCallAnswers(string answer) =>
        ThenExactly("tool answers", LastAct.Session!.Sent.AllMessages().Concat(LastAct.Session.NoRoutes.AllMessages())
            .OfType<ToolExecuted>().Distinct().Select(a => $"{a.Outcome}: {a.Content} (outside: {a.Outside})"), answer);

    [Then("the search answers {outcome}, marked as from outside: {marked}")]
    public async Task TheSearchAnswersMarked(ToolOutcome outcome, bool marked)
    {
        var answers = await AnswersAsync();
        ThenExactly("search answers", answers.Where(a => a.CallId == "c1").Select(a => $"{a.Outcome} outside: {a.Outside}"),
            $"{outcome} outside: {marked}");
    }

    [Then("the private chat is marked at the search's answer only when {marked}")]
    public async Task TheChatIsMarkedAtTheSearchsAnswerOnlyWhen(bool marked)
    {
        var search = (await AnswersAsync()).Where(a => a.CallId == "c1").ToList();
        Claim(search.Count == 1, $"the chat holds one search answer; it holds {search.Count}");
        if (search.Count == 1)
            ClaimEqual("read outside at", (await ChatAsync(_people.PJThread)).ReadOutsideAt, marked ? search[0].At : (DateTimeOffset?)null);
    }

    /// <summary>Carded: the create waits on its owner's card, and nothing is stored. Otherwise: it is stored at once, with its notice.</summary>
    [Then("the job in the same reply is asked on its card: {carded}, else set up at once")]
    public async Task TheJobIsAskedOnItsCardOrSetUpAtOnce(bool carded)
    {
        var events = await F.ThreadEventsAsync(_people.PJThread);
        var cards = events.OfType<ApprovalRequested>().Select(a => $"{a.Tool} {a.CallId} for {(a.Owner == _people.Jeff ? "the admin" : a.Owner)}");
        var job = events.OfType<ToolCallCompleted>().Where(c => c.CallId == "c2")
            .Select(c => $"{c.Outcome}, with the notice: {c.Content.EndsWith(SetUpNotice, StringComparison.Ordinal)}");
        await using var q = F.Query();
        var jobs = (await q.Query<Job>().ToListAsync()).Select(j => j.Name);
        if (carded)
        {
            ThenExactly("cards", cards, $"{JobTools.Manage} c2 for the admin");
            ThenNone("job answers", job);
            ThenNone("jobs", jobs);
        }
        else
        {
            ThenExactly("job answers", job, "Succeeded, with the notice: True");
            ThenNone("cards", cards);
            ThenExactly("jobs", jobs, "Deals");
        }
    }

    /// <summary>Each model call, in order, as whether it was offered web_fetch (the control) and web_search.</summary>
    [Then("the model was offered {offers}")]
    public void TheModelWasOffered(string[] offers) =>
        ThenExactly("offers", F.Model.OfferedTools.Select((tools, i) =>
        {
            var names = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            return $"call {i + 1}: {(names.Contains("web_fetch") ? "web_fetch" : "no web_fetch")}, "
                + (names.Contains(SearchSetting.ToolName) ? "web_search" : "no web_search");
        }), offers);

    [Then("the setting was saved during the first step")]
    public async Task TheSettingWasSavedDuringTheFirstStep()
    {
        await _settingSaved!;
        await using var q = F.Query();
        Claim(await q.LoadAsync<SearchSetting>(_org) is not null, "the org has a search setting");
    }

    [Then("the job's search succeeded, in Briefs & alerts, with no card")]
    public async Task TheJobsSearchSucceededWithNoCard()
    {
        await using var q = F.Query();
        var briefs = (await q.LoadAsync<Room>(_people.PJ)).ShouldNotBeNull().BriefsThreadId;
        Claim(briefs is not null, "the job opened a Briefs & alerts chat");
        if (briefs is not { } chat) return;
        var events = await F.ThreadEventsAsync(chat);
        ThenExactly("search answers", events.OfType<ToolCallCompleted>().Select(c => $"{c.CallId} {c.Outcome}"), "c1 Succeeded");
        ThenNone("cards", events.OfType<ApprovalRequested>().Select(a => $"{a.Tool} {a.CallId}"));
    }

    [Then("the job posted its reply")]
    public async Task TheJobPosted() => ClaimEqual("the run's outcome", (await F.JobAsync(_job)).Last?.Outcome, "posted");

    [Then("no request reached a search service")]
    public void NoRequestReachedASearchService() => ThenNone("search requests", F.Search.Requests.Select(r => r.Url));

    [Then("the search service was asked {requests} time(s)")]
    public void TheSearchServiceWasAsked(int requests)
    {
        if (requests == 0) ThenNone("search requests", F.Search.Requests.Select(r => r.Url));
        else ClaimEqual("search requests", F.Search.Requests.Count, requests);
    }

    [Then("the one request went to {url}, with no key in it")]
    public void TheOneRequestWentToWithNoKey(string url)
    {
        var sent = F.Search.Requests.ToList();
        ThenExactly("search requests", sent.Select(r => r.Url), url);
        foreach (var r in sent)
        {
            Claim(!r.Headers.ContainsKey("X-Subscription-Token"), "the request carries no key header");
            Claim(!r.Headers.Values.Append(r.Url).Append(r.Body ?? "").Any(v => v.Contains(OtherOrgsKey)),
                "the other org's key is nowhere in the request");
        }
    }

    // ---------------------------------------------------------------- Mechanics

    /// <summary>A <c>web_search</c> call of the agent's, for a turn of its own in the admin's private chat, as the agent sends one.</summary>
    private ExecuteTool SearchCallInThePrivateChat(string query)
    {
        var turn = Guid.NewGuid();
        return new ExecuteTool(_people.PJThread, turn, 1, new ToolCall("c1", "web_search", JsonSerializer.Serialize(new { query })),
            new TurnContextWire(_org, _people.PJ, _people.PJThread, _people.Jeff, [_people.Jeff], "jules", turn),
            F.Clock.GetUtcNow().AddMinutes(1));
    }

    private async Task StoreSettingAsync(SearchSetting setting)
    {
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Store(setting);
        await session.SaveChangesAsync();
    }

    /// <summary>Every tool answer in the chats of the org, read from their own streams.</summary>
    private async Task<List<ToolCallCompleted>> AnswersAsync()
    {
        var events = (await F.ThreadEventsAsync(_people.PJThread)).Concat(await F.ThreadEventsAsync(_people.GThread));
        return [.. events.OfType<ToolCallCompleted>()];
    }

    private async Task<ConversationThread> ChatAsync(Guid id)
    {
        await using var q = F.Query();
        return (await q.LoadAsync<ConversationThread>(id)).ShouldNotBeNull();
    }
}
