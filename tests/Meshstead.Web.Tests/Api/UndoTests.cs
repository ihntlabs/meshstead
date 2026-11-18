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
            return new RunResult(0, "", "", RunEnd.Exited, false);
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

    /// <summary>
    /// The route's gate and its archive check look at the chat in the path, but a checkpoint is named by its turn alone, so the store
    /// must also hold it to that chat: a turn of another chat, named through this chat's route by someone who may undo it in its own
    /// chat, is not there (the fixed 404), and nothing is restored. Without that, every check on the route would be made against the
    /// wrong room: an admin in both rooms could undo a turn of an archived room through a live room's URL. (Adopted from review 1 of
    /// Task 1.3's Chat PR, probe P2.)
    /// </summary>
    [Fact]
    public async Task a_checkpoint_of_another_chat_is_not_undone_or_redone_through_this_chats_route()
    {
        var fam = await f.CheckpointFamilyAsync();
        var work = await f.CreateSharedRoomAsync(fam.Jeff, "Work", [fam.Jeff, fam.Amanda], ["jules"]);
        var workThread = await f.StartThreadAsync(fam.Jeff, work);
        var turn = await f.WriteAsync(workThread, fam.Jeff, [fam.Jeff, fam.Amanda], "w.txt", "work");

        var through = await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Post.Url($"/api/threads/{fam.GThread}/checkpoints/{turn}/undo"); s.IgnoreStatusCode(); });
        through.Context.Response.StatusCode.ShouldBe(404, "another chat's turn, through G's chat");
        (await through.ReadAsTextAsync()).ShouldBe(ProblemBodies.NotFound);
        Sandbox.Restores.ShouldBeEmpty();
        (await f.CheckpointAsync(turn))!.UndoneAt.ShouldBeNull();

        // Control: in its own chat it is undone, and then not redone through G's.
        (await f.UndoAsync(fam.Jeff, workThread, turn)).Status.ShouldBe(204);
        (await f.RedoAsync(fam.Jeff, fam.GThread, turn)).Status.ShouldBe(404, "another chat's undone turn, through G's chat");
        Sandbox.Restores.Count.ShouldBe(1);
        (await f.RedoAsync(fam.Jeff, workThread, turn)).Status.ShouldBe(204);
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
    public async Task a_half_finished_undo_is_stamped_so_redo_can_go_back()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        var x = await RoomWriteAsync(fam, "b.txt", "x");
        var before = new Dictionary<string, string>(RoomFiles(fam));
        Sandbox.HalfRestore = true;

        var (status, title) = await f.UndoAsync(fam.Jeff, fam.GThread, w);

        // The files were changed: the records say so, and the person is pointed at the way back.
        status.ShouldBe(503);
        title.ShouldBe("The undo stopped partway, so the files are half put back. Use Redo to go back to how they were before the undo.");
        RoomFiles(fam).ShouldContainKey(FakeSandbox.HalfFile);
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldNotBeNull();
        (await f.CheckpointAsync(x))!.UndoneWith.ShouldBe(CheckpointId.ForTurn(w));
        var shown = (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.Single(c => c.TurnId == w);
        shown.CanRedo.ShouldBeTrue();
        shown.CanUndo.ShouldBeFalse();

        Sandbox.HalfRestore = false;
        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        RoomFiles(fam).ShouldBe(before);
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldBeNull();
        (await f.CheckpointAsync(x))!.UndoneAt.ShouldBeNull();
    }

    [Fact]
    public async Task an_undo_the_core_gave_up_on_is_stamped_so_redo_can_go_back()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        Sandbox.RestoreTimesOut = true;

        var (status, title) = await f.UndoAsync(fam.Jeff, fam.GThread, w);

        status.ShouldBe(503);
        title.ShouldBe("The undo is taking longer than expected and may still finish. Check the files; Redo goes back to how they were before the undo.");
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldNotBeNull();
        RoomFiles(fam).ShouldBeEmpty();   // in this case it did finish

        Sandbox.RestoreTimesOut = false;
        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        RoomFiles(fam)["a.txt"].ShouldBe("w");
    }

    [Fact]
    public async Task a_half_finished_redo_can_be_redone_again()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        Sandbox.HalfRestore = true;

        var (status, title) = await f.RedoAsync(fam.Jeff, fam.GThread, w);

        status.ShouldBe(503);
        title.ShouldBe("The redo stopped partway, so the files are half put back. Use Redo again to finish it.");
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldNotBeNull();
        Sandbox.HalfRestore = false;
        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        RoomFiles(fam).ShouldBe(new Dictionary<string, string> { ["a.txt"] = "w" });
    }

    [Fact]
    public async Task a_redo_that_finished_after_the_core_gave_up_reads_redone()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        Sandbox.RestoreTimesOut = true;
        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(503);
        // It did finish, and the sandbox dropped the copy it used; the records still say undone, and that it timed out.
        RoomFiles(fam)["a.txt"].ShouldBe("w");
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldNotBeNull();
        (await f.CheckpointAsync(w))!.RedoTimedOutAt.ShouldNotBeNull();
        Sandbox.RestoreTimesOut = false;

        // Redo again: the copy is gone because the first redo used it.
        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);

        (await f.CheckpointAsync(w))!.UndoneAt.ShouldBeNull();
        (await f.CheckpointAsync(w))!.RedoTimedOutAt.ShouldBeNull();
        (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.ShouldHaveSingleItem().CanUndo.ShouldBeTrue();
        RoomFiles(fam)["a.txt"].ShouldBe("w");
    }

    [Fact]
    public async Task a_redo_whose_copy_is_gone_with_no_redo_before_it_says_the_way_back_is_lost()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        var x = await RoomWriteAsync(fam, "b.txt", "x");
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        // Pruned, or removed by hand: no redo ever used it.
        Sandbox.Checkpoints[CheckpointTestData.RoomKey(fam.G)].Remove(CheckpointId.BeforeUndoOf(CheckpointId.ForTurn(w)));

        var (status, title) = await f.RedoAsync(fam.Jeff, fam.GThread, w);

        status.ShouldBe(410);
        title.ShouldBe("The way back from this undo is no longer available.");
        RoomFiles(fam).ShouldBeEmpty();
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldNotBeNull();
        (await f.CheckpointAsync(x))!.UndoneWith.ShouldBe(CheckpointId.ForTurn(w));
        (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.ShouldAllBe(c => c.Undone && !c.CanRedo && !c.CanUndo);
        // Asked again, it says the same without asking the sandbox.
        var asked = Sandbox.ReplaceCopyAsked.Count;
        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).ShouldBe((410, "The way back from this undo is no longer available."));
        Sandbox.ReplaceCopyAsked.Count.ShouldBe(asked);
    }

    [Fact]
    public async Task an_interrupted_undo_that_has_been_built_on_since_keeps_the_newer_work()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        // The undo restores, but its marks can't be written: the records don't say it was undone.
        f.CommitFailure.ArmUpdate(d => d is WorkspaceCheckpoint { UndoneAt: not null });
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(500);
        f.CommitFailure.Disarm();
        RoomFiles(fam).ShouldBeEmpty();   // control: it did restore
        // Someone builds on the files as the interrupted undo left them.
        await RoomWriteAsync(fam, "n.txt", "n", speaker: fam.Amanda);

        // Undone again, then redone: the redo must bring back N's work, not the files from before the first undo.
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        Sandbox.ReplaceCopyAsked.ShouldBe([true, true]);
        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);

        RoomFiles(fam).ShouldBe(new Dictionary<string, string> { ["n.txt"] = "n" });
    }

    [Fact]
    public async Task a_second_interrupted_undo_keeps_the_copy_it_made()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        f.CommitFailure.ArmUpdate(d => d is WorkspaceCheckpoint { UndoneAt: not null });
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(500);
        f.CommitFailure.Disarm();
        await RoomWriteAsync(fam, "n.txt", "n", speaker: fam.Amanda);
        // The second undo makes a fresh copy, which holds N's work; it is interrupted too.
        f.CommitFailure.ArmUpdate(d => d is WorkspaceCheckpoint { UndoneAt: not null });
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(500);
        f.CommitFailure.Disarm();

        // Nothing has changed since the second undo began: its copy is the one to keep.
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        Sandbox.ReplaceCopyAsked.ShouldBe([true, true, false]);
        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);

        RoomFiles(fam).ShouldBe(new Dictionary<string, string> { ["n.txt"] = "n" });
    }

    [Fact]
    public async Task a_leftover_copy_is_replaced_by_the_next_undo()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "now");
        // A "before undo" copy left over in the sandbox (its deletion after an earlier redo failed).
        Sandbox.Checkpoints[CheckpointTestData.RoomKey(fam.G)][CheckpointId.BeforeUndoOf(CheckpointId.ForTurn(w))] = new() { ["a.txt"] = "stale" };

        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        Sandbox.ReplaceCopyAsked.ShouldBe([true]);
        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);

        RoomFiles(fam).ShouldBe(new Dictionary<string, string> { ["a.txt"] = "now" });
    }

    [Fact]
    public async Task an_undo_left_half_done_and_unrecorded_keeps_its_copy_when_tried_again()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        var before = new Dictionary<string, string>(RoomFiles(fam));
        // The restore stops partway, and its marks can't be written: the records don't say it was undone.
        Sandbox.HalfRestore = true;
        f.CommitFailure.ArmUpdate(d => d is WorkspaceCheckpoint { UndoneAt: not null });
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(500);
        f.CommitFailure.Disarm();
        Sandbox.HalfRestore = false;
        RoomFiles(fam).ShouldContainKey(FakeSandbox.HalfFile);   // control: half restored
        (await f.CheckpointAsync(w))!.UndoneAt.ShouldBeNull();

        // Tried again, the half-restored files must not replace the copy of how they were before the first try.
        (await f.UndoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);
        Sandbox.ReplaceCopyAsked.ShouldBe([true, false]);
        (await f.RedoAsync(fam.Jeff, fam.GThread, w)).Status.ShouldBe(204);

        RoomFiles(fam).ShouldBe(before);
    }

    [Fact]
    public async Task an_undo_that_changed_nothing_stamps_nothing()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        const string nothing = "The checkpoint could not be restored; the workspace's files were not changed.";
        Sandbox.RestoreFailure = new SandboxUnavailableException(nothing);

        var (status, title) = await f.UndoAsync(fam.Jeff, fam.GThread, w);

        status.ShouldBe(503);
        title.ShouldBe(nothing);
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
            return new RunResult(0, "", "", RunEnd.Exited, false);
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
        // No network window is left open by a command that was not made: none is opened before its record.
        using (var probe = f.Host.Services.GetRequiredService<EgressWindows>().Register(CheckpointTestData.RoomKey(fam.G)))
            probe.Policy.ShouldBeNull();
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
            title.ShouldBe("Jeff's turn in \"Chat\" is still running.");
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
        title.ShouldBe("Amanda's turn in \"Other\" is still running.");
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
        title.ShouldBe("Jeff's turn in \"Chat\" is still running.");
        Sandbox.Restores.Count.ShouldBe(1);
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
    public async Task an_earlier_turn_that_changes_the_files_again_is_in_the_way()
    {
        // Turn A began before X and goes on changing files after it: undoing X takes those later changes with it.
        var fam = await f.CheckpointFamilyAsync();
        var a = Guid.NewGuid();
        await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "a.txt", "a1", a, "c1");
        var x = await RoomWriteAsync(fam, "x.txt", "x", speaker: fam.Amanda);
        await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "a.txt", "a2", a, "c2");
        await f.TurnInAsync(fam.GThread, a, TurnStatus.Started);

        // While A is still going, its command would be killed by the restore.
        (await f.UndoAsync(fam.Jeff, fam.GThread, x)).Status.ShouldBe(409);
        Sandbox.Restores.ShouldBeEmpty();

        await f.TurnInAsync(fam.GThread, a, TurnStatus.Completed);
        (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.Single(c => c.TurnId == x)
            .AlsoUndoes.Select(c => (c.TurnId, c.Person)).ShouldBe([(a, "Jeff")]);
        // Amanda asked for X, not for A: A's later change is someone else's.
        (await f.UndoAsync(fam.Amanda, fam.GThread, x)).Title
            .ShouldBe("This would also undo changes Jeff asked for later. An admin in this room can undo it, or they can undo theirs first.");
        Sandbox.Restores.ShouldBeEmpty();

        (await f.UndoAsync(fam.Jeff, fam.GThread, x)).Status.ShouldBe(204);
        RoomFiles(fam).ShouldBe(new Dictionary<string, string> { ["a.txt"] = "a1" });
        (await f.CheckpointAsync(a))!.UndoneWith.ShouldBe(CheckpointId.ForTurn(x));
    }

    [Fact]
    public async Task redo_is_refused_when_an_earlier_turn_changes_the_files_again()
    {
        var fam = await f.CheckpointFamilyAsync();
        var a = Guid.NewGuid();
        await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "a.txt", "a1", a, "c1");
        var x = await RoomWriteAsync(fam, "x.txt", "x");
        (await f.UndoAsync(fam.Jeff, fam.GThread, x)).Status.ShouldBe(204);
        // A began before X, so it has no record made after the undo; but it has changed the files since.
        await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "a.txt", "a2", a, "c2");

        var (status, title) = await f.RedoAsync(fam.Jeff, fam.GThread, x);

        status.ShouldBe(403);
        title.ShouldBe("The files have changed since. Redoing would overwrite that.");
        RoomFiles(fam)["a.txt"].ShouldBe("a2");
    }

    [Fact]
    public async Task a_turn_that_starts_while_the_undo_waits_for_the_workspace_is_seen()
    {
        var fam = await f.CheckpointFamilyAsync();
        var other = await f.StartThreadAsync(fam.Jeff, fam.G, "Other");
        var w = await RoomWriteAsync(fam, "a.txt", "w");
        var x = await RoomWriteAsync(fam, "b.txt", "x", speaker: fam.Amanda, thread: other);

        // X's turn starts again after the undo was asked for, but before it holds the workspace.
        var answers = await f.WhileTheyWaitAsync(CheckpointTestData.RoomKey(fam.G),
            () => f.TurnInAsync(other, x, TurnStatus.Started),
            () => f.UndoAsync(fam.Jeff, fam.GThread, w));

        answers.ShouldHaveSingleItem().Status.ShouldBe(409);
        Sandbox.Restores.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_running_turn_that_only_changed_files_before_the_target_still_blocks()
    {
        // Its next command would land on the restored files mid-turn, and the restore would kill a running one.
        var fam = await f.CheckpointFamilyAsync();
        var a = await RoomWriteAsync(fam, "a.txt", "a");
        var x = await RoomWriteAsync(fam, "x.txt", "x");
        await f.TurnInAsync(fam.GThread, a, TurnStatus.Started);

        (await f.UndoAsync(fam.Jeff, fam.GThread, x)).Status.ShouldBe(409);
        Sandbox.Restores.ShouldBeEmpty();
    }

    [Fact]
    public async Task two_undos_at_once_restore_once()
    {
        var fam = await f.CheckpointFamilyAsync();
        var w = await RoomWriteAsync(fam, "a.txt", "w");

        var answers = await f.WhileTheyWaitAsync(CheckpointTestData.RoomKey(fam.G), () => Task.CompletedTask,
            () => f.UndoAsync(fam.Jeff, fam.GThread, w),
            () => f.UndoAsync(fam.Jeff, fam.GThread, w));

        answers.Select(a => a.Status).Order().ShouldBe([204, 404]);
        Sandbox.Restores.Count.ShouldBe(1);
    }

    [Fact]
    public async Task someone_who_leaves_the_room_while_waiting_is_not_let_through()
    {
        var fam = await f.CheckpointFamilyAsync();
        var amandas = await RoomWriteAsync(fam, "a.txt", "a", speaker: fam.Amanda);

        var answers = await f.WhileTheyWaitAsync(CheckpointTestData.RoomKey(fam.G),
            () => f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); }),
            () => f.UndoAsync(fam.Amanda, fam.GThread, amandas));

        answers.ShouldHaveSingleItem().Status.ShouldBe(404);
        Sandbox.Restores.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_checkpoint_made_after_a_failed_first_call_is_no_undo_point()
    {
        // The first call's answer never came back, so its change may have been made with no checkpoint; one the sandbox
        // makes on the turn's next call comes after that change.
        var fam = await f.CheckpointFamilyAsync();
        var turn = Guid.NewGuid();
        Sandbox.Down = true;
        (await f.CallAsync(fam.GThread, fam.Jeff, Both(fam), turn, "write_file", """{"path":"a.txt","content":"1"}""")).Outcome.ShouldBe(ToolOutcome.Failed);
        Sandbox.Down = false;
        await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "a.txt", "2", turn, "c2");

        Sandbox.Checkpoints[CheckpointTestData.RoomKey(fam.G)].ShouldContainKey(CheckpointId.ForTurn(turn));   // control: one was made
        (await f.CheckpointAsync(turn))!.UndoPoint.ShouldBe(UndoPoint.None);
        (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.ShouldHaveSingleItem().CanUndo.ShouldBeFalse();
    }

    [Fact]
    public async Task undoing_never_shrinks_the_workspace_taint()
    {
        var fam = await f.CheckpointFamilyAsync();
        var turn = Guid.NewGuid();
        await using (var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new WorkspaceTaint { Id = CheckpointTestData.RoomKey(fam.G), Tags = ["work"] });
            await session.SaveChangesAsync();
        }
        await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "a.txt", "w", turn);

        (await f.UndoAsync(fam.Jeff, fam.GThread, turn)).Status.ShouldBe(204);

        await using var q = f.Query();
        var taint = (await q.LoadAsync<WorkspaceTaint>(CheckpointTestData.RoomKey(fam.G)))!;
        taint.Tags.ShouldBe(["work"]);
    }
}
