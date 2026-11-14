using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Orgs;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// <c>read_file</c>, <c>write_file</c> and <c>list_files</c> through the host: <see cref="ExecuteTool"/> in,
/// <see cref="ToolExecuted"/> out, with <see cref="FakeSandbox"/> as the sandbox. They act on the turn's workspace and
/// nothing a model sends can name another one; a path that leaves the workspace is refused before the sandbox is asked.
/// </summary>
[Collection("meshstead")]
public class FileToolTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly string[] AgentTools = ["list_files", "read_file", "write_file"];

    private FakeSandbox Sandbox => f.Sandbox;

    private Task<Family> FamilyAsync() => f.FamilyAsync(provider: "fake", tools: AgentTools);

    private async Task<Guid> OrgAsync(Guid thread)
    {
        await using var q = f.Query();
        return (await q.LoadAsync<ConversationThread>(thread))!.OrgId;
    }

    private static ExecuteTool Call(Guid org, Guid room, Guid thread, Guid speaker, Guid[] audience, string tool, string args,
        Guid? turn = null, string callId = "c1", DateTimeOffset? startBy = null)
    {
        var t = turn ?? Guid.NewGuid();
        return new ExecuteTool(thread, t, 1, new ToolCall(callId, tool, args),
            new TurnContextWire(org, room, thread, speaker, [.. audience], "jules", t),
            startBy ?? DateTimeOffset.UtcNow.AddMinutes(1), BudgetSeconds: 210);
    }

    /// <summary>A call by Jeff, alone in his private room.</summary>
    private async Task<ExecuteTool> PrivateAsync(Family fam, string tool, string args, Guid? turn = null, string callId = "c1",
        DateTimeOffset? startBy = null) =>
        Call(await OrgAsync(fam.PJThread), fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], tool, args, turn, callId, startBy);

    /// <summary>A call by <paramref name="speaker"/> in the family room: Jeff and Amanda are listening, so it is the room's workspace.</summary>
    private async Task<ExecuteTool> SharedRoomAsync(Family fam, Guid speaker, string tool, string args) =>
        Call(await OrgAsync(fam.GThread), fam.G, fam.GThread, speaker, [.. new[] { fam.Jeff, fam.Amanda, speaker }.Distinct()], tool, args);

    private async Task<ToolExecuted> ExecutedAsync(ExecuteTool cmd)
    {
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .Where(m => m is ToolExecuted or ToolApprovalNeeded).Distinct().ShouldHaveSingleItem().ShouldBeOfType<ToolExecuted>();
    }

    private static string Path(string path) => JsonSerializer.Serialize(new { path });
    private static string Write(string path, string content) => JsonSerializer.Serialize(new { path, content });

    /// <summary>Every read or listing the sandbox was asked for: its workspace and the path it was given.</summary>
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

    private static string JeffsKey(Family fam) => WorkspaceKey.ForPerson(fam.Jeff, "jules");

    private void Put(string workspace, string path, string text)
    {
        if (!Sandbox.Files.TryGetValue(workspace, out var files)) Sandbox.Files[workspace] = files = new();
        files[path] = text;
    }

    private static string Lines(int from, int to) => string.Join("\n", Enumerable.Range(from, to - from + 1).Select(i => $"line {i}"));

    [Fact]
    public async Task a_file_written_in_one_turn_reads_back_in_the_next()
    {
        var fam = await FamilyAsync();
        f.Model.Reply = _ => "done";
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "write_file", Write("notes/todo.txt", "buy milk\nbuy eggs"))]));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "@jules write it down");
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "read_file", Path("notes/todo.txt"))]));
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "@jules what did I say?");

        var results = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ToList();

        results.Count.ShouldBe(2);
        results[0].Outcome.ShouldBe(ToolOutcome.Succeeded);
        results[0].Content.ShouldBe("Wrote notes/todo.txt (17 characters).");
        results[1].Outcome.ShouldBe(ToolOutcome.Succeeded);
        results[1].Content.ShouldBe("buy milk\nbuy eggs");
        results[1].Scope.ShouldBe($"person:{fam.Jeff}");
        Sandbox.Files.Keys.ShouldBe([JeffsKey(fam)]);
    }

    [Fact]
    public async Task amanda_cannot_read_jeffs_file_by_any_path()
    {
        var fam = await FamilyAsync();
        var pa = await f.PrivateRoomAsync(fam.Amanda);
        var paThread = await f.StartThreadAsync(fam.Amanda, pa);
        var paOrg = await OrgAsync(paThread);
        (await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("notes.txt", "jeff's secret")))).Outcome.ShouldBe(ToolOutcome.Succeeded);
        var seen = Seen();
        var amandas = WorkspaceKey.ForPerson(fam.Amanda, "jules");

        async Task<ToolExecuted> AmandaReads(string args, string callId) =>
            await ExecutedAsync(Call(paOrg, pa, paThread, fam.Amanda, [fam.Amanda], "read_file", args, callId: callId));

        // Her own folder has no such file, and an argument naming Jeff's workspace changes nothing.
        var plain = await AmandaReads($$"""{"path":"notes.txt","workspace":"{{JeffsKey(fam)}}","person":"{{fam.Jeff}}"}""", "c1");
        var up = await AmandaReads(Path("../notes.txt"), "c2");
        var across = await AmandaReads(Path($"../{JeffsKey(fam)}/notes.txt"), "c3");

        plain.Outcome.ShouldBe(ToolOutcome.Failed);
        plain.Content.ShouldBe("There is no file at notes.txt.");
        up.Outcome.ShouldBe(ToolOutcome.Failed);
        up.Content.ShouldBe("The path can't go above the workspace.");
        across.Outcome.ShouldBe(ToolOutcome.Failed);
        across.Content.ShouldBe("The path can't go above the workspace.");
        // Of the three, only the first was ever asked of the sandbox, and in her workspace.
        seen.ShouldBe([(amandas, "notes.txt")]);
        foreach (var result in new[] { plain, up, across }) result.Content.ShouldNotContain("secret");
    }

    [Theory]
    [InlineData("read_file", "../secret", "The path can't go above the workspace.")]
    [InlineData("read_file", "a/../../secret", "The path can't go above the workspace.")]
    [InlineData("read_file", "/etc/passwd", "The path must be inside the workspace: give it without a leading slash.")]
    [InlineData("read_file", "~/notes.txt", "The path must be inside the workspace: give it without a leading slash.")]
    [InlineData("read_file", "a\\b", "The path has a character that isn't allowed.")]
    [InlineData("read_file", "a\0b", "The path has a character that isn't allowed.")]
    [InlineData("write_file", "a\0b", "The path has a character that isn't allowed.")]
    [InlineData("list_files", "a\0b", "The path has a character that isn't allowed.")]
    [InlineData("write_file", "../escape.txt", "The path can't go above the workspace.")]
    [InlineData("write_file", "/etc/cron.d/job", "The path must be inside the workspace: give it without a leading slash.")]
    [InlineData("list_files", "..", "The path can't go above the workspace.")]
    [InlineData("list_files", "/", "The path must be inside the workspace: give it without a leading slash.")]
    public async Task a_path_above_the_workspace_never_reaches_the_sandbox(string tool, string path, string message)
    {
        var fam = await FamilyAsync();
        var seen = Seen();
        var args = tool == "write_file" ? Write(path, "x") : Path(path);

        var reply = await ExecutedAsync(await PrivateAsync(fam, tool, args));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe(message);
        // The readers answer in the workspace's scope; a write that can't go ahead is declined by the handler before it is run.
        if (tool != "write_file") reply.Scope.ShouldBe($"person:{fam.Jeff}");
        seen.ShouldBeEmpty();
        Sandbox.Files.ShouldBeEmpty();
        Sandbox.Checkpoints.ShouldBeEmpty();
        Sandbox.Runs.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("list_files", "-delete")]
    [InlineData("list_files", "src/-rf")]
    [InlineData("read_file", "-n")]
    [InlineData("write_file", "-o/x")]
    public async Task a_path_starting_with_a_dash_never_reaches_the_sandbox(string tool, string path)
    {
        var fam = await FamilyAsync();
        Put(JeffsKey(fam), "keep.txt", "kept");
        var seen = Seen();
        var args = tool == "write_file" ? Write(path, "x") : Path(path);

        var reply = await ExecutedAsync(await PrivateAsync(fam, tool, args));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("The path can't start with a dash.");
        seen.ShouldBeEmpty();
        Sandbox.Files[JeffsKey(fam)].Keys.ShouldBe(["keep.txt"]);
        Sandbox.Checkpoints.ShouldBeEmpty();
        Sandbox.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task reading_a_binary_file_says_so()
    {
        var fam = await FamilyAsync();
        Put(JeffsKey(fam), "logo.png", "\u0089PNG");
        Sandbox.MarkBinary(JeffsKey(fam), "logo.png");

        var reply = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("logo.png")));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldBe("logo.png is not text (4 bytes).");
    }

    [Fact]
    public async Task reading_a_file_that_is_not_there_is_failed()
    {
        var fam = await FamilyAsync();

        var reply = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("./sub//missing.txt")));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("There is no file at sub/missing.txt.");
    }

    [Fact]
    public async Task a_long_file_is_read_in_pages()
    {
        var fam = await FamilyAsync();
        Put(JeffsKey(fam), "log.txt", Lines(1, 1000));

        var first = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("log.txt")));
        var second = await ExecutedAsync(await PrivateAsync(fam, "read_file", """{"path":"log.txt","start_line":401}""", callId: "c2"));
        var last = await ExecutedAsync(await PrivateAsync(fam, "read_file", """{"path":"log.txt","start_line":951,"max_lines":2000}""", callId: "c3"));
        var small = await ExecutedAsync(await PrivateAsync(fam, "read_file", """{"path":"log.txt","start_line":10,"max_lines":2}""", callId: "c4"));

        first.Content.ShouldBe(Lines(1, 400) + "\n[lines 1–400 of 1000]");
        second.Content.ShouldStartWith("line 401\n");
        second.Content.ShouldBe(Lines(401, 800) + "\n[lines 401–800 of 1000]");
        last.Content.ShouldBe(Lines(951, 1000) + "\n[lines 951–1000 of 1000]");
        small.Content.ShouldBe("line 10\nline 11\n[lines 10–11 of 1000]");
    }

    [Fact]
    public async Task a_file_that_fits_is_given_whole_without_a_range_line()
    {
        var fam = await FamilyAsync();
        // The final newline ends the last line; it does not start another.
        Put(JeffsKey(fam), "three.txt", "a\nb\nc\n");
        Put(JeffsKey(fam), "empty.txt", "");
        Put(JeffsKey(fam), "exact.txt", Lines(1, 400));

        var three = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("three.txt")));
        var empty = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("empty.txt"), callId: "c2"));
        var exact = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("exact.txt"), callId: "c3"));
        var tail = await ExecutedAsync(await PrivateAsync(fam, "read_file", """{"path":"three.txt","start_line":3}""", callId: "c4"));

        three.Content.ShouldBe("a\nb\nc");
        empty.Outcome.ShouldBe(ToolOutcome.Succeeded);
        empty.Content.ShouldBe("(empty file)");
        exact.Content.ShouldBe(Lines(1, 400));
        tail.Content.ShouldBe("c\n[lines 3–3 of 3]");
    }

    [Fact]
    public async Task a_file_the_sandbox_cut_is_read_only_as_far_as_it_goes()
    {
        var fam = await FamilyAsync();
        // 1,200,000 bytes in the file; the sandbox gave the first part, ending in the middle of line 4.
        Put(JeffsKey(fam), "big.log", "one\ntwo\nthree\nfou");
        Sandbox.MarkCut(JeffsKey(fam), "big.log", 1_200_000);

        var reply = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("big.log")));
        var past = await ExecutedAsync(await PrivateAsync(fam, "read_file", """{"path":"big.log","start_line":4}""", callId: "c2"));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldBe("one\ntwo\nthree\n[lines 1–3; only the first 1,000,000 of its 1,200,000 bytes can be read]");
        past.Outcome.ShouldBe(ToolOutcome.Failed);
        past.Content.ShouldBe("There is no line 4 in the first 1,000,000 bytes of the file.");
    }

    [Theory]
    [InlineData("{}", "Give the path of the file in \"path\".")]
    [InlineData("""{"path":"  "}""", "Give the path of the file in \"path\".")]
    [InlineData("""{"path":7}""", "Give the path of the file in \"path\".")]
    [InlineData("""{"path":"."}""", "Give the path of the file in \"path\".")]
    [InlineData("""{"path":"a.txt","start_line":0}""", "\"start_line\" must be a whole number from 1.")]
    [InlineData("""{"path":"a.txt","start_line":-3}""", "\"start_line\" must be a whole number from 1.")]
    [InlineData("""{"path":"a.txt","start_line":1.5}""", "\"start_line\" must be a whole number from 1.")]
    [InlineData("""{"path":"a.txt","start_line":"2"}""", "\"start_line\" must be a whole number from 1.")]
    [InlineData("""{"path":"a.txt","max_lines":0}""", "\"max_lines\" must be from 1 to 2,000.")]
    [InlineData("""{"path":"a.txt","max_lines":2001}""", "\"max_lines\" must be from 1 to 2,000.")]
    [InlineData("""{"path":"a.txt","max_lines":"5"}""", "\"max_lines\" must be from 1 to 2,000.")]
    [InlineData("""{"path":"a.txt","max_lines":1.5}""", "\"max_lines\" must be from 1 to 2,000.")]
    public async Task read_file_arguments_that_will_not_do_are_failed_before_the_sandbox(string args, string message)
    {
        var fam = await FamilyAsync();
        Put(JeffsKey(fam), "a.txt", "a\nb");
        var seen = Seen();

        var reply = await ExecutedAsync(await PrivateAsync(fam, "read_file", args));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe(message);
        seen.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_start_line_past_the_end_says_how_long_the_file_is()
    {
        var fam = await FamilyAsync();
        Put(JeffsKey(fam), "a.txt", "a\nb\nc");

        var reply = await ExecutedAsync(await PrivateAsync(fam, "read_file", """{"path":"a.txt","start_line":10}"""));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("There is no line 10: the file has 3 lines.");
    }

    [Fact]
    public async Task a_guest_cannot_write_but_can_read_the_rooms_files()
    {
        var fam = await FamilyAsync();
        var room = WorkspaceKey.ForRoom(fam.G);
        (await ExecutedAsync(await SharedRoomAsync(fam, fam.Jeff, "write_file", Write("plan.txt", "pizza on friday")))).Outcome
            .ShouldBe(ToolOutcome.Succeeded);

        var write = await ExecutedAsync(await SharedRoomAsync(fam, fam.Gus, "write_file", Write("plan.txt", "defaced")));
        var read = await ExecutedAsync(await SharedRoomAsync(fam, fam.Gus, "read_file", Path("plan.txt")));
        var list = await ExecutedAsync(await SharedRoomAsync(fam, fam.Gus, "list_files", "{}"));

        write.Outcome.ShouldBe(ToolOutcome.Failed);
        write.Content.ShouldBe("Guests can't use the workspace.");
        Sandbox.Files[room]["plan.txt"].ShouldBe("pizza on friday");
        read.Outcome.ShouldBe(ToolOutcome.Succeeded);
        read.Content.ShouldBe("pizza on friday");
        read.Scope.ShouldBe($"room:{fam.G}");
        list.Outcome.ShouldBe(ToolOutcome.Succeeded);
        list.Content.ShouldBe("plan.txt  15");
    }

    [Fact]
    public async Task listing_shows_folders_first()
    {
        var fam = await FamilyAsync();
        var key = JeffsKey(fam);
        Put(key, "b.txt", "bee");
        Put(key, "a.txt", "hello");
        Put(key, "Z.md", "");
        Sandbox.AddEntry(key, "src", "dir");
        Sandbox.AddEntry(key, "docs", "dir");

        var reply = await ExecutedAsync(await PrivateAsync(fam, "list_files", "{}"));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldBe("docs/\nsrc/\nZ.md  0\na.txt  5\nb.txt  3");
        reply.Scope.ShouldBe($"person:{fam.Jeff}");
    }

    [Fact]
    public async Task a_link_and_anything_else_in_a_listing_is_named_for_what_it_is()
    {
        var fam = await FamilyAsync();
        var key = JeffsKey(fam);
        Put(key, "a.txt", "x");
        Sandbox.AddEntry(key, "latest", "link");
        Sandbox.AddEntry(key, "pipe", "other");

        var reply = await ExecutedAsync(await PrivateAsync(fam, "list_files", Path(".")));

        reply.Content.ShouldBe("a.txt  1\nlatest (link)\npipe (other)");
    }

    [Fact]
    public async Task an_empty_folder_and_a_missing_one_and_a_cut_listing_are_each_said()
    {
        var fam = await FamilyAsync();
        var key = JeffsKey(fam);
        var missing = await ExecutedAsync(await PrivateAsync(fam, "list_files", Path("nope")));
        Sandbox.Files[key] = new();
        var empty = await ExecutedAsync(await PrivateAsync(fam, "list_files", "{}", callId: "c2"));
        Put(key, "a.txt", "x");
        Sandbox.ListCut = true;
        var cut = await ExecutedAsync(await PrivateAsync(fam, "list_files", "{}", callId: "c3"));

        missing.Outcome.ShouldBe(ToolOutcome.Failed);
        missing.Content.ShouldBe("There is no folder at nope.");
        empty.Outcome.ShouldBe(ToolOutcome.Succeeded);
        empty.Content.ShouldBe("(empty)");
        cut.Content.ShouldBe("a.txt  1\n[first 1 entry]");
    }

    [Fact]
    public async Task a_path_that_is_not_text_is_failed_for_list_files()
    {
        var fam = await FamilyAsync();
        var seen = Seen();

        var reply = await ExecutedAsync(await PrivateAsync(fam, "list_files", """{"path":5}"""));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("\"path\" must be text.");
        seen.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_listening_turn_is_offered_write_file_as_a_named_turn_is()
    {
        var fam = await FamilyAsync();
        await f.PostAndWaitAsync(fam.Jeff, fam.GThread, "@jules hi");
        f.Model.SendMessage = _ => null;

        await f.PostAndWaitAsync(fam.Amanda, fam.GThread, "how about 4?");

        (await f.ThreadEventsAsync(fam.GThread)).OfType<TurnStarted>().Last().Mode.ShouldBe(TurnMode.Optional);
        // An engaged agent's listening turn may change files too: it is offered what the named turn was, and the two signals.
        f.Model.OfferedTools[0].Select(t => t.Name).ShouldBe([.. AgentTools, "artifact_read"], ignoreOrder: true);
        f.Model.OfferedTools[1].Select(t => t.Name).ShouldBe([.. AgentTools, "artifact_read", "send_message", "stay_quiet"], ignoreOrder: true);
    }

    [Fact]
    public async Task writing_carries_the_turns_checkpoint_and_reading_carries_none()
    {
        var fam = await FamilyAsync();
        var key = JeffsKey(fam);
        var (first, next, reading) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        var one = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("a.txt", "A"), turn: first, callId: "c1"));
        var two = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("b.txt", "B"), turn: first, callId: "c2"));
        await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("a.txt", "A2"), turn: next, callId: "c1"));
        await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("a.txt"), turn: reading, callId: "c1"));
        await ExecutedAsync(await PrivateAsync(fam, "list_files", "{}", turn: reading, callId: "c2"));

        // One checkpoint per turn that changed the workspace, taken before that turn's first change.
        Sandbox.Checkpoints[key].Keys.ShouldBe([CheckpointId.ForTurn(first), CheckpointId.ForTurn(next)], ignoreOrder: true);
        Sandbox.Checkpoints[key][CheckpointId.ForTurn(first)].ShouldBeEmpty();
        Sandbox.Checkpoints[key][CheckpointId.ForTurn(next)].Keys.ShouldBe(["a.txt", "b.txt"], ignoreOrder: true);
        Sandbox.Checkpoints[key].ShouldNotContainKey(CheckpointId.ForTurn(reading));
        // Reads never go through a command, which is how a checkpoint would be taken.
        Sandbox.Runs.ShouldBeEmpty();
        one.Content.ShouldBe("Wrote a.txt (1 character).");
        two.Content.ShouldBe("Wrote b.txt (1 character).");
    }

    [Fact]
    public async Task a_write_says_when_its_undo_point_is_missing_or_was_taken_while_busy()
    {
        var fam = await FamilyAsync();

        Sandbox.CheckpointsFail = true;
        var failed = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("a.txt", "abc")));
        Sandbox.CheckpointsFail = false;
        Sandbox.CheckpointsBusy = true;
        var busy = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("b.txt", "abcd")));

        failed.Outcome.ShouldBe(ToolOutcome.Succeeded);
        failed.Content.ShouldBe("Wrote a.txt (3 characters).\n[No undo point could be made for this turn.]");
        busy.Content.ShouldBe("Wrote b.txt (4 characters).\n[The undo point was taken while another command was running.]");
    }

    [Fact]
    public async Task writing_replaces_the_whole_file_and_counts_characters_not_bytes()
    {
        var fam = await FamilyAsync();
        Put(JeffsKey(fam), "a.txt", "old old old old");

        var reply = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("a.txt", "héllo")));
        var empty = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("empty.txt", ""), callId: "c2"));

        reply.Content.ShouldBe("Wrote a.txt (5 characters).");
        Sandbox.Files[JeffsKey(fam)]["a.txt"].ShouldBe("héllo");
        // An empty "content" is a file with nothing in it, not a missing argument.
        empty.Outcome.ShouldBe(ToolOutcome.Succeeded);
        empty.Content.ShouldBe("Wrote empty.txt (0 characters).");
        Sandbox.Files[JeffsKey(fam)]["empty.txt"].ShouldBe("");
    }

    [Theory]
    [InlineData("{}", "Give the path of the file in \"path\".")]
    [InlineData("""{"content":"x"}""", "Give the path of the file in \"path\".")]
    [InlineData("""{"path":"","content":"x"}""", "Give the path of the file in \"path\".")]
    [InlineData("""{"path":"./","content":"x"}""", "Give the path of the file in \"path\".")]
    [InlineData("""{"path":"a.txt"}""", "Give the text to write in \"content\".")]
    [InlineData("""{"path":"a.txt","content":null}""", "Give the text to write in \"content\".")]
    [InlineData("""{"path":"a.txt","content":5}""", "Give the text to write in \"content\".")]
    public async Task a_write_without_a_path_or_content_is_failed(string args, string message)
    {
        var fam = await FamilyAsync();

        var reply = await ExecutedAsync(await PrivateAsync(fam, "write_file", args));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe(message);
        Sandbox.Files.ShouldBeEmpty();
        Sandbox.Checkpoints.ShouldBeEmpty();
    }


    [Fact]
    public async Task a_character_outside_the_basic_plane_is_counted_once()
    {
        var fam = await FamilyAsync();

        // Four UTF-16 units, three characters.
        var reply = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("emoji.txt", "a\U0001F600b")));

        reply.Content.ShouldBe("Wrote emoji.txt (3 characters).");
        Sandbox.Files[JeffsKey(fam)]["emoji.txt"].ShouldBe("a\U0001F600b");
    }

    [Fact]
    public async Task a_listing_cut_short_of_the_cap_says_how_many_entries_it_has()
    {
        var fam = await FamilyAsync();
        var key = JeffsKey(fam);
        Put(key, "a.txt", "x");
        Put(key, "b.txt", "x");
        Put(key, "c.txt", "x");
        // The sandbox's output cap stopped the listing early: three entries, not a thousand.
        Sandbox.ListCut = true;

        var few = await ExecutedAsync(await PrivateAsync(fam, "list_files", "{}"));
        for (var i = 0; i < SandboxLimits.MaxEntries; i++) Put(key, $"f{i:D4}.txt", "");
        var capped = await ExecutedAsync(await PrivateAsync(fam, "list_files", "{}", callId: "c2"));

        few.Content.ShouldBe("a.txt  1\nb.txt  1\nc.txt  1\n[first 3 entries]");
        var lines = capped.Content.Split('\n');
        lines[^1].ShouldBe("[first 1,003 entries]");
        // At the cap itself the line reads as the brief gives it.
        var atCap = Enumerable.Range(0, SandboxLimits.MaxEntries).ToDictionary(i => $"g{i:D4}.txt", _ => "");
        Sandbox.Files[key] = atCap;
        var exact = await ExecutedAsync(await PrivateAsync(fam, "list_files", "{}", callId: "c3"));
        exact.Content.Split('\n')[^1].ShouldBe("[first 1,000 entries]");
    }

    [Fact]
    public async Task a_cut_file_with_no_newline_is_read_as_the_one_line_it_is()
    {
        var fam = await FamilyAsync();
        // The sandbox's first bytes of a long line: there is no earlier line to fall back on, so this is what can be read.
        Put(JeffsKey(fam), "minified.js", "var a=1;var b=2;var c=");
        Sandbox.MarkCut(JeffsKey(fam), "minified.js", 3_000_000);

        var reply = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("minified.js")));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldBe("var a=1;var b=2;var c=\n[lines 1–1; only the first 1,000,000 of its 3,000,000 bytes can be read]");
    }

    [Fact]
    public async Task a_windows_file_is_read_without_its_carriage_returns()
    {
        var fam = await FamilyAsync();
        Put(JeffsKey(fam), "dos.txt", "one\r\ntwo\r\nthree\r\n");
        Put(JeffsKey(fam), "mixed.txt", "unix\ndos\r\nlast");

        var dos = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("dos.txt")));
        var paged = await ExecutedAsync(await PrivateAsync(fam, "read_file", """{"path":"dos.txt","start_line":2,"max_lines":1}""", callId: "c2"));
        var mixed = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("mixed.txt"), callId: "c3"));

        dos.Content.ShouldBe("one\ntwo\nthree");
        paged.Content.ShouldBe("two\n[lines 2–2 of 3]");
        mixed.Content.ShouldBe("unix\ndos\nlast");
    }

    [Fact]
    public async Task an_encoded_dot_dot_is_only_a_file_name_in_the_workspace()
    {
        var fam = await FamilyAsync();
        var seen = Seen();

        var reply = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("%2e%2e/%2E%2E/notes.txt")));

        // Nothing decodes a path: this names a folder called "%2e%2e" inside Jeff's own workspace, which is not there.
        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("There is no file at %2e%2e/%2E%2E/notes.txt.");
        seen.ShouldBe([(JeffsKey(fam), "%2e%2e/%2E%2E/notes.txt")]);
    }

    [Fact]
    public async Task a_write_is_limited_to_a_million_bytes_of_utf8()
    {
        var fam = await FamilyAsync();
        // 1,000,002 bytes in UTF-8 from half as many characters; and the biggest that is allowed.
        var tooMuch = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("big.txt", new string('é', 500_001))));
        Sandbox.Files.ShouldBeEmpty();
        var exactly = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("big.txt", new string('a', 1_000_000)), callId: "c2"));

        tooMuch.Outcome.ShouldBe(ToolOutcome.Failed);
        tooMuch.Content.ShouldBe("The content is over 1,000,000 bytes.");
        exactly.Outcome.ShouldBe(ToolOutcome.Succeeded);
        exactly.Content.ShouldBe("Wrote big.txt (1000000 characters).");
        // One byte over, in plain ASCII, is refused: the limit is a byte count, and it is inclusive.
        var oneOver = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("big.txt", new string('b', 1_000_001)), callId: "c3"));
        oneOver.Outcome.ShouldBe(ToolOutcome.Failed);
        oneOver.Content.ShouldBe("The content is over 1,000,000 bytes.");
        Sandbox.Files[JeffsKey(fam)]["big.txt"].ShouldBe(new string('a', 1_000_000));
    }

    [Fact]
    public async Task a_write_past_its_start_by_is_not_started_but_a_read_is()
    {
        var fam = await FamilyAsync();
        Put(JeffsKey(fam), "a.txt", "old");
        var late = DateTimeOffset.UtcNow.AddSeconds(-1);

        var write = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("a.txt", "new"), callId: "c1", startBy: late));
        var read = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("a.txt"), callId: "c2", startBy: late));

        write.Outcome.ShouldBe(ToolOutcome.Failed);
        write.Content.ShouldBe("write_file waited too long to start and was not run.");
        Sandbox.Files[JeffsKey(fam)]["a.txt"].ShouldBe("old");
        read.Content.ShouldBe("old");
    }

    [Fact]
    public async Task a_redelivered_write_is_not_applied_twice()
    {
        var fam = await FamilyAsync();
        var key = JeffsKey(fam);
        var cmd = await PrivateAsync(fam, "write_file", Write("a.txt", "first"));

        var first = await ExecutedAsync(cmd);
        Put(key, "a.txt", "changed since");
        var again = await ExecutedAsync(cmd);

        Sandbox.Files[key]["a.txt"].ShouldBe("changed since");
        (again.Outcome, again.Content, again.Scope).ShouldBe((first.Outcome, first.Content, first.Scope));
    }

    [Fact]
    public async Task a_refusal_from_the_sandbox_is_given_as_the_reason()
    {
        var fam = await FamilyAsync();
        Sandbox.OnRead = (_, _) => throw new SandboxUnavailableException("The sandbox refused the request. That is not a file.");

        var read = await ExecutedAsync(await PrivateAsync(fam, "read_file", Path("folder")));
        var list = await ExecutedAsync(await PrivateAsync(fam, "list_files", Path("folder"), callId: "c2"));
        Sandbox.OnRead = null;
        Sandbox.Down = true;
        var write = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("a.txt", "x"), callId: "c3"));

        foreach (var reply in new[] { read, list })
        {
            reply.Outcome.ShouldBe(ToolOutcome.Failed);
            reply.Content.ShouldBe("The sandbox refused the request. That is not a file.");
            reply.Scope.ShouldBe($"person:{fam.Jeff}");
        }
        write.Outcome.ShouldBe(ToolOutcome.Failed);
        write.Content.ShouldBe(FakeSandbox.Unavailable);
        write.Scope.ShouldBe($"person:{fam.Jeff}");
    }

    [Fact]
    public async Task the_results_are_scoped_to_the_workspace()
    {
        var fam = await FamilyAsync();

        var written = await ExecutedAsync(await SharedRoomAsync(fam, fam.Amanda, "write_file", Write("a.txt", "x")));
        var read = await ExecutedAsync(await SharedRoomAsync(fam, fam.Amanda, "read_file", Path("a.txt")));
        var listed = await ExecutedAsync(await SharedRoomAsync(fam, fam.Amanda, "list_files", "{}"));
        var mine = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("a.txt", "x")));

        foreach (var reply in new[] { written, read, listed })
        {
            reply.Scope.ShouldBe($"room:{fam.G}");
            reply.GuestVisible.ShouldBeFalse();
            reply.Tags.ShouldBeEmpty();
            reply.SharedWith.ShouldBeEmpty();
        }
        mine.Scope.ShouldBe($"person:{fam.Jeff}");
        Sandbox.Files.Keys.ShouldBe([WorkspaceKey.ForRoom(fam.G), JeffsKey(fam)], ignoreOrder: true);
    }

    // ---- Writing a settings file waits for a person ----

    private const string SettingsReason = "This changes a settings file that other tools trust.";

    private async Task<ApprovalRequested?> AskAsync(Guid person, Guid thread, string args)
    {
        f.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "write_file", args)]));
        f.Model.Reply = _ => "all done";
        await f.PostAndWaitAsync(person, thread, "@jules please write it");
        return (await f.ThreadEventsAsync(thread)).OfType<ApprovalRequested>().LastOrDefault();
    }

    private async Task<int> DecideAsync(Guid person, Guid thread, ApprovalRequested a, string verb)
    {
        var status = 0;
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            var r = await f.Host.Scenario(s =>
            {
                s.AsPerson(person);
                s.Post.Url($"/api/threads/{thread}/approvals/{a.TurnId}/{a.CallId}/{verb}");
                s.IgnoreStatusCode();
            });
            status = r.Context.Response.StatusCode;
        }));
        return status;
    }

    private async Task<ApprovalNeed?> NeedAsync(Guid thread, Guid speaker, string args, params Guid[] audience)
    {
        await using var q = f.Query();
        var t = (await q.LoadAsync<ConversationThread>(thread))!;
        var ctx = new TurnContext(new OrgId(t.OrgId), new RoomId(t.RoomId), new ThreadId(thread), new PersonId(speaker),
            audience.Select(p => new PersonId(p)).ToHashSet(), new AgentId("jules"), null,
            [new Initiator(InitiatorKind.Person, speaker.ToString())], new TurnId(Guid.NewGuid()));
        await using var scope = f.Host.Services.CreateAsyncScope();
        var call = scope.ServiceProvider.GetRequiredService<ToolCallScope>();
        call.TurnId = ctx.Turn.Value;
        call.CallId = "c1";
        call.Budget = TimeSpan.FromSeconds(30);
        f.Host.Services.GetRequiredService<ToolRegistry>().TryGet("write_file", out var tool).ShouldBeTrue();
        return await tool!.ApprovalNeededAsync(new ToolCall("c1", "write_file", args), ctx, scope.ServiceProvider, CancellationToken.None);
    }

    [Fact]
    public async Task writing_ssh_config_waits_for_the_asker()
    {
        var fam = await FamilyAsync();

        var asked = (await AskAsync(fam.Jeff, fam.PJThread, Write(".ssh/config", "Host *\n  ForwardAgent yes"))).ShouldNotBeNull();

        asked.Tool.ShouldBe("write_file");
        asked.Owner.ShouldBe(fam.Jeff);
        asked.Target.ShouldBe($"person:{fam.Jeff}");
        // The card names the danger and shows the path and the whole of what would be written.
        asked.Reason.ShouldBe($"{SettingsReason}\n\n.ssh/config\n\nHost *\n  ForwardAgent yes");
        Sandbox.Files.ShouldBeEmpty();
        Sandbox.Checkpoints.ShouldBeEmpty();

        // The one rule it breaks may be allowed for the turn, and (in a person's own workspace) always.
        var need = (await NeedAsync(fam.PJThread, fam.Jeff, Write(".ssh/config", "x"), fam.Jeff)).ShouldNotBeNull();
        need.Failure.ShouldBeNull();
        need.TurnKey.ShouldBe("danger:settings-file");
        need.TurnLabel.ShouldBe("This changes a settings file that other tools trust, for any file it writes in the rest of this reply");
        need.StandingKey.ShouldBe("danger:settings-file");
        need.StandingLabel.ShouldBe($"{SettingsReason} (in your own workspaces, with any agent)");
    }

    [Fact]
    public async Task an_approved_settings_write_happens_once_with_the_turns_checkpoint_and_a_denied_one_never()
    {
        var fam = await FamilyAsync();
        var asked = (await AskAsync(fam.Jeff, fam.PJThread, Write(".bashrc", "alias ll='ls -l'"))).ShouldNotBeNull();

        (await DecideAsync(fam.Jeff, fam.PJThread, asked, "grant")).ShouldBe(204);
        (await DecideAsync(fam.Jeff, fam.PJThread, asked, "grant")).ShouldNotBe(204);

        Sandbox.Files[JeffsKey(fam)][".bashrc"].ShouldBe("alias ll='ls -l'");
        Sandbox.Checkpoints[JeffsKey(fam)].Keys.ShouldBe([CheckpointId.ForTurn(asked.TurnId)]);
        var done = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        done.Outcome.ShouldBe(ToolOutcome.Succeeded);
        done.Content.ShouldBe("Wrote .bashrc (16 characters).");

        var other = await f.StartThreadAsync(fam.Jeff, fam.PJ);
        var denied = (await AskAsync(fam.Jeff, other, Write(".ssh/authorized_keys", "ssh-ed25519 AAAA"))).ShouldNotBeNull();
        (await DecideAsync(fam.Jeff, other, denied, "deny")).ShouldBe(204);

        Sandbox.Files[JeffsKey(fam)].Keys.ShouldBe([".bashrc"]);
        (await f.ThreadEventsAsync(other)).OfType<ToolCallCompleted>().ShouldHaveSingleItem().Outcome.ShouldBe(ToolOutcome.Denied);
    }

    [Fact]
    public async Task in_the_rooms_workspace_a_settings_write_is_the_rooms_to_approve_and_never_always()
    {
        var fam = await FamilyAsync();

        var asked = (await AskAsync(fam.Amanda, fam.GThread, Write("repo/.git/hooks/pre-commit", "#!/bin/sh"))).ShouldNotBeNull();

        asked.Target.ShouldBe($"room:{fam.G}");
        Sandbox.Files.ShouldBeEmpty();
        var need = (await NeedAsync(fam.GThread, fam.Amanda, Write("repo/.git/hooks/pre-commit", "x"), fam.Jeff, fam.Amanda)).ShouldNotBeNull();
        need.Target.ShouldBe(Meshstead.Scope.Room(new RoomId(fam.G)));
        need.TurnKey.ShouldBe("danger:settings-file");
        need.StandingKey.ShouldBeNull();
        need.StandingLabel.ShouldBeNull();
    }

    [Fact]
    public async Task an_ordinary_path_is_written_without_asking_and_so_is_one_that_only_looks_like_a_settings_file()
    {
        var fam = await FamilyAsync();

        foreach (var (path, i) in new[] { "notes.txt", "notes.bashrc.txt", "ssh/config", "sub/dir/readme.md" }.Select((p, i) => (p, i)))
        {
            var reply = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write(path, "x"), callId: $"c{i}"));
            reply.Outcome.ShouldBe(ToolOutcome.Succeeded, path);
        }

        Sandbox.Files[JeffsKey(fam)].Keys.ShouldBe(["notes.txt", "notes.bashrc.txt", "ssh/config", "sub/dir/readme.md"], ignoreOrder: true);
    }

    [Fact]
    public async Task a_settings_write_is_failed_not_asked_when_the_card_could_not_show_all_of_it()
    {
        var fam = await FamilyAsync();
        var content = new string('#', SandboxLimits.MaxCommandBytes + 1);

        (await AskAsync(fam.Jeff, fam.PJThread, Write(".zshrc", content))).ShouldBeNull();

        var result = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        result.Outcome.ShouldBe(ToolOutcome.Failed);
        result.Content.ShouldBe("This file needs approval and is too long to be shown in full: keep it under 32,000 bytes.");
        Sandbox.Files.ShouldBeEmpty();

        // The same size at an ordinary path is no trouble: only a card has to show it.
        var plain = await ExecutedAsync(await PrivateAsync(fam, "write_file", Write("notes.txt", content)));
        plain.Outcome.ShouldBe(ToolOutcome.Succeeded);
    }

    [Fact]
    public async Task a_settings_write_at_exactly_the_cards_limit_asks_and_one_byte_over_is_failed()
    {
        var fam = await FamilyAsync();
        // Bytes, not characters: 16,000 two-byte characters are 32,000 bytes, and one more ASCII character is 32,001.
        var exactly = new string('é', SandboxLimits.MaxCommandBytes / 2);
        var oneOver = exactly + "a";
        Encoding.UTF8.GetByteCount(exactly).ShouldBe(SandboxLimits.MaxCommandBytes);

        var asked = (await AskAsync(fam.Jeff, fam.PJThread, Write(".zshrc", exactly))).ShouldNotBeNull();
        asked.Reason.ShouldEndWith("\n\n.zshrc\n\n" + exactly);
        Sandbox.Files.ShouldBeEmpty();

        var other = await f.StartThreadAsync(fam.Jeff, fam.PJ);
        (await AskAsync(fam.Jeff, other, Write(".zshrc", oneOver))).ShouldBeNull();
        var result = (await f.ThreadEventsAsync(other)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        result.Outcome.ShouldBe(ToolOutcome.Failed);
        result.Content.ShouldBe("This file needs approval and is too long to be shown in full: keep it under 32,000 bytes.");
        Sandbox.Files.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_guest_is_refused_a_settings_write_before_anyone_is_asked()
    {
        var fam = await FamilyAsync();
        await f.Host.Scenario(s =>
        {
            s.AsPerson(fam.Jeff);
            s.Put.Json(new[] { fam.Jeff, fam.Amanda, fam.Gus }).ToUrl($"/api/rooms/{fam.G}/people");
            s.StatusCodeShouldBe(204);
        });

        (await AskAsync(fam.Gus, fam.GThread, Write(".bashrc", "x"))).ShouldBeNull();

        var result = (await f.ThreadEventsAsync(fam.GThread)).OfType<ToolCallCompleted>().ShouldHaveSingleItem();
        result.Outcome.ShouldBe(ToolOutcome.Failed);
        result.Content.ShouldBe("Guests can't use the workspace.");
        Sandbox.Files.ShouldBeEmpty();
    }
}
