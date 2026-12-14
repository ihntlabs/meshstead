using JasperFx.Events;
using Meshstead.Agents;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;

namespace Meshstead.Core.Tests.Turns;

public class PreCompletionVerifierTests
{
    private const string EmptySchema = """{"type":"object","properties":{}}""";

    private static ToolDefinition Tool(string name) =>
        new(name, "desc", EmptySchema, ToolEffect.Write, TimeSpan.FromSeconds(10), Group: ToolGroups.Workspace);

    private static TurnStepRecord Step(int step, params StepCall[] calls) => new()
    {
        Id = $"t:{step}",
        Step = step,
        Version = step,
        Calls = [.. calls],
    };

    private static StepCall DoneCall(string tool, string pathOrCmd, ToolOutcome outcome = ToolOutcome.Succeeded)
    {
        var args = tool is "write_file" or "edit_file"
            ? $$"""{"path":"{{pathOrCmd}}"}"""
            : $$"""{"command":"{{pathOrCmd}}"}""";
        return new StepCall
        {
            CallId = Guid.NewGuid().ToString("N")[..8],
            Tool = tool,
            ArgumentsJson = args,
            State = StepCallState.Done,
            Outcome = outcome,
            Content = "ok",
        };
    }

    [Fact]
    public void nudges_once_when_code_file_was_edited_without_post_edit_verification()
    {
        var steps = new[] { Step(1, DoneCall("edit_file", "src/App.cs")) };
        var offered = new[] { Tool("edit_file"), Tool("terminal") };

        var verdict = PreCompletionVerifier.Evaluate(steps, offered, alreadyNudged: false);

        verdict.ShouldNudge.ShouldBeTrue();
        verdict.UnverifiedPaths.ShouldBe(["src/App.cs"]);
        verdict.NudgeMessage.ShouldNotBeNull().ShouldContain("`src/App.cs`");
    }

    [Fact]
    public void never_loops_more_than_once_when_already_nudged()
    {
        var steps = new[] { Step(1, DoneCall("write_file", "web/src/App.vue")) };
        var offered = new[] { Tool("write_file"), Tool("execute_code") };

        var first = PreCompletionVerifier.Evaluate(steps, offered, alreadyNudged: false);
        first.ShouldNudge.ShouldBeTrue();

        var second = PreCompletionVerifier.Evaluate(steps, offered, alreadyNudged: true);
        second.ShouldNudge.ShouldBeFalse();
        second.NudgeMessage.ShouldBeNull();
    }

    [Fact]
    public void skips_nudge_for_non_code_prose_files()
    {
        var steps = new[]
        {
            Step(1, DoneCall("write_file", "notes/todo.txt"), DoneCall("edit_file", "README.md"), DoneCall("write_file", "data/export.csv")),
        };
        var offered = new[] { Tool("write_file"), Tool("edit_file"), Tool("terminal") };

        var verdict = PreCompletionVerifier.Evaluate(steps, offered, alreadyNudged: false);

        verdict.ShouldNudge.ShouldBeFalse();
    }

    [Fact]
    public void skips_nudge_when_no_verification_tool_is_offered()
    {
        var steps = new[] { Step(1, DoneCall("write_file", "src/App.cs")) };
        var offered = new[] { Tool("write_file"), Tool("read_file") };

        var verdict = PreCompletionVerifier.Evaluate(steps, offered, alreadyNudged: false);

        verdict.ShouldNudge.ShouldBeFalse();
    }

    [Fact]
    public void skips_nudge_when_terminal_or_execute_code_ran_after_last_edit()
    {
        var verified = new[]
        {
            Step(1, DoneCall("edit_file", "src/Service.cs")),
            Step(2, DoneCall("terminal", "dotnet test")),
        };
        var offered = new[] { Tool("edit_file"), Tool("terminal") };

        PreCompletionVerifier.Evaluate(verified, offered, alreadyNudged: false).ShouldNudge.ShouldBeFalse();
        PreCompletionVerifier.BuildNudgePromptNote(verified, offered).ShouldBeNull();

        // A subsequent code edit after the earlier verification DOES require verification again.
        var editedAgain = new[]
        {
            Step(1, DoneCall("edit_file", "src/Service.cs")),
            Step(2, DoneCall("terminal", "dotnet test")),
            Step(3, DoneCall("write_file", "src/Helper.ts")),
        };
        var again = PreCompletionVerifier.Evaluate(editedAgain, offered, alreadyNudged: false);
        again.ShouldNudge.ShouldBeTrue();
        again.UnverifiedPaths.ShouldBe(["src/Helper.ts"]);
    }

