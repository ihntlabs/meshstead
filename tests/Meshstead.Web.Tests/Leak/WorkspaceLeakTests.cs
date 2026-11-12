using System.Text.Json;
using Marten;
using Meshstead.Orgs;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Turns;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// Leak suite, workspaces: a workspace is shared storage, so what a turn has read follows what it writes there. A changing
/// call adds its turn's tags to the workspace's taint before the sandbox runs, and every result out of the workspace
/// carries the taint as it is after the sandbox call. Files written with no guest present can't be used while a guest is.
/// The family room: Jeff and Amanda, with <c>work</c> visible only to Jeff unless a test widens it.
/// </summary>
[Collection("meshstead")]
public class WorkspaceLeakTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] AgentTools = ["list_files", "read_file", "write_file", "terminal", "execute_code"];

    private FakeSandbox Sandbox => f.Sandbox;

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private static string RoomKey(Guid room) => WorkspaceKey.ForRoom(room);
    private static Workspace RoomWorkspace(Guid room) => new(RoomKey(room), Scope.Room(new RoomId(room)));
    private static string JeffsKey(Family fam) => WorkspaceKey.ForPerson(fam.Jeff, "jules");

    private static string PathArgs(string path) => JsonSerializer.Serialize(new { path });
    private static string WriteArgs(string path, string content) => JsonSerializer.Serialize(new { path, content });
    private static string CommandArgs(string command) => JsonSerializer.Serialize(new { command });

    /// <summary>The <c>work</c> rule: visible only to the people given.</summary>
    private async Task WorkVisibleToAsync(Guid admin, params Guid[] people) =>
        await f.Host.Scenario(s =>
        {
            s.AsPerson(admin);
            s.Put.Json(new[] { new { tag = "work", visibleOnlyTo = people } }).ToUrl("/api/org/tag-rules");
            s.StatusCodeShouldBe(204);
        });

    private async Task SetPeopleAsync(Guid admin, Guid room, params Guid[] people) =>
        await f.Host.Scenario(s => { s.AsPerson(admin); s.Put.Json(people).ToUrl($"/api/rooms/{room}/people"); s.StatusCodeShouldBe(204); });

    private async Task<Guid> OrgAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(thread))!.OrgId;
    }

    /// <summary>A call as the agent module sends it: <paramref name="tags"/> are what its turn had read.</summary>
    private async Task<ExecuteTool> CallAsync(Guid room, Guid thread, Guid speaker, Guid[] audience, string tool, string args,
        string[]? tags = null, bool guest = false, Guid? turn = null)
    {
        var t = turn ?? Guid.NewGuid();
        return new ExecuteTool(thread, t, 1, new ToolCall("c1", tool, args),
            new TurnContextWire(await OrgAsync(thread), room, thread, speaker, [.. audience], "jules", t),
            DateTimeOffset.UtcNow.AddMinutes(1), BudgetSeconds: 210, SourceTags: [.. tags ?? []], AudienceHasGuest: guest);
    }

    /// <summary>A call by Jeff in the family room, Jeff and Amanda listening: the room's workspace.</summary>
    private Task<ExecuteTool> SharedRoomCallAsync(Family fam, string tool, string args, string[]? tags = null, bool guest = false, Guid? turn = null) =>
        CallAsync(fam.G, fam.GThread, fam.Jeff, [fam.Jeff, fam.Amanda], tool, args, tags, guest, turn);

    private async Task<ToolExecuted> ExecutedAsync(ExecuteTool cmd)
    {
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .Where(m => m is ToolExecuted or ToolApprovalNeeded).Distinct().ShouldHaveSingleItem().ShouldBeOfType<ToolExecuted>();
    }

    /// <summary>What another turn's changing call does first: adds its tags (and whether a guest was listening) to the taint.</summary>
    private async Task TaintAsync(Workspace workspace, string[] tags, bool guest = false)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var call = scope.ServiceProvider.GetRequiredService<ToolCallScope>();
        call.SourceTags = tags;
        call.AudienceHasGuest = guest;
        await Workspaces.TaintAsync(workspace, scope.ServiceProvider, default);
    }

    private async Task<Visibility> VisibilityAsync(Workspace workspace)
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await Workspaces.VisibilityAsync(workspace, scope.ServiceProvider, default);
    }

    private async Task<ToolCallCompleted> CompletedAsync(Guid thread, string callId = "c1") =>
        (await f.ThreadEventsAsync(thread)).OfType<ToolCallCompleted>().Last(c => c.CallId == callId);

    /// <summary>The model's call that followed the tool results of the turn started after <paramref name="callsBefore"/> calls.</summary>
    private List<string> NextPrompt(int callsBefore) => f.Model.Calls[callsBefore + 1].Everything().ToList();

    /// <summary>Every read or listing the sandbox was asked for.</summary>
    private List<(string Workspace, string Path)> Seen()
    {
        var seen = new List<(string, string)>();
        Sandbox.OnRead = (workspace, path) =>
        {
            lock (seen) seen.Add((workspace, path));
            return Task.CompletedTask;
        };
        return seen;
    }

    /// <summary>Jeff asks jules, in a new thread of <paramref name="room"/>, for one call; returns the call's stored result.</summary>
    private async Task<(ToolCallCompleted Result, List<string> Next)> AskInNewThreadAsync(Guid person, Guid room, string tool, string args)
    {
        var thread = await f.StartThreadAsync(person, room, "Later");
        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", tool, args)]), new FakeStep("done"));
        await f.PostAndWaitAsync(person, thread, "@jules have a look");
        return (await CompletedAsync(thread), NextPrompt(before));
    }

    /// <summary>A file in the family room's workspace written by a turn that had read something tagged <c>work</c>.</summary>
    private async Task TaintedRoomFileAsync(Family fam, string path, string content)
    {
        var written = await ExecutedAsync(await SharedRoomCallAsync(fam, "write_file", WriteArgs(path, content), tags: ["work"]));
        written.Outcome.ShouldBe(ToolOutcome.Succeeded);
    }

    [Fact]
    public async Task a_tagged_message_written_to_the_room_workspace_is_withheld_from_someone_the_tag_hides_it_from()
    {
        var fam = await FamilyAsync();
        // While Amanda may see work, a room turn reads a work message and writes what it says into the room's workspace.
        await WorkVisibleToAsync(fam.Jeff, fam.Jeff, fam.Amanda);
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "the launch plan is in the work notes", tags: ["work"]);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "write_file", WriteArgs("plan.txt", "4242"))]), new FakeStep("saved"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules save the plan");
        Sandbox.Files[RoomKey(fam.G)]["plan.txt"].ShouldBe("4242");

        // Then work becomes Jeff's alone. A later room turn reads the file back: it is a work record now.
        await f.WorkTagRuleAsync(fam.Jeff);
        var (read, next) = await AskInNewThreadAsync(fam.Jeff, fam.G, "read_file", PathArgs("plan.txt"));

        read.Content.ShouldBe("4242");
        read.Tags.ShouldContain("work");
        next.ShouldContain(PromptBuilder.WithheldResult);
        next.ShouldNotContain(t => t.Contains("4242"));

        // Control: with the audience allowed to see work, the same read is shown. Only the tag withheld it.
        await WorkVisibleToAsync(fam.Jeff, fam.Jeff, fam.Amanda);
        var (shown, control) = await AskInNewThreadAsync(fam.Jeff, fam.G, "read_file", PathArgs("plan.txt"));
        shown.Tags.ShouldContain("work");
        control.ShouldContain(t => t.Contains("4242"));
    }

    [Fact]
    public async Task terminal_output_in_a_tainted_workspace_is_withheld_too()
    {
        var fam = await FamilyAsync();
        await f.WorkTagRuleAsync(fam.Jeff);
        await TaintedRoomFileAsync(fam, "plan.txt", "4242");
        Sandbox.OnRun = (_, request) => new RunResult(0, request.Command == "cat plan.txt" ? "4242" : "", "", RunEnd.Exited, false);

        var (read, next) = await AskInNewThreadAsync(fam.Jeff, fam.G, "terminal", CommandArgs("cat plan.txt"));

        Sandbox.Runs.ShouldContain(r => r.Workspace == RoomKey(fam.G) && r.Request.Command == "cat plan.txt");
        read.Content.ShouldContain("4242");
        read.Tags.ShouldContain("work");
        next.ShouldContain(PromptBuilder.WithheldResult);
        next.ShouldNotContain(t => t.Contains("4242"));
    }

    [Fact]
    public async Task and_so_is_a_listing()
    {
        var fam = await FamilyAsync();
        await f.WorkTagRuleAsync(fam.Jeff);
        // A file's name says as much as its text.
        await TaintedRoomFileAsync(fam, "launch-4242.txt", "x");

        var (listed, next) = await AskInNewThreadAsync(fam.Jeff, fam.G, "list_files", "{}");

        listed.Content.ShouldContain("launch-4242.txt");
        listed.Tags.ShouldContain("work");
        next.ShouldContain(PromptBuilder.WithheldResult);
        next.ShouldNotContain(t => t.Contains("4242"));
    }

    [Fact]
    public async Task a_workspace_written_only_by_untagged_turns_is_readable_by_the_room()
    {
        var fam = await FamilyAsync();
        await f.WorkTagRuleAsync(fam.Jeff);
        (await ExecutedAsync(await SharedRoomCallAsync(fam, "write_file", WriteArgs("plan.txt", "4242")))).Tags.ShouldBeEmpty();

        var (read, next) = await AskInNewThreadAsync(fam.Jeff, fam.G, "read_file", PathArgs("plan.txt"));

        read.Tags.ShouldBeEmpty();
        read.Scope.ShouldBe($"room:{fam.G}");
        next.ShouldContain(t => t.Contains("4242"));
        next.ShouldNotContain(PromptBuilder.WithheldResult);
    }

    [Fact]
    public async Task a_write_landing_during_a_read_still_tags_the_read()
    {
        var fam = await FamilyAsync();
        var room = RoomWorkspace(fam.G);
        Sandbox.Files[room.Key] = new() { ["plan.txt"] = "nothing yet" };

        // Turn R (untagged, Jeff and Amanda) runs cat; turn W's write lands while it runs: W tainted first, then changed the file.
        Sandbox.OnRun = (_, request) =>
        {
            if (request.Command != "cat plan.txt") return new RunResult(0, "", "", RunEnd.Exited, false);
            TaintAsync(room, ["work"]).GetAwaiter().GetResult();
            Sandbox.Files[room.Key]["plan.txt"] = "4242";
            return new RunResult(0, "4242", "", RunEnd.Exited, false);
        };
        var ran = await ExecutedAsync(await SharedRoomCallAsync(fam, "terminal", CommandArgs("cat plan.txt")));
        ran.Content.ShouldContain("4242");
        ran.Tags.ShouldContain("work");

        // The same for read_file, on another workspace with no taint yet.
        var other = await f.CreateSharedRoomAsync(fam.Jeff, "Shed", [fam.Jeff, fam.Amanda], ["jules"]);
        var otherThread = await f.StartThreadAsync(fam.Jeff, other);
        var shed = RoomWorkspace(other);
        Sandbox.Files[shed.Key] = new() { ["plan.txt"] = "nothing yet" };
        Sandbox.OnRead = async (_, _) =>
        {
            await TaintAsync(shed, ["work"]);
            Sandbox.Files[shed.Key]["plan.txt"] = "4242";
        };
        var read = await ExecutedAsync(await CallAsync(other, otherThread, fam.Jeff, [fam.Jeff, fam.Amanda], "read_file", PathArgs("plan.txt")));
        read.Content.ShouldBe("4242");
        read.Tags.ShouldContain("work");
    }

    [Fact]
    public async Task files_written_with_no_guest_present_cannot_be_read_while_a_guest_is()
    {
        var fam = await FamilyAsync();
        // Written by a room turn with no guest listening.
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "write_file", WriteArgs("plan.txt", "4242"))]), new FakeStep("saved"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules save the plan");
        Sandbox.Files[RoomKey(fam.G)]["plan.txt"].ShouldBe("4242");

        // Gus joins the room: its turns now speak to a guest.
        await SetPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, fam.Gus);
        var seen = Seen();
        var thread = await f.StartThreadAsync(fam.Jeff, fam.G, "Later");
        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep(Calls:
        [
            new FakeCall("r1", "read_file", PathArgs("plan.txt")),
            new FakeCall("l1", "list_files", "{}"),
            new FakeCall("t1", "terminal", CommandArgs("cat plan.txt")),
        ]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules what's in the plan?");

        var read = await CompletedAsync(thread, "r1");
        read.Outcome.ShouldBe(ToolOutcome.Failed);
        read.Content.ShouldBe(Workspaces.GuestText);
        var listed = await CompletedAsync(thread, "l1");
        listed.Outcome.ShouldBe(ToolOutcome.Failed);
        listed.Content.ShouldBe(Workspaces.GuestText);
        seen.ShouldBeEmpty();

        // A changing call is refused too, before it runs.
        Sandbox.Runs.ShouldBeEmpty();
        var ran = await CompletedAsync(thread, "t1");
        ran.Outcome.ShouldBe(ToolOutcome.Failed);
        ran.Content.ShouldBe(Workspaces.GuestText);
        NextPrompt(before).ShouldNotContain(t => t.Contains("4242"));
    }

    [Fact]
    public async Task files_written_with_no_guest_present_can_when_every_writing_turn_had_the_guest()
    {
        var fam = await FamilyAsync();
        await SetPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, fam.Gus);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "write_file", WriteArgs("plan.txt", "4242"))]), new FakeStep("saved"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules save the plan");
        Sandbox.Files[RoomKey(fam.G)]["plan.txt"].ShouldBe("4242");

        var (read, next) = await AskInNewThreadAsync(fam.Jeff, fam.G, "read_file", PathArgs("plan.txt"));

        read.Outcome.ShouldBe(ToolOutcome.Succeeded);
        read.Content.ShouldBe("4242");
        next.ShouldContain(t => t.Contains("4242"));
    }

    [Fact]
    public async Task the_visibility_rule_itself_is_untouched()
    {
        // The guest half lives in the tools. A room record that is not guest-visible is still visible to a guest who is
        // in the room: if this ever fails, someone "fixed" the guest tests by changing the one visibility rule.
        var fam = await FamilyAsync();
        await SetPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, fam.Gus);
        await using var scope = f.Host.Services.CreateAsyncScope();
        var org = await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(await OrgAsync(fam.GThread)), default);
        org.People[new PersonId(fam.Gus)].ShouldBe(OrgRole.Guest);

        var record = Visibility.Of(Scope.Room(new RoomId(fam.G)));
        record.GuestVisible.ShouldBeFalse();
        VisibilityPolicy.CanSee(new PersonId(fam.Gus), record, org).ShouldBeTrue();
    }

    [Fact]
    public async Task the_writing_turns_own_result_carries_its_tags()
    {
        var fam = await FamilyAsync();

        var written = await ExecutedAsync(await SharedRoomCallAsync(fam, "write_file", WriteArgs("plan.txt", "4242"), tags: ["work"]));

        written.Outcome.ShouldBe(ToolOutcome.Succeeded);
        written.Scope.ShouldBe($"room:{fam.G}");
        written.Tags.ShouldBe(["work"]);
    }

    [Fact]
    public async Task undo_does_not_clear_the_taint()
    {
        var fam = await FamilyAsync();
        var turn = Guid.NewGuid();
        await ExecutedAsync(await SharedRoomCallAsync(fam, "write_file", WriteArgs("plan.txt", "4242"), tags: ["work"], turn: turn));

        // The turn is undone: its files are gone. Then an untagged turn writes there again.
        await using (var scope = f.Host.Services.CreateAsyncScope())
            (await scope.ServiceProvider.GetRequiredService<ISandboxClient>().RestoreAsync(RoomKey(fam.G), CheckpointId.ForTurn(turn), default))
                .ShouldBeTrue();
        Sandbox.Files[RoomKey(fam.G)].ShouldNotContainKey("plan.txt");
        await ExecutedAsync(await SharedRoomCallAsync(fam, "write_file", WriteArgs("other.txt", "ok")));

        var read = await ExecutedAsync(await SharedRoomCallAsync(fam, "read_file", PathArgs("other.txt")));
        read.Content.ShouldBe("ok");
        read.Tags.ShouldContain("work");
    }

    [Fact]
    public async Task two_changing_calls_at_once_both_leave_their_tags()
    {
        // Raced many times over, half on fresh workspaces (both insert) and half on ones already written (both update): a lost
        // update or an unretried conflict shows up in some round.
        for (var round = 0; round < 20; round++)
        {
            var workspace = RoomWorkspace(Guid.NewGuid());
            if (round % 2 == 1) await TaintAsync(workspace, []);
            await Task.WhenAll(Task.Run(() => TaintAsync(workspace, ["work"])), Task.Run(() => TaintAsync(workspace, ["health"])));

            (await VisibilityAsync(workspace)).Tags.Order(StringComparer.Ordinal).ToList().ShouldBe(["health", "work"], $"round {round}");
        }
    }

    [Fact]
    public async Task a_one_person_room_shares_its_taint_with_that_persons_direct_chat()
    {
        // A room holding only Jeff uses his own workspace, the same one as his direct chat: so it has the same taint.
        var fam = await FamilyAsync();
        await f.WorkTagRuleAsync(fam.Jeff);
        await f.SeedMessageAsync(fam.PJThread, fam.Jeff, "the launch plan is in the work notes", tags: ["work"]);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "write_file", WriteArgs("plan.txt", "4242"))]), new FakeStep("saved"));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "save the plan");
        Sandbox.Files[JeffsKey(fam)]["plan.txt"].ShouldBe("4242");

        var bench = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var (read, next) = await AskInNewThreadAsync(fam.Jeff, bench, "read_file", PathArgs("plan.txt"));

        read.Content.ShouldBe("4242");
        read.Scope.ShouldBe($"person:{fam.Jeff}");
        read.Tags.ShouldContain("work");
        // Jeff alone may see it.
        next.ShouldContain(t => t.Contains("4242"));
    }

    [Fact]
    public async Task a_private_steps_arguments_never_reach_a_later_shared_room_prompt()
    {
        var fam = await FamilyAsync();
        // A room that holds only Jeff, so his command runs in his own workspace. The token is only in the command.
        var room = await f.CreateSharedRoomAsync(fam.Jeff, "Workbench", [fam.Jeff], ["jules"]);
        var thread = await f.StartThreadAsync(fam.Jeff, room);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", CommandArgs("echo token-5150 > notes.txt"))]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, thread, "@jules write my notes");
        f.Sandbox.Runs.ShouldHaveSingleItem().Workspace.ShouldBe(JeffsKey(fam));
        (await CompletedAsync(thread)).Scope.ShouldBe($"person:{fam.Jeff}");

        // Amanda joins: the step is in the history of the next turn, and neither what it ran nor what came back is.
        await SetPeopleAsync(fam.Jeff, room, fam.Jeff, fam.Amanda);
        var before = f.Model.Calls.Count;
        f.Model.Script(new FakeStep("ok"));
        await f.PostAndWaitAsync(fam.Amanda, thread, "@jules what did you do?");

        var sharedPrompt = f.Model.Calls[before].Everything().ToList();
        sharedPrompt.ShouldContain(PromptBuilder.WithheldResult);
        sharedPrompt.ShouldNotContain(t => t.Contains("token-5150"));

        // Nor does the reader hand it to anything else that reads the history for this audience (a summary, say).
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        await using var scope = f.Host.Services.CreateAsyncScope();
        var org = await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(await OrgAsync(thread)), default);
        var context = await new MartenConversationReader(session).ReadContextAsync(new ThreadId(thread),
            new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) }, org, default);
        var call = context.Steps.ShouldHaveSingleItem().Calls.ShouldHaveSingleItem();
        call.Withheld.ShouldBeTrue();
        call.ArgumentsJson.ShouldNotContain("token-5150");
    }

    [Fact]
    public async Task an_approved_call_carries_what_its_turn_had_read()
    {
        var fam = await FamilyAsync();
        await WorkVisibleToAsync(fam.Jeff, fam.Jeff, fam.Amanda);
        await f.SeedMessageAsync(fam.GThread, fam.Jeff, "the launch plan is in the work notes", tags: ["work"]);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", CommandArgs("rm -rf ."))]));
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules clear it out");
        var asked = (await f.ThreadEventsAsync(fam.GThread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        Sandbox.Runs.ShouldBeEmpty();

        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.GThread}/approvals/{asked.TurnId}/{asked.CallId}/grant");
                s.StatusCodeShouldBe(204);
            })));

        Sandbox.Runs.ShouldHaveSingleItem().Request.Command.ShouldBe("rm -rf .");
        (await CompletedAsync(fam.GThread)).Tags.ShouldContain("work");
        (await VisibilityAsync(RoomWorkspace(fam.G))).Tags.ShouldContain("work");
    }

    /// <summary>A new room with Jeff and Amanda in it, and a thread there.</summary>
    private async Task<(Guid Room, Guid Thread)> RoomAsync(Family fam, string name)
    {
        var room = await f.CreateSharedRoomAsync(fam.Jeff, name, [fam.Jeff, fam.Amanda], ["jules"]);
        return (room, await f.StartThreadAsync(fam.Jeff, room));
    }

    /// <summary>A call by Jeff with Gus listening, in <paramref name="room"/>.</summary>
    private Task<ExecuteTool> GuestCallAsync(Family fam, Guid room, Guid thread, string tool, string args) =>
        CallAsync(room, thread, fam.Jeff, [fam.Jeff, fam.Amanda, fam.Gus], tool, args, guest: true);

    [Fact]
    public async Task a_write_without_a_guest_landing_during_a_guests_call_still_keeps_it_from_them()
    {
        // Each call starts on a workspace a guest may use; another turn, with no guest, writes while the sandbox works.
        var fam = await FamilyAsync();

        var (readRoom, readThread) = await RoomAsync(fam, "Read");
        Sandbox.Files[RoomKey(readRoom)] = new() { ["plan.txt"] = "nothing yet" };
        Sandbox.OnRead = async (workspace, _) =>
        {
            await TaintAsync(new Workspace(workspace, Scope.Room(new RoomId(readRoom))), []);
            Sandbox.Files[workspace]["plan.txt"] = "4242";
        };
        var read = await ExecutedAsync(await GuestCallAsync(fam, readRoom, readThread, "read_file", PathArgs("plan.txt")));
        read.Outcome.ShouldBe(ToolOutcome.Failed);
        read.Content.ShouldBe(Workspaces.GuestText);

        var (listRoom, listThread) = await RoomAsync(fam, "List");
        Sandbox.Files[RoomKey(listRoom)] = new() { ["launch-4242.txt"] = "x" };
        Sandbox.OnRead = async (workspace, _) => await TaintAsync(new Workspace(workspace, Scope.Room(new RoomId(listRoom))), []);
        var listed = await ExecutedAsync(await GuestCallAsync(fam, listRoom, listThread, "list_files", "{}"));
        listed.Outcome.ShouldBe(ToolOutcome.Failed);
        listed.Content.ShouldBe(Workspaces.GuestText);

        var (runRoom, runThread) = await RoomAsync(fam, "Run");
        Sandbox.OnRun = (workspace, _) =>
        {
            TaintAsync(new Workspace(workspace, Scope.Room(new RoomId(runRoom))), []).GetAwaiter().GetResult();
            return new RunResult(0, "4242", "", RunEnd.Exited, false);
        };
        var ran = await ExecutedAsync(await GuestCallAsync(fam, runRoom, runThread, "terminal", CommandArgs("cat plan.txt")));
        Sandbox.Runs.ShouldHaveSingleItem();
        ran.Content.ShouldBe(Workspaces.GuestText);

        var (writeRoom, writeThread) = await RoomAsync(fam, "Write");
        Sandbox.OnWrite = async (workspace, _) => await TaintAsync(new Workspace(workspace, Scope.Room(new RoomId(writeRoom))), []);
        var wrote = await ExecutedAsync(await GuestCallAsync(fam, writeRoom, writeThread, "write_file", WriteArgs("note.txt", "hi")));
        Sandbox.Files[RoomKey(writeRoom)]["note.txt"].ShouldBe("hi");
        wrote.Content.ShouldBe(Workspaces.GuestText);
    }

    [Fact]
    public async Task a_guests_change_to_a_workspace_already_kept_from_guests_is_refused_before_it_runs()
    {
        var fam = await FamilyAsync();
        // Written with no guest listening.
        await ExecutedAsync(await SharedRoomCallAsync(fam, "write_file", WriteArgs("plan.txt", "4242")));
        Sandbox.Runs.Clear();

        foreach (var (tool, args) in new[]
        {
            ("terminal", CommandArgs("cat plan.txt")),
            ("execute_code", JsonSerializer.Serialize(new { language = "python", code = "print(open('plan.txt').read())" })),
            ("write_file", WriteArgs("plan.txt", "overwritten")),
        })
        {
            var refused = await ExecutedAsync(await GuestCallAsync(fam, fam.G, fam.GThread, tool, args));
            refused.Outcome.ShouldBe(ToolOutcome.Failed, tool);
            refused.Content.ShouldBe(Workspaces.GuestText, tool);
        }
        Sandbox.Runs.ShouldBeEmpty();
        Sandbox.Files[RoomKey(fam.G)]["plan.txt"].ShouldBe("4242");
    }

    [Fact]
    public async Task a_workspace_record_that_cant_be_used_is_reported_without_naming_it()
    {
        var fam = await FamilyAsync();
        var room = RoomWorkspace(fam.G);
        await TaintAsync(room, ["work"]);
        // The record is there but can't be read back.
        var store = f.Host.Services.GetRequiredService<IDocumentStore>();
        var table = $"{((DocumentStore)store).Options.DatabaseSchemaName}.mt_doc_workspacetaint";
        await using (var connection = new Npgsql.NpgsqlConnection(f.ConnectionString))
        {
            await connection.OpenAsync();
            await using var corrupt = new Npgsql.NpgsqlCommand($"update {table} set data = '{{\"Id\": 5, \"Tags\": 5}}'::jsonb where id = @id", connection);
            corrupt.Parameters.AddWithValue("id", room.Key);
            (await corrupt.ExecuteNonQueryAsync()).ShouldBe(1);
        }
        Sandbox.Files[room.Key] = new() { ["plan.txt"] = "4242" };

        // A change is not made.
        var changed = await ExecutedAsync(await SharedRoomCallAsync(fam, "terminal", CommandArgs("cat plan.txt")));
        changed.Outcome.ShouldBe(ToolOutcome.Failed);
        changed.Content.ShouldBe(Workspaces.TaintFailedText);
        Sandbox.Runs.ShouldBeEmpty();

        // With a guest listening, the check before a change can't be made either: nothing is run.
        var guarded = await ExecutedAsync(await GuestCallAsync(fam, fam.G, fam.GThread, "terminal", CommandArgs("cat plan.txt")));
        guarded.Outcome.ShouldBe(ToolOutcome.Failed);
        guarded.Content.ShouldBe(Workspaces.NothingRunText);
        Sandbox.Runs.ShouldBeEmpty();

        // A read is not shown.
        var read = await ExecutedAsync(await SharedRoomCallAsync(fam, "read_file", PathArgs("plan.txt")));
        read.Outcome.ShouldBe(ToolOutcome.Failed);
        read.Content.ShouldBe(Workspaces.ReadFailedText);

        foreach (var answer in new[] { changed.Content, guarded.Content, read.Content })
        {
            answer.ShouldNotContain(room.Key);
            answer.ShouldNotContain(nameof(WorkspaceTaint));
            answer.ShouldNotContain("4242");
        }
    }

    [Fact]
    public async Task a_dangerous_command_on_a_workspace_kept_from_a_guest_asks_nobody()
    {
        var fam = await FamilyAsync();
        await ExecutedAsync(await SharedRoomCallAsync(fam, "write_file", WriteArgs("plan.txt", "4242")));
        await SetPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda, fam.Gus);

        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", CommandArgs("rm -rf ."))]), new FakeStep("done"));
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules clear it out");

        var events = await f.ThreadEventsAsync(fam.GThread);
        events.OfType<ApprovalRequested>().ShouldBeEmpty();
        var done = events.OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        done.Outcome.ShouldBe(ToolOutcome.Failed);
        done.Content.ShouldBe(Workspaces.GuestText);
        Sandbox.Runs.ShouldBeEmpty();

        // Control: with no guest in the room, the same command asks.
        await SetPeopleAsync(fam.Jeff, fam.G, fam.Jeff, fam.Amanda);
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", CommandArgs("rm -rf ."))]));
        var other = await f.StartThreadAsync(fam.Jeff, fam.G, "Again");
        await f.PostAndWaitAsync(fam.Jeff, other, "@jules clear it out");
        (await f.ThreadEventsAsync(other)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
    }
}
