using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Egress;

public class EgressWindowsTests
{
    private static readonly string Third = WorkspaceKey.ForPerson(Guid.Parse("0a000000-0000-0000-0000-000000000003"), "helper");
    private static readonly RoomId PrivateOff = new(Guid.Parse("0e000000-0000-0000-0000-000000000003"));

    /// <summary>A connection let through and opened, as the listener does after a dial that the windows still allow.</summary>
    private static EgressConnection Opened(EgressWindows windows, string key)
    {
        var c = windows.Register(key);
        c.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 64).ShouldBeNull();
        c.Open().ShouldBe(EgressAnswer.Ok);
        return c;
    }

    private static EgressAnswer? Decided(EgressWindows windows, string key)
    {
        using var c = windows.Register(key);
        return c.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 64);
    }

    /// <summary>A tunnel never outlives the commands it was decided under, in a person's workspace and in a shared room's alike.</summary>
    [Theory]
    [InlineData("a person's workspace")]
    [InlineData("a shared room's workspace")]
    public async Task an_open_tunnel_is_cut_when_the_last_command_ends(string workspace)
    {
        await using var gate = await EgressHarness.StartAsync();
        var (key, room) = workspace == "a shared room's workspace" ? (EgressHarness.Room, EgressHarness.Shared) : (EgressHarness.Person, EgressHarness.Private);
        var first = await gate.OpenAsync(key, room);
        var second = await gate.OpenAsync(key, room);
        using var asked = await gate.AskAsync("pypi.test", key: key);
        asked.Answer.ShouldBe("OK");

        first.Dispose();
        await asked.Stream.WriteAsync("still\n"u8.ToArray());
        (await EgressHarness.ReadLineAsync(asked.Stream)).ShouldBe("still");
        second.Dispose();

        (await EgressHarness.ReadLineAsync(asked.Stream)).ShouldBeNull();
        first.Record.Rows.ShouldHaveSingleItem().Cut.ShouldBeNull();
        second.Record.Rows.ShouldHaveSingleItem().Cut.ShouldBe(EgressEnd.CommandEnded);
    }

    [Fact]
    public async Task cut_org_flips_and_cuts_every_window_of_that_org_and_no_other()
    {
        var policies = new Policies();
        var windows = new EgressWindows(policies);
        // Two commands of one workspace: a tunnel decided under the first only, and one decided while both ran. The first command ends: its
        // own tunnel ends with it, even though the workspace still runs a command; the other is still counted by the second, and live.
        var ended = await windows.OpenAsync(EgressHarness.Person, EgressHarness.Org, EgressHarness.Private, default);
        var ownTunnel = Opened(windows, EgressHarness.Person);
        var running = await windows.OpenAsync(EgressHarness.Person, EgressHarness.Org, EgressHarness.Private, default);
        var leftover = Opened(windows, EgressHarness.Person);
        ended.Dispose();
        ownTunnel.End.ShouldBe(EgressEnd.CommandEnded);
        ended.Record.Rows.ShouldHaveSingleItem().Cut.ShouldBe(EgressEnd.CommandEnded);
        leftover.Cut.IsCancellationRequested.ShouldBeFalse();
        // A connection still dialling, and another workspace of the org whose window is still reading its policy.
        var dialling = windows.Register(EgressHarness.Person);
        dialling.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 64).ShouldBeNull();
        var reading = policies.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = windows.OpenAsync(EgressHarness.OtherPerson, EgressHarness.Org, EgressHarness.Private, default);
        policies.Hold = null;
        // A shared room's command of the org, in the room's own workspace, with a tunnel open.
        using var roomCommand = await windows.OpenAsync(EgressHarness.Room, EgressHarness.Org, EgressHarness.Shared, default);
        var roomTunnel = Opened(windows, EgressHarness.Room);
        // Another org's workspace with a tunnel open.
        using var elsewhere = await windows.OpenAsync(Third, EgressHarness.OtherOrg, EgressHarness.Private, default);
        var theirs = Opened(windows, Third);

        // A cancellation callback that throws does not stop the cut part-way: the cut message's handler is not retried. (Both connections
        // are live, so neither callback runs before the cut.)
        leftover.Cut.Register(() => throw new InvalidOperationException("a callback that fails"));
        dialling.Cut.Register(() => throw new InvalidOperationException("a callback that fails"));

        windows.CutOrg(EgressHarness.Org);
        reading.SetResult();
        using var late = await opening;

        leftover.Cut.IsCancellationRequested.ShouldBeTrue();
        leftover.End.ShouldBe(EgressEnd.SwitchedOff);
        dialling.Cut.IsCancellationRequested.ShouldBeTrue();
        dialling.Open().ShouldBe(EgressAnswer.No(EgressRefusal.Off));
        running.Policy.ShouldBe(EgressPolicy.Off);
        Decided(windows, EgressHarness.Person).ShouldBe(EgressAnswer.No(EgressRefusal.Off));
        late.Policy.ShouldBe(EgressPolicy.Off);
        Decided(windows, EgressHarness.OtherPerson).ShouldBe(EgressAnswer.No(EgressRefusal.Off));
        // The room's tunnel is cut as turned off, and its next connection is refused as off: one switch for private chats and rooms.
        roomTunnel.End.ShouldBe(EgressEnd.SwitchedOff);
        roomCommand.Policy.ShouldBe(EgressPolicy.Off);
        Decided(windows, EgressHarness.Room).ShouldBe(EgressAnswer.No(EgressRefusal.Off));
        // Nothing of the other org.
        theirs.Cut.IsCancellationRequested.ShouldBeFalse();
        elsewhere.Policy.ShouldBe(policies.Policy);
        Decided(windows, Third).ShouldBeNull();
        running.Dispose();
    }

    [Fact]
    public async Task a_connection_counts_for_every_command_open_when_it_starts_and_no_other()
    {
        var windows = new EgressWindows(new Policies());
        var a = await windows.OpenAsync(EgressHarness.Person, EgressHarness.Org, EgressHarness.Private, default);
        using var b = await windows.OpenAsync(EgressHarness.Person, EgressHarness.Org, EgressHarness.Private, default);
        using var early = Opened(windows, EgressHarness.Person);
        early.Moved(10, 20);
        a.Dispose();
        // A later command: a leftover of the earlier one lands in it only if it starts while it runs.
        using var c = await windows.OpenAsync(EgressHarness.Person, EgressHarness.Org, EgressHarness.Private, default);
        early.Moved(1, 2);
        using var late = Opened(windows, EgressHarness.Person);
        late.Moved(100, 200);

        (a.Record.Allowed, a.Record.Up, a.Record.Down).ShouldBe((1, 10L, 20L));
        (b.Record.Allowed, b.Record.Up, b.Record.Down).ShouldBe((2, 111L, 222L));
        (c.Record.Allowed, c.Record.Up, c.Record.Down).ShouldBe((1, 100L, 200L));
    }

    /// <summary>A database blip while a command's window opens: the command runs, with no network and nothing kept of what it tried.</summary>
    [Theory]
    [InlineData("the policy")]
    [InlineData("the held secrets")]
    public async Task a_window_whose_policy_or_secrets_cannot_be_read_has_no_network(string unread)
    {
        var policies = new Policies { Fails = unread == "the policy" ? new InvalidOperationException("blip") : null };
        var log = new RecordingLogger<EgressWindows>();
        var windows = unread == "the policy" ? new EgressWindows(policies, logger: log) : new EgressWindows(policies, [new FailingSecrets()], log);

        using var window = await windows.OpenAsync(EgressHarness.Person, EgressHarness.Org, EgressHarness.Private, default);

        window.Policy.ShouldBe(EgressPolicy.Off);
        Decided(windows, EgressHarness.Person).ShouldBe(EgressAnswer.No(EgressRefusal.NoCommand));
        window.Record.Rows.ShouldBeEmpty();
        // Only that it failed is logged: the source's own words never are.
        log.Messages($"Egress {EgressHarness.Person}:").ShouldBe([$"Egress {EgressHarness.Person}: the network policy could not be read (InvalidOperationException), so this command has no network"]);
        log.Texts().ShouldAllBe(t => !t.Contains("blip"));
    }

    private sealed class FailingSecrets : Meshstead.Secrets.IKnownSecrets
    {
        public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct) => throw new InvalidOperationException("blip");
    }

    /// <summary>
    /// A window is its workspace key's alone: a shared room's command lets through only connections on the room's own key (the socket each
    /// arrived on), never another room's, nor a member's own workspace, nor a scratch run's.
    /// </summary>
    [Fact]
    public async Task a_rooms_command_lets_through_only_its_own_workspaces_connections()
    {
        var windows = new EgressWindows(new Policies());
        using var command = await windows.OpenAsync(EgressHarness.Room, EgressHarness.Org, EgressHarness.Shared, default);

        Decided(windows, EgressHarness.Room).ShouldBeNull();
        Decided(windows, WorkspaceKey.ForRoom(Guid.Parse("0e000000-0000-0000-0000-000000000009"), "helper")).ShouldBe(EgressAnswer.No(EgressRefusal.NoCommand));
        Decided(windows, EgressHarness.Person).ShouldBe(EgressAnswer.No(EgressRefusal.NoCommand));
        Decided(windows, WorkspaceKey.ForScratch(EgressHarness.Shared.Value)).ShouldBe(EgressAnswer.No(EgressRefusal.NoCommand));
    }

    /// <summary>The open limit counts the workspace's connections dialling or open, whichever command they came in under.</summary>
    [Fact]
    public async Task the_65th_open_connection_of_a_workspace_is_refused()
    {
        var windows = new EgressWindows(new Policies());
        using var first = await windows.OpenAsync(EgressHarness.Person, EgressHarness.Org, EgressHarness.Private, default);
        var open = Enumerable.Range(0, 63).Select(_ => Opened(windows, EgressHarness.Person)).ToList();
        using var second = await windows.OpenAsync(EgressHarness.Person, EgressHarness.Org, EgressHarness.Private, default);
        var dialling = windows.Register(EgressHarness.Person);
        dialling.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 64).ShouldBeNull();

        Decided(windows, EgressHarness.Person).ShouldBe(EgressAnswer.No(EgressRefusal.TooMany, 64));
        Decided(windows, EgressHarness.OtherPerson).ShouldBe(EgressAnswer.No(EgressRefusal.NoCommand));
        open[0].Dispose();
        Decided(windows, EgressHarness.Person).ShouldBeNull();
    }

    /// <summary>
    /// One workspace serves two commands at once (a person's workspace also serves a shared room with one person in it): a connection is let
    /// through only when every command it counts for is on. A room whose policy reads off (its org switched off, or the room gone) refuses it.
    /// </summary>
    [Theory]
    [InlineData("two commands that are on (control)", null)]
    [InlineData("one command that is on and one that is off", EgressRefusal.Off)]
    [InlineData("one command that is off and then one that is on", EgressRefusal.Off)]
    public async Task a_connection_is_allowed_only_when_every_command_it_counts_for_allows_it(string row, EgressRefusal? expected)
    {
        var policies = new Policies();
        policies.ByRoom[PrivateOff] = EgressPolicy.Off;
        var windows = new EgressWindows(policies);
        var (firstRoom, secondRoom) = row switch
        {
            "one command that is on and one that is off" => (EgressHarness.Private, PrivateOff),
            "one command that is off and then one that is on" => (PrivateOff, EgressHarness.Private),
            _ => (EgressHarness.Private, EgressHarness.Shared),
        };
        using var a = await windows.OpenAsync(EgressHarness.Person, EgressHarness.Org, firstRoom, default);
        using var b = await windows.OpenAsync(EgressHarness.Person, EgressHarness.Org, secondRoom, default);

        (Decided(windows, EgressHarness.Person)?.Refused).ShouldBe(expected);
    }
}
