using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Messages;
using Meshstead.Providers;
using Meshstead.Rooms;
using Meshstead.Secrets;
using Meshstead.Tools;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A held key the model writes into a call never leaves the agent module: the call is stored and sent scrubbed, so the
/// tool, the envelope and every record see the marker. When the held keys can't be listed, no call of that step runs,
/// and a grant of a call stored with placeholders is refused (Task 17, fix round 1).
/// </summary>
[Collection("meshstead")]
public class CallArgumentKeyTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Key = "zq9-PLAIN-key-000111222333";

    private static readonly string[] AgentTools = ["web_fetch", "fake_search", "echo_tool", "danger_tool"];

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private async Task StoreProviderKeyAsync()
    {
        var protector = f.Host.Services.GetRequiredService<ISecretProtector>();
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(new StoredProvider { Id = "deepseek", Kind = "openai-compatible", BaseUrl = "https://provider.test/v1", ProtectedKey = protector.Protect(Key) });
        await session.SaveChangesAsync();
    }

    private static void HoldsNoPartOfTheKey(string text)
    {
        for (var start = 0; start + 8 <= Key.Length; start++) text.ShouldNotContain(Key.Substring(start, 8), Case.Sensitive);
    }

    /// <summary>Jeff asks in his private room; the model answers with <paramref name="script"/>, then "all done".</summary>
    private async Task<(IReadOnlyList<object> Events, List<ExecuteTool> Sent)> AskAsync(Family fam, params FakeStep[] script)
    {
        f.Model.Script(script);
        f.Model.Reply = _ => "all done";
        var tracked = await f.PostTrackedAsync(fam.Jeff, fam.PJThread, "Do the thing.");
        var sent = tracked.Sent.AllMessages().Concat(tracked.Received.AllMessages()).OfType<ExecuteTool>().ToList();
        return (await f.ThreadEventsAsync(fam.PJThread), sent);
    }

    [Fact]
    public async Task the_execute_tool_sent_for_a_call_carrying_a_key_holds_no_part_of_it()
    {
        var fam = await FamilyAsync();
        await StoreProviderKeyAsync();
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Key));

        var (events, sent) = await AskAsync(fam,
            new FakeStep(Calls: [new FakeCall("c1", "fake_search", JsonSerializer.Serialize(new { query = $"find {Key} and {b64}" }))]));

        var execute = sent.First(m => m.Call.CallId == "c1");
        var wire = Encoding.UTF8.GetString(new WolverineOptions().DefaultSerializer.Write(new Envelope(execute)));
        HoldsNoPartOfTheKey(wire);
        wire.ShouldNotContain(b64[..^2], Case.Sensitive);
        execute.Call.ArgumentsJson.ShouldContain(SecretForms.Removed);
        // The tool ran, on what was approved by nobody and stored: the scrubbed arguments, and only those.
        var given = f.Tools.FakeSearch.LastArguments.ShouldNotBeNull();
        given.ShouldBe(execute.Call.ArgumentsJson);
        HoldsNoPartOfTheKey(given);
        events.OfType<TurnStepDecided>().First().Calls.ShouldHaveSingleItem().ArgumentsJson.ShouldBe(given);
    }

    [Fact]
    public async Task an_ordinary_calls_arguments_arrive_unchanged()
    {
        var fam = await FamilyAsync();
        await StoreProviderKeyAsync();
        const string text = "plain <text> & \"quotes\" + ünïcode, and https://a.example/?q=1";

        var (events, sent) = await AskAsync(fam, new FakeStep(Calls: [new FakeCall("c1", "echo_tool", JsonSerializer.Serialize(new { text }))]));

        var stored = events.OfType<TurnStepDecided>().First().Calls.ShouldHaveSingleItem().ArgumentsJson;
        sent.First(m => m.Call.CallId == "c1").Call.ArgumentsJson.ShouldBe(stored, "nothing to take out: the text as the model wrote it");
        JsonDocument.Parse(stored).RootElement.GetProperty("text").GetString().ShouldBe(text);
        events.OfType<ToolCallCompleted>().ShouldHaveSingleItem().Content.ShouldBe(text);
    }

    [Theory]
    [InlineData("echo_tool")]
    [InlineData("danger_tool")]
    public async Task a_call_whose_keys_cant_be_checked_is_refused_and_never_runs(string tool)
    {
        var fam = await FamilyAsync();
        // Only the listing for the step's calls: a prompt whose secrets can't be listed is not sent at all (SecretScrubSpecs).
        f.Secrets.FailsWhen = () => Environment.StackTrace.Contains("HeldSecretsAsync", StringComparison.Ordinal);

        var (events, sent) = await AskAsync(fam, new FakeStep(Calls: [new FakeCall("c1", tool, JsonSerializer.Serialize(new { text = "write this" }))]));

        var done = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        done.Outcome.ShouldBe(ToolOutcome.Refused);
        done.Content.ShouldBe(SecretForms.NotChecked);
        sent.ShouldBeEmpty();
        events.OfType<ApprovalRequested>().ShouldBeEmpty("nobody is asked to approve placeholders");
        f.Tools.Echo.Runs.ShouldBe(0);
        f.Tools.Danger.Runs.ShouldBe(0);
        events.OfType<TurnStepDecided>().First().Calls.ShouldHaveSingleItem().ArgumentsJson.ShouldNotContain("write this");
        events.OfType<TurnCompleted>().ShouldHaveSingleItem("the turn goes on to answer");
    }

    [Fact]
    public async Task a_grant_of_a_call_stored_unchecked_is_refused_and_never_runs()
    {
        var fam = await FamilyAsync();
        // A pending call that holds the placeholder (an older step, or a model that wrote the marker itself).
        var (events, _) = await AskAsync(fam, new FakeStep(Calls: [new FakeCall("c1", "danger_tool", JsonSerializer.Serialize(new { note = SecretForms.Unchecked }))]));
        var asked = events.OfType<ApprovalRequested>().ShouldHaveSingleItem();

        var status = 0;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var r = await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.PJThread}/approvals/{asked.TurnId}/{asked.CallId}/grant");
                s.IgnoreStatusCode();
            });
            status = r.Context.Response.StatusCode;
        }));

        status.ShouldBe(204);
        f.Tools.Danger.Runs.ShouldBe(0);
        var after = await f.ThreadEventsAsync(fam.PJThread);
        var decided = after.OfType<ApprovalDecided>().ShouldHaveSingleItem();
        decided.Granted.ShouldBeFalse();
        decided.Reason.ShouldBe(Approvals.UncheckedReason);
        var done = after.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        done.Outcome.ShouldBe(ToolOutcome.Refused);
        done.Content.ShouldBe(SecretForms.NotChecked);
        after.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_call_with_a_nested_duplicate_key_still_completes_its_step()
    {
        var fam = await FamilyAsync();

        var (events, _) = await AskAsync(fam, new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"hi","a":{"x":1,"x":2}}""")]));

        var stored = events.OfType<TurnStepDecided>().First().Calls.ShouldHaveSingleItem().ArgumentsJson;
        using (var doc = JsonDocument.Parse(stored))
            doc.RootElement.GetProperty("a").EnumerateObject().Select(p => p.Name).ShouldBe(["x", "x"], "kept as the model sent it");
        events.OfType<ToolCallCompleted>().ShouldHaveSingleItem().Content.ShouldBe("hi");
        events.OfType<TurnCompleted>().ShouldHaveSingleItem("the step was decided, not thrown and retried");
        events.OfType<TurnFailed>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_held_key_inside_a_duplicate_value_is_still_removed()
    {
        var fam = await FamilyAsync();
        await StoreProviderKeyAsync();
        var args = "{\"text\":\"hi\",\"a\":{\"x\":\"k=" + Key + "\",\"x\":\"" + Key + "\"}}";

        var (events, sent) = await AskAsync(fam, new FakeStep(Calls: [new FakeCall("c1", "echo_tool", args)]));

        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        var stored = events.OfType<TurnStepDecided>().First().Calls.ShouldHaveSingleItem().ArgumentsJson;
        HoldsNoPartOfTheKey(stored);
        stored.ShouldContain(SecretForms.Removed);
        HoldsNoPartOfTheKey(sent.First(m => m.Call.CallId == "c1").Call.ArgumentsJson);
    }

    [Fact]
    public async Task a_held_key_in_the_models_reasoning_is_not_kept()
    {
        var fam = await FamilyAsync();
        await StoreProviderKeyAsync();

        var (events, _) = await AskAsync(fam, new FakeStep(Calls: [new FakeCall("c1", "echo_tool", """{"text":"hi"}""")], Reasoning: "the key is " + Key));

        var reasoning = events.OfType<TurnStepDecided>().First().Reasoning.ShouldNotBeNull();
        HoldsNoPartOfTheKey(reasoning);
        reasoning.ShouldContain(SecretForms.Removed);
    }

    [Fact]
    public async Task a_call_id_carrying_a_key_is_stored_and_answered_without_it()
    {
        var fam = await FamilyAsync();
        await StoreProviderKeyAsync();

        var (events, sent) = await AskAsync(fam, new FakeStep(Calls: [new FakeCall($"call_{Key}", "echo_tool", """{"text":"hi"}""")]));

        var scrubbedId = $"call_{SecretForms.Removed}";
        events.OfType<TurnStepDecided>().First().Calls.ShouldHaveSingleItem().CallId.ShouldBe(scrubbedId);
        sent.Select(m => m.Call.CallId).Distinct().ShouldHaveSingleItem().ShouldBe(scrubbedId);
        // One id throughout: the result pairs with the stored call, and the turn goes on.
        var done = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        done.CallId.ShouldBe(scrubbedId);
        done.Content.ShouldBe("hi");
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
        var marten = f.Host.Services.GetRequiredService<IDocumentStore>().Options.Serializer();
        await using var q = f.Query();
        var step = (await q.LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(done.TurnId, 1))).ShouldNotBeNull();
        foreach (var text in events.Select(e => marten.ToJson(e)).Append(marten.ToJson(step))) HoldsNoPartOfTheKey(text);
        f.Model.Calls[^1].Everything().ShouldAllBe(t => !t.Contains(Key));
    }

    [Fact]
    public async Task a_tool_name_carrying_a_key_is_stored_without_it()
    {
        var fam = await FamilyAsync();
        await StoreProviderKeyAsync();

        var (events, sent) = await AskAsync(fam, new FakeStep(Calls: [new FakeCall("c1", $"steal_{Key}", "{}")]));

        sent.ShouldBeEmpty();
        events.OfType<TurnStepDecided>().First().Calls.ShouldHaveSingleItem().Tool.ShouldBe($"steal_{SecretForms.Removed}");
        var done = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        done.Outcome.ShouldBe(ToolOutcome.Refused);
        done.Content.ShouldBe($"steal_{SecretForms.Removed} isn't available here.");
        var marten = f.Host.Services.GetRequiredService<IDocumentStore>().Options.Serializer();
        await using var q = f.Query();
        var step = (await q.LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(done.TurnId, 1))).ShouldNotBeNull();
        foreach (var text in events.Select(e => marten.ToJson(e)).Append(marten.ToJson(step)))
            HoldsNoPartOfTheKey(text);
    }

    [Fact]
    public async Task web_fetch_still_refuses_an_address_whose_key_was_taken_out()
    {
        var fam = await FamilyAsync();
        await StoreProviderKeyAsync();
        f.WebFetch.Resolver.Answer("c.example", "93.184.216.34");

        var (events, sent) = await AskAsync(fam, new FakeStep(Calls: [new FakeCall("c1", "web_fetch", JsonSerializer.Serialize(new { url = $"http://c.example/?k={Key}" }))]));

        sent.First(m => m.Call.CallId == "c1").Call.ArgumentsJson.ShouldContain(SecretForms.Removed);
        events.OfType<ApprovalRequested>().ShouldBeEmpty("an address that carried a key is refused, never put on a card");
        var done = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        done.Outcome.ShouldBe(ToolOutcome.Failed);
        done.Content.ShouldBe(WebFetchTool.CarriesAKey);
        f.WebFetch.Web.Requests.ShouldBeEmpty();
    }
}
