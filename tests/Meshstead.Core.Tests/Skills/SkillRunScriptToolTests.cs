using Meshstead.Skills;
using Meshstead.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Core.Tests.Skills;

public class SkillRunScriptToolTests
{
    private static readonly IServiceProvider EmptyServices = new ServiceCollection().BuildServiceProvider();

    private static TurnContext PrivateCtx(Guid? org = null, Guid? person = null)
    {
        var orgId = new OrgId(org ?? Guid.NewGuid());
        var personId = new PersonId(person ?? Guid.NewGuid());
        return new TurnContext(
            orgId,
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            personId,
            new HashSet<PersonId> { personId },
            new AgentId("jules"),
            null,
            [],
            new TurnId(Guid.NewGuid()));
    }

    [Theory]
    [InlineData("scripts/check.py", new[] { "hello world", "--flag" }, "python3 -P - 'hello world' '--flag'")]
    [InlineData("scripts/run.sh", new[] { "it's", "$(whoami)" }, "bash -s -- 'it'\\''s' '$(whoami)'")]
    [InlineData("scripts/lint.bash", new string[0], "bash -s --")]
    [InlineData("scripts/build.js", new[] { "-c", "; rm -rf /" }, "node - '-c' '; rm -rf /'")]
    [InlineData("scripts/mod.mjs", new[] { "arg1" }, "node --input-type=module - 'arg1'")]
    [InlineData("scripts/cjs.cjs", new string[0], "node -")]
    public void builds_safe_posix_interpreter_commands(string path, string[] args, string expected)
    {
        SkillRunScriptTool.BuildInterpreterCommand(path, args).ShouldBe(expected);
    }

    [Theory]
    [InlineData("scripts/check.py", true)]
    [InlineData("scripts/sub/check.SH", true)]
    [InlineData("scripts/run.bash", true)]
    [InlineData("scripts/app.js", true)]
    [InlineData("scripts/app.mjs", true)]
    [InlineData("scripts/app.cjs", true)]
    [InlineData("references/notes.py", false)]
    [InlineData("scripts/../secret.py", false)]
    [InlineData("scripts/sub\\check.py", false)]
    [InlineData("scripts/readme.md", false)]
    [InlineData("scripts/", false)]
    public void validates_script_paths_strictly(string path, bool expected)
    {
        SkillRunScriptTool.IsValidScriptPath(path).ShouldBe(expected);
    }

    [Fact]
    public async Task rejects_invalid_arguments_before_touching_store_or_sandbox()
    {
        var tool = new SkillRunScriptTool();
        var ctx = PrivateCtx();

        var badPath = await tool.InvokeAsync(
            new ToolCall("c1", SkillRunScriptTool.Name, """{"skill":"deploy","path":"references/hack.py"}"""),
            ctx, EmptyServices, CancellationToken.None);
        badPath.Outcome.ShouldBe(ToolOutcome.Failed);
        badPath.Content.ShouldContain("scripts/");

        var tooManyArgs = Enumerable.Range(0, SkillRunScriptTool.MaxArgs + 1).Select(i => $"\"a{i}\"");
        var argsResult = await tool.InvokeAsync(
            new ToolCall("c2", SkillRunScriptTool.Name, $$"""{"skill":"deploy","path":"scripts/run.py","args":[{{string.Join(",", tooManyArgs)}}]}"""),
            ctx, EmptyServices, CancellationToken.None);
        argsResult.Outcome.ShouldBe(ToolOutcome.Failed);
        argsResult.Content.ShouldContain("At most");

        var hiddenArg = await tool.InvokeAsync(
            new ToolCall("c3", SkillRunScriptTool.Name, $$"""{"skill":"deploy","path":"scripts/run.py","args":["{{Meshstead.Secrets.SecretForms.Removed}}secret"]}"""),
            ctx, EmptyServices, CancellationToken.None);
        hiddenArg.Outcome.ShouldBe(ToolOutcome.Failed);
        hiddenArg.Content.ShouldBe(WriteFileTool.MaskedContent);
    }
}
