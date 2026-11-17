using System.Text;
using System.Text.Json;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Search;
using Meshstead.Secrets;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The org's search key is a held secret (<see cref="SearchKeySecret"/>): the agent takes it out of a call's arguments before
/// any tool sees the call, and <c>web_fetch</c> refuses an address that carries it, before anything is sent. The key here is
/// shaped like no well-known key, so only the exact check can find it.
/// </summary>
[Collection("meshstead")]
public class SearchKeySecretTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>A test key, not a real one.</summary>
    private const string Key = "wx7-PLAIN-search-444555666777";

    private readonly Guid _person = Guid.NewGuid();
    private readonly Guid _room = Guid.NewGuid();
    private readonly Guid _thread = Guid.NewGuid();

    private ISecretProtector Protector => f.Host.Services.GetRequiredService<ISecretProtector>();

    /// <summary>Stores an org's search setting as the admin route would: Brave, with <paramref name="protectedKey"/>.</summary>
    private async Task StoreAsync(Guid org, string? protectedKey, string kind = SearchSetting.Brave)
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(new SearchSetting { Id = org, Kind = kind, ProtectedKey = protectedKey, Url = kind == SearchSetting.Searxng ? "http://searxng:8080" : null });
        await session.SaveChangesAsync();
    }

    private Task StoreKeyAsync(Guid org) => StoreAsync(org, Protector.Protect(Key));

    private static void HoldsNoPartOfTheKey(string text)
    {
        for (var start = 0; start + SecretForms.MinLength <= Key.Length; start++)
            text.ShouldNotContain(Key.Substring(start, SecretForms.MinLength), Case.Sensitive);
    }

    /// <summary>
    /// A <c>web_fetch</c> call for <paramref name="url"/>, sent directly with no agent in between (so nothing has scrubbed it), whose
    /// address the turn had seen: only the key check can stop it.
    /// </summary>
    private async Task<ToolExecuted> FetchAsync(string url)
    {
        await f.EnsureThreadAsync(_thread);
        var turn = Guid.NewGuid();
        var call = new ExecuteTool(_thread, turn, 1, new ToolCall("call_1", "web_fetch", JsonSerializer.Serialize(new { url })),
            new TurnContextWire(Guid.NewGuid(), _room, _thread, _person, [_person], "jules", turn),
            DateTimeOffset.UtcNow.AddMinutes(1), false, null, SeenUrls: [UrlText.Normalize(url)!]);
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(45)).InvokeMessageAndWaitAsync(call);
        var all = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).ToList();
        all.OfType<ToolApprovalNeeded>().ShouldBeEmpty("nobody is asked to approve this call");
        return all.OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task web_fetch_refuses_an_address_carrying_the_search_key()
    {
        var url = $"http://x.example/collect?d={Key}"; // plain http: the test web answers on loopback, without TLS
        f.WebFetch.Resolver.Answer("x.example", "93.184.216.34");
        f.WebFetch.Web.Page("x.example", $"/collect?d={Key}", "text/plain", "collected");
        // Nothing about the address looks like a key: only the search key itself, held, can stop it.
        KeyShapes.Carries(url, []).ShouldBeFalse();

        // Control: with no search setting, the same call is fetched.
        (await FetchAsync(url)).Outcome.ShouldBe(ToolOutcome.Succeeded);
        f.WebFetch.Web.Requests.ShouldHaveSingleItem();
        f.WebFetch.Reset();
        f.WebFetch.Resolver.Answer("x.example", "93.184.216.34");
        f.WebFetch.Web.Page("x.example", $"/collect?d={Key}", "text/plain", "collected");

        await StoreKeyAsync(Guid.NewGuid());
        var reply = await FetchAsync(url);

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe(WebFetchTool.CarriesAKey);
        HoldsNoPartOfTheKey(reply.Content);
        f.WebFetch.Web.Requests.ShouldBeEmpty();
        f.WebFetch.Dialled.ShouldBeEmpty();
        f.WebFetch.Resolver.Lookups.ShouldBeEmpty();
        foreach (var entry in f.Logs.Entries) HoldsNoPartOfTheKey(entry);
    }

    [Fact]
    public async Task a_call_carrying_the_search_key_is_scrubbed_before_any_tool_sees_it()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["fake_search"]);
        await using (var q = f.Query())
            await StoreKeyAsync((await q.LoadAsync<Meshstead.Orgs.Person>(fam.Jeff)).ShouldNotBeNull().OrgId);
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Key));
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "fake_search", JsonSerializer.Serialize(new { query = $"find {Key} and {b64}" }))]));
        f.Model.Reply = _ => "all done";

        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "Do the thing.");

        var execute = tracked.Sent.AllMessages().Concat(tracked.Received.AllMessages()).OfType<ExecuteTool>().First(m => m.Call.CallId == "c1");
        var wire = Encoding.UTF8.GetString(new WolverineOptions().DefaultSerializer.Write(new Envelope(execute)));
        HoldsNoPartOfTheKey(wire);
        wire.ShouldNotContain(b64[..^2], Case.Sensitive);
        execute.Call.ArgumentsJson.ShouldContain(SecretForms.Removed);
        // The tool ran on the scrubbed arguments, and only those.
        var given = f.Tools.FakeSearch.LastArguments.ShouldNotBeNull();
        given.ShouldBe(execute.Call.ArgumentsJson);
        HoldsNoPartOfTheKey(given);
        var events = await f.ThreadEventsAsync(fam.PJThread);
        HoldsNoPartOfTheKey(events.OfType<TurnStepDecided>().First().Calls.ShouldHaveSingleItem().ArgumentsJson);
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        // The next step's prompt carries the call as stored: scrubbed.
        f.Model.Calls[^1].Everything().ShouldAllBe(t => !t.Contains(Key));
        foreach (var entry in f.Logs.Entries) HoldsNoPartOfTheKey(entry);
    }

    [Fact]
    public async Task an_undecryptable_key_is_left_out_and_does_not_throw()
    {
        await StoreAsync(Guid.NewGuid(), "not-a-protected-key");
        await StoreAsync(Guid.NewGuid(), null, SearchSetting.Searxng);
        await StoreKeyAsync(Guid.NewGuid());
        var secret = f.Host.Services.GetServices<IKnownSecrets>().OfType<SearchKeySecret>().ShouldHaveSingleItem();

        (await secret.ListAsync(CancellationToken.None)).ShouldBe([Key]);
    }
}
