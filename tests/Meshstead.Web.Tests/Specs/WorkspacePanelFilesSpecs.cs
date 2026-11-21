using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Orgs;
using Meshstead.Tools;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// Reading a workspace's folders and files through the panel's endpoints: the folder listing, with what the thread's latest
/// measured turn changed marked, and the file read, text whole or binary described without its bytes. The reference is a turn
/// id the endpoint re-resolves: it must be of this thread, of a workspace the caller may see and may read as it is now -
/// a hiding or unreadable taint is a 404 that never reaches the sandbox - and a path outside the workspace is the fixed 400.
/// Through the real endpoints, the real store and <see cref="FakeSandbox"/> as the sandbox.
/// </summary>
[BobcatFeature("Reading a workspace's folders and files")]
public class WorkspacePanelFilesSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private Family _people = null!;
    private Guid _org;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private Guid _turn;
    private readonly List<string> _sandboxReads = [];

    // ------------------------------------------------------------- The folder and its marks

    /// <summary>
    /// The folder is what the sandbox lists, and the "changed" mark is merged from the thread's latest <em>measured</em> turn
    /// alone: an earlier turn's file is not marked once a later turn settled.
    /// </summary>
    [BobcatSpec]
    public async Task a_folder_lists_what_is_there_and_marks_what_the_latest_measured_turn_changed()
    {
        // Given a family room whose turns the agent can change
        await AFamilyRoom();
        // And Jeff's turn wrote notes.txt and was measured
        var first = await TheRoomTurnWrites("notes.txt", "one");
        await TheTurnIsMeasured(first);
        // And his later turn wrote src/todo.txt and was measured
        var second = await TheRoomTurnWrites("src/todo.txt", "two!!");
        await TheTurnIsMeasured(second);

        // When Jeff lists the workspace's top folder
        await TheFolderIsListed(_people.Jeff, RefOf(second));

        // Then both entries are there, and only the folder the latest turn changed is marked
        ClaimEqual("cut", LastFolder.Cut, false);
        ThenExactly("the entries", LastFolder.Entries.Select(e => $"{e.Name} {e.Kind} {e.Size} changed: {e.Changed}"),
            "notes.txt file 3 changed: False", "src dir 0 changed: True");
    }

    /// <summary>A subfolder lists its own files, marked from the same latest measured turn.</summary>
    [BobcatSpec]
    public async Task a_subfolder_lists_its_own_files_marked_from_the_latest_measured_turn()
    {
        // Given a family room whose turns the agent can change
        await AFamilyRoom();
        // And Jeff's turn wrote notes.txt and was measured, and his later turn wrote src/todo.txt and was measured
        var first = await TheRoomTurnWrites("notes.txt", "one");
        await TheTurnIsMeasured(first);
        var second = await TheRoomTurnWrites("src/todo.txt", "two!!");
        await TheTurnIsMeasured(second);

        // When Jeff lists the workspace's src folder
        await TheFolderIsListed(_people.Jeff, RefOf(second), "src");

        // Then it holds the later turn's file, marked, and nothing of the earlier turn's
        ThenExactly("the entries", LastFolder.Entries.Select(e => $"{e.Name} {e.Kind} {e.Size} changed: {e.Changed}"),
            "todo.txt file 5 changed: True");
    }

    // ------------------------------------------------------------- The file

    /// <summary>A text file reads whole: its text, its size, not cut, not binary.</summary>
    [BobcatSpec]
    public async Task a_text_file_reads_its_whole_text()
    {
        // Given a family room whose turn wrote notes.txt
        await AFamilyRoom();
        var turn = await TheRoomTurnWrites("notes.txt", "hello\nworld");

        // When Jeff reads it
        await TheFileIsRead(_people.Jeff, RefOf(turn), "notes.txt");

        // Then its text and size are there, whole
        ClaimEqual("the text", LastFile.Text, "hello\nworld");
        ClaimEqual("the size", LastFile.Size, 11);
        ClaimEqual("cut", LastFile.Cut, false);
        ClaimEqual("binary", LastFile.Binary, false);
    }

    /// <summary>A binary file is described, never read: the answer says it is binary and its size, and carries no bytes.</summary>
    [BobcatSpec]
    public async Task a_binary_file_is_described_without_its_bytes()
    {
        // Given a family room whose turn wrote data.bin
        await AFamilyRoom();
        var turn = await TheRoomTurnWrites("data.bin", "PNG-random-bytes");
        F.Sandbox.MarkBinary(CheckpointTestData.RoomKey(_people.G), "data.bin");

        // When Jeff reads it
        await TheFileIsRead(_people.Jeff, RefOf(turn), "data.bin");

        // Then the answer carries no text, and says what it is and how large
        ClaimEqual("the text", LastFile.Text, "");
        ClaimEqual("binary", LastFile.Binary, true);
        ClaimEqual("the size", LastFile.Size, 16);
    }

    /// <summary>Archiving the room stops its writes, not its members' reads: a member still lists and reads the workspace.</summary>
    [BobcatSpec]
    public async Task an_archived_rooms_member_still_reads_its_workspace()
    {
        // Given a family room whose turn wrote notes.txt
        await AFamilyRoom();
        var turn = await TheRoomTurnWrites("notes.txt", "one");
        // And the room is archived
        await WhenRequested("Jeff archives the room", _people.Jeff,
            s => s.Post.Url($"/api/rooms/{_people.G}/archive"), answers: 204);

        // When Amanda reads the file
        await TheFileIsRead(_people.Amanda, RefOf(turn), "notes.txt");

        // Then it is there
        ClaimEqual("the text", LastFile.Text, "one");
    }

    // ------------------------------------------------------------- The refusals

    /// <summary>A person of the org who is not in the room is told nothing: the fixed 404, no folder.</summary>
    [BobcatSpec]
    public async Task someone_not_in_the_room_reads_no_folder()
    {
        // Given a family room whose turn wrote notes.txt
        await AFamilyRoom();
        var turn = await TheRoomTurnWrites("notes.txt", "one");

        // When Gus, who is in no room, lists its workspace's folder
        await WhenRequested("Gus lists the folder", _people.Gus,
            s => s.Get.Url($"/api/threads/{_people.GThread}/workspaces/{RefOf(turn)}/files"), answers: 404);

        // Then the answer is the fixed 404 problem body
        ClaimEqual("the body", await Answered!.ReadAsTextAsync(), ProblemBodies.NotFound);
    }

    /// <summary>Another person's own workspace is not there for anyone else, whoever they are in the room with.</summary>
    [BobcatSpec]
    public async Task another_persons_private_workspace_is_not_there_for_anyone_else()
    {
        // Given a family room, and Jeff's turn addressed to him alone in the group chat
        await AFamilyRoom();
        var turn = await F.WriteAsync(_people.GThread, _people.Jeff, [_people.Jeff], "notes.txt", "one", Turn());

        // When Amanda lists that workspace's folder
        await WhenRequested("Amanda lists the folder", _people.Amanda,
            s => s.Get.Url($"/api/threads/{_people.GThread}/workspaces/{RefOf(turn)}/files"), answers: 404);

        // Then the answer is the fixed 404 problem body
        ClaimEqual("the body", await Answered!.ReadAsTextAsync(), ProblemBodies.NotFound);
    }

    /// <summary>A reference is only ever this thread's: the same caller, the same workspace, another thread reads as nothing.</summary>
    [BobcatSpec]
    public async Task a_workspace_reference_from_another_thread_is_not_there()
    {
        // Given a family, and Jeff's turn in his private chat
        await AFamilyRoom();
        var turn = await F.WriteAsync(_people.PJThread, _people.Jeff, [_people.Jeff], "notes.txt", "one", Turn());

        // When the same reference is used against the group chat
        await WhenRequested("Jeff lists the folder by the other chat's reference", _people.Jeff,
            s => s.Get.Url($"/api/threads/{_people.GThread}/workspaces/{RefOf(turn)}/files"), answers: 404);

        // Then the answer is the fixed 404 problem body
        ClaimEqual("the body", await Answered!.ReadAsTextAsync(), ProblemBodies.NotFound);
    }

    /// <summary>
    /// The workspace's current taint decides, not only the recorded scope: what was since given to Jeff alone is not there
    /// for Amanda, and the sandbox is never asked.
    /// </summary>
    [BobcatSpec]
    public async Task a_workspace_the_caller_may_not_read_now_is_not_there_and_the_sandbox_is_never_asked()
    {
        // Given a family room whose turn wrote notes.txt
        await AFamilyRoom();
        var turn = await TheRoomTurnWrites("notes.txt", "one");
        // And the workspace was since given something only Jeff may read
        await TheWorkspaceIsTaintedForJeffAlone();
        WatchSandboxReads();

        // When Amanda lists the workspace's folder
        await WhenRequested("Amanda lists the folder", _people.Amanda,
            s => s.Get.Url($"/api/threads/{_people.GThread}/workspaces/{RefOf(turn)}/files"), answers: 404);

        // Then the answer is the fixed 404 problem body, and no sandbox read was made
        ClaimEqual("the body", await Answered!.ReadAsTextAsync(), ProblemBodies.NotFound);
        ThenNone("sandbox reads", SandboxReads());
    }

    /// <summary>A workspace record that cannot be read fails closed: the fixed 404, and the sandbox is never asked.</summary>
    [BobcatSpec]
    public async Task a_workspace_whose_record_cannot_be_read_is_not_there_and_the_sandbox_is_never_asked()
    {
        // Given a family room whose turn wrote notes.txt
        await AFamilyRoom();
        var turn = await TheRoomTurnWrites("notes.txt", "one");
        // And the next read of a workspace record fails, once, as a dropped connection would
        var failing = FailOneTaintRead.On(F.Host.DocumentStore());
        WatchSandboxReads();

        // When Jeff lists the workspace's folder
        failing.Arm();
        await WhenRequested("Jeff lists the folder", _people.Jeff,
            s => s.Get.Url($"/api/threads/{_people.GThread}/workspaces/{RefOf(turn)}/files"), answers: 404);

        // Then the answer is the fixed 404 problem body, and no sandbox read was made
        ClaimEqual("the body", await Answered!.ReadAsTextAsync(), ProblemBodies.NotFound);
        ThenNone("sandbox reads", SandboxReads());
        // And the one failed record read is spent: the record reads cleanly again (under a mutation that never reads it, this
        // read is the one that fails, so the spec is red here and the failure cannot leak into the next spec)
        await TheRecordReadsCleanly();
    }

    /// <summary>A path outside the workspace is the request's own badness: the fixed 400, whichever of the two routes it names.</summary>
    [BobcatTheory]
    [BobcatExamples("""
        | which      | path        | title                                                            |
        | the folder | /etc/passwd | The path must be inside the workspace: give it without a leading slash. |
        | the folder | ../up       | The path can't go above the workspace.                           |
        | the file   | /etc/passwd | The path must be inside the workspace: give it without a leading slash. |
        | the file   | ../up       | The path can't go above the workspace.                           |
        """)]
    public async Task a_path_outside_the_workspace_is_a_bad_request(string which, string path, string title)
    {
        // Given a family room whose turn wrote notes.txt
        await AFamilyRoom();
        var turn = await TheRoomTurnWrites("notes.txt", "one");
        var escaped = Uri.EscapeDataString(path);

        // When Jeff asks of the workspace by that path
        await WhenRequested($"Jeff asks of {which} by the path", _people.Jeff,
            s => s.Get.Url(which == "the folder"
                ? $"/api/threads/{_people.GThread}/workspaces/{RefOf(turn)}/files?path={escaped}"
                : $"/api/threads/{_people.GThread}/workspaces/{RefOf(turn)}/file?path={escaped}"), answers: 400);

        // Then the answer carries the path's fixed problem title
        using var body = JsonDocument.Parse(await Answered!.ReadAsTextAsync());
        ClaimEqual("the title", body.RootElement.GetProperty("title").GetString(), title);
    }

    // ------------------------------------------------------------- Steps

    [Given("a family room whose turns the agent can change")]
    public async Task AFamilyRoom()
    {
        _people = await F.CheckpointFamilyAsync();
        await using var q = F.Query();
        _org = (await q.LoadAsync<Person>(_people.Jeff)).ShouldNotBeNull().OrgId;
    }

    [When("Jeff's turn speaking to the room writes {path}: {text}")]
    public async Task<Guid> TheRoomTurnWrites(string path, string text) =>
        await F.WriteAsync(_people.GThread, _people.Jeff, [_people.Jeff, _people.Amanda], path, text, Turn());

    [When("the turn's files are measured")]
    public async Task TheTurnIsMeasured(Guid turn) => await F.SettleAsync(_people.GThread, turn);

    /// <summary>The armed one-shot record-read failure is consumed by the act's own taint read; this read must succeed, and under
    /// a mutation that skips the taint read it is the one that fails, keeping the armed failure inside this spec.</summary>
    [Then("the workspace's record reads cleanly again")]
    public async Task TheRecordReadsCleanly()
    {
        // Not F.Query(): its QueryCounter session logger would bypass the armed failure this read must consume (FailOneTaintRead).
        await using var q = F.Host.DocumentStore().QuerySession();
        var taint = await q.LoadAsync<WorkspaceTaint>(CheckpointTestData.RoomKey(_people.G));
        Claim(taint is not null, "the workspace's record could not be read afterwards");
    }

    [Given("the workspace was since given something only Jeff may read")]
    public async Task TheWorkspaceIsTaintedForJeffAlone()
    {
        await using var session = F.Host.DocumentStore().LightweightSession();
        var org = (await session.LoadAsync<Organization>(_org)).ShouldNotBeNull();
        org.TagRules.Add(new TagRuleDoc { Tag = "secret-project", VisibleOnlyTo = [_people.Jeff] });
        session.Store(org);
        var key = CheckpointTestData.RoomKey(_people.G);
        var taint = await session.LoadAsync<WorkspaceTaint>(key) ?? new WorkspaceTaint { Id = key };
        taint.Tags = [.. taint.Tags, "secret-project"];
        session.Store(taint);
        await session.SaveChangesAsync();
    }

    [When("the workspace's {folder} folder is listed")]
    public async Task TheFolderIsListed(Guid person, string reference, string folder = ".")
    {
        await WhenRequested("the folder is listed", person,
            s => s.Get.Url($"/api/threads/{_people.GThread}/workspaces/{reference}/files?path={Uri.EscapeDataString(folder)}"),
            answers: 200);
        var body = (Answered ?? throw new ClaimFailedException("no folder was listed")).ReadAsTextAsync().GetAwaiter().GetResult();
        _lastFolder = JsonSerializer.Deserialize<ShownFolder>(body, Json)!;
    }

    [When("the file is read")]
    public async Task TheFileIsRead(Guid person, string reference, string path)
    {
        await WhenRequested("the file is read", person,
            s => s.Get.Url($"/api/threads/{_people.GThread}/workspaces/{reference}/file?path={Uri.EscapeDataString(path)}"), answers: 200);
        var body = (Answered ?? throw new ClaimFailedException("no file was read")).ReadAsTextAsync().GetAwaiter().GetResult();
        _lastFile = JsonSerializer.Deserialize<ShownFile>(body, Json)!;
    }

    // ------------------------------------------------------------- Mechanics

    private Guid Turn() => _turn = Guid.NewGuid();

    private string RefOf(Guid turn) => turn.ToString("N");

    private ShownFolder? _lastFolder;
    private ShownFolder LastFolder => _lastFolder ?? throw new ClaimFailedException("no folder was listed");

    private ShownFile? _lastFile;
    private ShownFile LastFile => _lastFile ?? throw new ClaimFailedException("no file was read");

    private void WatchSandboxReads() => F.Sandbox.OnRead = (workspace, path) =>
    {
        lock (_sandboxReads) _sandboxReads.Add($"{workspace} {path}");
        return Task.CompletedTask;
    };

    private IReadOnlyList<string> SandboxReads()
    {
        lock (_sandboxReads) return _sandboxReads.ToList();
    }
}

/// <summary>One folder as the panel's files endpoint shows it: its entries and whether the sandbox cut the listing.</summary>
public sealed record ShownFolder(List<ShownEntry> Entries, bool Cut);

/// <summary>One entry of a folder listing: its name, kind, size, and whether the latest measured turn changed it.</summary>
public sealed record ShownEntry(string Name, string Kind, long Size, bool Changed);

/// <summary>A file as the panel's file endpoint shows it: its text (never a binary's bytes), its size, whether cut, whether binary.</summary>
public sealed record ShownFile(string Text, long Size, bool Cut, bool Binary);
