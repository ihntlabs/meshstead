using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

/// <summary>
/// The sandbox tools exist only when a sandbox is set up: without one there is no tool for an admin to tick. Read from
/// the registrations themselves, so no tool has to be built.
/// </summary>
public class ToolRegistrationTests
{
    private static readonly string[] SandboxTools = ["execute_code", "terminal"];

    private static List<Type?> ToolTypes(params (string Key, string Value)[] settings)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();
        var services = new ServiceCollection().AddMeshsteadTools(config);
        return [.. services.Where(d => d.ServiceType == typeof(ITool)).Select(d => d.ImplementationType)];
    }

    [Fact]
    public void without_a_sandbox_url_no_sandbox_tool_is_registered()
    {
        var types = ToolTypes();

        types.ShouldNotContain(typeof(TerminalTool));
        types.ShouldNotContain(typeof(ExecuteCodeTool));
        // The tools that need no sandbox are still there.
        types.ShouldContain(typeof(CurrentTimeTool));
    }

    [Fact]
    public void with_a_url_they_are()
    {
        var types = ToolTypes(("Meshstead:Sandbox:Url", "http://sandbox.test"), ("Meshstead:Sandbox:Token", new string('t', 40)));

        types.ShouldContain(typeof(TerminalTool));
        types.ShouldContain(typeof(ExecuteCodeTool));
        types.Count(t => t == typeof(TerminalTool)).ShouldBe(1);
        new TerminalTool().Definition.Name.ShouldBe(SandboxTools[1]);
        new ExecuteCodeTool().Definition.Name.ShouldBe(SandboxTools[0]);
    }
}
