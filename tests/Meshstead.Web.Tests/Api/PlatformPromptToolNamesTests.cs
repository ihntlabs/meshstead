using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// <c>Meshstead.Agent</c> can't reference <c>Meshstead.Tools</c>, so the platform prompt keeps the workspace tools' names as
/// strings. This pins them to the tools actually registered: rename a tool and this goes red instead of the prompt going quiet.
/// </summary>
[Collection("meshstead")]
public class PlatformPromptToolNamesTests(MeshsteadFixture f)
{
    [Fact]
    public void the_prompts_tool_names_are_registered_tools()
    {
        var registered = f.Host.Services.GetRequiredService<IToolCatalog>().All.Select(t => t.Name).ToHashSet();

        foreach (var name in PlatformPrompt.WorkspaceTools.Append(PlatformPrompt.ShareFileTool))
            registered.ShouldContain(name);
    }

    [Fact]
    public void the_tools_own_names_are_the_prompts_workspace_tools()
    {
        PlatformPrompt.WorkspaceTools.OrderBy(n => n).ShouldBe(
            new[] { TerminalTool.Name, ExecuteCodeTool.Name, ReadFileTool.Name, WriteFileTool.Name, EditFileTool.Name, ListFilesTool.Name, SearchFilesTool.Name, ProcessTool.Name, BrowserTool.Name }.OrderBy(n => n));
    }

    [Fact]
    public void the_share_file_name_is_one_string()
    {
        ToolOutputChecks.ShareFileTool.ShouldBe(PlatformPrompt.ShareFileTool);
        ShareFileTool.Name.ShouldBe(PlatformPrompt.ShareFileTool);
    }
}
