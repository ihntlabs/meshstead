using System.Text.Json;
using System.Text.Json.Serialization;
using Alba;
using Marten;
using Meshstead.Messages;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Web.Chat;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Subagents;

[Collection("meshstead")]
public class SubagentCheckpointSpecs(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public async Task pending_step_checkpoint_skips_llm_and_completed_calls_on_resume()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["current_time"]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var leaseId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var run = new SubagentRun
        {
            Id = runId,
            OrgId = orgId,
            RoomId = fam.G,
            ParentThreadId = fam.GThread,
            ParentTurnId = Guid.NewGuid(),
            ParentAgentId = "jules",
            SpeakerId = fam.Jeff,
            Audience = [fam.Jeff, fam.Amanda],
            TargetAgentId = "jules",
            MaxSteps = 5,
            Step = 0,
            AllowedTools = ["current_time"],
            TaskPrompt = "Check time and finish.",
            Status = SubagentStatus.Paused,
            StartedAt = now.AddMinutes(-30),
            ActiveElapsed = TimeSpan.FromSeconds(5),
            LeaseId = leaseId,
            PendingStep = new SubagentPendingStep
            {
                Step = 1,
                DecidedAt = now.AddMinutes(-29),
                RequestedCalls =
                [
                    new SubagentCall { CallId = "c1", Tool = "current_time", ArgumentsJson = "{}" },
                    new SubagentCall { CallId = "c2", Tool = "current_time", ArgumentsJson = "{}" },
                ],
                CompletedCalls =
                [
                    new SubagentCall
                    {
                        CallId = "c1",
                        Tool = "current_time",
                        ArgumentsJson = "{}",
                        Outcome = ToolOutcome.Succeeded,
                        Content = "cached-time-c1",
                        Scope = $"room:{fam.G:N}",
                    },
                ],
            },
        };

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(run);
            await s.SaveChangesAsync();
        }

        // Only step 2 (final answer) should hit the LLM; step 1's LLM call and c1 must be skipped.
        f.Model.ChooseStep = (_, _) => new FakeStep(Text: "Finished from checkpoint.");

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.GThread}/subagents/{runId}/resume");
                s.StatusCodeShouldBe(202);
            });
        }));

        await using var q = f.Query();
        var finished = await q.LoadAsync<SubagentRun>(runId);
        finished.ShouldNotBeNull();
        finished.Status.ShouldBe(SubagentStatus.Completed);
        finished.ResumeCount.ShouldBe(1);
        finished.PendingStep.ShouldBeNull();
        var steps = await Meshstead.Rooms.ThreadActivityReader.StepsOfRunAsync(q, runId);
        steps.Count.ShouldBe(2);
        steps[0].Id.ShouldBe(SubagentStepRecord.IdFor(runId, 1));
        steps[1].Id.ShouldBe(SubagentStepRecord.IdFor(runId, 2));
        steps[0].Calls.Count.ShouldBe(2);
        steps[0].Calls[0].Content.ShouldBe("cached-time-c1");

        // SubagentRun JSON must not embed the Steps array anymore (M-S2).
        await using (var conn = f.Host.DocumentStore().Storage.Database.CreateConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT data::text FROM {f.Host.DocumentStore().Options.DatabaseSchemaName}.mt_doc_subagentrun WHERE id = @id";
            cmd.Parameters.Add(new Npgsql.NpgsqlParameter("id", runId));
            var rawJson = (string)(await cmd.ExecuteScalarAsync())!;
            rawJson.ShouldNotContain("\"Steps\"");
        }

        // Erasing the parent thread deletes all SubagentStepRecord rows too.
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Delete.Url($"/api/threads/{fam.GThread}");
                s.StatusCodeShouldBe(202);
            });
        }));

        await using var qAfter = f.Query();
        (await Meshstead.Rooms.ThreadActivityReader.StepsOfRunAsync(qAfter, runId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task startup_upgrade_migrates_legacy_embedded_steps_idempotently()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var schema = f.Host.DocumentStore().Options.DatabaseSchemaName;

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new SubagentRun
            {
                Id = runId,
                OrgId = orgId,
                RoomId = fam.G,
                ParentThreadId = fam.GThread,
                ParentTurnId = Guid.NewGuid(),
                ParentAgentId = "jules",
                SpeakerId = fam.Jeff,
                TargetAgentId = "jules",
                Status = SubagentStatus.Completed,
                Step = 2,
                CreatedAt = now,
            });
            await s.SaveChangesAsync();
        }

        // Inject a legacy embedded Steps array into mt_doc_subagentrun.data.
        var legacyStepsJson = JsonSerializer.Serialize(new object[]
        {
            new
            {
                Step = 1,
                AssistantText = "Step one text",
                Calls = new[]
                {
                    new { CallId = "leg-1", Tool = "current_time", ArgumentsJson = "{}", Outcome = 0, Content = "12:00", Scope = $"room:{fam.G}" }
                },
                At = now,
            },
            new
            {
                Step = 2,
                AssistantText = "Step two done",
                Calls = Array.Empty<object>(),
                At = now.AddSeconds(1),
            },
        });
        await using (var conn = f.Host.DocumentStore().Storage.Database.CreateConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"UPDATE {schema}.mt_doc_subagentrun SET data = jsonb_set(data, '{{Steps}}', @steps::jsonb) WHERE id = @id";
            cmd.Parameters.Add(new Npgsql.NpgsqlParameter("steps", legacyStepsJson));
            cmd.Parameters.Add(new Npgsql.NpgsqlParameter("id", runId));
            (await cmd.ExecuteNonQueryAsync()).ShouldBe(1);
        }

        var migratedFirst = await Meshstead.Web.SubagentStepsUpgradeInitialData.RunAsync(f.Host.DocumentStore(), CancellationToken.None);
        migratedFirst.ShouldBe(2);

        // Second run is a no-op.
        var migratedSecond = await Meshstead.Web.SubagentStepsUpgradeInitialData.RunAsync(f.Host.DocumentStore(), CancellationToken.None);
        migratedSecond.ShouldBe(0);

        await using var q = f.Query();
        var steps = await Meshstead.Rooms.ThreadActivityReader.StepsOfRunAsync(q, runId);
        steps.Count.ShouldBe(2);
        steps[0].AssistantText.ShouldBe("Step one text");
        steps[0].Calls.ShouldHaveSingleItem().Content.ShouldBe("12:00");
        steps[1].AssistantText.ShouldBe("Step two done");

        await using (var checkConn = f.Host.DocumentStore().Storage.Database.CreateConnection())
        {
            await checkConn.OpenAsync();
            await using var checkCmd = checkConn.CreateCommand();
            checkCmd.CommandText = $"SELECT data ? 'Steps' FROM {schema}.mt_doc_subagentrun WHERE id = @id";
            checkCmd.Parameters.Add(new Npgsql.NpgsqlParameter("id", runId));
            ((bool)(await checkCmd.ExecuteScalarAsync())!).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task watchdog_auto_resumes_up_to_limit_then_parks_paused_with_parent_notice()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["current_time"]);
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var leaseId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var expired = DateTimeOffset.UtcNow.AddMinutes(-1);

        var run = new SubagentRun
        {
            Id = runId,
            OrgId = orgId,
            RoomId = fam.G,
            ParentThreadId = fam.GThread,
            ParentTurnId = Guid.NewGuid(),
            ParentAgentId = "jules",
            SpeakerId = fam.Jeff,
            Audience = [fam.Jeff, fam.Amanda],
            TargetAgentId = "jules",
            MaxSteps = 5,
            Step = 0,
            AllowedTools = ["current_time"],
            TaskPrompt = "Stalled task.",
            Status = SubagentStatus.Running,
            StartedAt = expired.AddMinutes(-5),
            ActiveWindowStartedAt = expired.AddMinutes(-5),
            LeaseId = leaseId,
            LeaseExpiresAt = expired,
            AutoResumeCount = 2, // Already at MaxAutoResumes (2)
        };

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(run);
            await s.SaveChangesAsync();
        }

        f.Model.ChooseStep = (_, _) => new FakeStep(Text: "Parent acknowledged pause.");

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(
            new CheckSubagentRun(runId, 1, leaseId, expired));

        await using var q = f.Query();
        var paused = await q.LoadAsync<SubagentRun>(runId);
        paused.ShouldNotBeNull();
        paused.Status.ShouldBe(SubagentStatus.Paused);
        paused.CanResume.ShouldBeTrue();
        paused.CompletionInjected.ShouldBeFalse();
        paused.LeaseId.ShouldBeNull();
    }

    [Fact]
    public async Task resume_endpoint_enforces_speaker_owner_admin_and_activity_fields()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new SubagentRun
            {
                Id = runId,
                OrgId = orgId,
                RoomId = fam.G,
                ParentThreadId = fam.GThread,
                ParentTurnId = Guid.NewGuid(),
                ParentAgentId = "jules",
                SpeakerId = fam.Jeff,
                Audience = [fam.Jeff, fam.Amanda],
                TargetAgentId = "jules",
                MaxSteps = 5,
                Step = 1,
                TaskPrompt = "Paused run.",
                Status = SubagentStatus.Paused,
                LastCheckpointAt = now,
                RetryReason = "Rate limited",
                NextRetryAt = now.AddSeconds(30),
            });
            await s.SaveChangesAsync();
        }

        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Amanda);
            s.Post.Url($"/api/threads/{fam.GThread}/subagents/{runId}/resume");
            s.StatusCodeShouldBe(403);
        });

        var res = await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Get.Url($"/api/threads/{fam.GThread}/activity");
            s.StatusCodeShouldBe(200);
        });
        var raw = await res.ReadAsTextAsync();
        var activity = JsonSerializer.Deserialize<ThreadActivityView>(raw, WebJson)!;
        var view = activity.SubagentRuns.ShouldHaveSingleItem();
        view.CanResume.ShouldBeTrue();
        view.RetryReason.ShouldBe("Rate limited");
        view.LastCheckpointAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task timed_out_failed_run_completes_after_manual_resume()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var orgId = await f.OrgOfAsync(fam.Jeff);
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new SubagentRun
            {
                Id = runId,
                OrgId = orgId,
                RoomId = fam.G,
                ParentThreadId = fam.GThread,
                ParentTurnId = Guid.NewGuid(),
                ParentAgentId = "jules",
                SpeakerId = fam.Jeff,
                Audience = [fam.Jeff, fam.Amanda],
                TargetAgentId = "jules",
                MaxSteps = 5,
                Step = 1,
                TaskPrompt = "Timed out task.",
                Status = SubagentStatus.Failed,
                FailureReason = "Subagent timed out after 600s.",
                StartedAt = now.AddMinutes(-20),
                ActiveElapsed = TimeSpan.FromMinutes(15), // Exceeds SubagentSettings.Timeout (10m)
                CompletedAt = now.AddMinutes(-5),
                CompletionInjected = true,
            });
            await s.SaveChangesAsync();
        }

        f.Model.ChooseStep = (_, _) => new FakeStep(Text: "Completed after timeout resume.");

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.GThread}/subagents/{runId}/resume");
                s.StatusCodeShouldBe(202);
            });
        }));

        await using var q = f.Query();
        var finished = await q.LoadAsync<SubagentRun>(runId);
        finished.ShouldNotBeNull();
        finished.Status.ShouldBe(SubagentStatus.Completed);
        finished.ResumeCount.ShouldBe(1);
        finished.CompletionInjected.ShouldBeTrue();
    }
}
