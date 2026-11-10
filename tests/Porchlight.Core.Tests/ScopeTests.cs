namespace Porchlight.Core.Tests;

public class ScopeTests
{
    [Fact]
    public void scope_round_trips()
    {
        Scope[] scopes =
        [
            Scope.Person(new PersonId(Guid.NewGuid())),
            Scope.Room(new RoomId(Guid.NewGuid())),
            Scope.Circle(new CircleId(Guid.NewGuid())),
            Scope.Agent(new AgentId("jules")),
        ];

        foreach (var s in scopes)
        {
            (Scope.TryParse(s.ToString(), out var p) && p == s).ShouldBeTrue(s.ToString());
        }
    }

    [Fact]
    public void scope_string_forms()
    {
        var g = Guid.NewGuid();
        Scope.Person(new PersonId(g)).ToString().ShouldBe($"person:{g}");
        Scope.Room(new RoomId(g)).ToString().ShouldBe($"room:{g}");
        Scope.Circle(new CircleId(g)).ToString().ShouldBe($"circle:{g}");
        Scope.Agent(new AgentId("jules")).ToString().ShouldBe("agent:jules");
    }

    [Theory]
    [InlineData("")]
    [InlineData("person:")]
    [InlineData("person:not-a-guid")]
    [InlineData("planet:x")]
    [InlineData("agent:Bad Slug")]
    public void scope_rejects_garbage(string s) =>
        Scope.TryParse(s, out _).ShouldBeFalse();
}
