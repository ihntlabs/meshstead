using System.Text.Json;
using Marten;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Authority;

/// <summary>
/// A command that matches a danger rule waits for a person; an ordinary one runs. The card names every danger and shows
/// the whole command. Who may approve follows the workspace: a person's own → only that person; a room's → the asker
/// or an admin in that room. Unless a test says otherwise the script is step 1 calling the tool (c1), then "all done".
/// </summary>
[Collection("meshstead")]
public class DangerousCommandApprovalTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string DeleteAll = "This deletes everything in the workspace.";
    private const string ForcePush = "This overwrites history on the remote.";

    private FakeSandbox Sandbox => f.Sandbox;

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: ["execute_code", "terminal"]);

    private static string Command(string command) => JsonSerializer.Serialize(new { command });
    private static string Code(string language, string code) => JsonSerializer.Serialize(new { language, code });

    /// <summary><paramref name="person"/> asks jules for one call; returns the approval it asked for, or null when it asked none.</summary>
    private async Task<ApprovalRequested?> AskAsync(Guid person, Guid thread, string args, string tool = "terminal")
    {
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", tool, args)]));
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(person, thread, "@jules please do it");
        return (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().LastOrDefault();
    }

    private static string Url(Guid thread, ApprovalRequested a, string verb) => $"/api/threads/{thread}/approvals/{a.TurnId}/{a.CallId}/{verb}";

    private async Task<int> DecideAsync(Guid person, Guid thread, ApprovalRequested a, string verb)
    {
        var status = 0;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Url(Url(thread, a, verb)); s.IgnoreStatusCode(); });
            status = r.Context.Response.StatusCode;
        }));
        return status;
    }

    private async Task<(int Status, List<JsonElement> Cards)> CardsAsync(Guid person, Guid thread)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url($"/api/threads/{thread}/approvals"); s.IgnoreStatusCode(); });
        var status = r.Context.Response.StatusCode;
        if (status != 200) return (status, []);
        using var json = JsonDocument.Parse(await r.ReadAsTextAsync());
        return (status, json.RootElement.EnumerateArray().Select(e => e.Clone()).ToList());
    }

    private static (bool Approve, bool Deny) Can(JsonElement card) =>
        (card.GetProperty("canApprove").GetBoolean(), card.GetProperty("canDeny").GetBoolean());

    private async Task<TurnRecord> RecordAsync(Guid turn)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<TurnRecord>(turn)).ShouldNotBeNull();
    }

    private async Task<TurnContext> ContextAsync(Guid thread, Guid speaker, params Guid[] audience)
    {
        await using var q = f.Query();
        var t = (await q.LoadAsync<ConversationThread>(thread))!;
        return new TurnContext(new OrgId(t.OrgId), new RoomId(t.RoomId), new ThreadId(thread), new PersonId(speaker),
            audience.Select(p => new PersonId(p)).ToHashSet(), new AgentId("jules"), null,
            [new Initiator(InitiatorKind.Person, speaker.ToString())], new TurnId(Guid.NewGuid()));
    }

    /// <summary>What the tool itself says this call needs, asked the way the handler asks it.</summary>
    private async Task<ApprovalNeed?> NeedAsync(TurnContext ctx, string args, string tool = "terminal")
    {
        await using var scope = f.Host.Services.CreateAsyncScope();
        var call = scope.ServiceProvider.GetRequiredService<ToolCallScope>();
        call.TurnId = ctx.Turn.Value;
        call.CallId = "c1";
        call.Budget = TimeSpan.FromSeconds(210);
        f.Host.Services.GetRequiredService<ToolRegistry>().TryGet(tool, out var t).ShouldBeTrue();
        return await t!.ApprovalNeededAsync(new ToolCall("c1", tool, args), ctx, scope.ServiceProvider, CancellationToken.None);
    }

    [Fact]
    public async Task an_ordinary_command_runs_without_asking()
    {
        var fam = await FamilyAsync();

        (await AskAsync(fam.Jeff, fam.PJThread, Command("ls -la && git status"))).ShouldBeNull();
        (await AskAsync(fam.Amanda, fam.GThread, Command("rm notes.txt"))).ShouldBeNull();

        Sandbox.Runs.Select(r => r.Workspace).ShouldBe([WorkspaceKey.ForPerson(fam.Jeff, "jules"), WorkspaceKey.ForRoom(fam.G, "jules")]);
        (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Succeeded);
        (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Succeeded);
    }

    [Fact]
    public async Task a_dangerous_command_waits_for_the_asker()
    {
        var fam = await FamilyAsync();

        var asked = (await AskAsync(fam.Jeff, fam.PJThread, Command("rm -rf ."))).ShouldNotBeNull();

        asked.Tool.ShouldBe("terminal");
        asked.Owner.ShouldBe(fam.Jeff);
        asked.Target.ShouldBe($"person:{fam.Jeff}");
        asked.Reason.ShouldStartWith(DeleteAll);
        asked.Reason.ShouldBe($"{DeleteAll}\n\nrm -rf .");
        Sandbox.Runs.ShouldBeEmpty();
        (await RecordAsync(asked.TurnId)).Status.ShouldBe(TurnStatus.AwaitingApproval);

        // One danger in a person's own workspace: it may be allowed for the turn, or always, for that one rule.
        var need = (await NeedAsync(await ContextAsync(fam.PJThread, fam.Jeff, fam.Jeff), Command("rm -rf ."))).ShouldNotBeNull();
        need.Failure.ShouldBeNull();
        need.TurnKey.ShouldBe("danger:delete-all");
        need.StandingKey.ShouldBe("danger:delete-all");
        need.TurnLabel.ShouldBe("Delete everything in the workspace, for any command in the rest of this reply");
        need.StandingLabel.ShouldBe("Delete everything in the workspace (in your own workspaces, with any agent)");
    }

    /// <summary>
    /// Merging with gh waits for the asker like any danger: alone in a person's own workspace it may be allowed for the turn or always, for
    /// that one rule; in a room's it may be allowed for the turn and never always.
    /// </summary>
    [Fact]
    public async Task merging_with_gh_asks_and_is_widened_always_only_in_a_persons_own_workspace()
    {
        var fam = await FamilyAsync();

        var asked = (await AskAsync(fam.Jeff, fam.PJThread, Command("gh pr merge 7 --squash"))).ShouldNotBeNull();

        asked.Reason.ShouldBe("This merges into a branch on the remote.\n\ngh pr merge 7 --squash");
        Sandbox.Runs.ShouldBeEmpty();
        var own = (await NeedAsync(await ContextAsync(fam.PJThread, fam.Jeff, fam.Jeff), Command("gh pr merge 7"))).ShouldNotBeNull();
        (own.TurnKey, own.StandingKey).ShouldBe(("danger:gh-merge", "danger:gh-merge"));
        own.TurnLabel.ShouldBe("Merge on the remote, for any command in the rest of this reply");
        own.StandingLabel.ShouldBe("Merge on the remote (in your own workspaces, with any agent)");
        var room = (await NeedAsync(await ContextAsync(fam.GThread, fam.Jeff, fam.Jeff, fam.Amanda), Command("gh pr merge 7"))).ShouldNotBeNull();
        (room.TurnKey, room.StandingKey).ShouldBe(("danger:gh-merge", null));
    }

    [Fact]
    public async Task a_command_with_two_dangers_names_both_and_is_widened_only_in_a_persons_own_workspace_when_neither_is_a_floor_rule()
    {
        var fam = await FamilyAsync();
        const string command = "rm -rf . && git push --force";
        var own = await ContextAsync(fam.PJThread, fam.Jeff, fam.Jeff);

        var asked = (await AskAsync(fam.Jeff, fam.PJThread, Command(command))).ShouldNotBeNull();

        asked.Reason.ShouldBe($"{DeleteAll}\n{ForcePush}\n\n{command}");
        Sandbox.Runs.ShouldBeEmpty();
        // delete-all and force-push never share an allowance with another rule: once, as before.
        var floor = (await NeedAsync(own, Command(command))).ShouldNotBeNull();
        floor.Reason.ShouldBe(asked.Reason);
        (floor.TurnKey, floor.StandingKey, floor.StandingLabel).ShouldBe((null, null, null));

        // Deleting what is on the remote is a floor rule too: with another danger it is asked each time, however the other is allowed.
        var remote = (await NeedAsync(own, Command("git clean -fd && git push origin --delete main"))).ShouldNotBeNull();
        remote.Reason.ShouldStartWith("This can delete branches or tags on the remote.\nThis deletes untracked files.\n\n");
        (remote.TurnKey, remote.StandingKey, remote.StandingLabel).ShouldBe((null, null, null));

        // So are merging, deleting and publishing with gh.
        foreach (var (gh, reason) in new[]
                 {
                     ("gh pr merge 1", "This merges into a branch on the remote."),
                     ("gh release delete v1", "This deletes something on the remote."),
                     ("gh repo delete o/r", "This deletes or archives a repository, or can."),
                     ("gh repo edit --visibility public", "This makes a repository public."),
                 })
        {
            var shared = (await NeedAsync(own, Command(gh + " && git clean -fd"))).ShouldNotBeNull();
            shared.Reason.ShouldStartWith(reason + "\nThis deletes untracked files.\n\n");
            (shared.TurnKey, shared.StandingKey, shared.StandingLabel).ShouldBe((null, null, null), gh);
        }

        // Two ordinary dangers in his own workspace: the card offers what a one-danger card does, for the two together.
        const string tidy = "git reset --hard && git clean -fd";
        var together = (await NeedAsync(own, Command(tidy))).ShouldNotBeNull();
        (together.TurnKey, together.StandingKey).ShouldBe(("danger:clean+danger:reset-hard", "danger:clean+danger:reset-hard"));
        together.TurnLabel.ShouldBe("Throw away uncommitted changes, delete untracked files, all together, for any command in the rest of this reply");
        together.StandingLabel.ShouldBe("Throw away uncommitted changes, delete untracked files (all together, in your own workspaces, with any agent)");
        // In a room's workspace they are still approved once.
        var inRoom = (await NeedAsync(await ContextAsync(fam.GThread, fam.Jeff, fam.Jeff, fam.Amanda), Command(tidy))).ShouldNotBeNull();
        (inRoom.TurnKey, inRoom.StandingKey).ShouldBe((null, null));
    }

    [Fact]
    public async Task the_card_shows_the_whole_command()
    {
        var fam = await FamilyAsync();
        var lines = Enumerable.Range(1, 200).Select(i => $"echo line {i:D4} of the build").ToList();
        var command = string.Join("\n", lines) + "\ngit push --force";
        command.Length.ShouldBeGreaterThan(3_000);

        var asked = (await AskAsync(fam.Jeff, fam.PJThread, Command(command))).ShouldNotBeNull();

        asked.Reason.ShouldStartWith(ForcePush + "\n\n");
        asked.Reason.ShouldEndWith("\ngit push --force");
        asked.Reason.ShouldContain(command);
        var card = (await CardsAsync(fam.Jeff, fam.PJThread)).Cards.ShouldHaveSingleItem();
        card.GetProperty("reason").GetString().ShouldBe(asked.Reason);
    }

    [Fact]
    public async Task a_dangerous_command_too_long_to_show_is_failed_not_asked()
    {
        var fam = await FamilyAsync();
        // Bash code is stdin, which may be far longer than a command; a card must still show all of it.
        var code = new string('#', SandboxLimits.MaxCommandBytes) + "\nrm -rf .";

        (await AskAsync(fam.Jeff, fam.PJThread, Code("bash", code), tool: "execute_code")).ShouldBeNull();

        var result = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        result.Outcome.ShouldBe(ToolOutcome.Failed);
        result.Content.ShouldBe("This code needs approval and is too long to be shown in full: keep it under 32,000 bytes.");
        Sandbox.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task in_a_private_workspace_only_its_person_approves()
    {
        var fam = await FamilyAsync();
        var asked = (await AskAsync(fam.Jeff, fam.PJThread, Command("git reset --hard"))).ShouldNotBeNull();
        asked.Target.ShouldBe($"person:{fam.Jeff}");
        Can((await CardsAsync(fam.Jeff, fam.PJThread)).Cards.ShouldHaveSingleItem()).ShouldBe((true, true));
        // Amanda is not in Jeff's room, so through the API she cannot even see the card.
        (await CardsAsync(fam.Amanda, fam.PJThread)).Status.ShouldBe(404);

        // The rule itself, for the one way she could meet it: an admin, in the room and in the audience. The card is
        // the one stored, and only who she is and where she sits are changed.
        PendingApproval stored;
        await using (var q = f.Query())
            stored = (await q.LoadAsync<ConversationThread>(fam.PJThread))!.PendingApprovals.Values.ShouldHaveSingleItem();
        stored.Target.ShouldBe(asked.Target);
        stored.Audience.Add(fam.Amanda);
        OrgSnapshot now;
        await using (var scope = f.Host.Services.CreateAsyncScope())
            now = await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(await OrgIdAsync(fam.PJThread)), default);
        var people = new Dictionary<PersonId, OrgRole>(now.People) { [new PersonId(fam.Amanda)] = OrgRole.Admin };
        var rooms = new Dictionary<RoomId, IReadOnlySet<PersonId>>(now.RoomMembers)
        {
            [new RoomId(fam.PJ)] = new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) },
        };
        var org = now with { People = people, RoomMembers = rooms };

        ApprovalAuthority.For(new PersonId(fam.Amanda), stored, new RoomId(fam.PJ), org).ShouldBe((false, true));
        ApprovalAuthority.For(new PersonId(fam.Jeff), stored, new RoomId(fam.PJ), org).ShouldBe((true, true));

        (await DecideAsync(fam.Amanda, fam.PJThread, asked, "grant")).ShouldBe(404);
        Sandbox.Runs.ShouldBeEmpty();
    }

    private async Task<Guid> OrgIdAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(thread))!.OrgId;
    }

    [Fact]
    public async Task in_the_room_workspace_the_asker_or_an_admin_in_the_room_approves()
    {
        var fam = await FamilyAsync();
        var sam = (await f.AddPersonAsync(fam.Jeff, "Sam")).PersonId;
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new[] { fam.Jeff, fam.Amanda, sam }).ToUrl($"/api/rooms/{fam.G}/people"); s.StatusCodeShouldBe(204); });

        var asked = (await AskAsync(fam.Amanda, fam.GThread, Command("git clean -fd"))).ShouldNotBeNull();

        asked.Target.ShouldBe($"room:{fam.G}");
        Can((await CardsAsync(fam.Amanda, fam.GThread)).Cards.ShouldHaveSingleItem()).ShouldBe((true, true));
        Can((await CardsAsync(fam.Jeff, fam.GThread)).Cards.ShouldHaveSingleItem()).ShouldBe((true, true));
        Can((await CardsAsync(sam, fam.GThread)).Cards.ShouldHaveSingleItem()).ShouldBe((false, false));
        (await DecideAsync(sam, fam.GThread, asked, "grant")).ShouldBe(403);
        Sandbox.Runs.ShouldBeEmpty();

        // In a room's workspace the danger may be allowed for the turn, never always (call 14).
        var need = (await NeedAsync(await ContextAsync(fam.GThread, fam.Amanda, fam.Jeff, fam.Amanda, sam), Command("git clean -fd"))).ShouldNotBeNull();
        need.Target.ShouldBe(Meshstead.Scope.Room(new RoomId(fam.G)));
        need.TurnKey.ShouldBe("danger:clean");
        need.StandingKey.ShouldBeNull();
        need.StandingLabel.ShouldBeNull();

        (await DecideAsync(fam.Jeff, fam.GThread, asked, "grant")).ShouldBe(204);
        Sandbox.Runs.ShouldHaveSingleItem().Workspace.ShouldBe(WorkspaceKey.ForRoom(fam.G, "jules"));
    }

    [Fact]
    public async Task approved_it_runs_once_with_the_turns_checkpoint()
    {
        var fam = await FamilyAsync();
        Sandbox.OnRun = (_, _) => new RunResult(0, "gone", "", RunEnd.Exited, false);
        var asked = (await AskAsync(fam.Jeff, fam.PJThread, Command("rm -rf ."))).ShouldNotBeNull();

        (await DecideAsync(fam.Jeff, fam.PJThread, asked, "grant")).ShouldBe(204);
        (await DecideAsync(fam.Jeff, fam.PJThread, asked, "grant")).ShouldNotBe(204);

        var (workspace, request) = Sandbox.Runs.ShouldHaveSingleItem();
        workspace.ShouldBe(WorkspaceKey.ForPerson(fam.Jeff, "jules"));
        request.Command.ShouldBe("rm -rf .");
        request.Checkpoint.ShouldBe(CheckpointId.ForTurn(asked.TurnId));
        var events = await f.ThreadEventsAsync(fam.PJThread);
        events.OfType<ToolCallCompleted>().ShouldHaveSingleItem().Content.ShouldBe("exit 0\nNetwork: no connections.\ngone");
        events.OfType<TurnCompleted>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task denied_it_never_runs()
    {
        var fam = await FamilyAsync();
        var asked = (await AskAsync(fam.Jeff, fam.PJThread, Command("chmod -R 777 ."))).ShouldNotBeNull();
    }

    [Fact]
    public async Task dangerous_bash_in_execute_code_asks_and_python_does_not()
    {
        var fam = await FamilyAsync();
        const string bash = "cd /workspace\nrm -rf .";

        var asked = (await AskAsync(fam.Jeff, fam.PJThread, Code("bash", bash), tool: "execute_code")).ShouldNotBeNull();

        asked.Tool.ShouldBe("execute_code");
        asked.Target.ShouldBe($"person:{fam.Jeff}");
        asked.Reason.ShouldBe($"{DeleteAll}\n\n{bash}");
        Sandbox.Runs.ShouldBeEmpty();
        (await DecideAsync(fam.Jeff, fam.PJThread, asked, "deny")).ShouldBe(204);

        // The accepted gap: only bash is checked. Python whose text the rules do match runs without asking.
        var thread = await f.StartThreadAsync(fam.Jeff, fam.PJ);
        const string python = "import subprocess\nsubprocess.run('git push --force', shell=True)";
        DangerousCommands.Check(python).ShouldHaveSingleItem().Id.ShouldBe("force-push");
        (await AskAsync(fam.Jeff, thread, Code("python", python), tool: "execute_code")).ShouldBeNull();
        var (_, request) = Sandbox.Runs.ShouldHaveSingleItem();
        (request.Command, request.Stdin).ShouldBe(("python3 -P -", python));
    }
}
