using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Egress;

public class AttemptCapTests
{
    /// <summary>
    /// A command's window is open and on, and every attempt names a host the strict resolver does not know, so each attempt the cap lets
    /// through costs exactly one lookup. The clock moves only when the test moves it.
    /// </summary>
    [Fact]
    public async Task a_flood_of_attempts_is_refused_before_any_work()
    {
        var time = new ManualTime();
        await using var gate = await EgressHarness.StartAsync(time: time);
        using var window = await gate.OpenAsync();

        var first = new List<string?>();
        for (var i = 0; i < 101; i++) first.Add((await gate.AskAsync("unknown.test")).Answer);
        time.Advance(TimeSpan.FromSeconds(1));
        var second = new List<string?>();
        for (var i = 0; i < 21; i++) second.Add((await gate.AskAsync("unknown.test")).Answer);

        // A burst of 100, then 20 a second; each refused attempt was answered before any lookup or read.
        first.ShouldBe([.. Enumerable.Repeat("NO NoAddress", 100), "NO TooFast"]);
        second.ShouldBe([.. Enumerable.Repeat("NO NoAddress", 20), "NO TooFast"]);
        gate.Resolver.Lookups.Count.ShouldBe(120);
        gate.Policies.Reads.ShouldBe(1);
        gate.Dial.Calls.ShouldBeEmpty();
    }

    /// <summary>
    /// A scratch run's key is new for every run, so the per-workspace tables drop, once a minute, what limits nothing any more: a bucket
    /// refilled to its burst, and a workspace whose last line was logged a minute ago; a count still waiting is logged first, so its tail is
    /// not lost. A drained bucket is kept.
    /// </summary>
    [Fact]
    public void per_workspace_entries_that_limit_nothing_any_more_are_dropped()
    {
        var time = new ManualTime();
        var cap = new AttemptCap(perSecond: 1, burst: 100, time);
        var log = new RecordingLogger<EgressWindows>();
        var windows = new EgressWindows(new Policies(), logger: log, time: time);
        var runs = Enumerable.Range(1, 3).Select(_ => WorkspaceKey.ForScratch(Guid.NewGuid())).ToList();
        foreach (var key in runs)
        {
            cap.TryTake(key).ShouldBeTrue();
            RefuseWithNoCommand(windows, key);
        }
        // A workspace that drained its bucket, and one whose second refusal is still waiting to be logged.
        var busy = WorkspaceKey.ForScratch(Guid.NewGuid());
        while (cap.TryTake(busy)) { }
        RefuseWithNoCommand(windows, busy);
        RefuseWithNoCommand(windows, busy);
        (cap.Keys, windows.UnloggedKeys).ShouldBe((4, 4));

        time.Advance(TimeSpan.FromSeconds(61));
        var next = WorkspaceKey.ForScratch(Guid.NewGuid());
        cap.TryTake(next).ShouldBeTrue();
        RefuseWithNoCommand(windows, next);

        // The busy bucket has 61 of its 100 back: still a limit, so kept; the runs' buckets are full again, and gone. The busy workspace's
        // waiting count is logged by the sweep, and the workspace dropped.
        (cap.Keys, windows.UnloggedKeys).ShouldBe((2, 1));
        log.Messages($"Egress {busy} ").ShouldBe([.. Enumerable.Repeat($"Egress {busy} refused 1 connections with no command running: NoCommand 1", 2)]);
    }

    private static void RefuseWithNoCommand(EgressWindows windows, string key)
    {
        using var c = windows.Register(key);
        c.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.NoCommand));
    }
}
