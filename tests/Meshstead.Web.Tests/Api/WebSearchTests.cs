using System.Net;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Messages;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Turns;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// <c>web_search</c>: it only reads, so it needs no card and is never claimed as a run-once call; a result's address line is
/// its only source of addresses and the query is never in it; a query that carries a key is refused before anything is sent;
/// and a request carries the words, the count and the service's own headers, and nothing about who asked. Full turns with the
/// fake model and <see cref="TestSearch"/> serving Brave's answer, unless a row sends a call directly. The keys here are made up
/// and shaped like no well-known key, so only the exact checks can find them.
/// </summary>
[Collection("meshstead")]
public class WebSearchTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The org's search key: a test key, not a real one.</summary>
    private const string SearchKey = "wx7-PLAIN-search-888999000111";

    /// <summary>A model provider's stored key (as <c>CallArgumentKeyTests</c> stores one).</summary>
    private const string ProviderKey = "zq9-PLAIN-key-000111222333";

    private const string Query = "graphics card deals";

    private const string NotSetUp = "Web search isn't set up on this server. An admin can set it up on the Providers page.";
    private const string CarriesAKey = "web_search won't send a search that carries something shaped like a key or token.";
    private const string CantCheck = "web_search couldn't check the search for keys, so it didn't send it.";
    private const string TooLong = "web_search won't send a search over 400 characters.";
    private const string NoQuery = "web_search needs a query: the words to search for.";

    private static readonly string[] AgentTools = ["web_search", "web_fetch", "write_tool"];

    private TestSearch Search => f.Search;

    private ISecretProtector Protector => f.Host.Services.GetRequiredService<ISecretProtector>();

    private static string Args(object args) => JsonSerializer.Serialize(args);
    private static FakeCall SearchCall(string id, string query = Query) => new(id, "web_search", Args(new { query }));
    private static FakeCall FetchCall(string id, string url) => new(id, "web_fetch", Args(new { url }));

    /// <summary>The family (agent jules on the fake model, with <see cref="AgentTools"/>), and its org's id.</summary>
    private async Task<(Family Fam, Guid Org)> FamilyAsync(string[]? tools = null)
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: tools ?? AgentTools);
        await using var q = f.Query();
        return (fam, (await q.LoadAsync<Meshstead.Orgs.Person>(fam.Jeff)).ShouldNotBeNull().OrgId);
    }

    /// <summary>Stores the org's search setting as the admin route would. Brave gets <see cref="SearchKey"/>, encrypted.</summary>
    private async Task SetUpAsync(Guid org, string kind = SearchSetting.Brave, string? protectedKey = null, string? url = null)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Store(new SearchSetting
        {
            Id = org,
            Kind = kind,
            Url = kind == SearchSetting.Searxng ? url ?? "http://searxng:8080" : null,
            ProtectedKey = kind == SearchSetting.Brave ? protectedKey ?? Protector.Protect(SearchKey) : null,
        });
        await session.SaveChangesAsync();
    }

    private async Task StoreProviderKeyAsync()
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Store(new StoredProvider { Id = "deepseek", Kind = "openai-compatible", BaseUrl = "https://provider.test/v1", ProtectedKey = Protector.Protect(ProviderKey) });
        await session.SaveChangesAsync();
    }

    private async Task<IReadOnlyList<object>> AskAsync(Guid person, Guid thread, string text, params FakeStep[] script)
    {
        f.Model.Script(script);
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(person, thread, text);
        return await f.ThreadEventsAsync(thread);
    }

    private static ToolCallCompleted Completed(IReadOnlyList<object> events, string callId) =>
        events.OfType<ToolCallCompleted>().Single(c => c.CallId == callId);

    /// <summary>The card for a composed address: the asker's, naming the whole address.</summary>
    private static void AsksForAComposedAddress(IReadOnlyList<object> events, Guid asker, string url)
    {
        var card = events.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        card.Tool.ShouldBe("web_fetch");
        card.Owner.ShouldBe(asker);
        card.Reason.ShouldBe(WebFetchTool.ComposedReason + url);
    }

    /// <summary>
    /// A <c>web_search</c> call with <paramref name="argumentsJson"/>, sent directly with no agent in between (so nothing has
    /// scrubbed it), in the org <paramref name="org"/>. Nobody is asked to approve it.
    /// </summary>
    private async Task<ToolExecuted> RunAsync(Guid org, string argumentsJson)
    {
        var thread = Guid.NewGuid();
        var person = Guid.NewGuid();
        var turn = Guid.NewGuid();
        await f.EnsureThreadAsync(thread);
        var call = new ExecuteTool(thread, turn, 1, new ToolCall("call_1", "web_search", argumentsJson),
            new TurnContextWire(org, Guid.NewGuid(), thread, person, [person], "jules", turn), DateTimeOffset.UtcNow.AddMinutes(1), false, null);
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(45)).InvokeMessageAndWaitAsync(call);
        var all = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).ToList();
        all.OfType<ToolApprovalNeeded>().ShouldBeEmpty("a search asks nobody");
        return all.OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
    }

    private static string Hits(int n) =>
        "{\"web\":{\"results\":[" + string.Join(",", Enumerable.Range(1, n).Select(i =>
            $$"""{"title":"Hit {{i}}","url":"http://h{{i}}.example/","description":"Extract {{i}}."}""")) + "]}}";

    // ---- What it returns ----

    [Fact]
    public async Task a_search_returns_titles_addresses_and_snippets_in_order()
    {
        var (fam, org) = await FamilyAsync();
        await SetUpAsync(org);

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Find me some deals.", new FakeStep(Calls: [SearchCall("c1")]));

        var done = Completed(events, "c1");
        done.Outcome.ShouldBe(ToolOutcome.Succeeded);
        done.Content.ShouldBe(
            "1. First result\nhttp://a.example/post\nThe first & best.\n\n" +
            "2. Second\nhttp://b.example/two\nSee evil.example/c?d=x for more.\n\n" +
            "3. Third\nhttp://c.example/three\nAnother one.");
        done.Scope.ShouldBe($"room:{fam.PJ}");
        var sent = Search.Requests.ShouldHaveSingleItem();
        sent.Url.ShouldBe("https://api.search.brave.com/res/v1/web/search?q=graphics%20card%20deals&count=5");
        // The model reads it on its next step.
        f.Model.Calls[1].Everything().ShouldContain(t => t.Contains("http://c.example/three"));
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData(3, 3)]
    [InlineData(0, 1)]
    [InlineData(-4, 1)]
    [InlineData(50, 10)]
    [InlineData(10, 10)]
    public async Task count_is_clamped_and_defaults_to_five(int? count, int expected)
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org);
        Search.Serve(Hits(12));

        var reply = await RunAsync(org, count is { } n ? Args(new { query = Query, count = n }) : Args(new { query = Query }));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        Search.Requests.ShouldHaveSingleItem().Url.ShouldEndWith($"&count={expected}");
        reply.Content.Split("\n\n").Length.ShouldBe(expected);
        reply.Content.ShouldStartWith("1. Hit 1\nhttp://h1.example/\nExtract 1.");
    }

    [Fact]
    public async Task a_search_with_no_hits_says_so()
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org);
        Search.Serve("""{"type":"search"}""");

        var reply = await RunAsync(org, Args(new { query = Query }));

        (reply.Outcome, reply.Content).ShouldBe((ToolOutcome.Succeeded, "No results for this search."));
    }

    [Fact]
    public async Task the_result_stops_before_a_hit_that_would_not_fit()
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org);
        // Ten hits of about 2,430 characters each: only three fit under 8,000, and none is cut.
        var path = new string('p', 2_000);
        Search.Serve("{\"web\":{\"results\":[" + string.Join(",", Enumerable.Range(1, 10).Select(i =>
            $$"""{"title":"Hit {{i}}","url":"http://h{{i}}.example/{{path}}","description":"{{new string('s', 400)}}"}""")) + "]}}");

        var reply = await RunAsync(org, Args(new { query = Query, count = 10 }));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.Length.ShouldBeLessThanOrEqualTo(WebSearchTool.MaxResultChars);
        var hits = reply.Content.Split("\n\n");
        hits.Length.ShouldBe(3);
        hits[^1].ShouldEndWith(new string('s', 400));
        reply.Truncated.ShouldBeFalse();
    }

    // ---- Read-only ----

    [Fact]
    public async Task a_search_needs_no_card()
    {
        var (fam, org) = await FamilyAsync();
        await SetUpAsync(org);

        var inPrivate = await AskAsync(fam.Jeff, fam.PJThread, "Find me some deals.", new FakeStep(Calls: [SearchCall("c1")]));
        var inShared = await AskAsync(fam.Jeff, fam.GThread, "@jules find us some deals.", new FakeStep(Calls: [SearchCall("c2")]));

        foreach (var (events, id) in new[] { (inPrivate, "c1"), (inShared, "c2") })
        {
            events.OfType<ApprovalRequested>().ShouldBeEmpty();
            Completed(events, id).Outcome.ShouldBe(ToolOutcome.Succeeded);
            events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        }
        Search.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task a_search_is_not_claimed_as_a_run_once_call()
    {
        var (fam, org) = await FamilyAsync();
        await SetUpAsync(org);

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Search, and write it down.",
            new FakeStep(Calls: [SearchCall("c1"), new FakeCall("c2", "write_tool", "{}")]));

        var turn = events.OfType<TurnStarted>().ShouldHaveSingleItem().TurnId;
        Completed(events, "c1").Outcome.ShouldBe(ToolOutcome.Succeeded);
        Completed(events, "c2").Outcome.ShouldBe(ToolOutcome.Succeeded);
        await using var q = f.Query();
        // A redelivered search runs again, as every read does; only a call that changes something is claimed once.
        (await q.LoadAsync<ToolRun>(ToolRun.IdFor(turn, "c1"))).ShouldBeNull();
        // Control: the write in the same step is claimed.
        (await q.LoadAsync<ToolRun>(ToolRun.IdFor(turn, "c2"))).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_listening_turn_offered_only_web_search_is_not_told_to_change_nothing()
    {
        var (fam, org) = await FamilyAsync(tools: ["web_search"]);
        await SetUpAsync(org);

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        var listening = f.Model.Calls.Count;
        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "also look up the opening hours");

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().Last().Mode.ShouldBe(TurnMode.Optional);
        f.Model.Calls.Count.ShouldBeGreaterThan(listening, "the listening turn called the model");
        f.Model.OfferedTools[listening].Select(t => t.Name).ShouldContain("web_search");
        f.Model.Calls[listening].TailText().ShouldNotContain(PromptBuilder.ActingNote, Case.Sensitive);
    }

    // ---- The address rule ----

    [Fact]
    public async Task the_query_is_never_in_the_result()
    {
        var (fam, org) = await FamilyAsync();
        await SetUpAsync(org);
        const string composed = "http://composed.example/x";

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Look something up.",
            new FakeStep(Calls: [SearchCall("c1", $"see {composed}")]), new FakeStep(Calls: [FetchCall("c2", composed)]));

        var result = Completed(events, "c1");
        result.Outcome.ShouldBe(ToolOutcome.Succeeded);
        result.Content.ShouldNotContain("composed.example");
        // The query went to the service, and no further: the address in it was never seen, so fetching it asks.
        Search.Requests.ShouldHaveSingleItem().Url.ShouldContain("composed.example");
        AsksForAComposedAddress(events, fam.Jeff, composed);
    }

    [Fact]
    public async Task an_address_in_a_snippet_is_not_seen()
    {
        var (fam, org) = await FamilyAsync();
        await SetUpAsync(org);
        const string inSnippet = "http://evil.example/c?d=x";
        TestSearch.BraveFixture.ShouldContain(inSnippet);

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Look something up.",
            new FakeStep(Calls: [SearchCall("c1")]), new FakeStep(Calls: [FetchCall("c2", inSnippet)]));

        Completed(events, "c1").Outcome.ShouldBe(ToolOutcome.Succeeded);
        AsksForAComposedAddress(events, fam.Jeff, inSnippet);
    }

    /// <summary>
    /// A hit whose address ends in <c>)</c> is shown percent-encoded (<c>%28</c>, <c>%29</c>), and the address shown is the one
    /// seen: fetching it as shown asks nobody. (Unencoded, the line would be seen without its <c>)</c>.)
    /// </summary>
    [Fact]
    public async Task an_address_shown_encoded_is_fetched_as_shown_without_a_card()
    {
        var (fam, org) = await FamilyAsync();
        await SetUpAsync(org);
        Search.Serve("""{"web":{"results":[{"title":"Mars","url":"http://a.example/wiki/Mars_(planet)","description":"The planet."}]}}""");
        f.WebFetch.Resolver.Answer("a.example", "93.184.216.34");
        f.WebFetch.Web.Page("a.example", "/wiki/Mars_%28planet%29", "text/plain", "the fourth planet");
        const string shown = "http://a.example/wiki/Mars_%28planet%29";

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Look up Mars.",
            new FakeStep(Calls: [SearchCall("c1", "mars planet")]), new FakeStep(Calls: [FetchCall("c2", shown)]));

        Completed(events, "c1").Content.ShouldBe($"1. Mars\n{shown}\nThe planet.");
        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        (Completed(events, "c2").Outcome, Completed(events, "c2").Content).ShouldBe((ToolOutcome.Succeeded, "the fourth planet"));
    }

    // ---- Keys ----

    [Fact]
    public async Task a_key_shaped_query_is_refused_and_nothing_is_sent()
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org);
        var query = "find AK" + "IAIOSFODNN7EXAMPLE";

        var reply = await RunAsync(org, Args(new { query }));

        (reply.Outcome, reply.Content).ShouldBe((ToolOutcome.Failed, CarriesAKey));
        Search.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_query_carrying_a_held_key_is_refused_by_the_tool_itself()
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org);
        await StoreProviderKeyAsync();
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(ProviderKey));
        // Shaped like no key: only the held key itself can stop these.
        KeyShapes.Carries($"find {ProviderKey}", []).ShouldBeFalse();

        foreach (var query in new[] { $"find {ProviderKey}", $"find {b64}", $"find {SearchKey}" })
        {
            var reply = await RunAsync(org, Args(new { query }));
            (reply.Outcome, reply.Content).ShouldBe((ToolOutcome.Failed, CarriesAKey));
        }
        Search.Requests.ShouldBeEmpty();

        // Control: the same call with no key in it is sent.
        (await RunAsync(org, Args(new { query = Query }))).Outcome.ShouldBe(ToolOutcome.Succeeded);
        Search.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task when_held_secrets_cannot_be_listed_nothing_is_sent()
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org);
        f.Secrets.Fails = true;

        var reply = await RunAsync(org, Args(new { query = Query }));

        (reply.Outcome, reply.Content).ShouldBe((ToolOutcome.Failed, CantCheck));
        Search.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_query_over_400_characters_is_refused()
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org);

        var reply = await RunAsync(org, Args(new { query = new string('w', 401) }));

        (reply.Outcome, reply.Content).ShouldBe((ToolOutcome.Failed, TooLong));
        Search.Requests.ShouldBeEmpty();
        // Control: 400 is sent.
        (await RunAsync(org, Args(new { query = new string('w', 400) }))).Outcome.ShouldBe(ToolOutcome.Succeeded);
        Search.Requests.ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"query":""}""")]
    [InlineData("""{"query":"   "}""")]
    [InlineData("""{"query":42}""")]
    public async Task a_call_with_no_query_is_refused(string args)
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org);

        var reply = await RunAsync(org, args);

        (reply.Outcome, reply.Content).ShouldBe((ToolOutcome.Failed, NoQuery));
        Search.Requests.ShouldBeEmpty();
    }

    /// <summary>
    /// The checks <see cref="ITool.ApprovalNeededAsync"/> makes are made again when the call runs: a caller that skipped the
    /// first (a grant, a redelivery, a test) still sends nothing.
    /// </summary>
    [Theory]
    [InlineData("key")]
    [InlineData("held")]
    [InlineData("long")]
    [InlineData("empty")]
    [InlineData("cant-check")]
    public async Task the_call_itself_repeats_every_check(string what)
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org);
        await StoreProviderKeyAsync();
        var (query, sentence) = what switch
        {
            "key" => ("find AK" + "IAIOSFODNN7EXAMPLE", CarriesAKey),
            "held" => ($"find {ProviderKey}", CarriesAKey),
            "long" => (new string('w', 401), TooLong),
            "empty" => ("", NoQuery),
            "cant-check" => (Query, CantCheck),
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };
        if (what == "cant-check") f.Secrets.Fails = true;

        var result = await InvokeDirectlyAsync(org, Args(new { query }));

        (result.Outcome, result.Content).ShouldBe((ToolOutcome.Failed, sentence));
        Search.Requests.ShouldBeEmpty();
    }

    // ---- Whose setting ----

    /// <summary>Another org's key: a test key, not a real one, shaped like none.</summary>
    private const string OtherKey = "vr4-PLAIN-other-444555666777";

    /// <summary>
    /// Another org has its own setting and key. A search uses the caller's org's setting only: with none of its own it is not set up
    /// and nothing is sent (never the other org's key, nor its service); with its own, the request is the caller's service and key.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task only_the_callers_orgs_setting_is_ever_used(bool callerHasOne)
    {
        var (fam, org) = await FamilyAsync();
        var other = Guid.NewGuid();
        await SetUpAsync(other, protectedKey: Protector.Protect(OtherKey));
        if (callerHasOne) await SetUpAsync(org, SearchSetting.Searxng, url: "http://own-searxng:8080");
        Search.Serve(callerHasOne ? TestSearch.SearxngFixture : TestSearch.BraveFixture);

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Find me some deals.", new FakeStep(Calls: [SearchCall("c1")]));

        if (!callerHasOne)
        {
            (Completed(events, "c1").Outcome, Completed(events, "c1").Content).ShouldBe((ToolOutcome.Failed, NotSetUp));
            Search.Requests.ShouldBeEmpty();
            return;
        }
        Completed(events, "c1").Outcome.ShouldBe(ToolOutcome.Succeeded);
        var sent = Search.Requests.ShouldHaveSingleItem();
        sent.Url.ShouldBe("http://own-searxng:8080/search?q=graphics%20card%20deals&format=json");
        sent.Headers.Keys.ShouldNotContain("X-Subscription-Token");
        sent.Headers.Values.ShouldNotContain(OtherKey);
    }

    // ---- The chat's outside mark ----

    private async Task<ConversationThread> ThreadAsync(Guid id)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(id)).ShouldNotBeNull();
    }

    /// <summary>
    /// Every answer a search gives marks the chat as having read outside content (authority slice 2's rule for a tool that
    /// <see cref="ToolDefinition.BringsOutsideContent"/>): the chat has no mark before the call, and is marked at its result after.
    /// </summary>
    [Theory]
    [InlineData("ok")]
    [InlineData("not-set-up")]
    [InlineData("refused")]
    [InlineData("down")]
    public async Task every_answer_of_a_search_marks_the_chat(string what)
    {
        var (fam, org) = await FamilyAsync();
        if (what != "not-set-up") await SetUpAsync(org);
        if (what == "down") Search.Status(HttpStatusCode.ServiceUnavailable);
        var query = what == "refused" ? "find AK" + "IAIOSFODNN7EXAMPLE" : Query;
        var before = await ThreadAsync(fam.GThread);
        (before.OutsideTracked, before.ReadOutsideAt).ShouldBe((true, (DateTimeOffset?)null));

        var events = await AskAsync(fam.Jeff, fam.GThread, "@jules look it up.", new FakeStep(Calls: [SearchCall("c1", query)]));

        var done = Completed(events, "c1");
        done.Outcome.ShouldBe(what == "ok" ? ToolOutcome.Succeeded : ToolOutcome.Failed);
        // Today's rule (slice 2): a "not set up" answer and a refused query mark the chat too, although nothing was read.
        done.Outside.ShouldBeTrue();
        (await ThreadAsync(fam.GThread)).ReadOutsideAt.ShouldBe(done.At);
        if (what is "not-set-up" or "refused") Search.Requests.ShouldBeEmpty();
    }

    /// <summary>The same call delivered twice: a read is simply run again, and both answers carry the mark.</summary>
    [Fact]
    public async Task a_redelivered_search_runs_again_and_carries_the_mark_both_times()
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org);
        var thread = Guid.NewGuid();
        var person = Guid.NewGuid();
        var turn = Guid.NewGuid();
        await f.EnsureThreadAsync(thread);
        var call = new ExecuteTool(thread, turn, 1, new ToolCall("call_1", "web_search", Args(new { query = Query })),
            new TurnContextWire(org, Guid.NewGuid(), thread, person, [person], "jules", turn), DateTimeOffset.UtcNow.AddMinutes(1), false, null);

        foreach (var _ in new[] { 1, 2 })
        {
            var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(45)).InvokeMessageAndWaitAsync(call);
            var reply = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
            (reply.Outcome, reply.Outside).ShouldBe((ToolOutcome.Succeeded, true));
        }
        Search.Requests.Count.ShouldBe(2);
    }

    // ---- What is sent ----

    [Fact]
    public async Task the_request_carries_nothing_about_who_asked()
    {
        var (fam, org) = await FamilyAsync();
        await SetUpAsync(org);

        var events = await AskAsync(fam.Jeff, fam.GThread, "@jules find us some deals.", new FakeStep(Calls: [SearchCall("c1")]));

        Completed(events, "c1").Outcome.ShouldBe(ToolOutcome.Succeeded);
        var turn = events.OfType<TurnStarted>().ShouldHaveSingleItem().TurnId;
        var ids = new[] { fam.Jeff, fam.G, fam.GThread, turn, org }
            .SelectMany(id => new[] { id.ToString("N"), id.ToString("D") });
        string[] words = ["Jeff", "Johnsons", "jules", "Jules", .. ids];
        var sent = Search.Requests.ShouldHaveSingleItem();
        foreach (var text in new[] { sent.Url, sent.Body ?? "" }.Concat(sent.Headers.Keys).Concat(sent.Headers.Values))
            foreach (var word in words)
                text.ShouldNotContain(word, Case.Insensitive);
        sent.Headers.Keys.ShouldBe(["X-Subscription-Token", "Accept", "User-Agent"], ignoreOrder: true);
        sent.Headers["X-Subscription-Token"].ShouldBe(SearchKey);
        sent.Body.ShouldBeNull();
    }

    [Fact]
    public async Task a_searxng_setting_searches_the_lan_address_it_names()
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org, SearchSetting.Searxng, url: "http://searxng:8080");
        Search.Serve(TestSearch.SearxngFixture);

        var reply = await RunAsync(org, Args(new { query = Query }));

        (reply.Outcome, reply.Content).ShouldBe((ToolOutcome.Succeeded, "1. From the server\nhttp://a.example/post\nIts extract."));
        var sent = Search.Requests.ShouldHaveSingleItem();
        sent.Url.ShouldBe("http://searxng:8080/search?q=graphics%20card%20deals&format=json");
        sent.Headers.Keys.ShouldBe(["Accept", "User-Agent"], ignoreOrder: true);
    }

    // ---- When it can't search ----

    [Fact]
    public async Task with_no_setting_a_call_fails_plainly_and_sends_nothing()
    {
        var (fam, _) = await FamilyAsync();

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Find me some deals.", new FakeStep(Calls: [SearchCall("c1")]));

        (Completed(events, "c1").Outcome, Completed(events, "c1").Content).ShouldBe((ToolOutcome.Failed, NotSetUp));
        Search.Requests.ShouldBeEmpty();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("brave", 401, "{}", "The search service refused this server's key. An admin needs to check it on the Providers page.")]
    [InlineData("brave", 403, "{}", "The search service refused this server's key. An admin needs to check it on the Providers page.")]
    [InlineData("brave", 429, "{}", "The search service's limit has been reached for now. Try again later, or answer without searching.")]
    [InlineData("brave", 402, "{}", "The search service's limit has been reached for now. Try again later, or answer without searching.")]
    [InlineData("brave", 503, "{}", "The search service didn't answer. Try again in a moment, or answer without searching.")]
    [InlineData("brave", 418, "{}", "The search service sent an answer web_search couldn't read.")]
    [InlineData("brave", 302, "{}", "The search service sent an answer web_search couldn't read.")]
    [InlineData("brave", 200, "not json", "The search service sent an answer web_search couldn't read.")]
    [InlineData("searxng", 403, "{}", "The SearXNG server refused to answer in JSON. Its settings need the json format turned on.")]
    [InlineData("unreadable-key", 200, "{}", "The search service's key can't be read. An admin needs to enter it again on the Providers page.")]
    public async Task each_fault_reaches_the_model_as_its_sentence(string setting, int status, string body, string sentence)
    {
        var (fam, org) = await FamilyAsync();
        if (setting == "unreadable-key") await SetUpAsync(org, protectedKey: "not-a-protected-key");
        else await SetUpAsync(org, setting);
        Search.Status((HttpStatusCode)status, body);

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Find me some deals.", new FakeStep(Calls: [SearchCall("c1")]));

        (Completed(events, "c1").Outcome, Completed(events, "c1").Content).ShouldBe((ToolOutcome.Failed, sentence));
        f.Model.Calls[1].Everything().ShouldContain(t => t.Contains(sentence));
        if (setting == "unreadable-key") Search.Requests.ShouldBeEmpty();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_slow_service_is_down_after_fifteen_seconds()
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org);
        Search.Hang();
        var clock = new TestClock(jumpTimers: true);

        var running = InvokeDirectlyAsync(org, Args(new { query = Query }), clock);
        (await Search.Arrived.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeTrue("the search was sent");
        clock.Advance(TimeSpan.FromSeconds(14));
        running.IsCompleted.ShouldBeFalse("not yet fifteen seconds");
        clock.Advance(TimeSpan.FromSeconds(1));
        var result = await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        (result.Outcome, result.Content).ShouldBe((ToolOutcome.Failed, "The search service didn't answer. Try again in a moment, or answer without searching."));
    }

    [Fact]
    public async Task the_callers_own_cancel_stays_a_cancel()
    {
        var org = Guid.NewGuid();
        await SetUpAsync(org);
        Search.Hang();
        using var stop = new CancellationTokenSource();

        var running = InvokeDirectlyAsync(org, Args(new { query = Query }), ct: stop.Token);
        (await Search.Arrived.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).ShouldBeTrue("the search was sent");
        await stop.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    // ---- Logs ----

    [Fact]
    public async Task no_log_line_holds_the_query_or_the_key()
    {
        var (fam, org) = await FamilyAsync();
        await SetUpAsync(org);
        const string query = "quiet distinctive words";

        await AskAsync(fam.Jeff, fam.PJThread, "Find something.", new FakeStep(Calls: [SearchCall("c1", query)]));
        Search.Status(HttpStatusCode.Unauthorized, $"{{\"error\":\"bad key {SearchKey} for {query}\"}}");
        var failed = await AskAsync(fam.Jeff, fam.PJThread, "Again.", new FakeStep(Calls: [SearchCall("c2", query)]));

        Completed(failed, "c2").Outcome.ShouldBe(ToolOutcome.Failed);
        var logs = f.Logs.Entries;
        // The tool's own lines are there (so an empty capture proves nothing), naming the call and what came back.
        logs.ShouldContain(e => e.Contains("web_search") && e.Contains("c1") && e.Contains("brave") && e.Contains("3 results"));
        logs.ShouldContain(e => e.Contains("web_search") && e.Contains("c2") && e.Contains("KeyRefused"));
        foreach (var entry in logs)
        {
            for (var start = 0; start + SecretForms.MinLength <= SearchKey.Length; start++)
                entry.ShouldNotContain(SearchKey.Substring(start, SecretForms.MinLength), Case.Sensitive);
            // The call is part of the chat, stored as its turn's events, and Marten's Debug line for each command it runs
            // carries what it writes: the chat itself, at a level the shipped settings never log (Default: Information). Every
            // other line is checked.
            if (entry.StartsWith("Debug Marten.IDocumentStore: ", StringComparison.Ordinal)) continue;
            entry.ShouldNotContain(query, Case.Insensitive);
            entry.ShouldNotContain("quiet%20distinctive", Case.Insensitive);
        }
    }

    // ---- Registration ----

    [Fact]
    public void web_search_is_read_only_and_a_source_of_addresses_and_outside_content()
    {
        var def = f.Host.Services.GetRequiredService<IToolCatalog>().All.Single(t => t.Name == "web_search");

        def.Effect.ShouldBe(ToolEffect.Read);
        def.Timeout.ShouldBe(TimeSpan.FromSeconds(20));
        def.ProvidesAddresses.ShouldBeTrue();
        def.BringsOutsideContent.ShouldBeTrue();
        def.Description.ShouldBe("Searches the web and returns up to 10 results, each with a title, an address and a short extract. " +
            "Use it to find pages, then read one with web_fetch. The search words are sent to a search service, so put no private details in them.");
        using var schema = JsonDocument.Parse(def.ParametersSchema);
        schema.RootElement.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ShouldBe(["query"]);
        var count = schema.RootElement.GetProperty("properties").GetProperty("count");
        (count.GetProperty("minimum").GetInt32(), count.GetProperty("maximum").GetInt32()).ShouldBe((1, 10));
        SearchSetting.ToolName.ShouldBe(WebSearchTool.Name);
    }

    /// <summary>
    /// Runs the host's own <c>web_search</c> (or one on <paramref name="clock"/>) directly, with no handler around it: no approval
    /// check before it and no timeout of the runner's. In the scope of a message, as a call is run.
    /// </summary>
    private async Task<ToolResult> InvokeDirectlyAsync(Guid org, string argumentsJson, TimeProvider? clock = null, CancellationToken ct = default)
    {
        var services = f.Host.Services;
        var tool = clock is null
            ? services.GetServices<ITool>().OfType<WebSearchTool>().ShouldHaveSingleItem()
            : new WebSearchTool(services.GetServices<ISearchProvider>(), f.Search, services.GetServices<IKnownSecrets>(), Protector, clock);
        var person = Guid.NewGuid();
        var ctx = new TurnContextWire(org, Guid.NewGuid(), Guid.NewGuid(), person, [person], "jules", Guid.NewGuid()).ToContext();
        await using var scope = services.CreateAsyncScope();
        return await tool.InvokeAsync(new ToolCall("call_1", "web_search", argumentsJson), ctx, scope.ServiceProvider, ct);
    }
}
