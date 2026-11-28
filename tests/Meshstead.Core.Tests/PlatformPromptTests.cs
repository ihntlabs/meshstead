using Meshstead.Turns;

namespace Meshstead.Core.Tests;

/// <summary>Which platform prompt blocks an agent gets, by its tools. The wording is the prompt's own and is not tested.</summary>
public class PlatformPromptTests
{
    private static readonly string[] AllTools = ["terminal", "share_file"];

    private static string[] Keys(IReadOnlyList<PromptBlock> blocks) => blocks.Select(b => b.Key).ToArray();

    private static string TextOf(IReadOnlyList<PromptBlock> blocks, string key) => blocks.Single(b => b.Key == key).Text;

    [Fact]
    public void blocks_follow_the_tool_list()
    {
        Keys(PlatformPrompt.For(["current_time"], true)).ShouldBe(["core", "tools", "tool-results"]);
        Keys(PlatformPrompt.For(["read_file"], true)).ShouldBe(["core", "tools", "workspace", "tool-results"]);
        Keys(PlatformPrompt.For(["share_file"], true)).ShouldBe(["core", "tools", "files", "tool-results"]);
        Keys(PlatformPrompt.For(["job_manage"], true)).ShouldBe(["core", "tools", "tool-results"]);
        Keys(PlatformPrompt.For(AllTools, true)).ShouldBe(["core", "tools", "workspace", "files", "tool-results"]);
    }

    [Fact]
    public void tools_that_are_not_offered_bring_no_tool_blocks()
    {
        // A tool list says what the agent has; whether tools are offered this turn decides what the head tells it.
        Keys(PlatformPrompt.For(AllTools, false)).ShouldBe(["core"]);
    }

    [Fact]
    public void the_workspace_block_says_whether_containers_run()
    {
        var off = TextOf(PlatformPrompt.For(AllTools, true), "workspace");
        var on = TextOf(PlatformPrompt.For(AllTools, true, machineContainers: true), "workspace");

        on.ShouldNotBe(off);
        TextOf(PlatformPrompt.For(AllTools, true, machineContainers: false), "workspace").ShouldBe(off);
    }

    [Fact]
    public void Under_microVMs_every_workspace_block_says_containers_run()
    {
        foreach (var flag in new[] { false, true })
        {
            var text = TextOf(PlatformPrompt.For(AllTools, true, machineContainers: flag, microVmContainers: true), "workspace");
            text.ShouldContain(PlatformPrompt.ContainersMicroVm);
            text.ShouldNotContain(PlatformPrompt.ContainersOff);
            text.ShouldNotContain(PlatformPrompt.ContainersOn);
        }
        TextOf(PlatformPrompt.For(AllTools, true, microVmContainers: false), "workspace").ShouldContain(PlatformPrompt.ContainersOff);
        TextOf(PlatformPrompt.For(AllTools, true, machineContainers: true, microVmContainers: false), "workspace").ShouldContain(PlatformPrompt.ContainersOn);
    }
}
