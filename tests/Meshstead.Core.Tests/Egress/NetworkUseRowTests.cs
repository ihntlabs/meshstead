using System.Text.Json;
using System.Text.Json.Nodes;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;

namespace Meshstead.Core.Tests.Egress;

/// <summary>
/// The row a command's record becomes (<see cref="NetworkUseStore.Of"/>), as a pure function: what is kept, what is left out, and that a
/// name carrying a key is never kept even by a record built wrong (the store's own layer of the floor; the window's is
/// <c>EgressGateTests</c>, and the two together through a real window and Postgres are in the Web specs).
/// </summary>
public class NetworkUseRowTests
{
    private static readonly TurnContext Ctx = new(new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()), new ThreadId(Guid.NewGuid()),
        new PersonId(Guid.NewGuid()), new HashSet<PersonId>(), new AgentId("jules"), null, [], new TurnId(Guid.NewGuid()));

    private static readonly DateTimeOffset At = new(2026, 11, 18, 14, 2, 0, TimeSpan.Zero);

    [Fact]
    public void a_name_carrying_a_key_is_stored_with_no_host_even_when_its_record_row_kept_one()
    {
        // A row built wrong: the verdict says the name carried a key, and the host was kept all the same.
        var wrong = new EgressRow("held-secret-0123456789abcdefghij.leak.test", 443, EgressAnswer.No(EgressRefusal.CarriesKey), 1, 0, 0, null);
        // And one that is only missing its host.
        var missing = new EgressRow(null, 22, EgressAnswer.No(EgressRefusal.CarriesKey), 1, 0, 0, null);
        var record = new EgressRecord(0, 2, 0, 0, [wrong, missing], 0);

        var use = NetworkUseStore.Of(Ctx, record, Visibility.Of(Scope.Person(Ctx.Speaker)), At);

        use.Rows.Select(r => (r.Host, r.Port, r.Refusal)).ShouldBe([((string?)null, 443, "CarriesKey"), (null, 22, "CarriesKey")]);
        System.Text.Json.JsonSerializer.Serialize(use).ShouldNotContain("leak.test");
    }

    [Fact]
    public void a_row_keeps_the_record_the_label_the_ids_and_nothing_else()
    {
        var allowed = new EgressRow("pypi.test", 443, EgressAnswer.Ok, 4, 9_000, 3_100_000, EgressEnd.CommandEnded);
        var refused = new EgressRow("192.168.1.20", 4430, EgressAnswer.No(EgressRefusal.Port, 4430), 1, 0, 0, null);
        var record = new EgressRecord(4, 1, 9_000, 3_100_000, [allowed, refused], 12);
        var label = new Visibility(Scope.Room(Ctx.Room), new HashSet<string> { "work", "family" }, new HashSet<PersonId>());

        var use = NetworkUseStore.Of(Ctx, record, label, At);

        (use.OrgId, use.RoomId, use.ThreadId, use.Agent, use.ClosedAt).ShouldBe((Ctx.Org.Value, Ctx.Room.Value, Ctx.Thread.Value, "jules", At));
        use.Scope.ShouldBe($"room:{Ctx.Room.Value}");
        use.Tags.ShouldBe(["family", "work"]);
        (use.Allowed, use.Refused, use.Up, use.Down, use.More).ShouldBe((4, 1, 9_000L, 3_100_000L, 12));
        use.Rows.Select(r => $"{r.Host}:{r.Port} {r.Refusal} {r.Figure} x{r.Count} up {r.Up} down {r.Down} {r.Cut}").ShouldBe(
        [
            "pypi.test:443   x4 up 9000 down 3100000 CommandEnded",
            "192.168.1.20:4430 Port 4430 x1 up 0 down 0 ",
        ]);
    }

    /// <summary>The record's Git uses land on the row as they are, with the overflow count: built, not stored, by the same <see cref="NetworkUseStore.Of"/>.</summary>
    [Fact]
    public void the_records_git_uses_land_on_the_row_themselves()
    {
        var id = Guid.NewGuid();
        var record = new EgressRecord(1, 0, 10, 20,
            [new EgressRow("github.com", 443, EgressAnswer.Ok, 1, 10, 20, null)], 0,
            [new GitUse("github", id, "octocat", "octo/hello", GitOperation.Push, 2)], 3);

        var use = NetworkUseStore.Of(Ctx, record, Visibility.Of(Scope.Person(Ctx.Speaker)), At);

        use.GitUses.ShouldBe([new GitUse("github", id, "octocat", "octo/hello", GitOperation.Push, 2)]);
        use.MoreGitUses.ShouldBe(3);
    }

    /// <summary>A document written before the Git fields existed (neither in its JSON) reads with none: the defaults are the empty list and zero.</summary>
    [Fact]
    public void a_network_use_written_before_git_fields_reads_with_none()
    {
        var row = NetworkUseStore.Of(Ctx, new EgressRecord(1, 0, 10, 20,
            [new EgressRow("pypi.test", 443, EgressAnswer.Ok, 1, 10, 20, null)], 0), Visibility.Of(Scope.Person(Ctx.Speaker)), At);
        var without = JsonNode.Parse(JsonSerializer.Serialize(row))!.AsObject();
        without.Remove(nameof(NetworkUse.GitUses));
        without.Remove(nameof(NetworkUse.MoreGitUses));

        var read = JsonSerializer.Deserialize<NetworkUse>(without.ToJsonString())!;

        read.GitUses.ShouldBeEmpty();
        read.MoreGitUses.ShouldBe(0);
    }

    /// <summary>
    /// A document stored before there were API operations holds its operations as the numbers Fetch and Push had then: it reads unchanged.
    /// The numbers are what is stored, so they never change; a new operation goes at the end.
    /// </summary>
    [Fact]
    public void a_network_use_written_before_api_operations_reads_unchanged()
    {
        var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var stored = $$"""
            {"Agent":"helper","Scope":"org:1","Allowed":2,"GitUses":[
              {"Kind":"github","ConnectionId":"{{id}}","Account":"octocat","Repository":"octo/hello","Operation":0,"Requests":3},
              {"Kind":"github","ConnectionId":"{{id}}","Account":"octocat","Repository":"octo/hello","Operation":1,"Requests":1}],"MoreGitUses":4}
            """;

        var read = JsonSerializer.Deserialize<NetworkUse>(stored)!;

        read.GitUses.ShouldBe(
        [
            new GitUse("github", id, "octocat", "octo/hello", GitOperation.Fetch, 3),
            new GitUse("github", id, "octocat", "octo/hello", GitOperation.Push, 1),
        ]);
        read.MoreGitUses.ShouldBe(4);
        Enum.GetValues<GitOperation>().Select(o => $"{(int)o} {o}").ShouldBe(["0 Fetch", "1 Push", "2 ApiRead", "3 ApiWrite", "4 GraphQl"]);
    }

    /// <summary>A row names its refusal and its cut by name: the names are what a stored row means, so they never change.</summary>
    [Fact]
    public void the_names_a_stored_row_holds_never_change()
    {
        // New members go at the end, so these are the first ones, as named.
        Enum.GetNames<EgressEnd>().Take(4).ShouldBe(["Closed", "Idle", "CommandEnded", "SwitchedOff"]);
        Enum.GetNames<EgressRefusal>().Take(12).ShouldBe(
            ["Off", "NoCommand", "TooFast", "HttpNotOpen", "Port", "Local", "IPv6", "NoAddress", "CarriesKey", "TooMany", "BadRequest", "Unreachable"]);
    }
}
