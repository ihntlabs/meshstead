using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Marten;
using Meshstead.Agents;
using Meshstead.Rooms;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Meshstead.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Seal;

/// <summary>
/// Everything a workspace's connection goes through, for real, with nothing of the internet behind it: the real sandbox service on this
/// machine's rootless Podman (<see cref="RealSandbox"/>, the runtime image and its forwarder on <c>127.0.0.1:3128</c>), the workspace's
/// socket, the core's real <see cref="EgressListener"/> serving the test host's own <see cref="EgressWindows"/> (the windows a command's
/// <c>CommandRun</c> opens) under the policy the host reads from the stored org, the host's floor, a strict resolver that knows one name
/// (<see cref="IndexHost"/>, a public test address), and a dial that turns that address into a loopback HTTPS package index under a test CA
/// (<see cref="TestIndex"/>). The workspace trusts the CA only through the file a command writes. Like
/// <c>SandboxEndToEndTests</c>, the rows need rootless Podman and fail without it; nothing here reaches the internet.
/// </summary>
public sealed class WorkspaceNetwork : IAsyncLifetime
{
    /// <summary>The one name the resolver answers, and the name in the index's certificate.</summary>
    public const string IndexHost = "pypi.test";

    /// <summary>The public test address <c>GuardedConnectorTests</c> uses; the dial maps it, on 443, to the loopback index.</summary>
    public static readonly IPAddress Public = IPAddress.Parse("93.184.216.34");

    private readonly TcpListener _core = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private EgressListener? _listener;

    public RealSandbox Sandbox { get; private set; } = null!;
    public TestIndex Index { get; private set; } = null!;
    /// <summary>Every address the gate dialled, in order.</summary>
    public ConcurrentQueue<IPEndPoint> Dialled { get; } = new();

    public async ValueTask InitializeAsync()
    {
        Index = await TestIndex.StartAsync();
        _core.Start();
        _ = AcceptAsync();
        Sandbox = new RealSandbox { EgressCore = $"127.0.0.1:{((IPEndPoint)_core.LocalEndpoint).Port}" };
        await Sandbox.InitializeAsync();
    }

    /// <summary>
    /// The gate, over <paramref name="host"/>'s own windows, policy and floor: what <c>ToolsServices</c> registers when the host has a sandbox
    /// URL and an egress token, with the test's resolver and dial, and the sandbox service at <c>127.0.0.1</c> as its one peer.
    /// </summary>
    // The hosted wiring this skips (the IPAddress.Any bind, Egress:Port, the peers, the shared windows) is pinned by EgressGateWiringTests.
    public void Serve(IServiceProvider host) => _listener ??= new EgressListener(
        host.GetRequiredService<EgressWindows>(),
        new EgressPeers(IPAddress.Loopback.ToString(), (_, _) => throw new InvalidOperationException("a literal is never looked up"), TimeProvider.System),
        new OneName(IndexHost, Public),
        host.GetRequiredService<GuardFloor>(),
        new EgressDial(DialAsync),
        Options.Create(new EgressOptions { Token = SandboxEgressArgs.Token }),
        TimeProvider.System,
        NullLogger<EgressListener>.Instance);

    private async ValueTask<Stream> DialAsync(IPEndPoint endpoint, CancellationToken ct)
    {
        Dialled.Enqueue(endpoint);
        if (!endpoint.Equals(new IPEndPoint(Public, 443))) throw new SocketException((int)SocketError.ConnectionRefused);
        var client = new TcpClient();
        await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, Index.Port), ct);
        return client.GetStream();
    }

    /// <summary>The listener's own accept loop, on loopback only: each connection goes to <see cref="EgressListener.ServeAsync"/>.</summary>
    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var socket = await _core.AcceptSocketAsync(_stop.Token);
                if (_listener is { } listener) _ = listener.ServeAsync(socket, _stop.Token);
                else socket.Dispose();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _core.Stop();
        try
        {
            if (Sandbox is not null) await Sandbox.DisposeAsync();
        }
        finally
        {
            if (Index is not null) await Index.DisposeAsync();
        }
    }

    private sealed class OneName(string host, IPAddress address) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string name, CancellationToken ct) =>
            string.Equals(name, host, StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(new[] { address })
                : throw new SocketException((int)SocketError.HostNotFound);
    }
}

