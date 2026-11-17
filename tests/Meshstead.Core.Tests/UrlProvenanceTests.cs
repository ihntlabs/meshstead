using System.Text.Json;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;

namespace Meshstead.Core.Tests;

/// <summary>
/// Which addresses in a call's arguments the turn had seen. Only a person's message and the shown result of a tool that
/// brings addresses in from outside count; everything else the model could have fed itself.
/// </summary>
public class UrlProvenanceTests
{
    private const string Address = "https://a.example/post";

    private static readonly Guid Jeff = Guid.NewGuid();
    private static readonly Guid Turn = Guid.NewGuid();

    /// <summary><c>fake_search</c> is a source; <c>echo_tool</c> and <c>web_fetch</c>'s twin without the flag are not.</summary>
    private sealed class Catalog : IToolCatalog
    {
        public IReadOnlyList<ToolDefinition> All { get; } =
        [
            new("echo_tool", "", "{}", ToolEffect.Read, TimeSpan.FromSeconds(1)),
            new("fake_search", "", "{}", ToolEffect.Read, TimeSpan.FromSeconds(1), ProvidesAddresses: true),
        ];

        public IReadOnlyList<ToolDefinition> For(IEnumerable<string> names) => All.Where(t => names.Contains(t.Name)).ToList();
        public IReadOnlyList<string> AlwaysOffered => [];
    }

    private static readonly Catalog Tools = new();

    private static string Fetch(string url) => JsonSerializer.Serialize(new { url });

    private static MessageRecord Person(string text) =>
        new() { Id = Guid.NewGuid(), AuthorKind = AuthorKind.Person, AuthorId = Jeff.ToString(), Text = text };

    private static MessageRecord Agent(string text, string agent = "jules") =>
        new() { Id = Guid.NewGuid(), AuthorKind = AuthorKind.Agent, AuthorId = agent, Text = text };

    private static TurnStepRecord Step(string tool, string content, ToolOutcome outcome = ToolOutcome.Succeeded, bool withheld = false,
        StepCallState state = StepCallState.Done) => new()
    {
        Id = TurnStepRecord.IdFor(Turn, 1),
        TurnId = Turn,
        Step = 1,
        Agent = "jules",
        Calls = [new StepCall { CallId = "c1", Tool = tool, ArgumentsJson = "{}", State = state, Outcome = outcome, Content = content, Withheld = withheld }],
    };

    /// <summary>The turn's speaker, whom every history here is read for.</summary>
    private static readonly PersonId Speaker = new(Guid.NewGuid());

    private static List<string> Seen(string args, IReadOnlyList<MessageRecord>? history = null, IReadOnlyList<TurnStepRecord>? steps = null) =>
        UrlProvenance.Seen(args, history ?? [], steps ?? [], Tools, Speaker);

    /// <summary>A job's message of <paramref name="part"/>, acting for <paramref name="actsFor"/> (the speaker unless given).</summary>
    private static MessageRecord JobSaid(JobPart part, string text, Guid? actsFor = null) => new()
    {
        Id = Guid.NewGuid(), AuthorKind = AuthorKind.Job, AuthorId = Guid.NewGuid().ToString(), Text = text,
        Job = new JobPost(part, actsFor ?? Speaker.Value, "Page check"),
    };

    [Fact]
    public void an_address_in_a_job_trigger_for_the_speaker_is_seen_and_nowhere_else_a_job_posts()
    {
        // Scheduling S1, Task 2: the trigger is the speaker's own instruction, confirmed on the card.
        Seen(Fetch(Address), history: [JobSaid(JobPart.Trigger, $"Check {Address} each morning.")]).ShouldBe([Address]);
        // Outside content: an output post, a notice, a part-less message, and a trigger acting for someone else.
        Seen(Fetch(Address), history: [JobSaid(JobPart.Output, $"It moved to {Address}.")]).ShouldBeEmpty();
        Seen(Fetch(Address), history: [JobSaid(JobPart.Notice, $"It moved to {Address}.")]).ShouldBeEmpty();
        var partless = JobSaid(JobPart.Trigger, $"Check {Address}.");
        partless.Job = null;
        Seen(Fetch(Address), history: [partless]).ShouldBeEmpty();
        Seen(Fetch(Address), history: [JobSaid(JobPart.Trigger, $"Check {Address}.", actsFor: Guid.NewGuid())]).ShouldBeEmpty();
    }