    [Fact]
    public void skips_nudge_when_user_denied_verification_command()
    {
        var steps = new[]
        {
            Step(1, DoneCall("edit_file", "src/Service.cs")),
            Step(2, DoneCall("terminal", "dotnet test", outcome: ToolOutcome.Denied)),
        };
        var offered = new[] { Tool("edit_file"), Tool("terminal") };

        PreCompletionVerifier.Evaluate(steps, offered, alreadyNudged: false).ShouldNudge.ShouldBeFalse();
    }

    [Fact]
    public void turn_record_projection_tracks_verification_nudged_flag()
    {
        var projection = new TurnRecordProjection();
        var turnId = Guid.NewGuid();
        var threadId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var normal = new TurnStepDecided(turnId, 1, Guid.NewGuid(), "jules", null, [], null, now);
        var record = projection.Evolve(null, turnId, new Event<TurnStepDecided>(normal) { StreamId = threadId });
        record.VerificationNudged.ShouldBeFalse();

        var nudged = new TurnStepDecided(turnId, 2, Guid.NewGuid(), "jules", null, [], null, now, VerificationNudge: true);
        record = projection.Evolve(record, turnId, new Event<TurnStepDecided>(nudged) { StreamId = threadId });
        record.VerificationNudged.ShouldBeTrue();
    }

    [Fact]
    public void prompt_builder_puts_verification_nudge_in_tail_without_changing_head()
    {
        var speaker = new PersonId(Guid.NewGuid());
        var ctx = new TurnContext(
            new OrgId(Guid.NewGuid()),
            new RoomId(Guid.NewGuid()),
            new ThreadId(Guid.NewGuid()),
            speaker,
            new HashSet<PersonId> { speaker },
            new AgentId("jules"),
            null,
            [Initiators.Person(speaker)],
            new TurnId(Guid.NewGuid()));
        var agent = new AgentDefinition { Id = "jules", DisplayName = "Jules", Soul = "Help.", Provider = "fake", Model = "m", Tools = ["edit_file", "terminal"] };
        var names = new Dictionary<PersonId, string> { [speaker] = "Jeff" };
        var note = PreCompletionVerifier.Evaluate(
            [Step(1, DoneCall("edit_file", "src/Program.cs"))],
            [Tool("edit_file"), Tool("terminal")],
            alreadyNudged: false).NudgeMessage;

        var baseline = PromptBuilder.Build(ctx, agent, names, [], toolsOffered: true);
        var withNote = PromptBuilder.Build(ctx, agent, names, [], toolsOffered: true, verificationNudgeNote: note);

        withNote[0].Text.ShouldBe(baseline[0].Text);
        withNote[^1].Text.ShouldContain("## Verification check before finishing");
        withNote[^1].Text.ShouldContain("`src/Program.cs`");
    }

