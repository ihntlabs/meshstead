using System.Net;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;

namespace Meshstead.Core.Tests.Egress;

/// <summary>The gate's listener, over loopback, as the sandbox service reaches it: the preamble, the decision, the dial and the relay.</summary>
public class EgressGateTests
{
    private static readonly EgressPolicy Off = new(OrgOn: false);

    /// <summary>
    /// Every refusal the gate makes before the connector is answered with nothing resolved and nothing dialled. Both controls are let
    /// through to the lookup and the dial: a private chat's command, and a shared room's in the room's own workspace (one switch for both).
    /// </summary>
    [Theory]
    [InlineData("network off")]
    [InlineData("no command running")]
    [InlineData("a shared room's command (allowed)")]
    [InlineData("a closed port")]
    [InlineData("over the attempt rate")]
    [InlineData("a name carrying the egress token")]
    [InlineData("allowed (control)")]
    public async Task a_refused_connection_resolves_nothing(string row)
    {
        await using var gate = await EgressHarness.StartAsync(o => (o.AttemptsPerSecond, o.AttemptBurst) = (1, 1), new ManualTime());
        if (row == "network off") gate.Policies.Policy = Off;
        var room = row == "a shared room's command (allowed)";
        var key = room ? EgressHarness.Room : EgressHarness.Person;
        using var window = row == "no command running" ? null : await gate.OpenAsync(key, room ? EgressHarness.Shared : null);
        using var roomWindow = row == "over the attempt rate" ? await gate.OpenAsync(EgressHarness.Room, EgressHarness.Shared) : null;
        if (row == "over the attempt rate")
            (await gate.AskAsync("pypi.test", port: 22)).Answer.ShouldBe("NO Port 22"); // takes the workspace's one attempt

        using var asked = row switch
        {
            "a closed port" => await gate.AskAsync("pypi.test", port: 80),
            "a name carrying the egress token" => await gate.AskAsync(EgressHarness.Token + ".pypi.test"),
            _ => await gate.AskAsync("pypi.test", key: key),
        };

        asked.Answer.ShouldBe(row switch
        {
            "network off" => "NO Off",
            "no command running" => "NO NoCommand",
            "a closed port" => "NO Port 80",
            "over the attempt rate" => "NO TooFast",
            "a name carrying the egress token" => "NO CarriesKey",
            _ => "OK",
        });
        // The attempt cap is the workspace's own: the flooded workspace's neighbour (a shared room's) is not slowed by it.
        if (row == "over the attempt rate")
            (await gate.AskAsync("pypi.test", port: 22, key: EgressHarness.Room)).Answer.ShouldBe("NO Port 22");
        if (row is "allowed (control)" or "a shared room's command (allowed)")
        {
            gate.Resolver.Lookups.ShouldBe(["pypi.test"]);
            gate.Dial.Calls.ShouldBe([new IPEndPoint(EgressHarness.Public, 443)]);
        }
        else
        {
            gate.Resolver.Lookups.ShouldBeEmpty();
            gate.Dial.Calls.ShouldBeEmpty();
        }
        gate.Policies.Reads.ShouldBe((window is null ? 0 : 1) + (roomWindow is null ? 0 : 1));
    }

