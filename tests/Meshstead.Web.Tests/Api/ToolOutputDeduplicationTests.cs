using System.Text.Json;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Turns;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine;
using Wolverine.Tracking;
using static Meshstead.Web.Tests.ArtifactTestData;
using static Meshstead.Web.Tests.ListTestData;

namespace Meshstead.Web.Tests.Api;

[Collection("meshstead")]
public class ToolOutputDeduplicationTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<long> TableRowsHoldingAsync(string table, string marker)
    {
        var schema = f.Host.DocumentStore().Options.DatabaseSchemaName;
        await using var conn = new NpgsqlConnection(f.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"select count(*) from \"{schema}\".\"{table}\" where data::text like @marker", conn);
        cmd.Parameters.AddWithValue("marker", $"%{marker}%");
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task large_write_tool_output_is_persisted_once_in_artifact_and_hydrated_for_the_model()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["write_tool"]);
        const string tailMarker = "DEDUP_UNIQUE_TAIL_MARKER_884422";
        // 25,000 chars: well above InlineResultChars (4,096) and within the default 32,000-token assumed window cap.
        var largeOutput = "HEAD_PREVIEW_START|" + new string('A', 12_000) + tailMarker + new string('B', 12_000);
        f.Tools.Write.Content = largeOutput;

        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c1", "write_tool", "{}")]),
            new FakeStep("verified full payload"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "run the large write tool");

        // 1. The model on step 2 received the full hydrated ~24,050-char payload including tailMarker.
        f.Model.Calls.Count.ShouldBe(2);
        f.Model.Calls[1].Everything().ShouldContain(t => t.Contains(tailMarker, StringComparison.Ordinal));

        // 2. Raw Postgres proof across ALL tables: ONLY mt_doc_artifact holds tailMarker (1 copy total, down from 4x!).
        (await TableRowsHoldingAsync("mt_doc_artifact", tailMarker)).ShouldBe(1L);
        (await TableRowsHoldingAsync("mt_events", tailMarker)).ShouldBe(0L);
        (await TableRowsHoldingAsync("mt_doc_turnsteprecord", tailMarker)).ShouldBe(0L);
        (await TableRowsHoldingAsync("mt_doc_toolrun", tailMarker)).ShouldBe(0L);
        (await f.RowsHoldingAsync(tailMarker)).ShouldBe(1L);

        // 3. Stored event, step projection, and ToolRun.Reply hold the <= 1,024-char preview + ContentId + ContentLength.
        var completed = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        var expectedId = ToolRun.IdFor(completed.TurnId, "c1");
        completed.ContentId.ShouldBe(expectedId);
        completed.ContentLength.ShouldBe(largeOutput.Length);
        completed.CutAtChars.ShouldBeNull();
        completed.Truncated.ShouldBeFalse();
        completed.Content.Length.ShouldBe(ToolOutputHydrator.DefaultPreviewChars);
        completed.Content.ShouldStartWith("HEAD_PREVIEW_START|");

        await using var q = f.Query();
        var stepRecord = (await q.LoadAsync<TurnStepRecord>(TurnStepRecord.IdFor(completed.TurnId, 1))).ShouldNotBeNull();
        var stepCall = stepRecord.Calls.ShouldHaveSingleItem();
        stepCall.ContentId.ShouldBe(expectedId);
        stepCall.ContentLength.ShouldBe(largeOutput.Length);
        stepCall.Content.ShouldBe(completed.Content);

        var toolRun = (await q.LoadAsync<ToolRun>(expectedId)).ShouldNotBeNull();
        toolRun.Reply.ShouldNotBeNull();
        toolRun.Reply.ContentId.ShouldBe(expectedId);
        toolRun.Reply.ContentLength.ShouldBe(largeOutput.Length);
        toolRun.Reply.Content.ShouldBe(completed.Content);
    }

    [Fact]
    public async Task large_subagent_tool_output_is_persisted_once_in_artifact_and_hydrated_on_next_subagent_step()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["delegate_task", "write_tool"]);
        const string subMarker = "SUBAGENT_DEDUP_TAIL_MARKER_773311";
        var largeOutput = "SUB_HEAD|" + new string('S', 12_000) + subMarker + new string('T', 12_000);
        f.Tools.Write.Content = largeOutput;

        var parentQueue = new Queue<FakeStep>(
        [
            new FakeStep(Calls: [new FakeCall("p1", "delegate_task", """{"task":"run write_tool","max_steps":5}""")]),
            new FakeStep("Delegated to subagent."),
            new FakeStep("Parent finished."),
        ]);
        var subQueue = new Queue<FakeStep>(
        [
            new FakeStep(Calls: [new FakeCall("sub_c1", "write_tool", "{}")]),
            new FakeStep("Subagent confirmed full output."),
        ]);

        f.Model.ChooseStep = (msgs, _) =>
        {
            var isSubagent = (msgs.FirstOrDefault()?.Text ?? "").Contains("## Subagent execution", StringComparison.Ordinal);
            return isSubagent
                ? (subQueue.Count > 0 ? subQueue.Dequeue() : null)
                : (parentQueue.Count > 0 ? parentQueue.Dequeue() : null);
        };

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "delegate large write tool");

        var subCalls = f.Model.Calls
            .Where(c => (c.FirstOrDefault()?.Text ?? "").Contains("## Subagent execution", StringComparison.Ordinal))
            .ToList();
        subCalls.Count.ShouldBe(2);
        subCalls[1].Everything().ShouldContain(t => t.Contains(subMarker, StringComparison.Ordinal));

        (await TableRowsHoldingAsync("mt_doc_artifact", subMarker)).ShouldBe(1L);
        (await TableRowsHoldingAsync("mt_doc_subagentsteprecord", subMarker)).ShouldBe(0L);
        (await TableRowsHoldingAsync("mt_doc_subagentrun", subMarker)).ShouldBe(0L);
        (await TableRowsHoldingAsync("mt_doc_toolrun", subMarker)).ShouldBe(0L);
        (await f.RowsHoldingAsync(subMarker)).ShouldBe(1L);
    }

    [Fact]
    public async Task small_outputs_at_or_below_inline_threshold_stay_inline_and_create_zero_artifacts()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["write_tool"]);
        var inlinePayload = "INLINE_EXACT_4096|" + new string('z', 4_096 - "INLINE_EXACT_4096|".Length);
        inlinePayload.Length.ShouldBe(ToolOutputHydrator.DefaultInlineResultChars);
        f.Tools.Write.Content = inlinePayload;

        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c_inline", "write_tool", "{}")]),
            new FakeStep("done"));

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "run inline write tool");

        (await f.AllArtifactsAsync()).ShouldBeEmpty();
        var completed = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        completed.Content.ShouldBe(inlinePayload);
        completed.ContentId.ShouldBeNull();
        completed.ContentLength.ShouldBeNull();
        completed.CutAtChars.ShouldBeNull();
    }

    [Fact]
    public async Task redelivered_large_write_call_is_idempotent_and_stores_one_artifact()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var where = new Where(org, fam.PJ, fam.Jeff, [fam.Jeff]);
        const string retryMarker = "RETRY_DEDUP_MARKER_551199";
        var large = "RETRY_HEAD|" + new string('R', 10_000) + retryMarker;
        f.Tools.Write.Content = large;

        var cmd = where.ListCall("write_tool", "{}");
        var first = await f.ExecutedListAsync(cmd);
        var second = await f.ExecutedListAsync(cmd);

        f.Tools.Write.Runs.ShouldBe(1);
        first.ContentId.ShouldBe(ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId));
        first.ContentLength.ShouldBe(large.Length);
        first.Content.Length.ShouldBe(ToolOutputHydrator.DefaultPreviewChars);
        second.ShouldBeEquivalentTo(first);

        (await f.AllArtifactsAsync()).ShouldHaveSingleItem().Text.ShouldBe(large);
        (await f.RowsHoldingAsync(retryMarker)).ShouldBe(1L);
    }

    [Fact]
    public async Task post_purge_turns_compaction_and_artifact_read_degrade_gracefully_without_dead_pointers()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["write_tool", "artifact_read"]);
        var orgId = await f.OrgOfAsync(fam.Jeff);

        // Configure 7-day retention on this org.
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var org = (await s.LoadAsync<Organization>(orgId)).ShouldNotBeNull();
            org.ToolOutputRetentionDays = 7;
            s.Store(org);
            await s.SaveChangesAsync();
        }

        const string purgedTail = "PURGED_TAIL_SECRET_662200";
        f.Tools.Write.Content = "PREVIEW_KEPT_77|" + new string('P', 70_000) + purgedTail;

        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c_big", "write_tool", "{}")]),
            new FakeStep("turn 1 done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "create huge tool output");

        var artifact = (await f.AllArtifactsAsync()).ShouldHaveSingleItem();

        // Sweep 8 days later purges the offloaded Artifact.
        var futureSweep = f.Clock.GetUtcNow() + TimeSpan.FromDays(8);
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
            .SendMessageAndWaitAsync(new SweepExpiredRecords(futureSweep));
        (await f.AllArtifactsAsync()).ShouldBeEmpty();

        // 1. Subsequent turn hydrates the step with preview + expired notice (no stale saved-as-artifact pointer)
        //    and artifact_read on the purged ID fails closed with NotHere.
        var beforeTurn2 = f.Model.Calls.Count;
        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c_read_purged", "artifact_read", ReadArgs(artifact.Id))]),
            new FakeStep("turn 2 done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "follow up after retention sweep");

        var turn2Prompt = string.Join("\n", f.Model.Calls[beforeTurn2].Everything());
        turn2Prompt.ShouldContain("PREVIEW_KEPT_77|");
        turn2Prompt.ShouldContain("expired under organization retention policy; preview shown above.");
        turn2Prompt.ShouldNotContain($"saved as artifact {artifact.Id}");
        turn2Prompt.ShouldNotContain(purgedTail);

        var readPurgedEvent = (await f.ThreadEventsAsync(fam.PJThread))
            .OfType<ToolCallCompleted>()
            .Single(e => e.CallId == "c_read_purged");
        readPurgedEvent.Outcome.ShouldBe(ToolOutcome.Failed);
        readPurgedEvent.Content.ShouldBe(NoArtifact);

        // 2. Thread compaction after purge does NOT re-archive the truncated preview or emit a dead ArchivedOutputs ref!
        var compaction = f.Host.Services.GetRequiredService<CompactionSettings>();
        var oldThreshold = compaction.Threshold;
        var oldTail = compaction.TailShare;
        var oldWindow = compaction.AssumedWindow;
        try
        {
            compaction.AssumedWindow = 2_000;
            compaction.Threshold = 0.10;
            compaction.TailShare = 0.05;

            f.Model.Script(
                new FakeStep("Summary of earlier turns."),
                new FakeStep("turn 3 after compaction"));
            await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "trigger compaction after purge");

            // Still zero Artifact rows (truncated preview was NOT re-archived as compacted-tool-output!).
            (await f.AllArtifactsAsync()).ShouldBeEmpty();
            var compactedEvent = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem();
            compactedEvent.ArchivedOutputs.ShouldBeNull();
        }
        finally
        {
            compaction.AssumedWindow = oldWindow;
            compaction.Threshold = oldThreshold;
            compaction.TailShare = oldTail;
        }
    }

    [Fact]
    public async Task deleting_thread_erases_all_offloaded_tool_output_artifacts()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["write_tool"]);
        const string deleteMarker = "THREAD_DELETE_ARTIFACT_MARKER_334455";
        f.Tools.Write.Content = "DEL_HEAD|" + new string('D', 10_000) + deleteMarker;

        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c_del", "write_tool", "{}")]),
            new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules write output");

        (await f.RowsHoldingAsync(deleteMarker)).ShouldBe(1L);

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Delete.Url($"/api/threads/{fam.GThread}");
                s.StatusCodeShouldBe(202);
            });
        }));

        (await f.RowsHoldingAsync(deleteMarker)).ShouldBe(0L);
    }

    [Fact]
    public async Task compaction_references_live_offloaded_artifact_once_and_filters_summary_pointer_after_purge()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["write_tool"]);
        var orgId = await f.OrgOfAsync(fam.Jeff);

        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            var org = (await s.LoadAsync<Organization>(orgId)).ShouldNotBeNull();
            org.ToolOutputRetentionDays = 7;
            s.Store(org);
            await s.SaveChangesAsync();
        }

        var largePayload = "LIVE_COMPACT_HEAD|" + new string('C', 20_000);
        f.Tools.Write.Content = largePayload;

        f.Model.Script(
            new FakeStep(Calls: [new FakeCall("c_live", "write_tool", "{}")]),
            new FakeStep("turn 1 finished"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "run write tool before compaction");

        var artifact = (await f.AllArtifactsAsync()).ShouldHaveSingleItem();
        artifact.Kind.ShouldBe(Artifact.ToolResult);

        var compaction = f.Host.Services.GetRequiredService<CompactionSettings>();
        var oldThreshold = compaction.Threshold;
        var oldTail = compaction.TailShare;
        var oldWindow = compaction.AssumedWindow;
        try
        {
            compaction.AssumedWindow = 2_000;
            compaction.Threshold = 0.10;
            compaction.TailShare = 0.05;

            var beforeTurn2 = f.Model.Calls.Count;
            f.Model.Script(
                new FakeStep("Compacted summary while artifact is live."),
                new FakeStep("turn 2 after compaction"));
            await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "compact while artifact is live");

            // Still strictly 1 Artifact row (no duplicate compacted-tool-output row), and ThreadCompacted references it!
            (await f.AllArtifactsAsync()).ShouldHaveSingleItem().Id.ShouldBe(artifact.Id);
            var compactedEvent = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ThreadCompacted>().ShouldHaveSingleItem();
            var archivedRef = compactedEvent.ArchivedOutputs.ShouldNotBeNull().ShouldHaveSingleItem();
            archivedRef.ArtifactId.ShouldBe(artifact.Id);
            archivedRef.Length.ShouldBe(largePayload.Length);

            // Turn 2's post-compaction prompt included the live summary pointer.
            var turn2PostCompactPrompt = string.Join("\n", f.Model.Calls[beforeTurn2 + 1].Everything());
            turn2PostCompactPrompt.ShouldContain($"artifact_read(id: \"{artifact.Id}\")");

            // Restore normal window so Turn 3 does NOT re-compact, then purge the artifact via SweepExpiredRecords.
            compaction.AssumedWindow = oldWindow;
            compaction.Threshold = oldThreshold;
            compaction.TailShare = oldTail;

            await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout)
                .SendMessageAndWaitAsync(new SweepExpiredRecords(f.Clock.GetUtcNow() + TimeSpan.FromDays(8)));
            (await f.AllArtifactsAsync()).ShouldBeEmpty();

            var beforeTurn3 = f.Model.Calls.Count;
            f.Model.Script(new FakeStep("turn 3 after purge"));
            await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "follow up after summary artifact expired");

            var turn3Prompt = string.Join("\n", f.Model.Calls[beforeTurn3].Everything());
            turn3Prompt.ShouldContain("Compacted summary while artifact is live.");
            turn3Prompt.ShouldNotContain(artifact.Id);
            turn3Prompt.ShouldNotContain("Archived tool outputs from earlier turns");
        }
        finally
        {
            compaction.AssumedWindow = oldWindow;
            compaction.Threshold = oldThreshold;
            compaction.TailShare = oldTail;
        }
    }
}
