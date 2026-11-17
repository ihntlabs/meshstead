using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Messages;
using Meshstead.Providers;
using Meshstead.Secrets;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// <c>web_fetch</c> refuses an address that carries a key this install holds, or anything shaped like a key, before
/// anything is sent: asked for directly, inside a turn, or as where a redirect points. The stored key here matches no
/// key shape, so only the exact check can find it.
/// </summary>
[Collection("meshstead")]
public class WebFetchKeyTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Key = "zq9-PLAIN-key-000111222333";
    private const string SandboxToken = "test-sandbox-token-0123456789abcdef";
    private const string Refusal = "web_fetch won't fetch an address that carries something shaped like a key or token.";

    private readonly Guid _jeff = Guid.NewGuid();
    private readonly Guid _room = Guid.NewGuid();
    private readonly Guid _thread = Guid.NewGuid();
    private readonly Guid _turn = Guid.NewGuid();

    private TestWebFetch Net => f.WebFetch;

    private async Task StoreProviderKeyAsync()
    {
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(new StoredProvider { Id = "deepseek", Kind = "openai-compatible", BaseUrl = "https://provider.test/v1", ProtectedKey = protector.Protect(Key) });
        await session.SaveChangesAsync();
    }

    /// <summary>A public host that would answer: had the check not stopped it, the fetch would have been sent.</summary>
    private void PublicHostAnswers()
    {
        Net.Resolver.Answer("x.example", "93.184.216.34");
        Net.Resolver.Answer("ok.example", "93.184.216.34");
    }

    /// <summary>
    /// A call whose address the turn had seen (Task 17: it is listed in <see cref="ExecuteTool.SeenUrls"/>), so that only the
    /// key check can stop it: a seen address carrying a key is still refused.
    /// </summary>
    private ExecuteTool Call(string url) =>
        new(_thread, _turn, 1, new ToolCall("call_1", "web_fetch", JsonSerializer.Serialize(new { url })),
            new TurnContextWire(Guid.NewGuid(), _room, _thread, _jeff, [_jeff], "jules", _turn),
            DateTimeOffset.UtcNow.AddMinutes(1), false, null, SeenUrls: UrlText.Normalize(url) is { } seen ? [seen] : []);

    private async Task<(ToolExecuted Reply, ITrackedSession Tracked)> FetchAsync(string url)
    {
        await f.EnsureThreadAsync(_thread);
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(45)).InvokeMessageAndWaitAsync(Call(url));
        var all = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).ToList();
        all.OfType<ToolApprovalNeeded>().ShouldBeEmpty("nobody is asked to approve a refused call");
        return (all.OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem(), tracked);
    }

    private void NothingWasSent()
    {
        Net.Web.Requests.ShouldBeEmpty();
        Net.Dialled.ShouldBeEmpty();
        Net.Resolver.Lookups.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("query")]
    [InlineData("path")]
    [InlineData("fragment")]
    [InlineData("percent-encoded")]
    [InlineData("base64")]
    public async Task a_url_carrying_a_stored_provider_key_is_refused(string where)
    {
        await StoreProviderKeyAsync();
        PublicHostAnswers();
        var url = where switch
        {
            "query" => $"https://x.example/search?api_key={Key}",
            "path" => $"https://x.example/k/{Key}/page",
            "fragment" => $"https://x.example/page#{Key}",
            "percent-encoded" => $"https://x.example/?k={string.Concat(Encoding.UTF8.GetBytes(Key).Select(b => $"%{b:X2}"))}",
            "base64" => $"https://x.example/?k={Convert.ToBase64String(Encoding.UTF8.GetBytes(Key))}",
            _ => throw new ArgumentOutOfRangeException(nameof(where)),
        };

        var (reply, _) = await FetchAsync(url);

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe(Refusal);
        NothingWasSent();
    }

    [Fact]
    public async Task a_url_carrying_a_stored_provider_key_is_refused_even_when_it_appeared_verbatim()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["web_fetch"]);
        await StoreProviderKeyAsync();
        PublicHostAnswers();
        var url = $"https://x.example/search?api_key={Key}";
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "web_fetch", JsonSerializer.Serialize(new { url }))]), new FakeStep("done"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, $"Can you fetch {url} for me?");

        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<ApprovalRequested>().ShouldBeEmpty("a refused call shows no approval card");
        var completed = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        completed.Outcome.ShouldBe(ToolOutcome.Failed);
        completed.Content.ShouldBe(Refusal);
        NothingWasSent();
    }

    [Fact]
    public async Task a_key_shaped_address_is_refused_with_no_stored_key_at_all()
    {
        PublicHostAnswers();

        var (reply, _) = await FetchAsync("https://x.example/?aws=AK" + "IAIOSFODNN7EXAMPLE");

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe(Refusal);
        NothingWasSent();
    }

    [Fact]
    public async Task a_redirect_to_a_key_carrying_address_is_not_followed()
    {
        await StoreProviderKeyAsync();
        PublicHostAnswers();
        Net.Web.Redirect("ok.example", "/", $"/collect?k={Key}");
        Net.Web.Page("ok.example", $"/collect?k={Key}", "text/plain", "collected");

        var (reply, _) = await FetchAsync("http://ok.example/");

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe(Refusal);
        Net.Web.Requests.ShouldHaveSingleItem().ShouldBe("ok.example /");
    }

    [Fact]
    public async Task the_refusal_and_the_logs_never_quote_the_address_or_the_key()
    {
        await StoreProviderKeyAsync();
        PublicHostAnswers();
        Net.Web.Redirect("ok.example", "/", $"https://x.example/r?k={Key}");

        var asked = $"https://x.example/s?k={Key}";
        var (direct, _) = await FetchAsync(asked);
        var (redirected, _) = await FetchAsync("http://ok.example/");

        foreach (var reply in new[] { direct, redirected })
        {
            reply.Content.ShouldBe(Refusal);
            reply.Content.ShouldNotContain(Key);
            reply.Content.ShouldNotContain("x.example");
        }
        var logs = f.Logs.Entries;
        logs.ShouldNotBeEmpty("the host logs while handling the calls, so an empty capture would prove nothing");
        logs.ShouldAllBe(e => !e.Contains(Key) && !e.Contains("x.example/s") && !e.Contains("x.example/r"));
    }

    [Fact]
    public async Task the_sandbox_token_counts_as_a_key()
    {
        PublicHostAnswers();

        var (reply, _) = await FetchAsync($"https://x.example/?t={SandboxToken}");

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe(Refusal);
        reply.Content.ShouldNotContain(SandboxToken);
        NothingWasSent();
    }
}
