using Meshstead.Tools;

namespace Meshstead.Core.Tests;

public class ToolRegistryTests
{
    private const string ObjectSchema = """{"type":"object","properties":{}}""";

    private sealed class FakeTool(string name, string description = "Does a thing.", string schema = ObjectSchema, double timeoutSeconds = 5) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, description, schema, ToolEffect.Read, TimeSpan.FromSeconds(timeoutSeconds));

        public Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult<ApprovalNeed?>(null);

        public Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Theory]
    [InlineData("Echo")]
    [InlineData("x")]
    [InlineData("has-dash")]
    [InlineData("echo_tool\n")]
    public void a_bad_name_is_refused_at_registration(string name)
    {
        var e = Should.Throw<InvalidOperationException>(() => new ToolRegistry([new FakeTool(name)]));
        e.Message.ShouldContain($"'{name}'");
    }

    [Fact]
    public void a_good_name_is_accepted()
    {
        var registry = new ToolRegistry([new FakeTool("list_add_2")]);
        registry.TryGet("list_add_2", out var tool).ShouldBeTrue();
        tool.Definition.Name.ShouldBe("list_add_2");
    }

    [Fact]
    public void a_duplicate_name_is_refused()
    {
        var e = Should.Throw<InvalidOperationException>(() => new ToolRegistry([new FakeTool("echo_tool"), new FakeTool("echo_tool")]));
        e.Message.ShouldContain("'echo_tool'");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"type\":\"string\"}")]
    [InlineData("not json")]
    [InlineData("{}")]
    public void a_schema_that_is_not_an_object_is_refused(string schema)
    {
        var e = Should.Throw<InvalidOperationException>(() => new ToolRegistry([new FakeTool("echo_tool", schema: schema)]));
        e.Message.ShouldContain("'echo_tool'");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void an_empty_description_is_refused(string description) =>
        Should.Throw<InvalidOperationException>(() => new ToolRegistry([new FakeTool("echo_tool", description)])).Message.ShouldContain("'echo_tool'");

    [Fact]
    public void a_description_over_1024_characters_is_refused()
    {
        _ = new ToolRegistry([new FakeTool("echo_tool", new string('a', 1024))]);
        Should.Throw<InvalidOperationException>(() => new ToolRegistry([new FakeTool("echo_tool", new string('a', 1025))]))
            .Message.ShouldContain("'echo_tool'");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void a_timeout_that_is_not_positive_is_refused(double seconds) =>
        Should.Throw<InvalidOperationException>(() => new ToolRegistry([new FakeTool("echo_tool", timeoutSeconds: seconds)])).Message.ShouldContain("'echo_tool'");

    [Fact]
    public void a_tool_may_declare_up_to_630_seconds_and_no_more()
    {
        _ = new ToolRegistry([new FakeTool("echo_tool", timeoutSeconds: 60)]);
        // Over 60 s is a long tool (a command), not a mistake.
        _ = new ToolRegistry([new FakeTool("echo_tool", timeoutSeconds: 61)]);
        _ = new ToolRegistry([new FakeTool("echo_tool", timeoutSeconds: 630)]);
        Should.Throw<InvalidOperationException>(() => new ToolRegistry([new FakeTool("echo_tool", timeoutSeconds: 631)]))
            .Message.ShouldBe("The tool 'echo_tool' can't be registered: its timeout is over 630 seconds.");
    }

    [Fact]
    public void tools_are_listed_in_name_order()
    {
        var registry = new ToolRegistry([new FakeTool("zeta"), new FakeTool("alpha"), new FakeTool("alpha_b"), new FakeTool("beta")]);
        registry.All.Select(d => d.Name).ShouldBe(["alpha", "alpha_b", "beta", "zeta"]);
    }

    [Fact]
    public void for_returns_only_the_named_tools_that_exist()
    {
        var registry = new ToolRegistry([new FakeTool("zeta"), new FakeTool("alpha"), new FakeTool("beta")]);
        registry.For(["zeta", "missing", "alpha", "zeta"]).Select(d => d.Name).ShouldBe(["alpha", "zeta"]);
        registry.For([]).ShouldBeEmpty();
        registry.TryGet("missing", out _).ShouldBeFalse();
    }
}
