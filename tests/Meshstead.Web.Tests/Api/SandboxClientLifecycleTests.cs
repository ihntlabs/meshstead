using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meshstead.Messages;
using Meshstead.Sandbox.Protocol;
using Meshstead.Tools;
using Meshstead.Web.Lifecycle;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The core's client for the sandbox's lifecycle routes (usage, zip, stop, delete workspace, delete checkpoints) against a
/// stubbed sandbox: no network, no Podman. These pin what the core does with each answer the routes can give.
/// </summary>
public class SandboxClientLifecycleTests
{
    private const string Token = "lifecycle-test-token-0123456789abcdef0123456789";

    [Fact]
    public async Task usage_reads_the_sandboxs_answer()
    {
        var stub = new Stub((_, _) => Task.FromResult(Json("""{"files":3,"bytes":1234,"cut":true}""")));
        var client = Client(stub);

        var usage = await client.UsageAsync("w1", default);

        usage.ShouldBe(new WorkspaceUsage(3, 1234, true));
        var request = stub.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe(HttpMethod.Get);
        request.Uri.AbsolutePath.ShouldBe("/v1/workspaces/w1/usage");
        request.Authorization.ShouldBe("Bearer " + Token);
    }

    [Fact]
    public async Task a_status_without_a_protocol_field_is_a_sandbox_at_protocol_one()
    {
        // A sandbox from before the lifecycle routes sends no protocol at all: it must read as 1, never as the core's own.
        var client = Client(new Stub((_, _) => Task.FromResult(Json("""{"version":"old","imagePresent":true,"warnings":[]}"""))));

        var status = await client.StatusAsync(default);

        status.Protocol.ShouldBe(1);
        status.Protocol.ShouldBeLessThan(SandboxProtocol.Current);
        status.Version.ShouldBe("old");
    }

    [Fact]
    public async Task a_status_with_a_protocol_field_is_read_as_sent()
    {
        var client = Client(new Stub((_, _) => Task.FromResult(Json("""{"version":"new","imagePresent":true,"warnings":[],"protocol":2}"""))));

        (await client.StatusAsync(default)).Protocol.ShouldBe(2);
    }

    [Fact]
    public async Task a_usage_that_is_not_a_count_is_refused()
    {
        var client = Client(new Stub((_, _) => Task.FromResult(Json("""{"files":-1,"bytes":5,"cut":false}"""))));

        var refused = await Should.ThrowAsync<SandboxUnavailableException>(() => client.UsageAsync("w1", default));

        refused.Message.ShouldBe(SandboxClient.Refused);
    }

    public enum Route { Usage, Zip, Stop, DeleteWorkspace, DeleteCheckpoints }

    private static Task Call(ISandboxClient client, Route route) => route switch
    {
        Route.Usage => client.UsageAsync("w1", default),
        Route.Zip => client.ZipAsync("w1", default),
        Route.Stop => client.StopAsync("w1", default),
        Route.DeleteWorkspace => client.DeleteWorkspaceAsync("w1", default),
        Route.DeleteCheckpoints => client.DeleteCheckpointsAsync("w1", ["a", "b"], default),
        _ => throw new ArgumentOutOfRangeException(nameof(route)),
    };

    [Theory]
    [InlineData(Route.Usage, false)]
    [InlineData(Route.Zip, false)]
    [InlineData(Route.Stop, false)]
    [InlineData(Route.DeleteWorkspace, false)]
    [InlineData(Route.DeleteCheckpoints, false)]
    // The framework's own answer for a route that is not there can carry a problem body too.
    [InlineData(Route.Usage, true)]
    [InlineData(Route.Zip, true)]
    [InlineData(Route.Stop, true)]
    [InlineData(Route.DeleteWorkspace, true)]
    [InlineData(Route.DeleteCheckpoints, true)]
    public async Task a_sandbox_without_the_route_says_it_is_older(Route route, bool withProblemBody)
    {
        var client = Client(new Stub((_, _) => Task.FromResult(withProblemBody
            ? Problem(HttpStatusCode.NotFound, "Not Found")
            : new HttpResponseMessage(HttpStatusCode.NotFound))));

        var older = await Should.ThrowAsync<SandboxUnavailableException>(() => Call(client, route));

        older.Message.ShouldBe(SandboxClient.LifecycleUnsupported);
        older.ShouldNotBeOfType<WorkspaceTooLargeException>();
    }

