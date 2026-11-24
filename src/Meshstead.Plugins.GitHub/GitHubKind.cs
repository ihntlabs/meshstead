using System.Net;
using System.Text.Json;
using Meshstead.Connections;

namespace Meshstead.Plugins.GitHub;

/// <summary>
/// A GitHub account the person connects: a fine-grained personal access token, checked against GitHub's API and used by the core's
/// Git broker as the Basic password with the account's login. The kind never holds the token; the core signs the check and the broker
/// signs the Git transport.
/// </summary>
public sealed class GitHubKind : IGitConnectionKind
{
    /// <summary>The account name GitHub's shape allows: 1-39 ASCII letters, digits and hyphens. The broker's Basic username must be
    /// able to carry it unchanged, so the check accepts nothing else.</summary>
    internal const int MaxLogin = 39;

    internal const string TokenRefused = "GitHub didn't accept that token. Make a new fine-grained personal access token and try again.";
    internal const string BadAnswer = "GitHub's answer could not be used. Try again.";
    internal const string BadRead = "GitHub's answer could not be read. Try again.";
    internal const string BadLogin = "GitHub accepted the token, but its account name cannot be used here. Try a token from another account.";
    internal const string Unreachable = "GitHub couldn't be reached. Check that this server can reach github.com and try again.";

    public string Id => "github";

    public string DisplayName => "GitHub";

    public string SecretLabel => "Fine-grained personal access token";

    public string SecretHelp =>
        "In GitHub, open Settings, then Developer settings, then Personal access tokens, then Fine-grained tokens, and choose Generate new token. Give it access only to the repositories the agent needs: Contents Read for clone and fetch, and Contents Read and write when push is wanted.";

    public string? HelpUrl => "https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens";

    public IReadOnlyList<string> Hosts => ["api.github.com", "github.com"];

    public string? AddressLabel => null;

    public string? AddressHelp => null;

    public ConnectionAuth Auth => ConnectionAuth.Bearer;

    public string GitHost => "github.com";

    public string HttpsRemotePrefix => "https://github.com/";

    public GitConnectionAuth GitAuthentication => GitConnectionAuth.BasicAccountPassword;

    /// <summary>The candidate check's one request. Absolute, because the core gives a catalog kind's checking client no
    /// <c>BaseAddress</c>: the guarded transport reads the origin from the URI itself.</summary>
    internal const string UserEndpoint = "https://api.github.com/user";

    /// <summary>
    /// Asks the API who the token belongs to: <c>GET /user</c> as GitHub expects to be asked, with the check's Bearer signing done by
    /// the core. A refused token (401 or 403) says to make a new one; another status says the answer could not be used; no answer at
    /// all says it could not be reached. A success that does not read as one JSON object with a string login is the sentence for an
    /// unreadable answer. A readable login is kept unchanged only when it is the shape
    /// GitHub's account names have - anything hidden, formatted, over-long or otherwise malformed is refused with one fixed sentence,
    /// never flattened into a different Basic username. Nothing GitHub sent - body, headers, an exception's message - is put in a problem.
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

            var login = await LoginAsync(response, ct);
            if (login is null)
                return new ConnectionCheck(null, BadRead);
            if (!IsLoginShape(login))
                return new ConnectionCheck(null, BadLogin);
            return new ConnectionCheck(login, null);
        }
    }

    // A success whose login cannot be read as one string - no JSON, not an object, no login, a login that is not text - only leaves
    // the fixed sentence for an unreadable answer.
    private static async Task<string?> LoginAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("login", out var value)
                || value.ValueKind != JsonValueKind.String)
                return null;
            return value.GetString();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static bool IsLoginShape(string login) =>
        login.Length is >= 1 and <= MaxLogin && login.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}
