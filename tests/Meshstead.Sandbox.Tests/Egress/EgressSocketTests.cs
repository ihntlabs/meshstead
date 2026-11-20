using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;

namespace Meshstead.Sandbox.Tests.Egress;

/// <summary>Each workspace's network socket, as its container's forwarder reaches it, with a fake core behind it.</summary>
[UnsupportedOSPlatform("windows")]
public class EgressSocketTests
{
    private static readonly string Token = SandboxEgressArgs.Token;

    /// <summary>
    /// The key in the preamble is the key of the socket the connection arrived on, whatever the request says: a host, a header or an
    /// authorization naming another workspace changes nothing, and each of two sockets (a person's and a shared room's) carries its own.
    /// </summary>
    [Theory]
    [InlineData("a plain CONNECT")]
    [InlineData("a request that names another workspace")]
    [InlineData("one request on each of two sockets")]
    [InlineData("an absolute-form request")]
    public async Task a_connect_is_sent_to_the_core_with_the_sockets_own_key(string row)
    {
        await using var rig = await EgressRig.StartAsync();
        rig.Core.Answer = _ => "NO Off\n";
        await rig.Sockets.EnsureAsync(EgressRig.KeyA, default);
        await rig.Sockets.EnsureAsync(EgressRig.KeyB, default);
        var other = EgressRig.KeyB;
        var (head, expected) = row switch
        {
            "a request that names another workspace" => (
                EgressRig.Connect($"{other}:443", $"X-Meshstead-Workspace: {other}\r\nProxy-Authorization: Basic {other}\r\n"),
                $"{EgressWire.Version} {Token} {EgressRig.KeyA} CONNECT {other} 443\n"),
            "an absolute-form request" => ("GET http://pypi.test/simple/ HTTP/1.1\r\nHost: pypi.test\r\n\r\n",
                $"{EgressWire.Version} {Token} {EgressRig.KeyA} HTTP pypi.test 80\n"),
            _ => (EgressRig.Connect(), $"{EgressWire.Version} {Token} {EgressRig.KeyA} CONNECT pypi.test 443\n"),
        };

        using (var a = await rig.SendAsync(EgressRig.KeyA, head)) await a.ReadToEndAsync();
        if (row == "one request on each of two sockets")
            using (var b = await rig.SendAsync(EgressRig.KeyB, head)) await b.ReadToEndAsync();

        rig.Core.Preambles.ShouldBe(row == "one request on each of two sockets"
            ? [expected, $"{EgressWire.Version} {Token} {EgressRig.KeyB} CONNECT pypi.test 443\n"]
            : [expected]);
    }

    /// <summary>The token is written to the core and nowhere else: no answer a workspace reads, of any kind, holds it or the preamble.</summary>
    [Theory]
    [InlineData("OK")]
    [InlineData("NO Off")]
    [InlineData("NO Port 22")]
    [InlineData("no answer")]
    [InlineData("a request the service can't read")]
    [InlineData("over the rate")]
    public async Task the_egress_token_never_reaches_the_client(string row)
    {
        await using var rig = await EgressRig.StartAsync();
        rig.Core.Answer = _ => row switch { "OK" => "OK\n", "NO Off" => "NO Off\n", "NO Port 22" => "NO Port 22\n", _ => null };
        await rig.Sockets.EnsureAsync(EgressRig.KeyA, default);
        if (row == "over the rate")
            for (var i = 0; i < 100; i++)
                using (var spent = await rig.SendAsync(EgressRig.KeyA, EgressRig.Connect())) await spent.ReadToEndAsync();

        using var workspace = await rig.SendAsync(EgressRig.KeyA, row == "a request the service can't read" ? "GET / HTTP/1.1\r\n\r\n" : EgressRig.Connect());
        if (row == "OK")
        {
            var core = await rig.Core.Tunnels.Reader.ReadAsync();
            await core.WriteAsync("from the core"u8.ToArray());
            core.Socket.Shutdown(SocketShutdown.Both);
        }
        var seen = Encoding.UTF8.GetString(await workspace.ReadToEndAsync());

        seen.ShouldNotBeEmpty();
        seen.ShouldNotContain(Token);
        seen.ShouldNotContain(Token[..16]);
        seen.ShouldNotContain(EgressWire.Version);
        rig.Core.Preambles.ShouldAllBe(p => p.Contains(Token));
    }