    [Theory]
    [InlineData(Route.Usage)]
    [InlineData(Route.Zip)]
    [InlineData(Route.Stop)]
    [InlineData(Route.DeleteWorkspace)]
    [InlineData(Route.DeleteCheckpoints)]
    public async Task any_other_failure_is_a_refusal_not_an_older_sandbox(Route route)
    {
        var client = Client(new Stub((_, _) => Task.FromResult(Problem(HttpStatusCode.InternalServerError, "The operation could not run."))));

        var refused = await Should.ThrowAsync<SandboxUnavailableException>(() => Call(client, route));

        refused.Message.ShouldBe(SandboxClient.Refused);
    }

    [Theory]
    [InlineData(Route.Usage)]
    [InlineData(Route.Zip)]
    [InlineData(Route.Stop)]
    [InlineData(Route.DeleteWorkspace)]
    [InlineData(Route.DeleteCheckpoints)]
    public async Task a_sandbox_that_cannot_be_reached_is_unavailable_and_never_names_the_token(Route route)
    {
        var client = Client(new Stub((_, _) => throw new HttpRequestException($"connect failed, sent Bearer {Token}")));

        var down = await Should.ThrowAsync<SandboxUnavailableException>(() => Call(client, route));

        down.Message.ShouldBe(SandboxClient.CantBeReached);
        down.Message.ShouldNotContain(Token);
    }

