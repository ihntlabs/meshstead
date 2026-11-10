using Npgsql;
using Porchlight.Circles;
using Porchlight.Rooms;

namespace Porchlight.Web.Tests.Leak;

/// <summary>
/// The history reader narrows candidates in SQL. The narrowing is a superset of what
/// <see cref="VisibilityPolicy.UsableFor"/> accepts, so it saves round trips and never hides a record.
/// </summary>
[Collection("porchlight")]
public class ReaderPrefilterTests(PorchlightFixture f) : IAsyncLifetime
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
        var circle = await SnapshotAsync(fam.GThread);
        var reader = new MartenConversationReader(session);

        var records = await reader.ReadAsync(new ThreadId(fam.GThread), new HashSet<PersonId> { new(fam.Jeff) }, circle, 3, default);

        records.Select(r => r.Text).ShouldBe(["room one", "room two", "room three"]);
        counter.Commands.ShouldBe(1, "the invisible records should be skipped in SQL, not paged through");
    }

    [Fact]
    public async Task prefilter_never_hides_a_usable_record()
    {
        var fam = await f.FamilyAsync();
        await f.EmployerWallAsync(fam.Jeff);
        var circleId = (await SnapshotAsync(fam.GThread)).Id.Value;
        var otherCircle = Guid.NewGuid();
        var otherRoom = Guid.NewGuid();

        // Every scope kind (and an unparseable one), unshared and shared with each person, plus a tag
        // rule and the guest flag. All in one thread: the thread is the reader's unit, not the scope.
        string[] scopes =
        [
            $"person:{fam.Jeff}", $"person:{fam.Amanda}", $"person:{fam.Gus}",
            $"room:{fam.G}", $"room:{fam.PJ}", $"room:{otherRoom}",
            $"circle:{circleId}", $"circle:{otherCircle}",
            "agent:jules",
            "nonsense",
            // Not the canonical spelling, but Scope.TryParse (Guid "D", any case) accepts it.
            $"room:{fam.G.ToString().ToUpperInvariant()}", $"person:{fam.Jeff.ToString().ToUpperInvariant()}",
            $"circle:{circleId.ToString().ToUpperInvariant()}",
        ];
        Guid[][] shares = [[], [fam.Jeff], [fam.Amanda], [fam.Gus], [fam.Jeff, fam.Amanda]];
        var seeds = new List<Seed>();
        foreach (var scope in scopes)
            foreach (var shared in shares)
                foreach (var tags in new[] { Array.Empty<string>(), ["employer"] })
                    foreach (var guest in new[] { false, true })
                        seeds.Add(new Seed($"{scope}|{string.Join(",", shared)}|{string.Join(",", tags)}|{guest}", scope, shared, tags, guest));
        await SeedAsync(fam.GThread, fam.Jeff, seeds);

        await using var q = f.Query();
        var history = (await q.Query<MessageRecord>().Where(m => m.ThreadId == fam.GThread).ToListAsync()).OrderBy(m => m.Version).ToList();
        history.Count.ShouldBe(seeds.Count);
        var circle = await SnapshotAsync(fam.GThread);
        var reader = new MartenConversationReader(q);

        HashSet<PersonId>[] audiences =
        [
            [new(fam.Jeff)], [new(fam.Amanda)], [new(fam.Gus)],
            [new(fam.Jeff), new(fam.Amanda)], [new(fam.Jeff), new(fam.Gus)],
        ];
        foreach (var audience in audiences)
        {
            var expected = history.Where(r => VisibilityPolicy.UsableFor(audience, r.ToVisibility(), circle)).Select(r => r.Text).ToList();
            var actual = (await reader.ReadAsync(new ThreadId(fam.GThread), audience, circle, MartenConversationReader.MaxLast, default)).Select(r => r.Text).ToList();
            actual.ShouldBe(expected, $"audience {{{string.Join(", ", audience.Select(p => p.Value))}}}");
        }
        // The table must exercise the policy on both sides, or equality proves nothing.
        history.Count(r => VisibilityPolicy.UsableFor(audiences[0], r.ToVisibility(), circle)).ShouldBeGreaterThan(0);
        history.Count(r => !VisibilityPolicy.UsableFor(audiences[0], r.ToVisibility(), circle)).ShouldBeGreaterThan(0);
    }

    private sealed record Seed(string Text, string? Scope = null, Guid[]? SharedWith = null, string[]? Tags = null, bool GuestVisible = false);

    /// <summary>Test-only: appends MessagePosted events straight to the thread stream in one session.</summary>
    private async Task SeedAsync(Guid threadId, Guid author, IReadOnlyList<Seed> seeds)
    {
        await using var session = f.Host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var thread = (await session.LoadAsync<ConversationThread>(threadId))!;
        foreach (var s in seeds)
            session.Events.Append(threadId, new MessagePosted(
                Guid.NewGuid(), threadId, thread.RoomId, thread.CircleId, AuthorKind.Person, author.ToString(), s.Text,
                s.Scope ?? $"room:{thread.RoomId}", [.. s.Tags ?? []], [.. s.SharedWith ?? []], s.GuestVisible, DateTimeOffset.UtcNow, null));
        await session.SaveChangesAsync();
    }

    private async Task<CircleSnapshot> SnapshotAsync(Guid threadId)
    {
        await using var q = f.Query();
        var thread = (await q.LoadAsync<ConversationThread>(threadId))!;
        await using var scope = f.Host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICircleSnapshotSource>().GetAsync(new CircleId(thread.CircleId), default);
    }

    /// <summary>Counts the database round trips a session makes.</summary>
    private sealed class QueryCounter : IMartenSessionLogger
    {
        public int Commands { get; private set; }
        public void LogSuccess(NpgsqlCommand command) => Commands++;
        public void LogFailure(NpgsqlCommand command, Exception ex) => Commands++;
        public void LogSuccess(NpgsqlBatch batch) => Commands++;
        public void LogFailure(NpgsqlBatch batch, Exception ex) => Commands++;
        public void LogFailure(Exception ex, string message) { }
        public void RecordSavedChanges(IDocumentSession session, Marten.Services.IChangeSet commit) { }
        public void OnBeforeExecute(NpgsqlCommand command) { }
        public void OnBeforeExecute(NpgsqlBatch batch) { }
    }
}
