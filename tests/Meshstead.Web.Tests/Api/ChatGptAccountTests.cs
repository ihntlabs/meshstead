using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Providers;
using Meshstead.Providers.ChatGpt;
using Meshstead.Secrets;
using Alba;
using Meshstead.Agents;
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
    public async Task A_rotated_token_is_kept_even_when_the_new_id_token_is_odd()
    {
        // OpenAI has used up the old refresh token by now: nothing after its answer may stop the new one being saved.
        var accounts = Accounts();
        await SeedAsync(accounts, expiresIn: TimeSpan.FromMinutes(1));
        auth.RefreshIdWithoutAccount = true;
        (await accounts.CredentialAsync(Name, null, default)).AccessToken.ShouldBe(auth.Issued.Last().Access);
        (await Accounts().CredentialAsync(Name, null, default)).AccessToken.ShouldBe(auth.Issued.Last().Access);
        auth.Refreshes.ShouldBe(1);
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
    public async Task A_new_sign_in_refuses_an_existing_account()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SignInAsync(admin, Name);
        var r = await f.Host.Scenario(s => { s.AsPerson(admin); s.Post.Url($"/api/admin/providers/{Name}/chatgpt-sign-in?create=true"); s.StatusCodeShouldBe(409); });
        (await r.ReadAsTextAsync()).ShouldContain($"A provider named {Name} already exists.");
        await StartAsync(admin, Name); // signing the account in again still works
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
    public async Task Another_admin_cannot_check_or_cancel_a_sign_in()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        var other = (await f.AddPersonAsync(admin, "Amanda", Meshstead.Orgs.OrgRole.Admin)).PersonId;
        var started = await StartAsync(admin, Name);
        var id = started.GetProperty("signInId").GetString();
        await f.Host.Scenario(s => { s.AsPerson(other); s.Post.Url($"/api/admin/providers/{Name}/chatgpt-sign-in/{id}/check"); s.StatusCodeShouldBe(404); });
        await f.Host.Scenario(s => { s.AsPerson(other); s.Delete.Url($"/api/admin/providers/{Name}/chatgpt-sign-in/{id}"); s.StatusCodeShouldBe(404); });
        (await CheckAsync(admin, Name, started)).ShouldBe("waiting"); // still the first admin's
    }

    [Fact]
    public async Task Reasoning_without_its_blob_is_not_kept_as_plain_reasoning()
    {
        var fam = await FamilyOnTheAccountAsync();
        var first = true;
        f.Provider.Handle(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal)) return Codex.Json(Codex.Listing);
            await request.Content!.ReadAsStringAsync(ct);
            if (!first) return Codex.Sse(Codex.Text("all done"));
            first = false;
            return Codex.Sse(Codex.ToolCall("echo_tool", """{"text":"hi"}""", reasoning: ("rs_a", "a plain summary", null)));
        });

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");

        await using var q = Store.QuerySession();
        var step = await q.Query<Meshstead.Rooms.TurnStepRecord>().Where(s => s.ThreadId == fam.PJThread && s.Step == 1).SingleAsync();
        step.Reasoning.ShouldBeNull(); // a ChatGPT summary never goes to another provider as plain reasoning
        step.ReasoningItems.ShouldBeNull();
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

    // ---- the factory (Task 5) ----

    private IAgentChatClientFactory Factory => f.Host.Services.GetRequiredService<IAgentChatClientFactory>();

    /// <summary>Jeff's family, signed in to ChatGPT, with jules on that account and allowed the echo tool.</summary>
    private async Task<Family> FamilyOnTheAccountAsync()
    {
        var fam = await f.FamilyAsync(tools: ["echo_tool"]);
        await SignInAsync(fam.Jeff, Name);
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new { displayName = "Jules", soul = "# Jules", provider = Name, model = "gpt-a", tools = new[] { "echo_tool" } }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });
        return fam;
    }

    [Fact]
    public async Task A_turn_runs_on_the_chatgpt_account()
    {
        var fam = await FamilyOnTheAccountAsync();
        var bodies = new ConcurrentQueue<string>();
        string? authorization = null;
        f.Provider.Handle(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/models", StringComparison.Ordinal)) return Codex.Json(Codex.Listing);
            authorization = request.Headers.Authorization?.Parameter;
            bodies.Enqueue(await request.Content!.ReadAsStringAsync(ct));
            return bodies.Count == 1 ? Codex.Sse(Codex.ToolCall("echo_tool", """{"text":"hi"}""", reasoning: ("rs_a", "think a", "blob-a"))) : Codex.Sse(Codex.Text("all done"));
        });

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");

        (await f.AgentMessagesAsync(fam.PJThread)).Last().Text.ShouldBe("all done");
        bodies.Count.ShouldBe(2);
        authorization.ShouldBe(auth.Issued.Single().Access);
        // The first step's encrypted reasoning, stored with the step, went back on the second step's request.
        var replayed = JsonDocument.Parse(bodies.Last()).RootElement.GetProperty("input").EnumerateArray()
            .Where(i => i.TryGetProperty("type", out var type) && type.GetString() == "reasoning").ShouldHaveSingleItem();
        replayed.GetProperty("encrypted_content").GetString().ShouldBe("blob-a");
        replayed.GetProperty("id").GetString().ShouldBe("rs_a");
    }

    [Fact]
    public async Task Lost_sign_in_fails_the_turn_with_the_plain_reason()
    {
        var fam = await FamilyOnTheAccountAsync();
        await using (var s = Store.LightweightSession())
        {
            var doc = (await s.LoadAsync<ChatGptAccountTokens>(Name))!;
            doc.NeedsSignIn = true;
            s.Store(doc);
            await s.SaveChangesAsync();
        }

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");

        (await f.ThreadEventsAsync(fam.PJThread)).OfType<Meshstead.Rooms.TurnFailed>().ShouldHaveSingleItem().Reason.ShouldBe(ChatGptAccounts.SignInLost);
    }

    [Fact]
    public async Task Models_and_window_come_from_the_listing()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        const string name = "listing"; // the factory's window cache outlives a test, so a name of its own
        await SignInAsync(admin, name);
        f.Provider.Handle((_, _) => Task.FromResult(Codex.Json(Codex.Listing)));

        (await Factory.ListModelsAsync(name, default)).Models.ShouldBe(["gpt-a", "gpt-b"]);
        (await Factory.ContextWindowAsync(name, "gpt-a", default)).ShouldBe(500000 * 95 / 100);
        (await Factory.ContextWindowAsync(name, "gpt-b", default)).ShouldBe(272000);
    }

    [Fact]
    public async Task Configured_chatgpt_kind_is_unsupported()
    {
        var configured = new Dictionary<string, ProviderSettings> { ["x"] = new(ProviderKinds.ChatGptAccount, null, null) };
        var factory = new OpenAiCompatibleClientFactory(new ProviderDirectory(configured, Store, f.Host.Services.GetRequiredService<ISecretProtector>()),
            new HttpClient(f.Provider), accounts: f.Host.Services.GetRequiredService<ChatGptAccounts>());
        (await factory.HasProviderAsync("x", default)).ShouldBeFalse();
    }

    /// <summary>Canned answers from the Codex endpoint.</summary>
    private static class Codex
    {
        public const string Listing = """
            {"models":[
              {"slug":"gpt-a","visibility":"list","supported_in_api":true,"context_window":500000,"effective_context_window_percent":95},
              {"slug":"gpt-hidden","visibility":"hide","supported_in_api":true,"context_window":272000},
              {"slug":"gpt-b","visibility":"list","supported_in_api":true,"context_window":272000}
            ]}
            """;

        private static string Response(string status) =>
            $$"""{"id":"resp_1","object":"response","created_at":1,"status":"{{status}}","model":"m","output":[],"tools":[],"parallel_tool_calls":true}""";

        private static string Event(string type, int seq, string fields) => $"{{\"type\":\"{type}\",\"sequence_number\":{seq},{fields}}}";

        public static string[] Text(string text) =>
        [
            Event("response.created", 0, $"\"response\":{Response("in_progress")}"),
            Event("response.output_item.added", 1, """ "output_index":0,"item":{"type":"message","id":"msg_1","status":"in_progress","role":"assistant","content":[]} """),
            Event("response.output_text.delta", 2, $"\"item_id\":\"msg_1\",\"output_index\":0,\"content_index\":0,\"delta\":{JsonSerializer.Serialize(text)}"),
            Event("response.output_item.done", 3, $"\"output_index\":0,\"item\":{{\"type\":\"message\",\"id\":\"msg_1\",\"status\":\"completed\",\"role\":\"assistant\",\"content\":[{{\"type\":\"output_text\",\"text\":{JsonSerializer.Serialize(text)},\"annotations\":[]}}]}}"),
            Event("response.completed", 4, $"\"response\":{Response("completed")}"),
        ];

        public static string[] ToolCall(string name, string arguments, (string Id, string Summary, string? Blob)? reasoning = null)
        {
            var item = JsonSerializer.Serialize(new { type = "function_call", id = "fc_1", call_id = "call_1", name, arguments, status = "completed" });
            List<string> events = [Event("response.created", 0, $"\"response\":{Response("in_progress")}")];
            var index = 0;
            if (reasoning is { } r)
            {
                var added = JsonSerializer.Serialize(new { type = "reasoning", id = r.Id, summary = Array.Empty<object>() });
                var done = JsonSerializer.Serialize(new { type = "reasoning", id = r.Id, summary = new[] { new { type = "summary_text", text = r.Summary } }, encrypted_content = r.Blob });
                events.Add(Event("response.output_item.added", 1, $"\"output_index\":0,\"item\":{added}"));
                events.Add(Event("response.reasoning_summary_text.delta", 2, $"\"item_id\":\"{r.Id}\",\"output_index\":0,\"summary_index\":0,\"delta\":{JsonSerializer.Serialize(r.Summary)}"));
                events.Add(Event("response.output_item.done", 3, $"\"output_index\":0,\"item\":{done}"));
                index = 1;
            }
            events.Add(Event("response.output_item.added", 4, $"\"output_index\":{index},\"item\":{item}"));
            events.Add(Event("response.output_item.done", 5, $"\"output_index\":{index},\"item\":{item}"));
            events.Add(Event("response.completed", 6, $"\"response\":{Response("completed")}"));
            return [.. events];
        }

        public static HttpResponseMessage Sse(string[] events)
        {
            var sse = new StringBuilder();
            foreach (var e in events)
                sse.Append("event: ").Append(JsonDocument.Parse(e).RootElement.GetProperty("type").GetString()).Append("\ndata: ").Append(e).Append("\n\n");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse.ToString(), Encoding.UTF8, "text/event-stream") };
        }

        public static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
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
