using System.Text.Json;
using System.Text.Json.Serialization;
using Marten;
using Meshstead.Agents;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ThreadActivitySpecs(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public async Task activity_endpoint_returns_scoped_runs_and_processes_without_leaking_internal_fields_and_blocks_outsiders()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var now = DateTimeOffset.UtcNow;

        var run = new SubagentRun
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            RoomId = fam.G,
            ParentThreadId = fam.GThread,
            ParentTurnId = Guid.NewGuid(),
            ParentAgentId = "jules",
            SpeakerId = fam.Jeff,
            Audience = [fam.Jeff, fam.Amanda],
            TargetAgentId = "jules",
            Depth = 1,
            MaxDepth = 3,
            MaxSteps = 6,
            Step = 1,
            AllowedTools = ["current_time"],
            TaskPrompt = "Inspect recent logs and report summary.",
            ContextSummary = "INTERNAL_CONTEXT_SHOULD_NOT_BE_EXPOSED",
            Status = SubagentStatus.Running,
            InputTokens = 120,
            OutputTokens = 45,
            CreatedAt = now.AddMinutes(-1),
            StartedAt = now.AddSeconds(-50),
        };
        var stepRecord = new SubagentStepRecord
        {
            Id = SubagentStepRecord.IdFor(run.Id, 1),
            RunId = run.Id,
            OrgId = orgId,
            RoomId = fam.G,
            ParentThreadId = fam.GThread,
            Step = 1,
            At = now.AddSeconds(-40),
            Calls =
            [
                new SubagentCall
                {
                    CallId = "call-1",
                    Tool = "current_time",
                    ArgumentsJson = "{\"secretArg\":\"SECRET_ARG_VALUE\"}",
                    Outcome = ToolOutcome.Succeeded,
                    Content = "SECRET_RAW_TOOL_CONTENT",
                    Scope = $"room:{fam.G}",
                    Withheld = true,
                },
            ],
        };

        var watch = new BackgroundProcessWatch
        {
            Id = BackgroundProcessWatch.IdFor("ws-secret-key", "p-123456789abc"),
            ProcessId = "p-123456789abc",
            WorkspaceKey = "ws-secret-key",
            Name = "dev-server",
            CommandSummary = "pnpm dev --port 5173",
            OrgId = orgId,
            RoomId = fam.G,
            ThreadId = fam.GThread,
            AgentId = "jules",
            SpeakerId = fam.Jeff,
            StartedAt = now.AddMinutes(-2),
            Status = BackgroundProcessWatchStatus.Watching,
            PollCount = 3,
        };

        // Other thread's items in the same org must NOT appear in GThread's activity.
        var otherRun = new SubagentRun
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            RoomId = fam.PJ,
            ParentThreadId = fam.PJThread,
            ParentTurnId = Guid.NewGuid(),
            ParentAgentId = "jules",
            SpeakerId = fam.Jeff,
            TargetAgentId = "jules",
            TaskPrompt = "Private thread task",
            Status = SubagentStatus.Running,
            CreatedAt = now,
        };

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(run);
            s.Store(stepRecord);
            s.Store(watch);
            s.Store(otherRun);
            await s.SaveChangesAsync();
        }

        // Room members (Jeff and Amanda) can read thread activity.
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/activity");
            s.StatusCodeShouldBe(200);
        });
        var raw = await res.ReadAsTextAsync();
        raw.ShouldNotContain("SECRET_RAW_TOOL_CONTENT");
        raw.ShouldNotContain("SECRET_ARG_VALUE");
        raw.ShouldNotContain("INTERNAL_CONTEXT_SHOULD_NOT_BE_EXPOSED");
        raw.ShouldNotContain("ws-secret-key");
        raw.ShouldNotContain("Private thread task");

        var activity = JsonSerializer.Deserialize<ThreadActivityView>(raw, WebJson)!;
        activity.ThreadId.ShouldBe(fam.GThread);
        var runView = activity.SubagentRuns.ShouldHaveSingleItem();
        runView.Id.ShouldBe(run.Id);
        runView.Status.ShouldBe(SubagentStatus.Running);
        runView.Step.ShouldBe(1);
        runView.MaxSteps.ShouldBe(6);
        runView.TargetAgentName.ShouldBe("Jules");
        runView.Steps.ShouldHaveSingleItem().Calls.ShouldHaveSingleItem().Withheld.ShouldBeTrue();

        var procView = activity.Processes.ShouldHaveSingleItem();
        procView.ProcessId.ShouldBe("p-123456789abc");
        procView.Name.ShouldBe("dev-server");
        procView.Status.ShouldBe(BackgroundProcessWatchStatus.Watching);
        procView.PollCount.ShouldBe(3);

        // Strict room access: Gus (org outsider to Room G) gets fixed 404.
        var outsiderRes = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Gus);
            s.Get.Url($"/api/threads/{fam.GThread}/activity");
            s.StatusCodeShouldBe(404);
        });
        (await outsiderRes.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);

        // Removing Amanda from Room G immediately denies access (404).
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{fam.G}/people");
            s.StatusCodeShouldBe(204);
        });
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/activity");
            s.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task subagent_and_process_lifecycle_push_threadActivityChanged_only_to_joined_room_members()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["delegate_task", "current_time"]);
        var orgId = await f.OrgOfAsync(fam.Jeff);

        var parentSteps = new Queue<FakeStep>(
        [
            new FakeStep(Calls:
            [
                new FakeCall("d1", "delegate_task", JsonSerializer.Serialize(new
                {
                    task = "Check time for activity feed",
                    max_steps = 3,
                })),
            ]),
            new FakeStep(Text: "Delegated task."),
            new FakeStep(Text: "Completed delegated task."),
        ]);
        var childSteps = new Queue<FakeStep>(
        [
            new FakeStep(Calls: [new FakeCall("sc1", "current_time", "{}")]),
            new FakeStep(Text: "Time check complete."),
        ]);
        f.Model.ChooseStep = (msgs, _) =>
        {
            var sys = msgs.FirstOrDefault()?.Text ?? "";
            if (sys.Contains("## Subagent execution", StringComparison.Ordinal))
                return childSteps.Count > 0 ? childSteps.Dequeue() : null;
            return parentSteps.Count > 0 ? parentSteps.Dequeue() : null;
        };

        await using var amanda = await HubClient.ConnectAsync(f, fam.Amanda);
        await using var gus = await HubClient.ConnectAsync(f, fam.Gus);
        await amanda.JoinAsync(fam.GThread);

        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules delegate a check");

        var activityPush = await amanda.WaitForAsync((name, p) =>
            name == "threadActivityChanged" && p.GetProperty("threadId").GetGuid() == fam.GThread);
        activityPush.GetProperty("threadId").GetGuid().ShouldBe(fam.GThread);

        // Activity endpoint now shows the completed run.
        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/activity");
            s.StatusCodeShouldBe(200);
        });
        var activity = JsonSerializer.Deserialize<ThreadActivityView>(await res.ReadAsTextAsync(), WebJson)!;
        var run = activity.SubagentRuns.ShouldHaveSingleItem();
        run.Status.ShouldBe(SubagentStatus.Completed);
        run.ResultSummary.ShouldNotBeNull().ShouldContain("Time check complete.");

        // Gus (not in Room G) never receives threadActivityChanged.
        await HubClient.SentinelAsync(f, gus);
        gus.Received.Where(r => r.Name == "threadActivityChanged").ShouldBeEmpty();

        // Background process completion also emits threadActivityChanged.
        amanda.Clear();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new BackgroundProcessWatch
            {
                Id = BackgroundProcessWatch.IdFor("ws-test", "p-abcdef123456"),
                ProcessId = "p-abcdef123456",
                WorkspaceKey = "ws-test",
                Name = "test-runner",
                CommandSummary = "dotnet test",
                OrgId = orgId,
                RoomId = fam.G,
                ThreadId = fam.GThread,
                AgentId = "jules",
                SpeakerId = fam.Jeff,
                StartedAt = DateTimeOffset.UtcNow,
                Status = BackgroundProcessWatchStatus.Completed,
                ExitCode = 0,
                CompletedAt = DateTimeOffset.UtcNow,
            });
            await s.SaveChangesAsync();
        }

        await f.Host.Services.GetRequiredService<IThreadActivityNotifier>()
            .ActivityChangedAsync(fam.GThread, fam.G, CancellationToken.None);

        await amanda.WaitForAsync((name, p) =>
            name == "threadActivityChanged" && p.GetProperty("threadId").GetGuid() == fam.GThread);

        var res2 = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Get.Url($"/api/threads/{fam.GThread}/activity");
            s.StatusCodeShouldBe(200);
        });
        var activity2 = JsonSerializer.Deserialize<ThreadActivityView>(await res2.ReadAsTextAsync(), WebJson)!;
        var proc = activity2.Processes.ShouldHaveSingleItem();
        proc.ProcessId.ShouldBe("p-abcdef123456");
        proc.ExitCode.ShouldBe(0);
    }
}
