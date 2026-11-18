using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Lifecycle;
using Npgsql;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// What a command that used the network leaves behind (<see cref="NetworkUse"/>): one row per command that connected, labelled with the
/// very visibility its result gets, with no host that carried a key and nothing at all when the result's label cannot be read; and
/// the rows go with the chat or the room they were made in. The command, the window and the store are the host's own; the connection is
/// the gate's own steps as its listener takes them (<see cref="EgressWindows"/>). The read of these rows is another slice's.
/// </summary>
[BobcatFeature("What a command's network use leaves")]
public class NetworkUseSpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private const string Key = "held-secret-0123456789abcdefghij";

    private Family _fam = null!;
    private Guid _org;

    private EgressWindows Gate => F.Host.Services.GetRequiredService<EgressWindows>();

    private NetworkUseStore Store => F.Host.Services.GetRequiredService<NetworkUseStore>();

    // ---------------------------------------------------------------- The write

    /// <summary>
    /// A command that made at least one connection, allowed or refused, leaves one row naming the connection and the command's own ids; a
    /// command that made none leaves nothing.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | connection            | rows                                          |
        | an allowed connection | pypi.test:443 allowed x1 up 4000 down 2500000 |
        | a refused connection  | pypi.test:22 refused Port 22 x1               |
        | no connection         | none                                          |
        """)]
    public async Task a_command_leaves_one_row_exactly_when_it_made_a_connection(string connection, string rows)
    {
        // Given an agent that may run commands, in a private chat
        await AnAgentThatMayRunCommands();
        // And the agent will run a command that makes {connection}
        TheAgentWillRunACommandThatMakes(connection);

        // When the owner asks the agent in the private chat
        await TheOwnerAsksTheAgent();

        // Then the rows are exactly {rows}
        await TheRowsAre(rows == "none" ? [] : [rows]);
        // And each row is the command's own: its org, room, chat, agent and the owner's workspace
        await EachRowIsTheCommandsOwn(rows == "none" ? 0 : 1);
    }

    /// <summary>
    /// Floor (F3): a row carries exactly the scope and tags the command's result carries, read once after the sandbox call: in a workspace
    /// that has been given a tag, the row is tagged as the result is, so no one may read the row who may not read the result.
    /// </summary>
    [BobcatSpec]
    public async Task a_row_carries_exactly_the_scope_and_tags_of_the_commands_result()
    {
        // Given an agent that may run commands, in a private chat
        await AnAgentThatMayRunCommands();
        // And the agent's workspace has been given the tag work
        await TheAgentsWorkspaceHasBeenGivenTheTagWork();
        // And the agent will run a command that makes an allowed connection
        TheAgentWillRunACommandThatMakes("an allowed connection");

        // When the owner asks the agent in the private chat
        await TheOwnerAsksTheAgent();

        // Then the command's result is labelled as the owner's own workspace, tagged work
        await TheResultIsLabelled("person:" + _fam.Jeff + " [work]");
        // And the one row is labelled exactly as the result is
        await TheOnlyRowIsLabelledLikeTheResult();
    }

    /// <summary>
    /// Floor (F3): when the result's label cannot be read after the command, nothing is written, and the result is not shown either; a
    /// default label would be a second rule. The command did connect, so only the unreadable label can be why there is no row.
    /// </summary>
    [BobcatSpec]
    public async Task a_command_whose_workspace_record_cannot_be_read_afterwards_leaves_no_row()
    {
        // Given an agent that may run commands, in a private chat
        await AnAgentThatMayRunCommands();
        // And the agent will run a command that makes an allowed connection and then spoils its workspace's record
        TheAgentWillConnectAndThenSpoilItsWorkspacesRecord();

        // When the owner asks the agent in the private chat
        await TheOwnerAsksTheAgent();

        // Then the result is that the record could not be read
        await TheResultSaysItCouldNotBeRead(Meshstead.Tools.Workspaces.ReadFailedText);
        // And no row was written
        await TheRowsAre([]);
    }

    /// <summary>
    /// "On every path": a command that connected and then lost the sandbox still leaves its row, and its result is the failure and the
    /// Network line.
    /// </summary>
    [BobcatSpec]
    public async Task a_command_that_connected_and_then_lost_the_sandbox_still_leaves_its_row()
    {
        // Given an agent that may run commands, in a private chat
        await AnAgentThatMayRunCommands();
        // And the agent will run a command that makes an allowed connection and then the sandbox can't be reached
        TheAgentWillConnectAndThenLoseTheSandbox();

        // When the owner asks the agent in the private chat
        await TheOwnerAsksTheAgent();

        // Then the result is the failure, then the Network line
        await TheResultSays($"{FakeSandbox.Unavailable}\nNetwork: pypi.test:443 ↓ 2.5 MB ↑ 4 KB", ToolOutcome.Failed);
        // And the rows are exactly the connection
        await TheRowsAre(["pypi.test:443 allowed x1 up 4000 down 2500000"]);
    }

    /// <summary>
    /// A label that can't be read for the row but can be for the result (a blip, once): the result is shown under its label and no row is
    /// written, as for a row that could not be written. The row is never written under a label of its own.
    /// </summary>
    [BobcatSpec]
    public async Task a_label_that_cant_be_read_for_the_row_but_can_for_the_result_leaves_the_result_and_no_row()
    {
        // Given an agent that may run commands, in a private chat
        await AnAgentThatMayRunCommands();
        // And the agent will run a command that makes an allowed connection and whose workspace record can't be read just once afterwards
        TheAgentWillConnectAndItsWorkspacesRecordCannotBeReadJustOnce();

        // When the owner asks the agent in the private chat
        await TheOwnerAsksTheAgent();

        // Then the result is shown with its Network line
        await TheResultSays("exit 0\nNetwork: pypi.test:443 ↓ 2.5 MB ↑ 4 KB", ToolOutcome.Succeeded);
        // And the blip was used up by the row's read
        TheBlipWasUsedUp();
        // And no row was written
        await TheRowsAre([]);
    }

    // ---------------------------------------------------------------- A name carrying a key

    /// <summary>
    /// Floor (F2): a name that carries a held key is never stored. Through a real window (opened, registered, decided, closed): the window's
    /// record keeps no host for it, and no stored document, read raw from Postgres, holds any piece of the name; an ordinary host in the same
    /// command is stored (the control: the scan finds what is there).
    /// </summary>
    [BobcatSpec]
    public async Task a_name_carrying_a_held_key_is_in_no_stored_document()
    {
        // Given an agent that may run commands, in a private chat
        await AnAgentThatMayRunCommands();
        // And the org holds a key
        TheOrgHoldsAKey();
        // And a command's window is open in the owner's workspace
        await ACommandsWindowIsOpen();
        // And the command connected to a name carrying the key, and to pypi.test
        TheCommandConnectedToANameCarryingTheKeyAndToPypi();

        // When the command ends and its network use is recorded
        await TheCommandEndsAndItsNetworkUseIsRecorded();

        // Then the window's own record keeps no host for the name carrying the key
        TheWindowsRecordKeepsNoHostForThatName();
        // And no stored document holds any piece of the name
        await NoStoredDocumentHoldsAnyPieceOfTheName();
        // And pypi.test is stored
        await PypiTestIsStored();
    }

    // ---------------------------------------------------------------- Deleting

    /// <summary>Deleting a chat deletes the rows made in it and leaves every other chat's.</summary>
    [BobcatSpec]
    public async Task deleting_a_chat_deletes_its_rows_and_leaves_another_chats()
    {
        // Given a shared room with two chats and a private chat, each with a row
        await ARoomWithTwoChatsAndAPrivateChatEachWithARow();

        // When the owner deletes the first chat
        await WhenRequested("the owner deletes the first chat", _fam.Jeff, s => s.Delete.Url($"/api/threads/{_fam.GThread}"), answers: 202);

        // Then the rows left are exactly those of the other chat, the room's row with no chat, and the private chat
        await TheRowsLeftAre("other chat", "private chat", "room without a chat");
    }

    /// <summary>
    /// The sweep that follows a chat's erase (it catches a command still running at the erase, whose row lands after it) deletes every row
    /// of that chat and leaves every other chat's. The rows are stored directly, and the sweep run, with no erase before it.
    /// </summary>
    [BobcatSpec]
    public async Task the_sweep_of_a_deleted_chat_deletes_that_chats_rows_and_leaves_the_others()
    {
        // Given a shared room with two chats and a private chat, each with a row
        await ARoomWithTwoChatsAndAPrivateChatEachWithARow();

        // When the sweep of the first chat runs
        await WhenReceived(new SweepDeletedThread(_fam.GThread, []));

        // Then the rows left are exactly those of the other chat, the room's row with no chat, and the private chat
        await TheRowsLeftAre("other chat", "private chat", "room without a chat");
    }

    /// <summary>
    /// Deleting a room deletes every row made in it, a row of a chat it no longer has included, and leaves another room's.
    /// </summary>
    [BobcatSpec]
    public async Task deleting_a_room_deletes_its_rows_and_leaves_another_rooms()
    {
        // Given a shared room with two chats and a private chat, each with a row
        await ARoomWithTwoChatsAndAPrivateChatEachWithARow();

        // When the owner deletes the shared room
        await WhenRequested("the owner deletes the shared room", _fam.Jeff, s => s.Delete.Url($"/api/rooms/{_fam.G}"), answers: 202);

        // Then the rows left are exactly the private chat's
        await TheRowsLeftAre("private chat");
    }

    // ---------------------------------------------------------------- Steps

    [Given("an agent that may run commands, in a private chat")]
    public async Task AnAgentThatMayRunCommands()
    {
        _fam = await F.FamilyAsync(provider: "fake", tools: ["terminal"]);
        _org = await F.OrgOfAsync(_fam.Jeff);
    }

    [Given("the agent will run a command that makes {connection}")]
    public void TheAgentWillRunACommandThatMakes(string connection)
    {
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", JsonSerializer.Serialize(new { command = "pip download requests" }))]));
        F.Model.Reply = _ => "done";
        F.Sandbox.BeforeCommand = (key, _) =>
        {
            if (connection != "no connection") Connect(key, port: connection == "a refused connection" ? 22 : 443);
            return Task.CompletedTask;
        };
    }

    [Given("the agent will run a command that makes an allowed connection and then spoils its workspace's record")]
    public void TheAgentWillConnectAndThenSpoilItsWorkspacesRecord()
    {
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", JsonSerializer.Serialize(new { command = "pip download requests" }))]));
        F.Model.Reply = _ => "done";
        F.Sandbox.BeforeCommand = async (key, _) =>
        {
            Connect(key, port: 443);
            // The record is read back after the command: this one can't be, as in the workspace leak tests.
            var table = $"{F.Host.DocumentStore().Options.DatabaseSchemaName}.mt_doc_workspacetaint";
            await using var connection = new NpgsqlConnection(F.ConnectionString);
            await connection.OpenAsync();
            await using var spoil = new NpgsqlCommand($"update {table} set data = '{{\"Id\": 5, \"Tags\": 5}}'::jsonb where id = @id", connection);
            spoil.Parameters.AddWithValue("id", key);
            Claim(await spoil.ExecuteNonQueryAsync() == 1, "the workspace's record was there to spoil");
        };
    }

    [Given("the agent will run a command that makes an allowed connection and then the sandbox can't be reached")]
    public void TheAgentWillConnectAndThenLoseTheSandbox()
    {
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", JsonSerializer.Serialize(new { command = "pip download requests" }))]));
        F.Model.Reply = _ => "done";
        F.Sandbox.BeforeCommand = (key, _) =>
        {
            Connect(key, port: 443);
            throw new SandboxUnavailableException(FakeSandbox.Unavailable);
        };
    }

    private FailOneTaintRead? _blip;

    [Given("the agent will run a command that makes an allowed connection and whose workspace record can't be read just once afterwards")]
    public void TheAgentWillConnectAndItsWorkspacesRecordCannotBeReadJustOnce()
    {
        F.Model.Script(new FakeStep(Calls: [new FakeCall("c1", "terminal", JsonSerializer.Serialize(new { command = "pip download requests" }))]));
        F.Model.Reply = _ => "done";
        _blip = FailOneTaintRead.On(F.Host.DocumentStore());
        F.Sandbox.BeforeCommand = (key, _) =>
        {
            Connect(key, port: 443);
            _blip.Arm();
            return Task.CompletedTask;
        };
    }

    [Then("the blip was used up by the row's read")]
    public void TheBlipWasUsedUp() => Claim(_blip is { Armed: false }, "the read that was to fail never happened, so the result was not read after a failed row read");

    [Given("the agent's workspace has been given the tag work")]
    public async Task TheAgentsWorkspaceHasBeenGivenTheTagWork()
    {
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Store(new WorkspaceTaint { Id = WorkspaceKey.ForPerson(_fam.Jeff, "jules"), Tags = ["work"] });
        await session.SaveChangesAsync();
    }

    /// <summary>A connection to pypi.test on <paramref name="port"/>, through the gate's own steps as its listener takes them.</summary>
    private void Connect(string key, int port)
    {
        using var c = Gate.Register(key);
        var verdict = c.Admit(EgressKind.Connect, "pypi.test", port, overRate: false, maxOpen: 64);
        if (verdict is not null) return;
        Claim(c.Open() == EgressAnswer.Ok, "the let-through connection opened");
        c.Moved(4_000, 2_500_000);
        c.Ended(EgressEnd.Closed);
    }

    [When("the owner asks the agent in the private chat")]
    public Task TheOwnerAsksTheAgent() =>
        WhenRequested("the owner posts in the private chat", _fam.Jeff,
            s => s.Post.Json(new { text = "please fetch it" }).ToUrl($"/api/threads/{_fam.PJThread}/messages"), answers: 202);

    [Then("the rows are exactly {rows}")]
    public async Task TheRowsAre(string[] rows) =>
        ThenExactly("network use rows", (await RowsAsync()).SelectMany(r => r.Rows).Select(Summary), rows);

    [Then("each row is the command's own: its org, room, chat, agent and the owner's workspace")]
    public async Task EachRowIsTheCommandsOwn(int count)
    {
        var rows = await RowsAsync();
        ClaimEqual("rows", rows.Count, count);
        foreach (var row in rows)
            ClaimEqual("the row's ids", $"{row.OrgId} {row.RoomId} {row.ThreadId} {row.Agent} {row.Scope} [{string.Join(",", row.Tags)}]",
                $"{_org} {_fam.PJ} {_fam.PJThread} jules person:{_fam.Jeff} []");
    }

    [Then("the command's result is labelled as {label}")]
    public async Task TheResultIsLabelled(string label) => ClaimEqual("the result's label", await ResultLabelAsync(), label);

    [Then("the one row is labelled exactly as the result is")]
    public async Task TheOnlyRowIsLabelledLikeTheResult()
    {
        var rows = await RowsAsync();
        ClaimEqual("rows", rows.Count, 1);
        if (rows.Count == 1) ClaimEqual("the row's label", $"{rows[0].Scope} [{string.Join(",", rows[0].Tags)}]", await ResultLabelAsync());
    }

    [Then("the result is that the record could not be read")]
    public Task TheResultSaysItCouldNotBeRead(string said) => TheResultSays(said, ToolOutcome.Failed);

    [Then("the result says {said} ({outcome})")]
    public async Task TheResultSays(string said, ToolOutcome outcome)
    {
        var result = await ResultAsync();
        ClaimEqual("the result", $"{result.Outcome}: {result.Content}", $"{outcome}: {said}");
    }

    private async Task<ToolCallCompleted> ResultAsync() =>
        (await F.ThreadEventsAsync(_fam.PJThread)).OfType<ToolCallCompleted>().Single(c => c.CallId == "c1");

    private async Task<string> ResultLabelAsync()
    {
        var result = await ResultAsync();
        return $"{result.Scope} [{string.Join(",", result.Tags)}]";
    }

    private async Task<List<NetworkUse>> RowsAsync()
    {
        await using var q = F.Query();
        return [.. await q.Query<NetworkUse>().ToListAsync()];
    }

    private static string Summary(NetworkUseRow r) => r.Refusal is null
        ? $"{r.Host}:{r.Port} allowed x{r.Count} up {r.Up} down {r.Down}"
        : $"{r.Host}:{r.Port} refused {r.Refusal} {r.Figure} x{r.Count}";

    // A name carrying a key

    private EgressWindow? _window;
    private EgressRecord? _record;
    private readonly string _carrying = Key + ".leak.test";

    [Given("the org holds a key")]
    public void TheOrgHoldsAKey() => F.Secrets.Held = [Key];

    [Given("a command's window is open in the owner's workspace")]
    public async Task ACommandsWindowIsOpen() =>
        _window = await Gate.OpenAsync(WorkspaceKey.ForPerson(_fam.Jeff, "jules"), new OrgId(_org), new RoomId(_fam.PJ), CancellationToken.None);

    [Given("the command connected to a name carrying the key, and to pypi.test")]
    public void TheCommandConnectedToANameCarryingTheKeyAndToPypi()
    {
        var key = WorkspaceKey.ForPerson(_fam.Jeff, "jules");
        using (var leaking = Gate.Register(key))
            ClaimEqual("the connection's refusal", leaking.Admit(EgressKind.Connect, _carrying, 443, overRate: false, maxOpen: 64)?.Refused?.ToString(), "CarriesKey");
        Connect(key, port: 443);
    }

    [When("the command ends and its network use is recorded")]
    public Task TheCommandEndsAndItsNetworkUseIsRecorded() =>
        WhenTracked("the command ends and its network use is recorded", async () =>
        {
            _window!.Dispose();
            _record = _window.Record;
            var ctx = new TurnContext(new OrgId(_org), new RoomId(_fam.PJ), new ThreadId(_fam.PJThread), new PersonId(_fam.Jeff),
                new HashSet<PersonId> { new(_fam.Jeff) }, new AgentId("jules"), null, [new Initiator(InitiatorKind.Person, _fam.Jeff.ToString())],
                new TurnId(Guid.NewGuid()));
            await Store.AddAsync(ctx, _record, Visibility.Of(Scope.Person(new PersonId(_fam.Jeff))), CancellationToken.None);
        });

    [Then("the window's own record keeps no host for the name carrying the key")]
    public void TheWindowsRecordKeepsNoHostForThatName()
    {
        var rows = _record?.Rows.Where(r => r.Verdict.Refused == EgressRefusal.CarriesKey).ToList() ?? [];
        ClaimEqual("rows of the name carrying the key", rows.Count, 1);
        Claim(rows.All(r => r.Host is null), "the record kept a host for a name carrying a key");
    }

    [Then("no stored document holds any piece of the name")]
    public async Task NoStoredDocumentHoldsAnyPieceOfTheName()
    {
        TheActRanAndStoredARow(await RowsAsync());
        foreach (var piece in new[] { Key, "held-sec", "abcdefghij", "leak.test" })
            ClaimEqual($"rows holding {piece}", await F.RowsHoldingAsync(piece, "mt_doc_networkuse"), 0L);
    }

    [Then("pypi.test is stored")]
    public async Task PypiTestIsStored() => ClaimEqual("rows holding pypi.test", await F.RowsHoldingAsync("pypi.test", "mt_doc_networkuse"), 1L);

    private static void TheActRanAndStoredARow(List<NetworkUse> rows) =>
        Claim(rows.Count == 1, $"the command's row was not stored (found {rows.Count}), so a scan of nothing proves nothing");

    // Deleting

    private readonly Dictionary<string, Guid> _rooms = [];

    [Given("a shared room with two chats and a private chat, each with a row")]
    public async Task ARoomWithTwoChatsAndAPrivateChatEachWithARow()
    {
        _fam = await F.FamilyAsync(provider: "fake", tools: ["terminal"]);
        _org = await F.OrgOfAsync(_fam.Jeff);
        var otherChat = await F.StartThreadAsync(_fam.Jeff, _fam.G, "Another chat");
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Insert(Row("deleted chat", _fam.G, _fam.GThread));
        session.Insert(Row("other chat", _fam.G, otherChat));
        // Written for the room by a chat it no longer has: only the room's delete can take it.
        session.Insert(Row("room without a chat", _fam.G, Guid.NewGuid()));
        session.Insert(Row("private chat", _fam.PJ, _fam.PJThread));
        await session.SaveChangesAsync();
    }

    private NetworkUse Row(string name, Guid room, Guid thread) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = _org,
        RoomId = room,
        ThreadId = thread,
        Agent = name,
        ClosedAt = DateTimeOffset.UtcNow,
        Scope = $"person:{_fam.Jeff}",
        Allowed = 1,
        Rows = [new NetworkUseRow { Host = "pypi.test", Port = 443, Count = 1 }],
    };

    [Then("the rows left are exactly those of {names}")]
    public async Task TheRowsLeftAre(params string[] names) =>
        ThenExactly("rows left", (await RowsAsync()).Select(r => r.Agent).Order(StringComparer.Ordinal), [.. names.Order(StringComparer.Ordinal)]);
}