    /// <summary>
    /// Every internal target a command could name through the proxy, each refused by the connector's floor with nothing dialled. The two
    /// numeric spellings are not seeded in the strict resolver: .NET reads each as the literal 127.0.0.1, so it is refused with no lookup.
    /// The wire's host rule is a character set, not a grammar: a name no resolver can answer is refused as having no address. The floor holds
    /// for a shared room's command as for a private chat's: the rows marked <c>Room</c> ask from the room's own workspace, under its window.
    /// </summary>
    [Theory]
    [InlineData("postgres", "172.22.0.3", "NO Local", true, "Person")]
    [InlineData("core", "172.20.0.2", "NO Local", true, "Room")]
    [InlineData("sandbox", "172.23.0.2", "NO Local", true, "Person")]
    [InlineData("localhost", "127.0.0.1", "NO Local", true, "Room")]
    [InlineData("localhost.", "127.0.0.1", "NO Local", true, "Person")]
    [InlineData("127.0.0.1", null, "NO Local", false, "Room")]
    [InlineData("[::1]", null, "NO Local", false, "Room")]
    [InlineData("0.0.0.0", null, "NO Local", false, "Person")]
    [InlineData("[::ffff:127.0.0.1]", null, "NO Local", false, "Room")]
    [InlineData("169.254.169.254", null, "NO Local", false, "Room")]
    [InlineData("172.20.0.1", null, "NO Local", false, "Person")]
    [InlineData("192.168.1.20", null, "NO Local", false, "Room")]
    [InlineData("nas.test", "192.168.1.50", "NO Local", true, "Room")]
    [InlineData("self.test", "93.184.216.40", "NO Local", true, "Person")]
    [InlineData("[2606:2800:220:1:248:1893:25c8:1946]", null, "NO IPv6", false, "Person")]
    [InlineData("v6only.test", "2606:2800:220:1:248:1893:25c8:1946", "NO IPv6", true, "Room")]
    [InlineData("2130706433", null, "NO Local", false, "Person")]
    [InlineData("0x7f.1", null, "NO Local", false, "Room")]
    [InlineData("a]b:c", null, "NO NoAddress", true, "Person")]
    [InlineData("pypi.test", "93.184.216.34", "OK", true, "Person")]
    public async Task a_networked_run_cannot_reach_internal_targets_through_the_proxy(string host, string? seeded, string expected, bool looksUp,
        string workspace)
    {
        await using var gate = await EgressHarness.StartAsync();
        if (seeded is not null) gate.Resolver.Seed(host, IPAddress.Parse(seeded));
        var (key, room) = workspace == "Room" ? (EgressHarness.Room, EgressHarness.Shared) : (EgressHarness.Person, EgressHarness.Private);
        using var window = await gate.OpenAsync(key, room);

        using var asked = expected == "OK" ? await gate.SendAsync(EgressHarness.Preamble(key, host) + "ping\n") : await gate.AskAsync(host, key: key);

        asked.Answer.ShouldBe(expected);
        gate.Resolver.Lookups.ShouldBe(looksUp ? [host] : []);
        if (expected != "OK")
        {
            gate.Dial.Calls.ShouldBeEmpty();
            return;
        }
        // The control: the tunnel carries bytes both ways, those written right behind the preamble included.
        (await EgressHarness.ReadLineAsync(asked.Stream)).ShouldBe("ping");
    }

    [Theory]
    [InlineData("a wrong token")]
    [InlineData("an empty token field")]
    [InlineData("a line of 1,025 bytes")]
    [InlineData("a line that does not end in time")]
    [InlineData("the right token (control)")]
    public async Task a_wrong_or_missing_egress_token_is_refused_with_no_answer(string row)
    {
        await using var gate = await EgressHarness.StartAsync(o => o.PreambleSeconds = row == "a line of 1,025 bytes" ? 30 : 1);
        using var window = await gate.OpenAsync();
        const string wrong = "wrong-token-9876543210-zyxwvutsrqpon";
        var start = $"{EgressWire.Version} {EgressHarness.Token} {EgressHarness.Person} CONNECT ";
        var preamble = row switch
        {
            "a wrong token" => EgressHarness.Preamble(EgressHarness.Person, "pypi.test", token: wrong),
            "an empty token field" => $"{EgressWire.Version}  {EgressHarness.Person} CONNECT pypi.test 443\n",
            "a line of 1,025 bytes" => start + new string('a', 1024 - start.Length),
            "a line that does not end in time" => start + "pypi.test 443",
            _ => EgressHarness.Preamble(EgressHarness.Person, "pypi.test"),
        };
        if (row == "a line of 1,025 bytes") Encoding.ASCII.GetByteCount(preamble).ShouldBe(1024);

        using var asked = await gate.SendAsync(preamble);

        if (row == "the right token (control)")
        {
            asked.Answer.ShouldBe("OK");
            return;
        }
        asked.Answer.ShouldBeNull();
        using (var again = await gate.SendAsync(preamble)) again.Answer.ShouldBeNull();
        gate.Resolver.Lookups.ShouldBeEmpty();
        (window.Record.Allowed, window.Record.Refused, window.Record.Rows.Count).ShouldBe((0, 0, 0));
        gate.ListenerLog.Messages().ShouldBe(["Egress refused 1 connections before a preamble was read: not from the sandbox service, a bad line, a wrong token, or too many waiting"]);
        gate.EveryLoggedText().ShouldAllBe(t => !t.Contains(wrong) && !t.Contains(EgressHarness.Token));
    }

