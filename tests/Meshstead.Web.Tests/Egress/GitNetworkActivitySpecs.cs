using System.Text.Json;
using System.Text.Json.Nodes;
using Bobcat;
using Bobcat.Xunit;
using Marten;
using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;
using Meshstead.Web.Tests.Specs;

namespace Meshstead.Web.Tests.Egress;

/// <summary>
/// What a command's credential-brokered Git use leaves on the network activity page (<c>GET /api/network-activity</c>): the
/// broker's signed attempts - never a Git outcome - kept inside the command's <see cref="NetworkUse"/> row under the command
/// result's own scope and tags, so whoever may read the command may read what it attempted, and no one else; an admin gets no
/// arm of their own. The write goes through the host's own gate (a real window, the gate's admission, signing and the broker's
/// recording step) and the real <see cref="NetworkUseStore"/>; the read goes through the real endpoint. The 30-day retention and
/// a chat's deletion take a Git use with the row.
/// </summary>
[BobcatFeature("A command's Git use on the network activity page")]
public class GitNetworkActivitySpecs(MeshsteadFixture f) : MeshsteadSpec(f)
{
    private Guid _admin, _a, _b;
    private Guid _org, _room, _chat;
    private readonly Dictionary<string, Guid> _people = [];

    private EgressWindows Gate => F.Host.Services.GetRequiredService<EgressWindows>();

    private NetworkUseStore Store => F.Host.Services.GetRequiredService<NetworkUseStore>();

    // ---------------------------------------------------------------- The write through the gate

