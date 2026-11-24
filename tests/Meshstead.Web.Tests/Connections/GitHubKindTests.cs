using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Connections;
using Meshstead.Plugins.GitHub;

namespace Meshstead.Web.Tests.Connections;

/// <summary>
/// How a candidate GitHub connection is checked before anything is stored (credential-brokered Git, Task 1): the kind asks GitHub's API
/// who the token belongs to and keeps the answer as the account only when it is a login the broker's Basic username can carry unchanged.
/// The kind only ever sees an <see cref="HttpClient"/> bound to the catalog origin, so these give it one over a stand-in that answers as
/// the API would. The client is given no <c>BaseAddress</c>, as the core gives a catalog kind's checking client none: the kind must
/// name the API in full on the request itself. Plain theories, not specs: no endpoint or handler runs (docs/testing.md).
/// </summary>
public sealed class GitHubKindTests
{
    [Fact]
    public void the_kind_describes_github_and_its_git_transport()
    {
        // Given the kind, as the plugin registers it
        IGitConnectionKind kind = new GitHubKind();

        // Then it is GitHub's catalog kind: its API and Git hosts, a bearer check, and the Git descriptor the broker reads
        kind.Id.ShouldBe("github");
        kind.DisplayName.ShouldBe("GitHub");
        kind.SecretLabel.ShouldBe("Personal access token");
        kind.SecretHelp.ShouldBe("In GitHub, open Settings, then Developer settings, then Personal access tokens, then Fine-grained tokens, and choose Generate new token. Give it only the repositories the agent needs, with Contents and Pull requests (Read and write), Actions and Commit statuses (Read), and Issues (Read and write) if wanted. A token that can push can also merge. A fine-grained token can't call GitHub's Checks API, so gh pr checks may fail where gh run works. A classic token with repo works too, but reaches every repository you can.");
        kind.HelpUrl.ShouldBe("https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens");
        kind.Hosts.ShouldBe(["api.github.com", "github.com", "uploads.github.com"]);
        kind.AddressLabel.ShouldBeNull();
        kind.AddressHelp.ShouldBeNull();
        kind.Auth.ShouldBe(ConnectionAuth.Bearer);
        kind.GitHost.ShouldBe("github.com");
        kind.ApiHosts.ShouldBe(["api.github.com", "uploads.github.com"]);
        kind.HttpsRemotePrefix.ShouldBe("https://github.com/");
        kind.GitAuthentication.ShouldBe(GitConnectionAuth.BasicAccountPassword);
    }

    [Fact]
    public async Task a_good_token_names_the_account_it_belongs_to()
    {
        // Given GitHub's API, which answers the token's account for a token it accepts
        var github = new StandIn(_ => Json(HttpStatusCode.OK, """{"login": "jeffcj"}"""));

        // When the candidate is checked
        var check = await new GitHubKind().CheckAsync(github.Client, CancellationToken.None);

        // Then it is accepted under the login, after asking exactly who the token belongs to, as GitHub expects to be asked
        check.Problem.ShouldBeNull();
        check.Account.ShouldBe("jeffcj");
        github.Requested.ShouldBe(["https://api.github.com/user"]);
        github.Queries.ShouldBe([""]);
        github.Methods.ShouldBe([HttpMethod.Get]);
        github.UserAgents.ShouldBe(["Meshstead"]);
        github.Accepts.ShouldBe(["application/vnd.github+json"]);
    }

    [Fact]
    public async Task the_login_and_the_account_number_make_the_commit_identity()
    {
        // Given GitHub's API, which answers the token's account and its number
        var github = new StandIn(_ => Json(HttpStatusCode.OK, """{"login":"octocat","id":583231}"""));

        // When the candidate is checked
        var check = await new GitHubKind().CheckAsync(github.Client, CancellationToken.None);

        // Then the commit name is the login, and the email is the account's own no-reply address, from that one request
        check.ShouldBe(new ConnectionCheck("octocat", null, "octocat", "583231+octocat@users.noreply.github.com"));
        github.Requested.ShouldBe(["https://api.github.com/user"]);
    }

    [Theory]
    [InlineData("missing", """{"login":"octocat"}""")]
    [InlineData("text", """{"login":"octocat","id":"583231"}""")]
    [InlineData("zero", """{"login":"octocat","id":0}""")]
    [InlineData("negative", """{"login":"octocat","id":-5}""")]
    [InlineData("over a long", """{"login":"octocat","id":9223372036854775808}""")]
    [InlineData("a fraction", """{"login":"octocat","id":1.5}""")]
    [InlineData("null", """{"login":"octocat","id":null}""")]
    public async Task an_account_number_that_cannot_be_used_gives_no_identity_and_no_problem(string number, string body)
    {
        // Given GitHub's API, which answers the account with a number that cannot be used
        var github = new StandIn(_ => Json(HttpStatusCode.OK, body));

        // When the candidate is checked
        var check = await new GitHubKind().CheckAsync(github.Client, CancellationToken.None);

        // Then the account is accepted all the same, with no identity
        check.ShouldBe(new ConnectionCheck("octocat", null, null, null), number);
    }

