using Marten;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;
using Microsoft.Extensions.Logging;
using Npgsql;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The mechanisms around a command's network use row (<see cref="NetworkUse"/>) that need the database misbehaving or the clock moved: a
/// command given up on that had connected, a row that cannot be written, and the 30-day prune (what it deletes, at most once an hour, and
/// that its failure is swallowed). The rules a person would state are specifications: <c>NetworkUseSpecs</c>.
/// </summary>
[Collection("meshstead")]
public class NetworkUseTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string Connected = "Network: pypi.test:443 ↓ 2.5 MB ↑ 4 KB";

    private EgressWindows Gate => f.Host.Services.GetRequiredService<EgressWindows>();

    private string Schema => f.Host.DocumentStore().Options.DatabaseSchemaName;

    /// <summary>A private command of Jeff's, as the agent module would send it.</summary>
    private async Task<ExecuteTool> PrivateCallAsync(Family fam, int budget = 210)
    {
        await using var q = f.Query();
        var org = (await q.LoadAsync<ConversationThread>(fam.PJThread))!.OrgId;
        var turn = Guid.NewGuid();
        return new ExecuteTool(fam.PJThread, turn, 1, new ToolCall("c1", "terminal", """{"command":"pip download requests"}"""),
            new TurnContextWire(org, fam.PJ, fam.PJThread, fam.Jeff, [fam.Jeff], "jules", turn),
            DateTimeOffset.UtcNow.AddMinutes(1), BudgetSeconds: budget);
    }

    private async Task<ToolExecuted> ExecutedAsync(ExecuteTool cmd)
    {
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .Where(m => m is ToolExecuted or ToolApprovalNeeded).Distinct().ShouldHaveSingleItem().ShouldBeOfType<ToolExecuted>();
    }

    /// <summary>One allowed connection to pypi.test:443 on workspace <paramref name="key"/>'s socket (4 KB up, 2.5 MB down), ended and gone.</summary>
    private void Connect(string key)
    {
        using var c = Gate.Register(key);
        c.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 64).ShouldBeNull();
        c.Open().ShouldBe(EgressAnswer.Ok);
        c.Moved(4_000, 2_500_000);
        c.Ended(EgressEnd.Closed);
    }

    private async Task<List<NetworkUse>> RowsAsync()
    {
        await using var q = f.Query();
        return [.. await q.Query<NetworkUse>().ToListAsync()];
    }

    private async Task<List<NetworkUse>> RowsEventuallyAsync(int count)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var rows = await RowsAsync();
            if (rows.Count == count || DateTime.UtcNow > until) return rows;
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// A command the turn gave up on (its time ran out) after it connected: the bytes left, so its row is written when the sandbox call ends,
    /// with no token of the cancelled turn. (A command the person stopped ends the same way.) While the command still runs there is no row:
    /// the window is still open.
    /// </summary>
    [Fact]
    public async Task a_command_given_up_on_after_it_connected_still_leaves_its_row()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["terminal"]);
        var key = WorkspaceKey.ForPerson(fam.Jeff, "jules");
        var reached = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        f.Sandbox.BeforeCommand = async (_, _) =>
        {
            reached.TrySetResult();
            Connect(key);
            await release.Task;
        };

        var reply = await ExecutedAsync(await PrivateCallAsync(fam, budget: 3));

        reached.Task.IsCompleted.ShouldBeTrue("the sandbox was never reached within the 3 s budget: a slow host, not a bug");
        reply.Content.ShouldStartWith("terminal did not finish within 3 seconds");
        (await RowsAsync()).ShouldBeEmpty("the command is still running");
        release.SetCanceled();

        var rows = await RowsEventuallyAsync(1);
        rows.ShouldHaveSingleItem().Rows.Select(r => $"{r.Host}:{r.Port}").ShouldBe(["pypi.test:443"]);
    }

    /// <summary>
    /// The Git uses ride inside the row's own document: written by the store with the row, read back from the database with it,
    /// no table of their own.
    /// </summary>
    [Fact]
    public async Task git_uses_are_stored_with_the_row_and_read_back_with_it()
    {
        var id = Guid.NewGuid();
        var record = new EgressRecord(1, 0, 10, 20,
            [new EgressRow("github.com", 443, EgressAnswer.Ok, 1, 10, 20, null)], 0,
            [new GitUse("github", id, "octocat", "octo/hello", GitOperation.Fetch, 2)], 1);

        await OwnStore(new TestClock()).AddAsync(Ctx(Guid.NewGuid()), record,
            Visibility.Of(Scope.Person(new PersonId(Guid.NewGuid()))), CancellationToken.None);

        var row = (await RowsAsync()).ShouldHaveSingleItem();
        row.GitUses.ShouldBe([new GitUse("github", id, "octocat", "octo/hello", GitOperation.Fetch, 2)]);
        row.MoreGitUses.ShouldBe(1);
    }

    /// <summary>
    /// A row that cannot be written changes nothing the command's result says, and what is logged is the failure's type and the turn, never
    /// a host or the database's words. The failure is a trigger that refuses every insert, dropped again at the end.
    /// </summary>
    [Fact]
    public async Task a_row_that_cannot_be_written_leaves_the_commands_result_as_it_was()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["terminal"]);
        var key = WorkspaceKey.ForPerson(fam.Jeff, "jules");
        f.Sandbox.BeforeCommand = (_, _) => { Connect(key); return Task.CompletedTask; };
        var call = await PrivateCallAsync(fam);

        ToolExecuted? reply = null;
        await RefusingAsync("insert", async () => reply = await ExecutedAsync(call));

        reply.ShouldNotBeNull().Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldBe("exit 0\n" + Connected);
        (await RowsAsync()).ShouldBeEmpty();
        var logged = f.Logs.Entries.Where(e => e.Contains("could not be recorded")).ShouldHaveSingleItem();
        logged.ShouldContain($"The network use of turn {call.TurnId} could not be recorded (");
        logged.ShouldNotContain("pypi.test");
        logged.ShouldNotContain("refused");
    }

    private NetworkUseStore OwnStore(TestClock clock) =>
        new(f.Host.DocumentStore(), clock, f.Host.Services.GetRequiredService<ILogger<NetworkUseStore>>());

    private static TurnContext Ctx(Guid org) => new(new OrgId(org), new RoomId(Guid.NewGuid()), new ThreadId(Guid.NewGuid()),
        new PersonId(Guid.NewGuid()), new HashSet<PersonId>(), new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));

    private static readonly EgressRecord OneConnection = new(1, 0, 10, 20,
        [new EgressRow("pypi.test", 443, EgressAnswer.Ok, 1, 10, 20, null)], 0);

    private static NetworkUse Aged(string name, DateTimeOffset closedAt) => new()
    {
        Id = Guid.NewGuid(), Agent = name, ClosedAt = closedAt, Scope = "person:" + Guid.NewGuid(),
    };

    private async Task StoreAsync(params NetworkUse[] rows)
    {
        await using var session = f.Host.DocumentStore().LightweightSession();
        foreach (var row in rows) session.Insert(row);
        await session.SaveChangesAsync();
    }

    private async Task<List<string>> NamesAsync() => [.. (await RowsAsync()).Select(r => r.Agent).Order(StringComparer.Ordinal)];

    /// <summary>
    /// An insert prunes the whole install: a row whose window closed more than 30 days ago goes, whoever's it was, and one closed 29 days
    /// ago stays, with the row just written.
    /// </summary>
    [Fact]
    public async Task an_insert_prunes_every_row_older_than_30_days_and_keeps_the_rest()
    {
        var clock = new TestClock();
        var now = clock.GetUtcNow();
        await StoreAsync(Aged("31 days", now.AddDays(-31)), Aged("29 days", now.AddDays(-29)), Aged("another org, 40 days", now.AddDays(-40)));

        await OwnStore(clock).AddAsync(Ctx(Guid.NewGuid()), OneConnection, Visibility.Of(Scope.Person(new PersonId(Guid.NewGuid()))), CancellationToken.None);

        (await NamesAsync()).ShouldBe(["29 days", "jules"]);
    }

    /// <summary>The prune runs at most once an hour in a process: a second insert within the hour leaves an old row, one after it takes it.</summary>
    [Fact]
    public async Task the_prune_runs_at_most_once_an_hour()
    {
        var clock = new TestClock();
        var store = OwnStore(clock);
        var label = Visibility.Of(Scope.Person(new PersonId(Guid.NewGuid())));
        await store.AddAsync(Ctx(Guid.NewGuid()), OneConnection, label, CancellationToken.None);
        await StoreAsync(Aged("31 days", clock.GetUtcNow().AddDays(-31)));

        clock.Advance(TimeSpan.FromMinutes(59));
        await store.AddAsync(Ctx(Guid.NewGuid()), OneConnection, label, CancellationToken.None);
        (await NamesAsync()).ShouldBe(["31 days", "jules", "jules"]);

        clock.Advance(TimeSpan.FromMinutes(2));
        await store.AddAsync(Ctx(Guid.NewGuid()), OneConnection, label, CancellationToken.None);
        (await NamesAsync()).ShouldBe(["jules", "jules", "jules"]);
    }

    /// <summary>A prune that fails is logged by its type and swallowed: the row just written stays, and nothing is thrown to the command.</summary>
    [Fact]
    public async Task a_prune_that_fails_is_logged_by_type_and_never_thrown()
    {
        var clock = new TestClock();
        await StoreAsync(Aged("31 days", clock.GetUtcNow().AddDays(-31)));

        await RefusingAsync("delete", async () =>
            await OwnStore(clock).AddAsync(Ctx(Guid.NewGuid()), OneConnection, Visibility.Of(Scope.Person(new PersonId(Guid.NewGuid()))), CancellationToken.None));

        (await NamesAsync()).ShouldBe(["31 days", "jules"]);
        var logged = f.Logs.Entries.Where(e => e.Contains("could not be pruned")).ShouldHaveSingleItem();
        logged.ShouldMatch(@"^Warning \S+: Old network use could not be pruned \(\w+\)$");
    }

    /// <summary>Runs <paramref name="act"/> with a trigger that refuses every <paramref name="operation"/> on the table, and drops it after.</summary>
    private async Task RefusingAsync(string operation, Func<Task> act)
    {
        var table = $"{Schema}.mt_doc_networkuse";
        var name = $"refuse_network_use_{operation}";
        await using var connection = new NpgsqlConnection(f.ConnectionString);
        await connection.OpenAsync();
        async Task RunAsync(string sql) { await using var c = new NpgsqlCommand(sql, connection); await c.ExecuteNonQueryAsync(); }
        await RunAsync($"create or replace function {Schema}.{name}() returns trigger language plpgsql as $$ begin raise exception 'refused by the test'; end $$");
        await RunAsync($"create trigger {name} before {operation} on {table} for each statement execute function {Schema}.{name}()");
        try
        {
            await act();
        }
        finally
        {
            await RunAsync($"drop trigger if exists {name} on {table}");
            await RunAsync($"drop function if exists {Schema}.{name}()");
        }
    }
}
