using System.Globalization;
using System.Net;
using System.Text.Json;
using Meshstead.Connections;

namespace Meshstead.Plugins.GitHub;

/// <summary>
/// A GitHub account the person connects: a personal access token, checked against GitHub's API and used by the core's
/// Git broker as the Basic password with the account's login. The kind never holds the token; the core signs the check and the broker
/// signs the Git transport.
/// </summary>
public sealed class GitHubKind : IGitConnectionKind, IOAuthConnectionKind
{
    /// <summary>The account name GitHub's shape allows: 1-39 ASCII letters, digits and hyphens. The broker's Basic username must be
    /// able to carry it unchanged, so the check accepts nothing else.</summary>
    internal const int MaxLogin = 39;

    internal const string TokenRefused = "GitHub didn't accept that token. Make a new personal access token and try again.";
    internal const string BadAnswer = "GitHub's answer could not be used. Try again.";
    internal const string BadRead = "GitHub's answer could not be read. Try again.";
    internal const string BadLogin = "GitHub accepted the token, but its account name cannot be used here. Try a token from another account.";
    internal const string Unreachable = "GitHub couldn't be reached. Check that this server can reach github.com and try again.";

    public string Id => "github";

    public string DisplayName => "GitHub";

    public string SecretLabel => "Personal access token";

    public string SecretHelp =>
        "In GitHub, open Settings, then Developer settings, then Personal access tokens, then Fine-grained tokens, and choose Generate new token. Give it only the repositories the agent needs, with Contents and Pull requests (Read and write), Actions and Commit statuses (Read), and Issues (Read and write) if wanted. A token that can push can also merge. A fine-grained token can't call GitHub's Checks API, so gh pr checks may fail where gh run works. A classic token with repo works too, but reaches every repository you can.";

    public string? HelpUrl => "https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens";

    public IReadOnlyList<string> Hosts => ["api.github.com", "github.com", "uploads.github.com"];

    public string? AddressLabel => null;

    public string? AddressHelp => null;

    public ConnectionAuth Auth => ConnectionAuth.Bearer;

    public string GitHost => "github.com";

    public string HttpsRemotePrefix => "https://github.com/";

    public GitConnectionAuth GitAuthentication => GitConnectionAuth.BasicAccountPassword;

    public IReadOnlyList<string> ApiHosts => ["api.github.com", "uploads.github.com"];

    public OAuthAppDescriptor OAuth { get; } = new(
        Id: "github",
        DisplayName: "GitHub OAuth App",
        SetupHelp: "Register an OAuth App in GitHub Settings → Developer settings → OAuth Apps using the callback URL below as the Authorization callback URL.",
        AuthorizeEndpoint: "https://github.com/login/oauth/authorize",
        TokenEndpoint: "https://github.com/login/oauth/access_token",
        CallbackPath: "/api/oauth/connections/github/callback",
        UsePkce: false,
        ScopeOptions:
        [
            new("repo", "All repositories (public & private)", "repo"),
            new("public_repo", "Public repositories only", "public_repo"),
        ],
        DefaultReturnUrl: "/settings/integrations?tab=connections",
        PluginId: "github",
        RevocationEndpoint: "https://api.github.com/applications/{client_id}/token",
        RevocationProtocol: OAuthRevocationProtocol.GitHubAppToken,
        ConnectedAppsUrl: "https://github.com/settings/applications");

    /// <summary>The candidate check's one request. Absolute, because the core gives a catalog kind's checking client no
    /// <c>BaseAddress</c>: the guarded transport reads the origin from the URI itself.</summary>
    internal const string UserEndpoint = "https://api.github.com/user";

    /// <summary>
    /// Asks the API who the token belongs to: <c>GET /user</c> as GitHub expects to be asked, with the check's Bearer signing done by
    /// the core. A refused token (401 or 403) says to make a new one; another status says the answer could not be used; no answer at
    /// all says it could not be reached. A success that does not read as one JSON object with a string login is the sentence for an
    /// unreadable answer. A readable login is kept unchanged only when it is the shape
    /// GitHub's account names have - anything hidden, formatted, over-long or otherwise malformed is refused with one fixed sentence,
    /// never flattened into a different Basic username. The same answer's account number, when it is usable, makes the account's
    /// no-reply address, which with the login is the commit identity. Nothing GitHub sent - body, headers, an exception's message - is put in a problem.
    /// </summary>
    public async Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, UserEndpoint);
            request.Headers.UserAgent.ParseAdd("Meshstead");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            response = await http.SendAsync(request, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new ConnectionCheck(null, Unreachable);
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new ConnectionCheck(null, TokenRefused);
            if (!response.IsSuccessStatusCode)
                return new ConnectionCheck(null, BadAnswer);

            var (login, id) = await AccountAsync(response, ct);
            if (login is null)
                return new ConnectionCheck(null, BadRead);
            if (!IsLoginShape(login))
                return new ConnectionCheck(null, BadLogin);
            return id is { } number
                ? new ConnectionCheck(login, null, login, $"{number.ToString(CultureInfo.InvariantCulture)}+{login}@users.noreply.github.com")
                : new ConnectionCheck(login, null);
        }
    }

    // A success whose login cannot be read as one string - no JSON, not an object, no login, a login that is not text - only leaves
    // the fixed sentence for an unreadable answer. The account's number is wanted for its no-reply address alone, so one that is not
    // a positive whole number is no number: the account is still good, with no commit identity.
    private static async Task<(string? Login, long? Id)> AccountAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("login", out var value)
                || value.ValueKind != JsonValueKind.String)
                return (null, null);
            long? id = json.RootElement.TryGetProperty("id", out var number) && number.ValueKind == JsonValueKind.Number
                && number.TryGetInt64(out var read) && read > 0 ? read : null;
            return (value.GetString(), id);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return (null, null);
        }
    }

    private static bool IsLoginShape(string login) =>
        login.Length is >= 1 and <= MaxLogin && login.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}
