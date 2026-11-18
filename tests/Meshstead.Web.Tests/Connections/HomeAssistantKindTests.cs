using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Plugins.HomeAssistant;

namespace Meshstead.Web.Tests.Connections;

/// <summary>
/// How a candidate Home Assistant connection is checked before anything is stored (HA-first plan, Task T3). The kind only ever sees an
/// <see cref="HttpClient"/> whose <c>BaseAddress</c> is the typed origin, so these give it one over a stand-in that answers as the
/// address would. Plain theories, not specs: no endpoint or handler runs (docs/testing.md).
/// </summary>
public sealed class HomeAssistantKindTests
{
    private static readonly Uri Origin = new("http://192.168.1.20:8123");

    public static readonly TheoryData<string, string?, string> Homes = new()
    {
        // The control: the name the home gives is its account.
        { "a home named Home", "Home", "Home" },
        // A name that tries to forge a line or hide text reads as one plain line; a NUL (which the store's JSON can't hold) is a space too.
        { "a name with a line break, a NUL, a zero-width space and a direction override", "Ho\u200Bme\nBcc:\u0000 x\u202E", "Home Bcc: x" },
        // Cut at 100, where a cut would fall between the halves of a pair: the whole emoji goes, so the account is text a store can encode.
        { "a name whose hundredth unit is the first half of an emoji", new string('a', 99) + "\U0001F600", new string('a', 99) },
        { "a home that gives no name", null, "Home Assistant" },
    };

    [Theory]
    [MemberData(nameof(Homes))]
    public async Task a_good_token_names_the_home_in_one_short_line(string situation, string? locationName, string account)
    {
        // Given an address where Home Assistant's API is running for the token, in a home whose configuration names it (or not)
        var config = locationName is null ? "{}" : JsonSerializer.Serialize(new Dictionary<string, string> { ["location_name"] = locationName });
        var ha = new StandIn(path => path switch
        {
            "/api/" => Json(HttpStatusCode.OK, """{"message": "API running."}"""),
            "/api/config" => Json(HttpStatusCode.OK, config),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        // When the candidate is checked
        var check = await new HomeAssistantKind().CheckAsync(ha.Client, CancellationToken.None);

        // Then it is accepted, named by its home as one short line, after asking only the API and the configuration
        check.Problem.ShouldBeNull(situation);
        check.Account.ShouldBe(account, situation);
        ha.Requested.ShouldBe(["/api/", "/api/config"]);
    }

    [Theory]
    [InlineData("the token is refused", HttpStatusCode.Unauthorized, "", "Home Assistant didn't accept that token. Make a new long-lived access token and try again.")]
    [InlineData("the address refuses the caller", HttpStatusCode.Forbidden, "", "Home Assistant didn't accept that token. Make a new long-lived access token and try again.")]
    [InlineData("something else answers at the address", HttpStatusCode.OK, """{"message": "Welcome \ud800"}""", "That address doesn't answer like Home Assistant. Check the address and the port.")]
    [InlineData("nothing answers at the address", null, "", "Home Assistant couldn't be reached at that address. Check the address and that Home Assistant is running.")]
    public async Task a_candidate_that_fails_the_check_is_told_why(string situation, HttpStatusCode? status, string body, string problem)
    {
        // Given an address that answers the API's root as the situation has it (no status: the request fails)
        var ha = new StandIn(_ => status is { } s ? Json(s, body) : throw new HttpRequestException("connection refused"));

        // When the candidate is checked
        var check = await new HomeAssistantKind().CheckAsync(ha.Client, CancellationToken.None);

        // Then it is refused with the sentence for the situation, and no account
        check.Problem.ShouldBe(problem, situation);
        check.Account.ShouldBeNull(situation);
    }

    [Theory]
    [InlineData("http://192.168.1.21:8123/api/")]
    // A leading space: HttpClient trims it, then reads "//host/..." as another host.
    [InlineData(" //192.168.1.21:8123/api/")]
    public async Task a_path_that_could_name_another_place_is_never_requested(string path)
    {
        // Given a client bound to the connection's origin
        var ha = new StandIn(_ => Json(HttpStatusCode.OK, "{}"));

        // When the plugin's API is asked for a path that is absolute, or would name another host
        var asking = () => HaApi.GetAsync(ha.Client, path, CancellationToken.None);

        // Then it refuses, and nothing was requested
        await Should.ThrowAsync<ArgumentException>(asking);
        ha.Requested.ShouldBeEmpty();
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    // Answers each request by its path at the origin, and records the paths asked for.
    private sealed class StandIn : HttpMessageHandler
    {
        private readonly Func<string, HttpResponseMessage> _answer;

        public StandIn(Func<string, HttpResponseMessage> answer)
        {
            _answer = answer;
            Client = new HttpClient(this) { BaseAddress = Origin };
        }

        public HttpClient Client { get; }
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requested.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.GetLeftPart(UriPartial.Authority) != Origin.GetLeftPart(UriPartial.Authority))
                throw new InvalidOperationException("the request left the origin");
            return Task.FromResult(_answer(request.RequestUri.AbsolutePath));
        }
    }
}