    /// <summary>
    /// A workspace's attempts are capped before the core is dialled, and before a byte is read: of 101 in a row (no time passing) the core
    /// sees 100, and the 101st, which sends nothing at all, is refused here with the <c>TooFast</c> sentence, while another workspace's first
    /// attempt still reaches the core. Then nothing more is accepted
    /// until the next attempt is due, so a flood of 50 more costs the service no accept and no answer; a second later it goes on, 20 more
    /// are allowed, and the next is refused again. And at most 64 of its connections are open here at once: the 65th is refused with the
    /// <c>TooMany</c> sentence and never reaches the core, and once they end the next one does. Both refusals, sent before the request is
    /// read, still reach a workspace that writes its request after them, and end cleanly.
    /// </summary>
    [Theory]
    [InlineData("attempts over the rate")]
    [InlineData("connections over the open limit")]
    public async Task a_flood_is_capped_before_the_core_is_dialled(string row)
    {
        await using var rig = await EgressRig.StartAsync();
        await rig.Sockets.EnsureAsync(EgressRig.KeyA, default);
        if (row == "attempts over the rate")
        {
            rig.Core.Answer = _ => "NO Off\n";
            for (var i = 0; i < 100; i++)
                using (var allowed = await rig.SendAsync(EgressRig.KeyA, EgressRig.Connect())) (await allowed.ReadToEndAsync()).ShouldBe(Refused(EgressRefusal.Off));
            using (var over = await rig.ConnectAsync(EgressRig.KeyA))
            {
                var refusal = Refused(EgressRefusal.TooFast);
                (await over.ReadAsync(refusal.Length)).ShouldBe(refusal);
                await over.Stream.WriteAsync(Encoding.ASCII.GetBytes(EgressRig.Connect()));
                (await over.ReadToCleanEndAsync()).ShouldBeEmpty();
            }
            rig.Core.Accepted.ShouldBe(100);
            rig.Sockets.AcceptedOn(EgressRig.KeyA).ShouldBe(101);
            // The cap is the workspace's own: another workspace's (a shared room's) first attempt still reaches the core.
            await rig.Sockets.EnsureAsync(EgressRig.KeyB, default);
            using (var other = await rig.SendAsync(EgressRig.KeyB, EgressRig.Connect())) (await other.ReadToEndAsync()).ShouldBe(Refused(EgressRefusal.Off));
            rig.Core.Accepted.ShouldBe(101);

            var flood = new List<EgressRig.Workspace>();
            try
            {
                for (var i = 0; i < 50; i++) flood.Add(await rig.SendAsync(EgressRig.KeyA, EgressRig.Connect()));
                await Task.Delay(300);
                rig.Sockets.AcceptedOn(EgressRig.KeyA).ShouldBe(101);

                // A second later the service goes on with what waited: 20 reach the core, and the next is refused again.
                rig.Time.Advance(TimeSpan.FromSeconds(1));
                for (var i = 0; i < 20; i++) (await flood[i].ReadToEndAsync()).ShouldBe(Refused(EgressRefusal.Off));
                (await flood[20].ReadToEndAsync()).ShouldBe(Refused(EgressRefusal.TooFast));
                rig.Core.Accepted.ShouldBe(121);
                await Task.Delay(100);
                rig.Sockets.AcceptedOn(EgressRig.KeyA).ShouldBe(122);
            }
            finally
            {
                foreach (var workspace in flood) workspace.Dispose();
            }
            return;
        }

        rig.Core.Answer = _ => "";   // the core holds every answer
        var held = new List<EgressRig.Workspace>();
        try
        {
            for (var i = 0; i < EgressSockets.MaxOpenPerWorkspace; i++) held.Add(await rig.SendAsync(EgressRig.KeyA, EgressRig.Connect()));
            await Eventually(() => rig.Core.Preambles.Count == EgressSockets.MaxOpenPerWorkspace, "every held connection reached the core");
            // 300 times over: the refusal is read, the request written after it, and the end is clean (no reset, no broken pipe). The
            // first 36 use the burst the held ones left; then 55 ms a time keeps one attempt ready, 14.5 s in all, inside the core's 15 s.
            var refusal = Refused(EgressRefusal.TooMany, EgressSockets.MaxOpenPerWorkspace);
            for (var i = 0; i < 300; i++)
            {
                if (i >= 100 - EgressSockets.MaxOpenPerWorkspace) rig.Time.Advance(TimeSpan.FromMilliseconds(55));
                using var over = await rig.ConnectAsync(EgressRig.KeyA);
                (await over.ReadAsync(refusal.Length)).ShouldBe(refusal, $"connection {i}");
                await over.Stream.WriteAsync(Encoding.ASCII.GetBytes(EgressRig.Connect()));
                (await over.ReadToCleanEndAsync()).ShouldBeEmpty($"connection {i}");
            }
            rig.Core.Accepted.ShouldBe(EgressSockets.MaxOpenPerWorkspace);

            // The held ones end when the core's time runs out (a 502 each), and then the next one reaches the core.
            rig.Core.Answer = _ => "NO Off\n";
            rig.Time.Advance(TimeSpan.FromSeconds(CoreLink.AnswerSeconds));
            await Eventually(async () =>
            {
                using var next = await rig.SendAsync(EgressRig.KeyA, EgressRig.Connect());
                return (await next.ReadToEndAsync()).SequenceEqual(Refused(EgressRefusal.Off));
            }, "a place came free and the next connection reached the core");
        }
        finally
        {
            foreach (var workspace in held) workspace.Dispose();
        }
    }