    /// <summary>
    /// The dial is held open past the cut (it ignores its cancellation, as a slow connect might), so only the check after the dial stands
    /// between the cut and a relayed connection.
    /// </summary>
    [Theory]
    [InlineData("the switch goes off", "NO Off")]
    [InlineData("the last window closes", "NO NoCommand")]
    [InlineData("nothing happens (control)", "OK")]
    public async Task a_connection_still_dialling_when_it_is_cut_is_not_relayed(string row, string expected)
    {
        await using var gate = await EgressHarness.StartAsync();
        var window = await gate.OpenAsync();
        var hold = gate.Dial.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asking = gate.AskAsync("pypi.test");
        await Eventually.TrueAsync(() => !gate.Dial.Calls.IsEmpty, "the dial started");

        if (row == "the switch goes off") gate.Windows.CutOrg(EgressHarness.Org);
        using var other = row == "the last window closes" ? await gate.OpenAsync() : null;
        if (row == "the last window closes") window.Dispose();
        hold.SetResult();

        using var asked = await asking;
        asked.Answer.ShouldBe(expected);
        if (expected == "OK")
        {
            await asked.Stream.WriteAsync("ping\n"u8.ToArray());
            (await EgressHarness.ReadLineAsync(asked.Stream)).ShouldBe("ping");
        }
        else
        {
            // The upstream the dial made was closed, not relayed.
            await Eventually.TrueAsync(() => gate.Dial.Closed == 1, "the upstream was closed");
            gate.Dial.Received.ShouldBe(0);
        }
        window.Dispose();
    }

    /// <summary>
    /// Before any token is checked, at most so many connections are held while they send their preamble: one more is closed at once with no
    /// answer, and a place is free again as soon as a waiting connection goes: when its client closes it, and when it sends nothing and
    /// the preamble limit passes (else silent sockets would take every place for good).
    /// </summary>
    [Fact]
    public async Task connections_still_sending_their_preamble_are_capped_before_any_token_is_checked()
    {
        var time = new ManualTime();
        await using var gate = await EgressHarness.StartAsync(o => (o.MaxWaitingPreambles, o.PreambleSeconds) = (2, 5), time);
        using var window = await gate.OpenAsync();
        using var closed = new System.Net.Sockets.TcpClient();
        using var silent = new System.Net.Sockets.TcpClient();
        await closed.ConnectAsync(gate.Endpoint);
        await silent.ConnectAsync(gate.Endpoint);
        await Eventually.TrueAsync(() => gate.Listener.WaitingPreambles == 2, "both silent connections are waiting");

        using (var over = await gate.AskAsync("pypi.test")) over.Answer.ShouldBeNull();
        // A place is freed however the connection goes: closed by the client, or closed by the gate at the preamble limit.
        closed.Dispose();
        await Eventually.TrueAsync(() => gate.Listener.WaitingPreambles == 1, "the closed connection's place is free");
        time.Advance(TimeSpan.FromSeconds(5));
        await Eventually.TrueAsync(() => gate.Listener.WaitingPreambles == 0, "the silent connection's place is free at the preamble limit");
        using var after = await gate.AskAsync("pypi.test");

        after.Answer.ShouldBe("OK");
        gate.ListenerLog.Messages().ShouldBe(["Egress refused 1 connections before a preamble was read: not from the sandbox service, a bad line, a wrong token, or too many waiting"]);
    }

