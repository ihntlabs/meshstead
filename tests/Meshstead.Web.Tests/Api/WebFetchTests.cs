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

    private ExecuteTool Call(string tool, string args) =>
        new(_thread, _turn, 1, new ToolCall("call_1", tool, args),
            new TurnContextWire(Guid.NewGuid(), _room, _thread, _jeff, [_jeff], "jules", _turn),
            DateTimeOffset.UtcNow.AddMinutes(1), false, null);

    private async Task<ToolExecuted> ExecutedAsync(ExecuteTool cmd)
    {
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
    public async Task the_production_handler_uses_no_proxy_and_follows_no_redirects_itself()
    {
        var connector = new GuardedConnector(new TestWebFetch.ScriptedResolver(), new HashSet<string>(), (_, _) => throw new InvalidOperationException());
        using (var handler = WebFetchTool.CreateHandler(connector))
        {
            handler.UseProxy.ShouldBeFalse();
            handler.AllowAutoRedirect.ShouldBeFalse();
            handler.ConnectCallback.ShouldNotBeNull();
            handler.UseCookies.ShouldBeFalse("the handler is shared by everyone in the house");
        }

        // A proxy in the environment (HTTP_PROXY, ALL_PROXY: what HttpClient.DefaultProxy is read from) changes nothing.
        // Were it used, the guard would be asked to dial the proxy, and would vet the proxy's address, not the page's.
        var before = HttpClient.DefaultProxy;
        var envBefore = (Environment.GetEnvironmentVariable("HTTP_PROXY"), Environment.GetEnvironmentVariable("ALL_PROXY"));
        try
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", "http://proxy.example:3128");
            Environment.SetEnvironmentVariable("ALL_PROXY", "http://proxy.example:3128");
            HttpClient.DefaultProxy = new WebProxy("http://proxy.example:3128");
            Net.Renew();
            Net.Resolver.Answer("proxy.example", "93.184.216.99");
            Net.Resolver.Answer("ok.example", "93.184.216.34");
            Net.Web.Page("ok.example", "/", "text/plain", "direct");

            var reply = await FetchAsync("http://ok.example/");

            reply.Content.ShouldBe("direct");
            Net.Resolver.Lookups.ShouldBe(["ok.example"]);
            Net.Web.Requests.ShouldBe(["ok.example /"]);
        }
        finally
        {
            HttpClient.DefaultProxy = before;
            Net.Renew();
            Environment.SetEnvironmentVariable("HTTP_PROXY", envBefore.Item1);
            Environment.SetEnvironmentVariable("ALL_PROXY", envBefore.Item2);
        }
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
