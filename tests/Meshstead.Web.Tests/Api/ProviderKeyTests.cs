using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Rooms;
using Meshstead.Web.Admin;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ProviderKeyTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        f.Ha.Resolver.Answer("provider.test", "93.184.216.34");
        f.Ha.Resolver.Answer("other.test", "93.184.216.35");
        f.Ha.Resolver.Answer("elsewhere.test", "93.184.216.36");
        f.Ha.Resolver.Answer("proxy.anthropic.test", "93.184.216.37");
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Key = "sk-test-SECRET-1234567890";
    private const string StubUrl = "https://provider.test/v1";
    private const string QuotesTheKey = $$$"""{"error":{"message":"Incorrect API key provided: {{{Key}}}","type":"invalid_request_error"}}""";

    private ProviderDirectory Directory => f.Host.Services.GetRequiredService<ProviderDirectory>();
    private IAgentChatClientFactory Factory => f.Host.Services.GetRequiredService<IAgentChatClientFactory>();

    private async Task<string> PutAsync(Guid person, string name, object body, int expect = 204)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Put.Json(body).ToUrl($"/api/admin/providers/{name}");
            s.StatusCodeShouldBe(expect);
        });
        return await r.ReadAsTextAsync();
    }

    private Task<string> SaveAsync(Guid admin, string name = "deepseek", string? key = Key, string baseUrl = StubUrl, int expect = 204) =>
        PutAsync(admin, name, new { kind = "openai-compatible", baseUrl, apiKey = key }, expect);

    private async Task<string> GetAsync(Guid person, string url, int expect = 200)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url(url); s.StatusCodeShouldBe(expect); });
        return await r.ReadAsTextAsync();
    }

    private async Task<string> DeleteAsync(Guid person, string name, int expect)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Delete.Url($"/api/admin/providers/{name}"); s.StatusCodeShouldBe(expect); });
        return await r.ReadAsTextAsync();
    }

    private async Task<JsonElement> ViewAsync(Guid admin, string name)
    {
        using var json = JsonDocument.Parse(await GetAsync(admin, "/api/admin/provider-settings"));
        return json.RootElement.EnumerateArray().Single(v => v.GetProperty("name").GetString() == name).Clone();
    }

    /// <summary>Points the family's agent at <paramref name="provider"/>.</summary>
    private Task UseProviderAsync(Guid admin, string provider) =>
        f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new { displayName = "Jules", soul = "# Jules", provider, model = "m" }).ToUrl("/api/agents/jules");
            s.StatusCodeShouldBe(204);
        });

    private async Task SeedAsync(StoredProvider provider)
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(provider);
        await session.SaveChangesAsync();
    }

    [Fact]
    public async Task Create_refuses_an_existing_name()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SaveAsync(admin);

        var body = await PutAsync(admin, "deepseek",
            new { kind = "openai-compatible", baseUrl = "https://other.test/v1", apiKey = "sk-other-0000000000", create = true }, 409);

        body.ShouldContain("A provider named deepseek already exists.");
        var view = await ViewAsync(admin, "deepseek");
        view.GetProperty("baseUrl").GetString().ShouldBe(StubUrl);
        view.GetProperty("keyLast4").GetString().ShouldBe(Key[^4..]);
        await SaveAsync(admin, baseUrl: "https://other.test/v1"); // without create, a save still updates
        (await ViewAsync(admin, "deepseek")).GetProperty("baseUrl").GetString().ShouldBe("https://other.test/v1");
    }

    [Fact]
    public async Task an_admin_saves_a_key_and_the_directory_resolves_it()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;

        await SaveAsync(admin);

        var found = (await Directory.FindAsync("deepseek", CancellationToken.None)).ShouldNotBeNull();
        found.ApiKey.ShouldBe(Key);
        found.Source.ShouldBe("stored");
        found.Kind.ShouldBe("openai-compatible");
        found.BaseUrl.ShouldBe(StubUrl);
        (await GetAsync(admin, "/api/admin/providers")).ShouldContain("\"deepseek\"");
    }

    [Fact]
    public async Task the_key_is_never_returned()
    {
        var fam = await f.FamilyAsync();

        var bodies = new List<string> { await SaveAsync(fam.Jeff) };
        bodies.Add(await GetAsync(fam.Jeff, "/api/admin/provider-settings"));
        bodies.Add(await GetAsync(fam.Jeff, "/api/admin/providers"));
        bodies.Add(await GetAsync(fam.Jeff, "/api/agents"));
        bodies.Add(await GetAsync(fam.Jeff, "/api/admin/providers/deepseek/models"));

        foreach (var body in bodies)
        {
            body.ShouldNotContain("SECRET");
            body.ShouldNotContain("1234567890");
        }
        var view = await ViewAsync(fam.Jeff, "deepseek");
        view.GetProperty("keySet").GetBoolean().ShouldBeTrue();
        view.GetProperty("keyLast4").GetString().ShouldBe("7890");
        view.GetProperty("keyUnreadable").GetBoolean().ShouldBeFalse();
        view.GetProperty("source").GetString().ShouldBe("stored");
        view.GetProperty("baseUrl").GetString().ShouldBe(StubUrl);
    }

    [Fact]
    public async Task the_stored_document_holds_only_ciphertext()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SaveAsync(admin);

        await using var q = f.Query();
        var raw = (await q.Json.FindByIdAsync<StoredProvider>("deepseek")).ShouldNotBeNull();
        raw.ShouldNotContain("SECRET");
        raw.ShouldNotContain("1234567890");
        var stored = (await q.LoadAsync<StoredProvider>("deepseek")).ShouldNotBeNull();
        stored.ProtectedKey.ShouldNotBeNullOrEmpty(); // the key is there, as ciphertext
        stored.KeyLast4.ShouldBe("7890");
        stored.UpdatedBy.ShouldBe(admin);
    }

    [Fact]
    public async Task configuration_wins_over_a_stored_provider_of_the_same_name()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        const string sentence = "'echo' is set in the server's configuration and can't be changed here.";

        (await SaveAsync(admin, "echo", expect: 409)).ShouldContain(sentence);
        (await DeleteAsync(admin, "echo", 409)).ShouldContain(sentence);

        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        await SeedAsync(new StoredProvider { Id = "echo", Kind = "openai-compatible", BaseUrl = StubUrl, ProtectedKey = protector.Protect(Key) });

        var found = (await Directory.FindAsync("echo", CancellationToken.None)).ShouldNotBeNull();
        found.Source.ShouldBe("config");
        found.Kind.ShouldBe("echo");
        found.ApiKey.ShouldBeNull();
        var listed = (await Directory.ListAsync(CancellationToken.None)).Where(p => p.Name == "echo").ShouldHaveSingleItem();
        listed.Source.ShouldBe("config");
        (await ViewAsync(admin, "echo")).GetProperty("source").GetString().ShouldBe("config");
    }

    [Fact]
    public async Task saving_without_a_key_keeps_the_old_one()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SaveAsync(admin);

        // Omitting the key while keeping the same BaseUrl (even with trailing slash normalization) keeps the stored key.
        await SaveAsync(admin, key: null, baseUrl: StubUrl + "/");
        await SaveAsync(admin, key: "", baseUrl: StubUrl);

        // Changing BaseUrl without re-entering the key is refused to prevent stored-key exfiltration.
        (await SaveAsync(admin, key: null, baseUrl: "https://elsewhere.test/v1", expect: 400))
            .ShouldContain(TestProviderEndpoint.StoredKeyMismatchMessage);

        var unchanged = (await Directory.FindAsync("deepseek", CancellationToken.None)).ShouldNotBeNull();
        unchanged.ApiKey.ShouldBe(Key);
        unchanged.BaseUrl.ShouldBe(StubUrl);
        (await ViewAsync(admin, "deepseek")).GetProperty("keyLast4").GetString().ShouldBe("7890");

        // Changing BaseUrl while supplying the key succeeds.
        await SaveAsync(admin, key: Key, baseUrl: "https://elsewhere.test/v2");
        var updated = (await Directory.FindAsync("deepseek", CancellationToken.None)).ShouldNotBeNull();
        updated.ApiKey.ShouldBe(Key);
        updated.BaseUrl.ShouldBe("https://elsewhere.test/v2");
    }

    [Fact]
    public async Task a_new_provider_needs_a_key()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SaveAsync(admin, key: null, expect: 400);
        await SaveAsync(admin, key: "", expect: 400);
        (await Directory.FindAsync("deepseek", CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task a_short_key_shows_no_last_four()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SaveAsync(admin, key: "short-key");

        var view = await ViewAsync(admin, "deepseek");
        view.GetProperty("keySet").GetBoolean().ShouldBeTrue();
        (view.TryGetProperty("keyLast4", out var last4) ? last4.ValueKind : JsonValueKind.Null).ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task a_key_too_short_to_scrub_is_refused()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        var tooShort = new string('k', ProviderErrors.MinScrubbedLength - 1);

        (await SaveAsync(admin, key: tooShort, expect: 400)).ShouldContain("A key is at least 8 characters.");
        (await Directory.FindAsync("deepseek", CancellationToken.None)).ShouldBeNull();
        await SaveAsync(admin, key: new string('k', ProviderErrors.MinScrubbedLength));

        // A short key can't replace a good one either.
        await SaveAsync(admin, key: tooShort, expect: 400);
        (await Directory.FindAsync("deepseek", CancellationToken.None))!.ApiKey.ShouldBe(new string('k', ProviderErrors.MinScrubbedLength));
    }

    [Theory]
    [InlineData("abcdefghijk", null)]     // 11 characters
    [InlineData("abcdefghijkl", "ijkl")]  // 12 characters
    public async Task the_last_four_show_from_twelve_characters(string key, string? last4)
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SaveAsync(admin, key: key);

        var view = await ViewAsync(admin, "deepseek");
        view.GetProperty("keySet").GetBoolean().ShouldBeTrue();
        (view.TryGetProperty("keyLast4", out var shown) && shown.ValueKind == JsonValueKind.String ? shown.GetString() : null).ShouldBe(last4);
    }

    [Fact]
    public void records_never_print_the_key()
    {
        new PutProvider("openai-compatible", StubUrl, Key).ToString().ShouldNotContain("SECRET");
        new ProviderSettings("openai-compatible", StubUrl, Key).ToString().ShouldNotContain("SECRET");
        new ResolvedProvider("deepseek", "openai-compatible", StubUrl, Key, "stored", true, "7890", false).ToString().ShouldNotContain("SECRET");
    }

    [Fact]
    public async Task a_configured_name_wins_whatever_its_case()
    {
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        await SeedAsync(new StoredProvider { Id = "deepseek", Kind = "openai-compatible", BaseUrl = StubUrl, ProtectedKey = protector.Protect(Key) });
        var directory = new ProviderDirectory(
            new Dictionary<string, ProviderSettings> { ["DeepSeek"] = new("openai-compatible", "https://configured.test/v1", "sk-configured-key") },
            f.Host.Services.GetRequiredService<IDocumentStore>(), protector);

        directory.IsConfigured("deepseek").ShouldBeTrue();
        var found = (await directory.FindAsync("deepseek", CancellationToken.None)).ShouldNotBeNull();
        found.Source.ShouldBe("config");
        found.BaseUrl.ShouldBe("https://configured.test/v1");
        var listed = (await directory.ListAsync(CancellationToken.None)).ShouldHaveSingleItem();
        listed.Source.ShouldBe("config");
    }

    [Theory]
    [InlineData("Deep%20Seek", StubUrl)]
    [InlineData("deepseek", "ftp://x")]
    [InlineData("deepseek", "not an address")]
    [InlineData("deepseek", "/v1")]
    public async Task a_bad_name_or_address_is_rejected(string name, string baseUrl)
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await SaveAsync(admin, name, baseUrl: baseUrl, expect: 400);
        (await Directory.ListAsync(CancellationToken.None)).Where(p => p.Source == "stored").ShouldBeEmpty();
    }

    [Fact]
    public async Task an_unknown_kind_is_rejected()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await PutAsync(admin, "deepseek", new { kind = "echo", baseUrl = StubUrl, apiKey = Key }, 400);
    }

    [Fact]
    public async Task members_cannot_read_or_change_provider_settings()
    {
        var fam = await f.FamilyAsync();
        await SaveAsync(fam.Jeff);

        await GetAsync(fam.Amanda, "/api/admin/provider-settings", 403);
        await SaveAsync(fam.Amanda, expect: 403);
        await DeleteAsync(fam.Amanda, "deepseek", 403);
        (await Directory.FindAsync("deepseek", CancellationToken.None)).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_provider_in_use_cannot_be_deleted()
    {
        var fam = await f.FamilyAsync();
        await SaveAsync(fam.Jeff);
        await UseProviderAsync(fam.Jeff, "deepseek");

        await DeleteAsync(fam.Jeff, "deepseek", 409);
        (await Directory.FindAsync("deepseek", CancellationToken.None)).ShouldNotBeNull();

        await UseProviderAsync(fam.Jeff, "echo");
        await DeleteAsync(fam.Jeff, "deepseek", 204);
        (await Directory.FindAsync("deepseek", CancellationToken.None)).ShouldBeNull();
        await DeleteAsync(fam.Jeff, "deepseek", 404);
    }

    [Fact]
    public async Task a_provider_named_only_as_a_backup_cannot_be_deleted()
    {
        var fam = await f.FamilyAsync();
        await SaveAsync(fam.Jeff);
        // Its own provider stays echo: only the backup names deepseek.
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var agent = (await session.LoadAsync<Meshstead.Agents.AgentDefinition>("jules")).ShouldNotBeNull();
            agent.Fallbacks = [new Meshstead.Agents.ProviderChoice("deepseek", "m")];
            session.Store(agent);
            await session.SaveChangesAsync();
        }

        (await DeleteAsync(fam.Jeff, "deepseek", 409)).ShouldContain("is in use by");
        (await Directory.FindAsync("deepseek", CancellationToken.None)).ShouldNotBeNull();
    }

    /// <summary>A family whose agent uses a stored provider that answers 401 and quotes the key back.</summary>
    private async Task<Family> FamilyOnAKeyQuotingProviderAsync()
    {
        var fam = await f.FamilyAsync();
        await SaveAsync(fam.Jeff);
        f.Provider.Answer(HttpStatusCode.Unauthorized, QuotesTheKey);
        await UseProviderAsync(fam.Jeff, "deepseek");
        return fam;
    }

    [Fact]
    public async Task a_provider_error_that_quotes_the_key_is_scrubbed()
    {
        var fam = await FamilyOnAKeyQuotingProviderAsync();

        var listed = await Factory.ListModelsAsync("deepseek", CancellationToken.None);
        listed.Models.ShouldBeNull();
        listed.Error.ShouldNotBeNull().ShouldContain("[key]");
        listed.Error.ShouldNotContain("SECRET");

        await using var jeff = await HubClient.ConnectAsync(f, fam.Jeff); // admin: gets the detail
        await jeff.JoinAsync(fam.PJThread);
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");

        var reason = (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnFailed>().ShouldHaveSingleItem().Reason;
        reason.ShouldContain("[key]");
        reason.ShouldNotContain("SECRET");
        var detail = (await jeff.WaitForAsync((n, _) => n == "turnFailed")).GetProperty("detail").GetString().ShouldNotBeNull();
        detail.ShouldContain("[key]");
        detail.ShouldNotContain("SECRET");
    }

    [Fact]
    public async Task the_key_never_reaches_the_logs()
    {
        var fam = await FamilyOnAKeyQuotingProviderAsync();

        await Factory.ListModelsAsync("deepseek", CancellationToken.None);
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");

        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnFailed>().ShouldHaveSingleItem();
        var logs = f.Logs.Entries;
        logs.ShouldContain(e => e.Contains("[key]"), "the failed turn's warning should be in the captured logs");
        logs.Where(e => e.Contains("SECRET")).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_key_that_can_no_longer_be_read_is_reported_not_fatal()
    {
        var fam = await f.FamilyAsync();
        await SaveAsync(fam.Jeff);
        await UseProviderAsync(fam.Jeff, "deepseek");
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var stored = (await session.LoadAsync<StoredProvider>("deepseek")).ShouldNotBeNull();
            stored.ProtectedKey = "garbage";
            session.Store(stored);
            await session.SaveChangesAsync();
        }
        const string sentence = "Provider 'deepseek' has a key that can't be read. Enter it again.";

        var view = await ViewAsync(fam.Jeff, "deepseek");
        view.GetProperty("keySet").GetBoolean().ShouldBeTrue();
        view.GetProperty("keyUnreadable").GetBoolean().ShouldBeTrue();
        (await Factory.ListModelsAsync("deepseek", CancellationToken.None)).Error.ShouldBe(sentence);

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hello");

        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnFailed>().ShouldHaveSingleItem().Reason.ShouldBe(sentence);
        (await GetAsync(fam.Jeff, "/health")).ShouldBe("ok");
        await GetAsync(fam.Jeff, "/api/admin/provider-settings");

        // Entering the key again mends it.
        await SaveAsync(fam.Jeff);
        (await ViewAsync(fam.Jeff, "deepseek")).GetProperty("keyUnreadable").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public void scrub_leaves_a_secret_under_eight_characters_alone()
    {
        ProviderErrors.Scrub("the key abc1234 is wrong", "abc1234").ShouldBe("the key abc1234 is wrong");
        ProviderErrors.Scrub("nothing to hide", null).ShouldBe("nothing to hide");
        ProviderErrors.Scrub("nothing to hide", "").ShouldBe("nothing to hide");
    }

    [Fact]
    public void scrub_replaces_every_occurrence()
    {
        ProviderErrors.Scrub($"{Key} then {Key}, and {Key}.", Key).ShouldBe("[key] then [key], and [key].");
        ProviderErrors.Scrub("the key abc12345 is wrong", "abc12345").ShouldBe("the key [key] is wrong");
    }

    /// <summary>A model that yields one update and then fails with an error that quotes the key.</summary>
    private sealed class FailsPartWay(Exception error) : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            throw error;
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "partial");
            throw error;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private static readonly ChatMessage[] Hi = [new(ChatRole.User, "hi")];

    [Fact]
    public async Task a_stream_that_fails_part_way_is_scrubbed()
    {
        var client = new ScrubbingChatClient(new FailsPartWay(new HttpRequestException($"the server said {Key}")), Key);
        var seen = new List<string>();

        var thrown = await Should.ThrowAsync<ProviderException>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync(Hi)) seen.Add(update.Text);
        });

        seen.ShouldBe(["partial"]);
        thrown.Message.ShouldBe("the server said [key]");
        thrown.InnerException.ShouldBeNull();
        thrown.Decision.ShouldBe(ErrorDecision.Retry); // decided from the original error
        thrown.ToString().ShouldNotContain("SECRET");
    }

    [Fact]
    public async Task a_failed_call_is_scrubbed()
    {
        var client = new ScrubbingChatClient(new FailsPartWay(new InvalidOperationException($"bad key {Key}")), Key);

        var thrown = await Should.ThrowAsync<ProviderException>(() => client.GetResponseAsync(Hi));

        thrown.Message.ShouldBe("bad key [key]");
        thrown.Decision.ShouldBe(ErrorDecision.Fail);
    }

    [Fact]
    public async Task cancellation_passes_through_unwrapped()
    {
        var cancelled = new OperationCanceledException("stopped");
        var client = new ScrubbingChatClient(new FailsPartWay(cancelled), Key);

        // Caught by hand: Shouldly reports a cancelled task as a new TaskCanceledException, hiding which one was thrown.
        (await ThrownBy(() => client.GetResponseAsync(Hi))).ShouldBeSameAs(cancelled);
        (await ThrownBy(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(Hi)) { }
        })).ShouldBeSameAs(cancelled);

        static async Task<Exception?> ThrownBy(Func<Task> call)
        {
            try { await call(); return null; }
            catch (Exception e) { return e; }
        }
    }

    [Fact]
    public async Task anthropic_provider_can_be_saved_resolved_and_scrubbed()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;

        await PutAsync(admin, "anthropic", new { kind = "anthropic", baseUrl = (string?)null, apiKey = Key, create = true });

        var found = (await Directory.FindAsync("anthropic", CancellationToken.None)).ShouldNotBeNull();
        found.Kind.ShouldBe(ProviderKinds.Anthropic);
        found.BaseUrl.ShouldBe("https://api.anthropic.com");
        found.ApiKey.ShouldBe(Key);

        var view = await ViewAsync(admin, "anthropic");
        view.GetProperty("kind").GetString().ShouldBe("anthropic");
        view.GetProperty("baseUrl").GetString().ShouldBe("https://api.anthropic.com");
        view.GetProperty("keyLast4").GetString().ShouldBe("7890");

        // Changing a stored provider's kind is refused.
        (await PutAsync(admin, "anthropic", new { kind = "openai-compatible", baseUrl = StubUrl, apiKey = (string?)null }, 400))
            .ShouldContain("is a different kind of provider.");

        // Changing address without re-entering the key is refused; providing the key updates the address.
        (await PutAsync(admin, "anthropic", new { kind = "anthropic", baseUrl = "https://proxy.anthropic.test/v1", apiKey = (string?)null }, 400))
            .ShouldContain(TestProviderEndpoint.StoredKeyMismatchMessage);
        await PutAsync(admin, "anthropic", new { kind = "anthropic", baseUrl = "https://proxy.anthropic.test/v1", apiKey = Key });
        (await Directory.FindAsync("anthropic", CancellationToken.None))!.BaseUrl.ShouldBe("https://proxy.anthropic.test/v1");

        // Anthropic error responses scrub the key.
        f.Provider.Answer(HttpStatusCode.Unauthorized, QuotesTheKey);
        var listed = await Factory.ListModelsAsync("anthropic", CancellationToken.None);
        listed.Models.ShouldBeNull();
        listed.Error.ShouldNotBeNull().ShouldContain("[key]");
        listed.Error.ShouldNotContain("SECRET");
    }
}
