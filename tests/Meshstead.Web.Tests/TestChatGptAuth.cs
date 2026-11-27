using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Meshstead.Providers.ChatGpt;

namespace Meshstead.Web.Tests;

/// <summary>
/// OpenAI's auth server for the test host: device codes, the exchange, refresh and revoke. Mints unsigned JWTs, counts
/// refreshes and revokes, and can delay, refuse or fail them. Reset by <see cref="MeshsteadFixture.ResetAsync"/>.
/// </summary>
public sealed class TestChatGptAuth : HttpMessageHandler
{
    public int Refreshes;
    public TimeSpan RefreshDelay;
    public bool Refuse;
    /// <summary>A refresh answers with an id token that names no ChatGPT account.</summary>
    public bool RefreshIdWithoutAccount;
    public (int Status, string Quote)? FailWith;
    /// <summary>The person has approved the device code: the next poll answers with an authorization code.</summary>
    public bool Approved;
    /// <summary>The status a revoke answers with (its body quotes the token when it isn't 200).</summary>
    public int RevokeStatus = 200;
    /// <summary>Runs as a revoke arrives, before it answers: a test checks what is stored at that moment.</summary>
    public Func<Task>? OnRevoke;
    public TaskCompletionSource RefreshArrived { get; private set; } = NewSignal();
    public IReadOnlyList<(string Access, string Refresh, string Id)> Issued => issued.ToList();
    public IReadOnlyList<string> Revoked => revoked.ToList();

    private readonly ConcurrentQueue<(string Access, string Refresh, string Id)> issued = new();
    private readonly ConcurrentQueue<string> revoked = new();
    private int n;

    public void Reset()
    {
        Refreshes = 0;
        RefreshDelay = TimeSpan.Zero;
        Refuse = false;
        FailWith = null;
        Approved = false;
        RefreshIdWithoutAccount = false;
        RevokeStatus = 200;
        OnRevoke = null;
        RefreshArrived = NewSignal();
        issued.Clear();
        revoked.Clear();
    }

    /// <summary>A sign-in's tokens, as an exchange would issue them.</summary>
    public SignedIn Mint(TimeSpan? expiresIn = null)
    {
        var (access, refresh, id) = Tokens(expiresIn ?? TimeSpan.FromDays(10));
        return SignedIn.FromTokens(access, refresh, id);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private (string, string, string) Tokens(TimeSpan expiresIn, bool withAccount = true)
    {
        var i = Interlocked.Increment(ref n);
        var exp = DateTimeOffset.UtcNow.Add(expiresIn).ToUnixTimeSeconds();
        var access = Jwt(new { exp, n = i, kind = "access" });
        var id = Jwt(new Dictionary<string, object>
        {
            ["email"] = "person@example.test",
            ["exp"] = exp,
            ["n"] = i,
            ["https://api.openai.com/auth"] = withAccount
                ? new Dictionary<string, object> { ["chatgpt_plan_type"] = "plus", ["chatgpt_account_id"] = $"acct-test-{i:D6}" }
                : new Dictionary<string, object> { ["chatgpt_plan_type"] = "plus" },
        });
        return (access, $"refresh-token-test-{i:D6}-{Guid.NewGuid():N}", id);
    }

    private static string Jwt(object payload) =>
        $"{B64("{\"alg\":\"none\"}")}.{B64(JsonSerializer.Serialize(payload))}.sig{Guid.NewGuid():N}";

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.AbsolutePath;
        if (FailWith is { } fail)
            return Json((HttpStatusCode)fail.Status, $$$"""{"error":{"message":"bad token {{{fail.Quote}}}"}}""");

        switch (path)
        {
            case "/api/accounts/deviceauth/usercode":
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    device_auth_id = $"dev-{Guid.NewGuid():N}",
                    user_code = "TEST-CODE1",
                    interval = "1",
                    expires_at = DateTimeOffset.UtcNow.AddMinutes(15).ToString("O"),
                }));
            case "/api/accounts/deviceauth/token":
                return Approved
                    ? Json(HttpStatusCode.OK, """{"authorization_code":"auth-code-1","code_challenge":"c","code_verifier":"verifier-1"}""")
                    : Json(HttpStatusCode.Forbidden, """{"error":"pending"}""");
            case "/oauth/revoke":
                if (OnRevoke is { } check) await check();
                using (var doc = JsonDocument.Parse(body)) revoked.Enqueue(doc.RootElement.GetProperty("token").GetString()!);
                return RevokeStatus == 200
                    ? Json(HttpStatusCode.OK, """{"message":"success"}""")
                    : Json((HttpStatusCode)RevokeStatus, $$$"""{"error":{"message":"could not revoke {{{revoked.Last()}}}"}}""");
            case "/oauth/token" when body.Contains("authorization_code", StringComparison.Ordinal):
            {
                var (access, refresh, id) = Tokens(TimeSpan.FromDays(10));
                issued.Enqueue((access, refresh, id));
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { access_token = access, refresh_token = refresh, id_token = id }));
            }
            case "/oauth/token":
            {
                Interlocked.Increment(ref Refreshes);
                RefreshArrived.TrySetResult();
                if (RefreshDelay > TimeSpan.Zero) await Task.Delay(RefreshDelay, ct); // a cancelled request aborts here
                if (Refuse) return Json(HttpStatusCode.Unauthorized, """{"error":{"type":"invalid_request_error","code":"refresh_token_invalidated","message":"no"}}""");
                var (access, refresh, id) = Tokens(TimeSpan.FromDays(10), withAccount: !RefreshIdWithoutAccount);
                issued.Enqueue((access, refresh, id));
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { access_token = access, refresh_token = refresh, id_token = id, expires_in = 864000 }));
            }
            default:
                return Json(HttpStatusCode.NotFound, "{}");
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
