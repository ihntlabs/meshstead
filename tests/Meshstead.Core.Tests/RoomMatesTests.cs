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

    [Fact]
    public void a_mates_tools_are_ordered_whatever_order_they_are_stored_in()
    {
        var self = Agent("self");
        var other = Agent("ada", "web_fetch", "artifact_read", "terminal", "Zed");

        var mates = RoomMates.From(self, [other], ["web_fetch", "artifact_read", "terminal", "Zed"], []);

        mates.ShouldHaveSingleItem().Tools.ShouldBe(["Zed", "artifact_read", "terminal", "web_fetch"]);
    }

    [Fact]
    public void a_mate_carries_its_id_name_and_role_and_nothing_else_of_the_agent()
    {
        var self = Agent("self");
        var other = new AgentDefinition
        {
            Id = "ada", DisplayName = "Ada Lovelace", Role = "Reviews pull requests", Soul = "SOUL-MARKER",
            Provider = "provider-marker", Model = "model-marker", Tools = ["terminal"],
        };

        var mate = RoomMates.From(self, [self, other], ["terminal"], []).ShouldHaveSingleItem();

        mate.Id.ShouldBe("ada");
        mate.DisplayName.ShouldBe("Ada Lovelace");
        mate.Role.ShouldBe("Reviews pull requests");
        mate.Tools.ShouldBe(["terminal"]);
        var everything = System.Text.Json.JsonSerializer.Serialize(mate);
        foreach (var marker in new[] { "SOUL-MARKER", "provider-marker", "model-marker" })
            everything.ShouldNotContain(marker);
    }
}

