using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Core.Tests;

/// <summary>When a thread is summarised, and where the summary stops.</summary>
public class CompactionTests
{
    [Fact]
    public void three_quarters_of_the_window_compacts()
    {
        CompactionPolicy.ShouldCompact(24_000, 0, 32_000, 0.75).ShouldBeTrue();
        CompactionPolicy.ShouldCompact(23_999, 0, 32_000, 0.75).ShouldBeFalse();
        CompactionPolicy.ShouldCompact(20_000, 4_000, 32_000, 0.75).ShouldBeTrue();
        CompactionPolicy.ShouldCompact(null, 30_000, 32_000, 0.75).ShouldBeTrue();
        CompactionPolicy.ShouldCompact(null, 100, 32_000, 0.75).ShouldBeFalse();
    }

    [Fact]
    public void a_token_is_about_four_characters()
    {
        CompactionPolicy.Estimate("").ShouldBe(0);
        CompactionPolicy.Estimate("a").ShouldBe(1);
        CompactionPolicy.Estimate("abcd").ShouldBe(1);
        CompactionPolicy.Estimate("abcde").ShouldBe(2);
    }

    private static PromptItem Person(long version, int tokens = 10) => new(version, tokens, StartsExchange: true);
    private static PromptItem Agent(long version, int tokens = 10) => new(version, tokens, StartsExchange: false);

    [Fact]
    public void the_tail_keeps_the_newest_within_budget()
    {
        var items = Enumerable.Range(1, 10).Select(v => Person(v)).ToList();

        // 35 tokens hold the newest three (30); the fourth would not fit.
        CompactionPlan.Boundary(items, triggerVersion: 10, tailBudget: 35).ShouldBe(7);
        CompactionPlan.Boundary(items, triggerVersion: 10, tailBudget: 40).ShouldBe(6);
    }

    [Fact]
    public void the_trigger_is_never_summarized()
    {
        // The trigger and the turn's own steps after it are far over budget: they stay anyway, and only what
        // came before the trigger is summarised.
        List<PromptItem> items = [Person(1), Agent(2), Person(3), Person(5, tokens: 100), Agent(6, tokens: 100), Agent(7, tokens: 100)];

        var boundary = CompactionPlan.Boundary(items, triggerVersion: 5, tailBudget: 10);

        boundary.ShouldBe(3);
        boundary!.Value.ShouldBeLessThan(5);
    }

    [Fact]
    public void the_boundary_falls_only_before_a_persons_message()
    {
        // The newest 25 tokens are v5 and v4; v4 is the reply to v3, so cutting between them would split a
        // question from its answer. The cut moves forward to the next person's message instead.
        List<PromptItem> items = [Person(1), Agent(2), Person(3), Agent(4), Person(5)];

        CompactionPlan.Boundary(items, triggerVersion: 5, tailBudget: 25).ShouldBe(4);
    }

    [Fact]
    public void a_thread_with_no_persons_message_to_cut_before_has_no_boundary()
    {
        // Only agent items before the trigger, and the trigger is the oldest item: nothing can be cut.
        List<PromptItem> items = [Person(1, tokens: 100), Agent(2, tokens: 100)];

        CompactionPlan.Boundary(items, triggerVersion: 1, tailBudget: 10).ShouldBeNull();
    }

    [Fact]
    public void everything_fitting_the_tail_means_no_boundary()
    {
        List<PromptItem> items = [Person(1), Agent(2), Person(3)];

        CompactionPlan.Boundary(items, triggerVersion: 3, tailBudget: 30).ShouldBeNull();
        CompactionPlan.Boundary([Person(1, tokens: 1_000)], triggerVersion: 1, tailBudget: 10).ShouldBeNull();
        CompactionPlan.Boundary([], triggerVersion: 1, tailBudget: 10).ShouldBeNull();
    }

    private static PromptEntry Said(long version, string text, string author = "jeff") =>
        new(new MessageRecord { Version = version, Text = text, AuthorKind = AuthorKind.Person, AuthorId = author }, null);

    private static PromptEntry Looked(long version, string content, params string[] tags) =>
        new(null, new TurnStepRecord
        {
            Version = version, Agent = "jules", Text = "looking",
            Calls = [new StepCall { CallId = "c1", Tool = "work_tool", ArgumentsJson = "{}", State = StepCallState.Done, Content = content, Tags = [.. tags] }],
        });

    [Fact]
    public void the_summarizer_input_clears_tool_output_and_drops_the_oldest_lines_first()
    {
        List<PromptEntry> woven = [Said(1, "oldest words"), Looked(2, "bonus 9000"), Said(3, "middle words"), Said(4, "newest words"), Said(5, "after the cut")];

        var all = CompactionInput.Lines(woven, upTo: 4, previous: "SUMMARY-0", _ => "Jeff", "Jules", maxChars: 10_000);
        all.Split('\n').ShouldBe([
            "[Earlier summary] SUMMARY-0", "[Jeff] oldest words", "[Jules] looking",
            "[Jules called work_tool] {} [tool output cleared]", "[Jeff] middle words", "[Jeff] newest words"]);

        // Room for the newest two lines only: the summary folded in and the oldest lines go first.
        var some = CompactionInput.Lines(woven, upTo: 4, previous: "SUMMARY-0", _ => "Jeff", "Jules", maxChars: 40);
        some.Split('\n').ShouldBe(["[Jeff] middle words", "[Jeff] newest words"]);
    }

    [Fact]
    public void a_summary_carries_every_tag_it_was_built_from()
    {
        List<PromptEntry> woven = [
            new(new MessageRecord { Version = 1, Text = "x", AuthorKind = AuthorKind.Person, AuthorId = "jeff", Tags = ["health"] }, null),
            Looked(2, "bonus 9000", "employer"),
            new(new MessageRecord { Version = 3, Text = "y", AuthorKind = AuthorKind.Person, AuthorId = "jeff", Tags = ["later"] }, null),
        ];

        CompactionInput.Tags(woven, upTo: 2, previous: ["school"]).ShouldBe(["employer", "health", "school"]);
    }
}
