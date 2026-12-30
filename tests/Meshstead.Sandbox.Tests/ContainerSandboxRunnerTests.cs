using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Meshstead.Sandbox.Container;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meshstead.Sandbox.Tests;

public sealed class ContainerSandboxRunnerTests : IAsyncLifetime
{
    private const string Token = "test-token-0123456789abcdef0123456789abcdef";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "msc-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _key = WorkspaceKey.ForPerson(Guid.NewGuid(), "jules");
    private IAlbaHost? _host;

    private string EgressDir => Path.Combine(_root, "e");
    private string WorkspacesDir => Path.Combine(_root, "w");

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(EgressDir);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(EgressDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private async Task<HttpClient> StartAsync(int egressPort = 18091, string egressToken = SandboxEgressArgs.Token)
    {
        var builder = SandboxHost.CreateBuilder([
            $"--Sandbox:Token={Token}",
            "--Sandbox:Backend=container",
            $"--Sandbox:EgressDirectory={EgressDir}",
            $"--Sandbox:EgressDirectoryOnHost={EgressDir}",
            $"--Sandbox:WorkspacesDirectory={WorkspacesDir}",
            $"--Sandbox:EgressToken={egressToken}",
            $"--Sandbox:EgressCore=127.0.0.1:{egressPort}",
        ]);
        builder.Logging.ClearProviders();
        var alba = await AlbaHost.For(builder, SandboxHost.Configure);
        _host = alba;
        var client = alba.Server.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }

    private ContainerSandboxRunner Runner =>
        (_host ?? throw new InvalidOperationException()).Services.GetRequiredService<ISandboxRunner>().ShouldBeOfType<ContainerSandboxRunner>();

    [Fact]
    public async Task runs_commands_captures_streams_cleans_env_and_kills_timed_out_trees()
    {
        Environment.SetEnvironmentVariable("MESHSTEAD_TEST_SECRET_LEAK", "must-not-leak");
        try
        {
            var client = await StartAsync();

            var run = await client.PostAsJsonAsync($"/v1/workspaces/{_key}/runs",
                new RunRequest("cat; echo err-line >&2; env; exit 7", "from-stdin\n", 10));
            run.StatusCode.ShouldBe(HttpStatusCode.OK);
            var res = await run.Content.ReadFromJsonAsync<RunResult>();
            res!.ExitCode.ShouldBe(7);
            res.End.ShouldBe(RunEnd.Exited);
            res.Stdout.ShouldContain("from-stdin");
            res.Stderr.ShouldContain("err-line");
            res.Stdout.ShouldNotContain("MESHSTEAD_TEST_SECRET_LEAK");
            res.Stdout.ShouldNotContain(Token);
            res.Stdout.ShouldNotContain(SandboxEgressArgs.Token);

            // Background grandchild holding stdout gets killed cleanly with the process group on timeout.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var timed = await Runner.RunAsync(
                new RunSpec(_key, ["bash", "--noprofile", "--norc", "-c", "sleep 30 & wait"], null, TimeSpan.FromMilliseconds(300), 4096, null),
                CancellationToken.None);
            sw.Stop();
            timed.End.ShouldBe(RunEnd.TimedOut);
            timed.TimedOut.ShouldBeTrue();
            sw.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MESHSTEAD_TEST_SECRET_LEAK", null);
        }
    }

