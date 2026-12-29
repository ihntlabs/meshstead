using System.Text;
using System.Text.Json.Nodes;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Subagents;
using Meshstead.Tools;
using Meshstead.Turns;
using Wolverine;

namespace Meshstead.Core.Tests.Artifacts;

public class ToolOutputHydratorTests
{
    private const string Emoji = "\U0001F600";

    [Fact]
    public void inline_output_without_content_id_passes_through_unchanged()
    {
        ToolOutputHydrator.HydrateText(
            content: "short inline result",
            contentId: null,
            contentLength: null,
            truncated: false,
            cutAtChars: null,
            hydratedLookup: null).ShouldBe("short inline result");

        ToolOutputHydrator.HydrateText(
            content: null,
            contentId: null,
            contentLength: null,
            truncated: false,
            cutAtChars: null,
            hydratedLookup: null).ShouldBe("");
    }

    [Fact]
    public void offloaded_non_truncated_output_hydrates_full_text()
    {
        var full = new string('a', 12_000);
        var id = "turn1:c1";
        var lookup = new Dictionary<string, HydratedToolOutput>(StringComparer.Ordinal)
        {
            [id] = new(id, full, full.Length, Cut: false),
        };

        var hydrated = ToolOutputHydrator.HydrateText(
            content: full[..1_024],
            contentId: id,
            contentLength: full.Length,
            truncated: false,
            cutAtChars: null,
            hydratedLookup: lookup);

        hydrated.ShouldBe(full);
    }

    [Fact]
    public void offloaded_truncated_output_hydrates_surrogate_safe_slice_and_cut_notice()
    {
        var full = new string('x', 9_999) + Emoji + new string('y', 15_000);
        var id = "turn1:c2";
        var lookup = new Dictionary<string, HydratedToolOutput>(StringComparer.Ordinal)
        {
            [id] = new(id, full, full.Length, Cut: false),
        };

        var hydrated = ToolOutputHydrator.HydrateText(
            content: full[..1_024] + $"\n[Result cut at 10,000 characters. All {full.Length:N0} characters are saved as artifact {id}.]",
            contentId: id,
            contentLength: full.Length,
            truncated: true,
            cutAtChars: 10_000,
            hydratedLookup: lookup);

        hydrated.ShouldBe(new string('x', 9_999)
            + $"\n[Result cut at 10,000 characters. All {full.Length:N0} characters are saved as artifact {id}.]");

        var subagentHydrated = ToolOutputHydrator.HydrateText(
            content: full[..1_024],
            contentId: id,
            contentLength: full.Length,
            truncated: true,
            cutAtChars: 10_000,
            hydratedLookup: lookup,
            includeReadHint: true);

        subagentHydrated.ShouldEndWith($"Call artifact_read(id: \"{id}\") to inspect.]");

        // Artifact itself capped at MaxArtifactChars (Cut: true)
        var cappedLookup = new Dictionary<string, HydratedToolOutput>(StringComparer.Ordinal)
        {
            [id] = new(id, new string('z', 1_000_000), 1_200_000, Cut: true),
        };
        var cappedHydrated = ToolOutputHydrator.HydrateText(
            content: "preview",
            contentId: id,
            contentLength: 1_200_000,
            truncated: true,
            cutAtChars: 64_000,
            hydratedLookup: cappedLookup);

        cappedHydrated.ShouldBe(new string('z', 64_000)
            + $"\n[Result cut at 64,000 characters. The first 1,000,000 of its 1,200,000 characters are saved as artifact {id}.]");
    }

    [Fact]
    public void purged_artifact_falls_back_to_preview_and_strips_stale_artifact_read_notice()
    {
        var id = "turn_purged:c1";
        var emptyLookup = new Dictionary<string, HydratedToolOutput>(StringComparer.Ordinal);

        // Non-truncated offloaded output after purge
        var nonTruncated = ToolOutputHydrator.HydrateText(
            content: "preview-lines-here",
            contentId: id,
            contentLength: 48_000,
            truncated: false,
            cutAtChars: null,
            hydratedLookup: emptyLookup);

        nonTruncated.ShouldBe("preview-lines-here\n[Full tool output (48,000 characters) expired under organization retention policy; preview shown above.]");
        nonTruncated.ShouldNotContain("saved as artifact");

        // Truncated offloaded output after purge (both turn and subagent notice variants)
        var truncatedTurn = ToolOutputHydrator.HydrateText(
            content: $"preview-cut\n[Result cut at 64,000 characters. All 100,000 characters are saved as artifact {id}.]",
            contentId: id,
            contentLength: 100_000,
            truncated: true,
            cutAtChars: 64_000,
            hydratedLookup: emptyLookup);

        truncatedTurn.ShouldBe("preview-cut\n[Full tool output (100,000 characters) expired under organization retention policy; preview shown above.]");
        truncatedTurn.ShouldNotContain(id);
        truncatedTurn.ShouldNotContain("saved as artifact");

        var truncatedSubagent = ToolOutputHydrator.HydrateText(
            content: $"sub-preview\n[Result cut at 64,000 characters. All 100,000 characters are saved as artifact {id}. Call artifact_read(id: \"{id}\") to inspect.]",
            contentId: id,
            contentLength: 100_000,
            truncated: true,
            cutAtChars: 64_000,
            hydratedLookup: emptyLookup,
            includeReadHint: true);

        truncatedSubagent.ShouldBe("sub-preview\n[Full tool output (100,000 characters) expired under organization retention policy; preview shown above.]");
        truncatedSubagent.ShouldNotContain("artifact_read");
    }

