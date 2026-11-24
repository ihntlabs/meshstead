using System.Text.Json;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Messages;
using Meshstead.Orgs;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Specs;

/// <summary>
/// What a person reads on the network activity page (<c>GET /api/network-activity</c>): the commands their own workspaces and the rooms they
/// are in made connections from, never anyone else's, however the rooms, the tags and the clock stand. The rows of the floor spec are made
/// by real commands (the host's own turn, window and label), so a row is labelled as a command's result is labelled; the others are stored
/// straight, as the store would hold them.
/// </summary>
[BobcatFeature("Reading what commands connected to")]
public class NetworkActivitySpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private Guid _admin, _a, _b, _c, _d, _e;
    private Guid _org, _otherOrg, _room, _privateRoom, _roomChat, _privateChat;
    private readonly Dictionary<string, Guid> _people = [];

    // ---------------------------------------------------------------- F1: the read floor

    /// <summary>
    /// Floor (F1): each person reads exactly the rows of their own workspaces and of the rooms they are in now, narrowed by the tags the
    /// rows were written with; someone not in the room, an admin who is not in it, someone who left it, and someone in another org read
    /// nothing, and the answer is the same as for an empty page. Four commands, each to a host of its own: R1 in A's private chat; R2 in
    /// the shared room S heard by A and D (a room-scoped row); R3 in S heard by A alone (A's own workspace, with S's id); R4 in S after the
    /// room's workspace took tag T, which only A may read. B joined S after R3, and D left it.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | who                          | reads                                    |
        | A, who made all four         | r4.test, r3.test private, r2.test, r1.test private |
        | B, who joined S afterwards   | r2.test                                  |
        | C, in the org and not in S   | nothing                                  |
        | the admin, who is not in S   | nothing                                  |
        | D, who left S                | nothing                                  |
        | E, in another org            | nothing                                  |
        """)]
    public async Task a_person_reads_only_the_commands_of_their_own_workspaces_and_of_rooms_they_are_in_now(string who, string reads)
    {
        // Given an org with an admin and members A, B, C and D, and E in another org
        await AnOrgWithPeople();
        // And a shared room S of A and D, and A's private chat
        await ASharedRoomOfAAndD();
        // And four commands each connected to a host of its own, R3 heard by A alone and R4 after S's workspace took a tag only A may read, and a stray row of another org with A's scope
        await FourCommandsEachConnectedToAHostOfTheirOwn();
        // And B joined S afterwards and D left it
        await BJoinedAndDLeft();

        // When {who} reads their network activity
        await ThePersonReads(who);

        // Then they read exactly {reads}
        TheyReadExactly(reads);
        // And there is no cap line
        TheCapLineIs(false);
    }

    // ---------------------------------------------------------------- F1b: the cap counts what can be read

    /// <summary>
    /// Floor (F1b): rows a person may not read neither shorten their page nor bring on the cap line. In room S, 200 rows newer than one older
    /// row carry tag T, which only A may read; B reads exactly the one row and no cap line. A reads the newest 200 and the cap line when 201
    /// can be read, and no cap line when exactly 200 can.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | tagged | who | reads                                        | capLine |
        | 200    | B   | 1 rows, newest older, oldest older           | none    |
        | 200    | A   | 200 rows, newest tagged-1, oldest tagged-200 | shown   |
        | 199    | A   | 200 rows, newest tagged-1, oldest older      | none    |
        """)]
    public async Task rows_a_person_may_not_read_never_shorten_their_page_or_bring_on_the_cap_line(int tagged, string who, string reads, string capLine)
    {
        // Given an org with A and B, and a shared room S of both
        await AnOrgWithAAndBInASharedRoom();
        // And only A may read tag T
        await OnlyAMayReadTagT();
        // And {tagged} rows of S tagged T, each newer than one older row of S with no tag
        await RowsOfSTaggedTNewerThanOneOlderRow(tagged);

        // When {who} reads their network activity
        await ThePersonReads(who);

        // Then they read {reads}
        TheyReadSummary(reads);
        // And the cap line is {capLine}
        TheCapLineIs(capLine == "shown");
    }

    // ---------------------------------------------------------------- F1c: hidden rows are not walked

    /// <summary>
    /// Floor (F1c): a viewer whose room holds many rows tagged against them is not walked through those rows 100 at a time. 250 rows of room S
    /// newer than one older row carry tag T, which only A may read: B reads the one row, no cap line, and the read is ONE query of the
    /// rows (without the tag condition in the query it is three, since two full batches of hidden rows come first). The page is the same
    /// either way (CanSee is the floor); the round trips are what this pins.
    /// </summary>
    [BobcatSpec]
    public async Task a_viewer_is_not_walked_through_the_rows_their_tag_rules_hide()
    {
        // Given an org with A and B, and a shared room S of both
        await AnOrgWithAAndBInASharedRoom();
        // And only A may read tag T
        await OnlyAMayReadTagT();
        // And 250 rows of S tagged T, each newer than one older row of S with no tag
        await RowsOfSTaggedTNewerThanOneOlderRow(250);

        // When B's page is read from the store, counting its round trips
        await BsPageIsReadFromTheStoreCounting();

        // Then they read the one older row and there is no cap line
        TheyReadAgents("older");
        TheCapLineInThePageIs(false);
        // And the read took one query of the rows
        TheReadTookQueries(1);
    }

    // ---------------------------------------------------------------- Retention on the read

    /// <summary>
    /// "Kept for 30 days" is true whether or not anything prunes: a row 31 days old is not read though no prune has run, and one 29 days old is.
    /// </summary>
    [BobcatSpec]
    public async Task a_row_older_than_30_days_is_not_read_even_when_nothing_pruned_it()
    {
        // Given an org with A
        await AnOrgWithPeople();
        // And A's own rows from a minute, 29 days and 31 days ago, stored with no prune
        await ARowsFromAMinute29DaysAnd31DaysAgo();

        // When A reads their network activity
        await ThePersonReads("A");

        // Then they read exactly the rows of a minute and 29 days ago
        TheyReadAgents("age-1-minute", "age-29-days");
    }

    // ---------------------------------------------------------------- What a block says

    /// <summary>
    /// A block names its room and chat by id only, and carries no title: the chat is called "Secret plans", and neither that nor a room name is
    /// in the answer. Its rows say what the model's Network line says: host, port, connections, bytes each way, the refusal's own sentence
    /// (a name this build does not know is "refused"), the note of a cut, and what the rows left out came to.
    /// </summary>
    [BobcatSpec]
    public async Task a_block_carries_ids_and_the_networks_own_words_and_no_title()
    {
        // Given an org with A, whose private chat is called Secret plans
        await AnOrgWithPeople();
        await APrivateChatCalled("Secret plans");
        // And a row of A's with an allowed host, a refused port, a cut connection, a refusal this build does not know, and 12 rows left out
        await ARowOfEveryShape();

        // When A reads their network activity
        await ThePersonReads("A");

        // Then the one block names A's private chat by id, says Private, and holds the rows as the Network line words them
        TheOneBlockReads();
        // And the chat's title is nowhere in the answer (no room name either: the block's property list is pinned above, and has no name)
        TheTitleIsNowhereInTheAnswer("Secret plans");
    }

    // ---------------------------------------------------------------- F2: a name carrying a key

    /// <summary>
    /// Floor (F2, the answer): a name that carried a key is written <c>(a name carrying a key)</c> on the row's verdict, whether the stored
    /// row has no host (as the store writes it) or, by a bug, has one; the answer holds no piece of that host. An ordinary host in the same
    /// block is the control.
    /// </summary>
    [BobcatSpec]
    public async Task a_name_that_carried_a_key_is_never_in_the_answer()
    {
        // Given an org with A
        await AnOrgWithPeople();
        // And a row of A's with a name carrying a key stored with no host, one stored with the host kept, one stored with the host kept and a refusal this build does not know, and an ordinary host
        await ARowWithNamesThatCarriedAKey();

        // When A reads their network activity
        await ThePersonReads("A");

        // Then the hosts are exactly the hidden name three times and pypi.test
        TheHostsAre("(a name carrying a key)", "(a name carrying a key)", "(a name carrying a key)", "pypi.test");
        // And no piece of the hosts that were kept is in the answer
        NoPieceOfTheKeptHostIsInTheAnswer("leaky.example");
        NoPieceOfTheKeptHostIsInTheAnswer("unknown-kind.example");
    }

    // ---------------------------------------------------------------- Steps: the people

    [Given("an org with an admin and members A, B, C and D, and E in another org")]
    public async Task AnOrgWithPeople()
    {
        var setup = await F.SetupOrgAsync("Jeff");
        _admin = setup.PersonId;
        _a = (await F.AddPersonAsync(_admin, "A")).PersonId;
        _b = (await F.AddPersonAsync(_admin, "B")).PersonId;
        _c = (await F.AddPersonAsync(_admin, "C")).PersonId;
        _d = (await F.AddPersonAsync(_admin, "D")).PersonId;
        _org = await F.OrgOfAsync(_admin);
        await F.CreateAgentAsync(_admin, provider: "fake", tools: ["terminal"]);

        _e = Guid.NewGuid();
        var otherOrg = _otherOrg = Guid.NewGuid();
        await using (var session = F.Host.DocumentStore().LightweightSession())
        {
            session.Store(new Organization { Id = otherOrg, Name = "Other org" });
            session.Store(new Person { Id = _e, OrgId = otherOrg, Role = OrgRole.Member, DisplayName = "E" });
            await session.SaveChangesAsync();
        }
        _people["A"] = _a;
        _people["B"] = _b;
        _people["C"] = _c;
        _people["D"] = _d;
        _people["E"] = _e;
        _people["the admin"] = _admin;
    }

    [Given("an org with A and B, and a shared room S of both")]
    public async Task AnOrgWithAAndBInASharedRoom()
    {
        await AnOrgWithPeople();
        _room = await F.CreateSharedRoomAsync(_a, "S", [_b], ["jules"]);
    }

    [Given("a shared room S of A and D, and A's private chat")]
    public async Task ASharedRoomOfAAndD()
    {
        _room = await F.CreateSharedRoomAsync(_a, "S", [_d], ["jules"]);
        _roomChat = await F.StartThreadAsync(_a, _room);
        _privateRoom = await F.PrivateRoomAsync(_a);
        _privateChat = await F.StartThreadAsync(_a, _privateRoom);
    }

    [Given("B joined S afterwards and D left it")]
    public async Task BJoinedAndDLeft()
    {
        await F.Host.Scenario(s => { s.AsPerson(_a); s.Put.Json(new[] { _a, _d, _b }).ToUrl($"/api/rooms/{_room}/people"); s.StatusCodeShouldBe(204); });
        await F.Host.Scenario(s => { s.AsPerson(_d); s.Post.Url($"/api/rooms/{_room}/leave"); s.StatusCodeShouldBe(204); });
    }

    [Given("only A may read tag T")]
    public Task OnlyAMayReadTagT() =>
        F.Host.Scenario(s =>
        {
            s.AsPerson(_admin);
            // The rule store keeps a tag in lower case, so rows are tagged "t" (a row tagged in another case is dropped by CanSee, not by the query).
            s.Put.Json(new[] { new { tag = "T", visibleOnlyTo = new[] { _a } } }).ToUrl("/api/org/tag-rules");
            s.StatusCodeShouldBe(204);
        });

    // ---------------------------------------------------------------- Steps: the commands

    [Given("four commands each connected to a host of their own, R3 heard by A alone and R4 after S's workspace took a tag only A may read, and a stray row of another org with A's scope")]
    public async Task FourCommandsEachConnectedToAHostOfTheirOwn()
    {
        await OnlyAMayReadTagT();
        await CommandAsync("r1.test", _privateRoom, _privateChat, [_a]);
        await CommandAsync("r2.test", _room, _roomChat, [_a, _d]);
        await CommandAsync("r3.test", _room, _roomChat, [_a]);
        await using (var session = F.Host.DocumentStore().LightweightSession())
        {
            // R2 made the room workspace's record (a first change always leaves one): it takes the tag.
            var taint = (await session.LoadAsync<WorkspaceTaint>(WorkspaceKey.ForRoom(_room))).ShouldNotBeNull();
            taint.Tags = ["t"];
            session.Update(taint);
            await session.SaveChangesAsync();
        }
        await CommandAsync("r4.test", _room, _roomChat, [_a, _d]);
        // A stray row of another org that carries the scope of A (no command makes one): A never reads it
        var stray = Stored("stray.test", $"person:{_a}", F.Clock.GetUtcNow());
        stray.OrgId = _otherOrg;
        stray.Rows = [new NetworkUseRow { Host = "stray.test", Port = 443, Count = 1 }];
        await StoreAsync(stray);
    }

    /// <summary>
    /// One real command by A (<c>terminal</c>, through the host's own handler, window and label) that connects once to
    /// <paramref name="host"/>; <paramref name="audience"/> is who the turn speaks to, which decides the workspace and so the label.
    /// </summary>
    private async Task CommandAsync(string host, Guid room, Guid thread, Guid[] audience)
    {
        F.Sandbox.BeforeCommand = (key, _) =>
        {
            using var c = F.Host.Services.GetRequiredService<EgressWindows>().Register(key);
            Claim(c.Admit(EgressKind.Connect, host, 443, overRate: false, maxOpen: 64) is null, $"{host} was let through");
            Claim(c.Open() == EgressAnswer.Ok, $"{host} opened");
            c.Moved(4_000, 2_500_000);
            c.Ended(EgressEnd.Closed);
            return Task.CompletedTask;
        };
        var turn = Guid.NewGuid();
        var command = new ExecuteTool(thread, turn, 1, new ToolCall("c1", "terminal", """{"command":"pip download requests"}"""),
            new TurnContextWire(_org, room, thread, _a, [.. audience], "jules", turn), DateTimeOffset.UtcNow.AddMinutes(1), BudgetSeconds: 210);
        var tracked = await F.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(command);
        var done = tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages()).OfType<ToolExecuted>().Distinct().ShouldHaveSingleItem();
        Claim(done.Outcome == ToolOutcome.Succeeded, $"the command for {host} did not succeed: {done.Content}");
    }

    // ---------------------------------------------------------------- Steps: rows stored straight

    [Given("{tagged} rows of S tagged T, each newer than one older row of S with no tag")]
    public async Task RowsOfSTaggedTNewerThanOneOlderRow(int tagged)
    {
        var now = F.Clock.GetUtcNow();
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Insert(Stored("older", $"room:{_room}", now.AddHours(-1), room: _room));
        for (var i = 1; i <= tagged; i++)
            session.Insert(Stored($"tagged-{i}", $"room:{_room}", now.AddSeconds(-i), room: _room, tags: ["t"]));
        await session.SaveChangesAsync();
    }

    [Given("A's own rows from a minute, 29 days and 31 days ago, stored with no prune")]
    public async Task ARowsFromAMinute29DaysAnd31DaysAgo()
    {
        var now = F.Clock.GetUtcNow();
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Insert(Stored("age-31-days", $"person:{_a}", now.AddDays(-31)));
        session.Insert(Stored("age-29-days", $"person:{_a}", now.AddDays(-29)));
        session.Insert(Stored("age-1-minute", $"person:{_a}", now.AddMinutes(-1)));
        await session.SaveChangesAsync();
    }

    [Given("A's private chat is called {title}")]
    public async Task APrivateChatCalled(string title)
    {
        _privateRoom = await F.PrivateRoomAsync(_a);
        _privateChat = await F.StartThreadAsync(_a, _privateRoom, title);
    }

    [Given("a row of A's with an allowed host, a refused port, a cut connection, a refusal this build does not know, and 12 rows left out")]
    public async Task ARowOfEveryShape()
    {
        var row = Stored("jules", $"person:{_a}", F.Clock.GetUtcNow().AddMinutes(-1), room: _privateRoom, thread: _privateChat);
        row.Refused = 2;
        row.Up = 48_009_005;
        row.Down = 3_100_012;
        row.More = 12;
        row.Rows =
        [
            new NetworkUseRow { Host = "pypi.test", Port = 443, Count = 4, Up = 9_000, Down = 3_100_000 },
            new NetworkUseRow { Host = "ssh.test", Port = 22, Refusal = "Port", Figure = 22, Count = 1 },
            new NetworkUseRow { Host = "cdn.test", Port = 443, Count = 1, Up = 5, Down = 6, Cut = "CommandEnded" },
            new NetworkUseRow { Host = "new.test", Port = 443, Refusal = "FromABuildToCome", Figure = 5, Count = 1 },
        ];
        await StoreAsync(row);
    }

    [Given("a row of A's with a name carrying a key stored with no host, one stored with the host kept, one stored with the host kept and a refusal this build does not know, and an ordinary host")]
    public async Task ARowWithNamesThatCarriedAKey()
    {
        var row = Stored("jules", $"person:{_a}", F.Clock.GetUtcNow().AddMinutes(-1));
        row.Refused = 3;
        row.Rows =
        [
            new NetworkUseRow { Host = null, Port = 443, Refusal = "CarriesKey", Count = 1 },
            new NetworkUseRow { Host = "leaky.example", Port = 443, Refusal = "CarriesKey", Count = 1 },
            // After a rollback across a new refusal kind: the kind could be the key one, so the host is not shown (fails closed).
            new NetworkUseRow { Host = "unknown-kind.example", Port = 443, Refusal = "FromABuildToCome", Count = 1 },
            new NetworkUseRow { Host = "pypi.test", Port = 443, Count = 1, Up = 1, Down = 2 },
        ];
        await StoreAsync(row);
    }

    private NetworkUse Stored(string agent, string scope, DateTimeOffset closedAt, Guid? room = null, Guid? thread = null, string[]? tags = null) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = _org,
        RoomId = room ?? Guid.NewGuid(),
        ThreadId = thread ?? Guid.NewGuid(),
        Agent = agent,
        ClosedAt = closedAt,
        Scope = scope,
        Tags = [.. tags ?? []],
        Allowed = 1,
        Rows = [new NetworkUseRow { Host = "pypi.test", Port = 443, Count = 1, Up = 10, Down = 20 }],
    };

    private async Task StoreAsync(NetworkUse row)
    {
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Insert(row);
        await session.SaveChangesAsync();
    }

    // ---------------------------------------------------------------- Steps: the read

    [When("{who} reads their network activity")]
    public async Task ThePersonReads(string who)
    {
        await WhenRequested($"{who} reads their network activity", _people[who.Split(',')[0]], s => s.Get.Url("/api/network-activity"), answers: 200);
        // Read once: the text for the "nothing in it" claims, and the parsed answer (cloned, so the document can be disposed here).
        _text = Answered!.ReadAsText();
        using var document = JsonDocument.Parse(_text);
        Body = document.RootElement.Clone();
    }

    private string _text = "";
    private JsonElement Body { get; set; }

    private List<JsonElement> Blocks => [.. Body.GetProperty("blocks").EnumerateArray()];

    /// <summary>Each block is its first host, then " private" when the block says it ran in the person's own workspace (R1 and R3, not R2 and R4).</summary>
    private NetworkUsePage? _page;
    private QueryCounter? _reads;

    [When("B's page is read from the store, counting its round trips")]
    public async Task BsPageIsReadFromTheStoreCounting()
    {
        _reads = new QueryCounter();
        await using var session = F.Query();
        session.Logger = _reads;
        await using var scope = F.Host.Services.CreateAsyncScope();
        var org = await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(_org), CancellationToken.None);
        _page = await F.Host.Services.GetRequiredService<NetworkUseStore>().ListAsync(session, new PersonId(_b), org, CancellationToken.None);
    }

    [Then("the cap line is shown in the page: {shown}")]
    public void TheCapLineInThePageIs(bool shown) => ClaimEqual("capped", _page!.Capped, shown);

    [Then("the read took {queries} query of the rows")]
    public void TheReadTookQueries(int queries) =>
        ClaimEqual("queries of the rows", _reads!.StatementsTouching("mt_doc_networkuse"), queries);

    [Then("they read exactly {reads}")]
    public void TheyReadExactly(string reads) =>
        ThenExactly("hosts read, newest first",
            Blocks.Select(b => b.GetProperty("rows")[0].GetProperty("host").GetString()! + (b.GetProperty("private").GetBoolean() ? " private" : "")),
            reads == "nothing" ? [] : [.. reads.Split(", ")]);

    [Then("they read {reads}")]
    public void TheyReadSummary(string reads)
    {
        var agents = Blocks.Select(b => b.GetProperty("agent").GetString()!).ToList();
        ClaimEqual("what was read", agents.Count == 0 ? "0 rows" : $"{agents.Count} rows, newest {agents[0]}, oldest {agents[^1]}", reads);
    }

    [Then("they read exactly the rows of {agents}")]
    public void TheyReadAgents(params string[] agents) =>
        ThenExactly("rows read, newest first", _page is { } page ? page.Rows.Select(r => r.Agent) : Blocks.Select(b => b.GetProperty("agent").GetString()!), agents);

    [Then("the cap line is shown: {shown}")]
    public void TheCapLineIs(bool shown) => ClaimEqual("the cap line", Body.GetProperty("capped").GetBoolean(), shown);

    [Then("the one block names A's private chat by id, says Private, and holds the rows as the Network line words them")]
    public void TheOneBlockReads()
    {
        var blocks = Blocks;
        ClaimEqual("blocks", blocks.Count, 1);
        if (blocks.Count != 1) return;
        var b = blocks[0];
        ClaimEqual("the block",
            $"private={b.GetProperty("private").GetBoolean()} room={b.GetProperty("roomId").GetGuid()} thread={b.GetProperty("threadId").GetGuid()} " +
            $"agent={b.GetProperty("agent").GetString()} refused={b.GetProperty("refused").GetInt32()} more={b.GetProperty("more").GetInt32()} " +
            $"moreUp={b.GetProperty("moreUp").GetInt64()} moreDown={b.GetProperty("moreDown").GetInt64()}",
            $"private=True room={_privateRoom} thread={_privateChat} agent=jules refused=2 more=12 moreUp=48000000 moreDown=6");
        ClaimEqual("the rows", string.Join(" | ", b.GetProperty("rows").EnumerateArray().Select(r =>
                $"{r.GetProperty("host").GetString()}:{r.GetProperty("port").GetInt32()} x{r.GetProperty("count").GetInt32()} " +
                $"up {r.GetProperty("up").GetInt64()} down {r.GetProperty("down").GetInt64()} " +
                $"refused [{r.GetProperty("refused").GetString()}] cut [{r.GetProperty("cut").GetString()}]")),
            "pypi.test:443 x4 up 9000 down 3100000 refused [] cut [] | ssh.test:22 x1 up 0 down 0 refused [port 22 is closed] cut [] | " +
            "cdn.test:443 x1 up 5 down 6 refused [] cut [cut when the command ended] | (a name carrying a key):443 x1 up 0 down 0 refused [refused] cut []");
        ClaimEqual("the block's own properties", string.Join(",", b.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)),
            "agent,closedAt,gitUses,id,more,moreDown,moreGitUses,moreUp,private,refused,roomId,rows,threadId");
    }

    [Then("the chat's title is nowhere in the answer")]
    public void TheTitleIsNowhereInTheAnswer(string title) =>
        Claim(!_text.Contains(title, StringComparison.OrdinalIgnoreCase), "the chat's title is in the answer");

    [Then("the hosts are exactly {hosts}")]
    public void TheHostsAre(params string[] hosts) =>
        ThenExactly("hosts shown", Blocks.SelectMany(b => b.GetProperty("rows").EnumerateArray()).Select(r => r.GetProperty("host").GetString()!), hosts);

    [Then("no piece of the host that was kept is in the answer")]
    public void NoPieceOfTheKeptHostIsInTheAnswer(string host)
    {
        var text = _text;
        foreach (var piece in new[] { host, "leaky", "example" })
            Claim(!text.Contains(piece, StringComparison.OrdinalIgnoreCase), $"{piece} is in the answer");
    }
}