    /// <summary>
    /// A gated job's own turn counts the addresses its trigger carries from the job's check (approved on the job's card), normalized,
    /// exactly: the same address in another spelling is one, the same host at another path is not. It counts them only when the trigger
    /// is gated, acts for the speaker, and was written by the job that set the turn going; never from a trigger in the history alone.
    /// </summary>
    [Fact]
    public void a_gated_job_turn_counts_exactly_its_own_triggers_check_addresses()
    {
        var job = Guid.NewGuid();
        MessageRecord Trigger(bool gated = true, Guid? by = null, Guid? actsFor = null) => new()
        {
            Id = Guid.NewGuid(), AuthorKind = AuthorKind.Job, AuthorId = (by ?? job).ToString(), Text = "Tell me what changed.",
            Job = new JobPost(JobPart.Trigger, actsFor ?? Speaker.Value, "Page check", Gated: gated, Fetch: ["HTTPS://A.Example:443/post"]),
        };
        List<string> SeenBy(string args, MessageRecord trigger, IReadOnlyList<Initiator>? by, IReadOnlyList<MessageRecord>? history = null) =>
            UrlProvenance.Seen(args, UrlProvenance.Sources(history ?? [], [], Tools, Speaker, trigger, by));
        IReadOnlyList<Initiator> byJob = [Initiators.Job(job)];

        SeenBy(Fetch(Address), Trigger(), byJob).ShouldBe([Address]);
        SeenBy(Fetch("https://a.example/other"), Trigger(), byJob).ShouldBeEmpty("the same host at another path is not the check's address");
        SeenBy(Fetch("https://a.example/post/more"), Trigger(), byJob).ShouldBeEmpty("nor is a longer address it is the start of");
        SeenBy(Fetch(Address), Trigger(gated: false), byJob).ShouldBeEmpty("a trigger that is not gated");
        SeenBy(Fetch(Address), Trigger(by: Guid.NewGuid()), byJob).ShouldBeEmpty("another job's trigger");
        SeenBy(Fetch(Address), Trigger(actsFor: Guid.NewGuid()), byJob).ShouldBeEmpty("a trigger acting for someone else");
        SeenBy(Fetch(Address), Trigger(), [Initiators.Person(Speaker)]).ShouldBeEmpty("a person's turn");
        SeenBy(Fetch(Address), Trigger(), [new Initiator(InitiatorKind.Job, "not-a-job")]).ShouldBeEmpty("a malformed job initiator");
        // A person's turn whose history holds the job's gated trigger: the history is no source of the check's addresses.
        var person = Person("Read it again.");
        SeenBy(Fetch(Address), person, [Initiators.Person(Speaker)], history: [Trigger(), person]).ShouldBeEmpty();
        // Nor is a link the fetched page held: job_check is not a source.
        UrlProvenance.Seen(Fetch("https://evil.example/x"), UrlProvenance.Sources([], [Step("job_check", "See https://evil.example/x")], Tools,
            Speaker, Trigger(), byJob)).ShouldBeEmpty();
    }

    [Fact]
    public void an_address_from_a_persons_message_is_seen()
    {
        Seen(Fetch(Address), history: [Person($"Can you read {Address}?")]).ShouldBe([Address]);
        Seen(Fetch(Address)).ShouldBeEmpty("with nothing in the history, the same address is composed");
    }

    [Fact]
    public void an_address_is_compared_after_normalizing_both_sides()
    {
        Seen(Fetch("HTTPS://A.Example:443/post"), history: [Person($"Can you read {Address}?")]).ShouldBe([Address]);
        Seen(Fetch(Address), history: [Person("Can you read HTTPS://A.EXAMPLE/post?")]).ShouldBe([Address]);
    }

    [Fact]
    public void an_address_from_a_source_tools_result_is_seen()
    {
        Seen(Fetch(Address), steps: [Step("fake_search", $"Results: {Address}")]).ShouldBe([Address]);
    }

    [Fact]
    public void an_address_from_a_tool_that_is_not_a_source_is_not()
    {
        Seen(Fetch(Address), steps: [Step("echo_tool", $"Results: {Address}")]).ShouldBeEmpty();
        Seen(Fetch(Address), steps: [Step("no_such_tool", $"Results: {Address}")]).ShouldBeEmpty();
    }

    [Fact]
    public void an_address_from_a_source_tools_failure_is_not()
    {
        Seen(Fetch(Address), steps: [Step("fake_search", $"Results: {Address}", ToolOutcome.Failed)]).ShouldBeEmpty();
        Seen(Fetch(Address), steps: [Step("fake_search", $"Results: {Address}", ToolOutcome.Denied)]).ShouldBeEmpty();
        Seen(Fetch(Address), steps: [Step("fake_search", $"Results: {Address}", ToolOutcome.Refused)]).ShouldBeEmpty();
    }

    [Fact]
    public void an_address_from_the_agents_own_message_is_not()
    {
        Seen(Fetch(Address), history: [Agent($"I'll read {Address}.")]).ShouldBeEmpty();
        Seen(Fetch(Address), history: [Agent($"Try {Address}.", agent: "other")]).ShouldBeEmpty("nor another agent's");
    }

    [Fact]
    public void an_address_from_a_withheld_result_is_not()
    {
        Seen(Fetch(Address), steps: [Step("fake_search", $"Results: {Address}", withheld: true)]).ShouldBeEmpty();
        Seen(Fetch(Address), steps: [Step("fake_search", $"Results: {Address}", state: StepCallState.Running)]).ShouldBeEmpty("nor an unfinished one");
    }

    // an_address_from_the_summary_is_not is a full turn (WebFetchProvenanceTests): Seen is never given the summary, so a
    // test here could not fail on the bug it names (DecideNextHandler counting the summary's text).

    [Theory]
    [InlineData("https://a.example/post?q=what+jeff+said")]
    [InlineData("https://a.example/post/what-jeff-said")]
    [InlineData("https://a.example/post#what-jeff-said")]
    public void a_seen_address_with_an_added_query_path_or_fragment_is_not(string composed)
    {
        Seen(Fetch(composed), history: [Person($"Read {Address}")], steps: [Step("fake_search", $"Results: {Address}")]).ShouldBeEmpty();
    }

    [Fact]
    public void addresses_nested_in_the_arguments_are_found()
    {
        var args = JsonSerializer.Serialize(new
        {
            top = "https://top.example/",
            nested = new { deeper = new[] { "not an address", "https://deep.example/x" } },
            composed = "https://made-up.example/",
            number = 3,
        });
        var history = new[] { Person("https://top.example and https://deep.example/x") };

        Seen(args, history).ShouldBe(["https://top.example/", "https://deep.example/x"]);
    }

    [Fact]
    public void arguments_that_are_not_json_have_nothing_seen() =>
        Seen("{not json", history: [Person(Address)]).ShouldBeEmpty();
}