    [Fact]
    public void hydrate_steps_skips_withheld_calls_and_does_not_mutate_inputs()
    {
        var turnId = Guid.NewGuid();
        var visibleStep = new TurnStepRecord
        {
            Id = TurnStepRecord.IdFor(turnId, 1),
            TurnId = turnId,
            Step = 1,
            Agent = "jules",
            Calls =
            [
                new StepCall
                {
                    CallId = "c1",
                    Tool = "read_file",
                    State = StepCallState.Done,
                    Outcome = ToolOutcome.Succeeded,
                    Content = "preview-1",
                    ContentId = "id-visible",
                    ContentLength = 8_000,
                },
                new StepCall
                {
                    CallId = "c2",
                    Tool = "read_file",
                    State = StepCallState.Done,
                    Outcome = ToolOutcome.Succeeded,
                    Content = null,
                    Withheld = true,
                    ContentId = "id-withheld",
                    ContentLength = 9_000,
                },
            ],
        };
        var inlineStep = new TurnStepRecord
        {
            Id = TurnStepRecord.IdFor(turnId, 2),
            TurnId = turnId,
            Step = 2,
            Agent = "jules",
            Calls = [new StepCall { CallId = "c3", Tool = "current_time", State = StepCallState.Done, Outcome = ToolOutcome.Succeeded, Content = "12:00" }],
        };

        var ids = ToolOutputHydrator.CollectContentIds([visibleStep, inlineStep]);
        ids.ShouldBe(["id-visible"]);

        var hydratedSteps = ToolOutputHydrator.HydrateSteps(
            [visibleStep, inlineStep],
            new Dictionary<string, HydratedToolOutput>(StringComparer.Ordinal)
            {
                ["id-visible"] = new("id-visible", "FULL_VISIBLE_TEXT", 17, false),
                ["id-withheld"] = new("id-withheld", "SHOULD_NEVER_HYDRATE", 20, false),
            });

        hydratedSteps[0].ShouldNotBeSameAs(visibleStep);
        hydratedSteps[0].Calls[0].Content.ShouldBe("FULL_VISIBLE_TEXT");
        hydratedSteps[0].Calls[1].Content.ShouldBeNull();
        hydratedSteps[1].ShouldBeSameAs(inlineStep);
        visibleStep.Calls[0].Content.ShouldBe("preview-1");

        // Subagent steps behave symmetrically
        var subRunId = Guid.NewGuid();
        var subStep = new SubagentStepRecord
        {
            Id = SubagentStepRecord.IdFor(subRunId, 1),
            RunId = subRunId,
            Step = 1,
            Calls =
            [
                new SubagentCall { CallId = "s1", Tool = "read_file", Outcome = ToolOutcome.Succeeded, Content = "sub-prev", ContentId = "sub-id", ContentLength = 5_000 },
                new SubagentCall { CallId = "s2", Tool = "read_file", Outcome = ToolOutcome.Succeeded, Content = "", Withheld = true, ContentId = "sub-withheld", ContentLength = 5_000 },
            ],
        };
        ToolOutputHydrator.CollectSubagentContentIds([subStep]).ShouldBe(["sub-id"]);
        var hydratedSub = ToolOutputHydrator.HydrateSubagentSteps(
            [subStep],
            new Dictionary<string, HydratedToolOutput>(StringComparer.Ordinal)
            {
                ["sub-id"] = new("sub-id", "FULL_SUB_TEXT", 13, false),
            });
        hydratedSub[0].Calls[0].Content.ShouldBe("FULL_SUB_TEXT");
        hydratedSub[0].Calls[1].Content.ShouldBe("");
        subStep.Calls[0].Content.ShouldBe("sub-prev");
    }

