using System.Text.Json;
using Meshstead.Messages;
using Meshstead.Tools;
using static Meshstead.Web.Tests.ArtifactTestData;
using static Meshstead.Web.Tests.ListTestData;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// A result too long for the prompt is cut, and kept whole as an artifact that <c>artifact_read</c> reads in pages.
/// </summary>
[Collection("meshstead")]
public class ArtifactTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Echo(string text) => JsonSerializer.Serialize(new { text });

    private async Task<(Family Fam, Where Group)> FamilyAsync()
    {
        var fam = await f.FamilyAsync();
        var circle = await f.CircleOfAsync(fam.Jeff);
        return (fam, new Where(circle, fam.G, fam.Jeff, [fam.Jeff, fam.Amanda]));
    }

    [Fact]
    public async Task a_long_result_is_cut_and_kept_whole()
    {
        var (fam, group) = await FamilyAsync();
        var whole = Numbered(4_000);
        whole.Length.ShouldBe(40_000);
        var turn = Guid.NewGuid();
        var id = ToolRun.IdFor(turn, "call_1");

        var reply = await f.ExecutedListAsync(group.ListCall("echo_tool", Echo(whole), turn));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Truncated.ShouldBeTrue();
        reply.Content.ShouldBe(whole[..16_000] + $"\n[Result cut at 16,000 characters. All 40,000 characters are saved as artifact {id}.]");

        var page = await f.ReadArtifactAsync(group, id, offset: 16_000);
        page.Outcome.ShouldBe(ToolOutcome.Succeeded);
        page.Content.ShouldBe(whole[16_000..28_000] + "\n[characters 16000–28000 of 40000]");
        page.Scope.ShouldBe($"room:{fam.G}");

        var artifact = (await f.AllArtifactsAsync()).ShouldHaveSingleItem();
        artifact.Id.ShouldBe(id);
        artifact.Kind.ShouldBe("tool-result");
        artifact.CircleId.ShouldBe(group.Circle);
        artifact.CreatedInTurn.ShouldBe(turn);
        artifact.Text.ShouldBe(whole);
        artifact.Length.ShouldBe(40_000);
        artifact.Cut.ShouldBeFalse();
    }

    [Fact]
    public async Task a_replayed_read_stores_one_artifact()
    {
        var (_, group) = await FamilyAsync();
        var whole = Numbered(2_000);
        var cmd = group.ListCall("echo_tool", Echo(whole));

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
        var circle = await f.CircleOfAsync(fam.Jeff);
        var bench = await f.CreateGroupRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var jeff = new Where(circle, bench, fam.Jeff, [fam.Jeff]);
        var whole = Numbered(2_000);
        // A turn that had read something private: its results are for Jeff alone.
        var cmd = jeff.ListCall("echo_write_tool", Echo(whole)) with { ReadPrivate = true };

        var first = await f.ExecutedListAsync(cmd);
        var again = await f.ExecutedListAsync(cmd);

        f.Tools.EchoWrite.Runs.ShouldBe(1);
        // The run's stored answer already names the artifact.
        again.Content.ShouldBe(first.Content);
        again.Content.ShouldEndWith($"saved as artifact {ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId)}.]");
        again.Scope.ShouldBe($"person:{fam.Jeff}");
        var artifact = (await f.AllArtifactsAsync()).ShouldHaveSingleItem();
        artifact.Scope.ShouldBe($"person:{fam.Jeff}");
    }

    [Fact]
    public async Task a_result_over_a_million_characters_is_kept_to_the_cap_and_says_so()
    {
        new ToolSettings().MaxArtifactChars.ShouldBe(1_000_000);
        var (_, group) = await FamilyAsync();
        var whole = Numbered(120_000);
        var cmd = group.ListCall("echo_tool", Echo(whole));
        var id = ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId);

        var reply = await f.ExecutedListAsync(cmd);

        reply.Content.ShouldBe(whole[..16_000]
            + $"\n[Result cut at 16,000 characters. The first 1,000,000 of its 1,200,000 characters are saved as artifact {id}.]");
        var artifact = (await f.AllArtifactsAsync()).ShouldHaveSingleItem();
        artifact.Text.ShouldBe(whole[..1_000_000]);
        artifact.Length.ShouldBe(1_200_000);
        artifact.Cut.ShouldBeTrue();

        var last = await f.ReadArtifactAsync(group, id, offset: 999_990);
        last.Content.ShouldBe(whole[999_990..1_000_000] + "\n[characters 999990–1000000 of 1000000]");
    }

    [Fact]
    public async Task a_failed_save_still_answers_with_the_old_notice()
    {
        var (_, group) = await FamilyAsync();
        var whole = Numbered(2_000);
        var cmd = group.ListCall("echo_tool", Echo(whole));
        var id = ToolRun.IdFor(cmd.TurnId, cmd.Call.CallId);
        f.CommitFailure.ArmDocuments<Artifact>();

        var reply = await f.ExecutedListAsync(cmd);

        f.CommitFailure.Fired.ShouldBe(1, "the save was not even tried");
        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Truncated.ShouldBeTrue();
        reply.Content.ShouldBe(whole[..16_000] + "\n[Result cut at 16,000 characters.]");
        (await f.AllArtifactsAsync()).ShouldBeEmpty();
        // The log names the artifact, and never what it held.
        f.Logs.Entries.ShouldContain(e => e.Contains(id));
        f.Logs.Entries.ShouldNotContain(e => e.Contains("000001999|") || e.Contains("000000001|"));
    }

    [Fact]
    public async Task reading_past_the_end_is_an_empty_page_not_an_error()
    {
        var (fam, group) = await FamilyAsync();
        var artifact = await f.SeedArtifactAsync(group.Circle, $"room:{fam.G}", "hello");

        var page = await f.ReadArtifactAsync(group, artifact.Id, offset: 50);

        page.Outcome.ShouldBe(ToolOutcome.Succeeded);
        page.Content.ShouldBe("[characters 5–5 of 5]");
        // Control: from the start, the whole text.
        (await f.ReadArtifactAsync(group, artifact.Id)).Content.ShouldBe("hello\n[characters 0–5 of 5]");
    }

    [Fact]
    public async Task a_read_with_a_bad_offset_or_no_id_fails_and_says_why()
    {
        var (fam, group) = await FamilyAsync();
        var artifact = await f.SeedArtifactAsync(group.Circle, $"room:{fam.G}", "hello");

        var negative = await f.ReadArtifactAsync(group, artifact.Id, offset: -1);
        negative.Outcome.ShouldBe(ToolOutcome.Failed);
        negative.Content.ShouldBe("\"offset\" must be a whole number, 0 or more.");
        var noId = await f.ExecutedListAsync(group.ListCall("artifact_read", "{}"));
        noId.Outcome.ShouldBe(ToolOutcome.Failed);
        noId.Content.ShouldBe("Say which artifact: \"id\" is required.");
    }
}
