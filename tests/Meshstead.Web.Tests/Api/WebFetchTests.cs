using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using Meshstead.Messages;
using Meshstead.Tools;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The first built-in tools, run the way the agent runs them: <see cref="ExecuteTool"/> in, the cascaded
/// <see cref="ToolExecuted"/> out. <c>web_fetch</c> goes through its production handler and guard; the lookup and
/// the final dial are the fixture's (<see cref="TestWebFetch"/>), so nothing leaves the machine.
/// </summary>
[Collection("meshstead")]
public class WebFetchTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private readonly Guid _jeff = Guid.NewGuid();
    private readonly Guid _room = Guid.NewGuid();
    private readonly Guid _thread = Guid.NewGuid();
    private readonly Guid _turn = Guid.NewGuid();

    private TestWebFetch Net => f.WebFetch;

    /// <summary>
    /// A call, sent as the agent module would send one whose address the turn had seen (Task 17): every address in its
    /// arguments is listed in <see cref="ExecuteTool.SeenUrls"/>, so these tests are about fetching, not about asking.
    /// </summary>
    private ExecuteTool Call(string tool, string args) =>
        new(_thread, _turn, 1, new ToolCall("call_1", tool, args),
            new TurnContextWire(Guid.NewGuid(), _room, _thread, _jeff, [_jeff], "jules", _turn),
            DateTimeOffset.UtcNow.AddMinutes(1), false, null, SeenUrls: Seen(args));

    /// <summary>Every string in <paramref name="args"/> that normalizes as an address.</summary>
    private static List<string> Seen(string args)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(args);
            return doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object ? []
                : [.. doc.RootElement.EnumerateObject().Select(p => p.Value.ValueKind == System.Text.Json.JsonValueKind.String
                    ? UrlText.Normalize(p.Value.GetString()) : null).OfType<string>()];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private async Task<ToolExecuted> ExecutedAsync(ExecuteTool cmd)
    {
        await f.EnsureThreadAsync(cmd.ThreadId);
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(45)).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
    }

    private Task<ToolExecuted> FetchAsync(string url) =>
        ExecutedAsync(Call("web_fetch", System.Text.Json.JsonSerializer.Serialize(new { url })));

    // ---- web_fetch ----

    [Fact]
    public async Task web_fetch_returns_page_text()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Page("ok.example", "/", "text/html; charset=utf-8", "<html><script>x()</script><p>Hello <b>there</b></p></html>");

        var reply = await FetchAsync("http://ok.example/");

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldBe("Hello there");
        reply.Scope.ShouldBe($"room:{_room}");
        Net.Dialled.ShouldHaveSingleItem().ShouldBe(new IPEndPoint(IPAddress.Parse("93.184.216.34"), 80));
    }

    [Fact]
    public async Task a_page_with_links_lists_them_before_its_text()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        // The fixture's web speaks plain HTTP, so the page is fetched over http; its link is an https address.
        Net.Web.Page("ok.example", "/", "text/html; charset=utf-8", """<p>Hello <a href="https://ok.example/more">more</a></p>""");

        var reply = await FetchAsync("http://ok.example/");

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldBe("Links:\nhttps://ok.example/more\n\nText:\nHello more");
    }

    [Fact]
    public async Task a_page_with_links_but_no_text_says_it_has_no_text()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Page("ok.example", "/", "text/html; charset=utf-8", """<a href="https://ok.example/more"></a>""");

        var reply = await FetchAsync("http://ok.example/");

        reply.Content.ShouldBe("Links:\nhttps://ok.example/more\n\nText:\n(The page has no text.)");
    }

    [Fact]
    public async Task one_huge_link_does_not_hide_the_links_after_it()
    {
        // A hostile page could otherwise put one link longer than the block first and hide every other link.
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        var huge = "https://ok.example/" + new string('a', 7_000);
        Net.Web.Page("ok.example", "/", "text/html; charset=utf-8",
            $"""<a href="{huge}">x</a> <a href="https://ok.example/second">y</a>""");

        var reply = await FetchAsync("http://ok.example/");

        reply.Content.ShouldStartWith("Links:\nhttps://ok.example/second\n\nText:\n");
    }

    [Fact]
    public async Task links_are_resolved_against_the_address_after_a_redirect()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Resolver.Answer("www.ok.example", "93.184.216.35");
        Net.Web.Redirect("ok.example", "/start", "http://www.ok.example/page");
        Net.Web.Page("www.ok.example", "/page", "text/html", """<p><a href="/more">m</a></p>""");

        var reply = await FetchAsync("http://ok.example/start");

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldBe("Links:\nhttp://www.ok.example/more\n\nText:\nm");
    }

    [Fact]
    public async Task the_links_block_never_exceeds_six_thousand_characters()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        var html = string.Concat(Enumerable.Range(0, 150).Select(i => $"""<a href="/pad/{new string('a', 40)}/{i}">"""));
        Net.Web.Page("ok.example", "/many", "text/html", html);

        var reply = await FetchAsync("http://ok.example/many");

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldStartWith("Links:\n");
        var block = reply.Content[..reply.Content.IndexOf("Text:\n", StringComparison.Ordinal)];
        block.Length.ShouldBeLessThanOrEqualTo(WebFetchTool.MaxLinksChars);
    }

    [Fact]
    public async Task a_cut_page_says_so_before_its_links()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        var body = $"""<p><a href="/more">more</a></p>{new string('a', WebFetchTool.MaxBytes)}""";
        Net.Web.Page("ok.example", "/cut", "text/html; charset=utf-8", body);

        var reply = await FetchAsync("http://ok.example/cut");

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldStartWith(WebFetchTool.CutNotice + "Links:\nhttp://ok.example/more\n\nText:\nmore");
    }

    [Fact]
    public async Task web_fetch_returns_plain_text_as_it_is()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Page("ok.example", "/notes.txt", "text/plain", "a <b>not a tag</b> &amp; text");

        var reply = await FetchAsync("http://ok.example/notes.txt");

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldBe("a <b>not a tag</b> &amp; text");
    }

    [Fact]
    public async Task web_fetch_refuses_a_public_name_that_resolves_privately()
    {
        Net.Resolver.Answer("evil.example", "10.0.0.5");

        var reply = await FetchAsync("http://evil.example/admin");

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldContain("evil.example");
        reply.Content.ShouldContain("local network");
        reply.Content.ShouldNotContain("10.0.0.5", Case.Insensitive, "the answer must not map the LAN for whoever asked");
        Net.Dialled.ShouldBeEmpty();
        Net.Web.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("http://10.0.0.11/")]
    [InlineData("http://[::1]:8080/")]
    [InlineData("http://[::ffff:169.254.169.254]/latest")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    public async Task web_fetch_refuses_a_private_address(string url)
    {
        var reply = await FetchAsync(url);

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldContain("local network");
        Net.Dialled.ShouldBeEmpty();
        Net.Resolver.Lookups.ShouldBeEmpty();
    }

    [Fact]
    public async Task web_fetch_refuses_a_redirect_into_the_lan()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Redirect("ok.example", "/", "http://169.254.169.254/latest");

        var reply = await FetchAsync("http://ok.example/");

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldContain("redirected");
        reply.Content.ShouldContain("local network");
        Net.Web.Requests.ShouldHaveSingleItem().ShouldBe("ok.example /");
        Net.Dialled.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task web_fetch_refuses_a_redirect_to_another_scheme()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Redirect("ok.example", "/", "ftp://ok.example/file");

        var reply = await FetchAsync("http://ok.example/");

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("The page redirected to an address that isn't http or https, so web_fetch didn't follow it.");
        Net.Web.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public void the_production_handler_uses_no_proxy_and_follows_no_redirects_itself()
    {
        // What a proxy in the environment would do is tested in Core (WebFetchProxyTests), in a collection run on its
        // own: the change it makes is process-wide.
        var connector = new GuardedConnector(new TestWebFetch.ScriptedResolver(), new HashSet<string>(), (_, _) => throw new InvalidOperationException(), GuardFloor.None);
        using var handler = WebFetchTool.CreateHandler(connector);
        handler.UseProxy.ShouldBeFalse();
        handler.AllowAutoRedirect.ShouldBeFalse();
        handler.ConnectCallback.ShouldNotBeNull();
        handler.UseCookies.ShouldBeFalse("the handler is shared by everyone in the house");
    }

    [Fact]
    public async Task web_fetch_follows_at_most_five_redirects()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Resolver.Answer("www.ok.example", "93.184.216.35");
        // Five hops: relative, absolute, and across hosts, each resolved against the address it came from.
        Net.Web.Redirect("ok.example", "/r0", "/r1");
        Net.Web.Redirect("ok.example", "/r1", "r2", status: 301);
        Net.Web.Redirect("ok.example", "/r2", "http://www.ok.example/r3", status: 307);
        Net.Web.Redirect("www.ok.example", "/r3", "/r4", status: 308);
        Net.Web.Redirect("www.ok.example", "/r4", "//ok.example/r5", status: 303);
        Net.Web.Page("ok.example", "/r5", "text/plain", "arrived");

        var five = await FetchAsync("http://ok.example/r0");

        five.Outcome.ShouldBe(ToolOutcome.Succeeded);
        five.Content.ShouldBe("arrived");
        Net.Web.Requests.Count.ShouldBe(6);
        Net.Dialled.Select(e => e.Address.ToString()).ShouldBe(["93.184.216.34", "93.184.216.34", "93.184.216.34", "93.184.216.35", "93.184.216.35", "93.184.216.34"]);

        Net.Web.Reset();
        for (var i = 0; i < 6; i++) Net.Web.Redirect("ok.example", $"/s{i}", $"/s{i + 1}");
        Net.Web.Page("ok.example", "/s6", "text/plain", "too far");

        var six = await FetchAsync("http://ok.example/s0");

        six.Outcome.ShouldBe(ToolOutcome.Failed);
        six.Content.ShouldBe("The page at ok.example redirected more than 5 times, so web_fetch stopped.");
        Net.Web.Requests.ShouldBe(["ok.example /s0", "ok.example /s1", "ok.example /s2", "ok.example /s3", "ok.example /s4", "ok.example /s5"]);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://x")]
    [InlineData("gopher://ok.example/")]
    public async Task web_fetch_refuses_other_schemes(string url)
    {
        Net.Resolver.Answer("x", "93.184.216.34");
        Net.Resolver.Answer("ok.example", "93.184.216.34");

        var reply = await FetchAsync(url);

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("web_fetch only fetches http and https addresses.");
        Net.Resolver.Lookups.ShouldBeEmpty();
        Net.Dialled.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"url":"ok.example/page"}""")]
    [InlineData("""{"url":""}""")]
    [InlineData("""{"url":42}""")]
    [InlineData("""{}""")]
    public async Task web_fetch_without_a_full_address_is_a_failed_result(string args)
    {
        var reply = await ExecutedAsync(Call("web_fetch", args));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("web_fetch needs a full web address, starting with http:// or https://.");
        Net.Dialled.ShouldBeEmpty();
    }

    [Fact]
    public async Task web_fetch_stops_at_two_megabytes()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Endless("ok.example", "/forever", "text/plain");
        Net.Web.Page("ok.example", "/exact", "text/plain", Encoding.ASCII.GetBytes(new string('b', WebFetchTool.MaxBytes)));

        var started = DateTimeOffset.UtcNow;
        var endless = await FetchAsync("http://ok.example/forever");

        endless.Outcome.ShouldBe(ToolOutcome.Succeeded);
        endless.Content.ShouldStartWith(WebFetchTool.CutNotice + "aaaa");
        (DateTimeOffset.UtcNow - started).ShouldBeLessThan(TimeSpan.FromSeconds(20), "it stopped reading, rather than running into its timeout");
        Net.Web.BytesServed.ShouldBeLessThan(64L * 1024 * 1024, "it stopped reading at the limit, not at the end");

        var exact = await FetchAsync("http://ok.example/exact");

        exact.Outcome.ShouldBe(ToolOutcome.Succeeded);
        exact.Content.ShouldStartWith("bbbb");
        exact.Content.ShouldNotContain(WebFetchTool.CutNotice.Trim());
    }

    [Theory]
    [InlineData("image/png")]
    [InlineData("application/octet-stream")]
    [InlineData("application/pdf")]
    public async Task web_fetch_refuses_content_that_is_not_text(string contentType)
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Page("ok.example", "/file", contentType, [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01]);

        var reply = await FetchAsync("http://ok.example/file");

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe($"ok.example sent {contentType}, which isn't text, so web_fetch can't read it.");
        // The type is the site's own word: a failure after the site answered is from outside.
        reply.Outside.ShouldBeTrue();
    }

    [Fact]
    public async Task web_fetch_says_what_went_wrong_without_the_details()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Status("ok.example", "/gone", "404 Not Found");

        var missing = await FetchAsync("http://ok.example/gone");
        missing.Outcome.ShouldBe(ToolOutcome.Failed);
        missing.Content.ShouldBe("ok.example answered with status 404.");

        var unknown = await FetchAsync("http://nowhere.example/");
        unknown.Outcome.ShouldBe(ToolOutcome.Failed);
        unknown.Content.ShouldBe("web_fetch couldn't find nowhere.example.");
    }

    [Fact]
    public void the_allow_list_is_read_from_configuration()
    {
        var options = f.Host.Services.GetRequiredService<IOptions<WebFetchOptions>>().Value;
        options.AllowHosts.ShouldBe([MeshsteadFixture.AllowedLanHost]);
    }

    [Fact]
    public void the_first_tools_are_registered()
    {
        var registry = f.Host.Services.GetRequiredService<ToolRegistry>();
        registry.TryGet("web_fetch", out var fetch).ShouldBeTrue();
        fetch!.Definition.Effect.ShouldBe(ToolEffect.Read);
        fetch.Definition.Timeout.ShouldBe(TimeSpan.FromSeconds(30));
        registry.TryGet("current_time", out var time).ShouldBeTrue();
        time!.Definition.Effect.ShouldBe(ToolEffect.Read);
    }

    // ---- FetchAsync: the fetch as a call of its own (the scheduling check uses it, with no turn around it) ----

    private const string StoredKey = "zq9-PLAIN-key-000111222333";

    private WebFetchTool Fetcher => new(Net, []);

    [Fact]
    public async Task fetch_async_gives_the_text_of_a_page_that_loads()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Page("ok.example", "/", "text/html; charset=utf-8", """<p>Hello <a href="https://ok.example/more">more</a></p>""");

        var answer = await Fetcher.FetchAsync("http://ok.example/", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer("Links:\nhttps://ok.example/more\n\nText:\nHello more", null, null));
    }

    [Theory]
    [InlineData("404 Not Found", 404)]
    [InlineData("401 Unauthorized", 401)]
    [InlineData("451 Unavailable For Legal Reasons", 451)]
    public async Task fetch_async_calls_a_4xx_the_jobs_own_fault(string status, int code)
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Status("ok.example", "/page", status);

        var answer = await Fetcher.FetchAsync("http://ok.example/page", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.Own, $"ok.example answered with status {code}."));
    }

    [Theory]
    [InlineData("500 Internal Server Error", 500)]
    [InlineData("503 Service Unavailable", 503)]
    public async Task fetch_async_calls_a_5xx_the_sources_being_down(string status, int code)
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Status("ok.example", "/page", status);

        var answer = await Fetcher.FetchAsync("http://ok.example/page", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown, $"ok.example answered with status {code}."));
    }

    [Theory]
    [InlineData("408 Request Timeout", 408)]
    [InlineData("429 Too Many Requests", 429)]
    public async Task fetch_async_calls_a_408_and_a_429_the_sources_side_to_try_again_later(string status, int code)
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Status("ok.example", "/page", status);

        var answer = await Fetcher.FetchAsync("http://ok.example/page", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown, $"ok.example answered with status {code}."));
    }

    [Fact]
    public async Task fetch_async_calls_a_name_with_no_address_the_sources_being_down()
    {
        // The name exists but resolves to nothing: the same class as a name that is not found. (A name that resolves to a
        // private address stays the job's own fault: fetch_async_calls_a_refused_address_the_jobs_own_fault.)
        Net.Resolver.Answer("empty.example");

        var answer = await Fetcher.FetchAsync("http://empty.example/", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown, "empty.example has no address, so web_fetch can't connect to it."));
    }

    [Fact]
    public async Task fetch_async_calls_a_source_that_stalls_after_answering_the_sources_being_down_at_thirty_seconds()
    {
        // The site answered at once, so the 15 second wait for an answer is over; what is left of the 30 seconds is the body's.
        var clock = new ManualClock();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new WebFetchTool(new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream(reading)) { Headers = { ContentType = new("text/plain") } },
        })), [], clock);

        var fetching = tool.FetchAsync("http://slow.example/page", [], CancellationToken.None);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(15));
        clock.Advance(TimeSpan.FromSeconds(14));
        await StillRunningAsync(fetching, "a site that had answered was cut off before thirty seconds");
        clock.Advance(TimeSpan.FromSeconds(1));

        var answer = await fetching.WaitAsync(TimeSpan.FromSeconds(10));
        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown, "slow.example didn't answer within 30 seconds."));
    }

    [Fact]
    public async Task a_site_that_accepts_the_connection_and_never_answers_gets_the_blocks_automated_readers_sentence_at_fifteen_seconds()
    {
        var clock = new ManualClock();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new WebFetchTool(new StubTransport(async (_, ct) =>
        {
            asked.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null!;
        }), [], clock);

        var fetching = tool.FetchAsync("http://slow.example/page", [], CancellationToken.None);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(14));
        await StillRunningAsync(fetching, "it gave up before fifteen seconds");
        clock.Advance(TimeSpan.FromSeconds(1));

        var answer = await fetching.WaitAsync(TimeSpan.FromSeconds(10));
        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown,
            "slow.example accepted the connection but never answered, which usually means it blocks automated readers."));
    }

    [Fact]
    public async Task a_connect_that_times_out_in_the_handler_is_a_failed_connection_and_not_a_silent_site()
    {
        // The real handler's own connect timeout (10 s in production, short here) must come out as the connection failing,
        // never as the 15 second silence: the two sentences name different faults. Real clock; the silence wait is 15 s.
        using var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(300),
            ConnectCallback = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return null!;
            },
        };
        var tool = new WebFetchTool(new FixedTransport(new HttpMessageInvoker(handler)), []);

        var answer = await tool.FetchAsync("http://ok.example/", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown, "web_fetch couldn't reach ok.example: the connection failed."));
    }

    [Fact]
    public async Task a_403_is_told_as_a_refusal_with_its_status_and_stays_the_jobs_own_fault()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Status("ok.example", "/page", "403 Forbidden");

        var answer = await Fetcher.FetchAsync("http://ok.example/page", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.Own, "ok.example refused web_fetch (status 403). Sites often refuse automated readers."));
    }

    [Fact]
    public async Task a_403_reaches_the_model_as_the_refusal_sentence()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Status("ok.example", "/page", "403 Forbidden");

        var reply = await FetchAsync("http://ok.example/page");

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("ok.example refused web_fetch (status 403). Sites often refuse automated readers.");
        reply.Outside.ShouldBeTrue();
    }

    [Fact]
    public async Task a_site_that_closes_the_connection_without_answering_gets_the_blocks_automated_readers_sentence()
    {
        // The real handler, against a server that reads the request and hangs up: the error is the handler's own.
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Close("ok.example", "/page");

        var answer = await Fetcher.FetchAsync("http://ok.example/page", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown,
            "ok.example closed the connection without answering, which usually means it blocks automated readers."));
        Net.Web.Requests.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task a_site_that_answers_and_then_closes_mid_body_is_not_said_to_block_automated_readers()
    {
        // Control for the closing sentence: this site answered, so it did not refuse.
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.CutShort("ok.example", "/page", "text/plain", "half a page");

        var answer = await Fetcher.FetchAsync("http://ok.example/page", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown, "web_fetch couldn't read the page from ok.example."));
    }

    [Theory]
    [InlineData(HttpRequestError.ConnectionError, "web_fetch couldn't reach ok.example: the connection failed.")]
    [InlineData(HttpRequestError.SecureConnectionError, "web_fetch couldn't open a secure connection to ok.example: its certificate wasn't accepted.")]
    [InlineData(HttpRequestError.ResponseEnded, "ok.example closed the connection without answering, which usually means it blocks automated readers.")]
    public async Task each_kind_of_http_request_error_is_told_in_its_own_sentence_without_the_details(HttpRequestError error, string sentence)
    {
        var tool = new WebFetchTool(new StubTransport((_, _) => throw new HttpRequestException(error, "socket said no (10.1.2.3)")), []);

        var answer = await tool.FetchAsync("http://ok.example/", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown, sentence));
        answer.Error!.ShouldNotContain("10.1.2.3");
    }

    [Fact]
    public async Task an_error_after_a_redirect_keeps_the_redirect_note_before_its_sentence()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Resolver.Answer("other.example", "93.184.216.35");
        Net.Web.Redirect("ok.example", "/page", "http://other.example/gone");
        Net.Web.Close("other.example", "/gone");

        var answer = await Fetcher.FetchAsync("http://ok.example/page", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown,
            "The page redirected to another address. other.example closed the connection without answering, which usually means it blocks automated readers."));
    }

    [Fact]
    public async Task fetch_async_calls_a_redirect_loop_the_jobs_own_fault()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Redirect("ok.example", "/a", "/b");
        Net.Web.Redirect("ok.example", "/b", "/a");

        var answer = await Fetcher.FetchAsync("http://ok.example/a", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.Own, "The page at ok.example redirected more than 5 times, so web_fetch stopped."));
    }

    [Fact]
    public async Task fetch_async_calls_a_refused_address_the_jobs_own_fault()
    {
        Net.Resolver.Answer("evil.example", "10.0.0.5");

        var answer = await Fetcher.FetchAsync("http://evil.example/admin", [], CancellationToken.None);

        answer.Fault.ShouldBe(FetchFault.Own);
        answer.Text.ShouldBeNull();
        answer.Error.ShouldBe("evil.example is on the local network or is a special address, so web_fetch won't connect to it.");
        Net.Web.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task fetch_async_calls_content_that_is_not_text_the_jobs_own_fault()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Page("ok.example", "/file", "image/png", [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01]);

        var answer = await Fetcher.FetchAsync("http://ok.example/file", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.Own, "ok.example sent image/png, which isn't text, so web_fetch can't read it."));
    }

    [Fact]
    public async Task fetch_async_refuses_an_address_that_carries_a_known_key_before_anything_is_sent()
    {
        Net.Resolver.Answer("ok.example", "93.184.216.34");
        Net.Web.Page("ok.example", $"/?q={StoredKey}", "text/plain", "page text");

        var answer = await Fetcher.FetchAsync($"http://ok.example/?q={StoredKey}", [StoredKey], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.Own, WebFetchTool.CarriesAKey));
        Net.Web.Requests.ShouldBeEmpty();
        Net.Resolver.Lookups.ShouldBeEmpty();
        // Control: the same address, with no key known, is fetched.
        var control = await Fetcher.FetchAsync($"http://ok.example/?q={StoredKey}", [], CancellationToken.None);
        control.ShouldBe(new FetchAnswer("page text", null, null));
    }

    [Theory]
    [InlineData("ok.example/page")]
    [InlineData("")]
    public async Task fetch_async_calls_an_address_that_is_no_web_address_the_jobs_own_fault(string url)
    {
        var answer = await Fetcher.FetchAsync(url, [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.Own, "web_fetch needs a full web address, starting with http:// or https://."));
        Net.Dialled.ShouldBeEmpty();
    }

    [Fact]
    public async Task fetch_async_calls_an_unreachable_site_the_sources_being_down()
    {
        // The fixture's own transport is the production guard over a fake web; a connection that fails is the invoker throwing,
        // as the handler does when the socket can't be opened.
        var tool = new WebFetchTool(new StubTransport((_, _) => throw new HttpRequestException("socket said no (10.1.2.3)")), []);

        var answer = await tool.FetchAsync("http://ok.example/", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown, "web_fetch couldn't get the page from ok.example: the connection failed."));
        answer.Error!.ShouldNotContain("10.1.2.3");
    }

    [Fact]
    public async Task fetch_async_calls_a_connect_timeout_the_sources_being_down_but_a_cancel_still_throws()
    {
        // The handler's own timeout is a cancellation the caller did not ask for: the connection failing, as the handler's connect timeout is.
        var timedOut = new WebFetchTool(new StubTransport((_, _) => throw new TaskCanceledException("timed out", new TimeoutException())), []);

        var answer = await timedOut.FetchAsync("http://ok.example/", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown, "web_fetch couldn't reach ok.example: the connection failed."));

        // Control: a cancellation that is no timeout is not a failed connection.
        var other = new WebFetchTool(new StubTransport((_, _) => throw new TaskCanceledException("gone")), []);
        (await other.FetchAsync("http://ok.example/", [], CancellationToken.None))
            .ShouldBe(new FetchAnswer(null, FetchFault.SourceDown, "web_fetch couldn't read the page from ok.example."));

        // The caller's own cancel is not an answer: it throws, as a stop must.
        using var stop = new CancellationTokenSource();
        var cancelled = new WebFetchTool(new StubTransport((_, ct) => { stop.Cancel(); ct.ThrowIfCancellationRequested(); return null!; }), []);
        await Should.ThrowAsync<OperationCanceledException>(() => cancelled.FetchAsync("http://ok.example/", [], stop.Token));
    }

    [Fact]
    public async Task fetch_async_calls_a_name_that_does_not_resolve_the_sources_being_down()
    {
        var answer = await Fetcher.FetchAsync("http://nowhere.example/", [], CancellationToken.None);

        answer.ShouldBe(new FetchAnswer(null, FetchFault.SourceDown, "web_fetch couldn't find nowhere.example."));
    }

    /// <summary>
    /// Fails when <paramref name="running"/> is over. A cancel the clock just caused finishes the call a moment later on another
    /// thread, so a look at <c>IsCompleted</c> straight after the jump can miss it: wait a little in real time.
    /// </summary>
    private static async Task StillRunningAsync(Task running, string because)
    {
        try
        {
            await running.WaitAsync(TimeSpan.FromMilliseconds(500));
        }
        catch (TimeoutException)
        {
            return;
        }
        Assert.Fail(because);
    }

    private sealed class FixedTransport(HttpMessageInvoker invoker) : IWebFetchTransport
    {
        public HttpMessageInvoker Create() => invoker;
    }

    /// <summary>A body that has begun and never ends: it tells when it was first read, then waits for the call to stop.</summary>
    private sealed class StallingStream(TaskCompletionSource reading) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            reading.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StubTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : IWebFetchTransport
    {
        public HttpMessageInvoker Create() => new(new Handler(send));

        private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
        }
    }

    /// <summary>A clock that only moves on <see cref="Advance"/>, which fires every timer that has come due.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private TimeSpan _elapsed;
        private TaskCompletionSource _created = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, dueTime);
            lock (_gate) _timers.Add(timer);
            _created.TrySetResult();
            return timer;
        }

        /// <summary>Waits until something has asked for a timer.</summary>
        public Task WaitForTimerAsync() => _created.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void Advance(TimeSpan by)
        {
            List<ManualTimer> due;
            lock (_gate)
            {
                _elapsed += by;
                due = _timers.Where(t => t.Due is { } d && d <= _elapsed).ToList();
                foreach (var t in due) t.Due = null;
            }
            foreach (var t in due) t.Fire();
        }

        private TimeSpan Now { get { lock (_gate) return _elapsed; } }

        private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            public TimeSpan? Due { get; set; } = dueTime == Timeout.InfiniteTimeSpan ? null : clock.Now + dueTime;
            public void Fire() => callback(state);
            public bool Change(TimeSpan newDue, TimeSpan period)
            {
                Due = newDue == Timeout.InfiniteTimeSpan ? null : clock.Now + newDue;
                return true;
            }
            public void Dispose() => Due = null;
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    // ---- current_time ----

    [Fact]
    public async Task current_time_uses_the_named_zone()
    {
        var reply = await ExecutedAsync(Call("current_time", """{"time_zone":"America/New_York"}"""));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldEndWith(", America/New_York");
        reply.Scope.ShouldBe($"room:{_room}");
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
        var shown = DateTime.ParseExact(reply.Content[..16], "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        (now.DateTime - shown).Duration().ShouldBeLessThan(TimeSpan.FromMinutes(1.5));
        reply.Content.ShouldBe($"{shown:yyyy-MM-dd HH:mm} ({shown.DayOfWeek}), America/New_York");
    }

    [Fact]
    public async Task current_time_defaults_to_utc()
    {
        var reply = await ExecutedAsync(Call("current_time", "{}"));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldEndWith(", UTC");
        var shown = DateTime.ParseExact(reply.Content[..16], "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        (DateTime.UtcNow - shown).Duration().ShouldBeLessThan(TimeSpan.FromMinutes(1.5));
    }

    [Theory]
    [InlineData("Mars/Olympus_Mons")]
    [InlineData("../../../etc/passwd")]
    [InlineData("")]
    public async Task an_unknown_zone_is_a_failed_result(string zone)
    {
        var reply = await ExecutedAsync(Call("current_time", System.Text.Json.JsonSerializer.Serialize(new { time_zone = zone })));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldContain("isn't a time zone");
    }
}
