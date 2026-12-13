using System.Diagnostics;
using System.Text.Json;
using Meshstead.Orgs;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Web.Admin;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The org's web search setting, <c>GET</c> and <c>PUT /api/admin/search</c>: an admin chooses Brave (with a key) or a SearXNG
/// server, or turns search off. The key is stored encrypted and is never sent back, in any answer, log line or span; only an
/// admin may read or change the setting.
/// </summary>
[Collection("meshstead")]
public class AdminSearchTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        f.Ha.Resolver.Answer("searxng", "172.18.0.5");
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>A test key, not a real one, shaped like no well-known key, so only an exact search for it can find it.</summary>
    private const string Key = "wx7-PLAIN-search-444555666777";
    private const string Route = "/api/admin/search";
    private const string Searx = "http://searxng:8080";

    private async Task<string> PutAsync(Guid person, object body, int expect = 204)
    {
        var r = await f.Host.Scenario(s =>
        {
            s.AsPerson(person);
            s.Put.Json(body).ToUrl(Route);
            s.StatusCodeShouldBe(expect);
        });
        return await r.ReadAsTextAsync();
    }

    private Task<string> BraveAsync(Guid admin, string? key = Key, int expect = 204) =>
        PutAsync(admin, new { kind = "brave", apiKey = key }, expect);

    private async Task<string> GetAsync(Guid person, int expect = 200)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url(Route); s.StatusCodeShouldBe(expect); });
        return await r.ReadAsTextAsync();
    }

    private async Task<JsonElement> ViewAsync(Guid admin)
    {
        using var json = JsonDocument.Parse(await GetAsync(admin));
        return json.RootElement.Clone();
    }

    private async Task<Guid> OrgOfAsync(Guid person)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<Person>(person)).ShouldNotBeNull().OrgId;
    }

    private async Task<SearchSetting?> StoredAsync(Guid admin)
    {
        var org = await OrgOfAsync(admin);
        await using var q = f.Query();
        return await q.LoadAsync<SearchSetting>(org);
    }

    private static string? Text(JsonElement view, string name) =>
        view.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Every piece of the key 8 characters long, the shortest a held secret is looked for by.</summary>
    private static IEnumerable<string> Pieces() =>
        Enumerable.Range(0, Key.Length - SecretForms.MinLength + 1).Select(start => Key.Substring(start, SecretForms.MinLength));

    private static void HoldsNoPartOfTheKey(string text, string where)
    {
        foreach (var piece in Pieces()) text.ShouldNotContain(piece, Case.Sensitive, $"{where} holds a piece of the key");
    }

    private ISecretProtector Protector => f.Host.Services.GetRequiredService<ISecretProtector>();

    [Fact]
    public async Task with_nothing_set_search_is_off()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;

        var view = await ViewAsync(admin);

        Text(view, "kind").ShouldBe("off");
        Text(view, "url").ShouldBeNull();
        view.GetProperty("keySet").GetBoolean().ShouldBeFalse();
        Text(view, "keyLast4").ShouldBeNull();
        (await StoredAsync(admin)).ShouldBeNull();
    }

    [Fact]
    public async Task an_admin_sets_brave_and_the_answer_never_holds_the_key()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;

        var bodies = new List<(string Where, string Body)> { ("the PUT", await BraveAsync(admin)) };
        var stored = (await StoredAsync(admin)).ShouldNotBeNull();
        var encrypted = stored.ProtectedKey.ShouldNotBeNull();
        bodies.Add(("the GET", await GetAsync(admin)));
        // A refused PUT that carries the key: its problem holds the sentence, never the key.
        bodies.Add(("a refused PUT", await PutAsync(admin, new { kind = "searxng", url = "ftp://x", apiKey = Key }, 400)));
        bodies.Add(("a refused kind", await PutAsync(admin, new { kind = Key, apiKey = Key }, 400)));

        foreach (var (where, body) in bodies)
        {
            HoldsNoPartOfTheKey(body, where);
            body.ShouldNotContain(encrypted, Case.Sensitive, $"{where} holds the encrypted key");
        }
        var view = await ViewAsync(admin);
        Text(view, "kind").ShouldBe("brave");
        Text(view, "url").ShouldBeNull();
        view.GetProperty("keySet").GetBoolean().ShouldBeTrue();
        Text(view, "keyLast4").ShouldBe("6777");
        view.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ShouldBe(["keyLast4", "keySet", "kind", "url"]);
    }

    [Fact]
    public async Task the_stored_key_is_encrypted()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await BraveAsync(admin);

        var org = await OrgOfAsync(admin);
        await using var q = f.Query();
        var raw = (await q.Json.FindByIdAsync<SearchSetting>(org)).ShouldNotBeNull();
        HoldsNoPartOfTheKey(raw, "the stored row");
        var stored = (await q.LoadAsync<SearchSetting>(org)).ShouldNotBeNull();
        // The key is there, as ciphertext that this install can read back: the row is not simply missing it.
        Protector.TryUnprotect(stored.ProtectedKey.ShouldNotBeNull(), out var key).ShouldBeTrue();
        key.ShouldBe(Key);
        stored.KeyLast4.ShouldBe("6777");
        stored.Kind.ShouldBe("brave");
        stored.UpdatedBy.ShouldBe(admin);
    }

    [Fact]
    public async Task an_empty_key_keeps_the_stored_one()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await BraveAsync(admin);

        await BraveAsync(admin, key: null);
        await BraveAsync(admin, key: "");
        await BraveAsync(admin, key: "   ");

        var stored = (await StoredAsync(admin)).ShouldNotBeNull();
        Protector.TryUnprotect(stored.ProtectedKey.ShouldNotBeNull(), out var key).ShouldBeTrue();
        key.ShouldBe(Key);
        Text(await ViewAsync(admin), "keyLast4").ShouldBe("6777");

        // A new key replaces it.
        await BraveAsync(admin, key: "another-test-key-0000");
        Protector.TryUnprotect((await StoredAsync(admin))!.ProtectedKey!, out var replaced).ShouldBeTrue();
        replaced.ShouldBe("another-test-key-0000");
    }

    [Fact]
    public async Task switching_to_searxng_clears_the_key()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await BraveAsync(admin);

        // A key sent with SearXNG is not kept either.
        await PutAsync(admin, new { kind = "searxng", url = Searx, apiKey = Key });

        var stored = (await StoredAsync(admin)).ShouldNotBeNull();
        stored.Kind.ShouldBe("searxng");
        stored.Url.ShouldBe(Searx);
        stored.ProtectedKey.ShouldBeNull();
        stored.KeyLast4.ShouldBeNull();
        var view = await ViewAsync(admin);
        Text(view, "kind").ShouldBe("searxng");
        Text(view, "url").ShouldBe(Searx);
        view.GetProperty("keySet").GetBoolean().ShouldBeFalse();
        Text(view, "keyLast4").ShouldBeNull();
        var secret = f.Host.Services.GetServices<IKnownSecrets>().OfType<SearchKeySecret>().ShouldHaveSingleItem();
        (await secret.ListAsync(CancellationToken.None)).ShouldBeEmpty();

        // The old key is gone: Brave needs one again.
        (await BraveAsync(admin, key: null, expect: 400)).ShouldContain("Brave needs an API key.");
        // And going back to Brave leaves no SearXNG address behind.
        await BraveAsync(admin);
        (await StoredAsync(admin)).ShouldNotBeNull().Url.ShouldBeNull();
    }

    [Fact]
    public async Task off_deletes_the_setting()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await PutAsync(admin, new { kind = "off" }); // nothing to delete yet
        await BraveAsync(admin);
        (await StoredAsync(admin)).ShouldNotBeNull();

        await PutAsync(admin, new { kind = "off" });

        (await StoredAsync(admin)).ShouldBeNull();
        Text(await ViewAsync(admin), "kind").ShouldBe("off");
    }

    public static TheoryData<string?, string?, string?, string> BadBodies => new()
    {
        { "google", null, Key, "Choose Brave, SearXNG or off." },
        { "Brave", null, Key, "Choose Brave, SearXNG or off." },
        { "", null, Key, "Choose Brave, SearXNG or off." },
        { null, null, Key, "Choose Brave, SearXNG or off." },
        { "brave", null, null, "Brave needs an API key." },
        { "brave", null, "  ", "Brave needs an API key." },
        { "brave", null, "1234567", "A key is at least 8 characters." },
        { "brave", null, "test key 444555666", KeyCharacters },
        { "brave", null, "test-key\t444555666", KeyCharacters },
        { "brave", null, "test-key\u00a0444555666", KeyCharacters },
        { "brave", null, "test-key-\u00e9-444555666", KeyCharacters },
        { "searxng", null, null, AddressSentence },
        { "searxng", "  ", null, AddressSentence },
        { "searxng", "searxng:8080", null, AddressSentence },
        { "searxng", "/search", null, AddressSentence },
        { "searxng", "ftp://searxng", null, AddressSentence },
        { "searxng", "http://searxng:8080/?token=x", null, AddressSentence },
        { "searxng", "http://searxng:8080/?", null, AddressSentence },
        { "searxng", "http://searxng:8080/#x", null, AddressSentence },
        { "searxng", "http://name@searxng:8080", null, AddressSentence },
        { "searxng", "http://@searxng:8080", null, AddressSentence }, // an empty name: only the "@" refusal sees it
    };

    private const string KeyCharacters = "A key holds only letters, digits and symbols, with no spaces.";

    private const string AddressSentence =
        "A SearXNG server's address is a full http or https address, with no name, password, query or fragment in it.";

    [Theory]
    [MemberData(nameof(BadBodies))]
    public async Task each_bad_body_gets_its_sentence(string? kind, string? url, string? key, string sentence)
    {
        var admin = (await f.SetupOrgAsync()).PersonId;

        using var problem = JsonDocument.Parse(await PutAsync(admin, new { kind, url, apiKey = key }, 400));

        problem.RootElement.GetProperty("title").GetString().ShouldBe(sentence);
        problem.RootElement.GetProperty("status").GetInt32().ShouldBe(400);
        (await StoredAsync(admin)).ShouldBeNull();
    }

    [Theory]
    [InlineData("http://admin:hunter22pass@searxng:8080")]
    [InlineData("https://:hunter22pass@searxng:8080/sx")]
    [InlineData("http://admin%3Ahunter22pass@searxng:8080")]
    public async Task a_searxng_address_with_a_password_is_refused(string url)
    {
        var admin = (await f.SetupOrgAsync()).PersonId;

        var body = await PutAsync(admin, new { kind = "searxng", url }, 400);

        JsonDocument.Parse(body).RootElement.GetProperty("title").GetString().ShouldBe(AddressSentence);
        body.ShouldNotContain("hunter22pass");
        (await StoredAsync(admin)).ShouldBeNull();
        (await GetAsync(admin)).ShouldNotContain("hunter22pass");

        // Control: the same server with nothing in its address but the host, a port and a path is stored and shown.
        await PutAsync(admin, new { kind = "searxng", url = "https://searxng:8080/sx" });
        Text(await ViewAsync(admin), "url").ShouldBe("https://searxng:8080/sx");
    }

    [Fact]
    public void the_put_body_never_prints_its_key()
    {
        new PutSearch("brave", null, Key).ToString().ShouldNotContain(Key);
        var setting = new SearchSetting { Kind = "brave", ProtectedKey = "the-encrypted-form-of-the-key", KeyLast4 = "6777" };
        setting.ToString().ShouldNotContain("the-encrypted-form-of-the-key");
        // Control: what may be printed is printed, so the records were not simply emptied.
        setting.ToString().ShouldContain("brave");
        new PutSearch("searxng", Searx, null).ToString().ShouldContain(Searx);
    }

    [Fact]
    public async Task no_log_line_holds_the_key()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        f.Logs.Clear();
        using var recording = f.Spans.Record();

        await BraveAsync(admin);
        await GetAsync(admin);
        await PutAsync(admin, new { kind = "searxng", url = "http://name:pass@x", apiKey = Key }, 400);
        await BraveAsync(admin, key: "short", expect: 400);

        var logs = f.Logs.Entries;
        logs.ShouldNotBeEmpty("the host logs while handling the requests, so an empty capture would prove nothing");
        foreach (var entry in logs) HoldsNoPartOfTheKey(entry, "a log line");

        static bool IsAPut(Activity span) => span.Kind == ActivityKind.Server && (string?)span.GetTagItem("http.route") == Route
            && (string?)span.GetTagItem("http.request.method") == "PUT";
        var spans = await recording.UntilAsync(s => s.Count(IsAPut) >= 3, "the three PUTs' spans");
        foreach (var span in spans)
        foreach (var text in Everything(span))
            HoldsNoPartOfTheKey(text, $"span {span.DisplayName}");
    }

    [Fact]
    public async Task a_member_can_neither_read_nor_change_it()
    {
        var fam = await f.FamilyAsync();
        await BraveAsync(fam.Jeff);

        // The admin policy refuses before the endpoint runs: an empty 403, with nothing of the setting in it.
        (await GetAsync(fam.Amanda, 403)).ShouldBeEmpty();
        (await GetAsync(fam.Gus, 403)).ShouldBeEmpty();
        await PutAsync(fam.Amanda, new { kind = "off" }, 403);
        await PutAsync(fam.Amanda, new { kind = "brave", apiKey = "a-members-test-key-000" }, 403);
        await PutAsync(fam.Gus, new { kind = "searxng", url = Searx }, 403);

        var stored = (await StoredAsync(fam.Jeff)).ShouldNotBeNull();
        stored.Kind.ShouldBe("brave");
        Protector.TryUnprotect(stored.ProtectedKey!, out var key).ShouldBeTrue();
        key.ShouldBe(Key);
        // Control: the admin can.
        Text(await ViewAsync(fam.Jeff), "kind").ShouldBe("brave");
    }

    /// <summary>A second org, with an admin of its own, stored as the setup would leave it (as JobEndpointTests makes one).</summary>
    private async Task<(Guid Org, Guid Admin)> OtherOrgAsync()
    {
        var (org, admin) = (Guid.NewGuid(), Guid.NewGuid());
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(new Organization { Id = org, Name = "Other org" });
        session.Store(new Person { Id = admin, OrgId = org, Role = OrgRole.Admin, DisplayName = "Other admin" });
        await session.SaveChangesAsync();
        return (org, admin);
    }

    [Fact]
    public async Task the_setting_is_the_callers_own_orgs_only()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        await BraveAsync(admin);
        var (otherOrg, otherAdmin) = await OtherOrgAsync();

        // Another org's admin sees no setting of theirs, and nothing of this one.
        var seen = await GetAsync(otherAdmin);
        Text(JsonDocument.Parse(seen).RootElement, "kind").ShouldBe("off");
        seen.ShouldNotContain("6777");
        // They can't keep this org's key as their own: their org has none.
        (await BraveAsync(otherAdmin, key: null, expect: 400)).ShouldContain("Brave needs an API key.");
        // Turning their search off, or choosing a server, changes only their own org.
        await PutAsync(otherAdmin, new { kind = "off" });
        await PutAsync(otherAdmin, new { kind = "searxng", url = Searx });

        await using var q = f.Query();
        var mine = (await q.LoadAsync<SearchSetting>(await OrgOfAsync(admin))).ShouldNotBeNull();
        mine.Kind.ShouldBe("brave");
        Protector.TryUnprotect(mine.ProtectedKey.ShouldNotBeNull(), out var key).ShouldBeTrue();
        key.ShouldBe(Key);
        var theirs = (await q.LoadAsync<SearchSetting>(otherOrg)).ShouldNotBeNull();
        theirs.Kind.ShouldBe("searxng");
        theirs.ProtectedKey.ShouldBeNull();
        Text(await ViewAsync(admin), "kind").ShouldBe("brave");
    }

    [Fact]
    public async Task who_and_when_are_the_latest_saves()
    {
        var admin = (await f.SetupOrgAsync()).PersonId;
        var second = (await f.AddPersonAsync(admin, "Second admin", OrgRole.Admin)).PersonId;
        await BraveAsync(admin);
        var first = (await StoredAsync(admin)).ShouldNotBeNull();
        first.UpdatedBy.ShouldBe(admin);

        f.Clock.Advance(TimeSpan.FromHours(3));
        var before = f.Clock.GetUtcNow();
        await BraveAsync(second, key: null);
        var after = f.Clock.GetUtcNow();

        var saved = (await StoredAsync(admin)).ShouldNotBeNull();
        saved.UpdatedBy.ShouldBe(second);
        // Stored to the microsecond: allow for the rounding.
        saved.UpdatedAt.ShouldBeInRange(before.AddMilliseconds(-1), after.AddMilliseconds(1));
        saved.UpdatedAt.ShouldBeGreaterThan(first.UpdatedAt.AddHours(2));
    }

    /// <summary>Every piece of text a span would be exported with: its names, status, tags, events, links and baggage.</summary>
    private static IEnumerable<string> Everything(Activity span) =>
        new[] { span.DisplayName, span.OperationName, span.StatusDescription ?? "" }
            .Concat(span.TagObjects.SelectMany(t => new[] { t.Key, t.Value?.ToString() ?? "" }))
            .Concat(span.Events.SelectMany(e => new[] { e.Name }.Concat(e.Tags.SelectMany(t => new[] { t.Key, t.Value?.ToString() ?? "" }))))
            .Concat(span.Links.SelectMany(l => (l.Tags ?? []).SelectMany(t => new[] { t.Key, t.Value?.ToString() ?? "" })))
            .Concat(span.Baggage.SelectMany(b => new[] { b.Key, b.Value ?? "" }));
}
