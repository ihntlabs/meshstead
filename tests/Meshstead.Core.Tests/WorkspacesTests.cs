using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>
/// Which workspace a turn's commands run in: a persistent one per person per agent when the turn speaks to one person,
/// and the room's when it speaks in a shared room (main §4). Decided from the turn's context alone, never from arguments.
/// </summary>
public class WorkspacesTests
{
    private static readonly PersonId Jeff = new(Guid.NewGuid());
    private static readonly PersonId Amanda = new(Guid.NewGuid());
    private static readonly RoomId Room = new(Guid.NewGuid());

    private static TurnContext Turn(PersonId speaker, string agent, params PersonId[] audience) =>
        new(new OrgId(Guid.NewGuid()), Room, new ThreadId(Guid.NewGuid()), speaker, audience.ToHashSet(), new AgentId(agent), null,
            [new Initiator(InitiatorKind.Person, speaker.ToString())], new TurnId(Guid.NewGuid()));

    [Fact]
    public void one_person_alone_gets_their_own_workspace_for_that_agent()
    {
        var workspace = Workspaces.For(Turn(Jeff, "jules", Jeff));

        workspace.Key.ShouldBe(WorkspaceKey.ForPerson(Jeff.Value, "jules"));
        workspace.Key.ShouldBe($"p-{Jeff.Value:N}-jules");
        workspace.Scope.ShouldBe(Scope.Person(Jeff));
        WorkspaceKey.IsValid(workspace.Key).ShouldBeTrue();
    }

    [Fact]
    public void a_shared_room_shares_one_workspace_across_agents()
    {
        var jeffs = Workspaces.For(Turn(Jeff, "jules", Jeff, Amanda));
        var amandas = Workspaces.For(Turn(Amanda, "jules", Jeff, Amanda));
        var scout = Workspaces.For(Turn(Jeff, "scout", Jeff, Amanda));

        jeffs.Key.ShouldBe(WorkspaceKey.ForRoom(Room.Value));
        jeffs.Scope.ShouldBe(Scope.Room(Room));
        // Whoever speaks, and whichever agent runs in a shared room, uses the same workspace.
        amandas.ShouldBe(jeffs);
        scout.ShouldBe(jeffs);
    }

    [Fact]
    public void two_agents_for_one_person_get_two_workspaces()
    {
        var jules = Workspaces.For(Turn(Jeff, "jules", Jeff));
        var other = Workspaces.For(Turn(Jeff, "scout", Jeff));

        other.Key.ShouldNotBe(jules.Key);
        other.Key.ShouldBe(WorkspaceKey.ForPerson(Jeff.Value, "scout"));
        // Both are Jeff's: who may see and approve is the same person.
        other.Scope.ShouldBe(jules.Scope);
    }
}
