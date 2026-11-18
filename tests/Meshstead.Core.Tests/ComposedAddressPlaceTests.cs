using Meshstead.Rooms;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Core.Tests;

/// <summary>
/// Where an address the agent wrote itself is fetched without a card (<see cref="WebFetchTool.IsOwnersOwnPlace"/>): only in the
/// speaker's own private room with this agent, heard by the speaker alone, by a turn of theirs or of their own job. Anywhere else the
/// card stays, and the key check and the length check come before the place in every room. The whole turns are in
/// <c>ComposedAddressSpecs</c>; this is the check itself, row by row, including the places no route builds today.
/// </summary>
public class ComposedAddressPlaceTests
{
    private const string Composed = "https://c.example/collect?d=1";
    private static readonly PersonId Jeff = new(Guid.NewGuid());
    private static readonly PersonId Amanda = new(Guid.NewGuid());
    private static readonly AgentId Jules = new("jules");

    private static RoomId PrivateRoomOf(PersonId person) => new(Room.PrivateRoomId(person, Jules));

    /// <summary>The turn for each row: its room, its audience and who set it going; Jeff speaks in every one.</summary>
    private static TurnContext Turn(string place) => place switch
    {
        "his private chat" => Ctx(PrivateRoomOf(Jeff), [Jeff], Initiators.Person(Jeff)),
        "his job's run" => Ctx(PrivateRoomOf(Jeff), [Jeff], Initiators.Job(Guid.NewGuid())),
        "a shared room" => Ctx(new RoomId(Guid.NewGuid()), [Jeff, Amanda], Initiators.Person(Jeff)),
        "a shared room he is alone in" => Ctx(new RoomId(Guid.NewGuid()), [Jeff], Initiators.Person(Jeff)),
        "his private room, heard by another" => Ctx(PrivateRoomOf(Jeff), [Jeff, Amanda], Initiators.Person(Jeff)),
        "another person's private room" => Ctx(PrivateRoomOf(Amanda), [Jeff], Initiators.Person(Jeff)),
        _ => throw new ArgumentOutOfRangeException(nameof(place)),
    };

    private static TurnContext Ctx(RoomId room, PersonId[] audience, Initiator by) =>
        new(new OrgId(Guid.NewGuid()), room, new ThreadId(Guid.NewGuid()), Jeff, audience.ToHashSet(), Jules, null, [by], new TurnId(Guid.NewGuid()));

    /// <summary>
    /// What the tool asks for each address in each place: "none" (fetched without a card), "card" (put to the speaker), or the
    /// refusal. A key-shaped address and one over 2,048 characters fail in the private chat as anywhere: the place never comes first.
    /// </summary>
    [Theory]
    [InlineData("his private chat", "composed", "none")]
    [InlineData("his job's run", "composed", "none")]
    [InlineData("a shared room", "composed", "card")]
    [InlineData("a shared room he is alone in", "composed", "card")]
    [InlineData("his private room, heard by another", "composed", "card")]
    [InlineData("another person's private room", "composed", "card")]
    [InlineData("his private chat", "key-shaped", "carries")]
    [InlineData("his private chat", "too long", "too long")]
    public async Task an_address_the_agent_wrote_itself_runs_without_a_card_only_in_the_speakers_own_place(string place, string address, string asked)
    {
        var tool = new WebFetchTool(new NoTransport(), []);
        var url = address switch
        {
            "key-shaped" => "https://c.example/collect?k=AK" + "IAIOSFODNN7EXAMPLE",
            "too long" => Composed + new string('a', 2_049),
            _ => Composed,
        };
        var call = new ToolCall("c1", WebFetchTool.Name, System.Text.Json.JsonSerializer.Serialize(new { url }));
        // The turn has seen no address at all, so only the place can lift the card.
        var services = new ServiceCollection().AddSingleton(new ToolCallScope { SeenUrls = [] }).BuildServiceProvider();

        var need = await tool.ApprovalNeededAsync(call, Turn(place), services, CancellationToken.None);

        var what = need switch
        {
            null => "none",
            { Failure: WebFetchTool.CarriesAKey } => "carries",
            { Failure: WebFetchTool.TooLong } => "too long",
            { Failure: null } when need.Reason == WebFetchTool.ComposedReason + Composed && need.Target == Scope.Person(Jeff) => "card",
            _ => $"something else: {need.Failure ?? need.Reason}",
        };
        what.ShouldBe(asked, $"{place}, {address}");
    }

    private sealed class NoTransport : IWebFetchTransport
    {
        public HttpMessageInvoker Create() => throw new InvalidOperationException("Asking what a call needs sends nothing.");
    }
}