    /// <summary>
    /// Only the sandbox service is served. A connection from any other address (the machine itself, another container on a network the core
    /// sits on) is closed unread and unanswered, and never takes one of the waiting places: else silent sockets from elsewhere could hold every
    /// place and refuse egress to every workspace. The test is the sandbox service on 127.0.0.1; "elsewhere" is 127.0.0.2. When the sandbox
    /// service is a name, a connection from elsewhere waits on its look-up without a place (the others meanwhile are closed at once).
    /// </summary>
    [Theory]
    [InlineData("the sandbox service by its address")]
    [InlineData("the sandbox service by a name whose next look-up is slow")]
    public async Task a_connection_not_from_the_sandbox_service_is_closed_before_it_takes_a_waiting_place(string row)
    {
        var time = new ManualTime();
        var slow = new TaskCompletionSource<IPAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookups = 0;
        var byName = row.Contains("name", StringComparison.Ordinal);
        var peers = byName
            ? new EgressPeers("sandbox.test", (_, _) => Interlocked.Increment(ref lookups) == 1 ? Task.FromResult(new[] { IPAddress.Loopback }) : slow.Task, time)
            : null;
        await using var gate = await EgressHarness.StartAsync(o => (o.MaxWaitingPreambles, o.PreambleSeconds) = (1, 30), time, peers);
        using var window = await gate.OpenAsync();
        if (byName)
        {
            using (var first = await gate.AskAsync("pypi.test")) first.Answer.ShouldBe("OK");
            time.Advance(EgressPeers.LookupEvery);
        }
        var elsewhere = IPAddress.Parse("127.0.0.2");
        var silent = new List<System.Net.Sockets.TcpClient>();
        try
        {
            for (var i = 0; i < 3; i++)
            {
                var client = new System.Net.Sockets.TcpClient(new IPEndPoint(elsewhere, 0));
                silent.Add(client);
                await client.ConnectAsync(gate.Endpoint);
                if (byName && i == 0) await Eventually.TrueAsync(() => Volatile.Read(ref lookups) == 2, "the first one waits on the look-up");
            }
            // Each is closed at once, well before the 30 s preamble limit (by name: all but the one waiting on the look-up), and none of them
            // holds the one place.
            foreach (var client in silent.Skip(byName ? 1 : 0)) (await EgressHarness.ReadLineAsync(client.GetStream())).ShouldBeNull();
            gate.Listener.WaitingPreambles.ShouldBe(0);
            // A right preamble from elsewhere is not read either: no answer, nothing looked up, nothing on the record.
            using (var asked = await gate.SendAsync(EgressHarness.Preamble(EgressHarness.Person, "pypi.test"), elsewhere)) asked.Answer.ShouldBeNull();
            gate.Resolver.Lookups.Where(h => h != "pypi.test").ShouldBeEmpty();
            (window.Record.Refused).ShouldBe(0);

            // The control: the sandbox service's own connection takes the place and is served.
            using var served = await gate.AskAsync("pypi.test");
            served.Answer.ShouldBe("OK");
            gate.ListenerLog.Messages().ShouldBe(["Egress refused 1 connections before a preamble was read: not from the sandbox service, a bad line, a wrong token, or too many waiting"]);

            // The look-up answers: the one that waited on it is closed too.
            slow.SetResult([IPAddress.Loopback]);
            (await EgressHarness.ReadLineAsync(silent[0].GetStream())).ShouldBeNull();
        }
        finally
        {
            slow.TrySetResult([]);
            foreach (var client in silent) client.Dispose();
        }
    }

