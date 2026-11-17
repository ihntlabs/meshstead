using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Turns;
using Meshstead.Web.Lifecycle;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Wolverine;
using Wolverine.Tracking;
using Wolverine.Util;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// OpenTelemetry (README, "Observability"): what the host's tracer and meter providers hand an exporter, read through the
/// fixture's recorders, and that nothing is sent without <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>.
/// </summary>
[Collection("meshstead")]
public class TelemetryTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private const string ThreadTag = "thread.id";

    private static object? Tag(Activity span, string key) => span.GetTagItem(key);

    private static bool IsAbout(Activity span, Guid thread) => Tag(span, ThreadTag) is Guid id && id == thread;

    private static string? MessageType(Activity span) => Tag(span, "messaging.message_type") as string;

    /// <summary>Every piece of text a span would be exported with: its names, status, tags, events, links and baggage.</summary>
    private static IEnumerable<string> Everything(Activity span) =>
        new[] { span.DisplayName, span.OperationName, span.StatusDescription ?? "" }
            .Concat(span.TagObjects.SelectMany(Pair))
            .Concat(span.Events.SelectMany(e => new[] { e.Name }.Concat(e.Tags.SelectMany(Pair))))
            .Concat(span.Links.SelectMany(l => (l.Tags ?? []).SelectMany(Pair)))
            .Concat(span.Baggage.SelectMany(b => new[] { b.Key, b.Value ?? "" }));

    private static IEnumerable<string> Pair(KeyValuePair<string, object?> tag) => [tag.Key, Text(tag.Value)];

    private static string Text(object? value) => value switch
    {
        null => "",
        string s => s,
        IEnumerable many => string.Join("\n", many.Cast<object?>().Select(Text)),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    private static FakeStep Calling(params FakeCall[] calls) => new(Calls: calls);

    [Fact]
    public async Task a_thread_messages_span_carries_its_thread_id_and_none_of_the_chats_text()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["echo_tool"]);
        var said = "said-" + Guid.NewGuid().ToString("N");
        var toolResult = "tool-result-" + Guid.NewGuid().ToString("N");
        var reply = "reply-" + Guid.NewGuid().ToString("N");
        f.Model.Script(Calling(new FakeCall("c1", "echo_tool", $$"""{"text":"{{toolResult}}"}""")), new FakeStep(reply));

        using var recording = f.Spans.Record();
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, said);

        // The chat's three texts went through the turn: the person's words into the model, the tool's result back to it
        // (carried by ToolExecuted, a thread message), and the model's reply into the thread.
        f.Model.Calls[0].AllText().ShouldContain(t => t.Contains(said));
        f.Model.Calls[1].Everything().ShouldContain(t => t.Contains(toolResult));
        (await f.AgentMessagesAsync(fam.PJThread)).Select(m => m.Text).ShouldBe([reply]);

        // The person's message is also broadcast to open pages (BroadcastMessage, partitioned by thread, not a thread message).
        string[] expected = [typeof(RunTurn).ToMessageTypeName(), typeof(DecideNext).ToMessageTypeName(), typeof(ToolExecuted).ToMessageTypeName(),
            typeof(Meshstead.Web.Chat.BroadcastMessage).ToMessageTypeName()];
        // Both DecideNext steps: the reply comes from the second, so its span must be among those scanned.
        var decide = typeof(DecideNext).ToMessageTypeName();
        var spans = await recording.UntilAsync(
            s => expected.All(type => s.Any(span => IsAbout(span, fam.PJThread) && MessageType(span) == type))
                 && s.Count(span => IsAbout(span, fam.PJThread) && MessageType(span) == decide) >= 2,
            "the turn's thread messages' (both steps) and the broadcast's spans, tagged with the thread");

        spans.Where(s => s.Source.Name == "Wolverine").ShouldNotBeEmpty();
        foreach (var span in spans)
            foreach (var text in Everything(span))
            {
                text.ShouldNotContain(said, Case.Sensitive, $"span {span.DisplayName} carries what the person said");
                text.ShouldNotContain(toolResult, Case.Sensitive, $"span {span.DisplayName} carries the tool's result");
                text.ShouldNotContain(reply, Case.Sensitive, $"span {span.DisplayName} carries the model's reply");
                // Who posted: their sign-in name (the person's id, as the app's user names are, and as the test principal's
                // name is) and their display name. Wolverine's EnableRelayOfUserName would put the first on request spans.
                text.ShouldNotContain(fam.Jeff.ToString("N"), Case.Insensitive, $"span {span.DisplayName} carries the poster's user name");
                text.ShouldNotContain(fam.Jeff.ToString(), Case.Insensitive, $"span {span.DisplayName} carries the poster's id");
                text.ShouldNotContain("Jeff", Case.Sensitive, $"span {span.DisplayName} carries the poster's display name");
            }
    }

    /// <summary>
    /// A turn that acts for a job is found by the job's id (job.id, an opaque id like thread.id): its start, each of its steps,
    /// and the grant of a card it asked for, whose request is a person's tap and carries no job of its own.
    /// </summary>
    [Fact]
    public async Task a_job_turns_spans_carry_the_job_id()
    {
        var fam = await f.FamilyAsync(provider: "fake", tools: ["danger_tool"]);
        var job = Guid.NewGuid();
        f.Model.Script(Calling(new FakeCall("c1", "danger_tool", "{}")));
        f.Model.Reply = _ => "all done";

        using var recording = f.Spans.Record();
        await f.PostJobTriggerAsync(fam.PJThread, fam.Jeff, job, "Tidy up.");
        var asked = (await f.ThreadEventsAsync(fam.PJThread)).OfType<ApprovalRequested>().ShouldHaveSingleItem();
        await f.Host.TrackActivity().Timeout(TurnTestData.TrackingTimeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            await f.Host.Scenario(s =>
            {
                s.AsPerson(fam.Jeff);
                s.Post.Url($"/api/threads/{fam.PJThread}/approvals/{asked.TurnId}/{asked.CallId}/grant");
                s.StatusCodeShouldBe(204);
            })));
        f.Tools.Danger.Runs.ShouldBe(1);

        bool ForTheJob(Activity span) => Tag(span, "job.id") is Guid id && id == job;
        var run = typeof(RunTurn).ToMessageTypeName();
        var decide = typeof(DecideNext).ToMessageTypeName();
        await recording.UntilAsync(
            s => s.Any(span => MessageType(span) == run && ForTheJob(span))
                 && s.Count(span => MessageType(span) == decide && ForTheJob(span)) >= 2
                 && s.Any(span => span.Kind == ActivityKind.Server && (Tag(span, "http.route") as string)?.Contains("approvals") == true && ForTheJob(span)),
            "the job turn's start, both its steps and the grant's request, each tagged with the job");
    }

    /// <summary>
    /// A request that fails with an unhandled exception (the store refuses the delete's record, a 500): its span is an error,
    /// with no exception event and none of the exception's message. ASP.NET Core's instrumentation records them only with
    /// <c>RecordException</c>, which stays off.
    /// </summary>
    [Fact]
    public async Task a_failed_requests_span_carries_no_exception_message()
    {
        var fam = await f.FamilyAsync();
        f.CommitFailure.ArmInsert(o => o is ThreadDeletion);
        using var recording = f.Spans.Record();

        await f.Host.Scenario(s => { s.AsPerson(fam.Jeff); s.Delete.Url($"/api/threads/{fam.GThread}"); s.StatusCodeShouldBe(500); });

        bool IsTheDelete(Activity span) => span.Kind == ActivityKind.Server && (string?)Tag(span, "http.route") == "/api/threads/{threadId}"
            && (string?)Tag(span, "http.request.method") == "DELETE";
        var spans = await recording.UntilAsync(s => s.Any(IsTheDelete), "the failed request's span");
        var request = spans.Single(IsTheDelete);
        Tag(request, "http.response.status_code").ShouldBe(500);
        Tag(request, "error.type").ShouldBe(typeof(InvalidOperationException).FullName);
        request.Events.Select(e => e.Name).ShouldNotContain("exception");
        foreach (var span in spans)
            Everything(span).ShouldAllBe(text => !text.Contains("the store refused"), $"span {span.DisplayName} carries the exception's message");
    }

    /// <summary>
    /// The app's process turns HttpClient's trace-context headers off from its start (the csproj's runtime option), so even a
    /// handler made before the host registers telemetry sends none. A test host runs in the test's process, which does not
    /// carry the option; <see cref="a_call_out_made_inside_a_span_sends_no_trace_context"/> covers it there.
    /// </summary>
    [Fact]
    public void the_apps_process_starts_with_http_trace_propagation_off()
    {
        using var config = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Meshstead.Web.runtimeconfig.json")));
        config.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties")
            .GetProperty("System.Net.Http.EnableActivityPropagation").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task a_requests_span_keeps_its_route_and_status_but_not_its_path_query_or_user_agent()
    {
        var probe = "probe-" + Guid.NewGuid().ToString("N");
        using var recording = f.Spans.Record();

        await f.Host.Scenario(s =>
        {
            s.Get.Url($"/health?{probe}=1");
            s.WithRequestHeader("User-Agent", probe);
            s.StatusCodeShouldBe(200);
        });

        var spans = await recording.UntilAsync(s => s.Any(span => span.Kind == ActivityKind.Server && (string?)Tag(span, "http.route") == "/health"),
            "the request's span");
        var request = spans.Single(span => span.Kind == ActivityKind.Server && (string?)Tag(span, "http.route") == "/health");
        Tag(request, "http.request.method").ShouldBe("GET");
        Tag(request, "http.response.status_code").ShouldBe(200);
        Tag(request, "url.path").ShouldBeNull();
        Tag(request, "url.query").ShouldBeNull();
        Tag(request, "user_agent.original").ShouldBeNull();
        Everything(request).ShouldAllBe(text => !text.Contains(probe));
    }

    /// <summary>
    /// A delete whose erase cannot commit: its <see cref="DeleteThread"/> fails at the commit and is set aside for a retry (a
    /// minute away, wiped before it runs). The failed attempt's span is an error naming the exception's type, with no
    /// exception event: that event would carry the exception's message and stack, and a message can hold private text.
    /// </summary>
    [Fact]
    public async Task a_failed_attempts_span_names_the_exceptions_type_and_records_no_exception()
    {
        var thread = Guid.NewGuid();
        await using (var s = f.Host.DocumentStore().LightweightSession())
        {
            s.Store(new ThreadDeletion { Id = thread, OrgId = Guid.NewGuid(), RoomId = Guid.NewGuid(), RequestedBy = Guid.NewGuid(), RequestedAt = f.Clock.GetUtcNow() });
            await s.SaveChangesAsync();
        }
        f.CommitFailure.ArmUpdate(o => o is ThreadDeletion { CompletedAt: not null });

        using var recording = f.Spans.Record();
        await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).DoNotAssertOnExceptionsDetected().WaitForCondition(new FirstRetry())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus => await bus.PublishAsync(new DeleteThread(thread))));

        var spans = await recording.UntilAsync(s => s.Any(span => IsAbout(span, thread) && span.Status == ActivityStatusCode.Error),
            "the failed attempt's span");
        var failed = spans.First(span => IsAbout(span, thread) && span.Status == ActivityStatusCode.Error);
        failed.StatusDescription.ShouldBe(nameof(ThreadEraseFailedException));
        spans.SelectMany(span => span.Events).Select(e => e.Name).ShouldNotContain("exception");
        foreach (var span in spans)
            Everything(span).ShouldAllBe(text => !text.Contains("the store refused"), $"span {span.DisplayName} carries the exception's message");
    }

    private sealed class FirstRetry : ITrackedCondition
    {
        private volatile bool _seen;
        public void Record(EnvelopeRecord record) { if (record.MessageEventType == MessageEventType.Requeued) _seen = true; }
        public bool IsCompleted() => _seen;
    }

    [Fact]
    public async Task without_an_endpoint_nothing_is_sent()
    {
        var fam = await f.FamilyAsync(provider: "fake");
        await f.PostAndWaitAsync(fam.Jeff, fam.PJThread, "hi");

        // Hand everything collected so far to the exporters there are: an OTLP exporter would send now.
        f.Host.Services.GetRequiredService<TracerProvider>().ForceFlush(5000);
        f.Host.Services.GetRequiredService<MeterProvider>().ForceFlush(5000);

        Telemetry.Exports(f.Host.Services.GetRequiredService<IConfiguration>()).ShouldBeFalse();
        f.Otlp.Requests.ShouldBe(0);
    }

    /// <summary>
    /// A model call or a <c>web_fetch</c> runs inside a handler's span. HttpClient sends the current span's trace context to
    /// whoever it calls unless the process says not to; the host says not to, so a provider or a page sees no trace id.
    /// </summary>
    [Fact]
    public async Task a_call_out_made_inside_a_span_sends_no_trace_context()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var span = new Activity("inside a handler").Start();
        using var client = new HttpClient();
        var sending = client.GetAsync($"http://127.0.0.1:{port}/");

        using var server = await listener.AcceptTcpClientAsync();
        var stream = server.GetStream();
        var head = new System.Text.StringBuilder();
        var buffer = new byte[4096];
        while (!head.ToString().Contains("\r\n\r\n"))
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) break;
            head.Append(System.Text.Encoding.ASCII.GetString(buffer, 0, read));
        }
        await stream.WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray());
        (await sending).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        head.ToString().ShouldStartWith("GET / HTTP/1.1");
        head.ToString().ShouldNotContain("traceparent", Case.Insensitive);
        head.ToString().ShouldNotContain(span.TraceId.ToHexString(), Case.Insensitive);
    }
}

