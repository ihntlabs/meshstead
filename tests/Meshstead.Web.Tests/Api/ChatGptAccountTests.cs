using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Providers;
using Meshstead.Providers.ChatGpt;
using Meshstead.Secrets;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A linked ChatGPT account's tokens: stored only encrypted, refreshed once however many callers find them stale (in one
/// process or two), never lost to a caller's cancellation, and marked as needing a sign-in when OpenAI refuses the refresh.
/// </summary>
[Collection("meshstead")]
public class ChatGptAccountTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Name = "chatgpt";
    private static readonly Guid Org = Guid.NewGuid();
    private readonly FakeAuth auth = new();

    private IDocumentStore Store => f.Host.Services.GetRequiredService<IDocumentStore>();
    private ChatGptAccounts Accounts() =>
        new(Store, f.Host.Services.GetRequiredService<ISecretProtector>(), new ChatGptAuth(new HttpClient(auth)), f.Clock);

    [Fact]
    public async Task Two_expired_callers_cause_one_refresh()
    {
        await SeedAsync(Accounts(), expiresIn: TimeSpan.FromMinutes(1));
        auth.RefreshDelay = TimeSpan.FromMilliseconds(300);
        var (one, two) = (Accounts(), Accounts()); // two processes: no in-process gate is shared
        var both = await Task.WhenAll(one.CredentialAsync(Name, null, default), two.CredentialAsync(Name, null, default));
        auth.Refreshes.ShouldBe(1);
        both.Select(c => c.AccessToken).ShouldAllBe(a => a == auth.Issued.Last().Access);
    }

    [Fact]
    public async Task Two_401s_on_the_same_revision_cause_one_refresh()
    {
        var accounts = Accounts();
        await SeedAsync(accounts);
        var used = await accounts.CredentialAsync(Name, null, default);
        auth.RefreshDelay = TimeSpan.FromMilliseconds(300);
        var both = await Task.WhenAll(accounts.CredentialAsync(Name, used.Revision, default), Accounts().CredentialAsync(Name, used.Revision, default));
        auth.Refreshes.ShouldBe(1);
        both[0].Revision.ShouldBe(both[1].Revision);
        both[0].Revision.ShouldNotBe(used.Revision);
    }

    [Fact]
    public async Task A_cancelled_caller_still_saves_the_rotated_token()
    {
        var accounts = Accounts();
        await SeedAsync(accounts, expiresIn: TimeSpan.FromMinutes(1));
        auth.RefreshDelay = TimeSpan.FromMilliseconds(500);
        using var caller = new CancellationTokenSource();
        var call = accounts.CredentialAsync(Name, null, caller.Token);
        await auth.RefreshArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await caller.CancelAsync();
        try { await call; } catch (OperationCanceledException) { }

        var next = await Accounts().CredentialAsync(Name, null, default);
        auth.Refreshes.ShouldBe(1);
        next.AccessToken.ShouldBe(auth.Issued.Last().Access);
    }

    [Fact]
    public async Task Refused_refresh_marks_sign_in_lost()
    {
        var accounts = Accounts();
        await SeedAsync(accounts, expiresIn: TimeSpan.FromMinutes(1));
        auth.Refuse = true;
        (await Should.ThrowAsync<ProviderException>(() => accounts.CredentialAsync(Name, null, default))).Message.ShouldBe(ChatGptAccounts.SignInLost);
        await using (var s = Store.QuerySession())
            (await s.LoadAsync<ChatGptAccountTokens>(Name))!.NeedsSignIn.ShouldBeTrue();

        (await Should.ThrowAsync<ProviderException>(() => accounts.CredentialAsync(Name, null, default))).Message.ShouldBe(ChatGptAccounts.SignInLost);
        auth.Refreshes.ShouldBe(1);
    }

    [Fact]
    public async Task Refresh_does_not_overwrite_a_newer_sign_in()
    {
        var accounts = Accounts();
        await SeedAsync(accounts);
        var used = await accounts.CredentialAsync(Name, null, default);
        Guid current;
        await using (var q = Store.QuerySession()) current = (await q.LoadAsync<ChatGptAccountTokens>(Name))!.SignIn;

        var signIn = auth.Mint();
        Task<ChatGptCredential> waiting;
        await using (var held = Store.LightweightSession())
        {
            await accounts.LockOrgAsync(held, Org, default);
            waiting = Accounts().CredentialAsync(Name, used.Revision, default);
            await Task.Delay(300);
            waiting.IsCompleted.ShouldBeFalse(); // blocked on the org lock
            (await accounts.CompleteSignInAsync(held, Org, Name, signIn, current, default)).Saved.ShouldBeTrue();
            await held.SaveChangesAsync();
        }

        (await waiting).AccessToken.ShouldBe(signIn.AccessToken);
        auth.Refreshes.ShouldBe(0);
    }

    [Fact]
    public async Task Tokens_are_never_stored_or_logged_in_the_clear()
    {
        var accounts = Accounts();
        var first = await SeedAsync(accounts, expiresIn: TimeSpan.FromMinutes(1));
        await accounts.CredentialAsync(Name, null, default); // one refresh
        var refreshed = auth.Issued.Last();

        await using var s = Store.QuerySession();
        var rows = await s.QueryAsync<string>($"select data::text from {Store.Options.DatabaseSchemaName}.mt_doc_chatgptaccounttokens");
        var everything = string.Join("\n", rows.Concat(f.Logs.Entries));
        foreach (var secret in new[] { first.AccessToken, first.RefreshToken, first.IdToken, first.AccountId, refreshed.Access, refreshed.Refresh, refreshed.Id })
            everything.ShouldNotContain(secret);

        var held = await ((IKnownSecrets)accounts).ListAsync(default);
        held.ShouldContain(refreshed.Access);
        held.ShouldContain(refreshed.Refresh);
        held.ShouldContain(refreshed.Id);
    }

    [Fact]
    public async Task Auth_failures_never_carry_a_token()
    {
        var client = new ChatGptAuth(new HttpClient(auth));
        var secret = auth.Mint();
        auth.FailWith = (400, secret.RefreshToken);
        var poll = await Should.ThrowAsync<ProviderException>(() => client.PollAsync(new DeviceCode("dev-1", "ABCD-EFGH", TimeSpan.FromSeconds(5), f.Clock.GetUtcNow().AddMinutes(15)), default));
        auth.FailWith = (500, secret.RefreshToken);
        var exchange = await Should.ThrowAsync<ProviderException>(() => client.ExchangeAsync(new DeviceApproval("code-1", "verifier-1"), default));
        var refresh = await Should.ThrowAsync<ProviderException>(() => client.RefreshAsync(secret.RefreshToken, default));

        poll.Message.ShouldBe("ChatGPT sign-in: checking the code failed (400)");
        exchange.Message.ShouldBe("ChatGPT sign-in: exchange failed (500)");
        refresh.Message.ShouldBe("ChatGPT sign-in: refresh failed (500)");
    }

    // ---- helpers ----

    private async Task<SignedIn> SeedAsync(ChatGptAccounts accounts, TimeSpan? expiresIn = null)
    {
        var signIn = auth.Mint(expiresIn);
        await using var session = Store.LightweightSession();
        (await accounts.CompleteSignInAsync(session, Org, Name, signIn, null, default)).Saved.ShouldBeTrue();
        session.Store(new StoredProvider { Id = Name, OrgId = Org, Kind = ProviderKinds.ChatGptAccount, UpdatedAt = f.Clock.GetUtcNow() });
        await session.SaveChangesAsync();
        return signIn;
    }

    /// <summary>OpenAI's auth server: mints unsigned JWTs, counts refreshes, and can delay, refuse or fail them.</summary>
    private sealed class FakeAuth : HttpMessageHandler
    {
        public int Refreshes;
        public TimeSpan RefreshDelay = TimeSpan.Zero;
        public bool Refuse;
        public (int Status, string Quote)? FailWith;
        public readonly TaskCompletionSource RefreshArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<(string Access, string Refresh, string Id)> IssuedQueue = new();
        public IReadOnlyList<(string Access, string Refresh, string Id)> Issued => IssuedQueue.ToList();
        private int n;

        public SignedIn Mint(TimeSpan? expiresIn = null)
        {
            var (access, refresh, id) = Tokens(expiresIn ?? TimeSpan.FromDays(10));
            return SignedIn.FromTokens(access, refresh, id);
        }

        private (string, string, string) Tokens(TimeSpan expiresIn)
        {
            var i = Interlocked.Increment(ref n);
            var exp = DateTimeOffset.UtcNow.Add(expiresIn).ToUnixTimeSeconds();
            var access = Jwt(new { exp, n = i, kind = "access" });
            var id = Jwt(new Dictionary<string, object>
            {
                ["email"] = "person@example.test",
                ["exp"] = exp,
                ["n"] = i,
                ["https://api.openai.com/auth"] = new Dictionary<string, object> { ["chatgpt_plan_type"] = "plus", ["chatgpt_account_id"] = $"acct-test-{i:D6}" },
            });
            return (access, $"refresh-token-test-{i:D6}-{Guid.NewGuid():N}", id);
        }

        private static string Jwt(object payload) =>
            $"{B64("{\"alg\":\"none\"}")}.{B64(JsonSerializer.Serialize(payload))}.sig{Guid.NewGuid():N}";

        private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            if (FailWith is { } fail)
                return Json((HttpStatusCode)fail.Status, $$$"""{"error":{"message":"bad token {{{fail.Quote}}}"}}""");
            if (request.RequestUri!.AbsolutePath == "/oauth/token" && body.Contains("refresh_token", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Refreshes);
                RefreshArrived.TrySetResult();
                if (RefreshDelay > TimeSpan.Zero) await Task.Delay(RefreshDelay, ct); // a cancelled request aborts here
                if (Refuse) return Json(HttpStatusCode.Unauthorized, """{"error":{"type":"invalid_request_error","code":"refresh_token_invalidated","message":"no"}}""");
                var (access, refresh, id) = Tokens(TimeSpan.FromDays(10));
                IssuedQueue.Enqueue((access, refresh, id));
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { access_token = access, refresh_token = refresh, id_token = id, expires_in = 864000 }));
            }
            return Json(HttpStatusCode.NotFound, "{}");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
