using Marten;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// Checkpoint records, undo and redo through the host, with <see cref="FakeSandbox"/> as the sandbox: a checkpoint there
/// is a copy of the workspace's files, and a restore puts one back (keeping "undo-&lt;id&gt;" first). Unless a test says
/// otherwise, changes are made in the family room's workspace by turns speaking to Jeff and Amanda.
/// </summary>
[Collection("meshstead")]
public class UndoTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private FakeSandbox Sandbox => f.Sandbox;

    private static Guid[] Both(Family fam) => [fam.Jeff, fam.Amanda];

    private Dictionary<string, string> RoomFiles(Family fam) => Sandbox.Files[CheckpointTestData.RoomKey(fam.G)];

    private Task<Guid> RoomWriteAsync(Family fam, string path, string text, Guid? speaker = null, Guid? thread = null) =>
        f.WriteAsync(thread ?? fam.GThread, speaker ?? fam.Jeff, Both(fam), path, text);

    [Fact]
    public async Task a_turn_that_changed_files_leaves_one_checkpoint_record()
    {
        var fam = await f.CheckpointFamilyAsync();
        var turn = Guid.NewGuid();

        await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "a.txt", "one", turn, "c1");
        await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "b.txt", "two", turn, "c2");

        var record = (await f.CheckpointsAsync()).ShouldHaveSingleItem();
        record.Id.ShouldBe(CheckpointId.ForTurn(turn));
        record.TurnId.ShouldBe(turn);
        record.ThreadId.ShouldBe(fam.GThread);
        record.RoomId.ShouldBe(fam.G);
        record.Workspace.ShouldBe(CheckpointTestData.RoomKey(fam.G));
        record.Scope.ShouldBe($"room:{fam.G}");
        record.Speaker.ShouldBe(fam.Jeff);
        record.Agent.ShouldBe("jules");
        record.UndoPoint.ShouldBe(UndoPoint.Ready);
        record.UndoneAt.ShouldBeNull();
    }

    [Fact]
    public async Task a_turn_that_only_read_leaves_none()
    {
        var fam = await f.CheckpointFamilyAsync();
        Sandbox.Files[CheckpointTestData.RoomKey(fam.G)] = new() { ["a.txt"] = "hello" };
        var turn = Guid.NewGuid();

        (await f.CallAsync(fam.GThread, fam.Jeff, Both(fam), turn, "read_file", """{"path":"a.txt"}""")).Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await f.CallAsync(fam.GThread, fam.Jeff, Both(fam), turn, "list_files", "{}", "c2")).Outcome.ShouldBe(ToolOutcome.Succeeded);

        (await f.CheckpointsAsync()).ShouldBeEmpty();
        // Control: a change in the same workspace does leave one.
        await RoomWriteAsync(fam, "b.txt", "x");
        (await f.CheckpointsAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task undo_puts_back_what_the_turn_deleted()
    {
        var fam = await f.CheckpointFamilyAsync();
        var key = CheckpointTestData.PersonKey(fam.Jeff);
        Sandbox.Files[key] = new() { ["a.txt"] = "hello" };
        Sandbox.OnRun = (workspace, _) =>
        {
            Sandbox.Files[workspace].Remove("a.txt");
            return new RunResult(0, "", "", false, false);
        };
        var turn = Guid.NewGuid();
        (await f.CallAsync(fam.PJThread, fam.Jeff, [fam.Jeff], turn, "terminal", """{"command":"rm a.txt"}""")).Outcome.ShouldBe(ToolOutcome.Succeeded);
        Sandbox.Files[key].ShouldNotContainKey("a.txt");

        (await f.UndoAsync(fam.Jeff, fam.PJThread, turn)).Status.ShouldBe(204);

        Sandbox.Files[key]["a.txt"].ShouldBe("hello");
        Sandbox.Restores.ShouldBe([(key, CheckpointId.ForTurn(turn))]);
        var record = (await f.CheckpointAsync(turn))!;
        record.UndoneAt.ShouldNotBeNull();
        record.UndoneBy.ShouldBe(fam.Jeff);
        record.UndoneWith.ShouldBeNull();
        var shown = (await f.ListCheckpointsAsync(fam.Jeff, fam.PJThread)).Checkpoints.ShouldHaveSingleItem();
        shown.Undone.ShouldBeTrue();
        shown.CanUndo.ShouldBeFalse();
        shown.CanRedo.ShouldBeTrue();
    }

    [Fact]
    public async Task undoing_an_older_turn_names_and_stamps_the_later_ones()
    {
        var fam = await f.CheckpointFamilyAsync();
        var otherThread = await f.StartThreadAsync(fam.Jeff, fam.G, "Other");
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        var x = await RoomWriteAsync(fam, "a.txt", "x", speaker: fam.Amanda);
        var y = await RoomWriteAsync(fam, "b.txt", "y", thread: otherThread);

        // Before anyone presses anything, the list says what an undo of W would take with it, oldest first.
        var shown = (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints;
        shown.Select(c => c.TurnId).ShouldBe([x, w]); // newest first; Y is in another thread
        var ofW = shown.Single(c => c.TurnId == w);
        ofW.AlsoUndoes.Select(a => (a.TurnId, a.Person, a.Agent)).ShouldBe([(x, "Amanda", "jules"), (y, "Jeff", "jules")]);
        ofW.CanUndo.ShouldBeTrue();
        ofW.WhyNot.ShouldBeNull();
        shown.Single(c => c.TurnId == x).AlsoUndoes.Select(a => a.TurnId).ShouldBe([y]);

        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);

        RoomFiles(fam).ShouldBeEmpty();
        var wr = (await f.CheckpointAsync(w))!;
        wr.UndoneWith.ShouldBeNull();
        foreach (var later in new[] { x, y })
        {
            var r = (await f.CheckpointAsync(later))!;
            r.UndoneAt.ShouldBe(wr.UndoneAt);
            r.UndoneBy.ShouldBe(fam.Jeff);
            r.UndoneWith.ShouldBe(CheckpointId.ForTurn(w));
        }
        // What was undone with W is not offered for undo or redo of its own.
        var after = (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.Single(c => c.TurnId == x);
        after.Undone.ShouldBeTrue();
        after.CanUndo.ShouldBeFalse();
        after.CanRedo.ShouldBeFalse();
    }

    [Fact]
    public async Task redo_brings_back_what_the_undo_removed()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        var x = await RoomWriteAsync(fam, "b.txt", "x");
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        RoomFiles(fam).ShouldBeEmpty();

        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);

        RoomFiles(fam).ShouldBe(new Dictionary<string, string> { ["a.txt"] = "w", ["b.txt"] = "x" });
        Sandbox.Restores.Last().ShouldBe((CheckpointTestData.RoomKey(fam.G), CheckpointId.BeforeUndoOf(CheckpointId.ForTurn(w))));
        foreach (var turn in new[] { w, x })
        {
            var r = (await f.CheckpointAsync(turn))!;
            r.UndoneAt.ShouldBeNull();
            r.UndoneBy.ShouldBeNull();
            r.UndoneWith.ShouldBeNull();
        }
        (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.ShouldAllBe(c => c.CanUndo && !c.CanRedo && !c.Undone);
    }

    [Fact]
    public async Task redo_is_refused_once_something_else_has_changed_the_workspace()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        // Control: before anything else changes, redo is offered.
        (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.Single(c => c.TurnId == w).CanRedo.ShouldBeTrue();
        await RoomWriteAsync(fam, "c.txt", "since", speaker: fam.Amanda);
        var restores = Sandbox.Restores.Count;

        var (status, title) = await f.RedoAsync(fam.Jeff, fam.GThread, w);

        status.ShouldBe(403);
        title.ShouldBe("The files have changed since. Redoing would overwrite that.");
        Sandbox.Restores.Count.ShouldBe(restores);
        RoomFiles(fam).ShouldBe(new Dictionary<string, string> { ["c.txt"] = "since" });
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldNotBeNull();
        (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.Single(c => c.TurnId == w).CanRedo.ShouldBeFalse();
    }

    [Fact]
    public async Task redo_is_refused_after_a_later_undo_in_the_same_workspace()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        var x = await RoomWriteAsync(fam, "b.txt", "x");
        var afterW = new Dictionary<string, string> { ["a.txt"] = "w" };
        var afterX = new Dictionary<string, string> { ["a.txt"] = "w", ["b.txt"] = "x" };

        (await f.UndoAsync(fam.Jeff, fam.GThread, x)).Status.ShouldBe(204);
        RoomFiles(fam).ShouldBe(afterW);
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        RoomFiles(fam).ShouldBeEmpty();
        var restores = Sandbox.Restores.Count;

        // Redoing X now would bring W's changes back while W still reads "undone".
        var (status, title) = await f.RedoAsync(fam.Jeff, fam.GThread, x);
        status.ShouldBe(403);
        title.ShouldBe("Something else was undone after this. Redo that first.");
        Sandbox.Restores.Count.ShouldBe(restores);
        RoomFiles(fam).ShouldBeEmpty();
        var shown = (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints;
        shown.Single(c => c.TurnId == x).CanRedo.ShouldBeFalse();
        shown.Single(c => c.TurnId == w).CanRedo.ShouldBeTrue();

        // Control: in order, both come back, and the files and the stamps agree at every step.
        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        RoomFiles(fam).ShouldBe(afterW);
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldBeNull();
        (await f.CheckpointAsync(x))!.UndoneAt.ShouldNotBeNull();

        (await f.RedoAsync(fam.Jeff, fam.GThread, x)).Status.ShouldBe(204);
        RoomFiles(fam).ShouldBe(afterX);
        (await f.CheckpointAsync(x))!.UndoneAt.ShouldBeNull();
    }

    [Fact]
    public async Task undo_twice_is_not_found()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);

        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(404);

        Sandbox.Restores.Count.ShouldBe(1);
        // And a turn that never changed anything, or a thread it isn't in, is not found either.
        (await f.UndoAsync(fam.Jeff, fam.GThread, Guid.NewGuid())).Status.ShouldBe(404);
        (await f.RedoAsync(fam.Jeff, fam.PJThread, w)).Status.ShouldBe(404);
    }

    [Fact]
    public async Task a_pruned_checkpoint_is_gone()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        Sandbox.Checkpoints[CheckpointTestData.RoomKey(fam.G)].Remove(CheckpointId.ForTurn(w));

        var (status, title) = await f.UndoAsync(fam.Jeff, fam.GThread, w);

        status.ShouldBe(410);
        title.ShouldBe("That undo point is no longer kept.");
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldBeNull();
        RoomFiles(fam)["a.txt"].ShouldBe("w");
    }

    [Fact]
    public async Task the_sandbox_being_down_is_a_503_and_nothing_is_stamped()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        var x = await RoomWriteAsync(fam, "b.txt", "x");
        Sandbox.Down = true;

        var (status, title) = await f.UndoAsync(fam.Jeff, fam.GThread, w);

        status.ShouldBe(503);
        title.ShouldBe(FakeSandbox.Unavailable);
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldBeNull();
        (await f.CheckpointAsync(x))!.UndoneAt.ShouldBeNull();
    }

    [Fact]
    public async Task a_half_finished_restore_says_so_and_nothing_is_stamped()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        // The sandbox's own fixed words for a restore that stopped partway: the person must see which case this is.
        var half = $"The checkpoint was only partly put back: the workspace is half restored. Its state from before this restore is kept as checkpoint {CheckpointId.BeforeUndoOf(CheckpointId.ForTurn(w))}; restore that to go back.";
        Sandbox.RestoreFailure = half;

        var (status, title) = await f.UndoAsync(fam.Jeff, fam.GThread, w);

        status.ShouldBe(503);
        title.ShouldBe(half);
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldBeNull();
    }

    [Fact]
    public async Task the_record_exists_before_the_sandbox_is_called()
    {
        var fam = await f.CheckpointFamilyAsync();
        var turn = Guid.NewGuid();
        WorkspaceCheckpoint? seen = null;
        Sandbox.OnRun = (_, request) =>
        {
            // The sandbox is being called: the turn's record must already be there, waiting for its undo point.
            using var q = f.Query();
            seen = q.LoadAsync<WorkspaceCheckpoint>(request.Checkpoint!).GetAwaiter().GetResult();
            return new RunResult(0, "", "", false, false);
        };

        (await f.CallAsync(fam.GThread, fam.Jeff, Both(fam), turn, "terminal", """{"command":"touch a.txt"}""")).Outcome.ShouldBe(ToolOutcome.Succeeded);

        seen.ShouldNotBeNull();
        seen.TurnId.ShouldBe(turn);
        seen.UndoPoint.ShouldBe(UndoPoint.Pending);
        (await f.CheckpointAsync(turn))!.UndoPoint.ShouldBe(UndoPoint.Ready);
    }

    [Fact]
    public async Task a_change_whose_record_cannot_be_written_is_not_made()
    {
        var fam = await f.CheckpointFamilyAsync();
        f.CommitFailure.ArmInsert(d => d is WorkspaceCheckpoint);

        var run = await f.CallAsync(fam.GThread, fam.Jeff, Both(fam), Guid.NewGuid(), "terminal", """{"command":"touch a.txt"}""");
        var write = await f.CallAsync(fam.GThread, fam.Jeff, Both(fam), Guid.NewGuid(), "write_file", """{"path":"a.txt","content":"x"}""");

        foreach (var reply in new[] { run, write })
        {
            reply.Outcome.ShouldBe(ToolOutcome.Failed);
            reply.Content.ShouldBe(Workspaces.CheckpointRecordFailedText);
        }
        Sandbox.Runs.ShouldBeEmpty();
        Sandbox.Files.ShouldNotContainKey(CheckpointTestData.RoomKey(fam.G));
        (await f.CheckpointsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_failed_checkpoint_leaves_a_record_with_no_undo_point()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        Sandbox.CheckpointsFail = true;
        var x = await RoomWriteAsync(fam, "b.txt", "x", speaker: fam.Amanda);
        Sandbox.CheckpointsFail = false;
        // The same turn's next change gets a checkpoint, but it comes after the first change: still no undo point.
        await f.WriteAsync(fam.GThread, fam.Amanda, Both(fam), "c.txt", "x2", x, "c2");

        (await f.CheckpointAsync(x))!.UndoPoint.ShouldBe(UndoPoint.None);
        var shown = (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints;
        shown.Single(c => c.TurnId == x).CanUndo.ShouldBeFalse();
        shown.Single(c => c.TurnId == w).AlsoUndoes.Select(a => a.TurnId).ShouldBe([x]);

        var (status, title) = await f.UndoAsync(fam.Jeff, fam.GThread, x);
        status.ShouldBe(410);
        title.ShouldBe("That undo point is no longer kept.");
        Sandbox.Restores.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_turn_still_running_cannot_be_undone()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");

        foreach (var status in new[] { TurnStatus.Started, TurnStatus.AwaitingApproval })
        {
            await f.TurnInAsync(fam.GThread, w, status);
            var (code, title) = await f.UndoAsync(fam.Jeff, fam.GThread, w);
            code.ShouldBe(409, status.ToString());
            title.ShouldBe("Something is still changing these files.");
        }
        Sandbox.Restores.ShouldBeEmpty();
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldBeNull();

        // Control: once it has ended, it can be.
        await f.TurnInAsync(fam.GThread, w, TurnStatus.Completed);
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
    }

    [Fact]
    public async Task a_running_turn_of_someone_else_blocks_the_undo()
    {
        var fam = await f.CheckpointFamilyAsync();
        var otherThread = await f.StartThreadAsync(fam.Jeff, fam.G, "Other");
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        var amandas = await RoomWriteAsync(fam, "b.txt", "x", speaker: fam.Amanda, thread: otherThread);
        await f.TurnInAsync(otherThread, amandas, TurnStatus.Started);

        var (status, title) = await f.UndoAsync(fam.Jeff, fam.GThread, w);

        status.ShouldBe(409);
        title.ShouldBe("Something is still changing these files.");
        Sandbox.Restores.ShouldBeEmpty();
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldBeNull();
    }

    [Fact]
    public async Task a_running_turn_blocks_a_redo()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        await f.TurnInAsync(fam.GThread, w, TurnStatus.Started);

        var (status, title) = await f.RedoAsync(fam.Jeff, fam.GThread, w);

        status.ShouldBe(409);
        title.ShouldBe("Something is still changing these files.");
        Sandbox.Restores.Count.ShouldBe(1);
    }

    [Fact]
    public async Task a_later_turn_is_found_whatever_its_time_looks_like()
    {
        // Stored times are text in JSON, and a time with trailing zeros is written shorter ("…01.5+00:00"): a later turn in
        // the same second must still count as later, or a turn still running behind it would not block the undo.
        var fam = await f.CheckpointFamilyAsync();
        var at = new DateTimeOffset(2026, 11, 12, 9, 0, 1, TimeSpan.Zero);
        var (w, later, laterStill) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        Guid circle;
        await using (var q = f.Query()) circle = (await q.LoadAsync<ConversationThread>(fam.GThread))!.CircleId;
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            WorkspaceCheckpoint Record(Guid turn, DateTimeOffset when) => new()
            {
                Id = CheckpointId.ForTurn(turn), CircleId = circle, Workspace = CheckpointTestData.RoomKey(fam.G), Scope = $"room:{fam.G}",
                ThreadId = fam.GThread, RoomId = fam.G, TurnId = turn, Speaker = fam.Jeff, Agent = "jules", CreatedAt = when, UndoPoint = UndoPoint.Ready,
            };
            session.Store(Record(w, at.AddTicks(4_567_891)), Record(later, at.AddTicks(5_000_000)), Record(laterStill, at.AddSeconds(1)));
            await session.SaveChangesAsync();
        }
        await using var scope = f.Host.Services.CreateAsyncScope();
        var turns = await scope.ServiceProvider.GetRequiredService<CheckpointStore>().TurnsAtOrAfterAsync(fam.GThread, w, default);

        turns.Order().ShouldBe(new[] { w, later, laterStill }.Order());
    }

    [Fact]
    public async Task a_clock_that_steps_back_does_not_hide_a_later_turn()
    {
        // A host's clock can step backwards (an NTP correction; WSL resyncs by a second or two every few seconds). A turn
        // that changed the workspace after another is still later, and still in the way of undoing it.
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        f.Clock.Advance(TimeSpan.FromSeconds(-30));
        var x = await RoomWriteAsync(fam, "b.txt", "x", speaker: fam.Amanda);
        await f.TurnInAsync(fam.GThread, x, TurnStatus.Started);

        (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.Single(c => c.TurnId == w)
            .AlsoUndoes.Select(a => a.TurnId).ShouldBe([x]);
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(409);
        Sandbox.Restores.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_clock_that_steps_back_does_not_let_a_redo_overwrite_a_newer_change()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        f.Clock.Advance(TimeSpan.FromSeconds(-30));
        await RoomWriteAsync(fam, "c.txt", "since", speaker: fam.Amanda);

        var (status, title) = await f.RedoAsync(fam.Jeff, fam.GThread, w);

        status.ShouldBe(403);
        title.ShouldBe("The files have changed since. Redoing would overwrite that.");
        RoomFiles(fam).ShouldBe(new Dictionary<string, string> { ["c.txt"] = "since" });
    }

    [Fact]
    public async Task a_clock_that_steps_back_does_not_let_an_older_undo_be_redone_first()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        var x = await RoomWriteAsync(fam, "b.txt", "x");
        (await f.UndoAsync(fam.Jeff, fam.GThread, x)).Status.ShouldBe(204);
        f.Clock.Advance(TimeSpan.FromSeconds(-30));
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);

        var (status, title) = await f.RedoAsync(fam.Jeff, fam.GThread, x);

        status.ShouldBe(403);
        title.ShouldBe("Something else was undone after this. Redo that first.");
        RoomFiles(fam).ShouldBeEmpty();
    }

    [Fact]
    public async Task undoing_never_shrinks_the_workspace_taint()
    {
        var fam = await f.CheckpointFamilyAsync();
        var turn = Guid.NewGuid();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new WorkspaceTaint { Id = CheckpointTestData.RoomKey(fam.G), Tags = ["work"], WrittenWithoutGuest = true });
            await session.SaveChangesAsync();
        }
        await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "a.txt", "w", turn);

        (await f.UndoAsync(fam.Jeff, fam.GThread, turn)).Status.ShouldBe(204);

        await using var q = f.Query();
        var taint = (await q.LoadAsync<WorkspaceTaint>(CheckpointTestData.RoomKey(fam.G)))!;
        taint.Tags.ShouldBe(["work"]);
        taint.WrittenWithoutGuest.ShouldBeTrue();
    }
}