/// <summary>
/// A package index on loopback HTTPS, as <see cref="WorkspaceNetwork.IndexHost"/> under a CA made for the run: <c>/simple/meshstead-probe/</c>
/// (PEP 503) links one pure-Python wheel built here, whose module says <c>answer = 42</c>; <c>/slow</c> sends a byte every 200 ms until the
/// connection ends, and says when it has started.
/// </summary>
public sealed class TestIndex : IAsyncDisposable
{
    public const string Wheel = "meshstead_probe-1.0-py3-none-any.whl";

    private readonly WebApplication _app;
    private TaskCompletionSource _slow = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TestIndex(WebApplication app, string caPem, int port) => (_app, CaPem, Port) = (app, caPem, port);

    /// <summary>The CA's certificate, PEM: the only thing that makes the index trusted in a workspace.</summary>
    public string CaPem { get; }
    public int Port { get; }
    /// <summary>Completes when a <c>/slow</c> response has sent its first byte.</summary>
    public Task SlowStarted => _slow.Task;

    public void ResetSlow() => _slow = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static async Task<TestIndex> StartAsync()
    {
        var (server, caPem) = Certificates();
        var wheel = BuildWheel();
        var sha = Convert.ToHexStringLower(SHA256.HashData(wheel));

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l =>
        {
            l.Protocols = HttpProtocols.Http1;
            l.UseHttps(server);
        }));
        var app = builder.Build();
        TestIndex? index = null;
        var page = $"<!DOCTYPE html><html><body><a href=\"/packages/{Wheel}#sha256={sha}\">{Wheel}</a></body></html>";
        app.MapGet("/simple/meshstead-probe/", () => Results.Content(page, "text/html"));
        app.MapGet($"/packages/{Wheel}", () => Results.File(wheel, "application/octet-stream"));
        app.MapGet("/slow", async (HttpContext ctx) =>
        {
            ctx.Response.ContentType = "text/plain";
            try
            {
                while (!ctx.RequestAborted.IsCancellationRequested)
                {
                    await ctx.Response.WriteAsync(".", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    index!._slow.TrySetResult();
                    await Task.Delay(200, ctx.RequestAborted);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
            }
        });
        await app.StartAsync();
        var address = app.Urls.Single();
        index = new TestIndex(app, caPem, new Uri(address).Port);
        return index;
    }

    /// <summary>
    /// A CA and a server certificate for the index's name, with the extensions Python's strict verification (3.13) asks for: a critical
    /// CA basic constraint and key usage on the CA, and on the server a subject alternative name, an authority key identifier and the
    /// server-auth usage.
    /// </summary>
    private static (X509Certificate2 Server, string CaPem) Certificates()
    {
        var from = DateTimeOffset.UtcNow.AddDays(-1);
        var until = DateTimeOffset.UtcNow.AddDays(2);
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caRequest = new CertificateRequest("CN=Meshstead test CA", caKey, HashAlgorithmName.SHA256);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        caRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caRequest.PublicKey, false));
        using var ca = caRequest.CreateSelfSigned(from, until);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + WorkspaceNetwork.IndexHost, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(WorkspaceNetwork.IndexHost);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7f;
        using var issued = request.Create(ca, from, until, serial);
        using var withKey = issued.CopyWithPrivateKey(key);
        // Through PKCS#12, so the key is one Kestrel's TLS can use on every platform.
        var server = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
        return (server, ca.ExportCertificatePem());
    }

    /// <summary>A pure-Python wheel with a full RECORD, as a build tool writes one.</summary>
    private static byte[] BuildWheel()
    {
        (string Name, string Text)[] files =
        [
            ("meshstead_probe.py", "answer = 42\n"),
            ("meshstead_probe-1.0.dist-info/METADATA", "Metadata-Version: 2.1\nName: meshstead-probe\nVersion: 1.0\n"),
            ("meshstead_probe-1.0.dist-info/WHEEL", "Wheel-Version: 1.0\nGenerator: test\nRoot-Is-Purelib: true\nTag: py3-none-any\n"),
        ];
        var record = new StringBuilder();
        foreach (var (name, text) in files)
        {
            var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            record.Append($"{name},sha256={hash},{Encoding.UTF8.GetByteCount(text)}\n");
        }
        record.Append("meshstead_probe-1.0.dist-info/RECORD,,\n");

        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, text) in files.Append(("meshstead_probe-1.0.dist-info/RECORD", record.ToString())))
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                w.Write(text);
            }
        return bytes.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>
