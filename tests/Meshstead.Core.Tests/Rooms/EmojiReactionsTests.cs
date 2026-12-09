using JasperFx.Events;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Rooms;

public class EmojiReactionsTests
{
    private static readonly OrgId Org = new(Guid.NewGuid());
    private static readonly RoomId Room = new(Guid.NewGuid());
    private static readonly ThreadId Thread = new(Guid.NewGuid());
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Theory]
    [InlineData("👍", "👍")]
    [InlineData("  👍  ", "👍")]
    [InlineData("❤️", "❤️")]
    [InlineData("\u2764", "\u2764\uFE0F")]
    [InlineData("\u2764\uFE0E", "\u2764\uFE0F")]
    [InlineData("\u26A0", "\u26A0\uFE0F")]
    [InlineData("\u2600", "\u2600\uFE0F")]
    [InlineData("\u2714", "\u2714\uFE0F")]
    [InlineData("👍🏽", "👍🏽")]
    [InlineData("👨‍👩‍👧‍👦", "👨‍👩‍👧‍👦")]
    [InlineData("🇺🇸", "🇺🇸")]
    [InlineData("1️⃣", "1️⃣")]
    [InlineData("#️⃣", "#️⃣")]
    [InlineData("*️⃣", "*️⃣")]
    [InlineData("🏴󠁧󠁢󠁳󠁣󠁴󠁿", "🏴󠁧󠁢󠁳󠁣󠁴󠁿")]
    public void try_normalize_accepts_and_canonicalizes_valid_emoji(string input, string expected)
    {
        EmojiReactions.TryNormalize(input, out var normalized).ShouldBeTrue();
        normalized.ShouldBe(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a")]
    [InlineData("1")]
    [InlineData("hello")]
    [InlineData("👍👍")]
    [InlineData("12")]
    [InlineData("$")]
    [InlineData("+")]
    [InlineData("👍\u0001")]
    [InlineData("👍\u200B")]
    [InlineData("👍\u200D")]
    [InlineData("\u200D👍")]
    [InlineData("👍\u200D\u200D👍")]
    [InlineData("\U000E0067")]
    [InlineData("a\u20E3")]
    public void try_normalize_rejects_invalid_inputs(string? input)
    {
        EmojiReactions.TryNormalize(input, out var normalized).ShouldBeFalse();
        normalized.ShouldBeEmpty();
    }

    [Fact]
    public void try_normalize_rejects_inputs_longer_than_max_length()
    {
        var tooLong = string.Concat(Enumerable.Repeat("👍", 17)); // 34 UTF-16 code units > 32
        EmojiReactions.TryNormalize(tooLong, out _).ShouldBeFalse();
    }

    [Fact]
    public void message_record_projection_evolve_preserves_version_and_manages_reactions()
    {
        var proj = new MessageRecordProjection();
        var msgId = Guid.NewGuid();
        var jeffId = Guid.NewGuid().ToString();
        var amandaId = Guid.NewGuid().ToString();

        var posted = new Event<MessagePosted>(new MessagePosted(
            msgId, Thread.Value, Room.Value, Org.Value, AuthorKind.Person, jeffId, "Hello",
            Scope.Room(Room).ToString(), Now, null))
        { Version = 7 };

        var record = proj.Evolve(null, msgId, posted)!;
        record.Version.ShouldBe(7);
        record.Reactions.ShouldBeNull();

        // Edit preserves Version.
        var edited = new Event<MessageEdited>(new MessageEdited(msgId, Thread.Value, Room.Value, Org.Value, "Edited", Now.AddSeconds(1)))
        { Version = 99 };
        record = proj.Evolve(record, msgId, edited)!;
        record.Text.ShouldBe("Edited");
        record.Version.ShouldBe(7);

        // Add reaction preserves Version and deduplicates person case-insensitively.
        var add1 = new Event<MessageReactionAdded>(new MessageReactionAdded(
            msgId, Thread.Value, Room.Value, Org.Value, "👍", AuthorKind.Person, jeffId.ToLowerInvariant(), Now.AddSeconds(2)))
        { Version = 105 };
        record = proj.Evolve(record, msgId, add1)!;
        record.Version.ShouldBe(7);
        record.Reactions!.Count.ShouldBe(1);

        var addDup = new Event<MessageReactionAdded>(new MessageReactionAdded(
            msgId, Thread.Value, Room.Value, Org.Value, "👍", AuthorKind.Person, jeffId.ToUpperInvariant(), Now.AddSeconds(3)))
        { Version = 106 };
        record = proj.Evolve(record, msgId, addDup)!;
        record.Reactions!.Count.ShouldBe(1);

        // Second reactor + agent reactor.
        var add2 = new Event<MessageReactionAdded>(new MessageReactionAdded(
            msgId, Thread.Value, Room.Value, Org.Value, "👍", AuthorKind.Person, amandaId, Now.AddSeconds(4)))
        { Version = 107 };
        record = proj.Evolve(record, msgId, add2)!;
        record.Reactions!.Count.ShouldBe(2);

        // Remove reactions; when empty, Reactions becomes null.
        var rem1 = new Event<MessageReactionRemoved>(new MessageReactionRemoved(
            msgId, Thread.Value, Room.Value, Org.Value, "👍", AuthorKind.Person, jeffId.ToUpperInvariant(), Now.AddSeconds(5)))
        { Version = 108 };
        record = proj.Evolve(record, msgId, rem1)!;
        record.Version.ShouldBe(7);
        record.Reactions!.Count.ShouldBe(1);

        var rem2 = new Event<MessageReactionRemoved>(new MessageReactionRemoved(
            msgId, Thread.Value, Room.Value, Org.Value, "👍", AuthorKind.Person, amandaId, Now.AddSeconds(6)))
        { Version = 109 };
        record = proj.Evolve(record, msgId, rem2)!;
        record.Version.ShouldBe(7);
        record.Reactions.ShouldBeNull();

        // Delete returns null.
        var deleted = new Event<MessageDeleted>(new MessageDeleted(msgId, Thread.Value, Room.Value, Org.Value, Guid.Parse(jeffId), Now.AddSeconds(7)))
        { Version = 110 };
        proj.Evolve(record, msgId, deleted).ShouldBeNull();
    }
}