    [Fact]
    public void legacy_serialized_messages_events_and_records_without_content_id_deserialize_with_nulls()
    {
        var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var marten = new Marten.StoreOptions().Serializer();
        var wolverine = new WolverineOptions().DefaultSerializer;

        static string StripProps(string json, params string[] names)
        {
            var node = JsonNode.Parse(json)!.AsObject();
            foreach (var name in names)
            {
                var key = node.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
                if (key is not null) node.Remove(key);
            }
            return node.ToJsonString();
        }

        string[] added = ["ContentId", "ContentLength", "CutAtChars"];

        var executed = new ToolExecuted(Guid.NewGuid(), Guid.NewGuid(), 1, "c1", ToolOutcome.Succeeded, "preview", "room:x", true,
            ContentId: "t:c1", ContentLength: 80_000, CutAtChars: 64_000);
        var executedJson = Encoding.UTF8.GetString(wolverine.Write(new Envelope(executed)));
        var oldExecuted = wolverine.ReadFromData(typeof(ToolExecuted), new Envelope { Data = Encoding.UTF8.GetBytes(StripProps(executedJson, added)) })
            .ShouldBeOfType<ToolExecuted>();
        (oldExecuted.ContentId, oldExecuted.ContentLength, oldExecuted.CutAtChars).ShouldBe((null, null, null));
        oldExecuted.Content.ShouldBe("preview");

        var completed = new ToolCallCompleted(Guid.NewGuid(), 1, "c1", ToolOutcome.Succeeded, "inline", "room:x", false, now,
            ContentId: "t:c1", ContentLength: 10_000, CutAtChars: null);
        var oldCompleted = marten.FromJson<ToolCallCompleted>(new MemoryStream(Encoding.UTF8.GetBytes(StripProps(marten.ToJson(completed), added))));
        (oldCompleted.ContentId, oldCompleted.ContentLength, oldCompleted.CutAtChars).ShouldBe((null, null, null));
        oldCompleted.Content.ShouldBe("inline");

        var stepCall = new StepCall { CallId = "c1", Tool = "echo_tool", Content = "inline", ContentId = "t:c1", ContentLength = 10_000, CutAtChars = 64_000 };
        var oldStepCall = marten.FromJson<StepCall>(new MemoryStream(Encoding.UTF8.GetBytes(StripProps(marten.ToJson(stepCall), added))));
        (oldStepCall.ContentId, oldStepCall.ContentLength, oldStepCall.CutAtChars).ShouldBe((null, null, null));
    }

    [Fact]
    public void compaction_input_estimates_effective_prompt_chars_without_requiring_hydration()
    {
        var unhydratedStep = new TurnStepRecord
        {
            Id = "t:1",
            TurnId = Guid.NewGuid(),
            Step = 1,
            Agent = "jules",
            Calls =
            [
                new StepCall
                {
                    CallId = "c1",
                    Tool = "read_file",
                    ArgumentsJson = "{}",
                    State = StepCallState.Done,
                    Outcome = ToolOutcome.Succeeded,
                    Content = new string('p', 1_024),
                    ContentId = "t:c1",
                    ContentLength = 40_000,
                    CutAtChars = null,
                },
            ],
        };

        var hydratedStep = new TurnStepRecord
        {
            Id = unhydratedStep.Id,
            TurnId = unhydratedStep.TurnId,
            Step = 1,
            Agent = "jules",
            Calls =
            [
                new StepCall
                {
                    CallId = "c1",
                    Tool = "read_file",
                    ArgumentsJson = "{}",
                    State = StepCallState.Done,
                    Outcome = ToolOutcome.Succeeded,
                    Content = new string('p', 40_000),
                    ContentId = "t:c1",
                    ContentLength = 40_000,
                    CutAtChars = null,
                },
            ],
        };

        CompactionInput.Tokens(new PromptEntry(null, unhydratedStep))
            .ShouldBe(CompactionInput.Tokens(new PromptEntry(null, hydratedStep)));
        CompactionInput.Tokens(new PromptEntry(null, unhydratedStep)).ShouldBeGreaterThan(10_000);

        // Once purged and hydrated to preview + expired notice (~1,120 chars), token estimation must NOT overcount as 40,000 chars.
        var purgedHydrated = ToolOutputHydrator.HydrateSteps(
            [unhydratedStep],
            new Dictionary<string, HydratedToolOutput>(StringComparer.Ordinal)).ShouldHaveSingleItem();
        var purgedTokens = CompactionInput.Tokens(new PromptEntry(null, purgedHydrated));
        purgedTokens.ShouldBeLessThan(500);
    }
}
