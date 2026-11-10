using Porchlight.Rooms;
using Porchlight.Turns;

namespace Porchlight.Core.Tests;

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
}
