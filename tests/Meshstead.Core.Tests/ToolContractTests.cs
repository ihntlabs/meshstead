using Meshstead.Messages;
using Meshstead.Tools;
using Wolverine.Util;

namespace Meshstead.Core.Tests;

public class ToolContractTests
{
    [Theory]
    [InlineData(typeof(ExecuteTool), "meshstead.tool.execute.v1")]
    [InlineData(typeof(ToolExecuted), "meshstead.tool.executed.v1")]
    [InlineData(typeof(ToolApprovalNeeded), "meshstead.tool.approval-needed.v1")]
    public void wire_messages_have_pinned_names(Type message, string name) => message.ToMessageTypeName().ShouldBe(name);

    [Fact]
    public void turn_context_survives_the_wire()
    {
        var jeff = new PersonId(Guid.NewGuid());
        var amanda = new PersonId(Guid.NewGuid());
        var ctx = new TurnContext(new CircleId(Guid.NewGuid()), new RoomId(Guid.NewGuid()), new ThreadId(Guid.NewGuid()), jeff,
            new HashSet<PersonId> { jeff, amanda }, new AgentId("jules"), null,
            [new Initiator(InitiatorKind.Person, jeff.ToString())], new TurnId(Guid.NewGuid()));

        var wire = TurnContextWire.From(ctx);
        var back = wire.ToContext();

        wire.Audience.ShouldBe(new[] { jeff.Value, amanda.Value }.Order().ToList());
        back.Circle.ShouldBe(ctx.Circle);
        back.Room.ShouldBe(ctx.Room);
        back.Thread.ShouldBe(ctx.Thread);
        back.Speaker.ShouldBe(jeff);
        back.Audience.SetEquals(ctx.Audience).ShouldBeTrue();
        back.Agent.ShouldBe(ctx.Agent);
        back.ActingAgent.ShouldBeNull();
        back.InitiatedBy.ShouldBe([new Initiator(InitiatorKind.Person, jeff.ToString())]);
        back.Turn.ShouldBe(ctx.Turn);
    }

    [Fact]
    public void tool_result_helpers_set_the_outcome()
    {
        var v = Visibility.Of(Scope.Room(new RoomId(Guid.NewGuid())));
        ToolResult.Ok("a", v).ShouldBe(new ToolResult(ToolOutcome.Succeeded, "a", v));
        ToolResult.Fail("b", v).ShouldBe(new ToolResult(ToolOutcome.Failed, "b", v));
    }
}
