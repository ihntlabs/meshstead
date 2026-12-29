using Meshstead.Sandbox.Protocol;

namespace Meshstead.Sandbox.Tests;

public class WorkspaceKeyTests
{
    [Fact]
    public void keys_round_trip()
    {
        var g = Guid.NewGuid();
        var personKey = WorkspaceKey.ForPerson(g, "jules");
        var legacyRoomKey = WorkspaceKey.ForRoom(g, "jules");
        var sharedRoomKey = WorkspaceKey.ForRoom(g);
        WorkspaceKey.IsValid(personKey).ShouldBeTrue();
        WorkspaceKey.IsValid(legacyRoomKey).ShouldBeTrue();
        WorkspaceKey.IsValid(sharedRoomKey).ShouldBeTrue();
        WorkspaceKey.IsSharedRoom(sharedRoomKey).ShouldBeTrue();
        WorkspaceKey.IsSharedRoom(legacyRoomKey).ShouldBeFalse();
        WorkspaceKey.IsSharedRoom(personKey).ShouldBeFalse();
        WorkspaceKey.AgentOf(personKey).ShouldBe("jules");
        WorkspaceKey.AgentOf(legacyRoomKey).ShouldBe("jules");
        WorkspaceKey.AgentOf(sharedRoomKey).ShouldBeNull();
        WorkspaceKey.RoomOf(legacyRoomKey).ShouldBe(g);
        WorkspaceKey.RoomOf(sharedRoomKey).ShouldBe(g);
        WorkspaceKey.RoomOf(personKey).ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("p-")]
    [InlineData("r-0123456789abcdef0123456789abcdef-")] // trailing dash without agent
    [InlineData("r-0123456789abcdef0123456789abcde-jules")] // "r-" + 31 hex + "-jules"
    [InlineData("r-0123456789abcdef0123456789abcdef/x")] // "r-" + 32 hex + "/x"
    [InlineData("r-0123456789abcdef0123456789abcdef-jules\n")] // trailing newline
    [InlineData("r-0123456789abcdef0123456789abcdef-Jules")] // uppercase agent
    [InlineData("ckpt-r-0123456789abcdef0123456789abcdef-jules")] // "ckpt-r-" + 32 hex + "-jules"
    [InlineData("p-0123456789abcdef0123456789abcdef-Jules")] // "p-" + 32 hex + "-Jules"
    [InlineData("p-0123456789abcdef0123456789abcdef-a")] // "p-" + 32 hex + "-a"
    [InlineData("x-0123456789abcdef0123456789abcdef")] // "x-" + 32 hex
    [InlineData("r-0123456789ABCDEF0123456789ABCDEF-jules")] // uppercase hex
    [InlineData("../r-0123456789abcdef0123456789abcdef-jules")] // traversal prefix
    public void anything_else_is_not_a_key(string? key)
    {
        WorkspaceKey.IsValid(key).ShouldBeFalse();
    }

    /// <summary>The agent is what follows the 32 hex digits for both person and room keys.</summary>
    [Theory]
    [InlineData("p-0123456789abcdef0123456789abcdef-agent", "agent")]
    [InlineData("p-0123456789abcdef0123456789abcdef-a-b-9", "a-b-9")]
    [InlineData("r-0123456789abcdef0123456789abcdef-agent", "agent")]
    [InlineData("r-0123456789abcdef0123456789abcdef-a-b-9", "a-b-9")]
    [InlineData("r-0123456789abcdef0123456789abcdef", null)]
    [InlineData("s-0123456789abcdef0123456789abcdef", null)]
    [InlineData("p-0123456789abcdef0123456789abcdef-Agent", null)]
    [InlineData("p-0123456789abcdef0123456789abcdef-agent\n", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void the_agent_of_a_key(string? key, string? agent)
    {
        WorkspaceKey.AgentOf(key).ShouldBe(agent);
        if (agent is not null) WorkspaceKey.AgentOf(WorkspaceKey.ForPerson(Guid.NewGuid(), agent)).ShouldBe(agent);
    }

    [Fact]
    public void try_parse_mcp_parses_valid_and_normalized_keys_and_rejects_others()
    {
        var orgId = Guid.NewGuid();
        var key = WorkspaceKey.ForMcp(orgId, "my_mcp_srv");
        WorkspaceKey.TryParseMcp(key, out var parsedOrg, out var parsedSlug).ShouldBeTrue();
        parsedOrg.ShouldBe(orgId);
        parsedSlug.ShouldBe("my-mcp-srv");

        var dashed = WorkspaceKey.ForMcp(orgId, "playwright");
        WorkspaceKey.TryParseMcp(dashed, out parsedOrg, out parsedSlug).ShouldBeTrue();
        parsedOrg.ShouldBe(orgId);
        parsedSlug.ShouldBe("playwright");

        foreach (var invalid in new[]
        {
            null,
            "",
            "m-",
            $"m-{orgId:N}",
            $"m-{orgId:N}-",
            $"m-{orgId:N}-A",
            $"m-{orgId:N}-my_srv",
            WorkspaceKey.ForPerson(orgId, "jules"),
            WorkspaceKey.ForRoom(orgId),
            WorkspaceKey.ForRoom(orgId, "jules"),
            WorkspaceKey.ForScratch(orgId),
        })
        {
            WorkspaceKey.TryParseMcp(invalid, out parsedOrg, out parsedSlug).ShouldBeFalse();
            parsedOrg.ShouldBe(Guid.Empty);
            parsedSlug.ShouldBe("");
        }
    }
}