    [Fact]
    public void has_verification_headroom_requires_two_steps_and_remaining_budgets()
    {
        var start = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        var record = new TurnRecord
        {
            Id = Guid.NewGuid(),
            StartedAt = start,
            InputTokens = 1_000,
            OutputTokens = 500,
        };
        var settings = new TurnSettings
        {
            MaxSteps = 10,
            MaxTurnDuration = TimeSpan.FromMinutes(10),
            MaxTurnTokens = 10_000,
        };

        // At step 8 of 10: step 9 runs verification, step 10 delivers final reply -> headroom exists.
        PreCompletionVerifier.HasVerificationHeadroom(record, currentStep: 8, settings, start.AddMinutes(1), "Jules").ShouldBeTrue();
        // At step 9 or 10 of 10: no room for both verification + final reply -> must not discard valid reply.
        PreCompletionVerifier.HasVerificationHeadroom(record, currentStep: 9, settings, start.AddMinutes(1), "Jules").ShouldBeFalse();
        PreCompletionVerifier.HasVerificationHeadroom(record, currentStep: 10, settings, start.AddMinutes(1), "Jules").ShouldBeFalse();

        // Exhausted wall-clock duration or token budget -> no headroom.
        PreCompletionVerifier.HasVerificationHeadroom(record, currentStep: 2, settings, start.AddMinutes(11), "Jules").ShouldBeFalse();
        record.InputTokens = 9_600;
        PreCompletionVerifier.HasVerificationHeadroom(record, currentStep: 2, settings, start.AddMinutes(1), "Jules").ShouldBeFalse();
    }

    [Fact]
    public void skill_run_script_settles_unverified_edits_and_declared_commands_shape_nudge()
    {
        var offered = new[] { Tool("edit_file"), Tool(Meshstead.Skills.SkillTools.RunScript) };
        var steps = new[] { Step(1, DoneCall("edit_file", "src/App.cs")) };

        var declared = WorkspaceInstructions.ExtractVerificationCommands(
        [
            new WorkspaceInstructionFile("AGENTS.md", "---\nverify:\n  - dotnet test\n  - pnpm lint\n---\n<!-- meshstead:verify pnpm typecheck -->\n<!-- meshstead:verify dotnet test -->", false),
            new WorkspaceInstructionFile("sub/AGENTS.md", "<!-- meshstead:verify extra-ignored-fourth -->", false),
        ]);

        declared.ShouldBe(["dotnet test", "pnpm lint", "pnpm typecheck"]);

        var verdict = PreCompletionVerifier.Evaluate(steps, offered, alreadyNudged: false, declared);
        verdict.ShouldNudge.ShouldBeTrue();
        verdict.NudgeMessage.ShouldNotBeNull();
        verdict.NudgeMessage.ShouldContain("`dotnet test`");
        verdict.NudgeMessage.ShouldContain("`pnpm lint`");
        verdict.NudgeMessage.ShouldContain("`pnpm typecheck`");
        verdict.NudgeMessage.ShouldContain("skill_run_script");

        var afterScript = new[]
        {
            Step(1, DoneCall("edit_file", "src/App.cs")),
            Step(2, DoneCall(Meshstead.Skills.SkillTools.RunScript, "scripts/check.py")),
        };
        PreCompletionVerifier.Evaluate(afterScript, offered, alreadyNudged: false, declared).ShouldNudge.ShouldBeFalse();
    }

    [Fact]
    public void platform_prompt_and_skill_friction_recognize_skill_run_script()
    {
        var promptWithExec = PlatformPrompt.Skills(["skill_view", "terminal"], [])!.Text;
        promptWithExec.ShouldContain("skill_run_script");

        var promptWriteOnly = PlatformPrompt.Skills(["skill_view", "write_file"], [])!.Text;
        promptWriteOnly.ShouldContain("write it into your workspace");

        var turnId = Guid.NewGuid();
        var at = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var report = Meshstead.Skills.SkillReviewFriction.Extract(
            [new TurnRecord { Id = turnId, Agent = "jules", StartedAt = at, LastActivityAt = at }],
            [],
            [
                new TurnStepRecord
                {
                    TurnId = turnId,
                    Step = 1,
                    Version = 2,
                    Agent = "jules",
                    Calls = [new StepCall { Tool = Meshstead.Skills.SkillTools.RunScript, ArgumentsJson = """{"skill":"deploy","path":"scripts/check.py"}""", State = StepCallState.Done, Outcome = ToolOutcome.Succeeded, Content = "ok" }],
                },
            ],
            "jules",
            new HashSet<string> { Meshstead.Skills.SkillTools.RunScript },
            reviewedTo: 0);

        report.SkillUsage["deploy"].Uses.ShouldBe(1);
    }
}
