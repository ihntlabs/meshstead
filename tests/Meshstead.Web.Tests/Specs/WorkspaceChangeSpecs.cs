using System.Text.Json;
using System.Text.Json.Serialization;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Lifecycle;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// What a turn changed, measured: the workspace's manifest as the turn's first changing call found it, kept as a transient
/// baseline, against the one after its last. The rules run through the real tool message, the real undo and delete endpoints
/// and the real store with <see cref="FakeSandbox"/> as the sandbox: the baseline is captured before the first change and
/// commits with the checkpoint or not at all; a missing manifest never blocks the change; the settle stores the exact diff
/// and drops the baseline in the same save; an undo, an erase, or the room going takes the baselines with it; the hourly
/// sweep deletes only what is past seven days; and a settle that loses a race asks the sandbox again before it measures.
/// The card's names and counts are the stored diff, for a turn with an undo point and for one without.
/// </summary>
[BobcatFeature("What a turn changed")]
public class WorkspaceChangeSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private Family _people = null!;
    private Guid _org;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private Guid _turn = Guid.NewGuid();
    private Guid? _wholeTurn;
    private bool _baselineWasThereAtTheWrite;
    private ToolExecuted? _racingCall;

    private Guid TheTurn => _wholeTurn ?? _turn;

    // ------------------------------------------------------------- The baseline at the first change

    /// <summary>
    /// The turn's before-state is asked of the sandbox and kept before the first changing call reaches it: when the write
    /// lands, the baseline is already there, and it holds the workspace as it was — without the file the call is about to write.
    /// </summary>
    [BobcatSpec]
    public async Task the_first_change_keeps_the_workspace_as_it_was_before_it_reaches_the_sandbox()
    {
        // Given a family room whose workspace the agent can change
        await AFamilyRoom();

        // When Jeff's turn writes notes.txt
        await TheTurnWrites("notes.txt", "one");

        // Then the baseline was already there when the write reached the sandbox
        Claim(_baselineWasThereAtTheWrite, "the baseline was not written before the sandbox was asked to change the file");
        // And the baseline holds the workspace as it was: no notes.txt in it
        var baseline = await TheBaselineOf(TheTurn);
        Claim(baseline is not null, "the turn has no baseline");
        if (baseline is not null)
        {
            ClaimEqual("the baseline's manifest has notes.txt", baseline.Manifest().Entries.Any(e => e.Path == "notes.txt"), false);
            ClaimEqual("the sandbox was asked for the manifest", F.Sandbox.ManifestsTaken.Contains(CheckpointTestData.RoomKey(_people.G)), true);
        }
    }

    /// <summary>
    /// The checkpoint and its baseline are one commit: a fault while it is written blocks the change, and leaves neither a
    /// checkpoint record with a call left running in it nor a baseline that outlives the change that was not made.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | whichRowFails |
        | the checkpoint |
        | the baseline  |
        """)]
    public async Task the_checkpoint_and_its_baseline_commit_together_or_not_at_all(string whichRowFails)
    {
        // Given a family room whose workspace the agent can change
        await AFamilyRoom();
        // And a commit that fails on the record the row names (an insert fault, not a lost race: the change must not retry)
        if (whichRowFails == "the checkpoint") F.CommitFailure.ArmInsert(d => d is WorkspaceCheckpoint);
        else F.CommitFailure.ArmInsert(d => d is TurnBaseline);

        // When Jeff's turn writes notes.txt
        await TheTurnWrites("notes.txt", "one");

        // Then the change was refused: nothing reached the sandbox
        TheCallAnswers(ToolOutcome.Failed, Workspaces.CheckpointRecordFailedText);
        ThenNone("sandbox writes", F.Sandbox.Files.Select(kv => kv.Key));
        // And no checkpoint record is left with a call running in it, and no baseline is left at all
        Claim(await TheCheckpointOf(TheTurn) is null, "a checkpoint record leaked");
        Claim(await TheBaselineOf(TheTurn) is null, "a baseline leaked");
    }

    /// <summary>A turn that only reads keeps no baseline: the manifest is asked only of a turn that changes the workspace.</summary>
    [BobcatSpec]
    public async Task a_turn_that_only_reads_keeps_no_baseline()
    {
        // Given a family room whose workspace holds a file
        await AFamilyRoom();
        F.Sandbox.Files[CheckpointTestData.RoomKey(_people.G)] = new() { ["a.txt"] = "hello" };

        // When Jeff's turn reads it
        await WhenReceived(ToolCall("c1", "read_file", """{"path":"a.txt"}"""));

        // Then the turn has no checkpoint record and no baseline
        Claim(await TheCheckpointOf(TheTurn) is null, "a checkpoint record exists for a turn that only read");
        Claim(await TheBaselineOf(TheTurn) is null, "a baseline exists for a turn that only read");
    }

    /// <summary>
    /// A manifest the diff could not trust — none at all (a sandbox from before the route), one the sandbox could not take, or
    /// one over its caps — never blocks the change: the turn is made and left unmeasured, saying only that commands ran, with
    /// the undo it earned.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | manifest     |
        | none         |
        | unavailable  |
        | over the cap |
        """)]
    public async Task a_turn_without_a_usable_manifest_is_still_made_and_left_unmeasured(string manifest)
    {
        // Given a family room whose agent can change the workspace
        await AFamilyRoom();
        // And a sandbox whose manifest answers the row's way and whose fingerprints fail with it (a sandbox that cannot
        // answer, answers neither)
        F.Sandbox.FingerprintsFail = true;
        if (manifest == "none") F.Sandbox.ManifestsNone = true;
        if (manifest == "unavailable") F.Sandbox.ManifestsFail = true;
        if (manifest == "over the cap") F.Sandbox.Manifests[CheckpointTestData.RoomKey(_people.G)] = new WorkspaceManifest([], TooMany: true);

        // When Jeff's whole turn writes notes.txt and ends
        await TheTurnWritesThroughAWholeTurn("notes.txt", "one");

        // Then the change was made and the turn is unmeasured
        var record = await TheCheckpointOf(TheTurn);
        ClaimEqual("the change was made", F.Sandbox.Files.GetValueOrDefault(CheckpointTestData.RoomKey(_people.G))?.ContainsKey("notes.txt"), true);
        Claim(record is not null, "no checkpoint record for the changing turn");
        if (record is not null) ClaimEqual("measured", record.Changes, FileChanges.Unmeasured);
        // And no baseline is kept
        Claim(await TheBaselineOf(TheTurn) is null, "a baseline leaked for an unmeasured turn");
        // And the card says only that commands ran, still undoable
        await TheCardIsRead();
        TheCardSays(ranCommands: true, changeCount: 0, changes: "", canUndo: true);
    }

    // ------------------------------------------------------------- The settle

    /// <summary>
    /// When the turn ends, its measurement is the diff of the two manifests: the files it added, with their sizes, stored on
    /// the record; the baseline that held the "before" is deleted in the same save. The card names them and counts them.
    /// </summary>
    [BobcatSpec]
    public async Task a_settled_turn_keeps_its_exact_changes_and_drops_its_baseline()
    {
        // Given a family room whose agent can change the workspace
        await AFamilyRoom();

        // When Jeff's whole turn writes two files and ends
        await TheTurnWritesTwoFilesThroughAWholeTurn();

        // Then the record holds the exact diff
        var record = await TheCheckpointOf(TheTurn);
        Claim(record is not null, "no checkpoint record");
        if (record is not null)
        {
            ClaimEqual("measured", record.Changes, FileChanges.Changed);
            var changes = record.TurnChanges;
            Claim(changes is not null, "the record holds no diff");
            if (changes is not null)
                ThenExactly("the added files", changes.Added.Select(c => $"{c.Path} {c.Size}"),
                    "notes.txt 3", "src/todo.txt 5");
        }
        // And the baseline is gone with the measurement
        Claim(await TheBaselineOf(TheTurn) is null, "the baseline outlived its measurement");
        // And the card says what changed, and how many
        await TheCardIsRead();
        TheCardSays(ranCommands: false, changeCount: 2, changes: "notes.txt:Added, src/todo.txt:Added", canUndo: true);
    }

    /// <summary>
    /// A turn whose calls changed nothing measures as unchanged: the diff is stored empty, the record is in no one's way, and
    /// it gets no card.
    /// </summary>
    [BobcatSpec]
    public async Task a_turn_that_changed_nothing_is_unchanged_with_an_empty_diff()
    {
        // Given a family room whose agent can change the workspace
        await AFamilyRoom();
        F.Sandbox.Files[CheckpointTestData.RoomKey(_people.G)] = new() { ["a.txt"] = "hello" };

        // When Jeff's whole turn runs a command that changes nothing
        await TheTurnRunsThroughAWholeTurn("ls");

        // Then the record reads unchanged, with a diff that is empty but present
        var record = await TheCheckpointOf(TheTurn);
        Claim(record is not null, "no checkpoint record");
        if (record is not null)
        {
            ClaimEqual("measured", record.Changes, FileChanges.Unchanged);
            Claim(record.TurnChanges is not null, "no diff stored");
            if (record.TurnChanges is not null) ClaimEqual("the diff is empty", record.TurnChanges.Total, 0);
        }
        // And the baseline is gone, and the turn gets no card
        Claim(await TheBaselineOf(TheTurn) is null, "the baseline outlived its measurement");
        await TheCardIsRead();
        TheCardIsNotListed();
    }

    /// <summary>
    /// Measuring does not trust a stale answer: when the settle's after-manifest races a same-turn call that writes after it,
    /// the settle loses its save, asks the sandbox again, and measures what is there then — both files, not the first
    /// manifest's one. (The settle runs against the real store, as in FileChangeTests' race rows: the deterministic interleave
    /// is driven from the manifest hook, inside the measurement.)
    /// </summary>
    [BobcatSpec]
    public async Task a_settle_that_loses_a_race_asks_again_and_measures_what_is_there_then()
    {
        // Given a family room whose agent can change the workspace
        await AFamilyRoom();
        // And Jeff's turn wrote notes.txt, unsettled
        await TheTurnWrites("notes.txt", "one");
        var key = CheckpointTestData.RoomKey(_people.G);
        ClaimEqual("before-manifests taken", F.Sandbox.ManifestsTaken.Count(m => m == key), 1);
        // And the turn's next write lands right after the settle takes its after-manifest
        var once = true;
        F.Sandbox.AfterManifest = async workspace =>
        {
            if (!once) return;
            once = false;
            _racingCall = await F.CallAsync(_people.GThread, _people.Jeff, [_people.Jeff, _people.Amanda], _turn, "write_file",
                JsonSerializer.Serialize(new { path = "src/todo.txt", content = "two!!" }), "c2");
        };

        // When the turn's end is settled
        await TheTurnsEndIsSettled();

        // Then the racing write was made
        Claim(_racingCall is not null && _racingCall.Outcome == ToolOutcome.Succeeded, "the racing same-turn write did not run");
        // And the measurement holds both files: the settle asked again rather than reusing the manifest it took before the race
        var record = await TheCheckpointOf(TheTurn);
        Claim(record?.TurnChanges is not null, "no diff stored");
        if (record?.TurnChanges is { } changes)
            ThenExactly("the added files", changes.Added.Select(c => c.Path), "notes.txt", "src/todo.txt");
        ClaimEqual("manifests taken", F.Sandbox.ManifestsTaken.Count(m => m == key), 3);
        Claim(await TheBaselineOf(TheTurn) is null, "the baseline outlived its measurement");
    }

    /// <summary>A settle asked again after the measurement finds nothing to redo and resurrects nothing.</summary>
    [BobcatSpec]
    public async Task a_second_settle_after_the_measurement_changes_nothing()
    {
        // Given a family room whose agent can change the workspace, and a settled turn
        await AFamilyRoom();
        await TheTurnWritesThroughAWholeTurn("notes.txt", "one");

        // When the turn's end is settled again
        await WhenReceived(new SettleCheckpoint(_people.GThread, TheTurn));

        // Then nothing moved: the record is as measured, and no baseline is back
        var record = await TheCheckpointOf(TheTurn);
        Claim(record is not null && record.Changes == FileChanges.Changed && record.TurnChanges?.AddedTotal == 1, "the measurement moved");
        Claim(await TheBaselineOf(TheTurn) is null, "a baseline is back");
    }

    // ------------------------------------------------------------- The undo and the sweep

    /// <summary>
    /// An undo before the turns settle takes the baselines with it, in the undo's own transaction: neither the undone turn's
    /// nor the later turns' way of being measured outlives the undo.
    /// </summary>
    [BobcatSpec]
    public async Task an_undo_before_the_settle_takes_the_baselines_with_it()
    {
        // Given a family room whose agent can change the workspace
        await AFamilyRoom();
        // And Jeff's turn wrote notes.txt, unsettled, and Amanda's later turn wrote todo.txt, unsettled
        var w = TheTurn;
        await TheTurnWrites("notes.txt", "one");
        var x = Guid.NewGuid();
        await AnotherTurnWrites(x, _people.Amanda, "todo.txt", "two");

        // When Jeff undoes his turn
        await WhenRequested("Jeff undoes his turn", _people.Jeff,
            s => s.Post.Url($"/api/threads/{_people.GThread}/checkpoints/{w}/undo"), answers: 204);

        // Then both turns are undone and neither keeps a baseline
        Claim((await TheCheckpointOf(w))?.UndoneAt is not null, "the undone turn is not stamped");
        ClaimEqual("the later turn is stamped with the undo", (await TheCheckpointOf(x))?.UndoneWith, CheckpointId.ForTurn(w));
        Claim(await TheBaselineOf(w) is null, "the undone turn kept its baseline");
        Claim(await TheBaselineOf(x) is null, "the later turn kept its baseline");
    }

    /// <summary>A late settle of an undone turn measures nothing and resurrects nothing.</summary>
    [BobcatSpec]
    public async Task a_late_settle_of_an_undone_turn_measures_nothing()
    {
        // Given a family room whose agent can change the workspace, and an undone unsettled turn
        await AFamilyRoom();
        await TheTurnWrites("notes.txt", "one");
        await WhenRequested("Jeff undoes his turn", _people.Jeff,
            s => s.Post.Url($"/api/threads/{_people.GThread}/checkpoints/{TheTurn}/undo"), answers: 204);

        // When the turn's end is settled
        await WhenReceived(new SettleCheckpoint(_people.GThread, TheTurn));

        // Then the turn is as the undo left it: unmeasured, undone, with no diff and no baseline
        var record = await TheCheckpointOf(TheTurn);
        Claim(record is { Changes: FileChanges.Unmeasured, UndoneAt: not null, TurnChanges: null }, "the late settle measured the undone turn");
        Claim(await TheBaselineOf(TheTurn) is null, "a baseline is back");
    }

    /// <summary>
    /// The hourly sweep deletes a baseline only once it is seven days old: an early or duplicate delivery deletes nothing that
    /// should stay, and an expired one is gone.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | age         | sweeps | kept  |
        | an hour old | 1      | true  |
        | eight days  | 1      | false |
        | an hour old | 3      | true  |
        | eight days  | 2      | false |
        """)]
    public async Task the_hourly_sweep_deletes_only_baselines_past_their_seven_days(string age, int sweeps, bool kept)
    {
        // Given a family room whose agent can change the workspace, with a baseline of the row's age
        await AFamilyRoom();
        var created = F.Clock.GetUtcNow() - (age == "eight days" ? TimeSpan.FromDays(8) : TimeSpan.FromHours(1));
        await StoreBaselineAsync(Guid.NewGuid(), created);

        // When the sweep runs as many times as the row says
        for (var i = 0; i < sweeps; i++)
            await WhenReceived(new SweepExpiredTurnBaselines(F.Clock.GetUtcNow()));

        // Then the baseline is kept or gone as the row says
        ClaimEqual("baselines kept", (await AllBaselinesAsync()).Count, kept ? 1 : 0);
    }

    // ------------------------------------------------------------- The erase

    /// <summary>Closing a chat erases its turns' baselines with their checkpoint records: nothing of the way they would have been measured outlives the chat.</summary>
    [BobcatSpec]
    public async Task closing_a_chat_takes_its_unsettled_baselines_with_it()
    {
        // Given a family room whose agent can change the workspace, and an unsettled turn with a baseline
        await AFamilyRoom();
        await TheTurnWrites("notes.txt", "one");
        Claim(await TheBaselineOf(TheTurn) is not null, "the turn has no baseline");

        // When Jeff closes the chat
        await WhenRequested("Jeff closes the chat", _people.Jeff, s => s.Delete.Url($"/api/threads/{_people.GThread}"), answers: 202);

        // Then neither checkpoint records nor baselines are left
        Claim((await AllCheckpointsAsync()).Count == 0, "checkpoint records outlived the chat");
        Claim((await AllBaselinesAsync()).Count == 0, "baselines outlived the chat");
    }

    /// <summary>
    /// Deleting a room takes the baselines of every checkpoint of its workspace, the other chats' included: even one whose
    /// chat's erase never finished, which no chat's erase will reach.
    /// </summary>
    [BobcatSpec]
    public async Task deleting_a_room_takes_its_workspace_baselines_with_it()
    {
        // Given a family room whose agent can change the workspace, and an unsettled turn with a baseline
        await AFamilyRoom();
        await TheTurnWrites("notes.txt", "one");
        Claim(await TheBaselineOf(TheTurn) is not null, "the turn has no baseline");
        // And a checkpoint record of a chat whose erase never finished, with a baseline, in the room's workspace
        await APhantomCheckpointWithABaselineAsync();

        // When Jeff deletes the room
        await WhenRequested("Jeff deletes the room", _people.Jeff, s => s.Delete.Url($"/api/rooms/{_people.G}"), answers: 202);

        // Then no baselines are left anywhere
        Claim((await AllBaselinesAsync()).Count == 0, "baselines outlived the room");
    }

    /// <summary>
    /// Clearing a private chat's workspace takes the baselines of every checkpoint that workspace ever had — even one whose
    /// chat is not the one being closed, which the close's own erase will not reach.
    /// </summary>
    [BobcatSpec]
    public async Task clearing_a_private_chats_workspace_takes_its_baselines_with_it()
    {
        // Given a family with a private chat, and an unsettled turn of it with a baseline in the person's workspace
        await AFamilyRoom();
        await WhenReceived(ToolCall(_people.PJThread, TheTurn, "c1", "write_file",
            JsonSerializer.Serialize(new { path = "notes.txt", content = "one" }), _people.Jeff, [_people.Jeff]));
        var record = await TheCheckpointOf(TheTurn);
        Claim(record is not null && record.Workspace == CheckpointTestData.PersonKey(_people.Jeff), "the turn did not change the person's workspace");
        Claim(await TheBaselineOf(TheTurn) is not null, "the turn has no baseline");
        // And a checkpoint record of another chat of the same workspace, with a baseline
        await APhantomCheckpointWithABaselineAsync(CheckpointTestData.PersonKey(_people.Jeff));

        // When Jeff closes the chat and clears the workspace
        await WhenRequested("Jeff closes the chat and clears the workspace", _people.Jeff,
            s => s.Delete.Url($"/api/threads/{_people.PJThread}?clearWorkspace=true"), answers: 202);

        // Then the workspace's baselines are gone with its checkpoint records
        Claim((await AllBaselinesAsync()).Count == 0, "baselines outlived the workspace");
    }

    // ------------------------------------------------------------- The race the delete must not lose

    /// <summary>
    /// The erase reads which baselines to delete from the rows it deletes: a change that passed its thread check before the
    /// close, and commits its checkpoint and baseline while the erase waits at its commit, is taken with it — not left
    /// holding filenames after its record is gone.
    /// </summary>
    [BobcatSpec]
    public async Task erasing_a_chat_takes_a_baseline_that_commits_while_the_erase_waits()
    {
        // Given a family room whose agent can change the workspace, and an unsettled turn with a baseline
        await AFamilyRoom();
        await TheTurnWrites("notes.txt", "one");

        // When the chat is closed, and an in-flight change of it commits its checkpoint and baseline while the erase waits
        await TheChatIsClosedWhileALateChangeCommits();

        // Then the late checkpoint record and its baseline are gone with the erase
        await EventuallyNothingWorkspaceAsync();
        Claim(await TheBaselineOf(_lateTurn) is null, "the late turn's baseline outlived its record");
    }

    /// <summary>The late sweep reads the baselines from the rows it deletes: a change committing while it waits is swept too.</summary>
    [BobcatSpec]
    public async Task the_late_sweep_takes_a_baseline_that_commits_while_the_sweep_waits()
    {
        // Given a family room whose agent can change the workspace, and an unsettled turn with a baseline
        await AFamilyRoom();
        await TheTurnWrites("notes.txt", "one");

        // When the chat's sweep runs, and an in-flight change of the thread commits its checkpoint and baseline while it waits
        await TheSweepRunsWhileALateChangeCommits();

        // Then the late checkpoint record and its baseline are swept too
        await EventuallyNothingWorkspaceAsync();
        Claim(await TheBaselineOf(_lateTurn) is null, "the late turn's baseline outlived its record");
    }

    /// <summary>The room's erase reads the baselines from the rows it deletes: a change committing while it waits is taken too.</summary>
    [BobcatSpec]
    public async Task deleting_a_room_takes_a_baseline_that_commits_while_the_room_erase_waits()
    {
        // Given a family room whose agent can change the workspace, and an unsettled turn with a baseline
        await AFamilyRoom();
        await TheTurnWrites("notes.txt", "one");

        // When the room is deleted, and an in-flight change of its workspace commits its checkpoint and baseline while the erase waits
        await TheRoomIsDeletedWhileALateChangeCommits();

        // Then the late checkpoint record and its baseline are gone with the room
        await EventuallyNothingWorkspaceAsync();
        Claim(await TheBaselineOf(_lateTurn) is null, "the late turn's baseline outlived its record");
    }

    /// <summary>The clear reads the baselines from the rows it deletes: a change committing while it waits is taken too.</summary>
    [BobcatSpec]
    public async Task clearing_a_workspace_takes_a_baseline_that_commits_while_the_close_waits()
    {
        // Given a family with a private chat, and an unsettled turn of it with a baseline in the person's workspace
        await AFamilyRoom();
        await WhenReceived(ToolCall(_people.PJThread, TheTurn, "c1", "write_file",
            JsonSerializer.Serialize(new { path = "notes.txt", content = "one" }), _people.Jeff, [_people.Jeff]));
        Claim(await TheBaselineOf(TheTurn) is not null, "the turn has no baseline");

        // When the chat is closed with its workspace, and an in-flight change of the same workspace commits while the close waits
        await TheChatIsClearedWhileALateChangeCommits();

        // Then the late checkpoint record and its baseline are gone with the workspace
        await EventuallyNothingWorkspaceAsync();
        Claim(await TheBaselineOf(_lateTurn) is null, "the late turn's baseline outlived its record");
    }

    // ------------------------------------------------------------- The card

    /// <summary>
    /// The card carries the first five changes, added then modified then deleted, each by path, and the true count past them:
    /// a turn that wrote seven files names five and counts seven.
    /// </summary>
    [BobcatSpec]
    public async Task the_card_names_the_first_five_changes_and_counts_them_all()
    {
        // Given a family room whose agent can change the workspace
        await AFamilyRoom();

        // When Jeff's whole turn writes seven files and ends
        await TheTurnWritesSevenFilesThroughAWholeTurn();

        // Then the card names the first five, in the diff's order, and counts all seven
        await TheCardIsRead();
        TheCardSays(ranCommands: false, changeCount: 7,
            changes: "file0.txt:Added, file1.txt:Added, file2.txt:Added, file3.txt:Added, file4.txt:Added", canUndo: true);
    }

    /// <summary>
    /// A turn whose undo point could not be made still says what it changed: the manifest needs no undo point, so the card
    /// names the file — only the Undo button is absent (no undo offered, and no reason stopping anyone).
    /// </summary>
    [BobcatSpec]
    public async Task a_turn_with_no_undo_point_still_gets_its_changes_on_the_card()
    {
        // Given a family room whose agent can change the workspace, whose sandbox cannot keep undo points
        await AFamilyRoom();
        F.Sandbox.CheckpointsFail = true;

        // When Jeff's whole turn writes notes.txt and ends
        await TheTurnWritesThroughAWholeTurn("notes.txt", "one");

        // Then the card names the change, with no undo and nobody in the way
        var record = await TheCheckpointOf(TheTurn);
        ClaimEqual("measured", record?.Changes, FileChanges.Changed);
        await TheCardIsRead();
        TheCardSays(ranCommands: false, changeCount: 1, changes: "notes.txt:Added", canUndo: false);
        TheCardHasNoWhyNot();
    }

    // ------------------------------------------------------------- Steps

    [Given("a family room whose agent can change the workspace")]
    public async Task AFamilyRoom()
    {
        _people = await F.CheckpointFamilyAsync();
        await using var q = F.Query();
        _org = (await q.LoadAsync<Person>(_people.Jeff)).ShouldNotBeNull().OrgId;
        F.Model.Reply = _ => "done";
        // The write hook watches for the baseline at the moment a write reaches the sandbox.
        F.Sandbox.OnWrite = (_, _) =>
        {
            using var q2 = F.Query();
            _baselineWasThereAtTheWrite = q2.LoadAsync<TurnBaseline>(TheTurn).GetAwaiter().GetResult() is not null;
            return Task.CompletedTask;
        };
    }

    [When("Jeff's turn writes {path}: {text}")]
    public Task TheTurnWrites(string path, string text) =>
        WhenReceived(ToolCall("c1", "write_file", JsonSerializer.Serialize(new { path, content = text })));

    /// <summary>As <see cref="TheTurnWrites"/>, for a turn of its own, speaking to the room.</summary>
    private Task AnotherTurnWrites(Guid turn, Guid speaker, string path, string text) =>
        WhenReceived(ToolCall(_people.GThread, turn, "c1", "write_file", JsonSerializer.Serialize(new { path, content = text }), speaker, [_people.Jeff, _people.Amanda]));

    [When("Jeff's whole turn writes {path}: {text} and ends")]
    public async Task TheTurnWritesThroughAWholeTurn(string path, string text)
    {
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "write_file", JsonSerializer.Serialize(new { path, content = text }))]));
        await TheWholeTurnEnds("write it");
    }

    [When("Jeff's whole turn writes two files and ends")]
    public async Task TheTurnWritesTwoFilesThroughAWholeTurn()
    {
        F.Model.Script(new FakeStep(Calls: [
            new FakeCall("c1", "write_file", JsonSerializer.Serialize(new { path = "notes.txt", content = "one" })),
            new FakeCall("c2", "write_file", JsonSerializer.Serialize(new { path = "src/todo.txt", content = "two!!" })),
        ]));
        await TheWholeTurnEnds("write them");
    }

    [When("Jeff's whole turn writes seven files and ends")]
    public async Task TheTurnWritesSevenFilesThroughAWholeTurn()
    {
        F.Model.Script(new FakeStep(Calls: [.. Enumerable.Range(0, 7)
            .Select(i => new FakeCall($"c{i + 1}", "write_file", JsonSerializer.Serialize(new { path = $"file{i}.txt", content = $"text{i}" }))) ]));
        await TheWholeTurnEnds("write them all");
    }

    [When("Jeff's whole turn runs a command that changes nothing")]
    public async Task TheTurnRunsThroughAWholeTurn(string command)
    {
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", JsonSerializer.Serialize(new { command }))]));
        await TheWholeTurnEnds("list it");
    }

    /// <summary>The settle against the real store, raced from the manifest hook: the interleave is deterministic this way.</summary>
    [When("the turn's end is settled")]
    public async Task TheTurnsEndIsSettled()
    {
        await using var scope = F.Host.Services.CreateAsyncScope();
        var checkpoints = scope.ServiceProvider.GetRequiredService<CheckpointStore>();
        var settled = await checkpoints.SettleAsync(TheTurn, CancellationToken.None).WaitAsync(TurnTestData.TrackingTimeout);
        Claim(settled is not null, "the settle did not measure the turn");
    }

    /// <summary>The scripted turn runs to its end through the real chat endpoint; the spec then speaks of the turn the chat opened.</summary>
    private async Task TheWholeTurnEnds(string text)
    {
        await WhenRequested("Jeff asks in the room chat", _people.Jeff,
            s => s.Post.Json(new { text = $"@jules {text}" }).ToUrl($"/api/threads/{_people.GThread}/messages"), answers: 202);
        _wholeTurn = (await F.ThreadEventsAsync(_people.GThread)).OfType<TurnCompleted>().ShouldHaveSingleItem().TurnId;
    }

    [Then("the call answers {outcome}: {content}")]
    public void TheCallAnswers(ToolOutcome outcome, string content) =>
        ThenExactly("tool answers", LastAct.Session!.Sent.AllMessages().Concat(LastAct.Session.NoRoutes.AllMessages())
            .OfType<ToolExecuted>().Distinct().Select(a => $"{a.Outcome}: {a.Content}"), $"{outcome}: {content}");

    [When("Jeff reads the card")]
    public async Task TheCardIsRead() =>
        await WhenRequested("the card is read", _people.Jeff, s => s.Get.Url($"/api/threads/{_people.GThread}/checkpoints"), answers: 200);

    [When("the chat is closed while an in-flight change of it commits")]
    public async Task TheChatIsClosedWhileALateChangeCommits()
    {
        // The racing change passed its thread check first, then waits at the workspace's checkpoint lock; the erase is held
        // at its commit; the lock lets go, and the change's checkpoint and baseline commit inside the held window.
        await AChangeCommitsInsideTheDeletionAsync(CheckpointTestData.RoomKey(_people.G), _people.GThread, () =>
            F.CommitFailure.HoldNextCommit(u => u.UpdatesFor<ThreadDeletion>().Any()),
            async () => (await F.Host.Scenario(s => { s.AsPerson(_people.Jeff); s.Delete.Url($"/api/threads/{_people.GThread}"); s.IgnoreStatusCode(); }))
                .Context.Response.StatusCode);
    }

    [When("the late sweep runs while an in-flight change of the thread commits")]
    public async Task TheSweepRunsWhileALateChangeCommits()
    {
        // The erase is not sent here; the sweep sent for the chat meets the in-flight change.
        await AChangeCommitsInsideTheDeletionAsync(CheckpointTestData.RoomKey(_people.G), _people.GThread, () =>
            F.CommitFailure.HoldNextCommit(u => u.OperationsFor<ChatArtifact>().Any()),
            async () =>
            {
                await PublishRawSweepAsync();
                return 0;
            });
    }

    [When("the room is deleted while an in-flight change of its workspace commits")]
    public async Task TheRoomIsDeletedWhileALateChangeCommits()
    {
        await AChangeCommitsInsideTheDeletionAsync(CheckpointTestData.RoomKey(_people.G), _people.GThread, () =>
            F.CommitFailure.HoldNextCommit(u => u.UpdatesFor<RoomDeletion>().Any()),
            async () => (await F.Host.Scenario(s => { s.AsPerson(_people.Jeff); s.Delete.Url($"/api/rooms/{_people.G}"); s.IgnoreStatusCode(); }))
                .Context.Response.StatusCode);
    }

    [When("the chat is closed with its workspace while an in-flight change of the same workspace commits")]
    public async Task TheChatIsClearedWhileALateChangeCommits()
    {
        // Another chat of the same private workspace is open; its in-flight change is the racing one.
        var second = await F.StartThreadAsync(_people.Jeff, _people.PJ, "Second");
        await AChangeCommitsInsideTheDeletionAsync(CheckpointTestData.PersonKey(_people.Jeff), second, () =>
            F.CommitFailure.HoldNextCommit(u => u.UpdatesFor<ThreadDeletion>().Any() && u.DeletionsFor<WorkspaceTaint>().Any()),
            async () => (await F.Host.Scenario(s => { s.AsPerson(_people.Jeff); s.Delete.Url($"/api/threads/{_people.PJThread}?clearWorkspace=true"); s.IgnoreStatusCode(); }))
                .Context.Response.StatusCode,
            audience: [_people.Jeff]);
    }

    /// <summary>The card's headline facts: whether it says "ran commands", the count, the changes as "path:Kind", and whether Undo is offered.</summary>
    [Then("the card says ran commands: {ranCommands}, count: {changeCount}, changes: {changes}, can undo: {canUndo}")]
    public void TheCardSays(bool ranCommands, int changeCount, string changes, bool canUndo)
    {
        var card = TheCard();
        ClaimEqual("the card says commands ran", !card.ChangedFiles, ranCommands);
        ClaimEqual("the change count", card.ChangeCount, changeCount);
        ThenExactly("the changes", card.Changes.Select(c => $"{c.Path}:{c.Kind}"),
            changes.Length == 0 ? [] : changes.Split(", "));
        ClaimEqual("undo offered", card.CanUndo, canUndo);
    }

    [Then("the turn is not on the card")]
    public void TheCardIsNotListed() => ThenNone("cards", TheCards().Select(c => c.TurnId.ToString()));

    [Then("nothing stops anyone undoing it")]
    public void TheCardHasNoWhyNot() => Claim(TheCard().WhyNot is null, "the card says why not, but the turn has no undo point");

    // ------------------------------------------------------------- Mechanics

    /// <summary>Jeff's turn, one call of it, as the agent module sends it.</summary>
    private ExecuteTool ToolCall(string callId, string tool, string args) =>
        ToolCall(_people.GThread, _turn, callId, tool, args, _people.Jeff, [_people.Jeff, _people.Amanda]);

    private ExecuteTool ToolCall(Guid thread, Guid turn, string callId, string tool, string args, Guid speaker, Guid[] audience) =>
        new(thread, turn, 1, new ToolCall(callId, tool, args),
            new TurnContextWire(_org, thread == _people.GThread ? _people.G : _people.PJ, thread, speaker, [.. audience], "jules", turn),
            F.Clock.GetUtcNow().AddMinutes(1));

    private async Task<WorkspaceCheckpoint?> TheCheckpointOf(Guid turn)
    {
        await using var q = F.Query();
        return await q.LoadAsync<WorkspaceCheckpoint>(CheckpointId.ForTurn(turn));
    }

    private async Task<List<WorkspaceCheckpoint>> AllCheckpointsAsync()
    {
        await using var q = F.Query();
        return [.. await q.Query<WorkspaceCheckpoint>().ToListAsync()];
    }

    private async Task<TurnBaseline?> TheBaselineOf(Guid turn)
    {
        await using var q = F.Query();
        return await q.LoadAsync<TurnBaseline>(turn);
    }

    private async Task<List<TurnBaseline>> AllBaselinesAsync()
    {
        await using var q = F.Query();
        return [.. await q.Query<TurnBaseline>().ToListAsync()];
    }

    private async Task StoreBaselineAsync(Guid turn, DateTimeOffset createdAt)
    {
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Store(TurnBaseline.For(turn, new WorkspaceManifest([], TooMany: false), createdAt));
        await session.SaveChangesAsync();
    }

    private Guid _lateTurn;

    /// <summary>
    /// Drives one deletion while an in-flight change of the same workspace commits inside its commit window. The workspace's
    /// checkpoint lock is held first, so the change — past its thread check, its taint written — waits at
    /// <see cref="CheckpointStore.NoteChangeAsync"/>'s lock; the deletion stages and is held at its commit; the lock lets go
    /// and the change's checkpoint and baseline commit before the delete executes. The old code read the baseline ids before
    /// this commit and retains the baseline; the fix reads them from the delete itself.
    /// </summary>
    private async Task AChangeCommitsInsideTheDeletionAsync(string workspace, Guid lateThread, Func<CommitHold> arm,
        Func<Task<int>> delete, string what = "the deletion", Guid[]? audience = null)
    {
        var locks = F.Host.Services.GetRequiredService<CheckpointLocks>();
        var held = await locks.EnterAsync(workspace, CancellationToken.None);
        try
        {
            // The change is published first and reaches the workspace's lock: its thread check has passed (nothing is
            // deleting yet), its taint is written, and it waits at NoteChangeAsync's lock.
            _lateTurn = Guid.NewGuid();
            await PublishRawAsync(ToolCall(lateThread, _lateTurn, "c1", "write_file",
                JsonSerializer.Serialize(new { path = "late.txt", content = "late" }), _people.Jeff, audience ?? [_people.Jeff, _people.Amanda]));
            await EventuallyAsync(async () => locks.Waiting(workspace) > 0, "the racing change to reach the lock");

            // Now the deletion: it stages, reads nothing of the waiting change, and is held at its commit.
            var hold = arm();
            var deleting = Task.Run(delete);
            await hold.Reached;
            await held.DisposeAsync();   // the window: the change's checkpoint and baseline commit while the delete waits
            await EventuallyAsync(async () => await TheBaselineOf(_lateTurn) is not null, "the racing change's baseline");
            hold.Release();
            var status = await deleting;
            if (status != 0) ClaimEqual(what, status, 202);
        }
        finally
        {
            await held.DisposeAsync();
        }
    }

    private async Task PublishRawSweepAsync()
    {
        await using var scope = F.Host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMessageBus>().PublishAsync(new SweepDeletedThread(_people.GThread, [], null));
    }

    private async Task PublishRawAsync(ExecuteTool tool)
    {
        await using var scope = F.Host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMessageBus>().PublishAsync(tool);
    }

    /// <summary>The deletion's commit and everything it sent have run: nothing of the workspace's checkpoints or baselines is left.</summary>
    private async Task EventuallyNothingWorkspaceAsync()
    {
        await EventuallyAsync(async () => (await AllBaselinesAsync()).Count == 0 && (await AllCheckpointsAsync()).Count == 0,
            "the checkpoint records and baselines to be gone");
    }

    private async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"Timed out waiting for {what}.{await DeadLettersAsync()}");
            await Task.Delay(25);
        }
    }

    /// <summary>What the error queue holds, for a timeout's message: which messages moved and the exception types.</summary>
    private async Task<string> DeadLettersAsync()
    {
        try
        {
            var admin = F.Host.GetRuntime().Storage.Admin;
            var errors = (await admin.AllIncomingAsync()).Where(e => e.Status is not (Wolverine.EnvelopeStatus.Handled or Wolverine.EnvelopeStatus.Scheduled)).ToList();
            return errors.Count == 0 ? "" : $" Unsettled envelopes: {string.Join("; ", errors.Select(e => $"{e.MessageType} {e.Status}"))}.";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// A checkpoint record whose chat's erase never finished (its thread is no thread that exists) and its baseline — what a
    /// workspace-level cleanup must reach, because no chat's erase will.
    /// </summary>
    private async Task APhantomCheckpointWithABaselineAsync(string? workspace = null)
    {
        var turn = Guid.NewGuid();
        var key = workspace ?? CheckpointTestData.RoomKey(_people.G);
        var now = F.Clock.GetUtcNow();
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Store(new WorkspaceCheckpoint
        {
            Id = CheckpointId.ForTurn(turn),
            OrgId = _org,
            Workspace = key,
            Scope = workspace is null ? $"room:{_people.G}" : $"person:{_people.Jeff}",
            ThreadId = Guid.NewGuid(),
            RoomId = _people.G,
            TurnId = turn,
            Speaker = _people.Jeff,
            Agent = "jules",
            CreatedAt = now,
            LastChangedAt = now,
            UndoPoint = UndoPoint.None,
            Changes = FileChanges.Unmeasured,
        });
        session.Store(TurnBaseline.For(turn, new WorkspaceManifest([], TooMany: false), now));
        await session.SaveChangesAsync();
    }

    private List<ShownCheckpoint> TheCards()
    {
        var body = (Answered ?? throw new ClaimFailedException("no card was read")).ReadAsTextAsync().GetAwaiter().GetResult();
        return JsonSerializer.Deserialize<List<ShownCheckpoint>>(body, Json)!;
    }

    private ShownCheckpoint TheCard() => TheCards().ShouldHaveSingleItem();
}
