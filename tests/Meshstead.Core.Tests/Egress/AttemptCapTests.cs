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
}