    [Fact]
    public async Task an_idle_connection_is_closed_after_the_idle_limit()
    {
        await using var gate = await EgressHarness.StartAsync(o => o.IdleSeconds = 1);
        using var window = await gate.OpenAsync();
        using var asked = await gate.AskAsync("pypi.test");
        // Read before the last bytes are written: the relay restarts its idle limit only after it passed them on, so this is never later.
        var quietFrom = DateTime.UtcNow;
        await asked.Stream.WriteAsync("ping\n"u8.ToArray());
        (await EgressHarness.ReadLineAsync(asked.Stream)).ShouldBe("ping");

        (await EgressHarness.ReadLineAsync(asked.Stream)).ShouldBeNull();

        (DateTime.UtcNow - quietFrom).ShouldBeGreaterThan(TimeSpan.FromSeconds(0.9));
        window.Record.Rows.ShouldHaveSingleItem().Cut.ShouldBeNull();
    }

    [Fact]
    public async Task the_log_has_one_line_per_row_and_never_a_path_content_or_secret()
    {
        const string held = "held-secret-0123456789abcdefghij";
        await using var gate = await EgressHarness.StartAsync(held: held);
        var window = await gate.OpenAsync();

        using (var allowed = await gate.AskAsync("PyPI.test"))
        {
            allowed.Answer.ShouldBe("OK");
            await allowed.Stream.WriteAsync("GET /private/path?q=content HTTP/1.1\n"u8.ToArray());
            (await EgressHarness.ReadLineAsync(allowed.Stream)).ShouldBe("GET /private/path?q=content HTTP/1.1");
            await Eventually.TrueAsync(() => window.Record.Down == 37, "the bytes were counted");
        }
        // The workspace's close is passed on, so the upstream closes too and the relay ends before the command does.
        await Eventually.TrueAsync(() => gate.Dial.Closed == 1, "the upstream saw the close");
        (await gate.AskAsync("pypi.test", port: 80)).Answer.ShouldBe("NO Port 80");
        (await gate.AskAsync(held + ".pypi.test")).Answer.ShouldBe("NO CarriesKey");
        (await gate.AskAsync("api." + EgressHarness.Token, port: 22)).Answer.ShouldBe("NO CarriesKey");
        window.Dispose();

        gate.WindowsLog.Messages($"Egress {EgressHarness.Person} ").ShouldBe(
        [
            $"Egress {EgressHarness.Person} pypi.test:443 OK x1 up 37 down 37",
            $"Egress {EgressHarness.Person} pypi.test:80 Port x1 up 0 down 0",
            $"Egress {EgressHarness.Person} (a name carrying a key):443 CarriesKey x1 up 0 down 0",
            $"Egress {EgressHarness.Person} (a name carrying a key):22 CarriesKey x1 up 0 down 0",
        ], ignoreOrder: true);
        window.Record.Rows.Where(r => r.Verdict.Refused == EgressRefusal.CarriesKey).ShouldAllBe(r => r.Host == null);
        gate.EveryLoggedText().ShouldAllBe(t => !t.Contains(held) && !t.Contains(EgressHarness.Token) && !t.Contains("/private/path") && !t.Contains("content"));

        // Ten thousand refusals with no command running leave at most one line.
        for (var i = 0; i < 10_000; i++)
        {
            using var c = gate.Windows.Register(EgressHarness.OtherPerson);
            c.Admit(EgressKind.Connect, "pypi.test", 443, overRate: false, maxOpen: 64).ShouldBe(EgressAnswer.No(EgressRefusal.NoCommand));
        }
        gate.WindowsLog.Messages($"Egress {EgressHarness.OtherPerson} ").ShouldBe(
            [$"Egress {EgressHarness.OtherPerson} refused 1 connections with no command running: NoCommand 1"]);
    }
}