    [Fact]
    public async Task stop_and_delete_use_their_routes_and_are_done_on_a_204()
    {
        var stub = new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));
        var client = Client(stub);

        await client.StopAsync("w 1", default);
        await client.DeleteWorkspaceAsync("w 1", default);

        stub.Requests.Select(r => (r.Method, r.Uri.AbsolutePath, r.Authorization)).ShouldBe(
        [
            (HttpMethod.Post, "/v1/workspaces/w%201/stop", "Bearer " + Token),
            (HttpMethod.Delete, "/v1/workspaces/w%201", "Bearer " + Token),
        ]);
    }

    [Fact]
    public async Task a_zip_over_the_limit_is_its_own_exception()
    {
        var client = Client(new Stub((_, _) => Task.FromResult(Problem(HttpStatusCode.BadRequest, LifecycleProblems.ZipTooLarge))));

        var tooLarge = await Should.ThrowAsync<WorkspaceTooLargeException>(() => client.ZipAsync("w1", default));

        tooLarge.Message.ShouldBe($"{SandboxClient.Refused} {LifecycleProblems.ZipTooLarge}");
    }

    [Fact]
    public async Task another_refusal_of_a_zip_is_not_the_too_large_exception()
    {
        var client = Client(new Stub((_, _) => Task.FromResult(Problem(HttpStatusCode.BadRequest, "Not a workspace key."))));

        var refused = await Should.ThrowAsync<SandboxUnavailableException>(() => client.ZipAsync("w1", default));

        refused.ShouldNotBeOfType<WorkspaceTooLargeException>();
        refused.Message.ShouldBe($"{SandboxClient.Refused} Not a workspace key.");
    }

    [Fact]
    public async Task the_zip_stream_is_the_bodys_and_disposing_it_releases_the_response()
    {
        var bytes = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
        var content = new Tracked(new MemoryStream(bytes));
        var stub = new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        var client = Client(stub);

        var zip = await client.ZipAsync("w1", default);

        content.Disposed.ShouldBeFalse("the body is still to be read");
        (await ReadAll(zip.Content)).ShouldBe(bytes);
        content.Disposed.ShouldBeFalse("reading it to the end is not disposing it");
        await zip.DisposeAsync();
        content.Disposed.ShouldBeTrue();
        var request = stub.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe(HttpMethod.Get);
        request.Uri.AbsolutePath.ShouldBe("/v1/workspaces/w1/zip");
    }

    [Fact]
    public async Task a_refused_zip_releases_the_response()
    {
        var content = new Tracked(new MemoryStream(Encoding.UTF8.GetBytes($$"""{"title":"{{LifecycleProblems.ZipTooLarge}}"}""")));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/problem+json");
        var client = Client(new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = content })));

        await Should.ThrowAsync<WorkspaceTooLargeException>(() => client.ZipAsync("w1", default));

        content.Disposed.ShouldBeTrue("a zip that was never handed out left its response open");
    }

    [Fact]
    public async Task the_zip_is_read_as_it_arrives_not_after_it_has_all_come()
    {
        var gate = new TaskCompletionSource();
        var client = Client(new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new Gated(gate.Task, [1, 2, 3, 4])) })));

        // With the whole body buffered first this would wait for the gate, which only opens below.
        var call = client.ZipAsync("w1", default);
        await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(10)));
        call.IsCompletedSuccessfully.ShouldBeTrue("the zip waited for the whole body");

        await using var zip = await call;
        gate.SetResult();
        (await ReadAll(zip.Content)).ShouldBe([1, 2, 3, 4]);
    }

    [Fact]
    public async Task a_zip_that_breaks_partway_fails_the_read_it_does_not_end_short()
    {
        // The sandbox aborts the connection once the 200 has gone: the body is bytes, then a broken transfer.
        var client = Client(new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(new BreaksAfter([1, 2, 3])) })));
        await using var zip = await client.ZipAsync("w1", default);

        using var copy = new MemoryStream();
        await Should.ThrowAsync<IOException>(() => zip.Content.CopyToAsync(copy));

        // What came before the break is what was read: a caller that kept it has a partial zip, and was told so.
        copy.ToArray().ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task six_hundred_checkpoint_ids_go_in_two_requests()
    {
        var ids = Enumerable.Range(0, 600).Select(i => $"c{i}").ToList();
        var bodies = new List<string>();
        var stub = new Stub(async (request, _) =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var client = Client(stub);

        await client.DeleteCheckpointsAsync("w1", ids, default);

        stub.Requests.Count.ShouldBe(2);
        stub.Requests.ShouldAllBe(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v1/workspaces/w1/checkpoints/delete");
        var sent = bodies.Select(b => JsonSerializer.Deserialize<DeleteCheckpointsRequest>(b, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Ids).ToList();
        sent.Select(s => s.Count).ShouldBe([500, 100]);
        sent.SelectMany(s => s).ShouldBe(ids);
    }

    [Fact]
    public async Task five_hundred_ids_are_one_request_and_none_are_none()
    {
        var stub = new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));
        var client = Client(stub);

        await client.DeleteCheckpointsAsync("w1", Enumerable.Range(0, 500).Select(i => $"c{i}").ToList(), default);
        stub.Requests.Count.ShouldBe(1);

        await client.DeleteCheckpointsAsync("w1", [], default);
        stub.Requests.Count.ShouldBe(1, "an empty list has nothing to delete");
    }

    [Fact]
    public async Task a_failed_first_request_stops_the_rest()
    {
        var stub = new Stub((_, _) => Task.FromResult(Problem(HttpStatusCode.InternalServerError, "The operation could not run.")));
        var client = Client(stub);

        await Should.ThrowAsync<SandboxUnavailableException>(
            () => client.DeleteCheckpointsAsync("w1", Enumerable.Range(0, 600).Select(i => $"c{i}").ToList(), default));

        stub.Requests.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(Route.Usage)]
    [InlineData(Route.Zip)]
    [InlineData(Route.Stop)]
    [InlineData(Route.DeleteWorkspace)]
    [InlineData(Route.DeleteCheckpoints)]
    public async Task a_fake_at_protocol_one_answers_each_lifecycle_call_as_the_client_does_for_an_older_sandbox(Route route)
    {
        var fake = new FakeSandbox { Protocol = 1 };
        fake.Files["w1"] = new() { ["a.txt"] = "x" };
        fake.Checkpoints["w1"] = new() { ["a"] = new() };

        var older = await Should.ThrowAsync<SandboxUnavailableException>(() => Call(fake, route));

        older.Message.ShouldBe(SandboxClient.LifecycleUnsupported);
        // Nothing happened: a sandbox without the route did not stop, delete or count anything.
        fake.Stopped.ShouldBeEmpty();
        fake.DeletedWorkspaces.ShouldBeEmpty();
        fake.DeletedCheckpoints.ShouldBeEmpty();
        fake.Files.ShouldContainKey("w1");
        fake.Checkpoints["w1"].ShouldContainKey("a");
        // The control: the same call at the core's protocol works.
        fake.Protocol = SandboxProtocol.Current;
        await Should.NotThrowAsync(() => Call(fake, route));
    }

    [Fact]
    public async Task a_fake_zip_can_break_after_some_bytes()
    {
        var fake = new FakeSandbox { ZipBreaksAfter = 3 };
        fake.Zips["w1"] = [1, 2, 3, 4, 5, 6];
        await using var zip = await fake.ZipAsync("w1", default);

        using var copy = new MemoryStream();
        await Should.ThrowAsync<IOException>(() => zip.Content.CopyToAsync(copy));

        copy.ToArray().ShouldBe([1, 2, 3]);

        // The control: without the setting the whole zip comes.
        fake.ZipBreaksAfter = null;
        await using var whole = await fake.ZipAsync("w1", default);
        (await ReadAll(whole.Content)).ShouldBe([1, 2, 3, 4, 5, 6]);
    }

    [Fact]
    public async Task list_workspaces_returns_keys_or_null_on_404_and_throws_on_503_or_null_body()
    {
        var k1 = WorkspaceKey.ForRoom(Guid.NewGuid());
        var k2 = WorkspaceKey.ForPerson(Guid.NewGuid(), "jules");
        var stub = new Stub((_, _) => Task.FromResult(Json(JsonSerializer.Serialize(new { workspaces = new[] { k1, k2 } }))));
        var client = Client(stub);

        var listed = await client.ListWorkspacesAsync(default);
        listed.ShouldBe([k1, k2]);
        var req = stub.Requests.ShouldHaveSingleItem();
        req.Method.ShouldBe(HttpMethod.Get);
        req.Uri.AbsolutePath.ShouldBe("/v1/workspaces");
        req.Authorization.ShouldBe("Bearer " + Token);

        var notFound = Client(new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        (await notFound.ListWorkspacesAsync(default)).ShouldBeNull();

        var noBackend = Client(new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("""{"error":"No backend configured."}""", Encoding.UTF8, "application/json"),
        })));
        var ex = await Should.ThrowAsync<SandboxUnavailableException>(() => noBackend.ListWorkspacesAsync(default));
        ex.Message.ShouldBe("No backend configured.");

        var missingList = Client(new Stub((_, _) => Task.FromResult(Json("{}"))));
        (await Should.ThrowAsync<SandboxUnavailableException>(() => missingList.ListWorkspacesAsync(default)))
            .Message.ShouldBe(SandboxClient.Refused);

        (await new NoSandboxClient().ListWorkspacesAsync(default)).ShouldBeNull();
    }

    private static async Task<byte[]> ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        return copy.ToArray();
    }

    private static SandboxClient Client(Stub stub)
    {
        var http = new HttpClient(stub, disposeHandler: false)
        {
            BaseAddress = new Uri("http://sandbox.test/"),
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return new SandboxClient(http, Options.Create(new SandboxOptions { Url = "http://sandbox.test/", Token = Token }), TimeProvider.System);
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Problem(HttpStatusCode status, string title) =>
        new(status)
        {
            Content = new StringContent($$"""{"title":"{{title}}","status":{{(int)status}}}""", Encoding.UTF8, "application/problem+json"),
        };

    private sealed record Seen(HttpMethod Method, Uri Uri, string? Authorization);

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public List<Seen> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(new Seen(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString()));
            return answer(request, ct);
        }
    }

    /// <summary>A body that records being disposed (the response disposes its content).</summary>
    private sealed class Tracked(Stream stream) : StreamContent(stream)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>A body that has nothing to give until the gate opens.</summary>
    private sealed class Gated(Task gate, byte[] bytes) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await gate.WaitAsync(ct);
            return await base.ReadAsync(buffer, ct);
        }
    }

    /// <summary>A body that gives its bytes, then a broken connection.</summary>
    private sealed class BreaksAfter(byte[] bytes) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var read = await base.ReadAsync(buffer, ct);
            return read == 0 ? throw new IOException("The response ended prematurely.") : read;
        }
    }
}

