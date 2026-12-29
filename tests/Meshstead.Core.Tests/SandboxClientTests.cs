using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Meshstead.Core.Tests.Egress;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Meshstead.Tools;

namespace Meshstead.Core.Tests;

public class SandboxClientTests
{
    private const string Token = "sandbox-token-0123456789-abcdefghijklmnop";
    private const string Workspace = "r-0123456789abcdef0123456789abcdef-jules";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>A handler that answers each request with a function and remembers what it was asked.</summary>
    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Uri, string? Authorization, string? Body)> Requests { get; } = [];
        /// <summary>The value of the machine header of each request, in the order of <see cref="Requests"/>; null where there was none.</summary>
        public List<string?> MachineHeaders { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var machine = request.Headers.TryGetValues(MachineHeader.Name, out var values) ? string.Join("|", values) : null;
            lock (Requests)
            {
                Requests.Add((request.Method, request.RequestUri!.PathAndQuery, request.Headers.Authorization?.ToString(), body));
                MachineHeaders.Add(machine);
            }
            return await answer(request, ct);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = JsonContent.Create(body, body.GetType(), options: Web) };

    private static HttpResponseMessage Problem(HttpStatusCode status, string title) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(new { title, status = (int)status }, Web), new MediaTypeHeaderValue("application/problem+json")) };

    private static SandboxClient Client(Stub stub, TimeProvider? time = null) =>
        new(new HttpClient(stub) { BaseAddress = new Uri("http://sandbox.test/"), Timeout = Timeout.InfiniteTimeSpan },
            Options.Create(new SandboxOptions { Url = "http://sandbox.test/", Token = Token }),
            time ?? TimeProvider.System);

    private static Stub Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) => new((r, _) => Task.FromResult(answer(r)));

    private static Stub Never() => new(async (_, ct) =>
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    });

    private static RunRequest Run(int seconds = 30) => new("echo hi", null, seconds);

    // ---------- Routes and the token ----------

    [Fact]
    public async Task the_token_rides_every_request()
    {
        var stub = Answering(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith("/runs") => Json(HttpStatusCode.OK, new RunResult(0, "", "", RunEnd.Exited, false)),
            var p when p.EndsWith("/entries") => Json(HttpStatusCode.OK, new FileListing([], false)),
            var p when p.EndsWith("/files") && r.Method == HttpMethod.Put => Json(HttpStatusCode.OK, new WriteFileResult(CheckpointState.None)),
            var p when p.EndsWith("/files") => Json(HttpStatusCode.OK, new FileContent("", 0, false, false)),
            var p when p.EndsWith("/restore") => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => Json(HttpStatusCode.OK, new SandboxStatus("1", true, [])),
        });
        var client = Client(stub);

        await client.RunAsync(Workspace, Run(), default);
        await client.ReadFileAsync(Workspace, "a.txt", default);
        await client.WriteFileAsync(Workspace, "a.txt", new WriteFileRequest("x"), default);
        await client.ListAsync(Workspace, ".", default);
        await client.RestoreAsync(Workspace, CheckpointId.ForTurn(Guid.NewGuid()), default);
        await client.StatusAsync(default);

        stub.Requests.Count.ShouldBe(6);
        stub.Requests.ShouldAllBe(r => r.Authorization == "Bearer " + Token);
    }

    [Fact]
    public async Task each_call_goes_to_its_route_with_its_body()
    {
        var checkpoint = CheckpointId.ForTurn(Guid.NewGuid());
        var stub = Answering(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith("/runs") => Json(HttpStatusCode.OK, new RunResult(3, "out", "err", RunEnd.TimedOut, true, CheckpointState.Created)),
            var p when p.EndsWith("/entries") => Json(HttpStatusCode.OK, new FileListing([new FileEntry("a b.txt", "file", 4)], true)),
            var p when p.EndsWith("/files") && r.Method == HttpMethod.Put => Json(HttpStatusCode.OK, new WriteFileResult(CheckpointState.Existing)),
            var p when p.EndsWith("/files") => Json(HttpStatusCode.OK, new FileContent("hello", 5, false, false)),
            var p when p.EndsWith("/restore") => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => Json(HttpStatusCode.OK, new SandboxStatus("1.2", true, ["warn"])),
        });
        var client = Client(stub);

        var run = await client.RunAsync(Workspace, new RunRequest("ls", "in", 45, checkpoint), default);
        run.ShouldBe(new RunResult(3, "out", "err", RunEnd.TimedOut, true, CheckpointState.Created));
        (await client.ReadFileAsync(Workspace, "dir/a b&c.txt", default)).ShouldBe(new FileContent("hello", 5, false, false));
        (await client.WriteFileAsync(Workspace, "n.txt", new WriteFileRequest("body", checkpoint), default)).Checkpoint.ShouldBe(CheckpointState.Existing);
        var listing = (await client.ListAsync(Workspace, "dir", default)).ShouldNotBeNull();
        listing.Cut.ShouldBeTrue();
        listing.Entries.ShouldBe([new FileEntry("a b.txt", "file", 4)]);
        (await client.RestoreAsync(Workspace, checkpoint, default)).ShouldBeTrue();
        var status = await client.StatusAsync(default);
        status.Version.ShouldBe("1.2");
        status.ImagePresent.ShouldBeTrue();
        status.Warnings.ShouldBe(["warn"]);

        var seen = stub.Requests;
        seen[0].Method.ShouldBe(HttpMethod.Post);
        seen[0].Uri.ShouldBe($"/v1/workspaces/{Workspace}/runs");
        JsonSerializer.Deserialize<RunRequest>(seen[0].Body!, Web).ShouldBe(new RunRequest("ls", "in", 45, checkpoint));
        seen[1].Method.ShouldBe(HttpMethod.Get);
        seen[1].Uri.ShouldBe($"/v1/workspaces/{Workspace}/files?path=dir%2Fa%20b%26c.txt");
        seen[2].Method.ShouldBe(HttpMethod.Put);
        seen[2].Uri.ShouldBe($"/v1/workspaces/{Workspace}/files?path=n.txt");
        JsonSerializer.Deserialize<WriteFileRequest>(seen[2].Body!, Web).ShouldBe(new WriteFileRequest("body", checkpoint));
        seen[3].Uri.ShouldBe($"/v1/workspaces/{Workspace}/entries?path=dir");
        seen[4].Method.ShouldBe(HttpMethod.Post);
        seen[4].Uri.ShouldBe($"/v1/workspaces/{Workspace}/checkpoints/{checkpoint}/restore");
        seen[5].Uri.ShouldBe("/v1/status");
    }

    // ---------- Not-found answers ----------

    [Fact]
    public async Task a_404_on_read_is_null_not_an_error()
    {
        var client = Client(Answering(_ => Problem(HttpStatusCode.NotFound, "There is nothing at that path.")));
        (await client.ReadFileAsync(Workspace, "nope.txt", default)).ShouldBeNull();
        (await client.ListAsync(Workspace, "nope", default)).ShouldBeNull();
    }

    [Fact]
    public async Task a_404_on_restore_is_false()
    {
        var client = Client(Answering(_ => Problem(HttpStatusCode.NotFound, "There is no such checkpoint.")));
        (await client.RestoreAsync(Workspace, CheckpointId.ForTurn(Guid.NewGuid()), default)).ShouldBeFalse();
    }

    [Fact]
    public async Task a_sandbox_from_before_manifests_has_none_and_one_that_is_down_says_so()
    {
        // A sandbox of protocol 4 has no manifest route: its 404 is "no manifest", not an error, and the turn is left unmeasured.
        (await Client(Answering(_ => new HttpResponseMessage(HttpStatusCode.NotFound))).ManifestAsync(Workspace, default)).ShouldBeNull();
        // One that answers but fails the walk says so: the change goes ahead, unmeasured.
        var manifest = new WorkspaceManifest([new ManifestEntry("file", 3, 1, 2, 420, "a.txt", null)], TooMany: false);
        var answered = await Client(Answering(_ => Json(HttpStatusCode.OK, manifest))).ManifestAsync(Workspace, default);
        answered.ShouldNotBeNull();
        answered.TooMany.ShouldBeFalse();
        answered.Entries.ShouldBe(manifest.Entries);
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(
            () => Client(Answering(_ => Problem(HttpStatusCode.InternalServerError, "x"))).ManifestAsync(Workspace, default));
        ex.Message.ShouldBe("The sandbox refused the request.");
    }

    [Fact]
    public async Task a_404_where_none_is_expected_is_a_refusal()
    {
        var client = Client(Answering(_ => Problem(HttpStatusCode.NotFound, "Something the sandbox said.")));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.RunAsync(Workspace, Run(), default));
        ex.Message.ShouldBe("The sandbox refused the request.");
    }

    // ---------- Failures become one of three messages ----------

    [Fact]
    public async Task a_400_carries_the_sandboxes_own_title()
    {
        var client = Client(Answering(_ => Problem(HttpStatusCode.BadRequest, "The command is too long.")));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.RunAsync(Workspace, Run(), default));
        ex.Message.ShouldBe("The sandbox refused the request. The command is too long.");
    }

    /// <summary>
    /// A 400 is the sandbox's own validation, structured so a caller can answer the request's badness instead of an outage: a
    /// <see cref="SandboxBadRequestException"/> carrying the title. It is still a <see cref="SandboxUnavailableException"/> with
    /// the same message, so every existing catch site sees exactly what it always did.
    /// </summary>
    [Fact]
    public async Task a_400_is_a_bad_request_exception_carrying_the_title()
    {
        var client = Client(Answering(_ => Problem(HttpStatusCode.BadRequest, ExportProblems.NotAFile)));
        var ex = await Should.ThrowAsync<SandboxBadRequestException>(() => client.ReadFileAsync(Workspace, "src", default));
        ex.Title.ShouldBe(ExportProblems.NotAFile);
        ex.Message.ShouldBe("The sandbox refused the request. " + ExportProblems.NotAFile);
        ex.ShouldBeAssignableTo<SandboxUnavailableException>();
    }

    /// <summary>A 400 without a usable title is not structured: a plain refusal, as before.</summary>
    [Fact]
    public async Task a_400_without_a_title_is_a_plain_refusal()
    {
        var client = Client(Answering(_ => Json(HttpStatusCode.BadRequest, new { notTitle = "x" })));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.ReadFileAsync(Workspace, "src", default));
        ex.ShouldNotBeOfType<SandboxBadRequestException>();
        ex.Message.ShouldBe("The sandbox refused the request.");
    }

    /// <summary>A machine that can't start for memory: the sandbox's 409 title reaches the agent as it is.</summary>
    [Fact]
    public async Task a_409_carries_the_sandboxes_own_title()
    {
        const string Title =
            "This machine can't start now: running machines already use 4096 MB of the 5000 MB the sandbox has, and it needs 2048 MB. It can start once another machine goes to sleep.";
        var client = Client(Answering(_ => Problem(HttpStatusCode.Conflict, Title)));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.RunAsync(Workspace, Run(), default));
        ex.Message.ShouldBe("The sandbox refused the request. " + Title);
    }

    /// <summary>A sandbox with no backend answers 503 with its sentence; the agent's tool result carries it as it is.</summary>
    [Fact]
    public async Task a_503_with_an_error_carries_the_sandboxes_sentence()
    {
        const string Sentence = "No KVM here (/dev/kvm is not given to the sandbox), so workspace tools are off. Meshstead runs everything else.";
        var client = Client(Answering(_ => Json(HttpStatusCode.ServiceUnavailable, new { error = Sentence })));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.RunAsync(Workspace, Run(), default));
        ex.Message.ShouldBe(Sentence);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.MovedPermanently)]
    public async Task any_other_status_is_a_plain_refusal_whatever_the_body_says(HttpStatusCode status)
    {
        var client = Client(Answering(_ => Problem(status, "Secret detail from the sandbox.")));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.RunAsync(Workspace, Run(), default));
        ex.Message.ShouldBe("The sandbox refused the request.");
    }

    private static HttpResponseMessage ProblemWithDetail(HttpStatusCode status, string title, string detail, bool? halfRestored = null) =>
        new(status)
        {
            Content = new StringContent(halfRestored is { } half
                ? JsonSerializer.Serialize(new { title, detail, status = (int)status, halfRestored = half }, Web)
                : JsonSerializer.Serialize(new { title, detail, status = (int)status }, Web), new MediaTypeHeaderValue("application/problem+json")),
        };

    private const string NothingRestored = "The checkpoint could not be restored; the workspace's files were not changed.";
    private const string HalfRestored = "The checkpoint was only partly put back: the workspace is half restored. Its state from before this restore is kept as checkpoint undo-0123456789abcdef0123456789abcdef; restore that to go back.";

    [Fact]
    public async Task a_restore_says_whether_to_replace_the_before_undo_copy()
    {
        var stub = Answering(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = Client(stub);
        var checkpoint = CheckpointId.ForTurn(Guid.NewGuid());

        await client.RestoreAsync(Workspace, checkpoint, replaceCopy: true, default);
        await client.RestoreAsync(Workspace, checkpoint, replaceCopy: false, default);
        await client.RestoreAsync(Workspace, checkpoint, default);

        // Asked only when wanted: a sandbox from before the field ignores it, and one without it keeps the copy.
        stub.Requests.Select(r => r.Uri).ShouldBe([
            $"/v1/workspaces/{Workspace}/checkpoints/{checkpoint}/restore?replaceCopy=true",
            $"/v1/workspaces/{Workspace}/checkpoints/{checkpoint}/restore",
            $"/v1/workspaces/{Workspace}/checkpoints/{checkpoint}/restore",
        ]);
    }

    [Fact]
    public async Task a_restore_that_changed_nothing_says_so()
    {
        var client = Client(Answering(_ => ProblemWithDetail(HttpStatusCode.InternalServerError, "The command could not be run.", NothingRestored, false)));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.RestoreAsync(Workspace, CheckpointId.ForTurn(Guid.NewGuid()), default));
        ex.Message.ShouldBe(NothingRestored);
        ex.ShouldNotBeOfType<RestoreIncompleteException>();
    }

    [Fact]
    public async Task a_restore_left_half_done_is_marked_by_the_sandbox_not_by_its_words()
    {
        var half = Client(Answering(_ => ProblemWithDetail(HttpStatusCode.InternalServerError, "The command could not be run.", HalfRestored, true)));
        var ex = await Should.ThrowAsync<RestoreIncompleteException>(() => half.RestoreAsync(Workspace, CheckpointId.ForTurn(Guid.NewGuid()), default));
        ex.Message.ShouldBe(HalfRestored);

        // Marked, with words the client won't pass on: still a half-done restore, in the client's own words.
        var unreadable = Client(Answering(_ => ProblemWithDetail(HttpStatusCode.InternalServerError, "x", "line one\nline two", true)));
        ex = await Should.ThrowAsync<RestoreIncompleteException>(() => unreadable.RestoreAsync(Workspace, CheckpointId.ForTurn(Guid.NewGuid()), default));
        ex.Message.ShouldBe("The restore stopped partway: the workspace's files are half put back.");

        // The same words without the mark are not taken for it.
        var unmarked = Client(Answering(_ => ProblemWithDetail(HttpStatusCode.InternalServerError, "x", HalfRestored)));
        (await Should.ThrowAsync<SandboxUnavailableException>(() => unmarked.RestoreAsync(Workspace, CheckpointId.ForTurn(Guid.NewGuid()), default)))
            .ShouldNotBeOfType<RestoreIncompleteException>();
    }

    [Fact]
    public async Task a_failed_restore_without_a_usable_detail_is_a_plain_refusal()
    {
        foreach (var answer in new Func<HttpRequestMessage, HttpResponseMessage>[]
        {
            _ => Problem(HttpStatusCode.InternalServerError, "The command could not be run."),
            _ => ProblemWithDetail(HttpStatusCode.InternalServerError, "x", "  "),
            _ => ProblemWithDetail(HttpStatusCode.InternalServerError, "x", "line one\nline two"),
            _ => ProblemWithDetail(HttpStatusCode.InternalServerError, "x", new string('a', 1000)),
            r => ProblemWithDetail(HttpStatusCode.InternalServerError, "x", $"failed with {r.Headers.Authorization!.Parameter}"),
            _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("<html>oops</html>") },
        })
        {
            var client = Client(Answering(answer));
            var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.RestoreAsync(Workspace, CheckpointId.ForTurn(Guid.NewGuid()), default));
            ex.Message.ShouldBe("The sandbox refused the request.");
            ex.ToString().ShouldNotContain(Token);
        }
    }

    [Fact]
    public async Task only_a_restore_passes_the_detail_through()
    {
        var client = Client(Answering(_ => ProblemWithDetail(HttpStatusCode.InternalServerError, "The command could not be run.", "Some detail.")));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.RunAsync(Workspace, Run(), default));
        ex.Message.ShouldBe("The sandbox refused the request.");
    }

    [Fact]
    public async Task a_200_that_is_not_the_expected_body_is_a_refusal()
    {
        var client = Client(Answering(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>not json</html>") }));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.StatusAsync(default));
        ex.Message.ShouldBe("The sandbox refused the request.");
    }

    [Fact]
    public async Task a_refused_connection_is_unreachable()
    {
        var client = Client(new Stub((_, _) => throw new HttpRequestException("Connection refused", new System.Net.Sockets.SocketException(111))));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.StatusAsync(default));
        ex.Message.ShouldBe("The sandbox can't be reached.");
    }

    [Fact]
    public async Task the_sandbox_token_never_reaches_an_exception()
    {
        // The sandbox (or something in front of it) echoes the Authorization header into a 500 body, and into a 400 title.
        var echoing = Client(Answering(r => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent($"upstream said: {r.Headers.Authorization}"),
        }));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => echoing.RunAsync(Workspace, Run(), default));
        ex.ToString().ShouldNotContain(Token);
        ex.ToString().ShouldNotContain("Bearer");

        var titled = Client(Answering(r => Problem(HttpStatusCode.BadRequest, $"Bad credentials: {r.Headers.Authorization!.Parameter}")));
        ex = await Should.ThrowAsync<SandboxUnavailableException>(() => titled.RunAsync(Workspace, Run(), default));
        ex.ToString().ShouldNotContain(Token);

        // The transport throws with the token in its message and in an inner exception's.
        var throwing = Client(new Stub((_, _) => throw new HttpRequestException($"failed with {Token}", new InvalidOperationException($"inner {Token}"))));
        ex = await Should.ThrowAsync<SandboxUnavailableException>(() => throwing.ReadFileAsync(Workspace, "a.txt", default));
        ex.ToString().ShouldNotContain(Token);
        ex.InnerException.ShouldBeNull();
    }

    // ---------- Deadlines ----------

    private static async Task<Task<T>> StartAndWaitUntilSent<T>(Stub stub, Func<Task<T>> call)
    {
        var task = call();
        // The stub has seen the request once it is recorded; the deadline timer was armed before that.
        var until = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            lock (stub.Requests) if (stub.Requests.Count > 0) break;
            if (DateTime.UtcNow > until) throw new TimeoutException("The client never sent the request.");
            await Task.Delay(5);
        }
        return task;
    }

    [Fact]
    public async Task a_slow_sandbox_is_too_long_not_a_hang()
    {
        var clock = new ManualTime();
        var stub = Never();
        var client = Client(stub, clock);

        var read = await StartAndWaitUntilSent(stub, () => client.ReadFileAsync(Workspace, "a.txt", default));
        clock.Advance(TimeSpan.FromSeconds(39));
        await Task.Delay(50);
        read.IsCompleted.ShouldBeFalse();

        clock.Advance(TimeSpan.FromSeconds(1));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
        ex.Message.ShouldBe("The sandbox took too long to answer.");
    }

    [Fact]
    public async Task a_manifest_has_15_seconds()
    {
        // The worst case: a first change waits out the sandbox's own 10 s manifest bound plus the answer's travel. 15 s is
        // the margin; past it the change goes ahead unmeasured rather than waiting for ever.
        var clock = new ManualTime();
        var stub = Never();
        var client = Client(stub, clock);

        var manifest = await StartAndWaitUntilSent(stub, () => client.ManifestAsync(Workspace, default));
        clock.Advance(TimeSpan.FromSeconds(14));
        await Task.Delay(50);
        manifest.IsCompleted.ShouldBeFalse();

        clock.Advance(TimeSpan.FromSeconds(1));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => manifest.WaitAsync(TimeSpan.FromSeconds(10)));
        ex.Message.ShouldBe("The sandbox took too long to answer.");
    }

    [Fact]
    public async Task a_restore_has_three_minutes()
    {
        const int seconds = 180;
        var clock = new ManualTime();
        var stub = Never();
        var client = Client(stub, clock);

        var restore = await StartAndWaitUntilSent(stub, () => client.RestoreAsync(Workspace, CheckpointId.ForTurn(Guid.NewGuid()), default));
        clock.Advance(TimeSpan.FromSeconds(seconds - 1));
        await Task.Delay(50);
        restore.IsCompleted.ShouldBeFalse();

        clock.Advance(TimeSpan.FromSeconds(1));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => restore.WaitAsync(TimeSpan.FromSeconds(10)));
        // A restore queued behind a snapshot may still finish after this: the words must allow for it, and the caller can tell.
        ex.Message.ShouldBe("This is taking longer than expected and may still finish. Check the files before trying again.");
        ex.ShouldBeOfType<RestoreTimedOutException>();
    }

    [Theory]
    [InlineData(30, 60)]
    [InlineData(200, 230)]
    public async Task a_runs_deadline_follows_its_timeout(int timeoutSeconds, int giveUpAt)
    {
        var clock = new ManualTime();
        var stub = Never();
        var client = Client(stub, clock);

        var run = await StartAndWaitUntilSent(stub, () => client.RunAsync(Workspace, Run(timeoutSeconds), default));
        // A 200 s run is not cut off where a fixed 40 s + 17 s deadline would have ended it.
        foreach (var at in new[] { 57, giveUpAt - 1 }.Where(t => t < giveUpAt).Distinct())
        {
            clock.Advance(TimeSpan.FromSeconds(at) - (clock.GetUtcNow() - new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero)));
            await Task.Delay(50);
            run.IsCompleted.ShouldBeFalse($"given up on at {at} s");
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        ex.Message.ShouldBe("The sandbox took too long to answer.");
    }

    [Fact]
    public async Task a_run_answered_inside_its_deadline_returns_its_result()
    {
        var clock = new ManualTime();
        var release = new TaskCompletionSource();
        var stub = new Stub(async (_, _) =>
        {
            await release.Task;
            return Json(HttpStatusCode.OK, new RunResult(0, "done", "", RunEnd.Exited, false));
        });
        var client = Client(stub, clock);

        var run = await StartAndWaitUntilSent(stub, () => client.RunAsync(Workspace, Run(200), default));
        clock.Advance(TimeSpan.FromSeconds(150));
        release.SetResult();
        (await run.WaitAsync(TimeSpan.FromSeconds(10))).Stdout.ShouldBe("done");
    }

    [Fact]
    public async Task a_run_asked_for_an_absurd_timeout_still_has_a_deadline()
    {
        var clock = new ManualTime();
        var stub = Never();
        var client = Client(stub, clock);

        var run = await StartAndWaitUntilSent(stub, () => client.RunAsync(Workspace, Run(int.MaxValue), default));
        clock.Advance(TimeSpan.FromSeconds(SandboxLimits.MaxTimeoutSeconds + 30));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        ex.Message.ShouldBe("The sandbox took too long to answer.");
    }

    // ---------- The machine header ----------

    private const string PersonWorkspace = "p-0123456789abcdef0123456789abcdef-agent";

    /// <summary>The flags a test host has: what each key says, every key asked recorded, or a lookup that throws.</summary>
    private sealed class Flags(Func<string, CancellationToken, Task<bool?>> answer) : IMachineFlags
    {
        public List<string> Asked { get; } = [];

        public Task<bool?> ForKeyAsync(string key, CancellationToken ct)
        {
            lock (Asked) Asked.Add(key);
            return answer(key, ct);
        }
    }

    /// <summary>The client as the host builds it: the handler in front of the stub, under the client's own base address.</summary>
    private static SandboxClient FlaggedClient(Stub stub, IMachineFlags flags, string baseAddress = "http://sandbox.test/", ILogger<MachineHeaderHandler>? log = null) =>
        new(new HttpClient(new MachineHeaderHandler(flags, log) { InnerHandler = stub }) { BaseAddress = new Uri(baseAddress), Timeout = Timeout.InfiniteTimeSpan },
            Options.Create(new SandboxOptions { Url = baseAddress, Token = Token }),
            TimeProvider.System);

    /// <summary>Every call of <see cref="ISandboxClient"/>, by method name, for any workspace. A method the interface gains must be added here.</summary>
    private static Dictionary<string, Func<ISandboxClient, string, Task>> EveryCall() => new()
    {
        [nameof(ISandboxClient.RunAsync)] = (c, w) => c.RunAsync(w, Run(), default),
        [nameof(ISandboxClient.ReadFileAsync)] = (c, w) => c.ReadFileAsync(w, "a.txt", default),
        [nameof(ISandboxClient.WriteFileAsync)] = (c, w) => c.WriteFileAsync(w, "a.txt", new WriteFileRequest("x"), default),
        [nameof(ISandboxClient.ListAsync)] = (c, w) => c.ListAsync(w, ".", default),
        [nameof(ISandboxClient.RestoreAsync)] = (c, w) => c.RestoreAsync(w, CheckpointId.ForTurn(Guid.NewGuid()), true, default),
        [nameof(ISandboxClient.ExportAsync)] = (c, w) => c.ExportAsync(w, "a.png", 10, default),
        [nameof(ISandboxClient.ManifestAsync)] = async (c, w) => await c.ManifestAsync(w, default),
        [nameof(ISandboxClient.UsageAsync)] = (c, w) => c.UsageAsync(w, default),
        [nameof(ISandboxClient.ZipAsync)] = (c, w) => c.ZipAsync(w, default),
        [nameof(ISandboxClient.StopAsync)] = (c, w) => c.StopAsync(w, default),
        [nameof(ISandboxClient.DeleteWorkspaceAsync)] = (c, w) => c.DeleteWorkspaceAsync(w, default),
        [nameof(ISandboxClient.DeleteCheckpointsAsync)] = (c, w) => c.DeleteCheckpointsAsync(w, [CheckpointId.ForTurn(Guid.NewGuid())], default),
        [nameof(ISandboxClient.ListPortsAsync)] = (c, w) => c.ListPortsAsync(w, default),
        [nameof(ISandboxClient.OpenTcpAsync)] = (c, w) => c.OpenTcpAsync(w, 5173, default),
        [nameof(ISandboxClient.EditFileAsync)] = (c, w) => c.EditFileAsync(w, "a.txt", new EditFileRequest("a", "b"), default),
        [nameof(ISandboxClient.SearchFilesAsync)] = (c, w) => c.SearchFilesAsync(w, new SearchFilesRequest(".", "a"), default),
        [nameof(ISandboxClient.StartProcessAsync)] = (c, w) => c.StartProcessAsync(w, new StartProcessRequest("echo hi"), default),
        [nameof(ISandboxClient.ListProcessesAsync)] = (c, w) => c.ListProcessesAsync(w, default),
        [nameof(ISandboxClient.GetProcessAsync)] = (c, w) => c.GetProcessAsync(w, "p-0123456789ab", 50, default),
        [nameof(ISandboxClient.SendProcessInputAsync)] = (c, w) => c.SendProcessInputAsync(w, "p-0123456789ab", new ProcessInputRequest("hi\n"), default),
        [nameof(ISandboxClient.KillProcessAsync)] = (c, w) => c.KillProcessAsync(w, "p-0123456789ab", default),
    };

    /// <summary>Row 4: a lookup that throws sends nothing: no request reaches the stub, and the error is the table's sentence, not the store's.</summary>
    [Fact]
    public async Task a_failed_lookup_sends_nothing()
    {
        var stub = Answering(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var flags = new Flags((_, _) => throw new InvalidOperationException("the database said: password=hunter2"));
        var log = new RecordingLogger<MachineHeaderHandler>();
        var client = FlaggedClient(stub, flags, log: log);

        foreach (var (name, call) in EveryCall())
        {
            var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => call(client, PersonWorkspace), name);
            ex.Message.ShouldBe("The agent's settings could not be read; nothing was run.", name);
            ex.Message.ShouldBe(MachineHeaderHandler.CouldNotRead);
            ex.InnerException.ShouldBeNull(name);
        }
        stub.Requests.ShouldBeEmpty();
        flags.Asked.Count.ShouldBe(EveryCall().Count, "the lookup was tried for every call");
        // Logged by the key and the exception's type; the store's own words are in no line.
        var lines = log.Lines.ToList();
        lines.Count.ShouldBe(flags.Asked.Count);
        lines.ShouldAllBe(l => l.Level == LogLevel.Warning && l.Message == $"Could not read the machine flag for {PersonWorkspace}: InvalidOperationException");
        log.Texts().ShouldNotContain(t => t.Contains("hunter2", StringComparison.Ordinal));

        // Control: with the lookup answering, the same calls are sent.
        var working = Answering(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await FlaggedClient(working, new Flags((_, _) => Task.FromResult<bool?>(false))).StopAsync(PersonWorkspace, default);
        working.Requests.ShouldHaveSingleItem();
    }

    /// <summary>A call given up on while the lookup waits is a cancellation, as it is while the request waits, not "the settings could not be read".</summary>
    [Fact]
    public async Task a_cancelled_lookup_is_a_cancellation()
    {
        var stub = Answering(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var started = new TaskCompletionSource();
        var flags = new Flags(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return false;
        });
        using var cancel = new CancellationTokenSource();

        var call = FlaggedClient(stub, flags).StopAsync(PersonWorkspace, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(10)));
        stub.Requests.ShouldBeEmpty();
    }

    /// <summary>
    /// Row 5: every route of <see cref="ISandboxClient"/> for a private key carries <c>Meshstead-Machine</c> with the agent's flag,
    /// whichever way the flag is, and the lookup is asked for exactly that key. The interface's methods are all in the table, so a new one
    /// cannot be left out. The status names no workspace and carries none.
    /// </summary>
    [Theory]
    [InlineData(true, "n=1")]
    [InlineData(false, "n=0")]
    public async Task every_route_for_a_private_key_carries_the_header(bool flag, string header)
    {
        var calls = EveryCall();
        typeof(ISandboxClient).GetMethods().Select(m => m.Name)
            .Where(n => n is not (nameof(ISandboxClient.StatusAsync) or nameof(ISandboxClient.ListWorkspacesAsync)))
            .Distinct().Order()
            .ShouldBe(calls.Keys.Order(), "a method of ISandboxClient is not in the table of calls");

        foreach (var (name, call) in calls)
        {
            // Whatever the sandbox answers is not the point; the request was sent.
            var stub = Answering(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
            var flags = new Flags((_, _) => Task.FromResult<bool?>(flag));
            var client = FlaggedClient(stub, flags);
            try { await call(client, PersonWorkspace); } catch (SandboxUnavailableException) { }
            stub.Requests.Count.ShouldBeGreaterThan(0, name);
            stub.MachineHeaders.ShouldAllBe(h => h == header, $"{name} did not carry the header");
            stub.Requests.ShouldAllBe(r => r.Uri.Contains("/v1/workspaces/" + PersonWorkspace), name);
            flags.Asked.ShouldAllBe(k => k == PersonWorkspace, name);
        }

        var status = Answering(_ => Json(HttpStatusCode.OK, new SandboxStatus("1", true, [])));
        var asked = new Flags((_, _) => Task.FromResult<bool?>(true));
        await FlaggedClient(status, asked).StatusAsync(default);
        status.MachineHeaders.ShouldHaveSingleItem().ShouldBeNull();
        asked.Asked.ShouldBeEmpty();

        var listStub = Answering(_ => Json(HttpStatusCode.OK, new WorkspaceList([])));
        var listAsked = new Flags((_, _) => Task.FromResult<bool?>(true));
        await FlaggedClient(listStub, listAsked).ListWorkspacesAsync(default);
        listStub.MachineHeaders.ShouldHaveSingleItem().ShouldBeNull();
        listAsked.Asked.ShouldBeEmpty();
    }

    /// <summary>A key with no flag (a room's, an agent not stored) sends no header; the client's base address may carry a path before the routes.</summary>
    [Fact]
    public async Task a_key_with_no_flag_sends_no_header_and_a_base_path_is_no_hindrance()
    {
        var stub = Answering(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        await FlaggedClient(stub, new Flags((_, _) => Task.FromResult<bool?>(null))).StopAsync(PersonWorkspace, default);
        stub.MachineHeaders.ShouldHaveSingleItem().ShouldBeNull();

        var prefixed = Answering(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var flags = new Flags((_, _) => Task.FromResult<bool?>(true));
        await FlaggedClient(prefixed, flags, "http://sandbox.test/sandbox/").StopAsync(PersonWorkspace, default);
        prefixed.Requests.ShouldHaveSingleItem().Uri.ShouldBe($"/sandbox/v1/workspaces/{PersonWorkspace}/stop");
        prefixed.MachineHeaders.ShouldHaveSingleItem().ShouldBe("n=1");
        flags.Asked.ShouldBe([PersonWorkspace]);
    }

    /// <summary>
    /// Task 6 row 4: a shared room's key carries the room's flag on every route, as a person's does: on when the flags say any agent of the
    /// room has containers, off when none does; the lookup is asked for exactly the room's key.
    /// </summary>
    [Theory]
    [InlineData(true, "n=1")]
    [InlineData(false, "n=0")]
    public async Task a_room_key_carries_the_flag_if_any_agent_has_it(bool flag, string header)
    {
        const string room = "r-0123456789abcdef0123456789abcdef-jules";
        foreach (var (name, call) in EveryCall())
        {
            var stub = Answering(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
            var flags = new Flags((key, _) => Task.FromResult<bool?>(key == room ? flag : null));
            try { await call(FlaggedClient(stub, flags), room); } catch (SandboxUnavailableException) { }
            stub.Requests.Count.ShouldBeGreaterThan(0, name);
            stub.MachineHeaders.ShouldAllBe(h => h == header, $"{name} did not carry the room's flag");
            flags.Asked.ShouldAllBe(k => k == room, name);
        }
    }

    // ---------- Protocol 7: the Git-transport preflight ----------

    private static readonly RunRequest GitRun = new("git fetch", null, 30, GitTransports: [new GitTransport("github", "github.com")]);

    private static Stub StatusThenRun(int protocol)
    {
        var stub = Answering(r => r.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, new SandboxStatus("1", true, [], protocol))
            : Json(HttpStatusCode.OK, new RunResult(0, "done", "", RunEnd.Exited, false)));
        return stub;
    }

    /// <summary>
    /// A run carrying Git transports is refused before any run request when the sandbox predates protocol 7: the client reads
    /// <c>/status</c> first, and a sandbox below 7 gets the fixed <c>GitUnsupported</c> sentence, never a silently-downgraded
    /// anonymous run. A sandbox so old its status names no protocol reads as 1, and is refused the same way.
    /// </summary>
    [Theory]
    [InlineData(6)]
    [InlineData(5)]
    [InlineData(1)]
    public async Task a_git_run_against_a_sandbox_below_7_is_refused_before_any_run_request(int protocol)
    {
        var stub = StatusThenRun(protocol);
        var client = Client(stub);

        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.RunAsync(Workspace, GitRun, default));
        ex.Message.ShouldBe("The sandbox is older than the core: update both to protocol 7 to use a connected Git provider.");
        ex.InnerException.ShouldBeNull();

        stub.Requests.ShouldHaveSingleItem().Uri.ShouldBe("/v1/status");
    }

    /// <summary>A sandbox whose status is old JSON (no protocol member at all) is below 7, and is refused the same way.</summary>
    [Fact]
    public async Task a_git_run_against_a_status_without_a_protocol_is_refused()
    {
        var stub = Answering(r => r.RequestUri!.AbsolutePath.EndsWith("/status", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"version":"1","imagePresent":true,"warnings":[]}""", new MediaTypeHeaderValue("application/json")) }
            : Json(HttpStatusCode.OK, new RunResult(0, "done", "", RunEnd.Exited, false)));
        var client = Client(stub);

        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => client.RunAsync(Workspace, GitRun, default));
        ex.Message.ShouldBe("The sandbox is older than the core: update both to protocol 7 to use a connected Git provider.");
        stub.Requests.ShouldHaveSingleItem().Uri.ShouldBe("/v1/status");
    }

    [Fact]
    public async Task a_git_run_against_protocol_7_reads_status_then_runs()
    {
        var stub = StatusThenRun(7);
        var client = Client(stub);

        var result = await client.RunAsync(Workspace, GitRun, default);
        result.Stdout.ShouldBe("done");

        // One status call, then the run; the descriptors ride the run's body.
        stub.Requests.Select(r => r.Uri).ShouldBe(["/v1/status", $"/v1/workspaces/{Workspace}/runs"]);
        var sent = JsonSerializer.Deserialize<RunRequest>(stub.Requests[1].Body!, Web)!;
        sent.GitTransports.ShouldBe([new GitTransport("github", "github.com")]);
    }

    [Fact]
    public async Task a_run_without_git_transports_makes_no_added_status_call()
    {
        var stub = StatusThenRun(7);
        var client = Client(stub);

        (await client.RunAsync(Workspace, Run(), default)).Stdout.ShouldBe("done");
        stub.Requests.ShouldHaveSingleItem().Uri.ShouldBe($"/v1/workspaces/{Workspace}/runs");
    }

    /// <summary>
    /// The preflight is the ordinary status call: a transport failure or timeout is the ordinary unavailable error and no run
    /// request follows - the client never continues anonymously past a sandbox it could not ask.
    /// </summary>
    [Fact]
    public async Task a_git_run_whose_status_cannot_be_read_sends_no_run()
    {
        var throwing = new Stub((_, _) => throw new HttpRequestException("Connection refused", new System.Net.Sockets.SocketException(111)));
        var refused = Client(throwing);
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => refused.RunAsync(Workspace, GitRun, default));
        ex.Message.ShouldBe("The sandbox can't be reached.");
        throwing.Requests.ShouldHaveSingleItem().Uri.ShouldBe("/v1/status");

        var clock = new ManualTime();
        var stub = Never();
        var client = Client(stub, clock);
        var timed = await StartAndWaitUntilSent(stub, () => client.RunAsync(Workspace, GitRun, default));
        clock.Advance(TimeSpan.FromSeconds(21));
        var tooLong = await Should.ThrowAsync<SandboxUnavailableException>(() => timed.WaitAsync(TimeSpan.FromSeconds(10)));
        tooLong.Message.ShouldBe("The sandbox took too long to answer.");
        // The status request went out; the run never did.
        stub.Requests.ShouldHaveSingleItem().Uri.ShouldBe("/v1/status");
    }

    // ---------- Cancellation ----------

    [Fact]
    public async Task cancelling_the_call_aborts_the_request()
    {
        var aborted = new TaskCompletionSource();
        var stub = new Stub(async (_, ct) =>
        {
            ct.Register(() => aborted.TrySetResult());
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var client = Client(stub);
        using var cancel = new CancellationTokenSource();

        var run = await StartAndWaitUntilSent(stub, () => client.RunAsync(Workspace, Run(), cancel.Token));
        aborted.Task.IsCompleted.ShouldBeFalse();
        cancel.Cancel();

        // The request the handler holds was aborted, so the sandbox sees the connection drop and stops the command.
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The core gave up: that is a cancellation, not "the sandbox is unavailable".
        await Should.ThrowAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
