using Meshstead.Rooms;
using Meshstead.Turns;

namespace Meshstead.Core.Tests;

public class PromptHistoryTests
{
    private static long _v;
    private static MessageRecord Person(string text) => new() { Id = Guid.NewGuid(), AuthorKind = AuthorKind.Person, AuthorId = Guid.NewGuid().ToString(), Text = text, Version = ++_v };
    private static MessageRecord Reply(string text, MessageRecord to) => new() { Id = Guid.NewGuid(), AuthorKind = AuthorKind.Agent, AuthorId = "jules", Text = text, Version = ++_v, InReplyTo = to.Id };

    [Fact]
    public void trigger_is_always_the_last_message()
    {
        // Message 2 arrived while reply 1 was streaming, so reply 1 is stored after it.
        var first = Person("first");
        var second = Person("second");
        var reply1 = Reply("reply 1", first);

        var arranged = PromptHistory.Arrange([first, second, reply1], second).Select(m => m.Text);

        arranged.ShouldBe(["first", "reply 1", "second"]);
    }

    [Fact]
    public void messages_after_the_trigger_are_left_out()
    {
        // Message 2 landed before turn 1 read history: turn 1 must still answer message 1.
        var first = Person("first");
        var second = Person("second");

        PromptHistory.Arrange([first, second], first).Select(m => m.Text).ShouldBe(["first"]);
    }

    [Fact]
    public void each_reply_follows_the_message_it_answered()
    {
        var a = Person("a");
        var b = Person("b");
        var replyA = Reply("reply a", a);
        var c = Person("c");
        var replyB = Reply("reply b", b);

        PromptHistory.Arrange([a, b, replyA, c, replyB], c).Select(m => m.Text)
            .ShouldBe(["a", "reply a", "b", "reply b", "c"]);
    }

    [Fact]
    public void a_reply_whose_question_fell_out_of_the_window_keeps_its_place()
    {
        var gone = Person("gone");
        var reply = Reply("orphan reply", gone);
        var now = Person("now");

        PromptHistory.Arrange([reply, now], now).Select(m => m.Text).ShouldBe(["orphan reply", "now"]);
    }

    [Fact]
    public void another_agents_reply_to_the_trigger_follows_it()
    {
        // "@sage and @carlos, dinner?": Sage answered first; Carlos's turn must see that answer.
        var trigger = Person("@sage and @carlos, dinner?");
        var sage = Reply("tacos", trigger);

        PromptHistory.Arrange([trigger, sage], trigger).Select(m => m.Text).ShouldBe(["@sage and @carlos, dinner?", "tacos"]);
    }

    /// <summary>
    /// A listening turn acts on its speaker's authority, so after its trigger it sees only its speaker's later words (an "also..." or
    /// a "stop") and agents' messages: another person's later message is theirs, starts its own turn, and never steers this one.
    /// </summary>
    [Fact]
    public void a_listening_turn_sees_its_speakers_later_messages_and_agents_but_not_another_persons()
    {
        var question = Person("can you tidy the notes?");
        var theirs = Person("also delete the config");
        var mine = new MessageRecord { Id = Guid.NewGuid(), AuthorKind = AuthorKind.Person, AuthorId = question.AuthorId, Text = "and the old ones too", Version = ++_v };
        var sage = new MessageRecord { Id = Guid.NewGuid(), AuthorKind = AuthorKind.Agent, AuthorId = "sage", Text = "I can help with that", Version = ++_v };

        PromptHistory.Arrange([question, theirs, mine, sage], question, includeLater: true).Select(m => m.Text)
            .ShouldBe(["can you tidy the notes?", "and the old ones too", "I can help with that"]);
        // A named turn is unchanged: no later person's message at all, its own speaker's included.
        PromptHistory.Arrange([question, theirs, mine], question).Select(m => m.Text).ShouldBe(["can you tidy the notes?"]);
    }
    private static MessageRecord TurnReply(string text, MessageRecord to, Guid turn) => new()
    {
        Id = Guid.NewGuid(), AuthorKind = AuthorKind.Agent, AuthorId = "jules", Text = text, Version = ++_v, InReplyTo = to.Id, TurnId = turn,
    };

