using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.Orgs;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using static Meshstead.Web.Tests.ArtifactTestData;
using static Meshstead.Web.Tests.ListTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A result too long for inline storage or the prompt is offloaded once to <see cref="Artifact"/> and paged via <c>artifact_read</c>.
/// </summary>
[Collection("meshstead")]
public class ArtifactTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Echo(string text) => JsonSerializer.Serialize(new { text });

    private async Task<string> HydratedAsync(ToolExecuted reply)
    {
        var lookup = (await f.AllArtifactsAsync())
            .ToDictionary(a => a.Id, a => new HydratedToolOutput(a.Id, a.Text, a.Length, a.Cut), StringComparer.Ordinal);
        return ToolOutputHydrator.HydrateText(reply.Content, reply.ContentId, reply.ContentLength, reply.Truncated, reply.CutAtChars, lookup);
    }

    private async Task<(Family Fam, Where SharedRoom)> FamilyAsync()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        return (fam, new Where(org, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda]));
    }

    [Fact]
    public async Task a_long_result_is_cut_and_kept_whole()
    {
        var (fam, sharedRoom) = await FamilyAsync();
        var whole = Numbered(10_000);
        whole.Length.ShouldBe(100_000);
        var turn = Guid.NewGuid();
        var id = ToolRun.IdFor(turn, "call_1");

        var reply = await f.ExecutedListAsync(sharedRoom.ListCall("echo_tool", Echo(whole), turn));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Truncated.ShouldBeTrue();
        reply.ContentId.ShouldBe(id);
        reply.ContentLength.ShouldBe(100_000);
        reply.CutAtChars.ShouldBe(64_000);
        reply.Content.ShouldBe(whole[..1_024] + $"\n[Result cut at 64,000 characters. All 100,000 characters are saved as artifact {id}.]");
        (await HydratedAsync(reply)).ShouldBe(whole[..64_000] + $"\n[Result cut at 64,000 characters. All 100,000 characters are saved as artifact {id}.]");

        var page = await f.ReadArtifactAsync(sharedRoom, id, offset: 64_000);
        page.Outcome.ShouldBe(ToolOutcome.Succeeded);
        page.ContentId.ShouldNotBeNull();
        page.Content.ShouldBe(whole[64_000..(64_000 + 1_024)]);
        (await HydratedAsync(page)).ShouldBe(whole[64_000..100_000] + "\n[characters 64000–100000 of 100000]");
        page.Scope.ShouldBe($"room:{fam.G}");

        var artifact = (await f.AllArtifactsAsync()).Single(a => a.Id == id);
        artifact.Id.ShouldBe(id);
        artifact.Kind.ShouldBe("tool-result");
        artifact.OrgId.ShouldBe(sharedRoom.Org);
        artifact.CreatedInTurn.ShouldBe(turn);
        artifact.Text.ShouldBe(whole);
        artifact.Length.ShouldBe(100_000);
        artifact.Cut.ShouldBeFalse();
    }

    [Fact]
    public async Task the_prompt_cap_is_sixty_four_thousand_characters_and_a_result_at_it_is_not_cut()
    {
        // 16,000 held back any page, log or file listing worth reading and cost an artifact_read step per cut.
        new ToolSettings().MaxResultChars.ShouldBe(64_000);
        var (_, sharedRoom) = await FamilyAsync();

        var inline = await f.ExecutedListAsync(sharedRoom.ListCall("echo_tool", Echo(new string('x', 4_096))));
        inline.Truncated.ShouldBeFalse();
        inline.ContentId.ShouldBeNull();
        inline.Content.Length.ShouldBe(4_096);
        (await f.AllArtifactsAsync()).ShouldBeEmpty();

        var exact = await f.ExecutedListAsync(sharedRoom.ListCall("echo_tool", Echo(new string('x', 64_000))));
        exact.Truncated.ShouldBeFalse();
        exact.ContentId.ShouldNotBeNull();
        exact.ContentLength.ShouldBe(64_000);
        exact.CutAtChars.ShouldBeNull();
        exact.Content.Length.ShouldBe(1_024);
        (await HydratedAsync(exact)).Length.ShouldBe(64_000);

        var over = await f.ExecutedListAsync(sharedRoom.ListCall("echo_tool", Echo(new string('x', 64_001))));
        over.Truncated.ShouldBeTrue();
        over.ContentLength.ShouldBe(64_001);
        over.CutAtChars.ShouldBe(64_000);
        over.Content.ShouldStartWith(new string('x', 1_024) + "\n[Result cut at 64,000 characters.");
        (await HydratedAsync(over)).ShouldStartWith(new string('x', 64_000) + "\n[Result cut at 64,000 characters.");
    }

    [Fact]
    public async Task a_replayed_read_stores_one_artifact()
    {
        var (_, sharedRoom) = await FamilyAsync();
        var whole = Numbered(8_000);
        var cmd = sharedRoom.ListCall("echo_tool", Echo(whole));

        var first = await f.ExecutedListAsync(cmd);
        var again = await f.ExecutedListAsync(cmd);

        // A read leaves no run behind: it runs again, and keeps its artifact under the same id.
        f.Tools.Echo.Runs.ShouldBe(2);
        again.Content.ShouldBe(first.Content);
        var artifact = (await f.AllArtifactsAsync()).ShouldHaveSingleItem();
        artifact.Id.ShouldBe(ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId));
        artifact.Text.ShouldBe(whole);
    }

    [Fact]
    public async Task a_replayed_write_answers_from_its_run_with_the_same_artifact_and_audience()
    {
        var fam = await f.FamilyAsync();
        var org = await f.OrgOfAsync(fam.Jeff);
        var bench = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var jeff = new Where(org, bench, fam.Jeff, [fam.Jeff]);
        var whole = Numbered(8_000);
        var cmd = jeff.ListCall("echo_write_tool", Echo(whole));

        var first = await f.ExecutedListAsync(cmd);
        var again = await f.ExecutedListAsync(cmd);

        f.Tools.EchoWrite.Runs.ShouldBe(1);
        // The run's stored answer already names the artifact.
        again.Content.ShouldBe(first.Content);
        again.Content.ShouldEndWith($"saved as artifact {ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId)}.]");
        again.Scope.ShouldBe($"room:{bench}");
        var artifact = (await f.AllArtifactsAsync()).ShouldHaveSingleItem();
        artifact.Scope.ShouldBe($"room:{bench}");
    }

    [Fact]
    public async Task a_result_over_a_million_characters_is_kept_to_the_cap_and_says_so()
    {
        new ToolSettings().MaxArtifactChars.ShouldBe(1_000_000);
        var (_, sharedRoom) = await FamilyAsync();
        var whole = Numbered(120_000);
        var cmd = sharedRoom.ListCall("echo_tool", Echo(whole));
        var id = ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId);

        var reply = await f.ExecutedListAsync(cmd);

        reply.Content.ShouldBe(whole[..1_024]
            + $"\n[Result cut at 64,000 characters. The first 1,000,000 of its 1,200,000 characters are saved as artifact {id}.]");
        (await HydratedAsync(reply)).ShouldBe(whole[..64_000]
            + $"\n[Result cut at 64,000 characters. The first 1,000,000 of its 1,200,000 characters are saved as artifact {id}.]");
        var artifact = (await f.AllArtifactsAsync()).ShouldHaveSingleItem();
        artifact.Text.ShouldBe(whole[..1_000_000]);
        artifact.Length.ShouldBe(1_200_000);
        artifact.Cut.ShouldBeTrue();

        var last = await f.ReadArtifactAsync(sharedRoom, id, offset: 999_990);
        last.Content.ShouldBe(whole[999_990..1_000_000] + "\n[characters 999990–1000000 of 1000000]");
    }

    [Fact]
    public async Task a_failed_save_still_answers_with_the_old_notice()
    {
        var (_, sharedRoom) = await FamilyAsync();
        var whole = Numbered(8_000);
        var cmd = sharedRoom.ListCall("echo_tool", Echo(whole));
        var id = ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId);
        f.CommitFailure.ArmDocuments<Artifact>();

        var reply = await f.ExecutedListAsync(cmd);

        f.CommitFailure.Fired.ShouldBe(1, "the save was not even tried");
        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Truncated.ShouldBeTrue();
        reply.Content.ShouldBe(whole[..64_000] + "\n[Result cut at 64,000 characters.]");
        (await f.AllArtifactsAsync()).ShouldBeEmpty();
        // The log names the artifact, and never what it held.
        f.Logs.Entries.ShouldContain(e => e.Contains(id));
        f.Logs.Entries.ShouldNotContain(e => e.Contains("000001999|") || e.Contains("000000001|"));
    }

    [Fact]
    public async Task reading_past_the_end_is_an_empty_page_not_an_error()
    {
        var (fam, sharedRoom) = await FamilyAsync();
        var artifact = await f.SeedArtifactAsync(sharedRoom.Org, $"room:{fam.G}", "hello");

        var page = await f.ReadArtifactAsync(sharedRoom, artifact.Id, offset: 50);

        page.Outcome.ShouldBe(ToolOutcome.Succeeded);
        page.Content.ShouldBe("[characters 5–5 of 5]");
        // Control: from the start, the whole text.
        (await f.ReadArtifactAsync(sharedRoom, artifact.Id)).Content.ShouldBe("hello\n[characters 0–5 of 5]");
    }

    [Fact]
    public async Task a_read_with_a_bad_offset_or_no_id_fails_and_says_why()
    {
        var (fam, sharedRoom) = await FamilyAsync();
        var artifact = await f.SeedArtifactAsync(sharedRoom.Org, $"room:{fam.G}", "hello");

        var negative = await f.ReadArtifactAsync(sharedRoom, artifact.Id, offset: -1);
        negative.Outcome.ShouldBe(ToolOutcome.Failed);
        negative.Content.ShouldBe("\"offset\" must be a whole number, 0 or more.");
        var noId = await f.ExecutedListAsync(sharedRoom.ListCall("artifact_read", "{}"));
        noId.Outcome.ShouldBe(ToolOutcome.Failed);
        noId.Content.ShouldBe("Say which artifact: \"id\" is required.");
    }

    [Fact]
    public async Task an_agent_with_no_tools_ticked_can_still_read_a_spilled_result()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        var org = await f.OrgOfAsync(fam.Jeff);
        var sharedRoom = new Where(org, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda]);
        var whole = Numbered(7_000) + "tail-4747"; // the tail sits in the page that starts at the cut (64,000..76,000)
        var spilled = sharedRoom.ListCall("echo_tool", Echo(whole));
        (await f.ExecutedListAsync(spilled)).Truncated.ShouldBeTrue();
        var id = ToolRun.IdFor(spilled.TurnId, spilled.Call.CallId);

        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "artifact_read", ReadArgs(id, 64_000))]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules read the rest");

        f.Model.OfferedTools[0].Select(t => t.Name).ShouldBe(["artifact_read", "react_to_message"]);
        var read = (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        read.Outcome.ShouldBe(ToolOutcome.Succeeded);
        read.ContentId.ShouldNotBeNull();
        f.Model.Calls[1].Everything().ShouldContain(t => t.Contains("tail-4747", StringComparison.Ordinal));
    }

    /// <summary>True when <paramref name="text"/> holds no half of a surrogate pair on its own.</summary>
    private static bool WellFormed(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) i++;
            else if (char.IsSurrogate(text[i])) return false;
        }
        return true;
    }

    private const string Emoji = "\U0001F600";

    [Fact]
    public async Task a_page_is_sixty_thousand_characters_and_is_never_itself_cut()
    {
        var (fam, sharedRoom) = await FamilyAsync();
        // 12,000 a page was five steps per 64,000 characters; a page and its footer now fit under the prompt cap together.
        ArtifactReadTool.PageChars.ShouldBe(60_000);
        var artifact = await f.SeedArtifactAsync(sharedRoom.Org, $"room:{fam.G}", Numbered(15_000));

        var page = await f.ReadArtifactAsync(sharedRoom, artifact.Id);

        page.Outcome.ShouldBe(ToolOutcome.Succeeded);
        page.Truncated.ShouldBeFalse();
        page.ContentId.ShouldNotBeNull();
        page.Content.Length.ShouldBe(1_024);
        var hydratedPage = await HydratedAsync(page);
        hydratedPage.ShouldEndWith("\n[characters 0–60000 of 150000]");
        hydratedPage.Length.ShouldBe(60_000 + "\n[characters 0–60000 of 150000]".Length);
    }

    [Fact]
    public async Task a_call_sent_with_a_smaller_cap_is_cut_there_and_a_larger_one_never_lifts_the_cap()
    {
        var (_, sharedRoom) = await FamilyAsync();

        // A small window: the turn sends a smaller cap, and the result is cut there, still on whole characters.
        var small = sharedRoom.ListCall("echo_tool", Echo(new string('x', 9_999) + Emoji + new string('y', 5_000))) with { MaxResultChars = 10_000 };
        var cut = await f.ExecutedListAsync(small);
        cut.Truncated.ShouldBeTrue();
        WellFormed(cut.Content).ShouldBeTrue();
        cut.Content.ShouldStartWith(new string('x', 1_024) + "\n[Result cut at 10,000 characters.");
        var hydratedCut = await HydratedAsync(cut);
        WellFormed(hydratedCut).ShouldBeTrue();
        hydratedCut.ShouldStartWith(new string('x', 9_999) + "\n[Result cut at 10,000 characters.");

        // A big window: the cap the turn sends is above the module's, and the module's 64,000 holds.
        var large = sharedRoom.ListCall("echo_tool", Echo(new string('z', 70_000))) with { MaxResultChars = 1_000_000 };
        var kept = await f.ExecutedListAsync(large);
        kept.Truncated.ShouldBeTrue();
        kept.Content.ShouldStartWith(new string('z', 1_024) + "\n[Result cut at 64,000 characters.");
        (await HydratedAsync(kept)).ShouldStartWith(new string('z', 64_000) + "\n[Result cut at 64,000 characters.");

        // No cap sent (an approved call, or a message from before): the module's own.
        var none = await f.ExecutedListAsync(sharedRoom.ListCall("echo_tool", Echo(new string('n', 64_000))));
        none.Truncated.ShouldBeFalse();
    }

    [Fact]
    public async Task a_page_stays_inside_a_smaller_cap_so_it_is_not_cut_again()
    {
        var (fam, sharedRoom) = await FamilyAsync();
        var artifact = await f.SeedArtifactAsync(sharedRoom.Org, $"room:{fam.G}", Numbered(5_000));
        var call = sharedRoom.ListCall(ArtifactReadTool.Name, ReadArgs(artifact.Id)) with { MaxResultChars = 10_000 };

        var page = await f.ExecutedListAsync(call);

        page.Outcome.ShouldBe(ToolOutcome.Succeeded);
        page.Truncated.ShouldBeFalse();
        page.Content.Length.ShouldBe(1_024);
        var hydratedPage = await HydratedAsync(page);
        hydratedPage.Length.ShouldBeLessThanOrEqualTo(10_000);
        hydratedPage.ShouldEndWith("\n[characters 0–9900 of 50000]");
    }

    [Fact]
    public async Task the_prompt_cut_never_splits_a_character()
    {
        var (_, sharedRoom) = await FamilyAsync();
        // The emoji's two halves sit at 63,999 and 64,000: a cut at 64,000 would keep only the first.
        var whole = new string('a', 63_999) + Emoji + new string('b', 100);
        var cmd = sharedRoom.ListCall("echo_tool", Echo(whole));

        var reply = await f.ExecutedListAsync(cmd);

        WellFormed(reply.Content).ShouldBeTrue();
        var hydrated = await HydratedAsync(reply);
        WellFormed(hydrated).ShouldBeTrue();
        hydrated.ShouldStartWith(new string('a', 63_999) + "\n[Result cut at 64,000 characters.");
        (await f.AllArtifactsAsync()).Single(a => a.Id == reply.ContentId).Text.ShouldBe(whole);

        // And an emoji sitting across the 1,024-char preview boundary is never split in the stored preview either.
        var previewBoundary = new string('p', 1_023) + Emoji + new string('q', 5_000);
        var previewReply = await f.ExecutedListAsync(sharedRoom.ListCall("echo_tool", Echo(previewBoundary)));
        WellFormed(previewReply.Content).ShouldBeTrue();
        previewReply.Content.ShouldBe(new string('p', 1_023));
    }

    [Fact]
    public async Task the_artifact_cap_never_splits_a_character()
    {
        var (_, sharedRoom) = await FamilyAsync();
        var whole = new string('a', 999_999) + Emoji + new string('b', 200_000);
        var cmd = sharedRoom.ListCall("echo_tool", Echo(whole));

        var reply = await f.ExecutedListAsync(cmd);

        var artifact = (await f.AllArtifactsAsync()).ShouldHaveSingleItem();
        WellFormed(artifact.Text).ShouldBeTrue();
        artifact.Text.ShouldBe(new string('a', 999_999));
        artifact.Cut.ShouldBeTrue();
        reply.Content.ShouldEndWith($"The first 999,999 of its 1,200,001 characters are saved as artifact {ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId)}.]");
    }

    [Fact]
    public async Task a_page_never_splits_a_character()
    {
        var (fam, sharedRoom) = await FamilyAsync();
        // The emoji's halves sit at 59,999 and 60,000: the first page's end, and a page that would start between them.
        var text = new string('a', 59_999) + Emoji + new string('b', 100);
        var artifact = await f.SeedArtifactAsync(sharedRoom.Org, $"room:{fam.G}", text);

        var first = await f.ReadArtifactAsync(sharedRoom, artifact.Id);
        WellFormed(first.Content).ShouldBeTrue();
        var hydratedFirst = await HydratedAsync(first);
        WellFormed(hydratedFirst).ShouldBeTrue();
        hydratedFirst.ShouldBe(new string('a', 59_999) + "\n[characters 0–59999 of 60101]");

        var next = await f.ReadArtifactAsync(sharedRoom, artifact.Id, offset: 59_999);
        next.Content.ShouldBe(Emoji + new string('b', 100) + "\n[characters 59999–60101 of 60101]");

        // An offset between the halves starts at the whole character.
        var between = await f.ReadArtifactAsync(sharedRoom, artifact.Id, offset: 60_000);
        WellFormed(between.Content).ShouldBeTrue();
        between.Content.ShouldBe(Emoji + new string('b', 100) + "\n[characters 59999–60101 of 60101]");
    }

    [Fact]
    public async Task ensure_archived_batch_fails_closed_and_never_overwrites_existing_tool_result()
    {
        var (fam, sharedRoom) = await FamilyAsync();
        using var scope = f.Host.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<ArtifactStore>();
        var validScope = $"room:{fam.G}";
        var now = DateTimeOffset.UtcNow;

        // Empty OrgId fails closed.
        await Should.ThrowAsync<ArgumentException>(() => store.EnsureArchivedBatchAsync([
            new Artifact { Id = "bad-org", OrgId = Guid.Empty, Kind = Artifact.CompactedToolOutput, Name = "t", Scope = validScope, Text = "x", Length = 1, CreatedInTurn = Guid.NewGuid(), CreatedAt = now },
        ], CancellationToken.None));

        // Invalid Scope fails closed.
        await Should.ThrowAsync<ArgumentException>(() => store.EnsureArchivedBatchAsync([
            new Artifact { Id = "bad-scope", OrgId = sharedRoom.Org, Kind = Artifact.CompactedToolOutput, Name = "t", Scope = "not-a-scope", Text = "x", Length = 1, CreatedInTurn = Guid.NewGuid(), CreatedAt = now },
        ], CancellationToken.None));

        // Existing full ToolResult artifact is never overwritten by EnsureArchivedBatchAsync.
        var existingTurn = Guid.NewGuid();
        var existingId = ToolRun.IdFor(existingTurn, "c1");
        await store.SaveAsync(new Artifact
        {
            Id = existingId,
            OrgId = sharedRoom.Org,
            Kind = Artifact.ToolResult,
            Name = "echo_tool",
            Scope = validScope,
            Text = "ORIGINAL_FULL_RESULT",
            Length = 20,
            CreatedInTurn = existingTurn,
            CreatedAt = now,
        }, CancellationToken.None);

        var newTurn = Guid.NewGuid();
        var newId = ToolRun.IdFor(newTurn, "c2");
        await store.EnsureArchivedBatchAsync([
            new Artifact { Id = existingId, OrgId = sharedRoom.Org, Kind = Artifact.CompactedToolOutput, Name = "echo_tool", Scope = validScope, Text = "OVERWRITE_ATTEMPT", Length = 17, CreatedInTurn = existingTurn, CreatedAt = now },
            new Artifact { Id = newId, OrgId = sharedRoom.Org, Kind = Artifact.CompactedToolOutput, Name = "read_file", Scope = validScope, Text = "ARCHIVED_TEXT", Length = 13, CreatedInTurn = newTurn, CreatedAt = now },
        ], CancellationToken.None);

        var all = (await f.AllArtifactsAsync()).ToDictionary(a => a.Id);
        all.Count.ShouldBe(2);
        all[existingId].Kind.ShouldBe(Artifact.ToolResult);
        all[existingId].Text.ShouldBe("ORIGINAL_FULL_RESULT");
        all[newId].Kind.ShouldBe(Artifact.CompactedToolOutput);
        all[newId].Text.ShouldBe("ARCHIVED_TEXT");
    }

    [Fact]
    public async Task thread_eraser_cleans_subagent_runs_and_their_artifacts_and_tool_runs()
    {
        var (fam, sharedRoom) = await FamilyAsync();
        var subRunId = Guid.NewGuid();
        var otherThreadId = Guid.NewGuid();
        var otherSubRunId = Guid.NewGuid();
        var artifactId = ToolRun.IdFor(subRunId, "call_sub");
        var otherArtifactId = ToolRun.IdFor(otherSubRunId, "call_other");

        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new Meshstead.Subagents.SubagentRun
            {
                Id = subRunId,
                OrgId = sharedRoom.Org,
                RoomId = fam.G,
                ParentThreadId = fam.GThread,
                ParentTurnId = Guid.NewGuid(),
                ParentAgentId = "jules",
                TargetAgentId = "jules",
                TaskPrompt = "do work",
            });
            session.Store(new Meshstead.Subagents.SubagentRun
            {
                Id = otherSubRunId,
                OrgId = sharedRoom.Org,
                RoomId = fam.G,
                ParentThreadId = otherThreadId,
                ParentTurnId = Guid.NewGuid(),
                ParentAgentId = "jules",
                TargetAgentId = "jules",
                TaskPrompt = "other thread work",
            });
            session.Store(new ToolRun { Id = artifactId, Tool = "echo", StartedAt = DateTimeOffset.UtcNow });
            session.Store(new ToolRun { Id = otherArtifactId, Tool = "echo", StartedAt = DateTimeOffset.UtcNow });
            session.Store(new Artifact { Id = artifactId, OrgId = sharedRoom.Org, Kind = Artifact.ToolResult, Name = "echo", Scope = $"room:{fam.G}", Text = "subagent output", Length = 15, CreatedInTurn = subRunId, CreatedAt = DateTimeOffset.UtcNow });
            session.Store(new Artifact { Id = otherArtifactId, OrgId = sharedRoom.Org, Kind = Artifact.ToolResult, Name = "echo", Scope = $"room:{fam.G}", Text = "other output", Length = 12, CreatedInTurn = otherSubRunId, CreatedAt = DateTimeOffset.UtcNow });
            await session.SaveChangesAsync();
        }

        using var scope = f.Host.Services.CreateScope();
        var eraser = scope.ServiceProvider.GetRequiredService<Meshstead.Web.Lifecycle.ThreadEraser>();
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var erased = await eraser.EraseAsync(session, fam.GThread, CancellationToken.None);
            erased.TurnIds.ShouldContain(subRunId);
            erased.TurnIds.ShouldNotContain(otherSubRunId);
            await session.SaveChangesAsync();
        }

        await using (var q = f.Query())
        {
            (await q.LoadAsync<Meshstead.Subagents.SubagentRun>(subRunId)).ShouldBeNull();
            (await q.LoadAsync<ToolRun>(artifactId)).ShouldBeNull();
            (await q.LoadAsync<Artifact>(artifactId)).ShouldBeNull();

            (await q.LoadAsync<Meshstead.Subagents.SubagentRun>(otherSubRunId)).ShouldNotBeNull();
            (await q.LoadAsync<ToolRun>(otherArtifactId)).ShouldNotBeNull();
            (await q.LoadAsync<Artifact>(otherArtifactId)).ShouldNotBeNull();
        }
    }
}