/// <summary>
/// The durable messages that remove or stop a workspace, through the real host and a <see cref="FakeSandbox"/>. A removal is
/// retried for a day while the sandbox can't be reached; a stop is tried once.
/// </summary>
[Collection("meshstead")]
public class SandboxClientLifecycleMessageTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    /// <summary>Sends the message and waits for its first attempt to end, a failure included.</summary>
    private async Task SendAsync(object message) =>
        await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected().SendMessageAndWaitAsync(message);

    /// <summary>
    /// Sends the message and waits for its first attempt to fail and be set aside for a retry. A tracked session would
    /// otherwise wait for the retry itself, a minute away, so it ends on the first <c>Requeued</c> event instead (bounded
    /// only to fail a test that never gets there). The retry must then be in the inbox, scheduled a minute out.
    /// </summary>
    private async Task<ITrackedSession> SendFailingAsync(object message)
    {
        var session = await f.Host.TrackActivity().Timeout(Wait).DoNotAssertOnExceptionsDetected()
            .WaitForCondition(new FirstRetry())
            .SendMessageAndWaitAsync(message);
        var admin = f.Host.GetRuntime().Storage.Admin;
        var until = DateTime.UtcNow + Wait;
        List<Envelope> scheduled;
        // The event is recorded as the retry is handed over; the inbox row follows.
        while ((scheduled = (await admin.AllIncomingAsync()).Where(e => e.Status == EnvelopeStatus.Scheduled).ToList()).Count == 0)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The failed attempt was never set aside for a retry.");
            await Task.Delay(25);
        }
        var retry = scheduled.ShouldHaveSingleItem();
        (retry.ScheduledTime!.Value - DateTimeOffset.UtcNow).ShouldBeInRange(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), "the first retry is a minute out");
        return session;
    }

    private sealed class FirstRetry : ITrackedCondition
    {
        private volatile bool _seen;
        public void Record(EnvelopeRecord record) { if (record.MessageEventType == MessageEventType.Requeued) _seen = true; }
        public bool IsCompleted() => _seen;
    }

    [Fact]
    public async Task an_older_sandbox_is_named_on_the_admin_page()
    {
        var fam = await f.FamilyAsync();
        f.Sandbox.Protocol = 1;

        var older = await AdminViewAsync(fam.Jeff);
        older.Reachable.ShouldBeTrue();
        older.Warnings.ShouldBe([SandboxClient.LifecycleUnsupported]);

        // The control: a sandbox at the core's protocol says nothing.
        f.Sandbox.Protocol = SandboxProtocol.Current;
        (await AdminViewAsync(fam.Jeff)).Warnings.ShouldBeEmpty();
    }

    private sealed record AdminView(bool Reachable, IReadOnlyList<string> Warnings);

    private async Task<AdminView> AdminViewAsync(Guid person)
    {
        var r = await f.Host.Scenario(s => { s.AsPerson(person); s.Get.Url("/api/admin/sandbox"); });
        return JsonSerializer.Deserialize<AdminView>(await r.ReadAsTextAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    [Fact]
    public async Task removing_a_workspace_is_retried_while_the_sandbox_is_down()
    {
        f.Sandbox.Down = true;
        var failed = await SendFailingAsync(new RemoveWorkspace("room-1"));
        f.Sandbox.DeletedWorkspaces.ShouldBeEmpty();

        // Wolverine times a scheduled retry by the wall clock, not by the host's TimeProvider: a minute later is played, not waited for.
        f.Sandbox.Down = false;
        await failed.PlayScheduledMessagesAsync(Wait);

        f.Sandbox.DeletedWorkspaces.ShouldBe(["room-1"]);
    }

    [Fact]
    public async Task removing_checkpoint_files_is_retried_while_the_sandbox_is_down()
    {
        f.Sandbox.Down = true;
        var failed = await SendFailingAsync(new RemoveCheckpointFiles("room-1", ["a", "b"]));
        f.Sandbox.DeletedCheckpoints.ShouldBeEmpty();

        f.Sandbox.Down = false;
        await failed.PlayScheduledMessagesAsync(Wait);

        f.Sandbox.DeletedCheckpoints.ShouldBe([("room-1", "a"), ("room-1", "b")]);
    }

    [Fact]
    public async Task removing_a_workspace_twice_succeeds_both_times()
    {
        f.Sandbox.Files["room-2"] = new() { ["a.txt"] = "x" };

        await SendAsync(new RemoveWorkspace("room-2"));
        f.Sandbox.Files.ContainsKey("room-2").ShouldBeFalse();
        // A usage call racing the first delete can leave an empty workspace behind: the message is sent again, and works.
        await SendAsync(new RemoveWorkspace("room-2"));

        f.Sandbox.DeletedWorkspaces.ShouldBe(["room-2", "room-2"]);
        f.Logs.Entries.ShouldNotContain(e => e.Contains("room-2") && e.StartsWith("Error"));
    }

    [Fact]
    public async Task a_stop_is_tried_once_and_a_failure_is_logged()
    {
        f.Sandbox.Down = true;
        await SendAsync(new StopWorkspace("room-3"));

        // No retry is waiting: a stop that failed is not tried again.
        (await f.Host.GetRuntime().Storage.Admin.AllIncomingAsync()).ShouldNotContain(e => e.Status == EnvelopeStatus.Scheduled);
        f.Sandbox.Stopped.ShouldBeEmpty();
        f.Logs.Entries.ShouldContain(e => e.StartsWith("Warning") && e.Contains("room-3") && e.Contains("will not be retried"));
    }

    [Fact]
    public async Task a_stop_that_works_stops_the_workspace()
    {
        await SendAsync(new StopWorkspace("room-4"));

        f.Sandbox.Stopped.ShouldBe(["room-4"]);
    }

    [Fact]
    public async Task the_last_failed_attempt_is_logged_with_the_workspace_key_and_goes_on_to_the_error_queue()
    {
        f.Sandbox.Down = true;
        var last = new Envelope { Attempts = WorkspaceRemoval.Retries.Length + 1 };
        var log = f.Host.Services.GetRequiredService<ILogger<RemoveWorkspace>>();

        var failure = await Should.ThrowAsync<SandboxUnavailableException>(
            () => RemoveWorkspaceHandler.Handle(new RemoveWorkspace("room-5"), f.Sandbox, last, log, default));

        // Rethrown, so the policy (out of retries) dead-letters it; and logged by the key, which nothing else would name.
        failure.Message.ShouldBe(FakeSandbox.Unavailable);
        f.Logs.Entries.ShouldContain(e => e.StartsWith("Error") && e.Contains("room-5") && e.Contains("error queue"));
    }

    [Fact]
    public async Task an_earlier_failed_attempt_is_not_logged_as_an_error()
    {
        f.Sandbox.Down = true;
        var log = f.Host.Services.GetRequiredService<ILogger<RemoveCheckpointFiles>>();

        for (var attempt = 1; attempt <= WorkspaceRemoval.Retries.Length; attempt++)
            await Should.ThrowAsync<SandboxUnavailableException>(() => RemoveCheckpointFilesHandler.Handle(
                new RemoveCheckpointFiles("room-6", ["a"]), f.Sandbox, new Envelope { Attempts = attempt }, log, default));

        f.Logs.Entries.ShouldNotContain(e => e.StartsWith("Error") && e.Contains("room-6"));
    }

    [Fact]
    public void the_retries_are_a_day_in_all()
    {
        WorkspaceRemoval.Retries.ShouldBe([
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10), TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(17)]);
    }
}