    [Fact]
    public async Task file_operations_manifest_usage_export_and_zip_work_end_to_end()
    {
        var client = await StartAsync();
        var ckpt1 = CheckpointId.ForTurn(Guid.NewGuid());
        var ckpt2 = CheckpointId.ForTurn(Guid.NewGuid());

        (await client.PutAsJsonAsync($"/v1/workspaces/{_key}/files?path=notes/hello.txt", new WriteFileRequest("v1", ckpt1)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PutAsJsonAsync($"/v1/workspaces/{_key}/files?path=notes/hello.txt", new WriteFileRequest("v2-longer", ckpt2)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        var read = await client.GetFromJsonAsync<FileContent>($"/v1/workspaces/{_key}/files?path=notes/hello.txt");
        read!.Text.ShouldBe("v2-longer");

        var listing = await client.GetFromJsonAsync<FileListing>($"/v1/workspaces/{_key}/entries?path=notes");
        listing!.Entries.ShouldHaveSingleItem().Name.ShouldBe("hello.txt");

        var export = await client.GetAsync($"/v1/workspaces/{_key}/exports?path=notes/hello.txt&max=1024");
        export.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await export.Content.ReadAsStringAsync()).ShouldBe("v2-longer");

        var manifest = await client.GetFromJsonAsync<WorkspaceManifest>($"/v1/workspaces/{_key}/manifest");
        manifest!.Entries.Select(e => e.Path).ShouldContain("notes/hello.txt");

        var usage = await client.GetFromJsonAsync<WorkspaceUsage>($"/v1/workspaces/{_key}/usage");
        usage!.Files.ShouldBeGreaterThanOrEqualTo(1);
        usage.Bytes.ShouldBeGreaterThanOrEqualTo(9);

        var zipBytes = await client.GetByteArrayAsync($"/v1/workspaces/{_key}/zip");
        using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        zip.GetEntry("notes/hello.txt").ShouldNotBeNull();

        // Restore ckpt2 (created before writing v2-longer -> restores v1), then redo via undo-<ckpt2>.
        (await client.PostAsync($"/v1/workspaces/{_key}/checkpoints/{ckpt2}/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<FileContent>($"/v1/workspaces/{_key}/files?path=notes/hello.txt"))!.Text.ShouldBe("v1");

        var undo = CheckpointId.BeforeUndoOf(ckpt2);
        (await client.PostAsync($"/v1/workspaces/{_key}/checkpoints/{undo}/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.GetFromJsonAsync<FileContent>($"/v1/workspaces/{_key}/files?path=notes/hello.txt"))!.Text.ShouldBe("v2-longer");

        (await client.PostAsJsonAsync($"/v1/workspaces/{_key}/checkpoints/delete", new DeleteCheckpointsRequest([ckpt1, ckpt2])))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsync($"/v1/workspaces/{_key}/checkpoints/{ckpt2}/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task scratch_workspace_has_no_proxy_and_cleans_up_after_run()
    {
        var client = await StartAsync();
        var scratch = WorkspaceKey.ForScratch(Guid.NewGuid());

        var run = await client.PostAsJsonAsync($"/v1/workspaces/{scratch}/runs",
            new RunRequest("printf '%s' \"${HTTP_PROXY:-none}\"", null, 10));
        run.StatusCode.ShouldBe(HttpStatusCode.OK);
        var res = await run.Content.ReadFromJsonAsync<RunResult>();
        res!.Stdout.ShouldBe("none");

        Directory.Exists(Path.Combine(WorkspacesDir, "w", scratch)).ShouldBeFalse();
    }

    [Fact]
    public async Task egress_loopback_proxy_relays_to_core_with_workspace_preamble()
    {
        using var fakeCore = new TcpListener(IPAddress.Loopback, 0);
        fakeCore.Start();
        var corePort = ((IPEndPoint)fakeCore.LocalEndpoint).Port;
        string? preamble = null;

        var acceptTask = Task.Run(async () =>
        {
            using var conn = await fakeCore.AcceptTcpClientAsync();
            await using var stream = conn.GetStream();
            var buf = new byte[512];
            var sb = new StringBuilder();
            while (true)
            {
                var read = await stream.ReadAsync(buf);
                if (read == 0) break;
                sb.Append(Encoding.ASCII.GetString(buf, 0, read));
                if (sb.ToString().Contains('\n')) break;
            }
            preamble = sb.ToString();
            await stream.WriteAsync("NO refused\n"u8.ToArray());
        });

        var client = await StartAsync(egressPort: corePort);
        var run = await client.PostAsJsonAsync($"/v1/workspaces/{_key}/runs",
            new RunRequest("curl -sS --max-time 5 https://example.com || true", null, 10));
        run.StatusCode.ShouldBe(HttpStatusCode.OK);

        await acceptTask.WaitAsync(TimeSpan.FromSeconds(10));
        preamble.ShouldNotBeNull();
        preamble.ShouldContain(SandboxEgressArgs.Token);
        preamble.ShouldContain(_key);
        preamble.ShouldContain("example.com");
    }

    [Fact]
    public async Task open_tcp_tunnels_to_loopback_and_rejects_reserved_ports_and_deletes_workspace()
    {
        using var appListener = new TcpListener(IPAddress.Loopback, 0);
        appListener.Start();
        var appPort = ((IPEndPoint)appListener.LocalEndpoint).Port;

        var echoTask = Task.Run(async () =>
        {
            using var conn = await appListener.AcceptTcpClientAsync();
            await using var stream = conn.GetStream();
            var buf = new byte[4];
            await stream.ReadExactlyAsync(buf);
            await stream.WriteAsync(buf);
        });

        var client = await StartAsync();
        await Runner.RunAsync(new RunSpec(_key, ["/bin/sh", "-c", "true"], null, TimeSpan.FromSeconds(5), 1024, null), CancellationToken.None);

        await using (var tunnel = await Runner.OpenTcpAsync(_key, appPort, CancellationToken.None))
        {
            await tunnel.WriteAsync("ping"u8.ToArray());
            var recv = new byte[4];
            await tunnel.ReadExactlyAsync(recv);
            Encoding.ASCII.GetString(recv).ShouldBe("ping");
        }
        await echoTask.WaitAsync(TimeSpan.FromSeconds(10));

        await Should.ThrowAsync<Meshstead.Sandbox.Abstractions.SandboxTcpConnectException>(
            () => Runner.OpenTcpAsync(_key, 8090, CancellationToken.None));

        var ports = await Runner.ListPortsAsync(_key, CancellationToken.None);
        ports.Running.ShouldBeTrue();
        ports.Ports.ShouldNotContain(8090);

        (await client.DeleteAsync($"/v1/workspaces/{_key}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        Directory.Exists(Path.Combine(WorkspacesDir, "w", _key)).ShouldBeFalse();
        Directory.Exists(Path.Combine(WorkspacesDir, "c", _key)).ShouldBeFalse();
    }

    [Fact]
    public async Task list_workspaces_scans_both_roots_deduplicates_sorts_and_filters_invalid_names()
    {
        var client = await StartAsync();
        var wRoot = Path.Combine(WorkspacesDir, "w");
        var cRoot = Path.Combine(WorkspacesDir, "c");

        var shared = WorkspaceKey.ForRoom(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        var person = WorkspaceKey.ForPerson(Guid.Parse("22222222-2222-2222-2222-222222222222"), "jules");
        var ckptOnly = WorkspaceKey.ForRoom(Guid.Parse("33333333-3333-3333-3333-333333333333"));
        var scratch = WorkspaceKey.ForScratch(Guid.Parse("44444444-4444-4444-4444-444444444444"));

        Directory.CreateDirectory(Path.Combine(wRoot, shared));
        Directory.CreateDirectory(Path.Combine(wRoot, person));
        Directory.CreateDirectory(Path.Combine(wRoot, scratch));
        Directory.CreateDirectory(Path.Combine(wRoot, ".tmp-leftover"));
        Directory.CreateDirectory(Path.Combine(wRoot, "not-a-valid-key"));
        Directory.CreateDirectory(Path.Combine(cRoot, shared)); // duplicate across w/ and c/
        Directory.CreateDirectory(Path.Combine(cRoot, ckptOnly));
        Directory.CreateDirectory(Path.Combine(cRoot, ".partial-123"));

        var expected = new[] { shared, person, ckptOnly, scratch }.Order(StringComparer.Ordinal).ToArray();
        var listed = await Runner.ListWorkspacesAsync(CancellationToken.None);
        listed.ShouldBe(expected);

        var httpList = await client.GetFromJsonAsync<WorkspaceList>("/v1/workspaces");
        httpList!.Workspaces.ShouldBe(expected);
    }

    [Fact]
    public async Task repeated_short_timeouts_without_command_limit_always_report_timed_out()
    {
        await StartAsync();
        await Runner.RunAsync(new RunSpec(_key, ["/bin/sh", "-c", "true"], null, TimeSpan.FromSeconds(5), 1024, null), CancellationToken.None);

        for (var i = 0; i < 5; i++)
        {
            var timed = await Runner.RunAsync(
                new RunSpec(_key, ["bash", "--noprofile", "--norc", "-c", "sleep 30 & wait"], null, TimeSpan.FromMilliseconds(250), 4096, null),
                CancellationToken.None);
            timed.End.ShouldBe(RunEnd.TimedOut, $"iteration {i} should report TimedOut rather than Lost");
            timed.TimedOut.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task stop_reports_lost_and_caller_cancel_throws_operation_canceled()
    {
        await StartAsync();
        var marker = Path.Combine(WorkspacesDir, "w", _key, "started");

        var stopRun = Runner.RunAsync(
            new RunSpec(_key, ["bash", "--noprofile", "--norc", "-c", $"touch '{marker}' && sleep 30 & wait"], null, TimeSpan.FromSeconds(15), 4096, null),
            CancellationToken.None);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(marker) && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        File.Exists(marker).ShouldBeTrue("command should have started before StopAsync");

        await Runner.StopAsync(_key, CancellationToken.None);
        var stoppedResult = await stopRun.WaitAsync(TimeSpan.FromSeconds(10));
        stoppedResult.End.ShouldBe(RunEnd.Lost);

        var cancelMarker = Path.Combine(WorkspacesDir, "w", _key, "cancel-started");
        using var cts = new CancellationTokenSource();
        var cancelledRun = Runner.RunAsync(
            new RunSpec(_key, ["bash", "--noprofile", "--norc", "-c", $"touch '{cancelMarker}' && sleep 30 & wait"], null, TimeSpan.FromSeconds(15), 4096, null),
            cts.Token);

        deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(cancelMarker) && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        File.Exists(cancelMarker).ShouldBeTrue("command should have started before caller cancel");

        await cts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(async () => await cancelledRun.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
