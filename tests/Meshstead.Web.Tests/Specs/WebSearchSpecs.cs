using System.Net;
using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Meshstead.Rooms;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Tools;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// <c>web_search</c>, as a whole turn: a member asks the agent in a chat (the real message endpoint), the fake model calls the
/// tool, and the tool answers from <see cref="TestSearch"/> serving a search service's answer. Two rules, each proved through the
/// real endpoint, the real handlers and the real Marten store: a search uses its own org's setting and no other, and every answer
/// of a search marks the chat as having read outside content. The other <c>web_search</c> rules are in
/// <see cref="Api.WebSearchTests"/>. The keys are made up and shaped like no well-known key.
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

    /// <summary>The one hit in <see cref="TestSearch.SearxngFixture"/>, as the tool words it.</summary>
    private const string SearxngHit = "1. From the server\nhttp://a.example/post\nIts extract.";

    private Family _people = null!;
    private Guid _org;

    private ISecretProtector Protector => F.Host.Services.GetRequiredService<ISecretProtector>();

    // ---------------------------------------------------------------- Whose setting

    /// <summary>
    /// With no search setting of its own, the org cannot search, although another org has a setting and a key: the answer is
    /// "not set up" and nothing is sent, so neither the other org's service nor its key is ever used.
    /// </summary>
    [BobcatSpec]
    public async Task an_org_with_no_search_setting_of_its_own_cannot_search_with_another_orgs()
    {
        // Given an org with no search setting, whose agent may search
        await AnOrgWhoseAgentMaySearch();
        // And another org that searches with Brave under a key of its own, whose service answers
        await AnotherOrgSearchesWithAKeyOfItsOwn();
        F.Search.Serve(TestSearch.BraveFixture);
        TheAgentWillSearchFor(Query);

        // When the admin asks the agent in their private chat
        await TheAdminAsksInTheirPrivateChat("Find me some deals.");

        // Then the search says it is not set up, and nothing was sent anywhere
        await TheSearchAnswers($"c1 Failed: {NotSetUp}");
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

    // ---------------------------------------------------------------- The chat's outside mark

    /// <summary>
    /// Every answer a search gives marks the chat as having read outside content (authority slice 2's rule for a tool that
    /// <see cref="ToolDefinition.BringsOutsideContent"/>), whatever the outcome: the chat has no mark before the call, and is marked
    /// at its answer after. Today's rule: a "not set up" answer and a refused query mark the chat too, although nothing was read.
    /// The rows, in order: a search that answers, one the org has not set up, a query refused for carrying a key, and a search
    /// service that is down. Each row says what it arranges and what it expects, down to how many requests reached the service.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | setUp | serviceDown | queryCarriesAKey | outcome   | requests |
        | true  | false       | false            | Succeeded | 1        |
        | false | false       | false            | Failed    | 0        |
        | true  | false       | true             | Failed    | 0        |
        | true  | true        | false            | Failed    | 1        |
        """)]
    public async Task every_answer_of_a_search_marks_the_chat_as_having_read_outside_content(
        bool setUp, bool serviceDown, bool queryCarriesAKey, ToolOutcome outcome, int requests)
    {
        // Given an org whose agent may search, with the search set up or not, and its service up or down
        await AnOrgWhoseAgentMaySearch();
        if (setUp) await TheOrgSearchesWithBrave();
        if (serviceDown) TheSearchServiceIsDown();
        TheAgentWillSearchFor(queryCarriesAKey ? KeyShapedQuery : Query);
        // And a shared chat that has read nothing from outside
        await TheSharedChatHasReadNothingFromOutside();

        // When the admin asks the agent in the shared chat
        await TheAdminAsksInTheSharedChat("@jules look it up.");

        // Then the search's answer is marked as from outside, and so is the chat, at that answer
        await TheSearchAnswersMarkedAsFromOutside(outcome);
        await TheSharedChatIsMarkedAtTheSearchsAnswer();
        // And as many requests reached the search service as the answer needed
        TheSearchServiceWasAsked(requests);
    }

    // ---------------------------------------------------------------- Steps

    [Given("an org whose agent may search the web")]
    public async Task AnOrgWhoseAgentMaySearch()
    {
        _people = await F.FamilyAsync(provider: "fake", tools: ["web_search", "web_fetch", "write_tool"]);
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

    [Given("the search service is down")]
    public void TheSearchServiceIsDown() => F.Search.Status(HttpStatusCode.ServiceUnavailable);

    [Given("the agent will search for {query}")]
    public void TheAgentWillSearchFor(string query)
    {
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "web_search", JsonSerializer.Serialize(new { query }))]));
        F.Model.Reply = _ => "all done";
    }

    [Given("the shared chat has read nothing from outside")]
    public async Task TheSharedChatHasReadNothingFromOutside()
    {
        var chat = await ChatAsync(_people.GThread);
        ClaimEqual("outside tracked", chat.OutsideTracked, true);
        ClaimEqual<DateTimeOffset?>("read outside at", chat.ReadOutsideAt, null);
    }

    [When("the admin asks the agent in their private chat: {text}")]
    public Task TheAdminAsksInTheirPrivateChat(string text) =>
        WhenRequested("the admin posts in their private chat", _people.Jeff,
            s => s.Post.Json(new { text }).ToUrl($"/api/threads/{_people.PJThread}/messages"), answers: 202);

    [When("the admin asks the agent in the shared chat: {text}")]
    public Task TheAdminAsksInTheSharedChat(string text) =>
        WhenRequested("the admin posts in the shared chat", _people.Jeff,
            s => s.Post.Json(new { text }).ToUrl($"/api/threads/{_people.GThread}/messages"), answers: 202);

    /// <summary>The tool's answers in the chat the request posted in, as "call outcome: content", all of them.</summary>
    [Then("the search answers {answer}")]
    public async Task TheSearchAnswers(string answer)
    {
        var answers = await AnswersAsync();
        ThenExactly("tool answers", answers.Select(a => $"{a.CallId} {a.Outcome}: {a.Content}"), answer);
    }

    [Then("the search answers {outcome}, marked as from outside")]
    public async Task TheSearchAnswersMarkedAsFromOutside(ToolOutcome outcome)
    {
        var answers = await AnswersAsync();
        ThenExactly("tool answers", answers.Select(a => $"{a.CallId} {a.Outcome} outside: {a.Outside}"), $"c1 {outcome} outside: True");
    }

    [Then("the shared chat is marked as having read outside content at the search's answer")]
    public async Task TheSharedChatIsMarkedAtTheSearchsAnswer()
    {
        var answers = await AnswersAsync();
        Claim(answers.Count == 1, $"the chat holds one tool answer; it holds {answers.Count}");
        if (answers.Count == 1)
            ClaimEqual<DateTimeOffset?>("read outside at", (await ChatAsync(_people.GThread)).ReadOutsideAt, answers[0].At);
    }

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
