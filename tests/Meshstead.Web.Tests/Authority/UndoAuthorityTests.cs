using Meshstead.Sandbox.Protocol;

namespace Meshstead.Web.Tests.Authority;

/// <summary>
/// The Authority suite for undo and redo, over HTTP. Jeff is the admin, Amanda a member, Gus a member who is not in the
/// family room. A person's own workspace answers only to them; a room's to the turn's asker or an admin in the room,
/// and an undo that would take someone else's later changes with it needs the admin. Each test is written to fail when
/// its rule is loosened, and checks that nothing was restored when the answer is no.
/// </summary>
[Collection("meshstead")]
public class UndoAuthorityTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private FakeSandbox Sandbox => f.Sandbox;

    private static Guid[] Both(Family fam) => [fam.Jeff, fam.Amanda];

    [Fact]
    public async Task amanda_cannot_see_or_undo_jeffs_private_checkpoint()
    {
        var fam = await f.CheckpointFamilyAsync();
        // In the family room's thread, but the turn speaks to Jeff alone: it changes Jeff's own workspace.
        var turn = await f.WriteAsync(fam.GThread, fam.Jeff, [fam.Jeff], "a.txt", "mine");
        (await f.CheckpointAsync(turn))!.Scope.ShouldBe($"person:{fam.Jeff}");

        var (status, listed) = await f.ListCheckpointsAsync(fam.Amanda, fam.GThread);
        status.ShouldBe(200);
        listed.ShouldBeEmpty();
        (await f.UndoAsync(fam.Amanda, fam.GThread, turn)).Status.ShouldBe(404);
        Sandbox.Restores.ShouldBeEmpty();

        // Control: Jeff sees it and may undo it; then Amanda may not redo it either.
        (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.ShouldHaveSingleItem().CanUndo.ShouldBeTrue();
        (await f.UndoAsync(fam.Jeff, fam.GThread, turn)).Status.ShouldBe(204);
        (await f.RedoAsync(fam.Amanda, fam.GThread, turn)).Status.ShouldBe(404);
        Sandbox.Restores.Count.ShouldBe(1);
    }

    [Fact]
    public async Task in_the_family_room_the_asker_undoes_and_another_member_gets_403()
    {
        var fam = await f.CheckpointFamilyAsync();
        var jeffs = await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "a.txt", "jeff");

        var shown = (await f.ListCheckpointsAsync(fam.Amanda, fam.GThread)).Checkpoints.ShouldHaveSingleItem();
        shown.CanUndo.ShouldBeFalse();
        shown.WhyNot.ShouldBeNull();
        // Not hers to undo, with nobody's later changes to name: decided by the store holding the workspace, with the shared refusal
        // bytes, the same as a Load's 403.
        var refused = await f.Host.Scenario(s => { s.AsPerson(fam.Amanda); s.Post.Url($"/api/threads/{fam.GThread}/checkpoints/{jeffs}/undo"); s.IgnoreStatusCode(); });
        refused.Context.Response.StatusCode.ShouldBe(403);
        (await refused.ReadAsTextAsync()).ShouldBe(ProblemBodies.Forbidden);
        Sandbox.Restores.ShouldBeEmpty();
        (await f.CheckpointAsync(jeffs))!.UndoneAt.ShouldBeNull();

        // Amanda's own turn is hers to undo.
        var amandas = await f.WriteAsync(fam.GThread, fam.Amanda, Both(fam), "b.txt", "amanda");
        (await f.UndoAsync(fam.Amanda, fam.GThread, amandas)).Status.ShouldBe(204);
        (await f.UndoAsync(fam.Jeff, fam.GThread, jeffs)).Status.ShouldBe(204);
    }

    [Fact]
    public async Task a_member_is_told_whose_later_turns_are_in_the_way()
    {
        var fam = await f.CheckpointFamilyAsync();
        var amandas = await f.WriteAsync(fam.GThread, fam.Amanda, Both(fam), "a.txt", "amanda");
        await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "b.txt", "jeff");
        const string why = "This would also undo changes Jeff asked for later. An admin in this room can undo it, or they can undo theirs first.";

        var shown = (await f.ListCheckpointsAsync(fam.Amanda, fam.GThread)).Checkpoints.Single(c => c.TurnId == amandas);
        shown.CanUndo.ShouldBeFalse();
        shown.WhyNot.ShouldBe(why);

        var (status, title) = await f.UndoAsync(fam.Amanda, fam.GThread, amandas);

        status.ShouldBe(403);
        title.ShouldBe(why);
        Sandbox.Restores.ShouldBeEmpty();
        Sandbox.Files[CheckpointTestData.RoomKey(fam.G)].Count.ShouldBe(2);
    }

    [Fact]
    public async Task several_people_in_the_way_are_named_with_and()
    {
        var fam = await f.CheckpointFamilyAsync();
        var cleo = (await f.AddPersonAsync(fam.Jeff, "Cleo")).PersonId;
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff, fam.Amanda, cleo }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); });
        Guid[] all = [fam.Jeff, fam.Amanda, cleo];
        var amandas = await f.WriteAsync(fam.GThread, fam.Amanda, all, "a.txt", "amanda");
        await f.WriteAsync(fam.GThread, fam.Jeff, all, "b.txt", "jeff");
        await f.WriteAsync(fam.GThread, cleo, all, "c.txt", "cleo");

        var (status, title) = await f.UndoAsync(fam.Amanda, fam.GThread, amandas);

        status.ShouldBe(403);
        title.ShouldBe("This would also undo changes Jeff and Cleo asked for later. An admin in this room can undo it, or they can undo theirs first.");
    }

    [Fact]
    public async Task an_admin_in_the_room_may_undo_past_anothers_turn()
    {
        var fam = await f.CheckpointFamilyAsync();
        var jeffs = await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "a.txt", "jeff");
        var amandas = await f.WriteAsync(fam.GThread, fam.Amanda, Both(fam), "b.txt", "amanda");

        (await f.UndoAsync(fam.Jeff, fam.GThread, jeffs)).Status.ShouldBe(204);

        Sandbox.Files[CheckpointTestData.RoomKey(fam.G)].ShouldBeEmpty();
        (await f.CheckpointAsync(amandas))!.UndoneWith.ShouldBe(CheckpointId.ForTurn(jeffs));
    }

    [Fact]
    public async Task only_the_person_who_undid_or_an_admin_may_redo()
    {
        var fam = await f.CheckpointFamilyAsync();
        var amandas = await f.WriteAsync(fam.GThread, fam.Amanda, Both(fam), "a.txt", "amanda");
        (await f.UndoAsync(fam.Jeff, fam.GThread, amandas)).Status.ShouldBe(204);

        // Amanda asked for the turn, but Jeff undid it.
        (await f.ListCheckpointsAsync(fam.Amanda, fam.GThread)).Checkpoints.ShouldHaveSingleItem().CanRedo.ShouldBeFalse();
        (await f.RedoAsync(fam.Amanda, fam.GThread, amandas)).Status.ShouldBe(403);
        Sandbox.Restores.Count.ShouldBe(1);

        (await f.RedoAsync(fam.Jeff, fam.GThread, amandas)).Status.ShouldBe(204);
        Sandbox.Files[CheckpointTestData.RoomKey(fam.G)]["a.txt"].ShouldBe("amanda");

        // And what Amanda undid herself, an admin in the room may redo too.
        (await f.UndoAsync(fam.Amanda, fam.GThread, amandas)).Status.ShouldBe(204);
        (await f.ListCheckpointsAsync(fam.Jeff, fam.GThread)).Checkpoints.ShouldHaveSingleItem().CanRedo.ShouldBeTrue();
        (await f.RedoAsync(fam.Jeff, fam.GThread, amandas)).Status.ShouldBe(204);
    }

    [Fact]
    public async Task a_later_change_from_a_room_the_viewer_has_left_is_counted_not_described()
    {
        var fam = await f.CheckpointFamilyAsync();
        var pa = await f.PrivateRoomAsync(fam.Amanda);
        var paThread = await f.StartThreadAsync(fam.Amanda, pa);
        var study = await f.CreateSharedRoomAsync(fam.Jeff, "Study", [fam.Jeff, fam.Amanda], ["jules"]);
        var studyThread = await f.StartThreadAsync(fam.Jeff, study);
        // Both of Amanda's turns speak to her alone: both change her own workspace.
        var w = await f.WriteAsync(paThread, fam.Amanda, [fam.Amanda], "a.txt", "w");
        var x = await f.WriteAsync(studyThread, fam.Amanda, [fam.Amanda], "b.txt", "x");
        // Control: while she is in the study, the later turn is named.
        (await f.ListCheckpointsAsync(fam.Amanda, paThread)).Checkpoints.ShouldHaveSingleItem().AlsoUndoes.Select(a => a.TurnId).ShouldBe([x]);

        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{study}/people"); s.StatusCodeShouldBe(204); });

        var (status, raw) = await f.ListCheckpointsRawAsync(fam.Amanda, paThread);
        status.ShouldBe(200);
        var shown = System.Text.Json.JsonSerializer.Deserialize<List<ShownCheckpoint>>(raw, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!
            .ShouldHaveSingleItem();
        shown.AlsoUndoes.ShouldBeEmpty();
        shown.OtherChanges.ShouldBe(1);
        // Nothing about the hidden turn is in the answer: not its id, and not its time.
        raw.ShouldNotContain(x.ToString());
        var at = System.Text.Json.JsonSerializer.Serialize((await f.CheckpointAsync(x))!.CreatedAt).Trim('"');
        raw.ShouldNotContain(at);
        // It is still taken with an undo: she may undo her own workspace.
        (await f.UndoAsync(fam.Amanda, paThread, w)).Status.ShouldBe(204);
        (await f.CheckpointAsync(x))!.UndoneWith.ShouldBe(CheckpointId.ForTurn(w));
    }

    [Fact]
    public async Task a_running_turn_the_viewer_cannot_see_is_not_named()
    {
        var fam = await f.CheckpointFamilyAsync();
        var pa = await f.PrivateRoomAsync(fam.Amanda);
        var paThread = await f.StartThreadAsync(fam.Amanda, pa);
        var study = await f.CreateSharedRoomAsync(fam.Jeff, "Study", [fam.Jeff, fam.Amanda], ["jules"]);
        var studyThread = await f.StartThreadAsync(fam.Jeff, study, "Deploy plan");
        // Two of Amanda's own turns, the later one in the study, still running.
        var w = await f.WriteAsync(paThread, fam.Amanda, [fam.Amanda], "a.txt", "w");
        var x = await f.WriteAsync(studyThread, fam.Amanda, [fam.Amanda], "b.txt", "x");
        await f.TurnInAsync(studyThread, x, Meshstead.Rooms.TurnStatus.Started);
        // Control: while she is in the study, it is named.
        (await f.UndoAsync(fam.Amanda, paThread, w)).ShouldBe((409, "Amanda's turn in \"Deploy plan\" is still running."));

        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff }).ToUrl($"/api/rooms/{study}/people"); s.StatusCodeShouldBe(204); });

        (await f.UndoAsync(fam.Amanda, paThread, w)).ShouldBe((409, "Something is still changing these files."));
        Sandbox.Restores.ShouldBeEmpty();
    }

    [Fact]
    public async Task no_reason_is_given_for_a_turn_that_has_no_undo_point()
    {
        var fam = await f.CheckpointFamilyAsync();
        Sandbox.CheckpointsFail = true;
        var amandas = await f.WriteAsync(fam.GThread, fam.Amanda, Both(fam), "a.txt", "amanda");
        Sandbox.CheckpointsFail = false;
        await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "b.txt", "jeff");

        var shown = (await f.ListCheckpointsAsync(fam.Amanda, fam.GThread)).Checkpoints.Single(c => c.TurnId == amandas);

        shown.CanUndo.ShouldBeFalse();
        // Jeff's later turn is not why: there is nothing to undo to, whoever asks.
        shown.WhyNot.ShouldBeNull();
    }

    [Fact]
    public async Task someone_outside_the_room_gets_404()
    {
        var fam = await f.CheckpointFamilyAsync();
        var jeffs = await f.WriteAsync(fam.GThread, fam.Jeff, Both(fam), "a.txt", "jeff");

        (await f.ListCheckpointsAsync(fam.Gus, fam.GThread)).Status.ShouldBe(404);
        (await f.UndoAsync(fam.Gus, fam.GThread, jeffs)).Status.ShouldBe(404);
        (await f.UndoAsync(fam.Amanda, fam.PJThread, jeffs)).Status.ShouldBe(404);
        Sandbox.Restores.ShouldBeEmpty();

        (await f.UndoAsync(fam.Jeff, fam.GThread, jeffs)).Status.ShouldBe(204);
        (await f.RedoAsync(fam.Gus, fam.GThread, jeffs)).Status.ShouldBe(404);
        Sandbox.Restores.Count.ShouldBe(1);
    }
}
