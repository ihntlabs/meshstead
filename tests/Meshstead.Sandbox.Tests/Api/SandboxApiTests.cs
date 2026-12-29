using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Meshstead.Sandbox.Protocol;
using Meshstead.TestSupport;
using Meshstead.TestSupport.SandboxContract;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshstead.Sandbox.Tests.Api;

public class SandboxApiTests
{
    private const string Token = "test-token-0123456789abcdef0123456789abcdef";
    private static readonly string Key = WorkspaceKey.ForRoom(Guid.Parse("0123456789abcdef0123456789abcdef"), "jules");
    private static readonly string Ckpt = CheckpointId.ForTurn(Guid.Parse("fedcba9876543210fedcba9876543210"));

    // ---- the token -------------------------------------------------------------------------------------------

    [Fact]
    public async Task every_route_but_health_needs_the_token()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        foreach (var auth in new[] { null, "Bearer wrong-token", "Bearer " + Token[..^1], Token, "Basic " + Token })
            foreach (var make in AllRoutes())
            {
                using var request = make();
                if (auth is not null) request.Headers.TryAddWithoutValidation("Authorization", auth);
                using var response = await host.Server.CreateClient().SendAsync(request);
                response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"{request.Method} {request.RequestUri} with '{auth}'");
                (await response.Content.ReadAsStringAsync()).ShouldBeEmpty();
            }
        runner.SawAnything.ShouldBeFalse();

        var health = await host.Server.CreateClient().GetAsync("/health");
        health.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await health.Content.ReadAsStringAsync()).ShouldBe("ok");

        // Control: with the token, no route is refused, and each reaches the runner.
        runner.Answer(0);            // the run
        runner.Answer(0, "2\nhi");   // the read
        runner.OnRunRaw = _ => Raw(0, "2\nhi");   // the export
        foreach (var make in AllRoutes())
        {
            using var request = make();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            using var response = await host.Server.CreateClient().SendAsync(request);
            ((int)response.StatusCode).ShouldBeLessThan(300, $"{request.Method} {request.RequestUri}");
        }
        (runner.Runs.Count + runner.Restores.Count + runner.StatusCalls).ShouldBe(AllRoutes().Count);
    }

    [Fact]
    public async Task a_token_of_the_same_length_but_one_character_off_is_refused()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var offByOne = Token[..^1] + (Token[^1] == 'f' ? 'e' : 'f');
        offByOne.Length.ShouldBe(Token.Length);

        (await Client(host, offByOne).GetAsync("/v1/status")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        runner.SawAnything.ShouldBeFalse();
        (await Client(host).GetAsync("/v1/status")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task a_short_token_stops_startup_without_printing_it()
    {
        var secret = "SHORT-SECRET-" + new string('x', SandboxSettings.MinTokenLength - 14);   // 31 characters
        secret.Length.ShouldBe(SandboxSettings.MinTokenLength - 1);

        var ex = await Should.ThrowAsync<Exception>(() => Start(new FakeRunner(), token: secret));
        ex.ToString().ShouldContain("Sandbox:Token");
        ex.ToString().ShouldNotContain(secret);
        ex.ToString().ShouldNotContain("SHORT-SECRET");

        // Control: 32 characters is enough.
        await using var host = await Start(new FakeRunner(), token: new string('k', SandboxSettings.MinTokenLength));
    }

    /// <summary>
    /// Each egress setting the service cannot use stops it with the sentence that names it, and no sentence holds the token. The control: a
    /// folder whose longest socket path is exactly 107 bytes. The settings that belong to the container backend (the engine's endpoint, the
    /// egress folder against the Podman folder) are checked with its registration: <see cref="BackendRegistrationTests"/>.
    /// </summary>
    [Theory]
    [InlineData("no folder", EgressSettings.NoDirectory)]
    [InlineData("a relative folder", EgressSettings.NoDirectory)]
    [InlineData("no token", EgressSettings.NoToken)]
    [InlineData("a token of 31 characters", EgressSettings.NoToken)]
    [InlineData("a token with a space", EgressSettings.NoToken)]
    [InlineData("a token of 257 characters", EgressSettings.NoToken)]
    [InlineData("a token of 256 characters (control)", null)]
    [InlineData("no core", EgressSettings.NoCore)]
    [InlineData("a core with no port", EgressSettings.NoCore)]
    [InlineData("a relative folder on the host", "Sandbox:EgressDirectoryOnHost must be a full path (it starts with /), not egress.")]
    [InlineData("a folder on the host under /run", EgressSettings.HostDirectoryNotKept)]
    [InlineData("a folder on the host under /var/run", EgressSettings.HostDirectoryNotKept)]
    [InlineData("a socket path of 108 bytes", "Sandbox:EgressDirectory is too long: a workspace's socket path would be 108 bytes, over 107. Use a shorter folder.")]
    [InlineData("a socket path of 107 bytes (control)", null)]
    public async Task the_service_refuses_to_start_on_egress_settings_it_cannot_use(string row, string? expected)
    {
        const string secret = "EGRESS-SECRET-0123456789abcdefg";   // 31 characters
        var folder = SandboxEgressArgs.NewFolder();
        // A folder whose longest socket path ("/" + a 67-character key + "/egress.sock") is 107 bytes, or one byte more.
        var exact = $"/tmp/mseg-{Guid.NewGuid():N}"[..27];
        var (directory, onHost, token, core) = row switch
        {
            "no folder" => ("", "", SandboxEgressArgs.Token, "core:8091"),
            "a relative folder" => ("egress", "", SandboxEgressArgs.Token, "core:8091"),
            "no token" => (folder, "", "", "core:8091"),
            "a token of 31 characters" => (folder, "", secret, "core:8091"),
            "a token with a space" => (folder, "", secret[..20] + " " + secret[20..] + "x", "core:8091"),
            "a token of 257 characters" => (folder, "", secret + new string('x', 257 - secret.Length), "core:8091"),
            "a token of 256 characters (control)" => (folder, "", secret + new string('x', 256 - secret.Length), "core:8091"),
            "no core" => (folder, "", SandboxEgressArgs.Token, ""),
            "a core with no port" => (folder, "", SandboxEgressArgs.Token, "core"),
            "a relative folder on the host" => (folder, "egress", SandboxEgressArgs.Token, "core:8091"),
            "a folder on the host under /run" => (folder, "/run/user/1001/meshstead-egress", SandboxEgressArgs.Token, "core:8091"),
            "a folder on the host under /var/run" => (folder, "/var/run/user/1001/meshstead-egress", SandboxEgressArgs.Token, "core:8091"),
            "a socket path of 108 bytes" => (exact + "y", "", SandboxEgressArgs.Token, "core:8091"),
            "a socket path of 107 bytes (control)" => (exact, "", SandboxEgressArgs.Token, "core:8091"),
            _ => (folder, "", SandboxEgressArgs.Token, "core:8091"),
        };
        Encoding.UTF8.GetByteCount(Path.Join(exact, new string('k', 67), "egress.sock")).ShouldBe(107);
        string[] egress =
        [
            $"--Sandbox:EgressDirectory={directory}", $"--Sandbox:EgressDirectoryOnHost={onHost}", $"--Sandbox:EgressToken={token}",
            $"--Sandbox:EgressCore={core}",
        ];
        try
        {
            if (expected is null)
            {
                await using var host = await Start(new FakeRunner(), egress: egress);
                return;
            }
            var ex = await Should.ThrowAsync<Exception>(() => Start(new FakeRunner(), egress: egress));
            ex.ToString().ShouldContain(expected, Case.Sensitive, row);
            ex.ToString().ShouldNotContain("EGRESS-SECRET");
            ex.ToString().ShouldNotContain(SandboxEgressArgs.Token);
        }
        finally
        {
            if (Directory.Exists(exact)) Directory.Delete(exact, recursive: true);
        }
    }

    // ---- validation ahead of the runner ----------------------------------------------------------------------

    [Theory]
    [InlineData("x")]
    [InlineData("r-123")]
    [InlineData("..%2Fr-0123456789abcdef0123456789abcdef-jules")]
    [InlineData("p-0123456789abcdef0123456789abcdef")]
    public async Task a_bad_workspace_key_is_refused_before_anything_runs(string key)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        await ShouldBe400(client.PostAsJsonAsync($"/v1/workspaces/{key}/runs", new RunRequest("echo hi", null, 10)), "That is not a workspace key.");
        await ShouldBe400(client.GetAsync($"/v1/workspaces/{key}/files?path=a.txt"), "That is not a workspace key.");
        await ShouldBe400(client.PutAsJsonAsync($"/v1/workspaces/{key}/files?path=a.txt", new WriteFileRequest("hi")), "That is not a workspace key.");
        await ShouldBe400(client.GetAsync($"/v1/workspaces/{key}/entries?path=."), "That is not a workspace key.");
        await ShouldBe400(client.PostAsync($"/v1/workspaces/{key}/checkpoints/{Ckpt}/restore", null), "That is not a workspace key.");
        await ShouldBe400(client.GetAsync($"/v1/workspaces/{key}/exports?path=a.png&max=10"), "That is not a workspace key.");
        await ShouldBe400(client.GetAsync($"/v1/workspaces/{key}/manifest"), "That is not a workspace key.");
        runner.SawAnything.ShouldBeFalse();
    }

    // ---- the manifest ------------------------------------------------------------------------------------------

    private static string ManifestEntryWire(string type, long size, long mtime, long ctime, string mode, string path, string target = "") =>
        $"{type}\0{size}\0{mtime}\0{ctime}\0{mode}\0{path}\0{target}\0";

    [Fact]
    public async Task the_manifest_route_runs_the_fixed_script_within_its_bound_and_answers_its_entries()
    {
        var runner = new FakeRunner();
        var stdout = ManifestEntryWire("f", 3, 100, 200, "644", "a.txt") + ManifestEntryWire("d", 6, 100, 200, "755", "sub");
        runner.Answer(0, stdout);
        await using var host = await Start(runner);
        var client = Client(host);

        var manifest = await client.GetFromJsonAsync<WorkspaceManifest>($"/v1/workspaces/{Key}/manifest");

        manifest.ShouldNotBeNull();
        manifest.TooMany.ShouldBeFalse();
        manifest.Entries.ShouldBe([
            new ManifestEntry("file", 3, 100, 200, 420, "a.txt", null),
            new ManifestEntry("dir", null, 100, 200, 493, "sub", null),
        ]);
        var spec = runner.OnlyRun;
        spec.Workspace.ShouldBe(Key);
        spec.Argv.ShouldBe(ManifestArgv.For());
        spec.Stdin.ShouldBeNull();
        spec.Checkpoint.ShouldBeNull();
        spec.Timeout.ShouldBeLessThanOrEqualTo(TimeSpan.FromMilliseconds(SandboxLimits.ManifestMilliseconds));
        spec.Timeout.ShouldBeGreaterThan(TimeSpan.FromMilliseconds(SandboxLimits.ManifestMilliseconds - 5_000));
    }

    [Theory]
    // The script stopped past the cap and said so, or the output cap cut the records: "too many", never a partial tree.
    [InlineData("cut")]
    [InlineData("overflow")]
    public async Task the_manifest_route_answers_too_many_for_a_cut_output(string how)
    {
        var runner = new FakeRunner();
        if (how == "cut") runner.Answer(0, ManifestEntryWire("f", 3, 100, 200, "644", "a.txt") + ManifestArgv.CutMarker);
        else runner.Answer(new RunResult(0, ManifestEntryWire("f", 3, 100, 200, "644", "a.txt"), "", RunEnd.Exited, OutputCut: true));
        await using var host = await Start(runner);
        var client = Client(host);

        var manifest = await client.GetFromJsonAsync<WorkspaceManifest>($"/v1/workspaces/{Key}/manifest");

        manifest.ShouldNotBeNull();
        manifest.TooMany.ShouldBeTrue();
        manifest.Entries.ShouldBeEmpty();
    }

    /// <summary>
    /// The protocol's caps are the ceiling whatever the installation sets: an entry or millisecond setting over them is
    /// clamped, so the wire and the core's client bounds can never be exceeded. A setting under them is kept (the
    /// out-of-time contract rows rely on a 1 ms override).
    /// </summary>
    [Fact]
    public async Task manifest_limits_over_the_protocol_caps_are_clamped()
    {
        var over = new FakeRunner();
        await using var host = await Start(over, manifestEntries: "50000", manifestMilliseconds: "60000");
        (await Client(host).GetAsync($"/v1/workspaces/{Key}/manifest")).Dispose();
        var spec = over.OnlyRun;
        spec.Argv.Last().ShouldBe(SandboxLimits.MaxManifestEntries.ToString(System.Globalization.CultureInfo.InvariantCulture));
        spec.Timeout.ShouldBeLessThanOrEqualTo(TimeSpan.FromMilliseconds(SandboxLimits.ManifestMilliseconds));

        // Under the caps, the setting is the limit.
        var under = new FakeRunner();
        await using var low = await Start(under, manifestEntries: "500", manifestMilliseconds: "5000");
        (await Client(low).GetAsync($"/v1/workspaces/{Key}/manifest")).Dispose();
        var kept = under.OnlyRun;
        kept.Argv.Last().ShouldBe("500");
        kept.Timeout.ShouldBe(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// The usage walk's entry cap: the <c>Sandbox:UsageEntries</c> setting wins when present; an existing installation's
    /// <c>Sandbox:FingerprintEntries</c> (the setting's name before protocol 5) keeps working when the new key is absent, so
    /// a rename is not a silent configuration reset; with neither, the default is the protocol's 200,000. The cap in force
    /// is what the runner gives the usage script (<see cref="UsageArgv.For(int)"/>); a real runner building that script from
    /// the setting is pinned in the containers suite's usage-cap row.
    /// </summary>
    [Theory]
    [InlineData("legacy only", null, "10", 10)]
    [InlineData("new only", "20", null, 20)]
    [InlineData("both: the new key wins", "30", "10", 30)]
    [InlineData("neither: the default", null, null, SandboxLimits.MaxUsageEntries)]
    public async Task the_usage_entry_cap_reads_the_legacy_key_as_its_fallback(string row, string? usageEntries, string? fingerprintEntries, int expected)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner, usageEntries: usageEntries, fingerprintEntries: fingerprintEntries);

        host.Services.GetRequiredService<IOptions<SandboxSettings>>().Value.UsageEntryLimit.ShouldBe(expected, row);
    }

    [Theory]
    [InlineData(3, SandboxApi.OperationFailed)]        // the script failed: an unreadable folder, say
    [InlineData(1, SandboxApi.OperationFailed)]        // a non-zero exit is never a manifest
    [InlineData(0, SandboxApi.OperationFailed)]        // nor is a malformed answer, whatever the exit
    public async Task a_manifest_that_fails_is_the_fixed_500(int exit, string title)
    {
        var runner = new FakeRunner();
        runner.Answer(exit == 0 ? new RunResult(0, "not a manifest\n", "", RunEnd.Exited, false) : new RunResult(exit, "", "", RunEnd.Exited, false));
        await using var host = await Start(runner);
        var client = Client(host);

        using var refused = await client.GetAsync($"/v1/workspaces/{Key}/manifest");
        refused.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await refused.Content.ReadAsStringAsync()).ShouldContain(title);

        // Control: a timed-out walk is its own sentence.
        runner.Answer(new RunResult(124, "", "", RunEnd.TimedOut, false));
        using var timed = await client.GetAsync($"/v1/workspaces/{Key}/manifest");
        timed.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await timed.Content.ReadAsStringAsync()).ShouldContain(SandboxApi.TookTooLong);
    }

    // ---- the fingerprint, retired in protocol 5 ---------------------------------------------------------------

    [Fact]
    public async Task the_fingerprint_route_is_gone_an_old_core_reads_404()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        // Protocol 5 has no fingerprint route: a core from before it reads the 404 as "no fingerprint", and the turn
        // it asked about is left unmeasured - the route's absence is never an error. (The server half; the old core
        // itself is exercised by the rows below, and its unmeasured historical checkpoint by
        // FileChangeTests.a_checkpoint_record_from_before_fingerprints_still_reads_and_stays_unmeasured.)
        using var response = await client.GetAsync($"/v1/workspaces/{Key}/fingerprint");
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        runner.SawAnything.ShouldBeFalse();
    }

    /// <summary>
    /// OLD: <see cref="ProtocolFourCore"/>, a fixture carrying the deleted protocol-4 client's exact fingerprint semantics.
    /// CURRENT: the protocol-7 host. The old core's fingerprint request against it gets the missing route's 404, reads it
    /// as "no fingerprint", and carries on - no exception, no hash - which is what degrades its turn to unmeasured.
    /// </summary>
    [Fact]
    public async Task an_old_cores_fingerprint_request_against_protocol_5_is_no_fingerprint_not_an_error()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        var core = new ProtocolFourCore(host.Server.CreateClient(), Token);
        (await core.FingerprintAsync(Key, CancellationToken.None)).ShouldBeNull();
        runner.SawAnything.ShouldBeFalse();
    }

    /// <summary>
    /// The fixture is the old client, not a stand-in that returns null: against answers a protocol-4 sandbox gave, it keeps a
    /// valid hash, drops what is not one, and reads a 404 as none. Against a protocol-7 host its null is therefore the host's.
    /// </summary>
    [Fact]
    public async Task the_old_core_fixture_reads_a_route_that_answers_the_old_way()
    {
        var hash = new string('0', 32) + new string('f', 32);
        var answers = new Queue<HttpStatusCode>([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.NotFound]);
        var bodies = new Queue<string?>([$"{{\"value\":\"{hash}\"}}", "{\"value\":\"not a hash\"}", null]);
        var stub = new Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>((request, _) =>
        {
            request.RequestUri!.AbsolutePath.ShouldBe($"/v1/workspaces/{Key}/fingerprint");
            var status = answers.Dequeue();
            var response = new HttpResponseMessage(status);
            if (bodies.Dequeue() is { } body) response.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            return Task.FromResult(response);
        });
        var http = new HttpClient(new StubHandler(stub)) { BaseAddress = new Uri("http://sandbox.test/") };
        var core = new ProtocolFourCore(http, Token);

        (await core.FingerprintAsync(Key, CancellationToken.None)).ShouldBe(hash, "a protocol-4 sandbox's hash is kept");
        (await core.FingerprintAsync(Key, CancellationToken.None)).ShouldBeNull("what is not a sha256 is not stored");
        (await core.FingerprintAsync(Key, CancellationToken.None)).ShouldBeNull("a sandbox without the route is none");
        answers.Count.ShouldBe(0);
    }

    [Fact]
    public async Task a_checkpointed_write_answers_only_its_checkpoint_state()
    {
        var runner = new FakeRunner();
        runner.Answer(new RunResult(0, "", "", RunEnd.Exited, false, CheckpointState.Created));
        runner.Answer(new RunResult(0, "", "", RunEnd.Exited, false, CheckpointState.Existing));
        await using var host = await Start(runner);
        var client = Client(host);

        using var first = await client.PutAsJsonAsync($"/v1/workspaces/{Key}/files?path=a.txt", new WriteFileRequest("hi", Ckpt));
        (await first.Content.ReadFromJsonAsync<WriteFileResult>()).ShouldBe(new WriteFileResult(CheckpointState.Created));
        // Protocol 5 removed the fingerprint from the write's answer: the wire names only the checkpoint.
        (await first.Content.ReadAsStringAsync()).ShouldNotContain("\"fingerprint\"");
        using var second = await client.PutAsJsonAsync($"/v1/workspaces/{Key}/files?path=a.txt", new WriteFileRequest("hi", Ckpt));
        (await second.Content.ReadFromJsonAsync<WriteFileResult>()).ShouldBe(new WriteFileResult(CheckpointState.Existing));
    }

    [Fact]
    public async Task a_runs_answer_has_no_fingerprint_on_the_wire()
    {
        var runner = new FakeRunner();
        runner.Answer(new RunResult(0, "out\n", "", RunEnd.Exited, false, CheckpointState.Created));
        await using var host = await Start(runner);

        using var response = await Client(host).PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", null, 10, Ckpt));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        // Protocol 5 removed the fingerprint from the run's answer: whatever the checkpoint became, the wire names no hash.
        (await response.Content.ReadAsStringAsync()).ShouldNotContain("\"fingerprint\"");
    }

    [Theory]
    [InlineData("run", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("run", "undo-undo-0123456789abcdef0123456789abcdef")]
    [InlineData("write", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("write", "..%2F0123456789abcdef0123456789abcdef")]
    [InlineData("restore", "0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("restore", "undo-undo-0123456789abcdef0123456789abcdef")]
    public async Task a_bad_checkpoint_id_is_refused_before_anything_runs(string where, string id)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        var response = where switch
        {
            "run" => client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", null, 10, id)),
            "write" => client.PutAsJsonAsync($"/v1/workspaces/{Key}/files?path=a.txt", new WriteFileRequest("hi", id)),
            _ => client.PostAsync($"/v1/workspaces/{Key}/checkpoints/{id}/restore", null),
        };
        await ShouldBe400(response, "That is not a checkpoint id.");
        runner.SawAnything.ShouldBeFalse();
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("/etc/passwd")]
    [InlineData("a\nb")]
    public async Task a_path_out_of_the_workspace_is_refused_before_anything_runs(string path)
    {
        SandboxPath.TryNormalize(path, out _, out var expected).ShouldBeFalse();
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);
        var q = Uri.EscapeDataString(path);

        await ShouldBe400(client.GetAsync($"/v1/workspaces/{Key}/files?path={q}"), expected);
        await ShouldBe400(client.PutAsJsonAsync($"/v1/workspaces/{Key}/files?path={q}", new WriteFileRequest("hi")), expected);
        await ShouldBe400(client.GetAsync($"/v1/workspaces/{Key}/entries?path={q}"), expected);
        runner.SawAnything.ShouldBeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(631)]
    public async Task timeouts_outside_the_range_are_refused(int seconds)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        await ShouldBe400(client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", null, seconds)),
            "The timeout must be between 1 and 630 seconds.");
        runner.SawAnything.ShouldBeFalse();

        // Control: both ends of the range are accepted.
        (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", null, 1))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", null, 630))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task an_oversized_command_is_refused()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        // 16,001 characters, 32,002 bytes: a limit counted in characters would let it through.
        await ShouldBe400(client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest(new string('é', 16_001), null, 10)), "The command is too long.");
        await ShouldBe400(client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("", null, 10)), "The command is empty.");
        // 500,001 characters, 1,000,002 bytes of stdin.
        await ShouldBe400(client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("cat", new string('é', 500_001), 10)), "The input is too long.");
        runner.SawAnything.ShouldBeFalse();

        // Control: exactly at the limits is accepted.
        (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest(new string('a', SandboxLimits.MaxCommandBytes), new string('a', SandboxLimits.MaxStdinBytes), 10)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.OnlyRun.Argv[^1].Length.ShouldBe(SandboxLimits.MaxCommandBytes);
    }

    [Fact]
    public async Task a_write_is_measured_in_bytes()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        // 1,000,000 characters, 2,000,000 bytes. Escaped as JSON (é) it is 6 MB: under the body limit, so a 400, not a 413.
        await ShouldBe400(client.PutAsJsonAsync($"/v1/workspaces/{Key}/files?path=a.txt", new WriteFileRequest(new string('é', 1_000_000))), "The text is too long.");
        runner.SawAnything.ShouldBeFalse();

        // Control: exactly 1,000,000 bytes is written, all of it.
        var text = new string('é', 499_999) + "ab";
        Encoding.UTF8.GetByteCount(text).ShouldBe(SandboxLimits.MaxFileBytes);
        (await client.PutAsJsonAsync($"/v1/workspaces/{Key}/files?path=a.txt", new WriteFileRequest(text))).StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.OnlyRun.Stdin.ShouldBe(text);
    }

    [Fact]
    public async Task the_body_limit_is_above_the_worst_escaping_of_the_largest_text()
    {
        await using var host = await Start(new FakeRunner());
        var limit = host.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits.MaxRequestBodySize;
        limit.ShouldBe(8 * 1024 * 1024);
        // Every byte of the largest text escaped as \u00XX, plus room for the rest of the JSON.
        limit!.Value.ShouldBeGreaterThan(6L * SandboxLimits.MaxFileBytes + 1024);
    }

    // ---- what reaches the runner -----------------------------------------------------------------------------

    [Fact]
    public async Task a_run_reaches_the_runner_as_bash_without_startup_files()
    {
        var runner = new FakeRunner();
        runner.Answer(new RunResult(3, "hi\n", "warn\n", RunEnd.Exited, true, CheckpointState.Created));
        await using var host = await Start(runner);

        var response = await Client(host).PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", "the input", 40, Ckpt));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<RunResult>()).ShouldBe(new RunResult(3, "hi\n", "warn\n", RunEnd.Exited, true, CheckpointState.Created));

        var spec = runner.OnlyRun;
        spec.Workspace.ShouldBe(Key);
        spec.Argv.ShouldBe(["bash", "--noprofile", "--norc", "-c", "echo hi"]);
        spec.Stdin.ShouldBe("the input");
        spec.Timeout.ShouldBe(TimeSpan.FromSeconds(40));
        spec.Checkpoint.ShouldBe(Ckpt);
        spec.MaxOutputBytes.ShouldBe(SandboxLimits.MaxOutputBytes);
    }

    // ---- protocol 6: the run's non-secret Git transports ------------------------------------------------------

    /// <summary>
    /// A run's Git transports become the fixed per-command environment on the spec, validated before the runner is called. The exact
    /// entries are the spec's: <c>GIT_CONFIG_*</c> numbered pairs under one count, then <c>GIT_TERMINAL_PROMPT=0</c>. A run without
    /// descriptors is byte-for-byte the run it was: no extra environment of any kind.
    /// </summary>
    [Fact]
    public async Task a_runs_git_transports_reach_the_runner_as_the_fixed_environment()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        using var with = await client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs",
            new RunRequest("git fetch", null, 30, GitTransports: [new GitTransport("github", "github.com")]));
        with.StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.OnlyRun.ExtraEnvironment.ShouldBe(
        [
            "GIT_CONFIG_COUNT=1",
            "GIT_CONFIG_KEY_0=url.http://github.com:443/.insteadOf",
            "GIT_CONFIG_VALUE_0=https://github.com/",
            "GIT_TERMINAL_PROMPT=0",
        ]);

        using var without = await client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("git fetch", null, 30));
        without.StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.Runs.Count.ShouldBe(2);
        runner.Runs.Last().ExtraEnvironment.ShouldBeNull();
    }

    /// <summary>
    /// The request names kinds and hosts, never environment text: the API validates the descriptors and emits only the fixed entries.
    /// A body that is old JSON (no field at all) is the same run as ever; one that carries the field is validated, not passed through.
    /// </summary>
    [Fact]
    public async Task old_json_without_the_field_runs_with_no_environment()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{Key}/runs")
        {
            Content = new StringContent("""{"command":"git fetch","timeoutSeconds":30}""", Encoding.UTF8, "application/json"),
        };
        using var old = await client.SendAsync(request);
        old.StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.OnlyRun.ExtraEnvironment.ShouldBeNull();

        using var withField = await client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs",
            new RunRequest("git fetch", null, 30, GitTransports: [new GitTransport("github", "github.com")]));
        withField.StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.Runs.Count.ShouldBe(2);
        runner.Runs.Last().ExtraEnvironment.ShouldNotBeNull();
    }

    [Theory]
    // The refusal titles are fixed sentences; nothing of the bad value is copied into them.
    [InlineData("""[{"kind":"github","host":"github..com"}]""", """{"kind":"github","host":"github..com"}""")]
    [InlineData("""[{"kind":"github","host":"github.com."}]""", """{"kind":"github","host":"github.com."}""")]
    public async Task a_git_transport_with_a_bad_host_is_a_400_before_anything_runs(string array, string one)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        using var response = await PostRun(client, $$"""{"command":"git fetch","timeoutSeconds":30,"gitTransports":{{array}}}""");
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Problem(response)).Title.ShouldBe("A Git transport's host is not a canonical host.");
        runner.Runs.ShouldBeEmpty();

        // The shape of the descriptor, not its position: one bad transport refuses the whole run.
        using var single = await PostRun(client, $$"""{"command":"git fetch","timeoutSeconds":30,"gitTransports":[{{one}},{"kind":"ok","host":"git.ok.example.org"}]}""");
        single.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        runner.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_git_transport_with_a_bad_kind_is_a_400_before_anything_runs()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        using var response = await PostRun(Client(host),
            """{"command":"git fetch","timeoutSeconds":30,"gitTransports":[{"kind":"Not A Kind","host":"github.com"}]}""");
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Problem(response)).Title.ShouldBe("A Git transport's kind is not a kind id.");
        runner.Runs.ShouldBeEmpty();
    }

    [Theory]
    // JSON null members are the refusal's own cases, not a crash: a descriptor with a null kind or host is the fixed
    // 400 and nothing runs. (A null list entry alone was the only null case before.)
    [InlineData("kind", "A Git transport's kind is not a kind id.")]
    [InlineData("host", "A Git transport's host is not a canonical host.")]
    public async Task a_git_transport_with_a_null_member_is_the_fixed_400_before_anything_runs(string member, string title)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        var body = member == "kind"
            ? """{"command":"git fetch","timeoutSeconds":30,"gitTransports":[{"kind":null,"host":"github.com"}]}"""
            : """{"command":"git fetch","timeoutSeconds":30,"gitTransports":[{"kind":"github","host":null}]}""";
        using var response = await PostRun(Client(host), body);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Problem(response)).Title.ShouldBe(title);
        runner.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task the_same_git_transport_twice_is_a_400_before_anything_runs()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        using var kind = await PostRun(Client(host),
            """{"command":"git fetch","timeoutSeconds":30,"gitTransports":[{"kind":"github","host":"github.com"},{"kind":"github","host":"git.other.example.org"}]}""");
        kind.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Problem(kind)).Title.ShouldBe("The same Git transport is named twice.");
        runner.Runs.ShouldBeEmpty();

        using var sameHost = await PostRun(Client(host),
            """{"command":"git fetch","timeoutSeconds":30,"gitTransports":[{"kind":"github","host":"github.com"},{"kind":"other","host":"github.com"}]}""");
        sameHost.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        runner.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_ninth_git_transport_is_a_400_before_anything_runs()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var nine = string.Join(",", Enumerable.Range(0, 9).Select(i => $$"""{"kind":"k{{i}}","host":"git{{i}}.example.com"}"""));

        using var response = await PostRun(Client(host), $$"""{"command":"git fetch","timeoutSeconds":30,"gitTransports":[{{nine}}]}""");
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Problem(response)).Title.ShouldBe("At most 8 Git transports can be named in one run.");
        runner.Runs.ShouldBeEmpty();

        // Control: eight are taken, and the runner sees them.
        var eight = string.Join(",", Enumerable.Range(0, 8).Select(i => $$"""{"kind":"k{{i}}","host":"git{{i}}.example.com"}"""));
        using var ok = await PostRun(Client(host), $$"""{"command":"git fetch","timeoutSeconds":30,"gitTransports":[{{eight}}]}""");
        ok.StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.OnlyRun.ExtraEnvironment![0].ShouldBe("GIT_CONFIG_COUNT=8");
    }

    /// <summary>Protocol 7: a descriptor's signed hosts and commit identity reach the runner as the rest of the fixed environment.</summary>
    [Fact]
    public async Task a_descriptors_signed_hosts_and_identity_reach_the_runner_in_the_fixed_environment()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        using var response = await PostRun(Client(host),
            """{"command":"gh pr list","timeoutSeconds":30,"gitTransports":[{"kind":"github","host":"github.com","signedHosts":["api.github.com"],"commitName":"octocat","commitEmail":"1+octocat@x.test"}]}""");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.OnlyRun.ExtraEnvironment.ShouldBe(
        [
            "GIT_CONFIG_COUNT=3",
            "GIT_CONFIG_KEY_0=url.http://github.com:443/.insteadOf",
            "GIT_CONFIG_VALUE_0=https://github.com/",
            "GIT_CONFIG_KEY_1=user.name",
            "GIT_CONFIG_VALUE_1=octocat",
            "GIT_CONFIG_KEY_2=user.email",
            "GIT_CONFIG_VALUE_2=1+octocat@x.test",
            "GIT_TERMINAL_PROMPT=0",
            "MESHSTEAD_SIGNED_HOSTS=api.github.com",
        ]);
    }

    [Fact]
    public async Task a_bad_signed_host_is_the_fixed_400_before_anything_runs()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        using var response = await PostRun(Client(host),
            "{\"command\":\"gh pr list\",\"timeoutSeconds\":30,\"gitTransports\":[{\"kind\":\"github\",\"host\":\"github.com\",\"signedHosts\":[\"api..github.com\"]}]}");
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Problem(response)).Title.ShouldBe("A Git transport's signed host is not a canonical host.");
        runner.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_scratch_run_with_git_transports_is_refused_before_anything_runs()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        using var response = await Client(host).PostAsJsonAsync($"/v1/workspaces/{ScratchKey}/runs",
            new RunRequest("git fetch", null, 30, GitTransports: [new GitTransport("github", "github.com")]));
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        // The sentence is pinned here, not read from the production constant: editing the constant must turn this row red.
        (await Problem(response)).Title.ShouldBe("A scratch workspace takes no Git transports.");
        runner.Runs.ShouldBeEmpty();

        // A scratch run without descriptors is taken, as before (its workspace is deleted with it).
        using var ok = await Client(host).PostAsJsonAsync($"/v1/workspaces/{ScratchKey}/runs", new RunRequest("echo hi", null, 10));
        ok.StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.Runs.ShouldHaveSingleItem().ExtraEnvironment.ShouldBeNull();
    }

    private static Task<HttpResponseMessage> PostRun(HttpClient client, string json) =>
        client.PostAsync($"/v1/workspaces/{Key}/runs", new StringContent(json, Encoding.UTF8, "application/json"));

    [Fact]
    public async Task the_commands_own_limit_reaches_the_runner_apart_from_the_budget()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", null, 25, CommandSeconds: 5)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        // Control: a request that names no limit of its own gives the command the whole budget, as before.
        (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", null, 25))).StatusCode.ShouldBe(HttpStatusCode.OK);

        var specs = runner.Runs.ToArray();
        specs.Select(s => s.Timeout).ShouldBe([TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(25)]);
        specs.Select(s => s.CommandLimit).ShouldBe([TimeSpan.FromSeconds(5), null]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(26)]
    public async Task a_command_limit_outside_the_budget_is_refused(int seconds)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        await ShouldBe400(Client(host).PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", null, 25, CommandSeconds: seconds)),
            "The command's own limit must be between 1 s and the timeout.");
        runner.SawAnything.ShouldBeFalse();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(25)]
    public async Task a_command_limit_at_either_end_of_the_budget_is_accepted(int seconds)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        (await Client(host).PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", null, 25, CommandSeconds: seconds)))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.OnlyRun.CommandLimit.ShouldBe(TimeSpan.FromSeconds(seconds));
    }

    [Fact]
    public async Task the_request_budget_and_abort_token_reach_the_runner()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeRunner();
        runner.Answer(async (_, ct) =>
        {
            ct.Register(() => cancelled.TrySetResult());
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new RunResult(0, "", "", RunEnd.Exited, false);
        });
        await using var host = await Start(runner);

        using var abort = new CancellationTokenSource();
        var call = Client(host).PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("sleep 600", null, 40), abort.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        runner.OnlyRun.Timeout.ShouldBe(TimeSpan.FromSeconds(40));
        cancelled.Task.IsCompleted.ShouldBeFalse();

        await abort.CancelAsync();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Should.ThrowAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task a_file_path_is_one_argv_element()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        var path = Uri.EscapeDataString("$(touch pwned).txt");
        (await Client(host).PutAsJsonAsync($"/v1/workspaces/{Key}/files?path={path}", new WriteFileRequest("hello"))).StatusCode.ShouldBe(HttpStatusCode.OK);

        var spec = runner.OnlyRun;
        spec.Argv.ShouldContain("./$(touch pwned).txt");
        spec.Argv.Where(a => a.Contains("pwned")).ShouldHaveSingleItem().ShouldBe("./$(touch pwned).txt");
        spec.Argv[0].ShouldBe("/bin/sh");
        spec.Stdin.ShouldBe("hello");
        spec.Timeout.ShouldBe(TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds + 15));
    }

    [Fact]
    public async Task a_path_that_looks_like_an_option_is_only_a_file_name()
    {
        // Bypassing the path rule: the "./" alone keeps it from being an option.
        PathElement(FileArgv.List("-delete")).ShouldBe("./-delete");
        PathElement(FileArgv.Read("-n")).ShouldBe("./-n");
        PathElement(FileArgv.Write("--help")).ShouldBe("./--help");
        FileArgv.List("-delete").ShouldNotContain("-delete");
        FileArgv.Read("-n").ShouldNotContain("-n");
        FileArgv.Write("--help").ShouldNotContain("--help");
        PathElement(FileArgv.List(".")).ShouldBe(".");
        PathElement(FileArgv.Read("a/b.txt")).ShouldBe("./a/b.txt");

        // Through the API, the path rule refuses it first.
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        await ShouldBe400(Client(host).GetAsync($"/v1/workspaces/{Key}/entries?path=-delete"), "The path can't start with a dash.");
        runner.SawAnything.ShouldBeFalse();
    }

    [Fact]
    public void the_file_scripts_are_fixed_and_take_the_path_as_an_argument()
    {
        FileArgv.Read("a.txt").ShouldBe(["/bin/sh", "-c",
            """test -e "$1" || exit 44; test -f "$1" || exit 45; test -r "$1" || exit 46; stat -L -c %s -- "$1"; exec head -c "$2" -- "$1" """.TrimEnd(),
            "sh", "./a.txt", "1000001"]);
        FileArgv.Write("a/b.txt").ShouldBe(["/bin/sh", "-c", """mkdir -p -- "$(dirname -- "$1")" && cat > "$1" """.TrimEnd(), "sh", "./a/b.txt"]);
        FileArgv.List("src").ShouldBe(["/bin/sh", "-c",
            """test -e "$1" || exit 44; test -d "$1" || exit 45; exec find "$1" -mindepth 1 -maxdepth 1 -printf "%y\t%s\t%f\0" """.TrimEnd(),
            "sh", "./src"]);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a/../../x")]
    [InlineData("/etc/passwd")]
    [InlineData("a\0b")]
    public void file_argv_refuses_a_path_that_was_not_normalized(string path)
    {
        Should.Throw<ArgumentException>(() => FileArgv.Read(path));
        Should.Throw<ArgumentException>(() => FileArgv.Write(path));
        Should.Throw<ArgumentException>(() => FileArgv.List(path));
    }

    [Fact]
    public async Task reads_and_listings_never_ask_for_a_checkpoint()
    {
        var runner = new FakeRunner();
        runner.Answer(0, "2\nhi");
        await using var host = await Start(runner);
        var client = Client(host);

        (await client.GetAsync($"/v1/workspaces/{Key}/files?path=a.txt&checkpoint={Ckpt}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync($"/v1/workspaces/{Key}/entries?path=.&checkpoint={Ckpt}")).StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.Runs.Count.ShouldBe(2);
        runner.Runs.ShouldAllBe(r => r.Checkpoint == null);

        // Control: a write passes its checkpoint on.
        (await client.PutAsJsonAsync($"/v1/workspaces/{Key}/files?path=a.txt", new WriteFileRequest("hi", Ckpt))).StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.Runs.Last().Checkpoint.ShouldBe(Ckpt);
    }

    // ---- what comes back -------------------------------------------------------------------------------------

    [Fact]
    public async Task a_read_answers_the_text_and_its_size()
    {
        var runner = new FakeRunner();
        runner.Answer(0, "6\nhéllo");
        await using var host = await Start(runner);

        var content = await Client(host).GetFromJsonAsync<FileContent>($"/v1/workspaces/{Key}/files?path=a.txt");
        content.ShouldBe(new FileContent("héllo", 6, false, false));
        runner.OnlyRun.Argv.ShouldBe(FileArgv.Read("a.txt"));
        runner.OnlyRun.Timeout.ShouldBe(TimeSpan.FromSeconds(SandboxLimits.FileOperationSeconds + 15));
        // Room for the size line and one byte more than the largest file, so the largest file comes back whole.
        runner.OnlyRun.MaxOutputBytes.ShouldBeGreaterThanOrEqualTo(SandboxLimits.MaxFileBytes + 1 + 21);
    }

    [Fact]
    public async Task the_largest_file_comes_back_uncut_and_a_larger_one_cut()
    {
        var runner = new FakeRunner();
        var largest = new string('é', 499_999) + "ab";
        runner.Answer(0, $"{SandboxLimits.MaxFileBytes}\n{largest}");
        runner.Answer(0, $"5000000\n{largest}é");   // head stopped one character past the limit
        await using var host = await Start(runner);
        var client = Client(host);

        (await client.GetFromJsonAsync<FileContent>($"/v1/workspaces/{Key}/files?path=a.txt"))
            .ShouldBe(new FileContent(largest, SandboxLimits.MaxFileBytes, false, false));
        var cut = await client.GetFromJsonAsync<FileContent>($"/v1/workspaces/{Key}/files?path=b.txt");
        cut!.Cut.ShouldBeTrue();
        cut.Size.ShouldBe(5_000_000);
        cut.Text.ShouldBe(largest);
        Encoding.UTF8.GetByteCount(cut.Text).ShouldBeLessThanOrEqualTo(SandboxLimits.MaxFileBytes);
    }

    [Theory]
    [InlineData("ab\0cd")]
    [InlineData("ab�cd")]
    public async Task a_binary_file_is_marked_and_its_text_left_out(string bytes)
    {
        var runner = new FakeRunner();
        runner.Answer(0, $"5\n{bytes}");
        runner.Answer(0, "5\nabcde");
        await using var host = await Start(runner);
        var client = Client(host);

        (await client.GetFromJsonAsync<FileContent>($"/v1/workspaces/{Key}/files?path=a.bin")).ShouldBe(new FileContent("", 5, false, true));
        (await client.GetFromJsonAsync<FileContent>($"/v1/workspaces/{Key}/files?path=a.txt")).ShouldBe(new FileContent("abcde", 5, false, false));
    }

    [Theory]
    [InlineData("files", 44, 404, "There is nothing at that path.")]
    [InlineData("files", 45, 400, "That is not a file.")]
    [InlineData("files", 46, 400, "That file can't be read.")]
    [InlineData("entries", 44, 404, "There is nothing at that path.")]
    [InlineData("entries", 45, 400, "That is not a folder.")]
    public async Task the_scripts_exit_codes_become_answers(string route, int exit, int status, string title)
    {
        var runner = new FakeRunner();
        runner.Answer(exit);
        await using var host = await Start(runner);

        var response = await Client(host).GetAsync($"/v1/workspaces/{Key}/{route}?path=p");
        ((int)response.StatusCode).ShouldBe(status);
        (await Problem(response)).Title.ShouldBe(title);
    }

    [Fact]
    public async Task a_listing_is_sorted_by_name_and_complete()
    {
        var runner = new FakeRunner();
        runner.Answer(0, "d\t4096\tsrc\0f\t12\ta\tb.txt\0l\t7\tlink\0p\t0\tfifo\0f\t3\tnew\nline\0");
        await using var host = await Start(runner);

        var listing = await Client(host).GetFromJsonAsync<FileListing>($"/v1/workspaces/{Key}/entries?path=.");
        listing!.Cut.ShouldBeFalse();
        listing.Entries.ShouldBe([
            new FileEntry("a\tb.txt", "file", 12), new FileEntry("fifo", "other", 0), new FileEntry("link", "link", 7),
            new FileEntry("new\nline", "file", 3), new FileEntry("src", "dir", 4096)]);
        runner.OnlyRun.Argv.ShouldBe(FileArgv.List("."));
    }

    [Fact]
    public async Task a_listing_over_the_entry_cap_is_the_first_by_name_and_says_cut()
    {
        static string Records(int count) => string.Concat(Enumerable.Range(0, count).Reverse().Select(i => $"f\t1\tn{i:D5}\0"));
        var runner = new FakeRunner();
        runner.Answer(0, Records(SandboxLimits.MaxEntries + 5));
        runner.Answer(0, Records(SandboxLimits.MaxEntries));
        await using var host = await Start(runner);
        var client = Client(host);

        var capped = await client.GetFromJsonAsync<FileListing>($"/v1/workspaces/{Key}/entries?path=.");
        capped!.Cut.ShouldBeTrue();
        capped.Entries.Count.ShouldBe(SandboxLimits.MaxEntries);
        capped.Entries[0].Name.ShouldBe("n00000");
        capped.Entries[^1].Name.ShouldBe($"n{SandboxLimits.MaxEntries - 1:D5}");

        // Control: exactly at the cap is the whole folder.
        var full = await client.GetFromJsonAsync<FileListing>($"/v1/workspaces/{Key}/entries?path=.");
        full!.Cut.ShouldBeFalse();
        full.Entries.Count.ShouldBe(SandboxLimits.MaxEntries);
    }

    [Fact]
    public async Task a_listing_whose_output_was_cut_says_so_and_drops_the_partial_record()
    {
        var runner = new FakeRunner();
        runner.Answer(0, "f\t1\tb\0f\t1\ta\0f\t1\tpart", cut: true);
        await using var host = await Start(runner);

        var listing = await Client(host).GetFromJsonAsync<FileListing>($"/v1/workspaces/{Key}/entries?path=.");
        listing!.Cut.ShouldBeTrue();
        listing.Entries.ShouldBe([new FileEntry("a", "file", 1), new FileEntry("b", "file", 1)]);
    }

    [Fact]
    public async Task a_restore_passes_on_whether_to_replace_the_before_undo_copy()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        (await client.PostAsync($"/v1/workspaces/{Key}/checkpoints/{Ckpt}/restore?replaceCopy=true", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await client.PostAsync($"/v1/workspaces/{Key}/checkpoints/{Ckpt}/restore?replaceCopy=false", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        // A client from before the field asks nothing: the copy is kept.
        (await client.PostAsync($"/v1/workspaces/{Key}/checkpoints/{Ckpt}/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        runner.ReplaceCopy.ShouldBe([true, false, false]);
    }

    [Fact]
    public async Task a_restore_is_204_or_404()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        (await client.PostAsync($"/v1/workspaces/{Key}/checkpoints/{Ckpt}/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        runner.CheckpointExists = false;
        (await client.PostAsync($"/v1/workspaces/{Key}/checkpoints/{Ckpt}/restore", null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        runner.Restores.ShouldBe([(Key, Ckpt), (Key, Ckpt)]);
    }

    /// <summary>
    /// <c>/status</c> warns when the egress folder is not the sandbox user's or not mode 0700, naming the folder as the host sees it and what it
    /// is. A folder another user owns stands in as <c>/usr</c>. The control: the user's own folder at 0700 adds no warning.
    /// </summary>
    [Theory]
    [InlineData("its own, 0700 (control)", null)]
    [InlineData("its own, 0755", "it is the sandbox user's, mode 0755.")]
    [InlineData("another user's", "it is another user's, mode ")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task the_status_warns_when_the_egress_folder_is_not_0700_or_not_its_own(string row, string? expected)
    {
        var folder = row == "another user's" ? "/usr" : SandboxEgressArgs.NewFolder();
        if (row == "its own, 0755") File.SetUnixFileMode(folder, (UnixFileMode)Convert.ToInt32("755", 8));
        var runner = new FakeRunner { Status = new SandboxStatus("1.2.3", true, ["the runner's own"]) };
        await using var host = await Start(runner, egress: [.. SandboxEgressArgs.For(folder: folder), "--Sandbox:EgressDirectoryOnHost=/srv/egress"]);

        var status = await Client(host).GetFromJsonAsync<SandboxStatus>("/v1/status");

        if (expected is null)
        {
            status!.Warnings.ShouldBe(["the runner's own"]);
            return;
        }
        status!.Warnings.Count.ShouldBe(2);
        status.Warnings[0].ShouldBe("the runner's own");
        status.Warnings[1].ShouldStartWith("The workspace network folder /srv/egress should belong to the sandbox user and be mode 0700; " + expected);
        status.Warnings[1].ShouldEndWith(" Fix: chown and chmod 0700 /srv/egress");
    }

    [Fact]
    public async Task status_is_the_runners()
    {
        var runner = new FakeRunner { Status = new SandboxStatus("1.2.3", false, ["the image is missing"]) };
        await using var host = await Start(runner);

        var status = await Client(host).GetFromJsonAsync<SandboxStatus>("/v1/status");
        status!.Version.ShouldBe("1.2.3");
        status.ImagePresent.ShouldBeFalse();
        status.Warnings.ShouldBe(["the image is missing"]);
    }

    // ---- failures --------------------------------------------------------------------------------------------

    [Fact]
    public async Task a_runner_failure_is_a_500_that_quotes_nothing()
    {
        var logs = new CapturedLogs();
        var runner = new FakeRunner { Throws = new InvalidOperationException("SECRET-PATH") };
        await using var host = await Start(runner, logs);
        var client = Client(host);

        foreach (var call in new Func<Task<HttpResponseMessage>>[]
        {
            () => client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", null, 10)),
            () => client.GetAsync($"/v1/workspaces/{Key}/files?path=a.txt"),
            () => client.PutAsJsonAsync($"/v1/workspaces/{Key}/files?path=a.txt", new WriteFileRequest("hi")),
            () => client.GetAsync($"/v1/workspaces/{Key}/entries?path=."),
            () => client.PostAsync($"/v1/workspaces/{Key}/checkpoints/{Ckpt}/restore", null),
            () => client.GetAsync("/v1/status"),
            () => client.GetAsync($"/v1/workspaces/{Key}/exports?path=SECRET-PATH.png&max=10"),
        })
        {
            using var response = await call();
            response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
            var body = await response.Content.ReadAsStringAsync();
            body.ShouldNotContain("SECRET-PATH");
            JsonSerializer.Deserialize<ProblemBody>(body, JsonSerializerOptions.Web)!.Title.ShouldBe("The command could not be run.");
        }
        runner.Runs.Count.ShouldBe(5);
        logs.Entries.ShouldNotContain(e => e.Contains("SECRET-PATH"));
        logs.Entries.ShouldContain(e => e.Contains(nameof(InvalidOperationException)));   // control: the failure is logged, by type
    }

    [Fact]
    public async Task a_file_operation_that_runs_out_of_time_is_a_500()
    {
        var runner = new FakeRunner();
        runner.Answer(0, timedOut: true);
        runner.Answer((_, ct) => Task.FromCanceled<RunResult>(new CancellationToken(true)));
        await using var host = await Start(runner);
        var client = Client(host);

        foreach (var _ in new[] { 1, 2 })
        {
            var response = await client.GetAsync($"/v1/workspaces/{Key}/files?path=a.txt");
            response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
            (await Problem(response)).Title.ShouldBe("The file operation took too long.");
        }
    }

    [Theory]
    [InlineData("read", 35)]
    [InlineData("write", 35)]
    [InlineData("list", 35)]
    // A write that may make the checkpoint waits the checkpoint out in the same 35 s: with the fingerprint gone it
    // has no extra time of its own, and stays under the core's 58 s wait.
    [InlineData("checkpointed write", 35)]
    public async Task a_file_operation_the_runner_never_finishes_ends_at_its_deadline(string operation, int seconds)
    {
        var budget = TimeSpan.FromSeconds(seconds);
        var time = new ManualTime();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new FakeRunner();
        runner.Answer(async (_, ct) =>
        {
            ct.Register(() => fired.TrySetResult());
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);   // never answers on its own
            return new RunResult(0, "", "", RunEnd.Exited, false);
        });
        await using var host = await Start(runner, time: time);
        var client = Client(host);

        var call = operation switch
        {
            "read" => client.GetAsync($"/v1/workspaces/{Key}/files?path=a.txt"),
            "write" => client.PutAsJsonAsync($"/v1/workspaces/{Key}/files?path=a.txt", new WriteFileRequest("hi")),
            "checkpointed write" => client.PutAsJsonAsync($"/v1/workspaces/{Key}/files?path=a.txt", new WriteFileRequest("hi", Ckpt)),
            _ => client.GetAsync($"/v1/workspaces/{Key}/entries?path=."),
        };
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Control: just before the deadline nothing has fired.
        time.Advance(budget - TimeSpan.FromMilliseconds(1));
        await Task.Delay(50);
        fired.Task.IsCompleted.ShouldBeFalse();
        call.IsCompleted.ShouldBeFalse();

        time.Advance(TimeSpan.FromMilliseconds(1));
        await fired.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var response = await call.WaitAsync(TimeSpan.FromSeconds(10));
        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await Problem(response)).Title.ShouldBe("The file operation took too long.");
    }

    [Fact]
    public async Task nothing_logged_carries_the_command_or_the_token()
    {
        var logs = new CapturedLogs();
        var runner = new FakeRunner();
        runner.Answer(0, "MARKER-OUT");
        await using var host = await Start(runner, logs);
        var client = Client(host);

        (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo MARKER-123", "MARKER-STDIN", 10))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.PutAsJsonAsync($"/v1/workspaces/{Key}/files?path=MARKER-PATH.txt", new WriteFileRequest("MARKER-TEXT"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.OnRunRaw = _ => Raw(0, "10\nMARKER-BIN");
        (await client.GetAsync($"/v1/workspaces/{Key}/exports?path=MARKER-EXPORT.png&max=100")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await Client(host, "Bearer-less-MARKER-BADTOKEN").GetAsync("/v1/status")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        // Control: the capture works, and the run itself is logged, by workspace.
        logs.Entries.ShouldContain(e => e.Contains(Key));
        foreach (var secret in new[] { "MARKER", Token })
            logs.Entries.ShouldNotContain(e => e.Contains(secret), $"a log line carries {secret}");
    }

    // ---- export ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task export_argv_passes_each_segment_as_its_own_argument()
    {
        var runner = new FakeRunner { OnRunRaw = _ => Raw(0, "3\nabc") };
        await using var host = await Start(runner);

        using var response = await Client(host).GetAsync(Export("a b/c.png", 1_000));
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var argv = runner.OnlyRun.Argv;
        argv.Take(4).ShouldBe(["/usr/bin/python3", "-I", "-S", "-c"]);
        argv[5].ShouldBe("1000");
        argv.Skip(argv.Count - 2).ShouldBe(["a b", "c.png"]);
        argv.Count.ShouldBe(8, "the fixed script, the max and the two segments, from the workspace's root: nothing else");
        argv.ShouldNotContain(a => a.Contains("a b/c.png"), "the path is never passed whole");
        runner.OnlyRun.Stdin.ShouldBeNull();
        runner.OnlyRun.Checkpoint.ShouldBeNull();
        runner.OnlyRun.Timeout.ShouldBe(TimeSpan.FromSeconds(SandboxLimits.ExportSeconds));
        runner.OnlyRun.MaxOutputBytes.ShouldBe(21 + 1_000 + 1);
    }

    [Fact]
    public async Task an_export_answers_exactly_the_files_bytes()
    {
        byte[] bytes = [0x00, 0xFF, 0xFE, (byte)'\n', 0xC3, 0x28, 0x00, (byte)'x'];   // NULs, invalid UTF-8, a newline
        var runner = new FakeRunner { OnRunRaw = _ => Raw(0, [.. "8\n"u8, .. bytes]) };
        await using var host = await Start(runner);

        using var response = await Client(host).GetAsync(Export("pic.png"));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/octet-stream");
        response.Content.Headers.ContentLength.ShouldBe(8);
        (await response.Content.ReadAsByteArrayAsync()).ShouldBe(bytes);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("-rf")]
    [InlineData(".")]
    [InlineData("/etc/passwd")]
    [InlineData("")]
    public async Task export_refuses_bad_paths_before_running(string path)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        using var response = await Client(host).GetAsync(Export(path));
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        runner.SawAnything.ShouldBeFalse();
    }

    [Theory]
    [InlineData(44, 404, "There is nothing at that path.")]
    [InlineData(45, 400, "That is not a file.")]
    [InlineData(46, 400, "That file can't be read.")]
    [InlineData(47, 400, "That is a link. Links aren't followed: share the file itself.")]
    [InlineData(48, 400, "The file is larger than the most that can be shared.")]
    [InlineData(1, 500, "The file operation failed.")]
    public async Task export_maps_each_exit_code(int exit, int status, string title)
    {
        var runner = new FakeRunner { OnRunRaw = _ => Raw(exit) };
        await using var host = await Start(runner);

        using var response = await Client(host).GetAsync(Export("a.png"));
        ((int)response.StatusCode).ShouldBe(status);
        (await Problem(response)).Title.ShouldBe(title);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(11)]
    public async Task a_short_read_is_changed_not_a_truncated_file(int read)
    {
        var runner = new FakeRunner { OnRunRaw = _ => Raw(0, "10\n" + new string('x', read)) };
        await using var host = await Start(runner);
        var client = Client(host);

        using var response = await client.GetAsync(Export("a.png"));
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Problem(response)).Title.ShouldBe("The file changed while it was being shared. Try again.");

        // Control: the same size line with exactly its bytes is the file.
        runner.OnRunRaw = _ => Raw(0, "10\n" + new string('x', 10));
        (await client.GetByteArrayAsync(Export("a.png"))).Length.ShouldBe(10);
    }

    [Theory]
    [InlineData("10")]
    [InlineData("x\nabc")]
    [InlineData("")]
    public async Task an_export_without_a_size_line_is_a_500(string stdout)
    {
        var runner = new FakeRunner { OnRunRaw = _ => Raw(0, stdout) };
        await using var host = await Start(runner);

        using var response = await Client(host).GetAsync(Export("a.png"));
        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await Problem(response)).Title.ShouldBe("The file operation failed.");
    }

    [Fact]
    public async Task a_size_line_over_max_is_too_large_even_if_the_script_let_it_through()
    {
        var runner = new FakeRunner { OnRunRaw = _ => Raw(0, "11\n" + new string('x', 11)) };
        await using var host = await Start(runner);

        using var response = await Client(host).GetAsync(Export("a.png", max: 10));
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Problem(response)).Title.ShouldBe("The file is larger than the most that can be shared.");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("104857601")]
    [InlineData("abc")]
    [InlineData("1e3")]
    [InlineData(null)]
    public async Task export_max_out_of_range_is_refused(string? max)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        var url = $"/v1/workspaces/{Key}/exports?path=a.png" + (max is null ? "" : $"&max={Uri.EscapeDataString(max)}");
        using var response = await client.GetAsync(url);
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Problem(response)).Title.ShouldBe("The most to share must be between 1 and 104857600 bytes.");
        runner.SawAnything.ShouldBeFalse();

        // Control: both ends of the range reach the runner.
        runner.OnRunRaw = _ => Raw(0, "0\n");
        (await client.GetAsync(Export("a.png", 1))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync(Export("a.png", SandboxLimits.MaxExportBytes))).StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.Runs.Count.ShouldBe(2);
    }

    [Fact]
    public void the_export_cap_is_100_mib() => SandboxLimits.MaxExportBytes.ShouldBe(104_857_600);

    [Fact]
    public async Task an_export_that_runs_out_of_time_is_a_500()
    {
        var runner = new FakeRunner { OnRunRaw = _ => Raw(0, "3\nabc", timedOut: true) };
        await using var host = await Start(runner);

        using var response = await Client(host).GetAsync(Export("a.png"));
        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await Problem(response)).Title.ShouldBe("The file operation took too long.");
    }

    // ---- protocol 2: usage, stop, delete a workspace, delete checkpoints ---------------------------------------

    [Fact]
    public async Task status_reports_protocol_12()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        var status = await Client(host).GetFromJsonAsync<SandboxStatus>("/v1/status");
        status!.Protocol.ShouldBe(12);
        status.Protocol.ShouldBe(SandboxProtocol.Current);
    }

    [Fact]
    public async Task list_workspaces_returns_runner_keys_and_maps_errors()
    {
        var roomKey = WorkspaceKey.ForRoom(Guid.NewGuid());
        var personKey = WorkspaceKey.ForPerson(Guid.NewGuid(), "jules");
        var runner = new FakeRunner { Workspaces = [personKey, roomKey] };
        await using var host = await Start(runner);

        var list = await Client(host).GetFromJsonAsync<WorkspaceList>("/v1/workspaces");
        list!.Workspaces.ShouldBe([personKey, roomKey]);
        runner.ListWorkspacesCalls.ShouldBe(1);

        runner.Throws = new InvalidOperationException("boom");
        using var err = await Client(host).GetAsync("/v1/workspaces");
        err.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await Problem(err)).Title.ShouldBe(SandboxApi.CouldNotRun);
    }

    [Fact]
    public async Task with_no_backend_list_workspaces_is_refused_with_503()
    {
        var builder = SandboxHost.CreateBuilder([$"--Sandbox:Token={Token}", .. SandboxEgressArgs.For(), "--Sandbox:Backend=none"]);
        builder.Logging.ClearProviders();
        await using var host = await AlbaHost.For(builder, SandboxHost.Configure);

        using var response = await Client(host).GetAsync("/v1/workspaces");
        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().ShouldBe(BackendSelection.DisabledExplicit);
    }

    /// <summary>The wire names of protocol 4's fields, as the core reads them; a sandbox that says none of them sends them as null.</summary>
    [Fact]
    public async Task status_carries_isolation_the_reason_and_the_machines()
    {
        var runner = new FakeRunner
        {
            Status = new SandboxStatus("1.2.3", true, [], SandboxProtocol.Current, null, SandboxIsolation.MicroVm, "Every microVM check passed on this computer.", new RunningMachines(2, 4096)),
        };
        await using var host = await Start(runner);

        var json = await Client(host).GetStringAsync("/v1/status");

        json.ShouldContain("\"isolation\":\"microvm\"");
        json.ShouldContain("\"isolationReason\":\"Every microVM check passed on this computer.\"");
        json.ShouldContain("\"machines\":{\"count\":2,\"reservedMemoryMb\":4096}");
        var status = await Client(host).GetFromJsonAsync<SandboxStatus>("/v1/status");
        (status!.Isolation, status.IsolationReason, status.Machines).ShouldBe(("microvm", "Every microVM check passed on this computer.", new RunningMachines(2, 4096)));
    }

    /// <summary>
    /// The service built with <c>Sandbox:Backend=none</c>: its status says why workspace tools are off,
    /// with no image, and a run is answered 503 with the same sentence.
    /// </summary>
    [Fact]
    public async Task with_no_backend_status_says_why_and_a_run_is_refused()
    {
        var builder = SandboxHost.CreateBuilder([$"--Sandbox:Token={Token}", .. SandboxEgressArgs.For(), "--Sandbox:Backend=none"]);
        builder.Logging.ClearProviders();
        await using var host = await AlbaHost.For(builder, SandboxHost.Configure);

        var status = await Client(host).GetFromJsonAsync<SandboxStatus>("/v1/status");
        status!.Warnings.ShouldContain(BackendSelection.DisabledExplicit);
        (status.ImagePresent, status.Isolation, status.Protocol).ShouldBe((false, null, SandboxProtocol.Current));

        using var run = await Client(host).PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", null, 10));
        run.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await run.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().ShouldBe(BackendSelection.DisabledExplicit);
    }

    /// <summary>
    /// The service built under <c>auto</c> without <c>/dev/kvm</c>: selects the in-sandbox container runner,
    /// reports <see cref="SandboxIsolation.Containers"/>, and runs workspace commands end-to-end.
    /// </summary>
    [Fact]
    public async Task auto_without_kvm_runs_commands_in_container_backend()
    {
        var builder = SandboxHost.CreateBuilder([$"--Sandbox:Token={Token}", .. SandboxEgressArgs.For(), "--Sandbox:Backend=auto", "--Sandbox:KvmDevice=/nowhere/kvm"],
            (_, _) => Task.FromResult<string?>("The sandbox can't use /dev/kvm."));
        builder.Logging.ClearProviders();
        await using var host = await AlbaHost.For(builder, SandboxHost.Configure);

        var status = await Client(host).GetFromJsonAsync<SandboxStatus>("/v1/status");
        (status!.ImagePresent, status.Isolation, status.IsolationReason).ShouldBe((true, SandboxIsolation.Containers, BackendSelection.ContainerChosen));

        using var run = await Client(host).PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest("echo hi", null, 10));
        run.StatusCode.ShouldBe(HttpStatusCode.OK);
        var result = await run.Content.ReadFromJsonAsync<RunResult>();
        (result!.ExitCode, result.Stdout.Trim(), result.End).ShouldBe((0, "hi", RunEnd.Exited));
    }

    [Fact]
    public async Task the_new_routes_reach_the_runner_and_answer()
    {
        var runner = new FakeRunner { Usage = new WorkspaceUsage(3, 42, true) };
        await using var host = await Start(runner);
        var client = Client(host);

        var usage = await client.GetFromJsonAsync<WorkspaceUsage>($"/v1/workspaces/{Key}/usage");
        usage.ShouldBe(new WorkspaceUsage(3, 42, true));
        runner.Usages.ShouldHaveSingleItem().ShouldBe(Key);

        (await client.PostAsync($"/v1/workspaces/{Key}/stop", null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        runner.Stops.ShouldHaveSingleItem().ShouldBe(Key);

        (await client.DeleteAsync($"/v1/workspaces/{Key}")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        runner.Deletes.ShouldHaveSingleItem().ShouldBe(Key);

        var other = CheckpointId.ForTurn(Guid.Parse("00000000000000000000000000000001"));
        var undo = CheckpointId.BeforeUndoOf(Ckpt);
        (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/checkpoints/delete", new DeleteCheckpointsRequest([Ckpt, other, undo])))
            .StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var deleted = runner.CheckpointDeletes.ShouldHaveSingleItem();
        deleted.Workspace.ShouldBe(Key);
        deleted.Ids.ShouldBe([Ckpt, other, undo]);
    }

    [Fact]
    public async Task a_runner_that_fails_is_a_500_with_no_detail_on_each_new_route()
    {
        var runner = new FakeRunner { Throws = new InvalidOperationException("SECRET-ENGINE-TEXT") };
        await using var host = await Start(runner);
        var client = Client(host);

        foreach (var make in NewRoutes())
        {
            using var request = make();
            using var response = await client.SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError, $"{request.Method} {request.RequestUri}");
            var body = await response.Content.ReadAsStringAsync();
            body.ShouldContain(SandboxApi.CouldNotRun);
            body.ShouldNotContain("SECRET-ENGINE-TEXT");
        }
    }

    [Theory]
    [InlineData("x")]
    [InlineData("r-123")]
    [InlineData("..%2Fr-0123456789abcdef0123456789abcdef-jules")]
    [InlineData("p-0123456789abcdef0123456789abcdef")]
    public async Task a_bad_key_is_refused_on_each_new_route(string key)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        await ShouldBe400(client.GetAsync($"/v1/workspaces/{key}/usage"), "That is not a workspace key.");
        await ShouldBe400(client.PostAsync($"/v1/workspaces/{key}/stop", null), "That is not a workspace key.");
        await ShouldBe400(client.DeleteAsync($"/v1/workspaces/{key}"), "That is not a workspace key.");
        await ShouldBe400(client.PostAsJsonAsync($"/v1/workspaces/{key}/checkpoints/delete", new DeleteCheckpointsRequest([Ckpt])), "That is not a workspace key.");
        runner.SawAnything.ShouldBeFalse();
    }

    [Fact]
    public async Task more_than_500_checkpoint_ids_are_refused()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);
        List<string> Ids(int n) => [.. Enumerable.Range(0, n).Select(i => CheckpointId.ForTurn(new Guid(i, 0, 0, new byte[8])))];

        await ShouldBe400(client.PostAsJsonAsync($"/v1/workspaces/{Key}/checkpoints/delete", new DeleteCheckpointsRequest(Ids(501))), LifecycleProblems.TooManyIds);
        LifecycleProblems.TooManyIds.ShouldBe("At most 500 checkpoints can be deleted at once.");
        runner.SawAnything.ShouldBeFalse();

        // Control: 500 is the limit, not over it.
        (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/checkpoints/delete", new DeleteCheckpointsRequest(Ids(500)))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        runner.CheckpointDeletes.ShouldHaveSingleItem().Ids.Count.ShouldBe(500);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("")]
    [InlineData("0123456789ABCDEF0123456789abcdef")]
    [InlineData("undo-undo-0123456789abcdef0123456789abcdef")]
    public async Task a_checkpoint_id_that_is_not_one_is_refused(string bad)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        // One bad id among good ones refuses the whole call: nothing is deleted.
        await ShouldBe400(client.PostAsJsonAsync($"/v1/workspaces/{Key}/checkpoints/delete", new DeleteCheckpointsRequest([Ckpt, bad])), "That is not a checkpoint id.");
        runner.SawAnything.ShouldBeFalse();

        // Control: the good one alone is taken.
        (await client.PostAsJsonAsync($"/v1/workspaces/{Key}/checkpoints/delete", new DeleteCheckpointsRequest([Ckpt]))).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        runner.CheckpointDeletes.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_delete_checkpoints_call_with_no_body_or_no_ids_is_refused()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        await ShouldBe400(client.PostAsync($"/v1/workspaces/{Key}/checkpoints/delete", null), "The request has no body.");
        await ShouldBe400(client.PostAsync($"/v1/workspaces/{Key}/checkpoints/delete", new StringContent("{}", Encoding.UTF8, "application/json")), "The request has no body.");
        runner.SawAnything.ShouldBeFalse();
    }

    [Fact]
    public async Task each_new_route_needs_the_token()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        foreach (var auth in new[] { null, "Bearer wrong-token", "Bearer " + Token[..^1], Token, "Basic " + Token })
            foreach (var make in NewRoutes())
            {
                using var request = make();
                if (auth is not null) request.Headers.TryAddWithoutValidation("Authorization", auth);
                using var response = await host.Server.CreateClient().SendAsync(request);
                response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"{request.Method} {request.RequestUri} with '{auth}'");
                (await response.Content.ReadAsStringAsync()).ShouldBeEmpty();
            }
        runner.SawAnything.ShouldBeFalse();

        // Control: with the token, each is taken and reaches the runner.
        foreach (var make in NewRoutes())
        {
            using var request = make();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            using var response = await host.Server.CreateClient().SendAsync(request);
            ((int)response.StatusCode).ShouldBeLessThan(300, $"{request.Method} {request.RequestUri}");
        }
        (runner.Usages.Count + runner.Stops.Count + runner.Deletes.Count + runner.CheckpointDeletes.Count).ShouldBe(NewRoutes().Count);
    }

    // ---- the zip --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task zip_needs_the_token_and_a_valid_key()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        foreach (var auth in new[] { null, "Bearer wrong-token", "Bearer " + Token[..^1], Token, "Basic " + Token })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{Key}/zip");
            if (auth is not null) request.Headers.TryAddWithoutValidation("Authorization", auth);
            using var response = await host.Server.CreateClient().SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, $"with '{auth}'");
            (await response.Content.ReadAsStringAsync()).ShouldBeEmpty();
        }
        foreach (var key in new[] { "x", "r-123", "..%2Fr-0123456789abcdef0123456789abcdef-jules", "p-0123456789abcdef0123456789abcdef" })
            await ShouldBe400(Client(host).GetAsync($"/v1/workspaces/{key}/zip"), "That is not a workspace key.");
        runner.SawAnything.ShouldBeFalse();

        // Control: with the token and a valid key it is taken, and asks the runner how large the workspace is.
        using var taken = await Client(host).GetAsync($"/v1/workspaces/{Key}/zip");
        taken.StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.Usages.ShouldHaveSingleItem().ShouldBe(Key);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task a_zip_limit_under_1_stops_startup(string bytes)
    {
        var ex = await Should.ThrowAsync<Exception>(() => Start(new FakeRunner(), zipBytes: bytes));
        ex.ToString().ShouldContain("Sandbox:ZipBytes");

        // Control: 1 is enough, and a zip asks the script for at most that.
        var runner = new FakeRunner { Usage = new WorkspaceUsage(1, 1, false) };
        await using var host = await Start(runner, zipBytes: "1");
        (await Client(host).GetAsync($"/v1/workspaces/{Key}/zip")).Dispose();
        runner.OnlyRun.Argv[^1].ShouldBe("1");
    }

    [Fact]
    public async Task a_workspace_with_no_files_is_an_empty_zip_and_runs_nothing()
    {
        var runner = new FakeRunner { Usage = new WorkspaceUsage(0, 0, false) };
        await using var host = await Start(runner);

        using var response = await Client(host).GetAsync($"/v1/workspaces/{Key}/zip");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
        zip.Entries.ShouldBeEmpty();
        runner.Runs.ShouldBeEmpty();

        // Control: a count that was cut short may have missed files, so the zip runs.
        runner.Usage = new WorkspaceUsage(0, 0, true);
        (await Client(host).GetAsync($"/v1/workspaces/{Key}/zip")).Dispose();
        runner.Runs.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task a_workspace_over_the_most_is_refused_before_anything_is_zipped()
    {
        var runner = new FakeRunner { Usage = new WorkspaceUsage(1, SandboxLimits.MaxZipBytes + 1, false) };
        await using var host = await Start(runner);

        await ShouldBe400(Client(host).GetAsync($"/v1/workspaces/{Key}/zip"), LifecycleProblems.ZipTooLarge);
        runner.Runs.ShouldBeEmpty();

        // Control: exactly the most is zipped, by the fixed argv with the most as its one number, within the 600 s budget.
        runner.Usage = new WorkspaceUsage(1, SandboxLimits.MaxZipBytes, true);
        runner.OnRunStreamed = async (_, send, ct) =>
        {
            await send(new byte[] { 1, 2, 3 }, ct);
            return new StreamedRunEnd(0, RunEnd.Exited, 3);
        };
        using var response = await Client(host).GetAsync($"/v1/workspaces/{Key}/zip");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var spec = runner.OnlyRun;
        spec.Workspace.ShouldBe(Key);
        spec.Argv.ShouldBe(ZipArgv.For(SandboxLimits.MaxZipBytes));
        spec.Argv.ShouldBe(["/usr/bin/python3", "-I", "-S", "-c", ZipArgv.Script, "2147483648"]);
        spec.Stdin.ShouldBeNull();
        spec.Checkpoint.ShouldBeNull();
        spec.Timeout.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(SandboxLimits.ZipSeconds));
        spec.Timeout.ShouldBeGreaterThan(TimeSpan.FromSeconds(SandboxLimits.ZipSeconds - 30));
    }

    [Theory]
    [InlineData(ZipArgv.TooLarge, RunEnd.Exited, 400, LifecycleProblems.ZipTooLarge)]
    [InlineData(1, RunEnd.Exited, 500, SandboxApi.OperationFailed)]
    [InlineData(0, RunEnd.Exited, 500, SandboxApi.OperationFailed)]   // exit 0 with no bytes is not a zip
    [InlineData(137, RunEnd.OutOfMemory, 500, SandboxApi.OperationFailed)]
    [InlineData(-1, RunEnd.Lost, 500, SandboxApi.OperationFailed)]
    [InlineData(137, RunEnd.TimedOut, 500, SandboxApi.TookTooLong)]
    [InlineData(-1, RunEnd.NotStarted, 500, SandboxApi.TookTooLong)]
    public async Task a_zip_that_fails_before_its_first_byte_is_a_problem_answer(int exit, RunEnd end, int status, string title)
    {
        var runner = new FakeRunner
        {
            Usage = new WorkspaceUsage(1, 10, false),
            OnRunStreamed = (_, _, _) => Task.FromResult(new StreamedRunEnd(exit, end, 0)),
        };
        await using var host = await Start(runner);

        using var response = await Client(host).GetAsync($"/v1/workspaces/{Key}/zip");
        ((int)response.StatusCode).ShouldBe(status);
        (await Problem(response)).Title.ShouldBe(title);
    }

    [Theory]
    [InlineData(ZipArgv.TooLarge, RunEnd.Exited)]
    [InlineData(1, RunEnd.Exited)]
    [InlineData(137, RunEnd.OutOfMemory)]
    [InlineData(137, RunEnd.TimedOut)]
    [InlineData(0, RunEnd.Lost)]
    public async Task a_zip_that_fails_after_its_first_byte_breaks_the_connection(int exit, RunEnd end)
    {
        var runner = new FakeRunner
        {
            Usage = new WorkspaceUsage(1, 10, false),
            OnRunStreamed = async (_, send, ct) =>
            {
                await send("PK\u0003\u0004 the first bytes"u8.ToArray(), ct);
                return new StreamedRunEnd(exit, end, 22);
            },
        };
        await using var host = await Start(runner);

        using var response = await Client(host).GetAsync($"/v1/workspaces/{Key}/zip", HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        await Should.ThrowAsync<Exception>(() => response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task a_zip_whose_runner_throws_after_its_first_byte_breaks_the_connection()
    {
        var runner = new FakeRunner
        {
            Usage = new WorkspaceUsage(1, 10, false),
            OnRunStreamed = async (_, send, ct) =>
            {
                await send("PK\u0003\u0004"u8.ToArray(), ct);
                throw new InvalidOperationException("the engine went away");
            },
        };
        await using var host = await Start(runner);

        using var response = await Client(host).GetAsync($"/v1/workspaces/{Key}/zip", HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        await Should.ThrowAsync<Exception>(() => response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task a_zip_that_ends_well_is_every_byte_streamed_with_no_length()
    {
        var pieces = new[] { "PK\u0003\u0004 one "u8.ToArray(), "two "u8.ToArray(), "three"u8.ToArray() };
        var runner = new FakeRunner
        {
            Usage = new WorkspaceUsage(1, 10, false),
            OnRunStreamed = async (_, send, ct) =>
            {
                foreach (var piece in pieces) await send(piece, ct);
                return new StreamedRunEnd(0, RunEnd.Exited, pieces.Sum(p => p.Length));
            },
        };
        await using var host = await Start(runner);

        using var response = await Client(host).GetAsync($"/v1/workspaces/{Key}/zip", HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/zip");
        response.Content.Headers.ContentLength.ShouldBeNull();
        (await response.Content.ReadAsByteArrayAsync()).ShouldBe(pieces.SelectMany(p => p).ToArray());
    }

    // ---- protocol 3: the machine header ----------------------------------------------------------------------

    private static readonly string PersonKey = WorkspaceKey.ForPerson(Guid.Parse("00112233445566778899aabbccddeeff"), "agent");
    private static readonly string ScratchKey = WorkspaceKey.ForScratch(Guid.Parse("ffeeddccbbaa99887766554433221100"));

    /// <summary>The routes of <see cref="AllRoutes"/> and <see cref="NewRoutes"/> that name a workspace, for any key.</summary>
    private static List<Func<string, HttpRequestMessage>> RoutesFor() =>
    [
        key => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{key}/runs") { Content = JsonContent.Create(new RunRequest("echo hi", null, 10)) },
        key => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{key}/files?path=a.txt"),
        key => new HttpRequestMessage(HttpMethod.Put, $"/v1/workspaces/{key}/files?path=a.txt") { Content = JsonContent.Create(new WriteFileRequest("hi")) },
        key => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{key}/entries?path=."),
        key => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{key}/checkpoints/{Ckpt}/restore"),
        key => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{key}/exports?path=a.png&max=10"),
        key => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{key}/manifest"),
        key => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{key}/usage"),
        key => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{key}/stop"),
        key => new HttpRequestMessage(HttpMethod.Delete, $"/v1/workspaces/{key}"),
        key => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{key}/checkpoints/delete") { Content = JsonContent.Create(new DeleteCheckpointsRequest([Ckpt])) },
        key => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{key}/zip"),
    ];

    /// <summary>
    /// A value that is not exactly <c>n=0</c> or <c>n=1</c>, two of them, or any on a scratch workspace, is a 400 on every route that
    /// names a workspace, and nothing reaches the runner (not its flag either). The controls: the two good values on a person's and a
    /// room's key are not refused. (A header with an empty value is not a row: the in-memory test server drops it before the service sees it.)
    /// </summary>
    [Theory]
    [InlineData("n=2")]
    [InlineData("n=")]
    [InlineData("N=1")]
    [InlineData("n=01")]
    [InlineData("n=1,n=0")]
    [InlineData("yes")]
    [InlineData("n=1;x")]
    [InlineData("two")]
    [InlineData("scratch")]
    public async Task a_bad_or_misplaced_header_is_400(string row)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var (values, key, title) = row switch
        {
            "two" => (new[] { "n=1", "n=0" }, PersonKey, SandboxApi.BadMachineHeader),
            "scratch" => (new[] { "n=0" }, ScratchKey, SandboxApi.ScratchTakesNoMachineHeader),
            _ => (new[] { row }, PersonKey, SandboxApi.BadMachineHeader),
        };

        foreach (var make in RoutesFor())
        {
            using var request = make(key);
            foreach (var value in values) request.Headers.TryAddWithoutValidation(MachineHeader.Name, value);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            using var response = await host.Server.CreateClient().SendAsync(request);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, $"{request.Method} {request.RequestUri} with '{string.Join(" | ", values)}'");
            (await Problem(response)).Title.ShouldBe(title);
        }
        runner.SawAnything.ShouldBeFalse();
        runner.MachineFlags.ShouldBeEmpty();
        (runner.Runs.Count + runner.Restores.Count).ShouldBe(0);

        // Controls: the same routes with a good value on a key that may have one.
        foreach (var good in new[] { "n=0", "n=1" })
            foreach (var goodKey in new[] { PersonKey, Key })
            {
                using var request = RoutesFor()[7](goodKey);   // the usage: answered 200 with nothing set up
                request.Headers.TryAddWithoutValidation(MachineHeader.Name, good);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
                using var response = await host.Server.CreateClient().SendAsync(request);
                response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{good} on {goodKey}");
            }
    }

    /// <summary>
    /// A header with an empty value, which the in-memory test server drops before the service sees it, on a real Kestrel and over a raw
    /// socket: a 400, and the runner hears nothing. The control: <c>n=1</c> on the same socket is answered.
    /// </summary>
    [Fact]
    public async Task an_empty_header_value_is_400_on_a_real_server()
    {
        var runner = new FakeRunner();
        var builder = SandboxHost.CreateBuilder([$"--Sandbox:Token={Token}", .. SandboxEgressArgs.For()], b =>
        {
            b.Services.AddSingleton<ISandboxRunner>(runner);
            b.Logging.ClearProviders();
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        SandboxHost.Configure(app);
        await app.StartAsync();
        try
        {
            var port = new Uri(app.Urls.First()).Port;
            async Task<string> StatusLine(string headerLine)
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                await tcp.ConnectAsync("127.0.0.1", port);
                var stream = tcp.GetStream();
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"GET /v1/workspaces/{PersonKey}/usage HTTP/1.1\r\nHost: x\r\nAuthorization: Bearer {Token}\r\n{headerLine}\r\nConnection: close\r\n\r\n"));
                using var reader = new StreamReader(stream, Encoding.ASCII);
                return (await reader.ReadLineAsync())!;
            }

            (await StatusLine(MachineHeader.Name + ":")).ShouldContain(" 400 ");
            runner.MachineFlags.ShouldBeEmpty();
            runner.Usages.ShouldBeEmpty();
            (await StatusLine(MachineHeader.Name + ": n=1")).ShouldContain(" 200 ");
            runner.MachineFlags.ShouldHaveSingleItem().ShouldBe((PersonKey, true));
        }
        finally
        {
            await app.StopAsync();
        }
    }

    /// <summary>
    /// Every route that names a workspace hands the header's flag to the runner before its own call, whichever it is; no header hands
    /// it null (nothing said); a key that is not a key is the route's own 400 and the runner hears nothing. The status names no workspace.
    /// </summary>
    [Fact]
    public async Task every_route_for_a_workspace_hands_the_flag_to_the_runner()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        foreach (var (value, expected) in new (string? Value, bool? Flag)[] { ("n=1", true), ("n=0", false), (null, null) })
        {
            runner.MachineFlags.Clear();
            foreach (var key in new[] { PersonKey, Key })
                foreach (var make in RoutesFor())
                {
                    using var request = make(key);
                    if (value is not null) request.Headers.TryAddWithoutValidation(MachineHeader.Name, value);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
                    // Whatever the route answers with nothing set up is not the point: the runner heard the flag first.
                    using var response = await host.Server.CreateClient().SendAsync(request);
                }
            runner.MachineFlags.Count.ShouldBe(2 * RoutesFor().Count, $"every route, once ({value})");
            runner.MachineFlags.ShouldAllBe(f => f.Containers == expected, $"the flag for {value ?? "no header"}");
        }

        // No workspace, no flag; a scratch workspace without a header says nothing, and a key that is not one is left alone.
        runner.MachineFlags.Clear();
        using (var status = new HttpRequestMessage(HttpMethod.Get, "/v1/status"))
        {
            status.Headers.TryAddWithoutValidation(MachineHeader.Name, "n=1");
            status.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            (await host.Server.CreateClient().SendAsync(status)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        using (var scratch = RoutesFor()[0](ScratchKey))
        {
            scratch.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            (await host.Server.CreateClient().SendAsync(scratch)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        using (var notAKey = RoutesFor()[0]("not-a-key"))
        {
            notAKey.Headers.TryAddWithoutValidation(MachineHeader.Name, "n=1");
            notAKey.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
            (await host.Server.CreateClient().SendAsync(notAKey)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }
        runner.MachineFlags.ShouldBeEmpty();
    }

    // ---- helpers ---------------------------------------------------------------------------------------------

    private static List<Func<HttpRequestMessage>> AllRoutes() =>
    [
        () => new HttpRequestMessage(HttpMethod.Get, "/v1/status"),
        () => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{Key}/runs") { Content = JsonContent.Create(new RunRequest("echo hi", null, 10)) },
        () => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{Key}/files?path=a.txt"),
        () => new HttpRequestMessage(HttpMethod.Put, $"/v1/workspaces/{Key}/files?path=a.txt") { Content = JsonContent.Create(new WriteFileRequest("hi")) },
        () => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{Key}/entries?path=."),
        () => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{Key}/checkpoints/{Ckpt}/restore"),
        () => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{Key}/exports?path=a.png&max=10"),
        () => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{Key}/manifest"),
    ];

    private static List<Func<HttpRequestMessage>> NewRoutes() =>
    [
        () => new HttpRequestMessage(HttpMethod.Get, $"/v1/workspaces/{Key}/usage"),
        () => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{Key}/stop"),
        () => new HttpRequestMessage(HttpMethod.Delete, $"/v1/workspaces/{Key}"),
        () => new HttpRequestMessage(HttpMethod.Post, $"/v1/workspaces/{Key}/checkpoints/delete") { Content = JsonContent.Create(new DeleteCheckpointsRequest([Ckpt])) },
    ];

    private static Task<IAlbaHost> Start(FakeRunner runner, CapturedLogs? logs = null, string token = Token, TimeProvider? time = null,
        string? zipBytes = null, string[]? egress = null, string? manifestEntries = null, string? manifestMilliseconds = null,
        string? usageEntries = null, string? fingerprintEntries = null)
    {
        string[] args = [$"--Sandbox:Token={token}"];
        if (zipBytes is not null) args = [.. args, $"--Sandbox:ZipBytes={zipBytes}"];
        if (manifestEntries is not null) args = [.. args, $"--Sandbox:ManifestEntries={manifestEntries}"];
        if (manifestMilliseconds is not null) args = [.. args, $"--Sandbox:ManifestMilliseconds={manifestMilliseconds}"];
        if (usageEntries is not null) args = [.. args, $"--Sandbox:UsageEntries={usageEntries}"];
        if (fingerprintEntries is not null) args = [.. args, $"--Sandbox:FingerprintEntries={fingerprintEntries}"];
        args = [.. args, .. egress ?? SandboxEgressArgs.For()];
        var builder = SandboxHost.CreateBuilder(args, b =>
        {
            b.Services.AddSingleton<ISandboxRunner>(runner);
            if (time is not null) b.Services.AddSingleton(time);
            b.Logging.ClearProviders();
            if (logs is null) return;
            b.Logging.AddProvider(logs);
            b.Logging.SetMinimumLevel(LogLevel.Trace);
        });
        return AlbaHost.For(builder, SandboxHost.Configure);
    }

    private static HttpClient Client(IAlbaHost host, string? token = Token)
    {
        var client = host.Server.CreateClient();
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static RawRunResult Raw(int exitCode, byte[] stdout, bool timedOut = false) =>
        new(exitCode, stdout, "", timedOut ? RunEnd.TimedOut : RunEnd.Exited, false);

    private static RawRunResult Raw(int exitCode, string stdout = "", bool timedOut = false) =>
        Raw(exitCode, Encoding.UTF8.GetBytes(stdout), timedOut);

    private static string Export(string path, long max = 1_000) =>
        $"/v1/workspaces/{Key}/exports?path={Uri.EscapeDataString(path)}&max={max}";

    private static string PathElement(IReadOnlyList<string> argv) => argv.Skip(argv.IndexOf("sh", 1) + 1).First();

    private static async Task ShouldBe400(Task<HttpResponseMessage> call, string title)
    {
        using var response = await call;
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await Problem(response)).Title.ShouldBe(title);
    }

    private static async Task<ProblemBody> Problem(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ProblemBody>())!;

    private sealed record ProblemBody(string? Title, int? Status);

    /// <summary>Answers requests from a function, for fixtures that talk to a scripted old sandbox.</summary>
    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => answer(request, ct);
    }

    /// <summary>Keeps every formatted log message, scope and exception text the host writes.</summary>
    private sealed class CapturedLogs : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _entries = new();
        public IReadOnlyList<string> Entries => _entries.ToList();
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        private sealed class Logger(CapturedLogs logs, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                logs._entries.Enqueue($"scope {category}: {state}");
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                logs._entries.Enqueue($"{logLevel} {category}: {formatter(state, exception)}");
                if (exception is not null) logs._entries.Enqueue($"{logLevel} {category} exception: {exception}");
            }
        }
    }

    // ---- live preview ports & tcp tunnel ---------------------------------------------------------------------

    [Fact]
    public async Task preview_ports_and_tcp_tunnel_require_auth_and_validate_inputs()
    {
        var runner = new FakeRunner { Ports = new ListeningPorts([5173], true) };
        await using var host = await Start(runner);
        var scratch = WorkspaceKey.ForScratch(Guid.NewGuid());

        (await Client(host, null).GetAsync($"/v1/workspaces/{Key}/ports")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await Client(host, null).GetAsync($"/v1/workspaces/{Key}/tcp/5173")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        (await Client(host).GetAsync($"/v1/workspaces/{scratch}/ports")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Client(host).GetAsync($"/v1/workspaces/{Key}/tcp/3128")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await Client(host).GetAsync($"/v1/workspaces/{Key}/tcp/0")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        // Non-WebSocket GET to /tcp/{port} is rejected cleanly.
        (await Client(host).GetAsync($"/v1/workspaces/{Key}/tcp/5173")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var ok = await Client(host).GetFromJsonAsync<ListeningPorts>($"/v1/workspaces/{Key}/ports");
        ok.ShouldNotBeNull();
        ok.Running.ShouldBeTrue();
        ok.Ports.ShouldBe([5173]);
    }

    [Fact]
    public async Task tcp_tunnel_bridges_websocket_to_upstream_stream_and_maps_closed_port_to_502()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var wsClient = host.Server.CreateWebSocketClient();
        wsClient.ConfigureRequest = r => r.Headers.Authorization = $"Bearer {Token}";

        // Closed port -> 502 before accepting WebSocket.
        var closedEx = await Should.ThrowAsync<InvalidOperationException>(
            () => wsClient.ConnectAsync(new Uri(host.Server.BaseAddress, $"v1/workspaces/{Key}/tcp/5173"), default));
        closedEx.Message.ShouldContain("502");

        // Open upstream stream pair: echo server on other end of OS socket pair.
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var upstreamPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync();
            await using var ns = accepted.GetStream();
            var buf = new byte[64];
            var n = await ns.ReadAsync(buf);
            await ns.WriteAsync(buf.AsMemory(0, n));
        });

        runner.OnOpenTcp = async (_, port, ct) =>
        {
            port.ShouldBe(5173);
            var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, upstreamPort, ct);
            return client.GetStream();
        };

        try
        {
            using var ws = await wsClient.ConnectAsync(new Uri(host.Server.BaseAddress, $"v1/workspaces/{Key}/tcp/5173"), default);
            var payload = "hello-tunnel"u8.ToArray();
            await ws.SendAsync(payload, System.Net.WebSockets.WebSocketMessageType.Binary, true, default);
            var recv = new byte[64];
            var res = await ws.ReceiveAsync(recv, default);
            Encoding.UTF8.GetString(recv, 0, res.Count).ShouldBe("hello-tunnel");
            await serverTask;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task run_injects_validated_secret_environment_into_run_spec()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        var res = await client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest(
            "env",
            null,
            30,
            SecretEnvironment: new Dictionary<string, string>
            {
                ["PAPERLESS_TOKEN"] = "secret-abc",
                ["NAS_USERNAME"] = "jeff",
                ["NAS_PASSWORD"] = "secret-pw",
            }));
        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var spec = runner.OnlyRun;
        spec.ExtraEnvironment.ShouldNotBeNull();
        spec.ExtraEnvironment.ShouldContain("PAPERLESS_TOKEN=secret-abc");
        spec.ExtraEnvironment.ShouldContain("NAS_USERNAME=jeff");
        spec.ExtraEnvironment.ShouldContain("NAS_PASSWORD=secret-pw");
    }

    [Theory]
    [InlineData("PATH", "evil")]
    [InlineData("GIT_ASKPASS", "evil")]
    [InlineData("LD_PRELOAD", "/tmp/bad.so")]
    [InlineData("bad-name", "val")]
    [InlineData("MY_VAR", "has\0null")]
    public async Task run_rejects_reserved_or_invalid_secret_environment(string key, string value)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        var res = await client.PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest(
            "env",
            null,
            30,
            SecretEnvironment: new Dictionary<string, string> { [key] = value }));
        res.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        runner.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task run_rejects_secret_environment_on_scratch_workspace()
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);

        var scratchKey = WorkspaceKey.ForScratch(Guid.NewGuid());
        var res = await client.PostAsJsonAsync($"/v1/workspaces/{scratchKey}/runs", new RunRequest(
            "env",
            null,
            30,
            SecretEnvironment: new Dictionary<string, string> { ["API_TOKEN"] = "secret-abc" }));
        res.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).ShouldContain(SandboxApi.ScratchTakesNoSecrets);
        runner.Runs.ShouldBeEmpty();
    }

    // ---- code mode token (protocol 11) -----------------------------------------------------------------------

    [Theory]
    [InlineData("person")]
    [InlineData("room-shared")]
    [InlineData("room-legacy")]
    public async Task run_injects_code_mode_env_on_person_and_room_workspaces(string kind)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var client = Client(host);
        var wsKey = kind switch
        {
            "person" => WorkspaceKey.ForPerson(Guid.NewGuid(), "jules"),
            "room-shared" => WorkspaceKey.ForRoom(Guid.NewGuid()),
            _ => Key,
        };
        var token = "AbCdEf0123456789_-" + new string('x', 25); // 43 chars, base64url alphabet

        var res = await client.PostAsJsonAsync($"/v1/workspaces/{wsKey}/runs", new RunRequest(
            "echo ok", null, 30, CodeModeToken: token));
        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var spec = runner.OnlyRun;
        spec.ExtraEnvironment.ShouldNotBeNull();
        spec.ExtraEnvironment.ShouldContain($"{SandboxApi.CodeModeUrlEnvVar}={SandboxApi.CodeModeUrl}");
        spec.ExtraEnvironment.ShouldContain($"{SandboxApi.CodeModeTokenEnvVar}={token}");
    }

    [Fact]
    public async Task run_without_code_mode_token_omits_it_from_json_and_env()
    {
        var request = new RunRequest("echo ok", null, 30);
        JsonSerializer.Serialize(request).ShouldNotContain("CodeModeToken");
        request.ToString().ShouldNotContain("HasCodeModeToken");

        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var res = await Client(host).PostAsJsonAsync($"/v1/workspaces/{Key}/runs", request);
        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        runner.OnlyRun.ExtraEnvironment.ShouldBeNull();
    }

    [Theory]
    [InlineData("scratch")]
    [InlineData("mcp")]
    public async Task run_rejects_code_mode_token_on_non_workspace_keys(string kind)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);
        var wsKey = kind == "scratch"
            ? WorkspaceKey.ForScratch(Guid.NewGuid())
            : WorkspaceKey.ForMcp(Guid.NewGuid(), "github-mcp");
        var token = new string('a', SandboxLimits.CodeModeMinTokenLength);

        var res = await Client(host).PostAsJsonAsync($"/v1/workspaces/{wsKey}/runs", new RunRequest(
            "echo ok", null, 30, CodeModeToken: token));
        res.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadAsStringAsync();
        body.ShouldContain(SandboxApi.CodeModeRequiresWorkspace);
        body.ShouldNotContain(token);
        runner.Runs.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("too-short")]
    [InlineData("too-long")]
    [InlineData("space")]
    [InlineData("newline")]
    [InlineData("plus")]
    [InlineData("slash")]
    [InlineData("equals")]
    [InlineData("non-ascii")]
    public async Task run_rejects_malformed_code_mode_token_without_echoing_it(string kind)
    {
        var token = kind switch
        {
            "empty" => "",
            "too-short" => "short_secret_token_" + new string('a', 12), // 31 chars
            "too-long" => "long_secret_token__" + new string('b', 238), // 257 chars
            "space" => "tok_with_space_" + new string('a', 16) + " x",
            "newline" => "tok_with_nl____" + new string('a', 16) + "\nx",
            "plus" => "tok_with_plus__" + new string('a', 16) + "+x",
            "slash" => "tok_with_slash_" + new string('a', 16) + "/x",
            "equals" => "tok_with_eq____" + new string('a', 16) + "=x",
            _ => "tok_non_ascii__" + new string('a', 16) + "é",
        };
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        var res = await Client(host).PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest(
            "echo ok", null, 30, CodeModeToken: token));
        res.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadAsStringAsync();
        body.ShouldContain(SandboxApi.BadCodeModeToken);
        if (token.Length > 0) body.ShouldNotContain(token);
        runner.Runs.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(SandboxLimits.CodeModeMinTokenLength)]
    [InlineData(SandboxLimits.CodeModeMaxTokenLength)]
    public async Task run_accepts_code_mode_token_at_exact_length_bounds(int length)
    {
        var token = new string('Z', length - 2) + "_-";
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        var res = await Client(host).PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest(
            "echo ok", null, 30, CodeModeToken: token));
        res.StatusCode.ShouldBe(HttpStatusCode.OK);
        var env = runner.OnlyRun.ExtraEnvironment;
        env.ShouldNotBeNull();
        env.ShouldContain($"{SandboxApi.CodeModeTokenEnvVar}={token}");
    }

    [Fact]
    public void run_request_to_string_redacts_code_mode_token()
    {
        const string token = "super-secret-code-mode-token-0123456789abcdef";
        var request = new RunRequest("echo hi", null, 30, CodeModeToken: token);

        var printed = request.ToString();
        printed.ShouldContain("HasCodeModeToken = true");
        printed.ShouldNotContain(token);
        printed.ShouldNotContain("super-secret");
    }

    [Theory]
    [InlineData(SandboxApi.CodeModeUrlEnvVar, "http://evil.example")]
    [InlineData(SandboxApi.CodeModeTokenEnvVar, "spoofed-token-0123456789abcdef0123456789")]
    public async Task run_blocks_code_mode_env_var_spoofing_via_secret_environment(string key, string value)
    {
        var runner = new FakeRunner();
        await using var host = await Start(runner);

        var res = await Client(host).PostAsJsonAsync($"/v1/workspaces/{Key}/runs", new RunRequest(
            "env",
            null,
            30,
            SecretEnvironment: new Dictionary<string, string> { [key] = value }));
        res.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        runner.Runs.ShouldBeEmpty();
    }
}

file static class ListExtensions
{
    public static int IndexOf(this IReadOnlyList<string> list, string value, int start)
    {
        for (var i = start; i < list.Count; i++) if (list[i] == value) return i;
        return -1;
    }
}
