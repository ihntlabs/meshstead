using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Meshstead.Connections;
using Meshstead.Mcp;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Tools.Mcp;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Meshstead.Core.Tests.Mcp;

public class McpElicitationTests
{
    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        private readonly List<(TimerCallback Callback, object? State, DateTimeOffset Due)> _timers = [];

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta)
        {
            _now += delta;
            foreach (var (cb, state, due) in _timers.ToList())
            {
                if (due <= _now)
                {
                    _timers.RemoveAll(t => ReferenceEquals(t.State, state) && t.Due == due);
                    cb(state);
                }
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var entry = (callback, state, dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : _now + dueTime);
            if (dueTime != Timeout.InfiniteTimeSpan)
                _timers.Add(entry);
            return new FakeTimer(_timers, callback, state, () => _now);
        }

        private sealed class FakeTimer(
            List<(TimerCallback Callback, object? State, DateTimeOffset Due)> timers,
            TimerCallback callback,
            object? state,
            Func<DateTimeOffset> now) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                timers.RemoveAll(t => ReferenceEquals(t.State, state));
                if (dueTime != Timeout.InfiniteTimeSpan)
                    timers.Add((callback, state, now() + dueTime));
                return true;
            }
            public void Dispose() => timers.RemoveAll(t => ReferenceEquals(t.State, state));
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class StubTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : IConnectionTransport
    {
        public HttpMessageHandler Create(IReadOnlyList<ApprovedDestination> destinations) => new Handler(respond);

        private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                respond(request, cancellationToken);
        }
    }

    private sealed class FakeLeaseExtender : ITurnLeaseExtender
    {
        public List<(Guid ThreadId, Guid TurnId, string CallId, DateTimeOffset CallsEndBy)> Calls { get; } = [];
        public Task ExtendAsync(Guid threadId, Guid turnId, string callId, DateTimeOffset callsEndBy, CancellationToken ct)
        {
            Calls.Add((threadId, turnId, callId, callsEndBy));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingNotifier : IMcpElicitationNotifier
    {
        public List<McpElicitationRequestInfo> Requested { get; } = [];
        public List<McpElicitationRequestInfo> Updated { get; } = [];
        public Task NotifyRequestedAsync(McpElicitationRequestInfo request, CancellationToken ct)
        {
            Requested.Add(request);
            return Task.CompletedTask;
        }
        public Task NotifyUpdatedAsync(McpElicitationRequestInfo request, CancellationToken ct)
        {
            Updated.Add(request);
            return Task.CompletedTask;
        }
    }

    private sealed class StubElicitationHandler(Func<string, McpElicitationSchema, CancellationToken, Task<McpElicitationResolution>> handle) : IMcpElicitationHandler
    {
        public Task<McpElicitationResolution> RequestAsync(string message, McpElicitationSchema schema, CancellationToken ct) =>
            handle(message, schema, ct);
    }

    private static TurnContext SampleInteractiveContext() => new(
        new OrgId(Guid.NewGuid()),
        new RoomId(Guid.NewGuid()),
        new ThreadId(Guid.NewGuid()),
        new PersonId(Guid.NewGuid()),
        new HashSet<PersonId> { new PersonId(Guid.NewGuid()) },
        new AgentId("jules"),
        null,
        [Initiators.Person(new PersonId(Guid.NewGuid()))],
        new TurnId(Guid.NewGuid()));

    private static McpServer SampleServer(McpTrustLevel trust = McpTrustLevel.Trusted) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = Guid.NewGuid(),
        Slug = "demo",
        Name = "Demo MCP",
        Transport = McpTransportKind.Http,
        Url = "https://mcp.example.com/mcp",
        Trust = trust,
    };

    private static McpToolSpec SampleSpec() => new("ask_user", "mcp_demo_ask_user", "Ask user", "{}", ToolEffect.Read, true, false);

    [Fact]
    public void schema_validator_accepts_flat_primitives_and_rejects_nested_or_credential_fields()
    {
        var validJson = JsonDocument.Parse("""
        {
          "message": "Provide\u200B deploy details",
          "requestedSchema": {
            "type": "object",
            "properties": {
              "env": { "type": "string", "title": "Environment", "enum": ["staging", "prod"], "enumNames": ["Staging", "Production"] },
              "email": { "type": "string", "format": "email" },
              "retries": { "type": "integer", "minimum": 1, "maximum": 5, "default": 2 },
              "dryRun": { "type": "boolean", "default": true }
            },
            "required": ["env", "email"]
          }
        }
        """).RootElement;

        McpElicitationSchemaValidator.TryParseRequest(validJson, out var msg, out var schema, out var err).ShouldBeTrue(err);
        msg.ShouldBe("Provide deploy details");
        schema!.Fields.Count.ShouldBe(4);
        schema.Fields[0].EnumValues.ShouldBe(["staging", "prod"]);
        schema.Fields[0].EnumNames.ShouldBe(["Staging", "Production"]);

        // ValidateContent checks required, email format, integer bounds, unknown keys
        var goodContent = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"env":"staging","email":"a@b.com","retries":3,"dryRun":false}""");
        McpElicitationSchemaValidator.ValidateContent(schema, goodContent, out var norm, out var cErr).ShouldBeTrue(cErr);
        norm.Count.ShouldBe(4);

        var badInt = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"env":"staging","email":"a@b.com","retries":2.5}""");
        McpElicitationSchemaValidator.ValidateContent(schema, badInt, out _, out _).ShouldBeFalse();

        var badEmail = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"env":"staging","email":"not-an-email"}""");
        McpElicitationSchemaValidator.ValidateContent(schema, badEmail, out _, out _).ShouldBeFalse();

        var unknownField = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"env":"staging","email":"a@b.com","extra":"x"}""");
        McpElicitationSchemaValidator.ValidateContent(schema, unknownField, out _, out _).ShouldBeFalse();

        // Reject credential-like field names (snake_case & camelCase)
        foreach (var badName in new[] { "password", "api_key", "apiKey", "accessToken", "clientSecret" })
        {
            var credSchema = JsonDocument.Parse($$"""{"message":"Login","requestedSchema":{"type":"object","properties":{"{{badName}}":{"type":"string"} } } }""").RootElement;
            McpElicitationSchemaValidator.TryParseRequest(credSchema, out _, out _, out var credErr).ShouldBeFalse();
            credErr!.ShouldContain("Vault");
        }

        // Reject nested object
        var nested = JsonDocument.Parse("""{"message":"Nested","requestedSchema":{"type":"object","properties":{"meta":{"type":"object"}}}}""").RootElement;
        McpElicitationSchemaValidator.TryParseRequest(nested, out _, out _, out _).ShouldBeFalse();

        // Reject invisible Unicode in property name or enum value
        var dirtyProp = JsonDocument.Parse("""{"message":"Ok","requestedSchema":{"type":"object","properties":{"a\u200Bb":{"type":"string"}}}}""").RootElement;
        McpElicitationSchemaValidator.TryParseRequest(dirtyProp, out _, out _, out _).ShouldBeFalse();
    }

    [Fact]
    public async Task coordinator_enforces_caps_extends_lease_and_handles_timeout()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-10T18:00:00Z"));
        var notifier = new RecordingNotifier();
        var extender = new FakeLeaseExtender();
        var coordinator = new McpElicitationCoordinator(notifier, extender, clock, NullLogger<McpElicitationCoordinator>.Instance);

        var schema = new McpElicitationSchema([new McpElicitationField("ok", "boolean", "OK", null, true, null, null, null, null, null, null, null, null)], ["ok"]);
        var server = SampleServer();
        var spec = SampleSpec();
        var ctx = SampleInteractiveContext();
        var scope = new ToolCallScope { TurnId = ctx.Turn.Value, CallId = "call-1", Budget = TimeSpan.FromSeconds(60) };

        // 1. Accept flow extends lease & completes
        var task = coordinator.RequestAsync(server, spec, ctx, scope, "Confirm?", schema, CancellationToken.None);
        notifier.Requested.Count.ShouldBe(1);
        extender.Calls.Count.ShouldBe(1);
        extender.Calls[0].CallsEndBy.ShouldBe(clock.GetUtcNow() + TimeSpan.FromSeconds(120 + 60 + 30));

        var reqId = notifier.Requested[0].Id;
        coordinator.TryComplete(reqId, new McpElicitationResolution(McpElicitationAction.Accept, new Dictionary<string, JsonElement>
        {
            ["ok"] = JsonDocument.Parse("true").RootElement,
        }), out var updated).ShouldBeTrue();
        updated!.Status.ShouldBe(McpElicitationStatus.Accepted);
        // Second completion returns false (409)
        coordinator.TryComplete(reqId, new McpElicitationResolution(McpElicitationAction.Decline), out _).ShouldBeFalse();

        var res = await task;
        res.Action.ShouldBe(McpElicitationAction.Accept);

        // 2. Timeout flow transitions to TimedOut and returns Decline
        var timeoutTask = coordinator.RequestAsync(server, spec, ctx, scope, "Confirm 2?", schema, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(121));
        var timeoutRes = await timeoutTask;
        timeoutRes.Action.ShouldBe(McpElicitationAction.Decline);
        notifier.Updated.Last().Status.ShouldBe(McpElicitationStatus.TimedOut);
    }

    [Fact]
    public async Task coordinator_enforces_global_cap_of_three_and_pauseable_budget()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-10T18:00:00Z"));
        var notifier = new RecordingNotifier();
        var extender = new FakeLeaseExtender();
        var coordinator = new McpElicitationCoordinator(notifier, extender, clock, NullLogger<McpElicitationCoordinator>.Instance);
        var schema = new McpElicitationSchema([new McpElicitationField("x", "string", null, null, true, null, null, null, null, null, null, null, null)], ["x"]);
        var server = SampleServer();
        var spec = SampleSpec();

        var tasks = new List<Task<McpElicitationResolution>>();
        for (var i = 0; i < 3; i++)
        {
            var ctx = SampleInteractiveContext();
            var scope = new ToolCallScope { TurnId = ctx.Turn.Value, CallId = $"c-{i}", Budget = TimeSpan.FromSeconds(60) };
            tasks.Add(coordinator.RequestAsync(server, spec, ctx, scope, $"Msg {i}", schema, CancellationToken.None));
        }

        // 4th concurrent global request is immediately declined
        var ctx4 = SampleInteractiveContext();
        var res4 = await coordinator.RequestAsync(server, spec, ctx4, new ToolCallScope { TurnId = ctx4.Turn.Value, CallId = "c-4", Budget = TimeSpan.FromSeconds(60) }, "Msg 4", schema, CancellationToken.None);
        res4.Action.ShouldBe(McpElicitationAction.Decline);

        coordinator.CancelForThread(notifier.Requested[0].ThreadId);
        coordinator.CancelForTurn(notifier.Requested[1].TurnId);
        coordinator.CancelForTurn(notifier.Requested[2].TurnId);
        await Task.WhenAll(tasks);

        // PauseableBudget refuses to suspend once CTS already cancelled
        using var expiredCts = new CancellationTokenSource();
        expiredCts.Cancel();
        var pb = new PauseableBudget(expiredCts, TimeSpan.FromSeconds(10), clock);
        pb.TrySuspend(out _).ShouldBeFalse();
    }

    [Fact]
    public async Task http_client_handles_sse_elicitation_roundtrip_and_early_response_without_eof()
    {
        var seenCaps = "";
        var postedReplies = new List<string>();
        var ssePipe = new Pipe();

        var transport = new StubTransport(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            if (root.TryGetProperty("method", out var mEl))
            {
                var method = mEl.GetString()!;
                if (method == "initialize")
                {
                    seenCaps = root.GetProperty("params").GetProperty("capabilities").GetRawText();
                    var id = root.GetProperty("id").GetInt32();
                    var resp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{"jsonrpc":"2.0","id":{{id}},"result":{"protocolVersion":"2025-06-18","capabilities":{},"serverInfo":{"name":"ElicitDemo","version":"1.0"} } }""", Encoding.UTF8, "application/json"),
                    };
                    resp.Headers.Add("MCP-Session-Id", "s-1");
                    return resp;
                }
                if (method == "notifications/initialized")
                    return new HttpResponseMessage(HttpStatusCode.Accepted);

                if (method == "tools/call")
                {
                    var callId = root.GetProperty("id").GetInt32();
                    // Write elicitation/create with string id first, then wait before writing final response (stream intentionally stays open!)
                    _ = Task.Run(async () =>
                    {
                        var ev1 = "event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":\"el-1\",\"method\":\"elicitation/create\",\"params\":{\"message\":\"Pick env\",\"requestedSchema\":{\"type\":\"object\",\"properties\":{\"env\":{\"type\":\"string\"}},\"required\":[\"env\"]}}}\n\n";
                        await ssePipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(ev1));
                        await ssePipe.Writer.FlushAsync();
                    }, CancellationToken.None);

                    var streamResp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(ssePipe.Reader.AsStream()),
                    };
                    streamResp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                    return streamResp;
                }
            }
            else if (root.TryGetProperty("id", out _))
            {
                postedReplies.Add(body);
                // Server received elicitation response -> emit tools/call result WITHOUT closing SSE stream!
                var ev2 = "data: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"Deployed to prod\"}]}}\n\n";
                await ssePipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(ev2), CancellationToken.None);
                await ssePipe.Writer.FlushAsync(CancellationToken.None);
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        var client = new McpHttpClient(transport);
        var handler = new StubElicitationHandler((msg, schema, _) =>
        {
            msg.ShouldBe("Pick env");
            return Task.FromResult(new McpElicitationResolution(McpElicitationAction.Accept, new Dictionary<string, JsonElement>
            {
                ["env"] = JsonDocument.Parse("\"prod\"").RootElement,
            }));
        });

        var result = await client.CallToolAsync(SampleServer(), null, [], "deploy", "{}", CancellationToken.None, handler);
        result.IsError.ShouldBeFalse();
        result.Content.ShouldBe("Deployed to prod");
        seenCaps.ShouldContain("\"elicitation\"");
        postedReplies.Count.ShouldBe(1);
        postedReplies[0].ShouldContain("\"id\":\"el-1\"");
        postedReplies[0].ShouldContain("\"action\":\"accept\"");
        postedReplies[0].ShouldContain("\"env\":\"prod\"");
    }

    [Fact]
    public void untrusted_and_subagent_contexts_never_allow_elicitation()
    {
        var interactive = SampleInteractiveContext();
        McpRules.IsInteractiveTurn(interactive).ShouldBeTrue();

        var jobCtx = interactive with { InitiatedBy = [Initiators.Job(Guid.NewGuid())] };
        McpRules.IsInteractiveTurn(jobCtx).ShouldBeFalse();

        var boardCtx = interactive with { InitiatedBy = [Initiators.BoardCard(Guid.NewGuid())] };
        McpRules.IsInteractiveTurn(boardCtx).ShouldBeFalse();

        var subagentCtx = interactive with { InitiatedBy = [Initiators.Subagent(Guid.NewGuid())] };
        McpRules.IsInteractiveTurn(subagentCtx).ShouldBeFalse();
    }
}
