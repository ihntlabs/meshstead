using Marten;
using Meshstead.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Web.Tests.Api;

/// <summary>The job document: what the store keeps, what two writers do, and what the one reader finds.</summary>
[Collection("meshstead")]
public class JobStoreTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly Guid Org = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherOrg = Guid.Parse("a0000000-0000-0000-0000-000000000002");
    private static readonly Guid PausedOrg = Guid.Parse("a0000000-0000-0000-0000-000000000003");
    private static readonly Guid Owner = Guid.Parse("b0000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherOwner = Guid.Parse("b0000000-0000-0000-0000-000000000002");

    // A Tuesday at noon UTC.
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);

    private IDocumentStore Store => f.Host.DocumentStore();

    private static Job AJob(string name, Guid? org = null, Guid? owner = null, JobState state = JobState.On,
        DateTimeOffset? next = null, DateTimeOffset? claimed = null, JobSchedule? schedule = null) => new()
    {
        Id = Guid.NewGuid(), OrgId = org ?? Org, Owner = owner ?? Owner, Agent = "helper", Name = name,
        Schedule = schedule ?? new JobSchedule("0 8 * * 1", null), TimeZone = "America/New_York", Instruction = "Summarise the week.",
        State = state, NextRunAt = next,
        Run = claimed is { } c ? new JobRun(Guid.NewGuid(), c, c, null, null) : null,
    };

    private async Task SaveAsync(params Job[] jobs)
    {
        await using var session = Store.LightweightSession();
        foreach (var job in jobs) session.Store(job);
        await session.SaveChangesAsync();
    }

    private static IReadOnlyCollection<string> Names(IEnumerable<Job> jobs) => jobs.Select(j => j.Name).Order(StringComparer.Ordinal).ToList();

    [Fact]
    public async Task a_job_round_trips_every_field()
    {
        var id = Guid.Parse("c0000000-0000-0000-0000-000000000001");
        var run = new JobRun(Guid.Parse("c0000000-0000-0000-0000-000000000002"), Now.AddMinutes(-3), Now, Guid.Parse("c0000000-0000-0000-0000-000000000003"), "abc123",
            ClaimedFirstAt: Now.AddMinutes(-2));
        var job = new Job
        {
            Id = id, OrgId = Org, Owner = Owner, Agent = "helper", Name = "Price page",
            Schedule = new JobSchedule("*/10 9-17 * * 1-5", null), TimeZone = "America/New_York", Instruction = "Tell me what changed.",
            Check = new JobCheck(["https://example.test/a", "https://example.test/b"], "print(1)"),
            State = JobState.Paused, PausedBy = Owner, PausedWhy = "On holiday.", DoneAt = Now.AddDays(1), NextRunAt = Now.AddMinutes(10), Attempt = 2,
            Run = run, Last = new JobLast(Now.AddMinutes(-13), Now.AddMinutes(-12), JobOutcomes.NothingNew, Guid.Parse("c0000000-0000-0000-0000-000000000004"), "Fixed sentence."),
            FaultStreak = 3, Digest = "d1g3st", DigestAt = Now.AddHours(-1), TokensToday = 1234, TokensDay = new DateOnly(2026, 11, 17),
        };
        await SaveAsync(job);

        await using var q = Store.QuerySession();
        var read = (await JobStore.LoadAsync(q, id, CancellationToken.None))!;

        read.OrgId.ShouldBe(Org);
        read.Owner.ShouldBe(Owner);
        read.Agent.ShouldBe("helper");
        read.Name.ShouldBe("Price page");
        read.Schedule.ShouldBe(new JobSchedule("*/10 9-17 * * 1-5", null));
        read.TimeZone.ShouldBe("America/New_York");
        read.Instruction.ShouldBe("Tell me what changed.");
        read.Check!.Fetch.ShouldBe(["https://example.test/a", "https://example.test/b"]);
        read.Check.Script.ShouldBe("print(1)");
        read.State.ShouldBe(JobState.Paused);
        read.PausedBy.ShouldBe(Owner);
        read.PausedWhy.ShouldBe("On holiday.");
        read.DoneAt.ShouldBe(Now.AddDays(1));
        read.NextRunAt.ShouldBe(Now.AddMinutes(10));
        read.Attempt.ShouldBe(2);
        read.Run.ShouldBe(run);
        read.Last.ShouldBe(new JobLast(Now.AddMinutes(-13), Now.AddMinutes(-12), "nothing-new", Guid.Parse("c0000000-0000-0000-0000-000000000004"), "Fixed sentence."));
        read.FaultStreak.ShouldBe(3);
        read.Digest.ShouldBe("d1g3st");
        read.DigestAt.ShouldBe(Now.AddHours(-1));
        read.TokensToday.ShouldBe(1234);
        read.TokensDay.ShouldBe(new DateOnly(2026, 11, 17));
    }

    [Fact]
    public async Task a_missing_job_is_not_found()
    {
        await using var q = Store.QuerySession();

        (await JobStore.LoadAsync(q, Guid.NewGuid(), CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task a_loaded_job_carries_its_version_and_a_save_moves_it()
    {
        var job = AJob("Versioned");
        await SaveAsync(job);

        Guid first;
        await using (var session = Store.LightweightSession())
        {
            var loaded = (await session.LoadAsync<Job>(job.Id))!;
            first = loaded.Version;
            first.ShouldNotBe(Guid.Empty);
            loaded.Name = "Renamed";
            session.Store(loaded);
            await session.SaveChangesAsync();
            loaded.Version.ShouldNotBe(first); // the saved document carries the new version, which an update card is bound to
        }

        await using var q = Store.QuerySession();
        var after = (await JobStore.LoadAsync(q, job.Id, CancellationToken.None))!;
        after.Name.ShouldBe("Renamed");
        after.Version.ShouldNotBe(first);
        after.Version.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public async Task two_writers_of_one_job_conflict()
    {
        var job = AJob("Contended");
        await SaveAsync(job);

        await using var first = Store.LightweightSession();
        await using var second = Store.LightweightSession();
        var a = (await first.LoadAsync<Job>(job.Id))!;
        var b = (await second.LoadAsync<Job>(job.Id))!;

        a.Name = "First";
        first.Store(a);
        await first.SaveChangesAsync(); // control: the first writer succeeds

        b.Name = "Second";
        second.Store(b);
        await Should.ThrowAsync<JasperFx.ConcurrencyException>(() => second.SaveChangesAsync());

        await using var q = Store.QuerySession();
        (await JobStore.LoadAsync(q, job.Id, CancellationToken.None))!.Name.ShouldBe("First");
    }

    [Fact]
    public async Task due_finds_a_due_job_and_an_expired_lease_and_nothing_else()
    {
        var lease = JobLimits.Lease;
        await SaveAsync(
            // Found.
            AJob("due", next: Now.AddMinutes(-1)),
            AJob("due-exactly-now", next: Now),
            AJob("lease-just-expired", next: Now.AddDays(6), claimed: Now - lease),
            AJob("lease-long-expired", next: Now.AddDays(6), claimed: Now.AddHours(-3)),
            // A claimed one-shot has no next run: a lost one is found by its lapsed lease alone.
            AJob("one-shot-lost", next: null, claimed: Now.AddHours(-3), schedule: new JobSchedule(null, Now.AddHours(-3))),
            AJob("due-in-another-org", org: OtherOrg, next: Now.AddMinutes(-1)),
            // Not found.
            AJob("held-lease-still-live", next: Now.AddDays(6), claimed: Now - lease + TimeSpan.FromSeconds(1)),
            AJob("due-but-held", next: Now.AddMinutes(-1), claimed: Now.AddMinutes(-2)),
            AJob("future", next: Now.AddMinutes(1)),
            AJob("one-shot-no-next-run"),
            AJob("paused", state: JobState.Paused, next: Now.AddMinutes(-1)),
            AJob("paused-expired-lease", state: JobState.Paused, next: Now.AddDays(6), claimed: Now.AddHours(-3)),
            AJob("done", state: JobState.Done, next: Now.AddMinutes(-1)),
            AJob("done-expired-lease", state: JobState.Done, next: Now.AddDays(6), claimed: Now.AddHours(-3)),
            // In an org whose jobs are paused, whichever arm would find them.
            AJob("paused-org-due", org: PausedOrg, next: Now.AddMinutes(-1)),
            AJob("paused-org-lease", org: PausedOrg, next: Now.AddDays(6), claimed: Now.AddHours(-3)));

        await using var q = Store.QuerySession();
        var due = await JobStore.DueAsync(q, Now, [PausedOrg], 100, CancellationToken.None);

        Names(due).ShouldBe(["due", "due-exactly-now", "due-in-another-org", "lease-just-expired", "lease-long-expired", "one-shot-lost"]);
    }

    [Fact]
    public async Task due_is_ordered_by_next_run_and_bounded_by_take()
    {
        await SaveAsync(
            AJob("third", next: Now.AddMinutes(-1)),
            AJob("first", next: Now.AddHours(-5)),
            AJob("second", next: Now.AddHours(-2)));

        await using var q = Store.QuerySession();

        (await JobStore.DueAsync(q, Now, [], 100, CancellationToken.None)).Select(j => j.Name).ShouldBe(["first", "second", "third"]);
        (await JobStore.DueAsync(q, Now, [], 2, CancellationToken.None)).Select(j => j.Name).ShouldBe(["first", "second"]);
    }

    [Fact]
    public async Task another_owners_job_is_not_owned()
    {
        var mine = AJob("mine");
        await SaveAsync(mine);
        await using var q = Store.QuerySession();

        // Control: the owner, in the job's org.
        (await JobStore.OwnedAsync(q, mine.Id, Owner, Org, CancellationToken.None))!.Name.ShouldBe("mine");
        // Another person in the same org.
        (await JobStore.OwnedAsync(q, mine.Id, OtherOwner, Org, CancellationToken.None)).ShouldBeNull();
        // The owner's id presented in another org.
        (await JobStore.OwnedAsync(q, mine.Id, Owner, OtherOrg, CancellationToken.None)).ShouldBeNull();
        // A job that does not exist.
        (await JobStore.OwnedAsync(q, Guid.NewGuid(), Owner, Org, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task mine_lists_only_the_owners_jobs_in_the_org_by_name()
    {
        await SaveAsync(
            AJob("b-second"), AJob("a-first"), AJob("Z-capital"),
            AJob("someone-elses", owner: OtherOwner),
            AJob("other-org", org: OtherOrg));

        await using var q = Store.QuerySession();
        var mine = await JobStore.MineAsync(q, Owner, Org, CancellationToken.None);

        // By character value, not by the database's collation or the culture.
        mine.Select(j => j.Name).ShouldBe(["Z-capital", "a-first", "b-second"]);
    }

    [Fact]
    public void the_daily_token_cap_defaults_to_one_hundred_thousand()
    {
        f.Host.Services.GetRequiredService<JobSettings>().DailyTokens.ShouldBe(100_000);
    }
}
