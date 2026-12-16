using System.Runtime.Versioning;
using System.Text.Json;
using Alba;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Connections;
using Meshstead.Orgs;
using Meshstead.Web.Connections;
using Meshstead.Web.Tests.Leak;
using Meshstead.Web.Tests.Specs;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine;

namespace Meshstead.Web.Tests.Connections;

/// <summary>
/// The caller's Git connections, through the real endpoints and the real store (credential-brokered Git, Task 2): the list's
/// card and its connected state, a connect the provider checks before anything is stored, replacement and removal, whose record
/// each route answers, and that a lost same-kind race is a 409, never a last write. One connection and one blob stand after
/// every path that stores, and the token is in no response, table, envelope, log or span: only in the sealed blob, which opens
/// for the connection it was sealed for. GitHub's API is the fixture's scripted arm of the connection transport: no real GitHub
/// traffic. The tokens are made up and shaped like no well-known key.
/// </summary>
[BobcatFeature("A person's Git connections")]
[UnsupportedOSPlatform("windows")]
public class GitConnectionSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    /// <summary>A made-up token, shaped like no well-known key.</summary>
    private const string Token = "ztk-PLAIN-git-task2-7Qf2Lm9XaB4cD8eG1hJ5";

    /// <summary>Another made-up token.</summary>
    private const string SecondToken = "ztk-PLAIN-git-task2-Zy9Xw8Vu7Ts6Rq5Po4Nm";

    private const string Login = "jeffcj";
    private const string Kind = "github";
    private const string ConnectUrl = $"/api/me/git/connections/{Kind}";
    private const string Race = "Another connection of this kind was saved for this person at the same moment.";

    private static readonly string UnconnectedCard =
        "[{\"id\":null,\"kind\":\"github\",\"displayName\":\"GitHub\",\"secretLabel\":\"Personal access token\"," +
        "\"secretHelp\":\"In GitHub, open Settings, then Developer settings, then Personal access tokens, then Fine-grained tokens, and choose Generate new token. Give it only the repositories the agent needs, with Contents and Pull requests (Read and write), Actions and Commit statuses (Read), and Issues (Read and write) if wanted. A token that can push can also merge. A fine-grained token can't call GitHub's Checks API, so gh pr checks may fail where gh run works. A classic token with repo works too, but reaches every repository you can.\"," +
        "\"helpUrl\":\"https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens\"," +
        "\"account\":null,\"connectedAt\":null}]";

    private Family _people = null!;
    private IAlbaHost? _keyless;
    private string _keylessConnectionString = "";
    private string _keylessDataDir = "";
    private string _keylessDatabase = "";
    private Guid _keylessPerson;
    private SpanRecorder.Recording? _recording;
    private Exception? _refusal;
    private int? _status;
    private string? _body;
    private int _firstStatus;
    private string? _firstBody;
    private int _secondStatus;
    private string? _secondBody;
    private string? _firstContentType;
    private (Connection Connection, SecretBlob Blob) _firstPair;
    private (Connection Connection, SecretBlob Blob) _secondPair;

    // ---------------------------------------------------------------- Who may ask

    /// <summary>Every route answers 401 to nobody signed in: the fallback policy holds before any of them reads anything.</summary>
    [BobcatTheory]
    [BobcatExamples("""
        | asking   | route                            |
        | the list | /api/me/git/connections          |
        | a connect| /api/me/git/connections/github   |
        | a removal| /api/me/git/connections/{random} |
        """)]
    public async Task a_git_connections_route_answers_401_to_nobody_signed_in(string asking, string route)
    {
        // Given a person in an org
        await AFamily();

        // When nobody signed in asks for the route
        await NobodySignedInAsks(asking, route);

        // Then the answer is 401
        TheAnswerIs(401);
    }

    // ---------------------------------------------------------------- The list

    /// <summary>
    /// The list answers one card per registered Git provider, with the provider's server-rendered text, and the connected state
    /// (id, account, when) only where a connection exists. Unconnected, the GitHub card holds no id, no account and no time.
    /// </summary>
    [BobcatSpec]
    public async Task the_list_shows_every_git_providers_card_and_the_connected_state_where_one_exists()
    {
        // Given a person in an org with no connections
        await AFamily();
        await TheInstallHoldsConnectionsAndBlobs(0, 0);

        // When the person asks for their Git connections
        await ThePersonAsksForTheirGitConnections();

        // Then the answer is exactly one GitHub card, connected nowhere yet
        TheAnswerIs(200);
        TheBodyIs(UnconnectedCard);
    }

    /// <summary>
    /// After a successful connect, the list shows that connection's own state: the card holds the stored connection's id, the
    /// account the provider named, and the stored connected time - exactly what the record holds, nothing invented by the list.
    /// </summary>
    [BobcatSpec]
    public async Task the_list_after_a_successful_connect_shows_the_connected_id_account_and_time()
    {
        // Given a person whose GitHub connection the provider accepted
        await AFamily();
        GitHubAnswers(200, """{"login": "jeffcj"}""");
        await ThePersonConnectsGitHubWith(Token, 200);
        var stored = (await TheMembersConnectionAndBlob()).Connection;

        // When the person asks for their Git connections
        await ThePersonAsksForTheirGitConnections();

        // Then the card holds the stored id, the account and the stored time, and no token
        TheAnswerIs(200);
        TheListShowsTheConnectedCard(stored.Id, stored.ConnectedAt);
    }

    // ---------------------------------------------------------------- Connecting

    /// <summary>
    /// A valid token is checked against the provider before anything is stored: the check asks exactly who the token belongs to,
    /// the connection and its sealed blob are stored under the caller, and the token is in no column, envelope, log or span -
    /// the response does not hold it and the secret opens, from the stored record, to the token given.
    /// </summary>
    [BobcatSpec]
    public async Task a_valid_token_connects_and_the_token_is_nowhere_but_the_sealed_blob()
    {
        // Given a person in an org, whose GitHub answers the token's account, while spans are recorded
        await AFamily();
        GitHubAnswers(200, """{"login": "jeffcj"}""");
        TheSpansAreRecorded();

        // When the person connects GitHub with the token
        await ThePersonConnectsGitHubWith(Token, 200);

        // Then the connection is accepted under the account the provider named
        TheAnswerIs(200);
        TheConnectShowsTheConnectedCard();
        // And the check asked the provider exactly who the token belongs to, carrying the token as a bearer and nowhere else
        TheProviderWasAskedExactly($"GET api.github.com /user Bearer {Token}");
        // And the token's printed form is never the secret
        TheInputsPrintedFormIs();
        // And one connection and one blob stand, recorded under the caller, the kind and all three catalog origins
        await OneConnectionAndOneBlobStandUnderTheCaller();
        await TheMembersSecretOpensTo(Token);
        // And the token is in no table, envelope, log or span of the install
        await TheTokenIsNowhereInTheInstall(Token);
    }

    /// <summary>
    /// The commit identity the provider's answer gave is kept on the connection, where a command's Git will read it, and stands in
    /// neither the connect's answer nor the list: it is for commits, not for the page.
    /// </summary>
    [BobcatSpec]
    public async Task a_connect_keeps_the_accounts_commit_identity_and_never_answers_it()
    {
        // Given a person in an org, whose GitHub answers the token's account and its number
        await AFamily();
        GitHubAnswers(200, """{"login": "jeffcj", "id": 583231}""");

        // When the person connects GitHub with the token, and asks for their Git connections
        await ThePersonConnectsGitHubWith(Token, 200);
        TheAnswerNamesNoIdentity();
        await ThePersonAsksForTheirGitConnections();

        // Then the list names no identity either
        TheAnswerNamesNoIdentity();
        // And the connection holds the name and the email, and its secret still opens
        await TheConnectionHoldsTheIdentity("jeffcj", "583231+jeffcj@users.noreply.github.com");
        await OneConnectionAndOneBlobStandUnderTheCaller();
        await TheMembersSecretOpensTo(Token);
    }

    /// <summary>
    /// What a kind's check answers is not trusted to be a commit identity: the store refuses one that is not, before anything is sealed
    /// or stored. The control row is an identity it takes.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | identity                 | refused |
        | usable                   | no      |
        | a name with a line break | yes     |
        | an email with a bracket  | yes     |
        """)]
    public async Task a_commit_identity_that_cannot_be_used_is_never_stored(string identity, string refused)
    {
        // Given a person in an org
        await AFamily();

        // When a replacement is built with the row's identity
        await AReplacementIsBuiltWithTheIdentity(identity);

        // Then it is refused, or built for the control, and nothing stands
        TheIdentityWasRefused(refused == "yes");
        await TheInstallHoldsConnectionsAndBlobs(0, 0);
    }

    /// <summary>
    /// Each row is a way the provider answers the candidate: accepted, refused, another status, or no answer at all. A refused
    /// or unusable candidate is a 400 with the provider's fixed sentence, nothing is stored, and the refusal never names the
    /// token or anything the provider sent. The control row is a token the provider accepts.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | the                    | answers |
        | accepts the token      | 200     |
        | refuses the token      | 400     |
        | answers another status | 400     |
        | has no address at all  | 400     |
        """)]
    public async Task a_candidate_the_provider_refuses_or_cannot_answer_is_a_fixed_400_and_nothing_is_stored(string the, int answers)
    {
        // Given a person in an org, whose GitHub answers the candidate as the row says
        await AFamily();
        switch (the)
        {
            case "accepts the token": GitHubAnswers(200, """{"login": "jeffcj"}"""); break;
            case "refuses the token": GitHubAnswers(401, """{"message": "Bad credentials"}"""); break;
            case "answers another status": GitHubAnswers(500, """{"message": "This is not a sentence to show anyone."}"""); break;
            case "has no address at all": GitHubHasNoAddress(); break;
            default: throw new ArgumentOutOfRangeException(nameof(the), the, "no such provider");
        }

        // When the person connects GitHub with the token
        await ThePersonConnectsGitHubWith(Token, answers);

        // Then the answer is the row's, with the provider's fixed sentence or the connected card, and nothing stored on a refusal
        TheAnswerIs(answers);
        if (answers == 200)
        {
            TheConnectShowsTheConnectedCard();
            await OneConnectionAndOneBlobStandUnderTheCaller();
        }
        else
        {
            TheRefusalNamesNothingOfWhatTheProviderSent();
            await TheInstallHoldsConnectionsAndBlobs(0, 0);
        }
    }

    /// <summary>A body without a token is refused before the provider is asked: a fixed 400, nothing stored, and the provider never sees a request.</summary>
    [BobcatSpec]
    public async Task a_connect_without_a_token_is_refused_before_the_provider_is_asked()
    {
        // Given a person in an org, whose GitHub answers everything
        await AFamily();
        GitHubAnswers(200, """{"login": "jeffcj"}""");

        // When the person connects GitHub with no token
        await ThePersonConnectsGitHubWith("", 400);

        // Then the answer is a fixed 400, nothing is stored, and the provider was never asked
        TheRefusalIsA(400, "A token is required.");
        await TheInstallHoldsConnectionsAndBlobs(0, 0);
        TheProviderWasNeverAsked();
    }

    /// <summary>Connecting again replaces the first: one connection, the new secret opens, and the first connection id and blob are gone.</summary>
    [BobcatSpec]
    public async Task connecting_again_replaces_the_connection_and_deletes_its_old_blob()
    {
        // Given a person who has connected GitHub with one token
        await AFamily();
        GitHubAnswers(200, """{"login": "jeffcj"}""");
        await ThePersonConnectsGitHubWith(Token, 200);
        await OneConnectionAndOneBlobStandUnderTheCaller();
        var first = await TheMembersConnectionAndBlob();

        // When the person connects GitHub again, with another token
        _firstPair = first;
        await ThePersonConnectsGitHubWith(SecondToken, 200);

        // Then one connection stands with the new secret, and the first connection id and blob are gone
        await OneConnectionAndOneBlobStandUnderTheCaller();
        await TheMembersSecretOpensTo(SecondToken);
        _secondPair = await TheMembersConnectionAndBlob();
        TheFirstPairWasReplaced();
    }

    // ---------------------------------------------------------------- Removing

    /// <summary>Removing deletes the connection and its blob, answers an empty 204, and the provider can be connected again.</summary>
    [BobcatSpec]
    public async Task a_connection_is_removed_with_nothing_left_and_can_be_connected_again()
    {
        // Given a person who has connected GitHub
        await AFamily();
        GitHubAnswers(200, """{"login": "jeffcj"}""");
        await ThePersonConnectsGitHubWith(Token, 200);
        var id = (await TheMembersConnectionAndBlob()).Connection.Id;

        // When the person removes it
        await ThePersonRemovesTheConnection(id);

        // Then the answer is an empty 204, nothing stands, and connecting again is accepted
        TheAnswerIs(204);
        TheBodyIs("");
        await TheInstallHoldsConnectionsAndBlobs(0, 0);
        GitHubAnswers(200, """{"login": "jeffcj"}""");
        await ThePersonConnectsGitHubWith(SecondToken, 200);
        await OneConnectionAndOneBlobStandUnderTheCaller();
    }

    /// <summary>
    /// Each row asks for a record the caller does not own: another member's connection, an id that names nothing, a kind that is
    /// registered but not a Git provider, or a kind that does not exist. Every ask is answered the same fixed 404, and the
    /// member's own connection and its blob are untouched.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | asking                             | asWho  | withWhat  | route                                  |
        | another member's connection        | amanda | a removal | /api/me/git/connections/{owned}        |
        | an id that names nothing           | jeff   | a removal | /api/me/git/connections/{random}       |
        | a kind that is not a Git provider  | jeff   | a connect | /api/me/git/connections/home_assistant |
        | a kind that does not exist         | jeff   | a connect | /api/me/git/connections/nosuch         |
        """)]
    public async Task a_record_the_caller_does_not_own_is_the_same_fixed_404(string asking, string asWho, string withWhat, string route)
    {
        // Given a person who has connected GitHub, and another member of the org
        await AFamily();
        GitHubAnswers(200, """{"login": "jeffcj"}""");
        await ThePersonConnectsGitHubWith(Token, 200);
        var owned = (await TheMembersConnectionAndBlob()).Connection.Id;

        // When the row's asker asks for the row's route
        await TheAskerAsksFor(asWho, asking, withWhat, TheUrlFor(route, owned));

        // Then the ask is answered the same fixed 404, and the owned connection and its blob are untouched
        TheRefusalIsA(404, "Not Found");
        await OneConnectionAndOneBlobStandUnderTheCaller();
        await TheMembersSecretOpensTo(Token);
    }

    // ---------------------------------------------------------------- The store's builder

    /// <summary>Without a secrets key there is nothing to seal under: the store's replacement builder refuses, and nothing is stored.</summary>
    [BobcatSpec]
    public async Task with_no_secrets_key_a_connection_cannot_be_built_and_nothing_is_stored()
    {
        // Given a person in an org, whose GitHub answers, and a store whose secrets key is not present
        await AFamily();
        GitHubAnswers(200, """{"login": "jeffcj"}""");

        // When a replacement is built with that store
        await AReplacementIsBuiltWithNoKey();

        // Then the build refused with the store's fixed sentence, and nothing stands
        TheBuildWasRefusedWithNoKey();
        await TheInstallHoldsConnectionsAndBlobs(0, 0);
    }

    // ---------------------------------------------------------------- No usable key on the install

    /// <summary>
    /// On an install whose secrets key is not usable, connecting answers one fixed 503 before any provider request (the
    /// candidate PAT is never sent anywhere) and before anything is written.
    /// </summary>
    [BobcatSpec]
    public async Task with_no_secrets_key_put_answers_503_before_the_provider_is_asked()
    {
        // Given a person in an org, whose GitHub answers, on an install whose secrets key is not usable
        GitHubAnswers(200, """{"login": "jeffcj"}""");
        await TheKeylessInstallIsUp();

        // When the person connects GitHub
        await ThePersonConnectsGitHubOnTheKeylessInstall();

        // Then the answer is the fixed 503, the provider was never asked, and the install holds nothing
        TheRefusalIsA(503, "Meshstead has no secrets key, so no connection can be stored. An administrator must add one and restart the server.");
        TheProviderWasNeverAsked();
        await TheKeylessInstallHoldsConnectionsAndBlobs(0, 0);
    }

    // ---------------------------------------------------------------- The race

    /// <summary>
    /// Two connects of one kind at the same moment: the one whose insert is in flight when the other's arrives commits, and the
    /// other is answered 409 with the fixed race sentence, never a token; one connection and one blob stand, and the secret opens
    /// to the winner's token.
    /// </summary>
    [BobcatSpec]
    public async Task of_two_connects_of_one_kind_at_the_same_moment_the_later_commit_is_answered_409()
    {
        // Given a person in an org, whose GitHub answers both tokens, and a first connect held just before it commits
        await AFamily();
        GitHubAnswers(200, """{"login": "jeffcj"}""");
        var held = F.CommitFailure.HoldNextCommit(pending => pending.AllChangedFor<Connection>().Any());

        // When a second connect of the same kind commits while the first is held, and then the first goes on
        await WhenTracked("the person connects GitHub twice at the same moment", async () =>
        {
            var one = Task.Run(() => ConnectAsync(Token, 409));
            await held.Reached;
            var second = await ConnectAsync(SecondToken, 200);
            _secondStatus = second.status;
            _secondBody = second.body;
            held.Release();
            var first = await one;
            _firstStatus = first.status;
            _firstBody = first.body;
            _firstContentType = first.contentType;
        });

        // Then the held one was answered 409 with the fixed race sentence, never a token, and the contender accepted
        TheHeldCommitWasAnswered409();
        // And one connection and one blob stand, and the secret opens to the winner's token
        await OneConnectionAndOneBlobStandUnderTheCaller();
        await TheMembersSecretOpensTo(SecondToken);
    }

    // ================================================================ Steps

    [Given("a family: an org with Jeff, Amanda and Gus")]
    public async Task AFamily()
    {
        _people = await F.FamilyAsync();
        await F.EnablePluginsAsync(_people.Jeff, "github");
    }

    [Given("GitHub answers the candidate check with {status} and {body}")]
    public void GitHubAnswers(int status, string body) => F.GitHubApi.Answer("/user", status, body);

    [Given("GitHub has no address at all")]
    public void GitHubHasNoAddress() => F.GitHubApi.Offline = true;

    [Given("spans are recorded")]
    public void TheSpansAreRecorded() => _recording = F.Spans.Record();

    [When("nobody signed in asks for {asking}: {route}")]
    public async Task NobodySignedInAsks(string asking, string route)
    {
        // No tracked session: a refused request sets nothing going, and the rule is the middleware's answer, not cascaded work.
        // The scenario states the answer it expects, as WhenRequested does: any other status fails the step itself.
        var url = route.Replace("{random}", Guid.NewGuid().ToString());
        var result = asking switch
        {
            "the list" => await F.Host.Scenario(s => { s.Get.Url(url); s.StatusCodeShouldBe(401); }),
            "a connect" => await F.Host.Scenario(s => { s.Put.Json(new { secret = Token }).ToUrl(url); s.StatusCodeShouldBe(401); }),
            "a removal" => await F.Host.Scenario(s => { s.Delete.Url(url); s.StatusCodeShouldBe(401); }),
            _ => throw new ArgumentOutOfRangeException(nameof(asking), asking, "no such ask"),
        };
        _status = (int)result.Context.Response.StatusCode;
    }

    [When("the person asks for their Git connections")]
    public Task ThePersonAsksForTheirGitConnections() =>
        ReadTheAnswer(WhenRequested("the person asks for their Git connections", _people.Jeff, s => s.Get.Url("/api/me/git/connections"), answers: 200));

    [When("the person connects GitHub with {token}, answered {answers}")]
    public Task ThePersonConnectsGitHubWith(string token, int answers) =>
        ReadTheAnswer(WhenRequested("the person connects GitHub", _people.Jeff, s => s.Put.Json(new { secret = token }).ToUrl(ConnectUrl), answers));

    [When("the person removes the connection")]
    public Task ThePersonRemovesTheConnection(Guid id) =>
        ReadTheAnswer(WhenRequested("the person removes the connection", _people.Jeff, s => s.Delete.Url($"/api/me/git/connections/{id}"), answers: 204));

    [When("{asWho} asks for {asking} with {withWhat}: {url}")]
    public Task TheAskerAsksFor(string asWho, string asking, string withWhat, string url) =>
        ReadTheAnswer(WhenRequested($"{asWho} asks for {asking}", asWho == "amanda" ? _people.Amanda : _people.Jeff, s =>
        {
            if (withWhat == "a connect") s.Put.Json(new { secret = Token }).ToUrl(url);
            else s.Delete.Url(url);
        }, answers: 404));

    [When("a replacement is built with no key")]
    public Task AReplacementIsBuiltWithNoKey() =>
        WhenTracked("a replacement is built with no key", async () =>
        {
            try
            {
                var store = new ConnectionStore(F.Host.DocumentStore(), TestKeys.None());
                _ = store.Replacement(await TheOrgAsync(), new PersonId(_people.Jeff), new Meshstead.Plugins.GitHub.GitHubKind(), Login, [], Token, null, null, null);
            }
            catch (Exception e)
            {
                _refusal = e;
            }
        });

    [When("a replacement is built with an identity that is {identity}")]
    public Task AReplacementIsBuiltWithTheIdentity(string identity) =>
        WhenTracked("a replacement is built with an identity", async () =>
        {
            var (name, email) = identity switch
            {
                "usable" => ("octocat", "1+octocat@users.noreply.github.com"),
                "a name with a line break" => ("octo\ncat", "1+octocat@users.noreply.github.com"),
                "an email with a bracket" => ("octocat", "1+octocat@users.noreply.github.com>"),
                _ => throw new ArgumentOutOfRangeException(nameof(identity), identity, "no such identity"),
            };
            var org = await TheOrgAsync();
            try
            {
                _ = new ConnectionStore(F.Host.DocumentStore(), TestKeys.Present())
                    .Replacement(org, new PersonId(_people.Jeff), new Meshstead.Plugins.GitHub.GitHubKind(), Login, [], Token, name, email, null);
            }
            catch (Exception e)
            {
                _refusal = e;
            }
        });

    [Then("the identity was refused: {refused}")]
    public void TheIdentityWasRefused(bool refused) =>
        ClaimEqual("the refusal", _refusal?.GetType().Name, refused ? nameof(ArgumentException) : null);

    [Then("the answer names no identity")]
    public void TheAnswerNamesNoIdentity()
    {
        Claim(_body is not null, "no answer to read");
        Claim(_body is null || !_body.Contains("noreply", StringComparison.Ordinal), "the answer names the commit email");
        Claim(_body is null || !_body.Contains("583231", StringComparison.Ordinal), "the answer names the account's number");
        Claim(_body is null || !_body.Contains("\"commit", StringComparison.OrdinalIgnoreCase), "the answer has a commit member");
    }

    [Then("the connection holds the commit name {name} and email {email}")]
    public async Task TheConnectionHoldsTheIdentity(string name, string email)
    {
        var connection = (await RowsAsync<Connection>(c => c.Owner == _people.Jeff)).ShouldHaveSingleItem();
        ClaimEqual("the commit name", connection.CommitName, name);
        ClaimEqual("the commit email", connection.CommitEmail, email);
    }

    [Given("an install whose secrets key is not usable")]
    public async Task TheKeylessInstallIsUp()
    {
        // A whole second host on a database of its own, with an empty key folder: the key is read when the host starts, and the
        // route's check is the host's own SecretKey. (Mirrors CallerMiddlewareTests' private-host recipe.)
        _keylessDatabase = "meshstead_keyless_" + Guid.NewGuid().ToString("N")[..12];
        _keylessConnectionString = new NpgsqlConnectionStringBuilder(F.ConnectionString) { Database = _keylessDatabase }.ConnectionString;
        _keylessDataDir = Directory.CreateTempSubdirectory("meshstead-keyless-").FullName;
        var keyDir = Path.Combine(Path.GetTempPath(), "meshstead-no-key-" + Guid.NewGuid().ToString("N"));
        await AdminAsync($"CREATE DATABASE {_keylessDatabase}");
        _keyless = await AlbaHost.For<Program>(x =>
        {
            x.UseSetting("ConnectionStrings:Meshstead", _keylessConnectionString);
            x.UseSetting("Meshstead:DataDir", _keylessDataDir);
            x.UseSetting("Meshstead:Secrets:KeyDir", keyDir);
            x.UseSetting("Meshstead:PublicUrl", "https://meshstead.test");
            x.UseSetting("Meshstead:SetupToken", MeshsteadFixture.SetupToken);
            x.ConfigureServices(services =>
            {
                services.DisableAllExternalWolverineTransports();
                services.RunWolverineInSoloMode();
                // The same scripted GitHub arm the fixture serves the shared host: the refusal must come before any request, and
                // a regression that asks would be recorded here, never sent anywhere real.
                services.AddSingleton<Meshstead.Connections.IConnectionTransport>(F.GitHubApi);
                services.AddAuthentication(o =>
                    {
                        o.DefaultScheme = TestAuthHandler.SchemeName;
                        o.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                        o.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    })
                    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            });
        });
        var setup = await _keyless.Scenario(s =>
        {
            s.Post.Json(new { token = MeshsteadFixture.SetupToken, orgName = "Keyless", adminDisplayName = "Jeff" }).ToUrl("/api/setup");
            s.StatusCodeShouldBe(201);
        });
        _keylessPerson = (await setup.ReadAsJsonAsync<SetupResult>())!.PersonId;
    }

    [When("the person connects GitHub on the keyless install")]
    public Task ThePersonConnectsGitHubOnTheKeylessInstall() =>
        WhenTracked("the person connects GitHub on the keyless install", async () =>
        {
            var result = await _keyless!.Scenario(s =>
            {
                s.AsPerson(_keylessPerson);
                s.Put.Json(new { secret = Token }).ToUrl(ConnectUrl);
                s.StatusCodeShouldBe(503);
            });
            _status = (int)result.Context.Response.StatusCode;
            _body = await result.ReadAsTextAsync();
        });

    [Then("the answer is {status}")]
    public void TheAnswerIs(int status) => ClaimEqual("the answer", _status, status);

    [Then("the body is exactly {expected}")]
    public void TheBodyIs(string expected) => ClaimEqual("the body", _body, expected);

    [Then("the list shows the connected card: id {id}, the account and the stored time {connectedAt}")]
    public void TheListShowsTheConnectedCard(Guid id, DateTimeOffset connectedAt)
    {
        Claim(_body is not null, "no list answer to read");
        if (_body is null) return;
        using var list = JsonDocument.Parse(_body);
        var card = list.RootElement[0];
        ClaimEqual("id", card.GetProperty("id").GetString(), id.ToString());
        ClaimEqual("account", card.GetProperty("account").GetString(), Login);
        ClaimEqual("connectedAt", card.GetProperty("connectedAt").GetDateTimeOffset(), connectedAt);
        Claim(!_body.Contains(Token, StringComparison.Ordinal), "the list names the token");
    }

    [Then("the connect shows the connected GitHub card")]
    public void TheConnectShowsTheConnectedCard()
    {
        Claim(_body is not null, "no connect answer to read");
        if (_body is null) return;
        using var card = JsonDocument.Parse(_body);
        var root = card.RootElement;
        ClaimEqual("kind", root.GetProperty("kind").GetString(), Kind);
        ClaimEqual("displayName", root.GetProperty("displayName").GetString(), "GitHub");
        ClaimEqual("account", root.GetProperty("account").GetString(), Login);
        Claim(root.GetProperty("id").ValueKind == JsonValueKind.String && root.GetProperty("id").GetGuid() != Guid.Empty, "the card holds no connection id");
        Claim(root.GetProperty("connectedAt").ValueKind == JsonValueKind.String, "the card holds no connected time");
        Claim(!_body.Contains(Token, StringComparison.Ordinal) && !_body.Contains(SecondToken, StringComparison.Ordinal), "the connect answer names a token");
    }

    [Then("the refusal is {status} titled {title}")]
    public void TheRefusalIsA(int status, string title)
    {
        ClaimEqual("the answer", _status, status);
        Claim(_body is not null, "no refusal body to read");
        if (_body is null) return;
        using var problem = JsonDocument.Parse(_body);
        ClaimEqual("the refusal's status", problem.RootElement.GetProperty("status").GetInt32(), status);
        ClaimEqual("the refusal's title", problem.RootElement.GetProperty("title").GetString(), title);
    }

    [Then("the refusal names nothing of what the provider sent, and no token")]
    public void TheRefusalNamesNothingOfWhatTheProviderSent()
    {
        TheRefusalIsA(400, _body switch
        {
            null => "",
            var b when b.Contains("couldn't be reached", StringComparison.Ordinal) => "GitHub couldn't be reached. Check that this server can reach github.com and try again.",
            var b when b.Contains("could not be used", StringComparison.Ordinal) => "GitHub's answer could not be used. Try again.",
            _ => "GitHub didn't accept that token. Make a new personal access token and try again.",
        });
        Claim(_body is not null && !_body.Contains(Token, StringComparison.Ordinal), "the refusal names the token");
        Claim(_body is null || !_body.Contains("sentence", StringComparison.Ordinal), "the refusal names what the provider sent");
    }

    [Then("the provider was asked exactly {request}")]
    public void TheProviderWasAskedExactly(string request) =>
        ThenExactly("requests to the provider", TheProviderWasAsked(), request);

    [Then("the provider was never asked")]
    public void TheProviderWasNeverAsked() =>
        ThenNone("requests to the provider", TheProviderWasAsked());

    [Then("the input's printed form is the type's name, never the secret")]
    public void TheInputsPrintedFormIs() =>
        ClaimEqual("the input's printed form", new GitConnectionInput(Token).ToString(), nameof(GitConnectionInput));

    [Then("the install holds {count} connection(s) and {blobs} blob(s)")]
    public async Task TheInstallHoldsConnectionsAndBlobs(int count, int blobs)
    {
        ClaimEqual("connections", (await RowsAsync<Connection>()).Count, count);
        ClaimEqual("blobs", (await RowsAsync<SecretBlob>()).Count, blobs);
    }

    [Then("one connection and one blob stand, under the caller, the kind and all three catalog origins")]
    public async Task OneConnectionAndOneBlobStandUnderTheCaller()
    {
        var connections = await RowsAsync<Connection>(c => c.Owner == _people.Jeff);
        ClaimEqual("the caller's connections", connections.Count, 1);
        if (connections.Count != 1) return;
        var connection = connections[0];
        ClaimEqual("org", connection.OrgId, (await TheOrgAsync()).Value);
        ClaimEqual("kind", connection.Kind, Kind);
        ClaimEqual("account", connection.Account, Login);
        ThenExactly("origins", connection.Origins, "https://api.github.com:443", "https://github.com:443", "https://uploads.github.com:443");
        ClaimEqual("blobs", (await RowsAsync<SecretBlob>()).Count, 1);
    }

    [Then("the member's secret opens to {token}")]
    public async Task TheMembersSecretOpensTo(string token)
    {
        var connection = (await RowsAsync<Connection>(c => c.Owner == _people.Jeff)).ShouldHaveSingleItem();
        var secret = await UsingStoreAsync(s => s.SecretOfAsync(connection, CancellationToken.None));
        ClaimEqual("the opened secret", secret, token);
    }

    [Then("the token {token} is nowhere in the install")]
    public async Task TheTokenIsNowhereInTheInstall(string token)
    {
        Claim(_recording is not null, "no span recording, so the span scan proves nothing");
        var scan = await F.EverywhereAsync(token, _recording);
        Claim(_recording!.Spans.Count > 0, "no span was seen, so the span scan proves nothing");
        ThenNone("places holding the token", scan.Places);
    }

    [Then("the keyless install holds {count} connection(s) and {blobs} blob(s)")]
    public async Task TheKeylessInstallHoldsConnectionsAndBlobs(int count, int blobs)
    {
        await using var q = _keyless!.DocumentStore().QuerySession();
        ClaimEqual("connections", await q.Query<Connection>().CountAsync(), count);
        ClaimEqual("blobs", await q.Query<SecretBlob>().CountAsync(), blobs);
    }

    /// <summary>Disposes the keyless host and drops its database; xUnit calls the most derived <see cref="IAsyncLifetime.DisposeAsync"/>.</summary>
    public new async ValueTask DisposeAsync()
    {
        if (_keyless is null) return;
        await _keyless.DisposeAsync();
        // Only this database's pool: the shared host's are left alone. FORCE ends any session still open on it.
        using (var pooled = new NpgsqlConnection(_keylessConnectionString)) NpgsqlConnection.ClearPool(pooled);
        await AdminAsync($"DROP DATABASE IF EXISTS {_keylessDatabase} WITH (FORCE)");
        Directory.Delete(_keylessDataDir, recursive: true);
    }

    private async Task AdminAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(F.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    [Then("the first pair was replaced: the connection id and the blob are new")]
    public void TheFirstPairWasReplaced()
    {
        Claim(_secondPair.Connection.Id != _firstPair.Connection.Id, "the connection was not replaced");
        Claim(_secondPair.Blob.Id != _firstPair.Blob.Id, "the blob was not replaced");
    }

    [Then("the build was refused with the store's no-key sentence")]
    public void TheBuildWasRefusedWithNoKey()
    {
        Claim(_refusal is InvalidOperationException, $"expected an InvalidOperationException, got {_refusal?.GetType().Name ?? "no refusal"}");
        Claim(_refusal!.Message.Contains("no secrets key", StringComparison.Ordinal), "the refusal does not say why");
    }

    [Then("the held one was answered 409 with the fixed race sentence, never a token, and the contender accepted")]
    public void TheHeldCommitWasAnswered409()
    {
        ClaimEqual("the held connect's answer", _firstStatus, 409);
        ClaimEqual("the contender's answer", _secondStatus, 200);
        Claim(_firstBody is not null && _firstBody.Contains(Race, StringComparison.Ordinal),
            $"the 409 does not carry the race sentence: '{_firstBody}' ({_firstContentType})");
        Claim(_firstBody is null || (!_firstBody.Contains(Token, StringComparison.Ordinal) && !_firstBody.Contains(SecondToken, StringComparison.Ordinal)),
            "the 409 names a token");
    }

    // ---------------------------------------------------------------- Mechanics

    /// <summary>Reads the answered status and body after a <see cref="MeshsteadSpec.WhenRequested"/> act.</summary>
    private async Task ReadTheAnswer(Task act)
    {
        await act;
        _status = (int)Answered.ShouldNotBeNull().Context.Response.StatusCode;
        _body = await Answered.ReadAsTextAsync();
    }

    private async Task<OrgId> TheOrgAsync()
    {
        await using var q = F.Query();
        return new OrgId((await q.LoadAsync<Person>(_people.Jeff)).ShouldNotBeNull().OrgId);
    }

    private string TheUrlFor(string route, Guid owned) =>
        route.Replace("{owned}", owned.ToString()).Replace("{random}", Guid.NewGuid().ToString());

    private async Task<(Connection Connection, SecretBlob Blob)> TheMembersConnectionAndBlob()
    {
        var connection = (await RowsAsync<Connection>(c => c.Owner == _people.Jeff)).Single();
        var blob = (await RowsAsync<SecretBlob>(b => b.Id == connection.SecretBlobId)).Single();
        return (connection, blob);
    }

    private IReadOnlyList<string> TheProviderWasAsked() =>
        [.. F.GitHubApi.Requests.Select(r => $"{r.Method} {r.Host} {r.Path} {r.Authorization}")];

    // The answer each connect expects is stated in the scenario, as WhenRequested does: a lost race answered 409 is a step that
    // ran, not a failed one, and the default expectation would swallow the loss into the act's error.
    private async Task<(int status, string? body, string? contentType)> ConnectAsync(string token, int answers)
    {
        var result = await F.Host.Scenario(s =>
        {
            s.AsPerson(_people.Jeff);
            s.Put.Json(new { secret = token }).ToUrl(ConnectUrl);
            s.StatusCodeShouldBe(answers);
        });
        return ((int)result.Context.Response.StatusCode, await result.ReadAsTextAsync(), result.Context.Response.ContentType);
    }

    private async Task<T> UsingStoreAsync<T>(Func<ConnectionStore, Task<T>> use)
    {
        await using var scope = F.Host.Services.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<ConnectionStore>());
    }

    private async Task<List<T>> RowsAsync<T>(System.Linq.Expressions.Expression<Func<T, bool>>? where = null) where T : class
    {
        await using var q = F.Query();
        var query = q.Query<T>();
        return [.. await (where is null ? query : query.Where(where)).ToListAsync()];
    }
}
