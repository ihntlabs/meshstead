using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Meshstead.Connections;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Tools.Git;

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

    // ---------------------------------------------------------------- Git leases and revocation (Task 5)

    private const string GitHost = "git.gate.test";
    private static readonly GitKind Git = new();

    private static GitTransportOption GitOption(Guid id, string secret) =>
        new(new(Git.Id, GitHost), Git, id, new GitConnectionLease(Git, id, "octocat", secret));

    private static Func<CancellationToken, Task<IReadOnlyList<GitTransportOption>>> ResolvedGit(Guid id, string secret) =>
        _ => Task.FromResult<IReadOnlyList<GitTransportOption>>([GitOption(id, secret)]);

    /// <summary>The three Git refusals say what a person does next, with nothing of the credential, the account or the provider in them.</summary>
    [Fact]
    public void the_git_refusals_say_what_a_person_does_next()
    {
        EgressWire.Says(EgressRefusal.GitUnavailable).ShouldBe("git credentials are unavailable; reconnect in Settings > Connections");
        EgressWire.Says(EgressRefusal.GitAmbiguous).ShouldBe("another command makes the git credential ambiguous; try again when it ends");
        EgressWire.Says(EgressRefusal.GitRefused).ShouldBe("the request is not an allowlisted Git smart-HTTP operation");
    }

    /// <summary>
    /// A broker request to the provider's host is admitted when every open window of the workspace carries a live lease for the
    /// same connection id; the transport-level <c>OK</c> then releases the request head the sandbox is holding (answering after
    /// the head would deadlock it), and the broker checks, signs and relays the exchange: the upstream sees the Basic credential,
    /// the workspace sees the response with <c>Connection: close</c>, and both windows count it allowed.
    /// </summary>
    [Fact]
    public async Task a_git_connection_every_open_window_agrees_on_is_admitted_and_brokered()
    {
        await using var gate = await EgressHarness.StartAsync(git: [Git]);
        var id = Guid.NewGuid();
        GitTransportOption? first = null, second = null;
        using var a = await gate.OpenGitAsync(_ =>
        {
            first = GitOption(id, "one-secret");
            return Task.FromResult<IReadOnlyList<GitTransportOption>>([first]);
        });
        using var b = await gate.OpenGitAsync(_ =>
        {
            second = GitOption(id, "two-secret");
            return Task.FromResult<IReadOnlyList<GitTransportOption>>([second]);
        });
        gate.Upstream.Answer(TextResponse("001e# service=git-upload-pack\n"));

        using var asked = await gate.SendAsync(EgressHarness.Preamble(EgressHarness.Person, GitHost, 443, "HTTP") + DiscoveryHead());

        asked.Answer.ShouldBe("OK"); // the head is released before the broker has read or validated anything
        var bytes = await ReadToEndAsync(asked.Stream);
        var text = Encoding.ASCII.GetString(bytes);
        text.ShouldContain("HTTP/1.1 200 OK\r\n");
        text.ShouldContain("Connection: close\r\n");
        text.ShouldContain("001e# service=git-upload-pack\n");
        var seen = gate.Upstream.Requests.ShouldHaveSingleItem();
        seen.Uri.ShouldBe($"https://{GitHost}/Octo/Repo.git/info/refs?service=git-upload-pack");
        seen.Authorization.ShouldBe($"Basic {Basic("one-secret")}");
        (a.Record.Allowed, b.Record.Allowed).ShouldBe((1, 1));
        // The leases the windows resolved, printed while they are still live: the printed form holds
        // ids and the provider only, never the secret, its login:secret form, or the derived Basic value.
        foreach (var secret in new[] { "one-secret", "two-secret" })
        {
            var login = $"octocat:{secret}";
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes(login));
            var option = (secret == "one-secret" ? first : second)!;
            option.ToString().ShouldNotContain(secret);
            option.ToString().ShouldNotContain(login);
            option.ToString().ShouldNotContain(basic);
        }
        // The window records are logged at close: only after both windows close has every line been
        // written. Then nothing anywhere - the formatted logs, the records' printed forms - holds
        // the secret, the login:secret form, or the derived Basic value.
        a.Dispose();
        b.Dispose();
        foreach (var secret in new[] { "one-secret", "two-secret" })
        {
            var login = $"octocat:{secret}";
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes(login));
            gate.EveryLoggedText().ShouldAllBe(t => !t.Contains(secret) && !t.Contains(login) && !t.Contains(basic));
            a.Record.ToString()!.ShouldNotContain(secret);
            a.Record.ToString()!.ShouldNotContain(login);
            a.Record.ToString()!.ShouldNotContain(basic);
            b.Record.ToString()!.ShouldNotContain(secret);
            b.Record.ToString()!.ShouldNotContain(login);
            b.Record.ToString()!.ShouldNotContain(basic);
        }
    }

    /// <summary>
    /// With no Git descriptor on any window, a broker request to the provider's host keeps today's plain-http refusal: refused
    /// before any name is looked up, like every other plain-http request.
    /// </summary>
    [Fact]
    public async Task a_git_hosts_request_with_no_lease_keeps_the_plain_http_refusal()
    {
        await using var gate = await EgressHarness.StartAsync(git: [Git]);
        using var window = await gate.OpenAsync();

        using var asked = await gate.AskAsync(GitHost, kind: "HTTP");

        asked.Answer.ShouldBe("NO HttpNotOpen");
        gate.Resolver.Lookups.ShouldBeEmpty();
        window.Record.Rows.ShouldHaveSingleItem().Verdict.Refused.ShouldBe(EgressRefusal.HttpNotOpen);
    }

    /// <summary>
    /// A disallowed head after the transport <c>OK</c> is answered with the fixed 403 - the sandbox waits for that <c>OK</c>
    /// before forwarding the head, so validating first would deadlock it - and nothing of the request reaches an upstream: no
    /// credential exists for it and the record says <c>GitRefused</c>.
    /// </summary>
    [Fact]
    public async Task a_disallowed_head_after_the_ok_is_the_fixed_403_and_reaches_no_upstream()
    {
        await using var gate = await EgressHarness.StartAsync(git: [Git]);
        var id = Guid.NewGuid();
        using var window = await gate.OpenGitAsync(ResolvedGit(id, "lease-secret"));

        using var asked = await gate.SendAsync(EgressHarness.Preamble(EgressHarness.Person, GitHost, 443, "HTTP") +
            $"GET http://{GitHost}:443/not/a/repository HTTP/1.1\r\nHost: {GitHost}\r\n\r\n");

        asked.Answer.ShouldBe("OK");
        var bytes = await ReadToEndAsync(asked.Stream);
        Encoding.ASCII.GetString(bytes).ShouldBe(
            "HTTP/1.1 403 Forbidden\r\nContent-Type: text/plain; charset=utf-8\r\n" +
            $"Content-Length: {Encoding.ASCII.GetByteCount(GitSmartRequest.NotAllowlisted + "\n")}\r\nConnection: close\r\n\r\n" +
            GitSmartRequest.NotAllowlisted + "\n");
        gate.Upstream.Sends.ShouldBe(0);
        window.Record.Rows.ShouldHaveSingleItem().Verdict.Refused.ShouldBe(EgressRefusal.GitRefused);
    }

    /// <summary>
    /// A Git connection revoked after the transport <c>OK</c> but before its head arrives is cut, not answered: the read is
    /// cancelled and the cut is recorded through <see cref="EgressConnection.Refuse"/> (a dialling broker connection's
    /// cancellation goes through Refuse, as a dial failure does), so the revocation has a row and nothing reaches an upstream.
    /// </summary>
    [Fact]
    public async Task a_git_connection_revoked_before_its_head_is_read_is_cut_and_recorded()
    {
        await using var gate = await EgressHarness.StartAsync(git: [Git]);
        var id = Guid.NewGuid();
        using var window = await gate.OpenGitAsync(ResolvedGit(id, "lease-secret"));

        using var asked = await gate.SendAsync(EgressHarness.Preamble(EgressHarness.Person, GitHost, 443, "HTTP"));
        asked.Answer.ShouldBe("OK");
        gate.Windows.CutConnection(id);
        try
        {
            await asked.Stream.WriteAsync(Encoding.ASCII.GetBytes(DiscoveryHead()));
        }
        catch (IOException)
        {
            // The gate may already have closed the socket; the record below is what the row pins.
        }

        // Nothing was answered: the cut connection ends empty, however its close arrives.
        (await ReadToEndAsync(asked.Stream)).ShouldBeEmpty();
        gate.Upstream.Sends.ShouldBe(0);
        var row = window.Record.Rows.ShouldHaveSingleItem();
        row.Verdict.Refused.ShouldBe(EgressRefusal.GitUnavailable);
    }

    /// <summary>
    /// A Git connection revoked mid-exchange is cut at once: the response stops mid-body, the workspace sees an end that is not
    /// a completion, and the <c>OK</c> row the window recorded is marked with <see cref="EgressEnd.ConnectionRevoked"/>.
    /// </summary>
    [Fact]
    public async Task a_git_connection_revoked_mid_exchange_is_cut_and_its_row_marks_it()
    {
        await using var gate = await EgressHarness.StartAsync(git: [Git]);
        var id = Guid.NewGuid();
        using var window = await gate.OpenGitAsync(ResolvedGit(id, "lease-secret"));
        gate.Upstream.Answer((_, _) => Task.FromResult(HoldingResponse()));

        using var asked = await gate.SendAsync(EgressHarness.Preamble(EgressHarness.Person, GitHost, 443, "HTTP") + DiscoveryHead());
        asked.Answer.ShouldBe("OK");
        // The response head is exactly known: read it first, so the cut below lands after the head crossed.
        var head = new byte[Encoding.ASCII.GetByteCount(HoldingHead)];
        await ReadExactAsync(asked.Stream, head);
        Encoding.ASCII.GetString(head).ShouldBe(HoldingHead);
        await Eventually.TrueAsync(() => gate.Upstream.Requests.Count > 0, "the upstream request arrived");
        gate.Windows.CutConnection(id);

        // Bounded strictly: throws when the cut never ends the exchange; the empty read would
        // look the same behind a tolerant guard while a defect keeps the response parked forever.
        var bytes = await ReadToEndBoundedAsync(asked.Stream, TimeSpan.FromSeconds(5));
        bytes.ShouldBeEmpty(); // the cut stopped the body: the head was all that crossed
        var row = window.Record.Rows.ShouldHaveSingleItem();
        row.Verdict.ShouldBe(EgressAnswer.Ok);
        row.Cut.ShouldBe(EgressEnd.ConnectionRevoked);
        gate.Upstream.Requests.ShouldHaveSingleItem().Authorization.ShouldBe($"Basic {Basic("lease-secret")}");
    }

    /// <summary>
    /// A Git connection revoked while its upstream send is still parked - before the upstream sees a
    /// single request byte - is cut by the revocation alone: the send is cancelled while the gate is
    /// held, so no signed request is ever recorded, the exchange ends with nothing answered, and the
    /// <c>OK</c> row the window recorded is marked with <see cref="EgressEnd.ConnectionRevoked"/>.
    /// </summary>
    [Fact]
    public async Task a_git_connection_revoked_before_its_send_reaches_the_upstream_is_cut_and_records_nothing()
    {
        await using var gate = await EgressHarness.StartAsync(git: [Git]);
        var id = Guid.NewGuid();
        using var window = await gate.OpenGitAsync(ResolvedGit(id, "lease-secret"));
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.Upstream.SendAttempted = attempted; // signalled before the request snapshot
        gate.Upstream.HoldSend = held;         // parks the send before the upstream sees any byte
        gate.Upstream.Answer(TextResponse("late-refs")); // released only after the assertions, so the parked send completes quietly

        using var asked = await gate.SendAsync(EgressHarness.Preamble(EgressHarness.Person, GitHost, 443, "HTTP") + DiscoveryHead());
        try
        {
            asked.Answer.ShouldBe("OK");
            await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10)); // the send began, parked before recording
            gate.Windows.CutConnection(id); // revoked while no request byte has reached the upstream

            // Bounded strictly: throws when the cut never ends the exchange - a defect that leaves the
            // parked send un-cancelled would otherwise look identical to an empty read behind a tolerant guard.
            var bytes = await ReadToEndBoundedAsync(asked.Stream, TimeSpan.FromSeconds(5));

            bytes.ShouldBeEmpty();
            gate.Upstream.Sends.ShouldBe(0); // asserted while the send is still parked: nothing was ever recorded
            var row = window.Record.Rows.ShouldHaveSingleItem();
            row.Verdict.ShouldBe(EgressAnswer.Ok);
            row.Cut.ShouldBe(EgressEnd.ConnectionRevoked);
        }
        finally
        {
            // Whatever is parked upstream completes with a sacrificial answer, after every assertion.
            held.TrySetResult();
        }
    }

    /// <summary>A fetch discovery head for <see cref="GitHost"/>, as the sandbox forwards it after the <c>OK</c>.</summary>
    private static string DiscoveryHead() =>
        $"GET http://{GitHost}:443/Octo/Repo.git/info/refs?service=git-upload-pack HTTP/1.1\r\n" +
        $"Host: {GitHost}\r\n" +
        "User-Agent: git/2.43.0\r\n" +
        "Accept: */*\r\n" +
        "Git-Protocol: version=2\r\n" +
        "\r\n";

    private static string Basic(string secret) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes($"octocat:{secret}"));

    private static HttpResponseMessage TextResponse(string body)
    {
        var content = new StringContent(body, Encoding.ASCII);
        content.Headers.TryAddWithoutValidation("Content-Type", "application/x-git-upload-pack-result");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    /// <summary>A 200 whose body never yields a byte until the cut cancels the read: the exchange hangs mid-response.</summary>
    private const string HoldingHead =
        "HTTP/1.1 200 OK\r\n" +
        "Content-Length: 10\r\n" +
        "Connection: close\r\n" +
        "\r\n";

    private static HttpResponseMessage HoldingResponse()
    {
        var content = new StreamContent(new CutWaitingStream());
        content.Headers.TryAddWithoutValidation("Content-Length", "10");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static async Task ReadExactAsync(Stream stream, byte[] into)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); // hang guard: the row's own gates decide
        var at = 0;
        while (at < into.Length)
        {
            var n = await stream.ReadAsync(into.AsMemory(at), timeout.Token);
            n.ShouldBeGreaterThan(0);
            at += n;
        }
    }

    private sealed class CutWaitingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Reads a brokered connection's answer to its end within <paramref name="bound"/>; the cancellation
    /// propagates, so a connection that never closes fails the row instead of reading as empty.</summary>
    private static async Task<byte[]> ReadToEndBoundedAsync(Stream stream, TimeSpan bound)
    {
        using var timeout = new CancellationTokenSource(bound);
        var into = new MemoryStream();
        await stream.CopyToAsync(into, timeout.Token);
        return into.ToArray();
    }

    /// <summary>Reads a brokered connection's answer to its end; a cut exchange closes how it closes, the bytes before are the evidence.</summary>
    private static async Task<byte[]> ReadToEndAsync(Stream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); // hang guard: the row's own gates decide
        var into = new MemoryStream();
        try
        {
            await stream.CopyToAsync(into, timeout.Token);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException)
        {
        }
        return into.ToArray();
    }

    /// <summary>A Git provider with every knob at its canonical value, as the catalog tests build one.</summary>
    private sealed class GitKind : IGitConnectionKind
    {
        public string Id => "git";
        public string DisplayName => "";
        public string SecretLabel => "token";
        public string SecretHelp => "help";
        public string? HelpUrl => null;
        public IReadOnlyList<string> Hosts => [EgressGateTests.GitHost];
        public string? AddressLabel => null;
        public string? AddressHelp => null;
        public ConnectionAuth Auth => ConnectionAuth.Bearer;
        public string GitHost => EgressGateTests.GitHost;
        public string HttpsRemotePrefix => $"https://{EgressGateTests.GitHost}/";
        public GitConnectionAuth GitAuthentication => GitConnectionAuth.BasicAccountPassword;
        public Task<ConnectionCheck> CheckAsync(HttpClient http, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task an_idle_connection_is_closed_after_the_idle_limit()
    {
        await using var gate = await EgressHarness.StartAsync(o => o.IdleSeconds = 1);
        using var window = await gate.OpenAsync();
        using var asked = await gate.AskAsync("pypi.test");
        // Read before the last bytes are written: the relay restarts its idle limit only after it passed them on, so this is never later.
        var quiet = Stopwatch.StartNew();
        await asked.Stream.WriteAsync("ping\n"u8.ToArray());
        (await EgressHarness.ReadLineAsync(asked.Stream)).ShouldBe("ping");

        (await EgressHarness.ReadLineAsync(asked.Stream)).ShouldBeNull();

        // A monotonic clock: the wall clock was once seen to go back mid-test (a WSL2 resync, likely), which read as −0.87 s.
        quiet.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(0.9));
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
