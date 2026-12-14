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
        types.ShouldNotContain(typeof(SkillRunScriptTool));
        types.ShouldNotContain(typeof(ReadFileTool));
        types.ShouldNotContain(typeof(WriteFileTool));
        types.ShouldNotContain(typeof(EditFileTool));
        types.ShouldNotContain(typeof(ListFilesTool));
        types.ShouldNotContain(typeof(SearchFilesTool));
        types.ShouldNotContain(typeof(ProcessTool));
        types.ShouldNotContain(typeof(ShareFileTool));
        types.ShouldNotContain(typeof(WorkspacePreviewTool));
        // The tools that need no sandbox are still there.
        types.ShouldContain(typeof(CurrentTimeTool));
        types.ShouldContain(typeof(SessionSearchTool));
    }

    [Fact]
    public void with_a_url_they_are()
    {
        var types = ToolTypes(("Meshstead:Sandbox:Url", "http://sandbox.test"), ("Meshstead:Sandbox:Token", new string('t', 40)));

        types.ShouldContain(typeof(TerminalTool));
        types.ShouldContain(typeof(ExecuteCodeTool));
        types.ShouldContain(typeof(SkillRunScriptTool));
        types.Count(t => t == typeof(TerminalTool)).ShouldBe(1);
        types.Count(t => t == typeof(SkillRunScriptTool)).ShouldBe(1);
        foreach (var file in new[] { typeof(ReadFileTool), typeof(WriteFileTool), typeof(EditFileTool), typeof(ListFilesTool), typeof(SearchFilesTool), typeof(ProcessTool), typeof(ShareFileTool), typeof(WorkspacePreviewTool) })
        {
            types.ShouldContain(file);
            types.Count(t => t == file).ShouldBe(1);
        }
        new TerminalTool().Definition.Name.ShouldBe("terminal");
        new ExecuteCodeTool().Definition.Name.ShouldBe("execute_code");
        var runScriptDef = new SkillRunScriptTool().Definition;
        runScriptDef.Name.ShouldBe("skill_run_script");
        runScriptDef.Group.ShouldBe(ToolGroups.Skills);
        ToolLimits.IsLong(runScriptDef).ShouldBeTrue();
        new ReadFileTool().Definition.Name.ShouldBe("read_file");
        new WriteFileTool().Definition.Name.ShouldBe("write_file");
        new EditFileTool().Definition.Name.ShouldBe("edit_file");
        new ListFilesTool().Definition.Name.ShouldBe("list_files");
        new SearchFilesTool().Definition.Name.ShouldBe("search_files");
        new ProcessTool().Definition.Name.ShouldBe("process");
        new ShareFileTool().Definition.Name.ShouldBe("share_file");
        new WorkspacePreviewTool().Definition.Name.ShouldBe("workspace_preview");
    }

    [Fact]
    public void write_file_waits_longer_than_the_client_which_waits_longer_than_the_sandbox()
    {
        // The sandbox ends a write that may make the checkpoint at 55 s; the client waits 58 s; the tool 60 s, so a write
        // that may still land is never called failed before the sandbox has answered. And it stays an ordinary tool.
        SandboxClient.FileWrite.ShouldBe(TimeSpan.FromSeconds(58));
        SandboxClient.FileWrite.ShouldBeGreaterThan(TimeSpan.FromSeconds(55));
        var write = new WriteFileTool().Definition;
        write.Timeout.ShouldBeGreaterThan(SandboxClient.FileWrite);
        ToolLimits.IsLong(write).ShouldBeFalse();
    }

    [Fact]
    public void a_first_write_covers_the_manifest_and_its_call_within_the_ordinary_timeout()
    {
        // A turn's first changing call asks for the before-manifest first: the client gives it 15 s (the sandbox's own 10 s
        // bound and a margin), then waits out the write itself (58 s). 75 s covers both with room to spare, and no unrelated
        // tool moves: the file tools stay ordinary, the commands stay long.
        var allowance = TimeSpan.FromSeconds(15);
        SandboxClient.FileWrite.ShouldBe(TimeSpan.FromSeconds(58));
        var write = new WriteFileTool().Definition;
        write.Timeout.ShouldBeGreaterThan(SandboxClient.FileWrite + allowance);
        write.Timeout.ShouldBeLessThanOrEqualTo(ToolLimits.Ordinary);
        ToolLimits.IsLong(write).ShouldBeFalse();
        new ReadFileTool().Definition.Timeout.ShouldBeLessThanOrEqualTo(ToolLimits.Ordinary);
        new ListFilesTool().Definition.Timeout.ShouldBeLessThanOrEqualTo(ToolLimits.Ordinary);
        ToolLimits.IsLong(new TerminalTool().Definition).ShouldBeTrue();
        ToolLimits.IsLong(new ExecuteCodeTool().Definition).ShouldBeTrue();
    }

    [Fact]
    public void a_default_command_receives_its_time_plus_the_overhead()
    {
        // 180 s of command and 45 s of starting it and bringing its output back: the long budget a call arrives with when its
        // agent sets none, and what a default command gets at the sandbox.
        ToolLimits.CallOverheadSeconds.ShouldBe(45);
        ToolRegistry.DefaultLongBudget.ShouldBe(TimeSpan.FromSeconds(ToolLimits.DefaultCommandSeconds + 45));
    }

    [Fact]
    public void board_tools_include_card_dispatch_in_boards_group_and_card_create_has_dispatch_flag()
    {
        var types = ToolTypes();
        types.ShouldContain(typeof(Meshstead.Tools.Boards.CardDispatchTool));
        types.Count(t => t == typeof(Meshstead.Tools.Boards.CardDispatchTool)).ShouldBe(1);

        var dispatchDef = new Meshstead.Tools.Boards.CardDispatchTool().Definition;
        dispatchDef.Name.ShouldBe("card_dispatch");
        dispatchDef.Group.ShouldBe(ToolGroups.Boards);
        dispatchDef.Effect.ShouldBe(ToolEffect.Write);

        var createDef = new Meshstead.Tools.Boards.CardCreateTool().Definition;
        createDef.ParametersSchema.ShouldContain("\"dispatch\"");
        createDef.Group.ShouldBe(ToolGroups.Boards);
    }
}
