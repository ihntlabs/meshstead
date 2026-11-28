using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// The workspaces a chat's files live in, as the panel lists them: one entry per workspace the thread's turns touched, the
/// latest turn's record standing for it, judged by <see cref="CheckpointAuthority.CanSee"/> against the org as it is now.
/// A turn that only reads creates no checkpoint and so no workspace; a turn addressed to one person in a group lists its
/// workspace to that person alone. Through the real list endpoint, the real store and <see cref="FakeSandbox"/> as the
/// sandbox.
/// </summary>
[BobcatFeature("The workspaces a chat's files live in")]
public class WorkspacePanelSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private Family _people = null!;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private Guid _turn;

    /// <summary>A turn of the private chat ran in its person's own workspace: the panel lists it to that person, named for them.</summary>
    [BobcatSpec]
    public async Task a_private_chats_turn_lists_its_persons_workspace_to_that_person()
    {
        // Given a family with a private chat for Jeff
        await AFamily();
        // And Jeff's turn in it writes notes.txt
        var turn = await ThePrivateTurnWrites("notes.txt", "one");

        // When Jeff lists the chat's workspaces
        await TheWorkspacesAreListed(_people.Jeff, _people.PJThread);

        // Then the person's workspace is there, named for Jeff, referenced by the turn
        var shown = LastListed.ShouldHaveSingleItem();
        ClaimEqual("the reference", shown.Ref, turn.ToString("N"));
        ClaimEqual("the label", shown.Label, "Jeff");
        ClaimEqual("the agent", shown.Agent, "jules");
        var record = await F.CheckpointAsync(turn);
        ClaimEqual("last used at", shown.LastUsedAt, record.ShouldNotBeNull().LastChangedAt);
    }

    /// <summary>A turn that spoke to the room ran in the room's workspace: every member of the room sees it, named for the room.</summary>
    [BobcatSpec]
    public async Task a_rooms_turn_lists_the_room_workspace_to_every_member()
    {
        // Given a family with a shared room
        await AFamily();
        // And Jeff's turn speaking to the room writes notes.txt
        await TheRoomTurnWrites("notes.txt", "one");

        // When each member lists the chat's workspaces
        await TheWorkspacesAreListed(_people.Jeff, _people.GThread);
        var jeffs = LastListed.ShouldHaveSingleItem();
        // And Amanda lists them
        await TheWorkspacesAreListed(_people.Amanda, _people.GThread);
        var amandas = LastListed.ShouldHaveSingleItem();

        // Then both read the room's workspace, named for the room
        ClaimEqual("Jeff's reference", jeffs.Ref, _turn.ToString("N"));
        ClaimEqual("Jeff's label", jeffs.Label, "Family");
        ClaimEqual("Amanda's reference", amandas.Ref, _turn.ToString("N"));
        ClaimEqual("Amanda's label", amandas.Label, "Family");
    }

    /// <summary>
    /// A turn addressed to one person in a group ran in that person's own workspace: the panel lists it to the addressee,
    /// named for them, and to nobody else in the room.
    /// </summary>
    [BobcatSpec]
    public async Task a_turn_addressed_to_one_person_in_a_group_lists_its_workspace_to_only_that_person()
    {
        // Given a family with a shared room
        await AFamily();
        // And Jeff's turn addressed to him alone in the group chat writes notes.txt
        var turn = await TheAddressedTurnWrites(_people.Jeff, [_people.Jeff], "notes.txt", "one");

        // When Jeff lists the chat's workspaces
        await TheWorkspacesAreListed(_people.Jeff, _people.GThread);
        var shown = LastListed.ShouldHaveSingleItem();
        // And Amanda lists them
        await TheWorkspacesAreListed(_people.Amanda, _people.GThread);

        // Then Jeff's list holds the person's workspace, and Amanda's holds nothing of it
        ClaimEqual("the reference", shown.Ref, turn.ToString("N"));
        ClaimEqual("the label", shown.Label, "Jeff");
        ThenNone("Amanda's workspaces", LastListed.Select(w => w.Ref));
    }

    /// <summary>A turn that only read the files changed nothing and keeps no record, so it lists no workspace.</summary>
    [BobcatSpec]
    public async Task a_turn_that_only_read_the_files_lists_no_workspace()
    {
        // Given a family room whose workspace holds a file
        await AFamily();
        F.Sandbox.Files[CheckpointTestData.RoomKey(_people.G)] = new() { ["a.txt"] = "hello" };
        // And Jeff's turn reads it
        await F.CallAsync(_people.GThread, _people.Jeff, [_people.Jeff, _people.Amanda], _turn, "read_file",
            JsonSerializer.Serialize(new { path = "a.txt" }));

        // When Jeff lists the chat's workspaces
        await TheWorkspacesAreListed(_people.Jeff, _people.GThread);

        // Then nothing is listed
        ThenNone("the workspaces", LastListed.Select(w => w.Ref));
    }

    /// <summary>
    /// A turn measured as changing nothing is still the workspace's latest turn: it supplies the reference the panel lists,
    /// not the earlier turn that changed the files. The listing keeps unchanged records on purpose.
    /// </summary>
    [BobcatSpec]
    public async Task an_unchanged_measured_turn_supplies_the_listed_reference()
    {
        // Given a family with a shared room
        await AFamily();
        // And Jeff's turn speaking to the room wrote notes.txt and was measured
        var turn = await TheRoomTurnWrites("notes.txt", "one");
        await F.SettleAsync(_people.GThread, turn);
        // And his later turn ran a command that changed nothing and was measured
        var quiet = await TheRoomTurnRuns("ls");
        await F.SettleAsync(_people.GThread, quiet);

        // When Jeff lists the chat's workspaces
        await TheWorkspacesAreListed(_people.Jeff, _people.GThread);

        // Then the unchanged turn's record stands for the workspace
        var shown = LastListed.ShouldHaveSingleItem();
        ClaimEqual("the reference", shown.Ref, quiet.ToString("N"));
        ClaimEqual("last used at", shown.LastUsedAt, (await F.CheckpointAsync(quiet)).ShouldNotBeNull().LastChangedAt);
    }

    /// <summary>Two workspaces in one thread read newest last change first.</summary>
    [BobcatSpec]
    public async Task the_list_orders_workspaces_by_their_last_change_newest_first()
    {
        // Given a family with a shared room
        await AFamily();
        // And Jeff's turn speaking to the room writes room.txt
        var roomTurn = await TheRoomTurnWrites("room.txt", "one");
        // And a minute later Jeff's turn addressed to him alone writes jeff.txt
        var ownTurn = await TheLaterAddressedTurnWrites("jeff.txt", "one");

        // When Jeff lists the chat's workspaces
        await TheWorkspacesAreListed(_people.Jeff, _people.GThread);

        // Then the addressed turn's workspace is first, the room's second
        ThenExactly("the workspaces", LastListed.Select(w => w.Ref), ownTurn.ToString("N"), roomTurn.ToString("N"));
    }

    /// <summary>
    /// T13's history list: each checkpoint carries its workspace's group, the same as the chat's workspaces list gives that workspace,
    /// and <c>?group=</c> lists only that workspace's checkpoints.
    /// </summary>
    [BobcatSpec]
    public async Task the_checkpoints_carry_their_workspaces_group_and_can_be_listed_by_it()
    {
        // Given a family with a shared room, a room turn that writes room.txt and a later turn to Jeff alone that writes jeff.txt
        await AFamily();
        var roomTurn = await TheRoomTurnWrites("room.txt", "one");
        var ownTurn = await TheLaterAddressedTurnWrites("jeff.txt", "one");
        await TheWorkspacesAreListed(_people.Jeff, _people.GThread);
        var groups = LastListed.ToDictionary(w => w.Ref, w => w.Group);

        // When Jeff lists the chat's checkpoints, all of them and then the room workspace's alone
        var (_, all) = await F.ListCheckpointsAsync(_people.Jeff, _people.GThread);
        var room = groups[roomTurn.ToString("N")];
        var r = await F.Host.Scenario(s => { s.AsPerson(_people.Jeff); s.Get.Url($"/api/threads/{_people.GThread}/checkpoints?group={room}"); });
        var only = JsonSerializer.Deserialize<List<ShownCheckpoint>>(await r.ReadAsTextAsync(), Json)!;

        // Then each checkpoint's group is its workspace's, the two differ, and the filtered list is the room's turn alone
        ClaimEqual("the room turn's group", all.Single(c => c.TurnId == roomTurn).Group, room);
        ClaimEqual("the own turn's group", all.Single(c => c.TurnId == ownTurn).Group, groups[ownTurn.ToString("N")]);
        ClaimEqual("the two groups differ", room == groups[ownTurn.ToString("N")], false);
        ThenExactly("the room's checkpoints", only.Select(c => c.TurnId.ToString("N")), roomTurn.ToString("N"));
    }

    /// <summary>A person of the org who is not in the room is told nothing of the chat's workspaces.</summary>
    [BobcatSpec]
    public async Task someone_not_in_the_room_reads_no_workspaces()
    {
        // Given a family with a shared room, whose turn wrote a file
        await AFamily();
        await TheRoomTurnWrites("notes.txt", "one");

        // When Gus, who is in no room, lists the chat's workspaces
        await WhenRequested("Gus lists the chat's workspaces", _people.Gus,
            s => s.Get.Url($"/api/threads/{_people.GThread}/workspaces"), answers: 404);

        // Then the answer is the fixed 404 problem body, saying nothing of the chat
        ClaimEqual("the body", await Answered!.ReadAsTextAsync(), ProblemBodies.NotFound);
    }

    // ------------------------------------------------------------- Steps

    [Given("a family with a private chat for Jeff and a shared room")]
    public async Task AFamily() => _people = await F.CheckpointFamilyAsync();

    [When("Jeff's turn in the private chat writes {path}: {text}")]
    public async Task<Guid> ThePrivateTurnWrites(string path, string text) =>
        await F.WriteAsync(_people.PJThread, _people.Jeff, [_people.Jeff], path, text, Turn());

    [When("Jeff's turn speaking to the room runs {command}")]
    public async Task<Guid> TheRoomTurnRuns(string command)
    {
        var turn = Turn();
        var reply = await F.CallAsync(_people.GThread, _people.Jeff, [_people.Jeff, _people.Amanda], turn, "terminal",
            JsonSerializer.Serialize(new { command }));
        reply.Outcome.ShouldBe(ToolOutcome.Succeeded, reply.Content);
        return turn;
    }

    [When("Jeff's turn speaking to the room writes {path}: {text}")]
    public async Task<Guid> TheRoomTurnWrites(string path, string text) =>
        await F.WriteAsync(_people.GThread, _people.Jeff, [_people.Jeff, _people.Amanda], path, text, Turn());

    [When("a turn addressed to one person alone in the group chat writes {path}: {text}")]
    public async Task<Guid> TheAddressedTurnWrites(Guid speaker, Guid[] audience, string path, string text) =>
        await F.WriteAsync(_people.GThread, speaker, audience, path, text, Turn());

    /// <summary>
    /// As <see cref="TheAddressedTurnWrites"/>, a minute of host clock later: the shared <see cref="CheckpointTestData.CallAsync"/>
    /// gives its call a deadline of the test process's real clock, which the moved host clock has passed, so this writes with
    /// its own message and a deadline well past the jump.
    /// </summary>
    [When("a minute later a turn addressed to one person alone in the group chat writes {path}: {text}")]
    public async Task<Guid> TheLaterAddressedTurnWrites(string path, string text)
    {
        F.Clock.Advance(TimeSpan.FromMinutes(1));
        var turn = Turn();
        Guid org, room;
        await using (var q = F.Query())
        {
            var thread = (await q.LoadAsync<ConversationThread>(_people.GThread)).ShouldNotBeNull();
            (org, room) = (thread.OrgId, thread.RoomId);
        }
        var cmd = new ExecuteTool(_people.GThread, turn, 1, new ToolCall("c1", "write_file", JsonSerializer.Serialize(new { path, content = text })),
            new TurnContextWire(org, room, _people.GThread, _people.Jeff, [_people.Jeff], "jules", turn),
            DateTimeOffset.UtcNow.AddMinutes(3), BudgetSeconds: 210);
        var tracked = await F.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).InvokeMessageAndWaitAsync(cmd);
        var reply = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
        reply.Outcome.ShouldBe(ToolOutcome.Succeeded, reply.Content);
        return turn;
    }

    [When("the chat's workspaces are listed")]
    public async Task TheWorkspacesAreListed(Guid person, Guid thread)
    {
        await WhenRequested("the workspaces are listed", person,
            s => s.Get.Url($"/api/threads/{thread}/workspaces"), answers: 200);
        var body = (Answered ?? throw new ClaimFailedException("no workspaces were listed")).ReadAsTextAsync().GetAwaiter().GetResult();
        _lastListed = JsonSerializer.Deserialize<List<ShownWorkspace>>(body, Json)!;
    }

    // ------------------------------------------------------------- Mechanics

    private Guid Turn() => _turn = Guid.NewGuid();

    private List<ShownWorkspace>? _lastListed;

    /// <summary>The last listing's answer; a Then reads it.</summary>
    private IReadOnlyList<ShownWorkspace> LastListed => _lastListed ?? throw new ClaimFailedException("no workspaces were listed");
}

/// <summary>One workspace as <c>GET /api/threads/{id}/workspaces</c> shows it: an opaque reference (the turn's id), a label, the agent, when last used.</summary>
public sealed record ShownWorkspace(string Ref, string Label, string Agent, DateTimeOffset LastUsedAt, string? Group = null);
