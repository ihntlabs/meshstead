// Docker.DotNet's models mark every field nullable; these tests assert on what the engine returned.
#nullable disable warnings
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text;
using Meshstead.Sandbox.Protocol;
using Meshstead.Sandbox.Tests.Egress;
using Microsoft.Extensions.Configuration;

namespace Meshstead.Sandbox.Tests.Seal;

/// <summary>
/// The per-command Git environment on the real container backend, proven by the runtime image's own Git - not the host's. Each row
/// runs the deployed service (the public host builder) on this machine's rootless Podman, with its own prefix and a stand-in core
/// (<see cref="FakeCore"/>) as the egress core. The probe: a run carrying one Git-transport descriptor gets the fixed
/// <c>GIT_CONFIG_*</c> entries inside the machine; the image's Git rewrites only the transport of an ordinary HTTPS remote, so the
/// saved remote in <c>.git/config</c> stays <c>https://github.com/...</c> while Git's actual request arrives at the core in the
/// absolute form (<c>GET http://github.com:443/...</c>) a plain-HTTP proxy request has. A run without descriptors is untouched.
/// </summary>
[Collection("podman")]
[UnsupportedOSPlatform("windows")]
public sealed class ExecEnvironmentTests(PodmanFixture podman) : IAsyncLifetime
{
    private readonly string _prefix = podman.NewPrefix();
    private FakeCore _core;
    private IAlbaHost _host;
    private HttpClient _client;

    public async ValueTask InitializeAsync()
    {
        // Plain HTTP (what the rewrite produces) is admitted: the service relays the request head it already read, and the
        // row reads that head off the handed-over connection. Anything else (a CONNECT) is closed unanswered.
        _core = await FakeCore.StartAsync();
        _core.Answer = line => line.Contains(" HTTP ", StringComparison.Ordinal) ? "OK\n" : null;
        _host = await podman.StartHostAsync(_prefix, b =>
            b.Configuration.AddInMemoryCollection([new KeyValuePair<string, string?>("Sandbox:EgressCore", _core.Address)]));
        _client = PodmanFixture.Client(_host);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.DisposeAsync();
        await podman.RemoveAllAsync(_prefix);
        await _core.DisposeAsync();
    }

