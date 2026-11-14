using Meshstead.Agents;
using Meshstead.Turns;

namespace Meshstead.Core.Tests;

public class RoomMatesTests
{
    private static AgentDefinition Agent(string id, params string[] tools) => new()
    {
        Id = id, DisplayName = id, Provider = "fake", Model = "m", Tools = [.. tools],
    };

    [Fact]
    public void self_is_left_out_and_mates_are_ordered_by_id()
    {
        var self = Agent("self");

        var mates = RoomMates.From(self, [Agent("scout"), Agent("ada"), self], [], []);

        mates.Select(m => m.Id).ShouldBe(["ada", "scout"]);
    }

    [Fact]
    public void a_mates_tools_leave_out_the_always_offered_and_the_unregistered()
    {
        var self = Agent("self", "terminal");
        var other = Agent("ada", "artifact_read", "ghost", "terminal", "web_fetch");

        var mates = RoomMates.From(self, [self, other], ["artifact_read", "terminal", "web_fetch"], ["artifact_read"]);

        mates.ShouldHaveSingleItem().Tools.ShouldBe(["terminal", "web_fetch"]);
    }
}