/// <summary>
/// A host of its own, with <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> set to a local port that takes connections and never answers
/// (the slowest way a collector can be down). Metrics are read here, from this host's own reader, and not from the fixture's:
/// every host's Wolverine meter has the same name, OpenTelemetry keeps one metric for instruments of one name, and once another
/// host in the test process has stopped, the fixture's provider reads no Wolverine metrics at all (seen in the full suite). One
/// host per process, as in production, has no such neighbour.
/// </summary>
[Collection("meshstead")]
public class TelemetryEndpointHostTests(MeshsteadFixture fixture)
{
    [Fact]
    public async Task a_host_whose_collector_never_answers_starts_works_collects_and_stops_promptly()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // Released once per connection: the trace exporter and the metric exporter each open their own.
        var connected = new SemaphoreSlim(0);
        var held = new List<TcpClient>();
        using var stop = new CancellationTokenSource();
        var accepting = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    held.Add(await listener.AcceptTcpClientAsync(stop.Token));
                    connected.Release();
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        });

        var metrics = new MetricRecorder();
        var traces = new ShutdownProbe();
        var database = "meshstead_otel_" + Guid.NewGuid().ToString("N")[..12];
        var conn = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = database }.ConnectionString;
        try
        {
            var host = await AlbaHost.For<Program>(x =>
            {
                x.UseSetting("ConnectionStrings:Meshstead", conn);
                x.UseSetting("Meshstead:DataDir", fixture.DataDir);
                x.UseSetting("Meshstead:PublicUrl", "https://meshstead.test");
                x.UseSetting("Meshstead:SetupToken", MeshsteadFixture.SetupToken);
                x.UseSetting(Telemetry.EndpointKey, $"http://127.0.0.1:{port}");
                x.ConfigureServices(services =>
                {
                    services.DisableAllExternalWolverineTransports();
                    services.RunWolverineInSoloMode();
                    services.ConfigureOpenTelemetryMeterProvider(b => b.AddReader(metrics.Reader));
                    services.ConfigureOpenTelemetryTracerProvider(b => b.AddProcessor(traces));
                });
            });
            try
            {
                Telemetry.Exports(host.Services.GetRequiredService<IConfiguration>()).ShouldBeTrue();
                await host.Scenario(s => { s.Get.Url("/health"); s.ContentShouldBe("ok"); });
                // A thread message for no thread: its handler finds no turn and does nothing, and is timed all the same.
                await host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
                    .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus => await bus.PublishAsync(new CheckTurn(Guid.NewGuid(), Guid.NewGuid()))));

                var collected = metrics.Collect();
                var names = collected.Select(m => m.Name).ToHashSet();
                // Handler time and send-to-done time: the second less the first is how long a message waited for its queue.
                names.ShouldContain("wolverine-execution-time");
                names.ShouldContain("wolverine-effective-time");
                names.ShouldContain("http.server.request.duration");
                collected.Where(m => m.Name == "wolverine-effective-time").SelectMany(m => m.Tags).Select(t => t.Key)
                    .ShouldContain("message.destination", "a queue's waits are told apart by where the message went");
                collected.SelectMany(m => m.Tags).Select(t => t.Key)
                    .ShouldNotContain("thread.id", "a thread's id is a span tag, not a metric's: one series per chat");

                // Hand the spans and the metrics to their exporters, which call the endpoint and then wait on it: from here
                // until their 10 s timeouts, both have an export in flight, as with a collector that has stopped answering.
                host.Services.GetRequiredService<TracerProvider>().ForceFlush(100);
                host.Services.GetRequiredService<MeterProvider>().ForceFlush(100);
                for (var i = 0; i < 2; i++)
                    (await connected.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue("each exporter calls the configured endpoint");
            }
            finally
            {
                // Stopped, then disposed, as the app's own run ends (RunAsync): the services stop, the flush among them, then
                // the host disposes its providers. The test host's own dispose does not do both in that order, so the app's host is
                // stopped and disposed here. With both exports in flight this took 0.1-1.1 s; without the flush, 5-10 s.
                var stopping = Stopwatch.StartNew();
                var app = host.Services.GetRequiredService<IHost>();
                await app.StopAsync();
                // Stopping, not disposing, shut the tracer provider down, with a short limit (disposing waits up to 5 s). The
                // meter provider is shut down the same way; a reader after the OTLP one can be handed no time left and not be
                // told, so it is held to the time bound below rather than probed.
                traces.ShutdownLimit.ShouldNotBeNull("the tracer provider is shut down when the host stops");
                traces.ShutdownLimit.Value.ShouldBeInRange(0, (int)Telemetry.FlushLimit.TotalMilliseconds);
                await ((IAsyncDisposable)app).DisposeAsync();
                await host.DisposeAsync();
                stopping.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(3), "a collector that never answers must not hold up shutdown");
            }
        }
        finally
        {
            await stop.CancelAsync();
            listener.Stop();
            await accepting;
            foreach (var client in held) client.Dispose();
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(fixture.ConnectionString);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"drop database if exists \"{database}\" with (force)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
