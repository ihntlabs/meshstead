using Meshstead.Jobs;
using Meshstead.Memories;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Core.Tests.Memories;

public class LearningTranscriptTests
{
    private static readonly Guid RoomId = Guid.NewGuid();
    private static readonly Guid PersonId = Guid.NewGuid();
    private static readonly Guid OtherPersonId = Guid.NewGuid();
    private static readonly DateTimeOffset Base = new(2026, 4, 1, 10, 0, 0, TimeSpan.Zero);

    private static MessageRecord Msg(
        long version,
        AuthorKind kind,
        string authorId,
        string text,
        DateTimeOffset? at = null,
        bool offRecord = false,
        string? scope = null,
        Guid[]? sharedWith = null) => new()
    {
        Id = Guid.NewGuid(),
        RoomId = RoomId,
        Version = version,
        AuthorKind = kind,
        AuthorId = authorId,
        Text = text,
        OffRecord = offRecord,
        Scope = scope ?? Scope.Room(new RoomId(RoomId)).ToString(),
        SharedWith = [.. sharedWith ?? []],
        At = at ?? Base.AddMinutes(version),
    };

    [Fact]
    public void shows_only_plain_room_messages_by_people()
    {
        var msgs = new[]
        {
            Msg(1, AuthorKind.Person, PersonId.ToString(), "a"),
            Msg(2, AuthorKind.Agent, "jules", "b"),
            Msg(3, AuthorKind.Person, PersonId.ToString(), "c", offRecord: true),
            Msg(4, AuthorKind.Job, Guid.NewGuid().ToString(), "d"),
            Msg(6, AuthorKind.Person, PersonId.ToString(), "f", sharedWith: [OtherPersonId]),
            Msg(7, AuthorKind.Person, PersonId.ToString(), "g"),
            Msg(8, AuthorKind.Person, PersonId.ToString(), "h"),
        };

        var built = LearningTranscript.Build(msgs, _ => "Jeff", [], RoomId);
        built.Text.Split('\n').ShouldBe([
            "[1] Jeff (2026-04-01): a",
            "[2] Jeff (2026-04-01): g",
            "[3] Jeff (2026-04-01): h",
        ]);
        built.Numbered.Keys.ShouldBe([1, 2, 3]);
        built.Numbered[1].Text.ShouldBe("a");
        built.UpToVersion.ShouldBe(8);
    }

    [Fact]
    public void a_message_still_holding_a_key_is_left_out()
    {
        var heldSecret = "super-secret-value-123456";
        var msgs = new[]
        {
            Msg(1, AuthorKind.Person, PersonId.ToString(), "My favorite editor is Neovim."),
            Msg(2, AuthorKind.Person, PersonId.ToString(), $"My key is {heldSecret}"),
            Msg(3, AuthorKind.Person, PersonId.ToString(), "Also AWS key sk-abcDEF12345678901234567890"),
            Msg(4, AuthorKind.Person, PersonId.ToString(), "And I live in Portland."),
        };

        var t = LearningTranscript.Build(msgs, _ => "Jeff", [heldSecret], RoomId);
        t.Text.Split('\n').ShouldBe([
            "[1] Jeff (2026-04-01): My favorite editor is Neovim.",
            "[2] Jeff (2026-04-01): And I live in Portland.",
        ]);
        t.Numbered.Keys.ShouldBe([1, 2]);
        t.Numbered[1].Version.ShouldBe(1);
        t.Numbered[2].Version.ShouldBe(4);
        t.UpToVersion.ShouldBe(4);
    }
}