    [Theory]
    [InlineData("the token is refused", HttpStatusCode.Unauthorized)]
    [InlineData("the token is not allowed", HttpStatusCode.Forbidden)]
    public async Task a_refused_token_is_told_to_make_a_new_one(string situation, HttpStatusCode status)
    {
        // Given GitHub's API, which refuses the token as the situation has it
        var github = new StandIn(_ => Json(status, """{"message": "Bad credentials"}"""));

        // When the candidate is checked
        var check = await new GitHubKind().CheckAsync(github.Client, CancellationToken.None);

        // Then it is refused with the sentence for a refused token, and no account
        check.Problem.ShouldBe("GitHub didn't accept that token. Make a new personal access token and try again.", situation);
        check.Account.ShouldBeNull(situation);
    }

    [Theory]
    [InlineData("the API has no such route", HttpStatusCode.NotFound)]
    [InlineData("the API is failing", HttpStatusCode.InternalServerError)]
    public async Task another_status_is_a_fixed_problem_with_no_account(string situation, HttpStatusCode status)
    {
        // Given GitHub's API, which answers another status, with a body that must not leak into the problem
        var github = new StandIn(_ => Json(status, """{"message": "This is not a sentence to show anyone."}"""));

        // When the candidate is checked
        var check = await new GitHubKind().CheckAsync(github.Client, CancellationToken.None);

        // Then it is a fixed problem, naming nothing GitHub sent, and no account
        check.Problem.ShouldBe("GitHub's answer could not be used. Try again.", situation);
        check.Problem!.ShouldNotContain("not a sentence");
        check.Account.ShouldBeNull(situation);
    }

    public static readonly TheoryData<string, string> LoginsGitHubsShapeNeverHas = new()
    {
        // The control that the row is red on the shape, not on the check: a good login stays accepted by the sibling spec.
        { "an underscore, which GitHub's shape never has", "bad_login" },
        { "forty characters, one over GitHub's longest", new string('a', 40) },
        { "a zero-width space and a direction override, which hide in what looks plain", "jeff\u200Bcj\u202E" },
        { "an empty login", "" },
    };

    [Theory]
    [MemberData(nameof(LoginsGitHubsShapeNeverHas))]
    public async Task a_login_outside_githubs_shape_is_a_fixed_problem_never_flattened(string situation, string login)
    {
        // Given GitHub's API, which answers a token that is good but names an account the Basic username cannot carry
        var github = new StandIn(_ => Json(HttpStatusCode.OK, JsonSerializer.Serialize(new Dictionary<string, string> { ["login"] = login })));

        // When the candidate is checked
        var check = await new GitHubKind().CheckAsync(github.Client, CancellationToken.None);

        // Then it is refused with the fixed validation problem, which names nothing GitHub sent, and no account
        check.Problem.ShouldBe("GitHub accepted the token, but its account name cannot be used here. Try a token from another account.", situation);
        check.Account.ShouldBeNull(situation);
    }

    [Theory]
    [InlineData("an object with no login", """{}""")]
    [InlineData("a login that is not text", """{"login": 42}""")]
    [InlineData("a page that is not JSON at all", "<html>not json</html>")]
    public async Task an_answer_without_a_readable_login_is_a_fixed_problem(string situation, string body)
    {
        // Given GitHub's API, which answers a success its own shape does not have
        var github = new StandIn(_ => Json(HttpStatusCode.OK, body));

        // When the candidate is checked
        var check = await new GitHubKind().CheckAsync(github.Client, CancellationToken.None);

        // Then it is a fixed problem, and no account
        check.Problem.ShouldBe("GitHub's answer could not be read. Try again.", situation);
        check.Account.ShouldBeNull(situation);
    }

    [Fact]
    public async Task no_answer_at_all_is_told_as_unreachable()
    {
        // Given GitHub's API, which the request fails to reach
        var github = new StandIn(_ => throw new HttpRequestException("connection refused"));

        // When the candidate is checked
        var check = await new GitHubKind().CheckAsync(github.Client, CancellationToken.None);

        // Then it is the sentence for no answer, naming nothing of why, and no account
        check.Problem.ShouldBe("GitHub couldn't be reached. Check that this server can reach github.com and try again.");
        check.Account.ShouldBeNull();
        github.Requested.ShouldBe(["https://api.github.com/user"]);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    // Answers each request by its path at the origin, and records the complete URI, its query, the method and the headers asked with.
    // The client is given no BaseAddress: the core gives a catalog kind's checking client none (ConnectionAccess.SignedClient), so a
    // request that is not absolute fails before it reaches this handler.
    private sealed class StandIn : HttpMessageHandler
    {
        private static readonly Uri Origin = new("https://api.github.com");

        private readonly Func<string, HttpResponseMessage> _answer;

        public StandIn(Func<string, HttpResponseMessage> answer)
        {
            _answer = answer;
            Client = new HttpClient(this);
        }

        public HttpClient Client { get; }
        public List<string> Requested { get; } = [];
        public List<string> Queries { get; } = [];
        public List<HttpMethod> Methods { get; } = [];
        public List<string> UserAgents { get; } = [];
        public List<string> Accepts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.GetLeftPart(UriPartial.Authority) != Origin.GetLeftPart(UriPartial.Authority))
                throw new InvalidOperationException("the request left the origin");
            Requested.Add(request.RequestUri.AbsoluteUri);
            Queries.Add(request.RequestUri.Query);
            Methods.Add(request.Method);
            UserAgents.Add(request.Headers.UserAgent.ToString());
            Accepts.Add(request.Headers.Accept.ToString());
            return Task.FromResult(_answer(request.RequestUri.AbsolutePath));
        }
    }
}
