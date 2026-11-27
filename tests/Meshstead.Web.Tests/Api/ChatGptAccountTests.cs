using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Providers;
using Meshstead.Providers.ChatGpt;
using Meshstead.Secrets;
using Alba;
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
    private TestChatGptAuth auth => f.ChatGptAuth;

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

    // ---- sign-in endpoints (Task 4) ----

    [Fact]
    public async Task Sign_in_stores_the_provider_and_shows_the_account()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        var started = await StartAsync(admin, Name);
        started.GetProperty("verificationUrl").GetString().ShouldBe("https://auth.openai.com/codex/device");
        started.GetProperty("userCode").GetString().ShouldBe("TEST-CODE1");
        (await CheckAsync(admin, Name, started)).ShouldBe("waiting");

        auth.Approved = true;
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        (await CheckAsync(admin, Name, started)).ShouldBe("done");

        var settings = await GetTextAsync(admin, "/api/admin/provider-settings");
        var view = JsonDocument.Parse(settings).RootElement.EnumerateArray().Single(p => p.GetProperty("name").GetString() == Name);
        view.GetProperty("kind").GetString().ShouldBe(ProviderKinds.ChatGptAccount);
        var account = view.GetProperty("account");
        account.GetProperty("email").GetString().ShouldBe("person@example.test");
        account.GetProperty("plan").GetString().ShouldBe("plus");
        account.GetProperty("needsSignIn").GetBoolean().ShouldBeFalse();
        var (access, refresh, id) = auth.Issued.Single();
        foreach (var secret in new[] { access, refresh, id }) settings.ShouldNotContain(secret);
    }

    [Fact]
    public async Task An_org_has_one_chatgpt_account()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SignInAsync(admin, Name);
        var r = await f.Host.Scenario(s => { s.AsPerson(admin); s.Post.Url("/api/admin/providers/second/chatgpt-sign-in"); s.StatusCodeShouldBe(400); });
        (await r.ReadAsTextAsync()).ShouldContain("The org already has a ChatGPT account.");
    }

    [Fact]
    public async Task Expired_sign_in_stores_nothing()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        var started = await StartAsync(admin, Name);
        auth.Approved = true;
        f.Clock.Advance(TimeSpan.FromMinutes(16));
        (await CheckAsync(admin, Name, started)).ShouldBe("expired");
        await using var s = Store.QuerySession();
        (await s.LoadAsync<StoredProvider>(Name)).ShouldBeNull();
        (await s.LoadAsync<ChatGptAccountTokens>(Name)).ShouldBeNull();
    }

    [Fact]
    public async Task Removing_the_provider_drops_its_tokens_and_revokes()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SignInAsync(admin, Name);
        var refresh = auth.Issued.Single().Refresh;
        var goneFirst = false;
        auth.OnRevoke = async () => { await using var q = Store.QuerySession(); goneFirst = await q.LoadAsync<ChatGptAccountTokens>(Name) is null; };

        await DeleteAsync(admin, Name);
        goneFirst.ShouldBeTrue();
        auth.Revoked.ShouldBe([refresh]);
        (await ((IKnownSecrets)f.Host.Services.GetRequiredService<ChatGptAccounts>()).ListAsync(default)).ShouldNotContain(refresh);

        // A revoke that fails still removes the provider, and its log line carries no token.
        await SignInAsync(admin, Name);
        var second = auth.Issued.Last().Refresh;
        auth.OnRevoke = null;
        auth.RevokeStatus = 500;
        await DeleteAsync(admin, Name);
        f.Logs.Entries.ShouldContain(e => e.Contains("ChatGPT sign-in: revoke failed (500)"));
        f.Logs.Entries.ShouldAllBe(e => !e.Contains(second));
    }

    [Fact]
    public async Task Re_sign_in_revokes_the_old_session()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SignInAsync(admin, Name);
        var first = auth.Issued.Single().Refresh;
        await SignInAsync(admin, Name);
        auth.Revoked.ShouldBe([first]);
        (await f.Host.Services.GetRequiredService<ChatGptAccounts>().CredentialAsync(Name, null, default)).AccessToken.ShouldBe(auth.Issued.Last().Access);
    }

    [Fact]
    public async Task Members_cannot_sign_in()
    {
        var fam = await f.FamilyAsync();
        await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Post.Url($"/api/admin/providers/{Name}/chatgpt-sign-in"); s.StatusCodeShouldBe(403); });
    }

    [Fact]
    public async Task Put_cannot_change_a_chatgpt_account_kind()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SignInAsync(admin, Name);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { kind = ProviderKinds.OpenAiCompatible, baseUrl = "https://x.test/v1", apiKey = "sk-test-0123456789abcdef" }).ToUrl($"/api/admin/providers/{Name}");
            s.StatusCodeShouldBe(400);
        });
        await using var q = Store.QuerySession();
        (await q.LoadAsync<StoredProvider>(Name))!.Kind.ShouldBe(ProviderKinds.ChatGptAccount);
    }

    [Fact]
    public async Task Removed_provider_cannot_be_recreated_by_a_pending_sign_in()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SignInAsync(admin, Name);
        auth.Approved = false;
        var again = await StartAsync(admin, Name);
        await DeleteAsync(admin, Name);
        auth.Approved = true;
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Post.Url($"/api/admin/providers/{Name}/chatgpt-sign-in/{again.GetProperty("signInId").GetString()}/check");
            s.StatusCodeShouldBe(404);
        });
        await using var q = Store.QuerySession();
        (await q.LoadAsync<StoredProvider>(Name)).ShouldBeNull();
        (await q.LoadAsync<ChatGptAccountTokens>(Name)).ShouldBeNull();
    }

    private async Task<JsonElement> StartAsync(Guid person, string name)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url($"/api/admin/providers/{name}/chatgpt-sign-in"); s.StatusCodeShouldBe(200); });
        return JsonDocument.Parse(await r.ReadAsTextAsync()).RootElement.Clone();
    }

    private async Task<string> CheckAsync(Guid person, string name, JsonElement started)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Post.Url($"/api/admin/providers/{name}/chatgpt-sign-in/{started.GetProperty("signInId").GetString()}/check");
            s.StatusCodeShouldBe(200);
        });
        return JsonDocument.Parse(await r.ReadAsTextAsync()).RootElement.GetProperty("state").GetString()!;
    }

    private async Task SignInAsync(Guid admin, string name)
    {
        auth.Approved = true;
        var started = await StartAsync(admin, name);
        f.Clock.Advance(TimeSpan.FromSeconds(2));
        (await CheckAsync(admin, name, started)).ShouldBe("done");
    }

    private Task DeleteAsync(Guid admin, string name) =>
        f.Host.Scenario(s => { s.AsPerson(admin); s.Delete.Url($"/api/admin/providers/{name}"); s.StatusCodeShouldBe(204); });

    private async Task<string> GetTextAsync(Guid person, string url)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url(url); s.StatusCodeShouldBe(200); });
        return await r.ReadAsTextAsync();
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
}