    [Fact]
    public async Task a_git_run_rewrites_only_the_transport_and_speaks_absolute_form_http()
    {
        var key = PodmanFixture.NewKey();
        var remote = "https://github.com/jeffcj/a-private-repo.git";

        // One run, carrying the descriptor the API validated: the machine's Git sees the fixed environment, keeps the saved
        // remote HTTPS, and its transport request reaches the core in absolute form - then the core's close ends it.
        var run = PostRun(key, $$"""
            set -u
            cd /workspace
            echo "count=${GIT_CONFIG_COUNT:-none}"
            echo "key=${GIT_CONFIG_KEY_0:-none}"
            echo "value=${GIT_CONFIG_VALUE_0:-none}"
            echo "prompt=${GIT_TERMINAL_PROMPT:-none}"
            git init -q repo && cd repo
            git remote add origin {{remote}}
            echo "saved=$(git config --get remote.origin.url)"
            git ls-remote origin > /dev/null 2>&1 || echo "ls-remote-ended=$?"
            true
            """);

        // The core is asked about the rewritten transport, and relays the head it read: Git's own request line, absolute form.
        var core = await _core.Tunnels.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60));
        var head = await ReadHeadAsync(core);
        head.ShouldContain("GET http://github.com:443/jeffcj/a-private-repo.git/info/refs?service=git-upload-pack HTTP/1.1\r\n");
        await core.DisposeAsync();

        using var response = await run.WaitAsync(TimeSpan.FromSeconds(90));
        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<RunResult>();
        result.ShouldNotBeNull();
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldContain("count=1");
        result.Stdout.ShouldContain("key=url.http://github.com:443/.insteadOf");
        result.Stdout.ShouldContain("value=https://github.com/");
        result.Stdout.ShouldContain("prompt=0");
        // The rewrite changed the transport only: the remote Git stored is the HTTPS one the person would see and use.
        result.Stdout.ShouldContain($"saved={remote}");
        result.Stdout.ShouldContain("ls-remote-ended=");

        // The whole exchange was framed under this workspace's key, as plain HTTP on port 443 - never a CONNECT.
        var preamble = _core.Preambles.ShouldHaveSingleItem();
        preamble.ShouldStartWith("MESHSTEAD-EGRESS/1 ", Case.Sensitive);
        preamble.ShouldEndWith($" {key} HTTP github.com 443\n");
    }

    [Fact]
    public async Task a_run_without_git_transports_has_no_git_environment()
    {
        var key = PodmanFixture.NewKey();
        using var response = await _client.PostAsJsonAsync($"/v1/workspaces/{key}/runs", new RunRequest(
            "echo \"count=${GIT_CONFIG_COUNT:-none} prompt=${GIT_TERMINAL_PROMPT:-none}\"", null, 120));
        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<RunResult>();
        result.ExitCode.ShouldBe(0, result.Stderr);
        result.Stdout.ShouldBe("count=none prompt=none\n");
        // Nothing asked the core at all: the run made no egress connection.
        _core.Preambles.ShouldBeEmpty();
    }

    /// <summary>
    /// The workspace's own network socket takes a request as a client sends it down a socket - a path and its Host - in a room's container and
    /// in a person's: it reaches the core as plain HTTP for that host on 443, its head passed on as it came. The folder it is in is
    /// read-only, so a command cannot remove or replace it; a person's, who has root there, cannot either.
    /// </summary>
    [Theory]
    [InlineData("shared", "")]
    [InlineData("private", "sudo -n ")]
    public async Task a_request_down_the_workspaces_socket_reaches_the_core_and_its_folder_cannot_be_written(string kind, string root)
    {
        var key = PodmanFixture.NewKey(kind);

        var run = PostRun(key, $$"""
            curl -s -S --max-time 30 --unix-socket /run/meshstead/egress.sock -H 'X-Marker: kept' http://api.example.com/user?per_page=1
            echo "status $?"
            {{root}}rm -f /run/meshstead/egress.sock 2>/dev/null && echo removed
            {{root}}touch /run/meshstead/x 2>/dev/null && echo written
            stat -c '%a %F' /run/meshstead/egress.sock
            """);

        var core = await _core.Tunnels.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(90));
        var head = await ReadHeadAsync(core);
        await core.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 3\r\nConnection: close\r\n\r\nok\n"u8.ToArray());
        await core.DisposeAsync();

        head.ShouldStartWith("GET /user?per_page=1 HTTP/1.1\r\nHost: api.example.com\r\n");
        head.ShouldContain("\r\nX-Marker: kept\r\n");
        _core.Preambles.ShouldHaveSingleItem().ShouldEndWith($" {key} HTTP api.example.com 443\n");
        using var response = await run.WaitAsync(TimeSpan.FromSeconds(90));
        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<RunResult>();
        result.Stdout.ShouldBe("ok\nstatus 0\n666 socket\n", result.Stderr);
    }

    private Task<HttpResponseMessage> PostRun(string key, string command) =>
        _client.PostAsJsonAsync($"/v1/workspaces/{key}/runs",
            new RunRequest(command, null, 120, GitTransports: [new GitTransport("github", "github.com")]));

    /// <summary>The relayed request head, read to its blank line (bounded, so a hung head fails the row, not the suite).</summary>
    private static async Task<string> ReadHeadAsync(Stream stream)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var head = new StringBuilder();
        var buffer = new byte[1];
        while (head.Length < 16_384)
        {
            var read = await stream.ReadAsync(buffer, timeout.Token);
            if (read == 0) break;
            head.Append((char)buffer[0]);
            if (head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)) break;
        }
        return head.ToString();
    }
}
