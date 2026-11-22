using Marten;
using Microsoft.Extensions.DependencyInjection;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Npgsql;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Whether a turn changed its workspace's files, measured: the workspace's manifest as the turn's first changing call
/// found it, kept as a baseline, against the one after its last (<see cref="CheckpointStore.SettleAsync"/>), with
/// <see cref="FakeSandbox"/> manifesting its files. A turn that only read offers no undo and is in no one's way; one
/// that wrote says it changed files; one whose files could not be measured says only that it ran commands. Unless a
/// test says otherwise, turns run in the family room's workspace, where Amanda is a member and Jeff the admin.
/// </summary>
[Collection("meshstead")]
public class FileChangeTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private FakeSandbox Sandbox => f.Sandbox;

    private static Guid[] Both(Family fam) => [fam.Jeff, fam.Amanda];

    private const string Ls = """{"command":"ls"}""";

    /// <summary>A whole turn for <paramref name="speaker"/>: its calls, then its end.</summary>
    private async Task<Guid> TurnAsync(Family fam, Guid speaker, params (string Tool, string Args)[] calls)
    {
        var turn = Guid.NewGuid();
        var n = 0;
        foreach (var (tool, args) in calls)
            (await f.CallAsync(fam.GThread, speaker, Both(fam), turn, tool, args, $"c{++n}")).Outcome.ShouldBe(ToolOutcome.Succeeded);
        await f.SettleAsync(fam.GThread, turn);
        return turn;
    }

    private CheckpointStore Store() => f.Host.Services.CreateScope().ServiceProvider.GetRequiredService<CheckpointStore>();

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!await condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The condition never held.");
            await Task.Delay(50);
        }
    }

    private Task<Guid> WritingTurnAsync(Family fam, Guid speaker, string path, string text) =>
        TurnAsync(fam, speaker, ("write_file", System.Text.Json.JsonSerializer.Serialize(new { path, content = text })));

    [Fact]
    public async Task a_turn_that_only_read_offers_no_undo_and_an_earlier_turn_stays_undoable()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await WritingTurnAsync(fam, fam.Amanda, "a.txt", "amanda's");
        // Jeff's turn runs a command that changes nothing.
        var r = await TurnAsync(fam, fam.Jeff, ("terminal", Ls));

        (await f.CheckpointAsync(r))!.Changes.ShouldBe(FileChanges.Unchanged);
        var shown = (await f.ListCheckpointsAsync(fam.Amanda, fam.GThread)).Checkpoints;
        shown.Select(c => c.TurnId).ShouldBe([w]);   // no card for the turn that only read
        var ofW = shown.Single();
        ofW.ChangedFiles.ShouldBeTrue();
        // Jeff's read is not a later change of someone else's: Amanda, a member, may still undo her own turn.
        ofW.AlsoUndoes.ShouldBeEmpty();
        ofW.WhyNot.ShouldBeNull();
        ofW.CanUndo.ShouldBeTrue();
        // Nor can the turn that only read be undone by asking for it by id.
        (await f.UndoAsync(fam.Jeff, fam.GThread, r)).Status.ShouldBe(404);

        (await f.UndoAsync(fam.Amanda, fam.GThread, w)).Status.ShouldBe(204);
        Sandbox.Files[CheckpointTestData.RoomKey(fam.G)].ShouldBeEmpty();
        (await f.CheckpointAsync(r))!.UndoneAt.ShouldBeNull();   // nothing of it was undone

        // A read after the undo does not stop its redo either.
        await TurnAsync(fam, fam.Jeff, ("terminal", Ls), ("list_files", "{}"));
        (await f.RedoAsync(fam.Amanda, fam.GThread, w)).Status.ShouldBe(204);
        Sandbox.Files[CheckpointTestData.RoomKey(fam.G)]["a.txt"].ShouldBe("amanda's");
    }

    [Fact]
    public async Task control_a_command_that_changed_files_is_in_the_way_and_stops_a_redo()
    {
        var fam = await f.CheckpointFamilyAsync();
        var key = CheckpointTestData.RoomKey(fam.G);
        var w = await WritingTurnAsync(fam, fam.Amanda, "a.txt", "amanda's");
        Sandbox.OnRun = (workspace, _) =>
        {
            Sandbox.Files[workspace]["b.txt"] = "jeff's";
            return new RunResult(0, "", "", RunEnd.Exited, false);
        };
        var x = await TurnAsync(fam, fam.Jeff, ("terminal", """{"command":"touch b.txt"}"""));

        (await f.CheckpointAsync(x))!.Changes.ShouldBe(FileChanges.Changed);
        var shown = (await f.ListCheckpointsAsync(fam.Amanda, fam.GThread)).Checkpoints;
        shown.Select(c => c.TurnId).ShouldBe([x, w]);
        shown[0].ChangedFiles.ShouldBeTrue();
        var ofW = shown.Single(c => c.TurnId == w);
        ofW.AlsoUndoes.Select(a => a.TurnId).ShouldBe([x]);
        ofW.CanUndo.ShouldBeFalse();
        ofW.WhyNot.ShouldNotBeNull();

        // After an undo, a command that changes files stops the redo.
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        await TurnAsync(fam, fam.Jeff, ("terminal", """{"command":"touch b.txt"}"""));
        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).ShouldBe((403, CheckpointStore.ChangedSince));
        Sandbox.Files[key].ShouldNotContainKey("a.txt");
    }

    [Fact]
    public async Task a_turn_that_wrote_says_it_changed_files()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await WritingTurnAsync(fam, fam.Jeff, "a.txt", "one");

        var record = (await f.CheckpointAsync(w))!;
        record.Changes.ShouldBe(FileChanges.Changed);
        var shown = (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.ShouldHaveSingleItem();
        shown.ChangedFiles.ShouldBeTrue();
        shown.CanUndo.ShouldBeTrue();
    }

    [Fact]
    public async Task files_that_could_not_be_measured_keep_the_card_and_say_only_that_commands_ran()
    {
        var fam = await f.CheckpointFamilyAsync();
        var key = CheckpointTestData.RoomKey(fam.G);
        // No manifest as the undo point was made (a sandbox from before the route, or one that cannot answer): the turn
        // commits no baseline, so settling it never asks for an after-manifest and it stays unmeasured.
        Sandbox.ManifestsNone = true;
        var before = await TurnAsync(fam, fam.Jeff, ("terminal", Ls));

        // A turn whose baseline committed, but whose after-manifest cannot be taken when it ends: the settle asks the
        // sandbox again, cannot reach it, and leaves the turn unmeasured - keeping the baseline for the hourly sweep.
        Sandbox.ManifestsNone = false;
        var down = Guid.NewGuid();
        (await f.CallAsync(fam.GThread, fam.Jeff, Both(fam), down, "terminal", Ls)).Outcome.ShouldBe(ToolOutcome.Succeeded);
        var takenAfterChange = Sandbox.ManifestsTaken.Count(m => m == key);
        Sandbox.Down = true;
        await f.SettleAsync(fam.GThread, down);
        Sandbox.Down = false;

        foreach (var turn in new[] { before, down })
            (await f.CheckpointAsync(turn))!.Changes.ShouldBe(FileChanges.Unmeasured);
        // The settle attempted the after-manifest and was refused: the attempt is recorded, the turn stays unmeasured,
        // and its baseline is retained.
        Sandbox.ManifestsTaken.Count(m => m == key).ShouldBe(takenAfterChange + 1);
        await using (var q = f.Host.DocumentStore().QuerySession())
            (await q.LoadAsync<TurnBaseline>(down)).ShouldNotBeNull("the unmeasured turn keeps its baseline for the sweep");
        var shown = (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints;
        shown.Select(c => c.TurnId).ShouldBe([down, before]);
        shown.ShouldAllBe(c => !c.ChangedFiles && c.CanUndo);
        (await f.UndoAsync(fam.Jeff, fam.GThread, before)).Status.ShouldBe(204);
    }

    /// <summary>
    /// The settlement half of the old-core harness (the client half is
    /// SandboxApiTests.an_old_cores_fingerprint_request_against_protocol_5_is_no_fingerprint_not_an_error): a checkpoint
    /// record written before fingerprints went away - its stored JSON carries the <c>fingerprint</c> its undo point was
    /// made with, a key this build's type no longer has - still reads: the unknown key is ignored, and settling the turn
    /// through the real <see cref="CheckpointStore"/> measures nothing and crashes on nothing, so the card says only that
    /// commands ran. That unmeasured answer is what a protocol-4 core's fingerprint degradation came to. Control: the same
    /// record without the old key reads and settles the same.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_checkpoint_record_from_before_fingerprints_still_reads_and_stays_unmeasured(bool withTheOldKey)
    {
        var fam = await f.CheckpointFamilyAsync();
        var turn = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var id = CheckpointId.ForTurn(turn);
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Store(new WorkspaceCheckpoint
            {
                Id = id,
                OrgId = (await session.LoadAsync<Person>(fam.Jeff))!.OrgId,
                Workspace = CheckpointTestData.RoomKey(fam.G),
                Scope = $"room:{fam.G}",
                ThreadId = fam.GThread,
                RoomId = fam.G,
                TurnId = turn,
                Speaker = fam.Jeff,
                Agent = "jules",
                CreatedAt = now,
                LastChangedAt = now,
                UndoPoint = UndoPoint.Ready,
                Changes = FileChanges.Unmeasured,
            });
            await session.SaveChangesAsync();
        }
        if (withTheOldKey)
        {
            var schema = f.Host.DocumentStore().Options.DatabaseSchemaName;
            await using var connection = new NpgsqlConnection(f.ConnectionString);
            await connection.OpenAsync();
            // What a fingerprint-era core wrote, hedged across casings as the suite's other raw-SQL rows do.
            await using (var give = new NpgsqlCommand(
                $$"""update {{schema}}.mt_doc_workspacecheckpoint set data = data || '{"fingerprint":"{{new string('a', 64)}}","Fingerprint":"{{new string('a', 64)}}"}'::jsonb where id = @id""", connection))
            {
                give.Parameters.AddWithValue("id", id);
                (await give.ExecuteNonQueryAsync()).ShouldBe(1);
            }
            await using var check = new NpgsqlCommand(
                $"select (data->>'fingerprint') is not null and (data->>'Fingerprint') is not null from {schema}.mt_doc_workspacecheckpoint where id = @id", connection);
            check.Parameters.AddWithValue("id", id);
            (await check.ExecuteScalarAsync()).ShouldBe(true, "the stored row carries the old key");
        }

        // The record of a turn that ended long ago: settling it now reads it fine and, with nothing to measure by
        // (a fingerprint-era record has no baseline), leaves it unmeasured rather than crashing.
        (await Store().SettleAsync(turn, CancellationToken.None)).ShouldBeNull();
        var record = (await f.CheckpointAsync(turn))!;
        record.Changes.ShouldBe(FileChanges.Unmeasured);
        record.TurnChanges.ShouldBeNull();
        record.EndedAt.ShouldNotBeNull();

        typeof(WorkspaceCheckpoint).GetProperty("Fingerprint").ShouldBeNull(
            "WorkspaceCheckpoint.Fingerprint was removed with fingerprints: the stored key is one this build does not read");
    }

    [Fact]
    public async Task a_command_still_running_when_its_turn_ends_is_measured_when_it_finishes_and_stays_in_the_way_until_then()
    {
        var fam = await f.CheckpointFamilyAsync();
        var key = CheckpointTestData.RoomKey(fam.G);
        var w = await WritingTurnAsync(fam, fam.Amanda, "a.txt", "amanda's");
        // Jeff's turn first runs a command that changes nothing: its undo point and baseline are recorded.
        var r = Guid.NewGuid();
        (await f.CallAsync(fam.GThread, fam.Jeff, Both(fam), r, "terminal", Ls)).Outcome.ShouldBe(ToolOutcome.Succeeded);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Sandbox.BeforeCommand = async (_, _) =>
        {
            running.TrySetResult();
            await release.Task;
        };
        Sandbox.OnRun = (workspace, _) =>
        {
            Sandbox.Files[workspace]["b.txt"] = "jeff's";
            return new RunResult(0, "", "", RunEnd.Exited, false);
        };

        // Then a second command, which is under way (it hasn't written yet).
        var call = f.CallAsync(fam.GThread, fam.Jeff, Both(fam), r, "terminal", """{"command":"touch b.txt"}""", "c2");
        await running.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The turn is closed (as interrupted) while it runs, and its end is settled at once: the files are not changed yet.
        (await Store().SettleAsync(r, CancellationToken.None)).ShouldBeNull();
        var settled = (await f.CheckpointAsync(r))!;
        settled.Changes.ShouldBe(FileChanges.Unmeasured);
        settled.EndedAt.ShouldNotBeNull();
        // So Jeff's turn is still in the way of Amanda undoing hers: undoing past it would undo what it is about to write.
        var ofW = (await f.ListCheckpointsAsync(fam.Amanda, fam.GThread)).Checkpoints.Single(c => c.TurnId == w);
        ofW.AlsoUndoes.Select(a => a.TurnId).ShouldBe([r]);
        (await f.UndoAsync(fam.Amanda, fam.GThread, w)).Status.ShouldBe(403);

        // The command finishes and writes; its end asks for the turn to be measured again, and it changed files.
        release.SetResult();
        (await call).Outcome.ShouldBe(ToolOutcome.Succeeded);
        await WaitForAsync(async () => (await f.CheckpointAsync(r))!.Changes == FileChanges.Changed);
        Sandbox.Files[key]["b.txt"].ShouldBe("jeff's");
        (await f.UndoAsync(fam.Amanda, fam.GThread, w)).Status.ShouldBe(403);
    }

    [Fact]
    public async Task a_turn_that_has_ended_changes_nothing_more()
    {
        var fam = await f.CheckpointFamilyAsync();
        var r = await TurnAsync(fam, fam.Jeff, ("terminal", Ls));
        (await f.CheckpointAsync(r))!.Changes.ShouldBe(FileChanges.Unchanged);
        var runs = Sandbox.Runs.Count;

        // A call of the same turn that starts after its end (a late delivery): what it would do could never be measured.
        var late = await f.CallAsync(fam.GThread, fam.Jeff, Both(fam), r, "terminal", """{"command":"touch b.txt"}""", "late");

        late.Outcome.ShouldBe(ToolOutcome.Failed);
        late.Content.ShouldBe(Workspaces.TurnEndedText);
        Sandbox.Runs.Count.ShouldBe(runs);   // nothing ran
        var record = (await f.CheckpointAsync(r))!;
        record.Changes.ShouldBe(FileChanges.Unchanged);
        record.Running.ShouldBeEmpty();
        // Control: another turn may still change the workspace.
        (await f.CallAsync(fam.GThread, fam.Jeff, Both(fam), Guid.NewGuid(), "terminal", Ls)).Outcome.ShouldBe(ToolOutcome.Succeeded);
    }

    [Fact]
    public async Task measuring_holds_no_one_up()
    {
        var fam = await f.CheckpointFamilyAsync();
        var r = Guid.NewGuid();
        (await f.CallAsync(fam.GThread, fam.Jeff, Both(fam), r, "terminal", Ls)).Outcome.ShouldBe(ToolOutcome.Succeeded);
        var measuring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inside = 0;
        Sandbox.BeforeManifest = async _ =>
        {
            // The settle's after-manifest blocks; a manifest asked re-entrantly (the next turn's baseline) passes through.
            if (Interlocked.Exchange(ref inside, 1) == 1) return;
            measuring.TrySetResult();
            await release.Task;
        };

        var settling = Store().SettleAsync(r, CancellationToken.None);
        await measuring.Task.WaitAsync(TimeSpan.FromSeconds(30));
        try
        {
            // While the sandbox measures (as long as 10 s), the next turn's change in the same workspace goes ahead.
            var next = f.WriteAsync(fam.GThread, fam.Amanda, Both(fam), "c.txt", "next");
            await next.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.TrySetResult();
        }
        // The measurement still lands (the next turn wrote a file meanwhile, so it reads as a change: never as none).
        (await settling).ShouldNotBeNull();
        (await f.CheckpointAsync(r))!.Changes.ShouldBe(FileChanges.Changed);
    }

    [Fact]
    public async Task a_whole_turn_that_only_lists_files_leaves_no_card()
    {
        var fam = await f.CheckpointFamilyAsync();
        var key = CheckpointTestData.PersonKey(fam.Jeff);
        Sandbox.Files[key] = new() { ["a.txt"] = "hello" };
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", Ls)]));
        f.Model.Reply = _ => "There is a.txt.";

        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "what's in my files?");

        (await f.ThreadEventsAsync(fam.PJThread)).OfType<TurnCompleted>().ShouldHaveSingleItem();
        var record = (await f.CheckpointsAsync()).ShouldHaveSingleItem();
        record.Changes.ShouldBe(FileChanges.Unchanged);
        // The manifest was asked at the turn's first (changing) call and again when it ended; a read only never asks.
        Sandbox.ManifestsTaken.ShouldBe([key, key]);
        (await f.ListCheckpointsAsync(fam.Jeff, fam.PJThread)).Checkpoints.ShouldBeEmpty();

        // Control: a whole turn that changes a file leaves a card that says so.
        Sandbox.OnRun = (workspace, _) =>
        {
            Sandbox.Files[workspace].Remove("a.txt");
            return new RunResult(0, "", "", RunEnd.Exited, false);
        };
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", """{"command":"rm a.txt"}""")]));
        f.Model.Reply = _ => "Removed.";
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "remove it");
        (await f.ListCheckpointsAsync(fam.Jeff, fam.PJThread)).Checkpoints.ShouldHaveSingleItem().ChangedFiles.ShouldBeTrue();
    }
}