/// The one-workspace milestone, end to end: a person's message, the echo provider's <c>!tool terminal</c>, the core's <c>CommandRun</c>
/// and its window, and the workspace's own connections through the forwarder, the socket, the gate and its floor to a loopback index.
/// In the fixture Jeff is the admin and Amanda a member; Jeff has a private chat with jules, and the family room holds both.
/// </summary>
[Collection("meshstead")]
public class WorkspaceEndToEndTests(MeshsteadFixture f, WorkspaceNetwork net) : IClassFixture<WorkspaceNetwork>, IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(180);

    private const string OffLine = "Network: pypi.test:443 refused: workspace network is off; an admin can turn it on in Admin → Sandbox";

    /// <summary>An allowed connection to the index: the line names it with the bytes each way (pip may reuse one connection or open more).</summary>
    private const string Reached = @"^Network: pypi\.test:443 ↓ [\d.]+ [KMG]?B ↑ [\d.]+ [KMG]?B( \(\d+ connections\))?$";

    public async ValueTask InitializeAsync()
    {
        await f.ResetAsync();
        f.Sandbox.Use(net.Sandbox.Client);
        net.Serve(f.Host.Services);
        net.Index.ResetSlow();
        net.Dialled.Clear();
    }

    public async ValueTask DisposeAsync() => await f.ResetAsync();

    /// <summary>
    /// The CA's certificate, written by the command itself before it uses the network: the command is the first a new container runs, so
    /// it also meets the forwarder as a fresh container has it (a readiness race would show as pip's refused connection to 3128).
    /// </summary>
    private string WithCa(string command) => $"cat > /workspace/ca.pem <<'PEM'\n{net.Index.CaPem.Trim()}\nPEM\n{command}";

    /// <summary>The index, no cache (every run fetches) and no retry (a refusal is one connection, not pip's five backed-off tries).</summary>
    private const string FromIndex = "--no-cache-dir --retries 0 --timeout 20 --index-url https://pypi.test/simple --cert /workspace/ca.pem meshstead-probe";

    /// <summary>
    /// The controls' fetch: the package's download from the index, which exits 0 whenever the index is reached. (Not a second install: a
    /// reinstall of the only package in a fresh workspace's system site fails by itself, pip renaming the whole folder to uninstall it.)
    /// </summary>
    private const string Download = "download -d /workspace/dl " + FromIndex;

    [Fact]
    public async Task a_private_workspace_can_pip_install_through_the_guard()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);

        // Plain pip, as typed: a person's own workspace allows it (the image's pip.conf, a system site the agent owns).
        var installed = await RunAsync(fam.Jeff, fam.PJThread,
            WithCa($"pip install {FromIndex} >/dev/null && python3 -c 'import meshstead_probe as m; print(m.answer, m.__file__)'"));

        var (exit, network, output) = Parts(installed);
        exit.ShouldBe("exit 0", installed.Content);
        network.ShouldMatch(Reached, installed.Content);
        output.ShouldStartWith("42 /usr/local/lib/python3", Case.Sensitive, installed.Content);

        // A connection open while an admin turns the switch off is cut, and the line says so.
        var holding = RunAsync(fam.Jeff, fam.PJThread,
            "curl -sS -N --max-time 60 --cacert /workspace/ca.pem -o /dev/null https://pypi.test/slow; echo \"curl exit $?\"");
        await Task.WhenAny(net.Index.SlowStarted, holding);
        net.Index.SlowStarted.IsCompleted.ShouldBeTrue("the slow download started before the command ended");
        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new { on = false }).ToUrl("/api/admin/workspace-network"); s.StatusCodeShouldBe(204); });
        var cut = await holding;

        var (cutExit, cutLine, cutOutput) = Parts(cut);
        cutExit.ShouldBe("exit 0", cut.Content);
        cutLine.ShouldMatch(@"^Network: pypi\.test:443 ↓ [\d.]+ [KMG]?B ↑ [\d.]+ [KMG]?B, cut when workspace network was turned off$", cut.Content);
        // Ended by the cut, not by curl's own 60 s.
        cutOutput.ShouldStartWith("curl exit ", Case.Sensitive, cut.Content);
        cutOutput.ShouldNotBe("curl exit 0", cut.Content);
        cutOutput.ShouldNotBe("curl exit 28", cut.Content);

        // Control: with the switch off, the index is refused, and the line says why.
        var refused = await RunAsync(fam.Jeff, fam.PJThread, $"pip {Download}");

        var (offExit, offLine, _) = Parts(refused);
        offExit.ShouldNotBe("exit 0", refused.Content);
        offLine.ShouldStartWith(OffLine, Case.Sensitive, refused.Content);
        net.Dialled.ShouldAllBe(e => e.Equals(new IPEndPoint(WorkspaceNetwork.Public, 443)));
    }

    [Fact]
    public async Task a_shared_rooms_workspace_installs_into_a_venv_through_the_guard_without_sudo()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);

        // The room's own workspace (two people hear the turn): a venv under /workspace, and its pip installs from the index.
        var installed = await RunAsync(fam.Jeff, fam.GThread, WithCa(
            $"python3 -m venv /workspace/v && /workspace/v/bin/pip install {FromIndex} >/dev/null"
            + " && /workspace/v/bin/python -c 'import meshstead_probe as m; print(m.answer, m.__file__)'"), mention: true);

        var (exit, network, output) = Parts(installed);
        exit.ShouldBe("exit 0", installed.Content);
        network.ShouldMatch(Reached, installed.Content);
        output.ShouldStartWith("42 /workspace/v/lib/python3", Case.Sensitive, installed.Content);

        // No sudo there: the premise that makes this the room's profile and not a person's.
        var sudo = await RunAsync(fam.Jeff, fam.GThread, "sudo -n true 2>/dev/null; echo \"sudo exit $?\"; id -u", mention: true);
        Parts(sudo).Output.ShouldBe("sudo exit 1\n10001", sudo.Content);

        // The gate refuses an address on the local network or a special one (the cloud metadata address) for the room too, before
        // anything is dialled.
        var metadata = await RunAsync(fam.Jeff, fam.GThread, "curl -sS --max-time 20 -o /dev/null https://169.254.169.254/latest/meta-data/", mention: true);
        var (metaExit, metaLine, _) = Parts(metadata);
        metaExit.ShouldNotBe("exit 0", metadata.Content);
        metaLine.ShouldBe("Network: 169.254.169.254:443 refused: on the local network or a special address", metadata.Content);
        net.Dialled.ShouldAllBe(e => e.Equals(new IPEndPoint(WorkspaceNetwork.Public, 443)));

        // Control: the org's switch off, the index is refused in the room too, and the line says why.
        await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Put.Json(new { on = false }).ToUrl("/api/admin/workspace-network"); s.StatusCodeShouldBe(204); })));
        var refused = await RunAsync(fam.Jeff, fam.GThread, $"/workspace/v/bin/pip {Download}", mention: true);

        var (offExit, offLine, _) = Parts(refused);
        offExit.ShouldNotBe("exit 0", refused.Content);
        offLine.ShouldStartWith(OffLine, Case.Sensitive, refused.Content);
    }

    /// <summary>
    /// A wheel built inside the workspace by the command itself (no index, no network): <c>probemod</c>, whose module says
    /// <c>VALUE = 42</c>. Written with the bare RECORD a hand-built wheel can have.
    /// </summary>
    private const string BuildProbeWheel = """
cd /workspace
python3 - <<'PY'
import zipfile
w = zipfile.ZipFile("/workspace/probemod-1.0-py3-none-any.whl", "w")
w.writestr("probemod/__init__.py", "VALUE = 42\n")
d = "probemod-1.0.dist-info/"
w.writestr(d + "METADATA", "Metadata-Version: 2.1\nName: probemod\nVersion: 1.0\n")
w.writestr(d + "WHEEL", "Wheel-Version: 1.0\nGenerator: test\nRoot-Is-Purelib: true\nTag: py3-none-any\n")
w.writestr(d + "RECORD", "probemod/__init__.py,,\n" + d + "METADATA,,\n" + d + "WHEEL,,\n" + d + "RECORD,,\n")
w.close()
PY

""";

    /// <summary>
    /// In a shared room's workspace (no sudo, a read-only system, <c>PYTHONNOUSERSITE=1</c>) <c>pip install --user</c> used to print
    /// "Successfully installed" for a package Python could never import. Pip now stops, as it stops a plain install, until it is in a venv,
    /// and a venv under /workspace installs and imports the same wheel.
    /// </summary>
    [Fact]
    public async Task in_a_shared_room_pip_refuses_outside_a_venv_and_a_venv_installs()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);

        var ran = await RunAsync(fam.Jeff, fam.GThread, BuildProbeWheel + """
pip install --no-index --user ./probemod-1.0-py3-none-any.whl > /tmp/user.txt 2>&1; echo "user exit $?"
grep -o 'Could not find an activated virtualenv' /tmp/user.txt || echo "user: no refusal text"
pip install --no-index ./probemod-1.0-py3-none-any.whl > /tmp/plain.txt 2>&1; echo "plain exit $?"
grep -o 'Could not find an activated virtualenv' /tmp/plain.txt || echo "plain: no refusal text"
python3 -m venv /workspace/v && /workspace/v/bin/pip install --no-index ./probemod-1.0-py3-none-any.whl > /dev/null; echo "venv exit $?"
/workspace/v/bin/python -c 'import probemod; print(probemod.VALUE)'
""", mention: true);

        var (exit, _, output) = Parts(ran);
        exit.ShouldBe("exit 0", ran.Content);
        output.ShouldBe("user exit 3\nCould not find an activated virtualenv\nplain exit 3\nCould not find an activated virtualenv\nvenv exit 0\n42", ran.Content);
    }

    /// <summary>
    /// A server left running by one command answers the next: the container and its processes outlive a command. <c>localhost</c> is in
    /// <c>NO_PROXY</c>, so curl goes straight to it and the line counts no connection. (<c>NO_PROXY</c> has no <c>::1</c>: a server reached as
    /// <c>[::1]</c> would go to the proxy and be refused. curl given <c>localhost</c> skips the proxy by the name, whichever address it then
    /// connects to.) The first command waits for its own server to answer before it ends, as an agent would.
    /// </summary>
    [Fact]
    public async Task a_dev_server_started_in_one_command_answers_in_the_next()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);
        var started = await RunAsync(fam.Jeff, fam.PJThread,
            "mkdir -p site && echo 'hello from the dev server' > site/index.html && cd site"
            + " && (python3 -m http.server 8000 </dev/null >/dev/null 2>&1 &)"
            + " && for i in $(seq 100); do curl -s -o /dev/null localhost:8000 && { echo started; break; }; sleep 0.1; done");
        started.Content.ShouldBe("exit 0\nNetwork: no connections.\nstarted");

        var answered = await RunAsync(fam.Jeff, fam.PJThread, "curl -s localhost:8000");

        answered.Content.ShouldBe("exit 0\nNetwork: no connections.\nhello from the dev server");
    }

    /// <summary>
    /// Row 3 of the agent-machine plan's Task 4: with the agent's container flag on (stored, and sent by the host's own flags), a
    /// <c>podman build</c> in the person's machine whose <c>RUN</c> step fetches from the index goes out through the workspace's proxy like
    /// any command: the command's Network line names the index's host. The nested image is the pinned alpine, copied into the machine.
    /// </summary>
    [Fact]
    public async Task a_nested_build_is_on_the_network_line()
    {
        var fam = await f.FamilyAsync(provider: "echo", tools: ["terminal"]);
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            var jules = (await session.LoadAsync<AgentDefinition>("jules"))!;
            jules.MachineContainers = true;
            session.Store(jules);
            await session.SaveChangesAsync();
        }
        net.Sandbox.Flags = f.Host.Services.GetRequiredService<IMachineFlags>();
        try
        {
            var made = await RunAsync(fam.Jeff, fam.PJThread, "podman info --format '{{.Store.GraphDriverName}}'");
            made.Content.ShouldBe("exit 0\nNetwork: no connections.\nvfs", "the machine was not made with containers");
            await PinnedAlpine.UploadAsync(net.Sandbox.Docker, SandboxNames.Container(net.Sandbox.Prefix, WorkspaceKey.ForPerson(fam.Jeff, "jules")));
            (await RunAsync(fam.Jeff, fam.PJThread, PinnedAlpine.Load)).Content.ShouldEndWith("loaded");

            var built = await RunAsync(fam.Jeff, fam.PJThread, """
mkdir -p /workspace/nb && cd /workspace/nb
printf 'FROM alpine\nRUN wget -q -T 20 -O /dev/null http://pypi.test/ ; wget -q -T 20 --no-check-certificate -O /dev/null https://pypi.test/simple/ ; echo ran | tr a-z A-Z\n' > Dockerfile
podman build --no-cache -t nested-build . 2>&1 | grep -cx RAN
""");

            var (exit, network, output) = Parts(built);
            exit.ShouldBe("exit 0", built.Content);
            output.Trim().ShouldBe("1", built.Content);
            network.ShouldStartWith("Network: ", Case.Sensitive, built.Content);
            network.ShouldContain("pypi.test:", Case.Sensitive, "the nested build's fetch is not on the Network line: " + built.Content);
        }
        finally
        {
            net.Sandbox.Flags = null;
        }
    }

    /// <summary>
    /// <paramref name="person"/> asks jules to run <paramref name="command"/> (in a shared room, by name), and everything it sets going
    /// finishes. Returns the command's result, which must be a result (the command ran), whatever its exit.
    /// </summary>
    private async Task<ToolCallCompleted> RunAsync(Guid person, Guid thread, string command, bool mention = false)
    {
        var text = (mention ? "@jules " : "") + $"!tool terminal {JsonSerializer.Serialize(new { command })}";
        await f.Host.TrackActivity().Timeout(Wait).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s => { s.AsPerson(person); s.Post.Json(new { text }).ToUrl($"/api/threads/{thread}/messages"); s.StatusCodeShouldBe(202); })));
        var events = await f.ThreadEventsAsync(thread);
        var turn = events.OfType<TurnStarted>().Last().TurnId;
        var tool = events.OfType<ToolCallCompleted>().Where(c => c.TurnId == turn).ShouldHaveSingleItem();
        tool.Outcome.ShouldBe(ToolOutcome.Succeeded, tool.Content);
        return tool;
    }

    /// <summary>A terminal result's exit line, its Network line (the line right after), and the rest.</summary>
    private static (string Exit, string Network, string Output) Parts(ToolCallCompleted tool)
    {
        var lines = tool.Content.Split('\n');
        lines.Length.ShouldBeGreaterThanOrEqualTo(2, tool.Content);
        return (lines[0], lines[1], string.Join('\n', lines.Skip(2)));
    }
}
