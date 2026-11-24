using System.Runtime.Versioning;
using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Meshstead.Connections;
using Meshstead.Messages;
using Meshstead.Plugins.HomeAssistant;
using Meshstead.Tools;
using Meshstead.Web.Tests.Leak;
using Meshstead.Web.Tests.Specs;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Connections;

/// <summary>
/// A tool's use of its speaker's connection (HA-first plan, Task T4), through the real <c>ExecuteTool</c> handler, the real
/// <see cref="ConnectionAccess"/> and store, and the production connection transport: only <see cref="HomeAssistant.FakeHa"/>'s lookup
/// and dial are stand-ins, and every dial lands on its loopback server. The token reaches only the speaker's own recorded origin, from
/// their own turn in their private chat; an address on the local network is reached only as the org's entry for it allows, and by
/// nothing but a connection; a redirect is not followed; an answer is read to 5 MB at most; a request is never sent on a connection
/// checked for another. The addresses are made up (192.168.1.20 is the test host's own machine); the tokens are shaped like no
/// well-known key.
/// </summary>
[BobcatFeature("A tool's use of its speaker's connection")]
[UnsupportedOSPlatform("windows")]
public class ConnectionAccessSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private const string Token = "ztk-PLAIN-ha-connection-7Qf2Lm9XaB4cD8eG1hJ5";
    private const string OtherToken = "ztk-PLAIN-ha-other-member-Zy9Xw8Vu7Ts6Rq5P";
    private const string Lan = "http://192.168.1.40:8123";
    private const string PrivateChatOnly = "I can only use your Home Assistant in your private chat with me.";

    private static string MayNotReach(string hostPort) =>
        $"Meshstead may not reach {hostPort} now: its address changed or an admin removed it. Connect Home Assistant again.";

    private readonly Guid _org = Guid.NewGuid();
    private readonly Guid _speaker = Guid.NewGuid();
    private readonly Guid _otherMember = Guid.NewGuid();
    private readonly Guid _thread = Guid.NewGuid();
    private readonly Guid _room = Guid.NewGuid();
    private ConnectionUse? _asked;
    private string _url = "";
    private string _origin = "";
    private string? _header;

    // ---------------------------------------------------------------- Reached

    /// <summary>The speaker's own connection reaches its listed address on the local network, once, with the token, and the token is nowhere else.</summary>
    [BobcatSpec]
    public async Task the_speakers_connection_reaches_its_listed_address_with_its_token()
    {
        // Given the speaker's Home Assistant at an address the org lists, which answers
        await TheSpeakersHomeAssistantIsAt(Lan);
        await TheOrgListsAt("192.168.1.40", 8123, "192.168.1.40");
        F.Ha.Answer("/api/states", 200, "[]");

        // When a tool in the speaker's private chat asks it for its states
        await TheToolSends("api/states");

        // Then it answers, through one dial of the listed address, which got the speaker's token
        TheToolAnswers("Succeeded: 200");
        TheDialledAddressesAre("192.168.1.40:8123");
        TheServiceSawExactly($"GET 192.168.1.40:8123/api/states Bearer {Token}");
        // And the request the tool holds no longer carries the token, which is in no table, log or span of the install
        NoRequestStillCarriesTheToken();
        await TheTokenIsNowhereInTheInstall();
    }

    /// <summary>
    /// A service that sends its token back (a broken or hostile one) does not get it into the tool's answer: the answer is cleaned of
    /// every secret the install holds, the one opened for this very use included, before it is kept or sent back to the agent.
    /// </summary>
    [BobcatSpec]
    public async Task a_token_the_service_sends_back_is_not_in_the_tools_answer()
    {
        // Given the speaker's Home Assistant at an address the org lists, which answers with the token it was sent
        await TheSpeakersHomeAssistantIsAt(Lan);
        await TheOrgListsAt("192.168.1.40", 8123, "192.168.1.40");
        F.Ha.Answer("/api/states", 200, $"{{\"you sent\":\"Bearer {Token}\"}}");

        // When a tool in the speaker's private chat asks it for its states, and answers with what it read
        await TheToolSendsAndShowsTheAnswer("api/states");

        // Then the tool's answer holds the marker where the token was
        TheToolAnswers($"Succeeded: 200 {{\"you sent\":\"Bearer {Meshstead.Secrets.SecretForms.Removed}\"}}");
        // And the service was sent the token, which is in no table, log or span of the install
        TheServiceSawExactly($"GET 192.168.1.40:8123/api/states Bearer {Token}");
        await TheTokenIsNowhereInTheInstall();
    }

    /// <summary>
    /// Each row is a request that is not to the connection's recorded origin as recorded, or a recorded origin Meshstead may not reach:
    /// refused before anything is sent (by the signing handler, or by the connector when it would open the connection), so nothing is
    /// dialled, the service sees nothing, and the request the tool holds carries no token. A connector's refusal says to connect again
    /// only where that mends it: never for an address on the floor.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | situation                                                    | refused                        | says  |
        | another port of the listed address                           | ConnectionRefusedException     | -     |
        | another address on the network                               | ConnectionRefusedException     | -     |
        | https to the address recorded as http                        | ConnectionRefusedException     | -     |
        | a user in the address                                        | ConnectionRefusedException     | -     |
        | an octal spelling that names another address                 | ConnectionRefusedException     | -     |
        | the address as an IPv4-mapped IPv6 literal                   | ConnectionRefusedException     | -     |
        | a trailing-dot spelling of another address                   | ConnectionRefusedException     | -     |
        | the tool's own Authorization header                          | ConnectionRefusedException     | -     |
        | the tool's own Host header                                   | ConnectionRefusedException     | -     |
        | the tool's own Proxy-Authorization header                    | ConnectionRefusedException     | -     |
        | this server's own machine, listed by hand                    | ConnectionNotAllowedException  | never |
        | a name listed by hand at loopback, which it answers          | ConnectionNotAllowedException  | never |
        | an https address on the network that the org does not list   | ConnectionNotAllowedException  | again |
        """)]
    public async Task the_token_goes_only_to_a_recorded_origin_meshstead_may_reach(string situation, string refused, string says)
    {
        // Given the speaker's Home Assistant, as the row records and lists it
        await TheConnectionOf(situation);

        // When the tool sends the row's request
        await TheToolSends(_url, header: _header);

        // Then it is refused as the row says, in the row's words, and nothing was sent anywhere
        TheToolAnswerIsA(refused);
        TheRefusalSays(says);
        NothingWasDialled();
        NoRequestStillCarriesTheToken();
    }

    /// <summary>A redirect is answered as its status: the client follows none, so the token goes to no other place.</summary>
    [BobcatSpec]
    public async Task a_redirect_is_answered_as_its_status_and_not_followed()
    {
        // Given the speaker's listed Home Assistant, which redirects to a public address
        await TheSpeakersHomeAssistantIsAt(Lan);
        await TheOrgListsAt("192.168.1.40", 8123, "192.168.1.40");
        F.Ha.Resolver.Answer("elsewhere.example", "93.184.216.34");
        F.Ha.Redirect("/api/", "http://elsewhere.example:8123/api/");

        // When the tool sends to it
        await TheToolSends("api/");

        // Then the tool gets the redirect, and only the listed address was dialled and asked
        TheToolAnswers("Succeeded: 302");
        TheDialledAddressesAre("192.168.1.40:8123");
        TheServiceSawExactly($"GET 192.168.1.40:8123/api/ Bearer {Token}");
    }

    /// <summary>
    /// An answer is read to 5 MB and no further: one of exactly 5 MB is read, one a byte longer is refused, and one with no end is
    /// refused without being read to its end. (Every other way a tool can read an answer is the Core suite's
    /// <c>an_answer_is_read_to_5_mb_however_the_tool_reads_it</c>.)
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | answer                   | answers                     |
        | exactly 5 MB             | 200                         |
        | 5 MB and a byte          | ConnectionFailedException   |
        | a body with no end       | ConnectionFailedException   |
        """)]
    public async Task an_answer_over_5_mb_is_refused_without_being_read_to_its_end(string answer, string answers)
    {
        // Given the speaker's listed Home Assistant, which answers as the row says
        await TheSpeakersHomeAssistantIsAt(Lan);
        await TheOrgListsAt("192.168.1.40", 8123, "192.168.1.40");
        TheServiceAnswersWith(answer);

        // When the tool asks for it
        await TheToolSends("api/states");

        // Then the tool gets it, or the size refusal, and the service wrote far less than its ceiling
        TheToolAnswerIsA(answers);
        TheServiceWroteLessThanItsCeiling();
    }

    /// <summary>Two requests of one tool call open two connections: none is reused past the check that opened it.</summary>
    [BobcatSpec]
    public async Task each_request_opens_its_own_checked_connection()
    {
        // Given the speaker's listed Home Assistant, which keeps connections open
        await TheSpeakersHomeAssistantIsAt(Lan);
        await TheOrgListsAt("192.168.1.40", 8123, "192.168.1.40");
        F.Ha.Answer("/api/states", 200, "[]");

        // When the tool sends to it twice
        await TheToolSends("api/states", times: 2);

        // Then the listed address was dialled once for each
        TheToolAnswers("Succeeded: 200, 200");
        TheDialledAddressesAre("192.168.1.40:8123", "192.168.1.40:8123");
    }

    // ---------------------------------------------------------------- Not reached now

    /// <summary>An http connection whose entry an admin removed reaches nothing, and the tool is told to connect again.</summary>
    [BobcatSpec]
    public async Task a_removed_destination_says_connect_again()
    {
        // Given the speaker's Home Assistant on the network, whose entry was listed and then removed
        await TheSpeakersHomeAssistantIsAt(Lan);
        await TheOrgListsAt("192.168.1.40", 8123, "192.168.1.40");
        await TheOrgsEntriesAreRemoved();

        // When the tool sends to it
        await TheToolSends("api/states");

        // Then it is told Meshstead may not reach the address now, and nothing was dialled
        TheToolAnswers($"Failed: {MayNotReach("192.168.1.40:8123")}");
        NothingWasDialled();
    }

    /// <summary>A listed name that now answers another address on the network is not reached there: the connector refuses, with the same sentence.</summary>
    [BobcatSpec]
    public async Task a_moved_address_says_connect_again()
    {
        // Given the speaker's Home Assistant by a name the org lists at one address, which now answers another
        await TheSpeakersHomeAssistantIsAt("http://ha.lan:8123");
        await TheOrgListsAt("ha.lan", 8123, "192.168.1.40");
        F.Ha.Resolver.Answer("ha.lan", "192.168.1.42");

        // When the tool sends to it
        await TheToolSends("api/states");

        // Then the request is not allowed, in words that say to connect again, and nothing was dialled
        TheToolAnswers($"Succeeded: ConnectionNotAllowedException: {MayNotReach("ha.lan:8123")}");
        NothingWasDialled();
    }

    /// <summary>
    /// web_fetch does not consult the org's list: a listed address is still refused to it as an address on the local network. This
    /// host's web_fetch transport is the fixture's; that the production one is web_fetch's own, which never sees the list, is the Core
    /// suite's <c>the_registered_transport_is_guarded_follows_no_redirects_and_reuses_no_connection</c>.
    /// </summary>
    [BobcatSpec]
    public async Task a_listed_destination_is_still_refused_to_web_fetch()
    {
        // Given the speaker's Home Assistant at an address the org lists
        await TheSpeakersHomeAssistantIsAt(Lan);
        await TheOrgListsAt("192.168.1.40", 8123, "192.168.1.40");

        // When web_fetch is asked, in the speaker's private chat, for that address, which the turn has seen
        await TheCallIsReceived(Call("web_fetch", new { url = "http://192.168.1.40:8123/" }, seen: ["http://192.168.1.40:8123/"]));

        // Then it is refused as an address on the local network, and nothing was dialled
        TheToolAnswers("Failed: 192.168.1.40 is on the local network or is a special address, so web_fetch won't connect to it.");
        NothingWasDialled();
        ThenNone("addresses web_fetch dialled", F.WebFetch.Dialled.Select(d => d.ToString()));
    }

    // ---------------------------------------------------------------- Whose connection, from which turn

    /// <summary>Only the speaker's own turn in their private chat (their own message, or their own job's run) reaches their connection.</summary>
    [BobcatTheory]
    [BobcatExamples("""
        | turn                                                        | reached |
        | the speaker's own message in their private chat             | true    |
        | the speaker's own job run in their private chat             | true    |
        | a chat the speaker shares with another person               | false   |
        | an agent's turn in the speaker's private chat               | false   |
        | a job run whose audience is not the speaker alone           | false   |
        | a turn set going by the speaker and a job together          | false   |
        | another person's message, heard by the speaker alone        | false   |
        """)]
    public async Task only_the_speakers_own_turn_in_their_private_chat_reaches_the_connection(string turn, bool reached)
    {
        // Given the speaker's listed Home Assistant, which answers
        await TheSpeakersHomeAssistantIsAt(Lan);
        await TheOrgListsAt("192.168.1.40", 8123, "192.168.1.40");
        F.Ha.Answer("/api/states", 200, "[]");

        // When the tool sends to it in that turn
        await TheToolSendsIn(turn);

        // Then it is reached, or refused as outside the private chat with nothing sent
        TheToolAnswersReachedOrPrivateChatOnly(reached);
    }

    /// <summary>Two members each have a connection of the kind; a tool reaches the speaker's, whoever speaks, and never the other's.</summary>
    [BobcatTheory]
    [BobcatExamples("""
        | speaker            | address      | token        |
        | the first member   | 192.168.1.40 | the first's  |
        | the second member  | 192.168.1.43 | the second's |
        """)]
    public async Task a_tool_reaches_only_its_speakers_own_connection(string speaker, string address, string token)
    {
        // Given two members of the org with a Home Assistant each, at addresses the org lists
        await TwoMembersHaveAHomeAssistantEach();

        // When a tool sends in the private chat of the row's member
        await TheToolSendsAs(speaker);

        // Then only that member's address was asked, with that member's token
        TheServiceSawExactly($"GET {address}:8123/api/states Bearer {(token == "the first's" ? Token : OtherToken)}");
    }

    /// <summary>A connection that is not usable reaches nothing, and the tool is told why.</summary>
    [BobcatTheory]
    [BobcatExamples("""
        | situation                                  | answer                                                                                                           |
        | the speaker has not connected one          | You haven't connected Home Assistant. Call ask_for_secret with service "home_assistant" to ask for it.          |
        | its record was edited since it was saved   | Your Home Assistant connection can't be read any more. Call ask_for_secret with service "home_assistant" to connect it again. |
        """)]
    public async Task a_connection_that_is_not_usable_says_why(string situation, string answer)
    {
        // Given the speaker's Home Assistant as the row says
        await TheSpeakersConnectionIs(situation);

        // When the tool sends to it
        await TheToolSends("api/states");

        // Then it is told why, and nothing was dialled
        TheToolAnswers($"Failed: {answer}");
        NothingWasDialled();
    }

    /// <summary>Outside a tool call there is no speaker to read, and nothing is reached: it fails closed.</summary>
    [BobcatSpec]
    public async Task a_connection_asked_for_outside_a_tool_call_is_refused()
    {
        // Given the speaker's listed Home Assistant
        await TheSpeakersHomeAssistantIsAt(Lan);
        await TheOrgListsAt("192.168.1.40", 8123, "192.168.1.40");

        // When it is asked for in a scope no tool call filled
        await TheConnectionIsAskedForOutsideAToolCall();

        // Then it is refused as outside the private chat, with no client
        TheAskWasRefusedWith(PrivateChatOnly);
    }

    // ---------------------------------------------------------------- Steps

    [Given("the speaker's Home Assistant is connected at {origin}")]
    public Task TheSpeakersHomeAssistantIsAt(string origin)
    {
        _origin = origin;
        return SaveAsync(_speaker, origin, Token);
    }

    [Given("the org lists {host}:{port}, pinned to {pins}")]
    public async Task TheOrgListsAt(string host, int port, string pins)
    {
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Store(new InternalDestination
        {
            Id = Guid.NewGuid(), OrgId = _org, Host = host, Port = port, Addresses = [.. pins.Split(',')], AllowedBy = _speaker,
            AllowedAt = DateTimeOffset.UtcNow,
        });
        await session.SaveChangesAsync();
    }

    [Given("the org's entries are removed")]
    public async Task TheOrgsEntriesAreRemoved()
    {
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.DeleteWhere<InternalDestination>(d => d.OrgId == _org);
        await session.SaveChangesAsync();
    }

    [Given("the speaker's Home Assistant, as recorded and listed for: {situation}")]
    public async Task TheConnectionOf(string situation)
    {
        (_url, _header) = ("api/states", null);
        switch (situation)
        {
            case "this server's own machine, listed by hand":
                await TheSpeakersHomeAssistantIsAt("http://192.168.1.20:8123");
                await TheOrgListsAt("192.168.1.20", 8123, "192.168.1.20");
                return;
            case "a name listed by hand at loopback, which it answers":
                await TheSpeakersHomeAssistantIsAt("http://ha.lan:8123");
                await TheOrgListsAt("ha.lan", 8123, "127.0.0.1");
                F.Ha.Resolver.Answer("ha.lan", "127.0.0.1");
                return;
            case "an https address on the network that the org does not list":
                await TheSpeakersHomeAssistantIsAt("https://192.168.1.41:8123");
                return;
        }

        // The rest: the address the org lists, asked for in another way.
        await TheSpeakersHomeAssistantIsAt(Lan);
        await TheOrgListsAt("192.168.1.40", 8123, "192.168.1.40");
        (string Url, string? Header) row = situation switch
        {
            "another port of the listed address" => ("http://192.168.1.40:8124/api/states", null),
            "another address on the network" => ("http://192.168.1.41:8123/api/states", null),
            "https to the address recorded as http" => ("https://192.168.1.40:8123/api/states", null),
            "a user in the address" => ("http://user@192.168.1.40:8123/api/states", null),
            // 040 is octal: 192.168.1.32.
            "an octal spelling that names another address" => ("http://192.168.1.040:8123/api/states", null),
            "the address as an IPv4-mapped IPv6 literal" => ("http://[::ffff:192.168.1.40]:8123/api/states", null),
            "a trailing-dot spelling of another address" => ("http://192.168.1.41.:8123/api/states", null),
            "the tool's own Authorization header" => ("api/states", "authorization"),
            "the tool's own Host header" => ("api/states", "host"),
            "the tool's own Proxy-Authorization header" => ("api/states", "proxy-authorization"),
            _ => throw new ArgumentOutOfRangeException(nameof(situation), situation, "no such situation"),
        };
        (_url, _header) = row;
    }

    [Given("the service answers with {answer}")]
    public void TheServiceAnswersWith(string answer)
    {
        switch (answer)
        {
            case "exactly 5 MB": F.Ha.Answer("/api/states", 200, new byte[ConnectionAccess.MaxResponseBytes]); break;
            case "5 MB and a byte": F.Ha.Answer("/api/states", 200, new byte[ConnectionAccess.MaxResponseBytes + 1]); break;
            case "a body with no end": F.Ha.Endless("/api/states"); break;
            default: throw new ArgumentOutOfRangeException(nameof(answer), answer, "no such answer");
        }
    }

    [Given("two members of the org have a Home Assistant each, at addresses the org lists")]
    public async Task TwoMembersHaveAHomeAssistantEach()
    {
        await SaveAsync(_speaker, Lan, Token);
        await SaveAsync(_otherMember, "http://192.168.1.43:8123", OtherToken);
        await TheOrgListsAt("192.168.1.40", 8123, "192.168.1.40");
        await TheOrgListsAt("192.168.1.43", 8123, "192.168.1.43");
        F.Ha.Answer("/api/states", 200, "[]");
    }

    [Given("the speaker's connection: {situation}")]
    public async Task TheSpeakersConnectionIs(string situation)
    {
        if (situation == "the speaker has not connected one") return;
        await TheSpeakersHomeAssistantIsAt(Lan);
        await TheOrgListsAt("192.168.1.40", 8123, "192.168.1.40");
        // The account is bound into the sealed token, so a record edited behind the store's back no longer opens it.
        await using var session = F.Host.DocumentStore().LightweightSession();
        var record = await session.Query<Connection>().SingleAsync(c => c.Owner == _speaker);
        record.Account = "Someone else's home";
        session.Store(record);
        await session.SaveChangesAsync();
    }

    [When("a tool in the speaker's private chat sends a GET to {url}")]
    public Task TheToolSends(string url, int times = 1, string? header = null) =>
        TheCallIsReceived(Call("connection_tool", new { url, times, header }));

    [When("a tool in the speaker's private chat sends a GET to {url} and answers with what it read")]
    public Task TheToolSendsAndShowsTheAnswer(string url) => TheCallIsReceived(Call("connection_tool", new { url, body = true }));

    [When("the tool sends to it in: {turn}")]
    public Task TheToolSendsIn(string turn)
    {
        var job = Initiators.Job(Guid.NewGuid());
        var me = Initiators.Person(new PersonId(_speaker));
        (List<Guid> Audience, List<Initiator> By) row = turn switch
        {
            "the speaker's own message in their private chat" => ([_speaker], [me]),
            "the speaker's own job run in their private chat" => ([_speaker], [job]),
            "a chat the speaker shares with another person" => ([_speaker, _otherMember], [me]),
            "an agent's turn in the speaker's private chat" => ([_speaker], [new Initiator(InitiatorKind.Agent, "jules")]),
            "a job run whose audience is not the speaker alone" => ([_speaker, _otherMember], [job]),
            "a turn set going by the speaker and a job together" => ([_speaker], [me, job]),
            "another person's message, heard by the speaker alone" => ([_speaker], [Initiators.Person(new PersonId(_otherMember))]),
            _ => throw new ArgumentOutOfRangeException(nameof(turn), turn, "no such turn"),
        };
        return TheCallIsReceived(Call("connection_tool", new { url = "api/states" }, audience: row.Audience, initiatedBy: row.By));
    }

    [When("a tool sends in the private chat of {speaker}")]
    public Task TheToolSendsAs(string speaker)
    {
        var who = speaker == "the first member" ? _speaker : _otherMember;
        return TheCallIsReceived(Call("connection_tool", new { url = "api/states" }, speaker: who, audience: [who],
            initiatedBy: [Initiators.Person(new PersonId(who))]));
    }

    [When("the connection is asked for in a scope no tool call filled")]
    public Task TheConnectionIsAskedForOutsideAToolCall() =>
        WhenTracked("the connection is asked for in a scope no tool call filled", async () =>
        {
            await using var scope = F.Host.Services.CreateAsyncScope();
            _asked = await scope.ServiceProvider.GetRequiredService<IConnectionAccess>().ForSpeakerAsync("home_assistant", CancellationToken.None);
        });

    /// <summary>The call, for the chat's thread, which is made first if no step made it: a call for a thread that does not exist is not run.</summary>
    [When("the tool call is received")]
    public async Task TheCallIsReceived(ExecuteTool call)
    {
        await F.EnsureThreadAsync(_thread);
        await WhenReceived(call);
    }

    [Then("the tool answers {answer}")]
    public void TheToolAnswers(string answer) => ThenExactly("tool answers", Answers(), answer);

    [Then("the tool's answer is a {refused}")]
    public void TheToolAnswerIsA(string refused)
    {
        var answers = Answers().ToList();
        Claim(answers.Count == 1 && answers[0].StartsWith($"Succeeded: {refused}", StringComparison.Ordinal),
            $"expected one answer that is a {refused}, got {JsonSerializer.Serialize(answers)}");
    }

    /// <summary>The refusal's words: to connect again (again), that connecting again won't help (never), or nothing the row pins (-).</summary>
    [Then("the refusal says {says}")]
    public void TheRefusalSays(string says)
    {
        var (host, port) = (new Uri(_origin).Host, new Uri(_origin).Port);
        switch (says)
        {
            case "-": return;
            case "again": TheToolAnswers($"Succeeded: ConnectionNotAllowedException: {MayNotReach($"{host}:{port}")}"); return;
            case "never": TheToolAnswers($"Succeeded: ConnectionNotAllowedException: {host}:{port} is not an address Meshstead may reach from this server. Connecting Home Assistant again won't help."); return;
            default: throw new ArgumentOutOfRangeException(nameof(says), says, "no such sentence");
        }
    }

    [Then("the tool answers that it was reached: {reached}, or that it may be used only in the private chat")]
    public void TheToolAnswersReachedOrPrivateChatOnly(bool reached)
    {
        TheToolAnswers(reached ? "Succeeded: 200" : $"Failed: {PrivateChatOnly}");
        if (reached) ClaimEqual("requests the service saw", F.Ha.Requests.Count, 1);
        else ThenNone("requests the service saw", F.Ha.Requests.Select(Show));
    }

    [Then("the addresses dialled are exactly {dialled}")]
    public void TheDialledAddressesAre(params string[] dialled) => ThenExactly("addresses dialled", F.Ha.Dialled.Select(d => d.ToString()), dialled);

    [Then("nothing was dialled, and the service saw no request")]
    public void NothingWasDialled()
    {
        ThenNone("addresses dialled", F.Ha.Dialled.Select(d => d.ToString()));
        ThenNone("requests the service saw", F.Ha.Requests.Select(Show));
    }

    [Then("the service saw exactly {requests}")]
    public void TheServiceSawExactly(params string[] requests) => ThenExactly("requests the service saw", F.Ha.Requests.Select(Show), requests);

    [Then("no request the tool holds still carries the token")]
    public void NoRequestStillCarriesTheToken()
    {
        ThenNone("requests still carrying the token", F.Tools.Connection.LeftOnRequest.Where(header => header.Contains(Token, StringComparison.Ordinal)));
        Claim(!F.Tools.Connection.LeftOnRequest.IsEmpty, "the tool sent no request, so it proves nothing about one");
    }

    [Then("the token is held in no column of any table and no log entry")]
    public async Task TheTokenIsNowhereInTheInstall()
    {
        var scan = await F.EverywhereAsync(Token);
        ThenNone("places holding the token", scan.Places);
    }

    [Then("the service wrote far less than its ceiling")]
    public void TheServiceWroteLessThanItsCeiling() =>
        Claim(F.Ha.BytesServed < 32L * 1024 * 1024, $"the service wrote {F.Ha.BytesServed} bytes: the answer was read to its end");

    [Then("the ask was refused with {sentence}")]
    public void TheAskWasRefusedWith(string sentence)
    {
        ClaimEqual("refusal", _asked?.Refusal, sentence);
        Claim(_asked?.Http is null, "a client was handed out");
    }

    // ---------------------------------------------------------------- Mechanics

    private IEnumerable<string> Answers() =>
        LastAct.Session!.Sent.AllMessages().Concat(LastAct.Session.NoRoutes.AllMessages())
            .OfType<ToolExecuted>().Distinct().Select(a => $"{a.Outcome}: {a.Content}");

    private static string Show(HomeAssistant.FakeHa.Request r) => $"{r.Method} {r.Host}{r.Path} {r.Authorization}".TrimEnd();

    private ExecuteTool Call(string tool, object args, Guid? speaker = null, List<Guid>? audience = null, List<Initiator>? initiatedBy = null,
        List<string>? seen = null)
    {
        var who = speaker ?? _speaker;
        var turn = Guid.NewGuid();
        return new ExecuteTool(_thread, turn, 1, new ToolCall("c1", tool, JsonSerializer.Serialize(args)),
            new TurnContextWire(_org, _room, _thread, who, audience ?? [who], "jules", turn, initiatedBy ?? [Initiators.Person(new PersonId(who))]),
            F.Clock.GetUtcNow().AddMinutes(1), SeenUrls: seen);
    }

    private async Task SaveAsync(Guid member, string origin, string token)
    {
        Origin.TryParse(origin, out var o).ShouldBeTrue(origin);
        await using var scope = F.Host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ConnectionStore>().SaveAsync(new OrgId(_org), new PersonId(member), new HomeAssistantKind(), "Home",
            [o], token, null, null, CancellationToken.None);
    }
}
