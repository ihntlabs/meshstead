using Npgsql;
using Meshstead.Orgs;
using Meshstead.Rooms;

namespace Meshstead.Web.Tests.Leak;

/// <summary>
/// The history reader narrows candidates in SQL. The narrowing is a superset of what
/// <see cref="VisibilityPolicy.UsableFor"/> accepts, so it saves round trips and never hides a record.
/// </summary>
[Collection("meshstead")]
public class ReaderPrefilterTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task reader_skips_invisible_records_without_paging_through_them()
    {
        var fam = await f.FamilyAsync();
        // Oldest first: three room records Jeff may see, then 450 newer records only Amanda may see.
        // Walking back from the newest, an in-memory filter pages through all 450 before it finds them.
        var visible = new List<Seed>
        {
            new("room one"), new("room two"), new("room three"),
        };
        await SeedAsync(fam.GThread, fam.Jeff, visible);
        await SeedAsync(fam.GThread, fam.Amanda, Enumerable.Range(0, 450).Select(i => new Seed($"amanda {i}", Scope: $"person:{fam.Amanda}")).ToList());

        var counter = new QueryCounter();
        await using var session = f.Query();
        session.Logger = counter;
        var org = await SnapshotAsync(fam.GThread);
        var reader = new MartenConversationReader(session);

        var records = await reader.ReadAsync(new ThreadId(fam.GThread), new HashSet<PersonId> { new(fam.Jeff) }, org, 3, default);

        records.Select(r => r.Text).ShouldBe(["room one", "room two", "room three"]);
        counter.Commands.ShouldBe(1, "the invisible records should be skipped in SQL, not paged through");
    }

    [Fact]
    public async Task prefilter_never_hides_a_usable_record()
    {
        var fam = await f.FamilyAsync();
        await f.WorkTagRuleAsync(fam.Jeff);
        var orgId = (await SnapshotAsync(fam.GThread)).Id.Value;
        var otherOrg = Guid.NewGuid();
        var otherRoom = Guid.NewGuid();

        // Every scope kind (and an unparseable one), unshared and shared with each person, plus a tag
        // rule and the guest flag. All in one thread: the thread is the reader's unit, not the scope.
        string[] scopes =
        [
            $"person:{fam.Jeff}", $"person:{fam.Amanda}", $"person:{fam.Gus}",
            $"room:{fam.G}", $"room:{fam.PJ}", $"room:{otherRoom}",
            $"org:{orgId}", $"org:{otherOrg}",
            "agent:jules",
            "nonsense",
            // Not the canonical spelling, but Scope.TryParse (Guid "D", any case) accepts it.
            $"room:{fam.G.ToString().ToUpperInvariant()}", $"person:{fam.Jeff.ToString().ToUpperInvariant()}",
            $"org:{orgId.ToString().ToUpperInvariant()}",
        ];
        Guid[][] shares = [[], [fam.Jeff], [fam.Amanda], [fam.Gus], [fam.Jeff, fam.Amanda]];
        var seeds = new List<Seed>();
        foreach (var scope in scopes)
            foreach (var shared in shares)
                foreach (var tags in new[] { Array.Empty<string>(), ["work"] })
                    foreach (var guest in new[] { false, true })
                        seeds.Add(new Seed($"{scope}|{string.Join(",", shared)}|{string.Join(",", tags)}|{guest}", scope, shared, tags, guest));
        await SeedAsync(fam.GThread, fam.Jeff, seeds);

        await using var q = f.Query();
        var history = (await q.Query<MessageRecord>().Where(m => m.ThreadId == fam.GThread).ToListAsync()).OrderBy(m => m.Version).ToList();
        history.Count.ShouldBe(seeds.Count);
        var org = await SnapshotAsync(fam.GThread);
        var reader = new MartenConversationReader(q);

        HashSet<PersonId>[] audiences =
        [
            [new(fam.Jeff)], [new(fam.Amanda)], [new(fam.Gus)],
            [new(fam.Jeff), new(fam.Amanda)], [new(fam.Jeff), new(fam.Gus)],
        ];
        foreach (var audience in audiences)
        {
            var expected = history.Where(r => VisibilityPolicy.UsableFor(audience, r.ToVisibility(), org)).Select(r => r.Text).ToList();
            var actual = (await reader.ReadAsync(new ThreadId(fam.GThread), audience, org, MartenConversationReader.MaxLast, default)).Select(r => r.Text).ToList();
            actual.ShouldBe(expected, $"audience {{{string.Join(", ", audience.Select(p => p.Value))}}}");
        }
        // The table must exercise the policy on both sides, or equality proves nothing.
        history.Count(r => VisibilityPolicy.UsableFor(audiences[0], r.ToVisibility(), org)).ShouldBeGreaterThan(0);
        history.Count(r => !VisibilityPolicy.UsableFor(audiences[0], r.ToVisibility(), org)).ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task a_call_result_the_audience_may_not_all_see_comes_back_withheld()
    {
        var fam = await f.FamilyAsync();
        var question = await PostAsync(fam.GThread, fam.Jeff, "what's my code?");
        await StepAsync(fam.GThread, question, new Result("c1", $"person:{fam.Jeff}", Content: "4242"), new Result("c2", $"room:{fam.G}", Content: "room fact"));
        var org = await SnapshotAsync(fam.GThread);

        // One session with an identity map for both reads: withholding must change only the copy handed
        // back, never the stored record, or the second read would inherit the first audience's cut.
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().IdentitySession();
        var reader = new MartenConversationReader(session);

        var both = await reader.ReadContextAsync(new ThreadId(fam.GThread), new HashSet<PersonId> { new(fam.Jeff), new(fam.Amanda) }, org, default);
        var calls = both.Steps.ShouldHaveSingleItem().Calls;
        calls[0].Content.ShouldBeNull();
        calls[0].Withheld.ShouldBeTrue();
        calls[1].Content.ShouldBe("room fact");
        calls[1].Withheld.ShouldBeFalse();

        var jeff = (await reader.ReadContextAsync(new ThreadId(fam.GThread), new HashSet<PersonId> { new(fam.Jeff) }, org, default)).Steps.ShouldHaveSingleItem().Calls[0];
        jeff.Content.ShouldBe("4242");
        jeff.Withheld.ShouldBeFalse();
    }

    [Fact]
    public async Task a_work_tagged_result_is_withheld_from_amanda()
    {
        var fam = await f.FamilyAsync();
        await f.WorkTagRuleAsync(fam.Jeff);
        var question = await PostAsync(fam.GThread, fam.Jeff, "what's on at work?");
        await StepAsync(fam.GThread, question, new Result("c1", $"room:{fam.G}", ["work"], "9000"));
        var org = await SnapshotAsync(fam.GThread);

        foreach (var audience in new[] { new[] { fam.Jeff, fam.Amanda }, [fam.Amanda] })
        {
            var call = (await ReadContextAsync(fam.GThread, org, audience)).Steps.ShouldHaveSingleItem().Calls.ShouldHaveSingleItem();
            call.Content.ShouldBeNull($"{audience.Length} in the audience");
            call.Withheld.ShouldBeTrue();
        }
        (await ReadContextAsync(fam.GThread, org, fam.Jeff)).Steps.ShouldHaveSingleItem().Calls[0].Content.ShouldBe("9000");
    }

    [Fact]
    public async Task a_result_with_an_unreadable_scope_is_withheld_from_everyone()
    {
        var fam = await f.FamilyAsync();
        var question = await PostAsync(fam.GThread, fam.Jeff, "go");
        // Shared with everyone, guest-visible: an unreadable scope still wins.
        await StepAsync(fam.GThread, question,
            new Result("c1", "nonsense", Content: "x1", SharedWith: [fam.Jeff, fam.Amanda], GuestVisible: true),
            new Result("c2", "", Content: "x2", SharedWith: [fam.Jeff, fam.Amanda]),
            new Result("c3", $"room:not-a-guid", Content: "x3", SharedWith: [fam.Jeff, fam.Amanda]));
        var org = await SnapshotAsync(fam.GThread);

        foreach (var audience in new[] { new[] { fam.Jeff }, [fam.Amanda], [fam.Jeff, fam.Amanda] })
        {
            var calls = (await ReadContextAsync(fam.GThread, org, audience)).Steps.ShouldHaveSingleItem().Calls;
            calls.Count.ShouldBe(3);
            calls.ShouldAllBe(c => c.Content == null && c.Withheld);
        }
    }

    [Fact]
    public async Task a_call_not_done_yet_has_no_content_and_is_not_withheld()
    {
        var fam = await f.FamilyAsync();
        var question = await PostAsync(fam.GThread, fam.Jeff, "go");
        await StepAsync(fam.GThread, question, new Result("c1", null, Content: null));
        var org = await SnapshotAsync(fam.GThread);

        var call = (await ReadContextAsync(fam.GThread, org, fam.Jeff, fam.Amanda)).Steps.ShouldHaveSingleItem().Calls.ShouldHaveSingleItem();
        call.State.ShouldBe(StepCallState.Running);
        call.Content.ShouldBeNull();
        call.Withheld.ShouldBeFalse();
    }

    [Fact]
    public async Task steps_replying_to_a_message_outside_the_window_are_not_returned()
    {
        var fam = await f.FamilyAsync();
        var oldest = await PostAsync(fam.GThread, fam.Jeff, "oldest");
        await SeedAsync(fam.GThread, fam.Jeff, Enumerable.Range(0, MartenConversationReader.MaxLast - 1).Select(i => new Seed($"m{i}")).ToList());
        var newest = await PostAsync(fam.GThread, fam.Jeff, "newest");
        await StepAsync(fam.GThread, oldest, new Result("old", $"room:{fam.G}", Content: "old result"));
        await StepAsync(fam.GThread, newest, new Result("new", $"room:{fam.G}", Content: "new result"));
        var org = await SnapshotAsync(fam.GThread);

        var context = await ReadContextAsync(fam.GThread, org, fam.Jeff);

        context.Messages.Count.ShouldBe(MartenConversationReader.MaxLast);
        context.Messages.ShouldNotContain(m => m.Id == oldest);
        context.Messages[^1].Id.ShouldBe(newest);
        context.Steps.ShouldHaveSingleItem().InReplyTo.ShouldBe(newest);
    }

    [Fact]
    public async Task steps_are_left_out_when_the_audience_is_not_all_in_the_threads_room()
    {
        var fam = await f.FamilyAsync();
        var orgId = (await SnapshotAsync(fam.GThread)).Id.Value;
        // Gus (a guest, not in G) may read this org-wide message, so it comes back for {Jeff, Gus}...
        await SeedAsync(fam.GThread, fam.Jeff, [new Seed("for everyone", $"org:{orgId}", GuestVisible: true)]);
        var question = await IdOfAsync(fam.GThread, "for everyone");
        await StepAsync(fam.GThread, question, new Result("c1", $"org:{orgId}", Content: "everyone's", GuestVisible: true));
        var org = await SnapshotAsync(fam.GThread);

        // ...but the step was taken in G, which Gus is not in.
        var mixed = await ReadContextAsync(fam.GThread, org, fam.Jeff, fam.Gus);
        mixed.Messages.ShouldHaveSingleItem().Id.ShouldBe(question);
        mixed.Steps.ShouldBeEmpty();
        (await ReadContextAsync(fam.GThread, org, fam.Jeff)).Steps.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task steps_come_back_in_stream_order()
    {
        var fam = await f.FamilyAsync();
        var question = await PostAsync(fam.GThread, fam.Jeff, "go");
        var turn = Guid.NewGuid();
        await StepAsync(fam.GThread, question, turn, 2, new Result("b", $"room:{fam.G}", Content: "two"));
        await StepAsync(fam.GThread, question, turn, 1, new Result("a", $"room:{fam.G}", Content: "one"));
        var org = await SnapshotAsync(fam.GThread);

        (await ReadContextAsync(fam.GThread, org, fam.Jeff)).Steps.Select(s => s.Step).ShouldBe([2, 1]);
    }

    private sealed record Result(string CallId, string? Scope, string[]? Tags = null, string? Content = "out", Guid[]? SharedWith = null, bool GuestVisible = false);

    private async Task<ConversationContext> ReadContextAsync(Guid threadId, OrgSnapshot org, params Guid[] audience)
    {
        await using var q = f.Query();
        return await new MartenConversationReader(q).ReadContextAsync(new ThreadId(threadId), audience.Select(p => new PersonId(p)).ToHashSet(), org, default);
    }

    /// <summary>Test-only: posts one room message and returns its id.</summary>
    private async Task<Guid> PostAsync(Guid threadId, Guid author, string text)
    {
        await SeedAsync(threadId, author, [new Seed(text)]);
        return await IdOfAsync(threadId, text);
    }

    private async Task<Guid> IdOfAsync(Guid threadId, string text)
    {
        await using var q = f.Query();
        return (await q.Query<MessageRecord>().Where(m => m.ThreadId == threadId && m.Text == text).SingleAsync()).Id;
    }

    private Task StepAsync(Guid threadId, Guid inReplyTo, params Result[] results) => StepAsync(threadId, inReplyTo, Guid.NewGuid(), 1, results);

    /// <summary>
    /// Test-only: appends a decided step straight to the thread stream, then a completion for every
    /// result with a scope (a null scope leaves that call running).
    /// </summary>
    private async Task StepAsync(Guid threadId, Guid inReplyTo, Guid turn, int step, params Result[] results)
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var now = DateTimeOffset.UtcNow;
        session.Events.Append(threadId, new TurnStepDecided(turn, step, inReplyTo, "jules", null,
            [.. results.Select(r => new RequestedCall(r.CallId, "echo_tool", "{}"))], null, [], now));
        foreach (var r in results.Where(r => r.Scope is not null))
            session.Events.Append(threadId, new ToolCallCompleted(turn, step, r.CallId, Meshstead.Tools.ToolOutcome.Succeeded, r.Content!, r.Scope!,
                [.. r.Tags ?? []], [.. r.SharedWith ?? []], r.GuestVisible, false, now));
        await session.SaveChangesAsync();
    }

    private const string MessageTable = "mt_doc_messagerecord";

    [Fact]
    public async Task counting_many_threads_messages_is_one_query()
    {
        var fam = await f.FamilyAsync();
        var two = await f.StartThreadAsync(fam.Jeff, fam.G, "Two");
        var none = await f.StartThreadAsync(fam.Jeff, fam.G, "None");
        var five = await f.StartThreadAsync(fam.Jeff, fam.G, "Five");
        var notAsked = await f.StartThreadAsync(fam.Jeff, fam.G, "Not asked about");
        await SeedAsync(two, fam.Jeff, [new("a"), new("b")]);
        await SeedAsync(five, fam.Jeff, Enumerable.Range(0, 5).Select(i => new Seed($"m{i}")).ToList());
        await SeedAsync(notAsked, fam.Jeff, [new("x"), new("y"), new("z")]);
        var unknown = Guid.NewGuid();

        var counter = new QueryCounter();
        await using var session = f.Query();
        session.Logger = counter;
        var counts = await new MartenConversationReader(session).CountMessagesAsync([two, none, five, unknown], default);

        // A thread with no message, and an id that is no thread, read 0; a thread that was not asked about is not in the answer.
        counts.ShouldBe(new Dictionary<Guid, int> { [two] = 2, [none] = 0, [five] = 5, [unknown] = 0 }, ignoreOrder: true);
        counter.Commands.ShouldBe(1, "one query for all of them, not one each");
        counter.StatementsTouching(MessageTable).ShouldBe(1);
        // The database does the counting: a query that loaded the messages and counted them here is one query too.
        counter.Texts.Single().ShouldContain("group by", Case.Insensitive);
    }

    [Fact]
    public async Task counting_the_messages_of_no_threads_asks_the_database_nothing()
    {
        var counter = new QueryCounter();
        await using var session = f.Query();
        session.Logger = counter;

        var counts = await new MartenConversationReader(session).CountMessagesAsync([], default);

        counts.ShouldBeEmpty();
        counter.Commands.ShouldBe(0);
    }

    [Fact]
    public async Task a_thread_named_twice_is_counted_once()
    {
        var fam = await f.FamilyAsync();
        await SeedAsync(fam.GThread, fam.Jeff, [new("a"), new("b"), new("c")]);

        await using var session = f.Query();
        var counts = await new MartenConversationReader(session).CountMessagesAsync([fam.GThread, fam.GThread], default);

        counts.ShouldBe(new Dictionary<Guid, int> { [fam.GThread] = 3 });
    }

    private sealed record Seed(string Text, string? Scope = null, Guid[]? SharedWith = null, string[]? Tags = null, bool GuestVisible = false);

    /// <summary>Test-only: appends MessagePosted events straight to the thread stream in one session.</summary>
    private async Task SeedAsync(Guid threadId, Guid author, IReadOnlyList<Seed> seeds)
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var thread = (await session.LoadAsync<ConversationThread>(threadId))!;
        foreach (var s in seeds)
            session.Events.Append(threadId, new MessagePosted(
                Guid.NewGuid(), threadId, thread.RoomId, thread.OrgId, AuthorKind.Person, author.ToString(), s.Text,
                s.Scope ?? $"room:{thread.RoomId}", [.. s.Tags ?? []], [.. s.SharedWith ?? []], s.GuestVisible, DateTimeOffset.UtcNow, null));
        await session.SaveChangesAsync();
    }

    private async Task<OrgSnapshot> SnapshotAsync(Guid threadId)
    {
        await using var q = f.Query();
        var thread = (await q.LoadAsync<ConversationThread>(threadId))!;
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IOrgSnapshotSource>().GetAsync(new OrgId(thread.OrgId), default);
    }
}