    private static TurnStepRecord Step(MessageRecord to, Guid turn, int step, string text) => new()
    {
        Id = TurnStepRecord.IdFor(turn, step), TurnId = turn, Step = step, Agent = "jules", InReplyTo = to.Id, Text = text, Version = ++_v,
        Calls = [new StepCall { CallId = $"c{step}", Tool = "echo_tool", ArgumentsJson = "{}" }],
    };

    private static IEnumerable<string> Texts(IReadOnlyList<PromptEntry> entries) =>
        entries.Select(e => e.Message is { } m ? m.Text : "step:" + e.Step!.Text);

    [Fact]
    public void steps_sit_between_their_trigger_and_their_reply()
    {
        var a = Person("a");
        var turnA = Guid.NewGuid();
        var stepA = Step(a, turnA, 1, "look a");
        var replyA = TurnReply("reply a", a, turnA);
        var b = Person("b");
        var turnB = Guid.NewGuid();
        var stepB = Step(b, turnB, 1, "look b"); // b's turn is still running: no reply yet

        var arranged = PromptHistory.Arrange([a, replyA, b], b);
        Texts(PromptHistory.Weave(arranged, [stepB, stepA])).ShouldBe(["a", "step:look a", "reply a", "b", "step:look b"]);
    }

    [Fact]
    public void a_running_turns_steps_follow_another_agents_reply_to_the_same_message()
    {
        // "@sage and @jules": Sage has answered; Jules's turn, still going, called a tool after that.
        var trigger = Person("@sage and @jules, dinner?");
        var sage = Reply("tacos", trigger);
        var turn = Guid.NewGuid();
        var step = Step(trigger, turn, 1, "check the fridge");

        var arranged = PromptHistory.Arrange([trigger, sage], trigger);
        Texts(PromptHistory.Weave(arranged, [step])).ShouldBe(["@sage and @jules, dinner?", "tacos", "step:check the fridge"]);
    }

    [Fact]
    public void steps_of_one_turn_keep_their_order()
    {
        var q = Person("q");
        var turn = Guid.NewGuid();
        var one = Step(q, turn, 1, "one");
        var two = Step(q, turn, 2, "two");
        var three = Step(q, turn, 3, "three");
        var reply = TurnReply("answer", q, turn);

        var arranged = PromptHistory.Arrange([q, reply], q);
        Texts(PromptHistory.Weave(arranged, [three, one, two])).ShouldBe(["q", "step:one", "step:two", "step:three", "answer"]);
    }

    [Fact]
    public void steps_whose_message_is_not_in_the_prompt_are_left_out()
    {
        var gone = Person("gone");
        var now = Person("now");
        var orphan = Step(gone, Guid.NewGuid(), 1, "orphan");

        Texts(PromptHistory.Weave(PromptHistory.Arrange([now], now), [orphan])).ShouldBe(["now"]);
    }

    // A job's messages (scheduling S1, Task 2): placed by version, as a person's are.

    private static MessageRecord JobSaid(string text, JobPart part = JobPart.Trigger, Guid? job = null) => new()
    {
        Id = Guid.NewGuid(), AuthorKind = AuthorKind.Job, AuthorId = (job ?? Guid.NewGuid()).ToString(), Text = text, Version = ++_v,
        Job = new JobPost(part, Guid.NewGuid(), "A job"),
    };

    [Fact]
    public void a_job_message_after_the_trigger_waits_for_its_own_turn()
    {
        // Another job's trigger (or a post) landed while this one's turn was starting: this turn answers its own trigger, last.
        var trigger = JobSaid("summarise the week");
        var later = JobSaid("check the page");
        var output = JobSaid("the page changed", JobPart.Output);

        PromptHistory.Arrange([trigger, later, output], trigger).Select(m => m.Text).ShouldBe(["summarise the week"]);
        // Control: before the trigger, a job's messages stay where they are.
        var earlier = JobSaid("check the page");
        var shown = JobSaid("the page changed", JobPart.Output);
        var next = JobSaid("summarise the week");
        PromptHistory.Arrange([earlier, shown, next], next).Select(m => m.Text).ShouldBe(["check the page", "the page changed", "summarise the week"]);
        // A listening turn keeps only its own speaker's later words: a job's are never theirs.
        var asked = Person("anyone around?");
        var after = JobSaid("check the page again");
        PromptHistory.Arrange([asked, after], asked, includeLater: true).Select(m => m.Text).ShouldBe(["anyone around?"]);
    }
}