    /// <summary>
    /// The Git use rides the command row's own label: A, whom the tag names, reads the block with the Git uses exactly; B, in the
    /// room but kept out by the tag, reads nothing; and the admin, not in the room, reads nothing - no special arm for an admin.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | who       | reads                                |
        | A         | the block with the Git uses exactly  |
        | B         | nothing                              |
        | the admin | nothing                              |
        """)]
    public async Task a_commands_git_use_is_read_by_those_the_label_names_and_no_one_else(string who, string reads)
    {
        // Given an org with an admin and members A and B
        await AnOrgWithAnAdminAndMembersAAndB();
        // And a shared room S of A and B, with a chat
        await ASharedRoomSOfAAndBWithAChat();
        // And only A may read tag T
        await OnlyAMayReadTagT();
        // And a command in S's workspace brokered a push and a fetch for octocat/hello, heard by A and B
        await ACommandInSWorkspaceBrokeredAPushAndAFetch();

        // When {who} reads their network activity
        await ThePersonReads(who);

        // Then they read {reads}
        TheyRead(reads);
    }

    // ---------------------------------------------------------------- The answer's shape

    /// <summary>
    /// The block names each Git use as kind, account, operation and repository with the request count, in the order the window
    /// kept them, and says how many unique entries the window left out - the same 32-entry bound as the host rows, counted, never
    /// kept.
    /// </summary>
    [BobcatSpec]
    public async Task the_block_names_each_git_use_and_the_entries_left_out()
    {
        // Given an org with an admin and members A and B
        await AnOrgWithAnAdminAndMembersAAndB();
        // And a shared room S of A and B, with a chat
        await ASharedRoomSOfAAndBWithAChat();
        // And a row of S's with two Git uses and three entries left out
        await ARowOfSWithTwoGitUsesAndThreeLeftOut();

        // When A reads their network activity
        await ThePersonReads("A");

        // Then the block names the Git uses and the entries left out exactly
        TheGitUsesAndTheLeftOutAreNamedExactly();
    }

    /// <summary>
    /// Each operation is said in the page's own words, and a use whose request named no repository answers an empty one: the page leaves
    /// that part out.
    /// </summary>
    [BobcatTheory]
    [BobcatExamples("""
        | operation | says      |
        | Fetch     | fetch     |
        | Push      | push      |
        | ApiRead   | API read  |
        | ApiWrite  | API write |
        | GraphQl   | GraphQL   |
        """)]
    public async Task the_block_says_each_operation_in_the_pages_words(string operation, string says)
    {
        // Given an org with an admin and members A and B
        await AnOrgWithAnAdminAndMembersAAndB();
        // And a shared room S of A and B, with a chat
        await ASharedRoomSOfAAndBWithAChat();
        // And a row of S's with a use of the row's operation that named no repository
        await ARowOfSWithAUseThatNamedNoRepository(operation);

        // When A reads their network activity
        await ThePersonReads("A");

        // Then the block names the use in those words, with no repository
        TheOneGitUseIs($"github jeffcj '' {says} 4");
    }

    /// <summary>A row written before the Git fields existed answers with an empty list and zero: the block says nothing about Git.</summary>
    [BobcatSpec]
    public async Task a_row_written_before_git_fields_exists_answers_with_no_git_use()
    {
        // Given an org with an admin and members A and B
        await AnOrgWithAnAdminAndMembersAAndB();
        // And a shared room S of A and B, with a chat
        await ASharedRoomSOfAAndBWithAChat();
        // And a row of S's written before the Git fields existed
        await ARowOfSWrittenBeforeGitFieldsExisted();

        // When A reads their network activity
        await ThePersonReads("A");

        // Then the block holds no Git use
        TheBlockHoldsNoGitUse();
    }

    // ---------------------------------------------------------------- Deleting and retention

    /// <summary>A Git use goes with its chat: deleting the chat deletes the row, Git uses included.</summary>
    [BobcatSpec]
    public async Task a_git_use_goes_when_its_chat_is_deleted()
    {
        // Given an org with an admin and members A and B
        await AnOrgWithAnAdminAndMembersAAndB();
        // And a shared room S of A and B, with a chat
        await ASharedRoomSOfAAndBWithAChat();
        // And a row of that chat's with a Git use
        await ARowOfThatChatsWithAGitUse();

        // When A deletes the chat
        await WhenRequested("A deletes the chat", _a, s => s.Delete.Url($"/api/threads/{_chat}"), answers: 202);

        // Then no network use row is left
        await NoRowIsLeft();
    }

    /// <summary>The 30 days count for a Git use as for the row: one whose window closed 31 days ago is not read.</summary>
    [BobcatSpec]
    public async Task a_git_use_older_than_thirty_days_is_not_read()
    {
        // Given an org with an admin and members A and B
        await AnOrgWithAnAdminAndMembersAAndB();
        // And a shared room S of A and B, with a chat
        await ASharedRoomSOfAAndBWithAChat();
        // And a row of A's own from 31 days ago, with a Git use
        await ARowOfAFromThirtyOneDaysAgoWithAGitUse();

        // When A reads their network activity
        await ThePersonReads("A");

        // Then they read nothing
        TheyRead("nothing");
    }

    // ---------------------------------------------------------------- Steps: the people

    [Given("an org with an admin and members A and B")]
    public async Task AnOrgWithAnAdminAndMembersAAndB()
    {
        var setup = await F.SetupOrgAsync("Jeff");
        _admin = setup.PersonId;
        _a = (await F.AddPersonAsync(_admin, "A")).PersonId;
        _b = (await F.AddPersonAsync(_admin, "B")).PersonId;
        _org = await F.OrgOfAsync(_admin);
        await F.CreateAgentAsync(_admin, provider: "fake", tools: ["terminal"]);
        _people["A"] = _a;
        _people["B"] = _b;
        _people["the admin"] = _admin;
    }

    [Given("a shared room S of A and B, with a chat")]
    public async Task ASharedRoomSOfAAndBWithAChat()
    {
        _room = await F.CreateSharedRoomAsync(_a, "S", [_b], ["jules"]);
        _chat = await F.StartThreadAsync(_a, _room);
    }

    [Given("only A may read tag T")]
    public Task OnlyAMayReadTagT() =>
        F.Host.Scenario(s =>
        {
            s.AsPerson(_admin);
            // The rule store keeps a tag in lower case, so rows are tagged "t".
            s.Put.Json(new[] { new { tag = "T", visibleOnlyTo = new[] { _a } } }).ToUrl("/api/org/tag-rules");
            s.StatusCodeShouldBe(204);
        });

    // ---------------------------------------------------------------- Steps: the write

    private IGitConnectionKind _kind = null!;
    private Guid _connectionId;

    [Given("a command in S's workspace brokered a push and a fetch for octocat/hello, heard by A and B")]
    public async Task ACommandInSWorkspaceBrokeredAPushAndAFetch()
    {
        _kind = F.Host.Services.GetRequiredService<GitProviderCatalog>().ForKind("github")
            ?? throw new InvalidOperationException("the test host registers no github kind");
        _connectionId = Guid.NewGuid();
        var key = WorkspaceKey.ForRoom(_room);
        using var window = await Gate.OpenAsync(key, new OrgId(_org), new RoomId(_room), ResolvedGit(), CancellationToken.None);
        Brokered(key, GitOperation.Push);
        Brokered(key, GitOperation.Fetch);
        var ctx = new TurnContext(new OrgId(_org), new RoomId(_room), new ThreadId(_chat), new PersonId(_a),
            new HashSet<PersonId> { new(_a), new(_b) }, new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));
        // The row is labelled exactly as the command's result is: the room's scope, tagged t as the room's workspace was.
        await Store.AddAsync(ctx, window.Record,
            new Visibility(Scope.Room(new RoomId(_room)), new HashSet<string> { "t" }, new HashSet<PersonId>()), CancellationToken.None);
    }

    private Func<CancellationToken, Task<IReadOnlyList<GitTransportOption>>> ResolvedGit() =>
        _ => Task.FromResult<IReadOnlyList<GitTransportOption>>(
            [new(new(_kind.Id, _kind.GitHost), _kind, _connectionId,
                new GitConnectionLease(_kind, _connectionId, "jeffcj", "window-secret-0123456789abcd"))]);

    /// <summary>The gate's own steps for one brokered attempt, ending where the broker's recording call sits: the connection
    /// admitted, opened, signed, then the attempt recorded for the repository and operation.</summary>
    private void Brokered(string key, GitOperation operation)
    {
        using var connection = Gate.Register(key);
        Claim(connection.Admit(EgressKind.Http, _kind.GitHost, 443, overRate: false, maxOpen: 64) is null,
            "the brokered connection was let through");
        Claim(connection.Open() == EgressAnswer.Ok, "the brokered connection opened");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{_kind.GitHost}/octocat/hello/info/refs");
        Claim(connection.Sign(request), "the gate signed the brokered request");
        Claim(request.Headers.Authorization is not null, "the signature attached the credential");
        connection.GitUsed("octocat/hello", operation);
        connection.Moved(120, 480);
        connection.Ended(EgressEnd.Closed);
    }

    // ---------------------------------------------------------------- Steps: rows stored straight

    private NetworkUse Stored(string scope, DateTimeOffset closedAt) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = _org,
        RoomId = _room,
        ThreadId = Guid.NewGuid(),
        Agent = "jules",
        ClosedAt = closedAt,
        Scope = scope,
        Allowed = 1,
        Rows = [new NetworkUseRow { Host = "github.com", Port = 443, Count = 1, Up = 10, Down = 20 }],
    };

    private async Task StoreAsync(NetworkUse row)
    {
        await using var session = F.Host.DocumentStore().LightweightSession();
        session.Insert(row);
        await session.SaveChangesAsync();
    }

    [Given("a row of S's with two Git uses and three entries left out")]
    public async Task ARowOfSWithTwoGitUsesAndThreeLeftOut()
    {
        var row = Stored($"room:{_room}", F.Clock.GetUtcNow().AddMinutes(-1));
        row.GitUses =
        [
            new GitUse("github", Guid.NewGuid(), "jeffcj", "octocat/hello", GitOperation.Push, 2),
            new GitUse("github", Guid.NewGuid(), "octocat", "octocat/upstream", GitOperation.Fetch, 1),
        ];
        row.MoreGitUses = 3;
        await StoreAsync(row);
    }

    [Given("a row of S's with a use of {operation} that named no repository")]
    public async Task ARowOfSWithAUseThatNamedNoRepository(string operation)
    {
        var row = Stored($"room:{_room}", F.Clock.GetUtcNow().AddMinutes(-1));
        row.GitUses = [new GitUse("github", Guid.NewGuid(), "jeffcj", "", Enum.Parse<GitOperation>(operation), 4)];
        await StoreAsync(row);
    }

    [Then("the block's one Git use is {use}")]
    public void TheOneGitUseIs(string use)
    {
        using var answer = JsonDocument.Parse(_text);
        var uses = answer.RootElement.GetProperty("blocks")[0].GetProperty("gitUses");
        ThenExactly("Git uses", uses.EnumerateArray().Select(u =>
            $"{u.GetProperty("kind").GetString()} {u.GetProperty("account").GetString()} '{u.GetProperty("repository").GetString()}' {u.GetProperty("operation").GetString()} {u.GetProperty("requests").GetInt32()}"), use);
    }

    [Given("a row of S's written before the Git fields existed")]
    public async Task ARowOfSWrittenBeforeGitFieldsExisted()
    {
        var row = Stored($"room:{_room}", F.Clock.GetUtcNow().AddMinutes(-1));
        // Written with the application's own Marten serializer, then the two Git properties are removed and
        // the JSON is inserted raw: the document on disk is exactly what a build before the fields wrote, so
        // the read under test is the historical shape, not a fresh row that happens to serialize empty.
        var node = JsonNode.Parse(F.Host.DocumentStore().Options.Serializer().ToJson(row))!.AsObject();
        foreach (var name in node.Select(p => p.Key)
                     .Where(k => k.Equals(nameof(NetworkUse.GitUses), StringComparison.OrdinalIgnoreCase)
                              || k.Equals(nameof(NetworkUse.MoreGitUses), StringComparison.OrdinalIgnoreCase))
                     .ToList())
            node.Remove(name);
        await using var connection = new Npgsql.NpgsqlConnection(F.ConnectionString);
        await connection.OpenAsync();
        await using var insert = new Npgsql.NpgsqlCommand(
            $"insert into {F.Host.DocumentStore().Options.DatabaseSchemaName}.mt_doc_networkuse (id, data) values (@id, @data::jsonb)", connection);
        insert.Parameters.AddWithValue("id", row.Id);
        insert.Parameters.AddWithValue("data", node.ToJsonString());
        Claim(await insert.ExecuteNonQueryAsync() == 1, "the historical row was inserted");
    }

    [Given("a row of that chat's with a Git use")]
    public async Task ARowOfThatChatsWithAGitUse()
    {
        var row = Stored($"room:{_room}", F.Clock.GetUtcNow().AddMinutes(-1));
        row.ThreadId = _chat;
        row.GitUses = [new GitUse("github", Guid.NewGuid(), "jeffcj", "octocat/hello", GitOperation.Push, 1)];
        await StoreAsync(row);
    }

    [Given("a row of A's own from 31 days ago, with a Git use")]
    public async Task ARowOfAFromThirtyOneDaysAgoWithAGitUse()
    {
        var row = Stored($"person:{_a}", F.Clock.GetUtcNow().AddDays(-31));
        row.GitUses = [new GitUse("github", Guid.NewGuid(), "jeffcj", "octocat/hello", GitOperation.Push, 1)];
        await StoreAsync(row);
    }

    // ---------------------------------------------------------------- Steps: the read

    [When("{who} reads their network activity")]
    public async Task ThePersonReads(string who)
    {
        await WhenRequested($"{who} reads their network activity", _people[who], s => s.Get.Url("/api/network-activity"), answers: 200);
        _text = Answered!.ReadAsText();
        using var document = JsonDocument.Parse(_text);
        Body = document.RootElement.Clone();
    }

    private string _text = "";
    private JsonElement Body { get; set; }

    private List<JsonElement> Blocks => [.. Body.GetProperty("blocks").EnumerateArray()];

    [Then("they read {reads}")]
    public void TheyRead(string reads)
    {
        if (reads == "nothing") TheyReadNothing();
        else TheyReadTheGitUsesExactly();
    }

    private void TheyReadNothing()
    {
        ThenNone("blocks in the answer", Blocks.Select(b => b.GetProperty("id").ToString()));
        Claim(!_text.Contains("octocat", StringComparison.Ordinal), "the repository or account is in the answer");
    }

    private void TheyReadTheGitUsesExactly()
    {
        var blocks = Blocks;
        ClaimEqual("blocks", blocks.Count, 1);
        if (blocks.Count != 1) return;
        var b = blocks[0];
        ClaimEqual("the block's own properties", string.Join(",", b.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)),
            "agent,closedAt,gitUses,id,more,moreDown,moreGitUses,moreUp,private,refused,roomId,rows,threadId");
        ClaimEqual("private", b.GetProperty("private").GetBoolean(), false);
        ClaimEqual("room", b.GetProperty("roomId").GetGuid(), _room);
        ClaimEqual("the git uses", string.Join(" | ", b.GetProperty("gitUses").EnumerateArray().Select(g =>
                $"{g.GetProperty("kind").GetString()} {g.GetProperty("account").GetString()} {g.GetProperty("operation").GetString()} " +
                $"{g.GetProperty("repository").GetString()} x{g.GetProperty("requests").GetInt32()}")),
            "github jeffcj push octocat/hello x1 | github jeffcj fetch octocat/hello x1");
        ClaimEqual("the git uses left out", b.GetProperty("moreGitUses").GetInt32(), 0);
    }

    [Then("the block names the Git uses and the entries left out exactly")]
    public void TheGitUsesAndTheLeftOutAreNamedExactly()
    {
        var blocks = Blocks;
        ClaimEqual("blocks", blocks.Count, 1);
        if (blocks.Count != 1) return;
        var b = blocks[0];
        ClaimEqual("the git uses", string.Join(" | ", b.GetProperty("gitUses").EnumerateArray().Select(g =>
                $"{g.GetProperty("kind").GetString()} {g.GetProperty("account").GetString()} {g.GetProperty("operation").GetString()} " +
                $"{g.GetProperty("repository").GetString()} x{g.GetProperty("requests").GetInt32()}")),
            "github jeffcj push octocat/hello x2 | github octocat fetch octocat/upstream x1");
        ClaimEqual("the git uses left out", b.GetProperty("moreGitUses").GetInt32(), 3);
    }

    [Then("the block holds no Git use")]
    public void TheBlockHoldsNoGitUse()
    {
        var blocks = Blocks;
        ClaimEqual("blocks", blocks.Count, 1);
        if (blocks.Count != 1) return;
        var b = blocks[0];
        ThenNone("git uses in the block", b.GetProperty("gitUses").EnumerateArray().Select(g => g.ToString()));
        ClaimEqual("the git uses left out", b.GetProperty("moreGitUses").GetInt32(), 0);
    }

    [Then("no network use row is left")]
    public async Task NoRowIsLeft()
    {
        await using var q = F.Query();
        ThenNone("network use rows", (await q.Query<NetworkUse>().ToListAsync()).Select(r => r.Id.ToString()));
    }
}