    /// <summary>
    /// What a workspace reads, byte for byte: <c>200 Connection established</c> on <c>OK</c>; a 403, plain UTF-8 text with its length, for each
    /// of the core's refusals, with the code's sentence and its figure; a 502 when the host or the core could not be reached, or the core
    /// answered nothing it could read; a 400 for a head the service cannot read, with the core never dialled. Every refusal then closes.
    /// </summary>
    [Theory]
    [InlineData("OK")]
    [InlineData("NO Off")]
    [InlineData("NO Port 22")]
    [InlineData("NO TooMany 64")]
    [InlineData("NO CarriesKey")]
    [InlineData("NO Unreachable 10")]
    [InlineData("the core closes with no answer")]
    [InlineData("the core answers something else")]
    [InlineData("the core answers 64 bytes and no line")]
    [InlineData("the core is silent past 15 s")]
    [InlineData("nothing listens at the core's address")]
    [InlineData("a head the service can't read")]
    public async Task the_cores_answer_becomes_the_workspaces_answer(string row)
    {
        string? deadCore = null;
        if (row == "nothing listens at the core's address")
        {
            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            deadCore = $"127.0.0.1:{((System.Net.IPEndPoint)probe.LocalEndpoint).Port}";
        }
        await using var rig = await EgressRig.StartAsync(coreAddress: deadCore);
        rig.Core.Answer = _ => row switch
        {
            "the core closes with no answer" => null,
            "the core answers something else" => "NO Bogus\n",
            "the core answers 64 bytes and no line" => new string('N', 64),
            "the core is silent past 15 s" => "",
            _ => row + "\n",
        };
        await rig.Sockets.EnsureAsync(EgressRig.KeyA, default);

        using var workspace = await rig.SendAsync(EgressRig.KeyA, row == "a head the service can't read" ? "GET / HTTP/1.1\r\n\r\n" : EgressRig.Connect());
        if (row == "the core is silent past 15 s")
        {
            await Eventually(() => rig.Core.Preambles.Count == 1, "the core was asked");
            rig.Time.Advance(TimeSpan.FromSeconds(CoreLink.AnswerSeconds));
        }
        if (row == "OK")
        {
            (await workspace.ReadAsync(EgressSockets.Established.Length)).ShouldBe("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray());
            return;
        }
        var seen = await workspace.ReadToEndAsync();

        var expected = row switch
        {
            "NO Off" => Response("403 Forbidden", "workspace network is off; an admin can turn it on in Admin \u2192 Sandbox"),
            "NO Port 22" => Response("403 Forbidden", "port 22 is closed"),
            "NO TooMany 64" => Response("403 Forbidden", "64 connections were already open in this workspace"),
            "NO CarriesKey" => Response("403 Forbidden", "the name carries something shaped like a key or token"),
            "NO Unreachable 10" => Response("502 Bad Gateway", "it could not be reached within 10 seconds"),
            "a head the service can't read" => Response("400 Bad Request", "the proxy request couldn't be read"),
            _ => Response("502 Bad Gateway", "it could not be reached within 15 seconds"),
        };
        Encoding.UTF8.GetString(seen).ShouldBe(Encoding.UTF8.GetString(expected));
        seen.ShouldBe(expected);
        if (row == "a head the service can't read") rig.Core.Accepted.ShouldBe(0);
    }

    /// <summary>
    /// After <c>OK</c> nothing is read as a request: bytes the workspace sent behind its head, and every byte after the 200, reach the core
    /// unchanged, request lines and preambles among them; the core's bytes reach the workspace unchanged, the first of them sent in the same
    /// write as its <c>OK</c> (as a server that speaks first would), so the answer is read up to its line end and no further; each side's end
    /// is passed on as a half-close while the other way still flows; and the core is asked once.
    /// </summary>
    [Fact]
    public async Task nothing_after_ok_is_read_as_a_request()
    {
        await using var rig = await EgressRig.StartAsync();
        await rig.Sockets.EnsureAsync(EgressRig.KeyA, default);
        const string first = "SSH-2.0-banner\r\nOK\n";
        rig.Core.Answer = _ => "OK\n" + first;
        var behind = Encoding.ASCII.GetBytes($"CONNECT other.test:443 HTTP/1.1\r\n\r\n{EgressWire.Version} {Token} {EgressRig.KeyB} CONNECT x 443\n");
        var after = Enumerable.Range(0, 256).Select(i => (byte)i).Concat(Encoding.ASCII.GetBytes(EgressRig.Connect("evil.test:22"))).ToArray();
        var down = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\n\r\nNO Off\n").Concat(Enumerable.Range(0, 256).Select(i => (byte)(255 - i))).ToArray();

        using var workspace = await rig.ConnectAsync(EgressRig.KeyA);
        await workspace.Stream.WriteAsync((byte[])[.. Encoding.ASCII.GetBytes(EgressRig.Connect()), .. behind]);
        var core = await rig.Core.Tunnels.Reader.ReadAsync();
        (await workspace.ReadAsync(EgressSockets.Established.Length)).ShouldBe(EgressSockets.Established);
        (await workspace.ReadAsync(first.Length)).ShouldBe(Encoding.ASCII.GetBytes(first));
        await workspace.Stream.WriteAsync(after);
        (await EgressRig.ReadExactlyAsync(core, behind.Length + after.Length)).ShouldBe([.. behind, .. after]);
        await core.WriteAsync(down);
        (await workspace.ReadAsync(down.Length)).ShouldBe(down);

        // The workspace ends its way: the core reads the end, and its own way still reaches the workspace.
        workspace.Socket.Shutdown(SocketShutdown.Send);
        (await EgressRig.ReadAllAsync(core)).ShouldBeEmpty();
        await core.WriteAsync("late"u8.ToArray());
        core.Socket.Shutdown(SocketShutdown.Send);
        (await workspace.ReadToEndAsync()).ShouldBe("late"u8.ToArray());

        rig.Core.Preambles.ShouldBe([$"{EgressWire.Version} {Token} {EgressRig.KeyA} CONNECT pypi.test 443\n"]);
        rig.Core.Accepted.ShouldBe(1);
    }

    /// <summary>
    /// A key's socket is <c>&lt;folder&gt;/&lt;key&gt;/egress.sock</c>, 0666 in a folder of its own, 0755, inside the egress folder, which the
    /// service made 0700 when it was missing; Podman is given that key's folder by its host path. Making it again keeps it; a stale file in its
    /// place, or a link where its folder goes, is replaced, and what the link pointed at is left alone.
    /// </summary>
    [Fact]
    public async Task a_socket_is_made_0666_in_its_keys_own_folder_0755()
    {
        var folder = Path.Join(SandboxEgressArgs.NewFolder(), "egress");
        var outside = SandboxEgressArgs.NewFolder();
        await File.WriteAllTextAsync(Path.Join(outside, "kept"), "kept");
        await using var rig = await EgressRig.StartAsync(folder);
        File.GetUnixFileMode(folder).ShouldBe(Mode("700"));

        await rig.Sockets.EnsureAsync(EgressRig.KeyA, default);
        await rig.Sockets.EnsureAsync(EgressRig.KeyA, default);
        var socket = Path.Join(folder, EgressRig.KeyA, "egress.sock");
        rig.Sockets.SocketPath(EgressRig.KeyA).ShouldBe(socket);
        ((ContainerEgressPlacement)rig.Sockets.Placement).HostFolder(EgressRig.KeyA).ShouldBe($"/srv/egress/{EgressRig.KeyA}");
        File.GetUnixFileMode(Path.Join(folder, EgressRig.KeyA)).ShouldBe(Mode("755"));
        File.GetUnixFileMode(socket).ShouldBe(Mode("666"));
        Directory.GetFileSystemEntries(Path.Join(folder, EgressRig.KeyA)).ShouldBe([socket]);
        await AnsweredAsync(rig, EgressRig.KeyA);

        // A plain file left where B's socket goes, and a link where C's folder goes.
        var keyC = WorkspaceKey.ForRoom(Guid.Parse("0c000000-0000-0000-0000-000000000003"));
        Directory.CreateDirectory(Path.Join(folder, EgressRig.KeyB));
        await File.WriteAllTextAsync(Path.Join(folder, EgressRig.KeyB, "egress.sock"), "stale");
        Directory.CreateSymbolicLink(Path.Join(folder, keyC), outside);
        await rig.Sockets.EnsureAsync(EgressRig.KeyB, default);
        await rig.Sockets.EnsureAsync(keyC, default);
        await AnsweredAsync(rig, EgressRig.KeyB);
        await AnsweredAsync(rig, keyC);
        new FileInfo(Path.Join(folder, keyC)).LinkTarget.ShouldBeNull();
        Directory.GetFileSystemEntries(outside).ShouldBe([Path.Join(outside, "kept")]);
    }

    /// <summary>A name that is not a workspace key reaches no path: every call refuses it and the egress folder stays empty.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../escape")]
    [InlineData("r-0123456789abcdef0123456789abcdef/../../escape")]
    [InlineData("r-0123456789abcdef0123456789abcdef/x")]
    [InlineData("R-0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("/tmp/escape")]
    public async Task a_name_that_is_not_a_workspace_key_reaches_no_path(string name)
    {
        await using var rig = await EgressRig.StartAsync();

        await Should.ThrowAsync<ArgumentException>(() => rig.Sockets.EnsureAsync(name, default));
        await Should.ThrowAsync<ArgumentException>(() => rig.Sockets.CloseAsync(name));
        Should.Throw<ArgumentException>(() => ((ContainerEgressPlacement)rig.Sockets.Placement).HostFolder(name));
        Should.Throw<ArgumentException>(() => rig.Sockets.SocketPath(name));

        Directory.GetFileSystemEntries(rig.Folder).ShouldBeEmpty();
        Directory.Exists("/tmp/escape").ShouldBeFalse();
        Directory.Exists(Path.Join(Path.GetDirectoryName(rig.Folder)!, "escape")).ShouldBeFalse();
    }

    /// <summary>Closing a key stops its socket, cuts its open tunnels at once and deletes its folder; another key's tunnel goes on.</summary>
    [Fact]
    public async Task closing_a_key_cuts_its_connections_and_removes_its_folder()
    {
        await using var rig = await EgressRig.StartAsync();
        await rig.Sockets.EnsureAsync(EgressRig.KeyA, default);
        await rig.Sockets.EnsureAsync(EgressRig.KeyB, default);
        var (a, coreA) = await TunnelAsync(rig, EgressRig.KeyA);
        var (b, coreB) = await TunnelAsync(rig, EgressRig.KeyB);
        using var _ = a;
        using var __ = b;

        await rig.Sockets.CloseAsync(EgressRig.KeyA);

        (await a.ReadToEndAsync()).ShouldBeEmpty();
        (await EgressRig.ReadAllAsync(coreA)).ShouldBeEmpty();
        Directory.Exists(Path.Join(rig.Folder, EgressRig.KeyA)).ShouldBeFalse();
        await Should.ThrowAsync<SocketException>(() => rig.ConnectAsync(EgressRig.KeyA));
        await rig.Sockets.CloseAsync(EgressRig.KeyA);

        await b.Stream.WriteAsync("still"u8.ToArray());
        (await EgressRig.ReadExactlyAsync(coreB, 5)).ShouldBe("still"u8.ToArray());
    }

    /// <summary>
    /// At start the service deletes every entry named like a workspace key (an earlier run's sockets: a folder, a file, or a link, and never
    /// what a link points at) and leaves everything else, counted in one warning.
    /// </summary>
    [Fact]
    public async Task start_deletes_only_key_shaped_entries()
    {
        var folder = SandboxEgressArgs.NewFolder();
        var outside = SandboxEgressArgs.NewFolder();
        await File.WriteAllTextAsync(Path.Join(outside, "kept"), "kept");
        var keyC = WorkspaceKey.ForRoom(Guid.Parse("0c000000-0000-0000-0000-000000000003"));
        Directory.CreateDirectory(Path.Join(folder, EgressRig.KeyA));
        await File.WriteAllTextAsync(Path.Join(folder, EgressRig.KeyA, "egress.sock"), "stale");
        await File.WriteAllTextAsync(Path.Join(folder, EgressRig.KeyB), "stale");
        Directory.CreateSymbolicLink(Path.Join(folder, keyC), outside);
        Directory.CreateDirectory(Path.Join(folder, "notes"));
        await File.WriteAllTextAsync(Path.Join(folder, "notes", "n"), "n");
        await File.WriteAllTextAsync(Path.Join(folder, $"{EgressRig.KeyA}.bak"), "b");

        await using var rig = await EgressRig.StartAsync(folder);

        Directory.GetFileSystemEntries(folder).Order(StringComparer.Ordinal).ShouldBe([Path.Join(folder, "notes"), Path.Join(folder, $"{EgressRig.KeyA}.bak")]);
        File.Exists(Path.Join(folder, "notes", "n")).ShouldBeTrue();
        Directory.GetFileSystemEntries(outside).ShouldBe([Path.Join(outside, "kept")]);
        rig.Log.Lines.ShouldBe(["Warning: The workspace network folder /srv/egress holds 2 entries not named like a workspace; they were left alone"]);
    }

    private static byte[] Refused(EgressRefusal why, int figure = 0) => EgressSockets.Refusal(EgressAnswer.No(why, figure));

    private static byte[] Response(string status, string sentence)
    {
        var body = Encoding.UTF8.GetBytes(sentence + "\n");
        return [.. Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), .. body];
    }

    private static UnixFileMode Mode(string octal) => (UnixFileMode)Convert.ToInt32(octal, 8);

    /// <summary>The key's socket takes a connection and the core is asked with that key.</summary>
    private static async Task AnsweredAsync(EgressRig rig, string key)
    {
        rig.Core.Answer = _ => "NO Off\n";
        using var workspace = await rig.SendAsync(key, EgressRig.Connect());
        (await workspace.ReadToEndAsync()).ShouldBe(Refused(EgressRefusal.Off));
        rig.Core.Preambles.Last().ShouldContain($" {key} ");
    }

    private static async Task<(EgressRig.Workspace Workspace, System.Net.Sockets.NetworkStream Core)> TunnelAsync(EgressRig rig, string key)
    {
        var workspace = await rig.SendAsync(key, EgressRig.Connect());
        (await workspace.ReadAsync(EgressSockets.Established.Length)).ShouldBe(EgressSockets.Established);
        return (workspace, await rig.Core.Tunnels.Reader.ReadAsync());
    }

    private static Task Eventually(Func<bool> condition, string what) => Eventually(() => Task.FromResult(condition()), what);

    private static async Task Eventually(Func<Task<bool>> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!await condition())
        {
            if (DateTime.UtcNow > until) throw new ShouldAssertException($"Never true: {what}");
            await Task.Delay(20);
        }
    }
}
