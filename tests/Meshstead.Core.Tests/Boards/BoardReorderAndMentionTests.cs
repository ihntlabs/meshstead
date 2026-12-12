using Meshstead.Boards;
using Meshstead.Orgs;
using Shouldly;

namespace Meshstead.Core.Tests.Boards;

public class BoardReorderAndMentionTests
{
    private static WorkCard Card(int number, int position, CardColumn column = CardColumn.Ready) => new()
    {
        Id = Guid.NewGuid(),
        Number = number,
        Column = column,
        Position = position,
        Title = $"Card #{number}",
    };

    [Fact]
    public void reorder_column_cards_shifts_siblings_without_collisions()
    {
        var a = Card(1, 0);
        var b = Card(2, 1);
        var c = Card(3, 2);

        // Move c from index 2 to index 0
        var changed = BoardStore.ReorderColumnCards(c, [a, b], position: 0);

        c.Position.ShouldBe(0);
        a.Position.ShouldBe(1);
        b.Position.ShouldBe(2);
        changed.Select(x => x.Id).ShouldBe([c.Id, a.Id, b.Id]);
    }

    [Fact]
    public void reorder_column_cards_appends_at_end_when_position_is_null_and_clamps_out_of_range()
    {
        var a = Card(1, 0);
        var b = Card(2, 1);
        var incoming = Card(3, 5);

        var appended = BoardStore.ReorderColumnCards(incoming, [a, b], position: null);
        incoming.Position.ShouldBe(2);
        a.Position.ShouldBe(0);
        b.Position.ShouldBe(1);
        appended.ShouldHaveSingleItem().Id.ShouldBe(incoming.Id);

        // Clamp negative and huge values
        BoardStore.ReorderColumnCards(incoming, [a, b], position: -10);
        incoming.Position.ShouldBe(0);
        a.Position.ShouldBe(1);
        b.Position.ShouldBe(2);

        BoardStore.ReorderColumnCards(incoming, [a, b], position: 999);
        incoming.Position.ShouldBe(2);
    }

    [Fact]
    public void find_mentioned_people_matches_full_and_unambiguous_first_names_and_ignores_code_and_disabled()
    {
        var jeff = new Person { Id = Guid.NewGuid(), DisplayName = "Jeff Smith" };
        var amanda = new Person { Id = Guid.NewGuid(), DisplayName = "Amanda Jones" };
        var alexA = new Person { Id = Guid.NewGuid(), DisplayName = "Alex Alpha" };
        var alexB = new Person { Id = Guid.NewGuid(), DisplayName = "Alex Beta" };
        var disabled = new Person { Id = Guid.NewGuid(), DisplayName = "Ghost User", DisabledAt = DateTimeOffset.UtcNow };
        List<Person> orgPeople = [jeff, amanda, alexA, alexB, disabled];

        var comment = "Hey @Amanda and @Alex Beta, check `@Jeff` and ```\n@Ghost\n``` and @Alex (ambiguous) plus @Jeff Smith";
        var mentioned = BoardStore.FindMentionedPeople(comment, orgPeople, excludePersonId: jeff.Id);

        mentioned.ShouldBe([amanda.Id, alexB.Id]);
    }
}
