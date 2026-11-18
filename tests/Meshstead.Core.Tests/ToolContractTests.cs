using System.Text;
using System.Text.Json.Nodes;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Util;

namespace Meshstead.Core.Tests;

public class ToolContractTests
{
    [Theory]
    [InlineData(typeof(ExecuteTool), "meshstead.tool.execute.v1")]
    [InlineData(typeof(ToolExecuted), "meshstead.tool.executed.v1")]
    [InlineData(typeof(ToolApprovalNeeded), "meshstead.tool.approval-needed.v1")]
    public void wire_messages_have_pinned_names(Type message, string name) => message.ToMessageTypeName().ShouldBe(name);

    [Fact]
    public void turn_context_survives_the_wire()
    {
        var jeff = new PersonId(Guid.NewGuid());
        var amanda = new PersonId(Guid.NewGuid());
        var ctx = new TurnContext(new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()), new ThreadId(Guid.NewGuid()), jeff,
            new HashSet<PersonId> { jeff, amanda }, new AgentId("jules"), null,
            [new Initiator(InitiatorKind.Person, jeff.ToString())], new TurnId(Guid.NewGuid()));

        var wire = TurnContextWire.From(ctx);
        var back = wire.ToContext();

        wire.Audience.ShouldBe(new[] { jeff.Value, amanda.Value }.Order().ToList());
        back.Org.ShouldBe(ctx.Org);
        back.Room.ShouldBe(ctx.Room);
        back.Thread.ShouldBe(ctx.Thread);
        back.Speaker.ShouldBe(jeff);
        back.Audience.SetEquals(ctx.Audience).ShouldBeTrue();
        back.Agent.ShouldBe(ctx.Agent);
        back.ActingAgent.ShouldBeNull();
        back.InitiatedBy.ShouldBe([new Initiator(InitiatorKind.Person, jeff.ToString())]);
        back.Turn.ShouldBe(ctx.Turn);
    }

    [Fact]
    public void a_job_turns_initiator_survives_the_wire_and_an_older_wire_reads_as_its_speaker()
    {
        var owner = new PersonId(Guid.NewGuid());
        var job = Guid.NewGuid();
        var ctx = new TurnContext(new OrgId(Guid.NewGuid()), new RoomId(Guid.NewGuid()), new ThreadId(Guid.NewGuid()), owner,
            new HashSet<PersonId> { owner }, new AgentId("jules"), null, [new Initiator(InitiatorKind.Job, job.ToString())], new TurnId(Guid.NewGuid()));
        var wolverine = new WolverineOptions().DefaultSerializer;
        var message = new ExecuteTool(Guid.NewGuid(), Guid.NewGuid(), 1, new ToolCall("c1", "echo_tool", "{}"), TurnContextWire.From(ctx),
            new DateTimeOffset(2026, 11, 17, 8, 0, 0, TimeSpan.Zero));
        var json = Encoding.UTF8.GetString(wolverine.Write(new Envelope(message)));
        json.ShouldContain("\"InitiatedBy\"", Case.Insensitive);

        var current = wolverine.ReadFromData(typeof(ExecuteTool), new Envelope { Data = Encoding.UTF8.GetBytes(json) }).ShouldBeOfType<ExecuteTool>();
        current.Context.ToContext().InitiatedBy.ShouldBe([new Initiator(InitiatorKind.Job, job.ToString())]);
        current.Context.ToContext().Speaker.ShouldBe(owner);

        // A call sent before the wire carried it was a person's: its speaker started it.
        var old = wolverine.ReadFromData(typeof(ExecuteTool), new Envelope { Data = Encoding.UTF8.GetBytes(WrittenBefore(json, "InitiatedBy")) })
            .ShouldBeOfType<ExecuteTool>();
        old.Context.InitiatedBy.ShouldBeNull();
        old.Context.ToContext().InitiatedBy.ShouldBe([new Initiator(InitiatorKind.Person, owner.ToString())]);
    }

    [Fact]
    public void events_and_records_written_before_jobs_read_as_before()
    {
        var now = new DateTimeOffset(2026, 11, 17, 8, 0, 0, TimeSpan.Zero);
        var marten = new Marten.StoreOptions().Serializer();
        T ReadStored<T>(T value, params string[] added)
        {
            var json = marten.ToJson(value!);
            foreach (var name in added) json.ShouldContain($"\"{name}\"", Case.Insensitive);
            return marten.FromJson<T>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(json, added))));
        }
        T RoundTrip<T>(T value) => marten.FromJson<T>(new MemoryStream(Encoding.UTF8.GetBytes(marten.ToJson(value!))));
        var job = Guid.NewGuid();
        var owner = Guid.NewGuid();

        var posted = ReadStored(new MessagePosted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), AuthorKind.Person, owner.ToString(), "hi",
            "room:x", [], [], now, null, Job: new JobPost(JobPart.Trigger, owner, "Weekly summary")), "Job");
        posted.Job.ShouldBeNull();
        posted.Text.ShouldBe("hi");

        var started = ReadStored(new TurnStarted(Guid.NewGuid(), owner, "jules", Guid.NewGuid(), At: now,
            InitiatedBy: [new Initiator(InitiatorKind.Job, job.ToString())]), "InitiatedBy");
        started.InitiatedBy.ShouldBeNull();
        started.Speaker.ShouldBe(owner);

        var record = ReadStored(new TurnRecord { Id = Guid.NewGuid(), Speaker = owner, InitiatedBy = [new Initiator(InitiatorKind.Job, job.ToString())] },
            "InitiatedBy");
        record.InitiatedBy.ShouldBeNull();
        record.Speaker.ShouldBe(owner);

        // As they are written now, they read back whole.
        RoundTrip(new TurnStarted(Guid.NewGuid(), owner, "jules", Guid.NewGuid(), At: now, InitiatedBy: [new Initiator(InitiatorKind.Job, job.ToString())]))
            .InitiatedBy.ShouldBe([new Initiator(InitiatorKind.Job, job.ToString())]);
        RoundTrip(new MessageRecord { Id = Guid.NewGuid(), AuthorKind = AuthorKind.Job, AuthorId = job.ToString(), Job = new JobPost(JobPart.Output, owner, "Weekly summary") })
            .Job.ShouldBe(new JobPost(JobPart.Output, owner, "Weekly summary"));
    }

    [Fact]
    public void tool_result_helpers_set_the_outcome()
    {
        var v = Visibility.Of(Scope.Room(new RoomId(Guid.NewGuid())));
        ToolResult.Ok("a", v).ShouldBe(new ToolResult(ToolOutcome.Succeeded, "a", v));
        ToolResult.Fail("b", v).ShouldBe(new ToolResult(ToolOutcome.Failed, "b", v));
    }

    /// <summary>
    /// <paramref name="value"/> as it was stored before long calls: serialized, then with every property named in
    /// <paramref name="added"/> taken out, at any depth.
    /// </summary>
    private static string WrittenBefore(string json, params string[] added)
    {
        var node = JsonNode.Parse(json)!;
        Strip(node, added);
        // The fields really were there, and are now gone: the check below reads what an older build wrote.
        var text = node.ToJsonString();
        foreach (var name in added) text.ShouldNotContain($"\"{name}\"", Case.Insensitive);
        return text;
    }

    private static void Strip(JsonNode? node, string[] names)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).Where(k => names.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
                    o.Remove(key);
                foreach (var (_, child) in o) Strip(child, names);
                break;
            case JsonArray a:
                foreach (var child in a) Strip(child, names);
                break;
        }
    }

    [Fact]
    public void events_and_messages_written_before_long_calls_read_as_before()
    {
        var now = new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
        var marten = new Marten.StoreOptions().Serializer();
        T ReadStored<T>(T value, params string[] added)
        {
            var json = marten.ToJson(value!);
            foreach (var name in added) json.ShouldContain($"\"{name}\"", Case.Insensitive);
            return marten.FromJson<T>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(json, added))));
        }

        // The step's event, with its calls.
        var decided = ReadStored(new TurnStepDecided(Guid.NewGuid(), 1, Guid.NewGuid(), "jules", null,
            [new RequestedCall("c1", "long_tool", "{}", 210)], null, [], now, now.AddSeconds(300)), "CallsEndBy", "BudgetSeconds");
        decided.CallsEndBy.ShouldBeNull();
        decided.Calls.ShouldHaveSingleItem().ShouldBe(new RequestedCall("c1", "long_tool", "{}"));
        decided.Calls[0].BudgetSeconds.ShouldBeNull();
        decided.At.ShouldBe(now);

        var granted = ReadStored(new ApprovalDecided(Guid.NewGuid(), 1, "c1", true, Guid.NewGuid(), null, "granted", now, now.AddSeconds(300)),
            "CallsEndBy");
        granted.CallsEndBy.ShouldBeNull();
        granted.Granted.ShouldBeTrue();

        // The turn's stored record, with an open call.
        var record = ReadStored(new TurnRecord
        {
            Id = Guid.NewGuid(),
            Status = TurnStatus.Started,
            LastActivityAt = now,
            CallsEndBy = now.AddSeconds(300),
            OpenCalls = [new OpenCall { Step = 1, CallId = "c1", Tool = "long_tool", ArgumentsJson = "{}", BudgetSeconds = 210 }],
        }, "CallsEndBy", "BudgetSeconds");
        record.CallsEndBy.ShouldBeNull();
        record.LastActivityAt.ShouldBe(now);
        var open = record.OpenCalls.ShouldHaveSingleItem();
        open.CallId.ShouldBe("c1");
        open.BudgetSeconds.ShouldBeNull();

        // The durable message, as Wolverine stores and reads it.
        var wolverine = new WolverineOptions().DefaultSerializer;
        var message = new ExecuteTool(Guid.NewGuid(), Guid.NewGuid(), 1, new ToolCall("c1", "long_tool", "{}"),
            new TurnContextWire(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), [], "jules", Guid.NewGuid()),
            now, Approved: true, ApprovedTarget: "person:x", BudgetSeconds: 210);
        var bytes = wolverine.Write(new Envelope(message));
        Encoding.UTF8.GetString(bytes).ShouldContain("\"BudgetSeconds\"", Case.Insensitive);
        var old = Encoding.UTF8.GetBytes(WrittenBefore(Encoding.UTF8.GetString(bytes), "BudgetSeconds"));
        var read = wolverine.ReadFromData(typeof(ExecuteTool), new Envelope { Data = old }).ShouldBeOfType<ExecuteTool>();
        read.BudgetSeconds.ShouldBeNull();
        read.Call.ShouldBe(message.Call);
        read.StartBy.ShouldBe(now);
        read.Approved.ShouldBeTrue();
        read.ApprovedTarget.ShouldBe("person:x");
    }

    [Fact]
    public void calls_and_records_written_before_result_caps_read_as_null()
    {
        var now = new DateTimeOffset(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);
        var marten = new Marten.StoreOptions().Serializer();
        T ReadStored<T>(T value, string added)
        {
            var json = marten.ToJson(value!);
            json.ShouldContain($"\"{added}\"", Case.Insensitive);
            return marten.FromJson<T>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(json, added))));
        }

        // The step's event, with its calls: what an older build stored has no cap on a call, and keeps its budget.
        var decided = ReadStored(new TurnStepDecided(Guid.NewGuid(), 1, Guid.NewGuid(), "jules", null,
            [new RequestedCall("c1", "long_tool", "{}", 210, 32_000)], null, [], now, now.AddSeconds(300)), "MaxResultChars");
        decided.Calls.ShouldHaveSingleItem().ShouldBe(new RequestedCall("c1", "long_tool", "{}", 210));
        decided.Calls[0].MaxResultChars.ShouldBeNull();

        // The turn's stored record, with an open call.
        var record = ReadStored(new TurnRecord
        {
            Id = Guid.NewGuid(),
            Status = TurnStatus.Started,
            LastActivityAt = now,
            OpenCalls = [new OpenCall { Step = 1, CallId = "c1", Tool = "long_tool", ArgumentsJson = "{}", BudgetSeconds = 210, MaxResultChars = 32_000 }],
        }, "MaxResultChars");
        var open = record.OpenCalls.ShouldHaveSingleItem();
        (open.CallId, open.BudgetSeconds, open.MaxResultChars).ShouldBe(("c1", 210, null));

        // The durable message, as Wolverine stores and reads it: a call sent before the cap existed carries none.
        var wolverine = new WolverineOptions().DefaultSerializer;
        var message = new ExecuteTool(Guid.NewGuid(), Guid.NewGuid(), 1, new ToolCall("c1", "long_tool", "{}"),
            new TurnContextWire(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), [], "jules", Guid.NewGuid()),
            now, Approved: true, BudgetSeconds: 210, MaxResultChars: 32_000);
        var bytes = Encoding.UTF8.GetString(wolverine.Write(new Envelope(message)));
        bytes.ShouldContain("\"MaxResultChars\"", Case.Insensitive);
        var old = Encoding.UTF8.GetBytes(WrittenBefore(bytes, "MaxResultChars"));
        var read = wolverine.ReadFromData(typeof(ExecuteTool), new Envelope { Data = old }).ShouldBeOfType<ExecuteTool>();
        (read.MaxResultChars, read.BudgetSeconds, read.Approved).ShouldBe((null, 210, true));
    }

    [Fact]
    public void an_execute_tool_written_before_seen_urls_reads_as_null()
    {
        var now = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        var wolverine = new WolverineOptions().DefaultSerializer;
        var message = new ExecuteTool(Guid.NewGuid(), Guid.NewGuid(), 1, new ToolCall("c1", "web_fetch", """{"url":"https://a.example/"}"""),
            new TurnContextWire(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), [], "jules", Guid.NewGuid()),
            now, SourceTags: ["work"], SeenUrls: ["https://a.example/"]);
        var json = Encoding.UTF8.GetString(wolverine.Write(new Envelope(message)));
        json.ShouldContain("\"SeenUrls\"", Case.Insensitive);

        var old = wolverine.ReadFromData(typeof(ExecuteTool), new Envelope { Data = Encoding.UTF8.GetBytes(WrittenBefore(json, "SeenUrls")) })
            .ShouldBeOfType<ExecuteTool>();
        old.SeenUrls.ShouldBeNull();
        old.Call.ShouldBe(message.Call);
        old.SourceTags.ShouldBe(["work"]);

        var current = wolverine.ReadFromData(typeof(ExecuteTool), new Envelope { Data = Encoding.UTF8.GetBytes(json) }).ShouldBeOfType<ExecuteTool>();
        current.SeenUrls.ShouldBe(["https://a.example/"]);

        // The reply that echoes it, too.
        var asked = new ToolApprovalNeeded(Guid.NewGuid(), Guid.NewGuid(), 1, "c1", "why", "person:x", ["https://a.example/"]);
        var askedJson = Encoding.UTF8.GetString(wolverine.Write(new Envelope(asked)));
        askedJson.ShouldContain("\"SeenUrls\"", Case.Insensitive);
        var oldAsked = wolverine.ReadFromData(typeof(ToolApprovalNeeded), new Envelope { Data = Encoding.UTF8.GetBytes(WrittenBefore(askedJson, "SeenUrls")) })
            .ShouldBeOfType<ToolApprovalNeeded>();
        oldAsked.SeenUrls.ShouldBeNull();
        oldAsked.Reason.ShouldBe("why");
        oldAsked.Target.ShouldBe("person:x");
    }

    /// <summary>
    /// An approved call stored in the outbox by a build from before an approval carried its card's standing key (release-1 Ruling 12),
    /// as that build wrote it: every field it had, and no <c>CardStandingKey</c>. It reads with none, and everything else as written.
    /// </summary>
    private const string ApprovedCallFromBeforeTheCardKey = """
        {"threadId":"0b3c7a52-6a1e-4c55-9d43-3c1a2b9e7f01","turnId":"5f2e8d10-27b4-4f0a-8e6c-9a7d1b3c4e02","step":2,
         "call":{"callId":"c1","tool":"account_tool","argumentsJson":"{}"},
         "context":{"org":"a1b2c3d4-0000-4000-8000-000000000001","room":"a1b2c3d4-0000-4000-8000-000000000002",
           "thread":"0b3c7a52-6a1e-4c55-9d43-3c1a2b9e7f01","speaker":"a1b2c3d4-0000-4000-8000-000000000003",
           "audience":["a1b2c3d4-0000-4000-8000-000000000003"],"agent":"helper","turn":"5f2e8d10-27b4-4f0a-8e6c-9a7d1b3c4e02",
           "initiatedBy":null},
         "startBy":"2026-11-17T12:01:30+00:00","approved":true,"approvedTarget":"person:a1b2c3d4-0000-4000-8000-000000000003",
         "budgetSeconds":null,"sourceTags":["work"],"audienceHasGuest":false,"readPrivate":false,"seenUrls":null,
         "approvedKey":null,"approvedMode":null,"readOutside":true,"maxResultChars":null}
        """;

    [Fact]
    public void an_approved_call_from_before_the_card_key_reads_with_none()
    {
        var wolverine = new WolverineOptions().DefaultSerializer;

        var old = wolverine.ReadFromData(typeof(ExecuteTool), new Envelope { Data = Encoding.UTF8.GetBytes(ApprovedCallFromBeforeTheCardKey) })
            .ShouldBeOfType<ExecuteTool>();

        old.CardStandingKey.ShouldBeNull();
        (old.Approved, old.ApprovedTarget, old.ApprovedKey, old.ApprovedMode).ShouldBe((true, "person:a1b2c3d4-0000-4000-8000-000000000003", null, null));
        old.Call.ShouldBe(new ToolCall("c1", "account_tool", "{}"));
        (old.Step, old.ReadOutside).ShouldBe((2, true));
        old.SourceTags.ShouldBe(["work"]);
        old.Context.Speaker.ShouldBe(Guid.Parse("a1b2c3d4-0000-4000-8000-000000000003"));

        // The payload is the whole shape that build wrote: what this build writes, less the one field it added, names the same members,
        // but for audienceHasGuest, which that build wrote and this one does not (removed with the guest role; it reads as ignored).
        var current = JsonNode.Parse(Encoding.UTF8.GetString(wolverine.Write(new Envelope(old with { CardStandingKey = "test-account:account-a" }))))!;
        current["cardStandingKey"]!.GetValue<string>().ShouldBe("test-account:account-a");
        Members(JsonNode.Parse(ApprovedCallFromBeforeTheCardKey)!).Where(m => m != "audienceHasGuest")
            .ShouldBe(Members(current).Where(m => m != "cardStandingKey"));
    }

    /// <summary>Every member name in <paramref name="node"/>'s objects, as a path, in order.</summary>
    private static IEnumerable<string> Members(JsonNode node, string at = "") => node is JsonObject o
        ? o.SelectMany(p => new[] { at + p.Key }.Concat(p.Value is null ? [] : Members(p.Value, at + p.Key + ".")))
        : [];

    [Fact]
    public void an_execute_tool_written_before_read_outside_reads_as_not_read()
    {
        var now = new DateTimeOffset(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);
        var wolverine = new WolverineOptions().DefaultSerializer;
        var message = new ExecuteTool(Guid.NewGuid(), Guid.NewGuid(), 1, new ToolCall("c1", "skill_manage", """{"action":"create"}"""),
            new TurnContextWire(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), [], "helper", Guid.NewGuid()),
            now, SourceTags: ["work"], ReadOutside: true);
        var json = Encoding.UTF8.GetString(wolverine.Write(new Envelope(message)));
        json.ShouldContain("\"ReadOutside\"", Case.Insensitive);

        var old = wolverine.ReadFromData(typeof(ExecuteTool), new Envelope { Data = Encoding.UTF8.GetBytes(WrittenBefore(json, "ReadOutside")) })
            .ShouldBeOfType<ExecuteTool>();
        old.ReadOutside.ShouldBeFalse();
        old.Call.ShouldBe(message.Call);
        old.SourceTags.ShouldBe(["work"]);

        // Control: the current shape keeps it.
        var current = wolverine.ReadFromData(typeof(ExecuteTool), new Envelope { Data = Encoding.UTF8.GetBytes(json) }).ShouldBeOfType<ExecuteTool>();
        current.ReadOutside.ShouldBeTrue();
    }

    [Fact]
    public void an_approval_requested_before_seen_urls_reads_as_null()
    {
        var now = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        var marten = new Marten.StoreOptions().Serializer();
        var json = marten.ToJson(new ApprovalRequested(Guid.NewGuid(), 1, "c1", "jules", "web_fetch", "{}", Guid.NewGuid(), "person:x", [], [],
            "why", now.AddHours(1), now, ["https://a.example/"]));
        json.ShouldContain("\"SeenUrls\"", Case.Insensitive);

        var old = marten.FromJson<ApprovalRequested>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(json, "SeenUrls"))));
        old.SeenUrls.ShouldBeNull();
        old.Reason.ShouldBe("why");
        PendingApproval.From(old).SeenUrls.ShouldBeNull();

        // The thread keeps it on its pending approval, and reads an older one without it.
        var current = marten.FromJson<ApprovalRequested>(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        PendingApproval.From(current).SeenUrls.ShouldBe(["https://a.example/"]);
        var pending = marten.ToJson(PendingApproval.From(current));
        marten.FromJson<PendingApproval>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(pending, "SeenUrls")))).SeenUrls.ShouldBeNull();
    }

    [Fact]
    public void a_tool_definition_does_not_provide_addresses_unless_it_says_so()
    {
        new ToolDefinition("t", "d", "{}", ToolEffect.Read, TimeSpan.FromSeconds(1)).ProvidesAddresses.ShouldBeFalse();
        new ToolDefinition("t", "d", "{}", ToolEffect.Read, TimeSpan.FromSeconds(1), ProvidesAddresses: true).ProvidesAddresses.ShouldBeTrue();
        new WebFetchTool(null!, []).Definition.ProvidesAddresses.ShouldBeTrue("web_fetch brings pages in from outside");
    }

    [Fact]
    public void an_execute_tool_written_before_source_tags_reads_as_none()
    {
        var now = new DateTimeOffset(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
        var wolverine = new WolverineOptions().DefaultSerializer;
        var message = new ExecuteTool(Guid.NewGuid(), Guid.NewGuid(), 1, new ToolCall("c1", "terminal", "{}"),
            new TurnContextWire(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), [], "jules", Guid.NewGuid()),
            now, BudgetSeconds: 210, SourceTags: ["work"]);
        var json = Encoding.UTF8.GetString(wolverine.Write(new Envelope(message)));
        json.ShouldContain("\"SourceTags\"", Case.Insensitive);

        var old = Encoding.UTF8.GetBytes(WrittenBefore(json, "SourceTags"));
        var read = wolverine.ReadFromData(typeof(ExecuteTool), new Envelope { Data = old }).ShouldBeOfType<ExecuteTool>();

        (read.SourceTags ?? []).ShouldBeEmpty();
        read.Call.ShouldBe(message.Call);
        read.BudgetSeconds.ShouldBe(210);

        // And the new fields survive the wire when they are there.
        var current = wolverine.ReadFromData(typeof(ExecuteTool), new Envelope { Data = Encoding.UTF8.GetBytes(json) }).ShouldBeOfType<ExecuteTool>();
        current.SourceTags.ShouldBe(["work"]);
    }

    [Fact]
    public void a_turn_step_record_stored_before_source_tags_reads_as_none()
    {
        var marten = new Marten.StoreOptions().Serializer();
        var json = marten.ToJson(new TurnStepRecord { Id = "t:1", Text = "x", SourceTags = ["work"] });
        json.ShouldContain("\"SourceTags\"", Case.Insensitive);

        var old = marten.FromJson<TurnStepRecord>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(json, "SourceTags"))));

        old.SourceTags.ShouldNotBeNull().ShouldBeEmpty();
        old.Text.ShouldBe("x");
    }

    [Fact]
    public void a_step_and_a_call_written_before_read_private_read_as_not_private()
    {
        var now = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        var marten = new Marten.StoreOptions().Serializer();
        var json = marten.ToJson(new TurnStepDecided(Guid.NewGuid(), 1, Guid.NewGuid(), "jules", "x", [], null, ["work"], now, ReadPrivate: true));
        json.ShouldContain("\"ReadPrivate\"", Case.Insensitive);
        var step = marten.FromJson<TurnStepDecided>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(json, "ReadPrivate"))));
        step.ReadPrivate.ShouldBeFalse();
        step.SourceTags.ShouldBe(["work"]);

        var wolverine = new WolverineOptions().DefaultSerializer;
        var message = new ExecuteTool(Guid.NewGuid(), Guid.NewGuid(), 1, new ToolCall("c1", "echo_tool", "{}"),
            new TurnContextWire(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), [], "jules", Guid.NewGuid()),
            now, SourceTags: ["work"], ReadPrivate: true);
        var wire = Encoding.UTF8.GetString(wolverine.Write(new Envelope(message)));
        wire.ShouldContain("\"ReadPrivate\"", Case.Insensitive);
        var old = Encoding.UTF8.GetBytes(WrittenBefore(wire, "ReadPrivate"));
        var read = wolverine.ReadFromData(typeof(ExecuteTool), new Envelope { Data = old }).ShouldBeOfType<ExecuteTool>();
        read.ReadPrivate.ShouldBeFalse();
        read.SourceTags.ShouldBe(["work"]);
    }

    [Fact]
    public void once_a_step_has_read_something_private_the_turn_stays_so()
    {
        // A later step's prompt may no longer hold it (a summary took its place): the record remembers.
        var now = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        var turn = Guid.NewGuid();
        var projection = new TurnRecordProjection();
        TurnStepDecided Step(int n, bool readPrivate) =>
            new(turn, n, Guid.NewGuid(), "jules", null, [new RequestedCall($"c{n}", "echo_tool", "{}")], null, [], now, ReadPrivate: readPrivate);

        var record = projection.Evolve(null, turn, new JasperFx.Events.Event<TurnStepDecided>(Step(1, false)));
        record.ReadPrivate.ShouldBeFalse();
        record = projection.Evolve(record, turn, new JasperFx.Events.Event<TurnStepDecided>(Step(2, true)));
        record.ReadPrivate.ShouldBeTrue();
        record = projection.Evolve(record, turn, new JasperFx.Events.Event<TurnStepDecided>(Step(3, false)));
        record.ReadPrivate.ShouldBeTrue();
    }

    [Fact]
    public void a_summary_written_before_read_private_reads_as_not_private()
    {
        var now = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        var marten = new Marten.StoreOptions().Serializer();
        var json = marten.ToJson(new ThreadCompacted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "jules",
            [Guid.NewGuid()], 7, "SUMMARY", ["work"], null, now, ReadPrivate: true));
        json.ShouldContain("\"ReadPrivate\"", Case.Insensitive);

        var old = marten.FromJson<ThreadCompacted>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(json, "ReadPrivate"))));

        old.ReadPrivate.ShouldBeFalse();
        old.Text.ShouldBe("SUMMARY");
        old.SourceTags.ShouldBe(["work"]);
    }

    [Fact]
    public void a_turn_started_before_audiences_were_pinned_reads_as_unpinned()
    {
        var now = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        var jeff = Guid.NewGuid();
        var marten = new Marten.StoreOptions().Serializer();
        var json = marten.ToJson(new TurnStarted(Guid.NewGuid(), jeff, "jules", Guid.NewGuid(), TurnMode.Required, now, false, Audience: [jeff]));
        json.ShouldContain("\"Audience\"", Case.Insensitive);

        var old = marten.FromJson<TurnStarted>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(json, "Audience"))));
        old.Audience.ShouldBeNull();
        old.Speaker.ShouldBe(jeff);

        // The record keeps what the start said, and nothing when it said nothing.
        var projection = new TurnRecordProjection();
        var turn = Guid.NewGuid();
        projection.Evolve(null, turn, new JasperFx.Events.Event<TurnStarted>(old with { TurnId = turn })).Audience.ShouldBeNull();
        projection.Evolve(null, turn, new JasperFx.Events.Event<TurnStarted>(new TurnStarted(turn, jeff, "jules", Guid.NewGuid(), Audience: [jeff])))
            .Audience.ShouldBe([jeff]);
    }

    [Fact]
    public void a_step_record_stored_before_read_private_reads_as_not_private()
    {
        var marten = new Marten.StoreOptions().Serializer();
        var json = marten.ToJson(new TurnStepRecord { Id = "t:1", Text = "x", ReadPrivate = true });
        json.ShouldContain("\"ReadPrivate\"", Case.Insensitive);

        marten.FromJson<TurnStepRecord>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(json, "ReadPrivate")))).ReadPrivate.ShouldBeFalse();
    }

    [Fact]
    public void a_steps_record_says_whether_its_prompt_held_something_private()
    {
        var now = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        var projection = new TurnStepRecordProjection();
        TurnStepRecord Project(bool readPrivate)
        {
            var turn = Guid.NewGuid();
            var decided = new TurnStepDecided(turn, 1, Guid.NewGuid(), "jules", "x", [new RequestedCall("c1", "echo_tool", "{}")], null, [], now,
                ReadPrivate: readPrivate);
            return projection.Evolve(null, TurnStepRecord.IdFor(turn, 1), new JasperFx.Events.Event<TurnStepDecided>(decided))!;
        }

        Project(true).ReadPrivate.ShouldBeTrue();
        Project(false).ReadPrivate.ShouldBeFalse();
    }

    [Fact]
    public void a_second_grant_after_the_call_is_done_changes_nothing()
    {
        // The grant case only acts on a call that is waiting: a grant delivered again, after the call ran, must neither
        // reopen the call nor change who is said to have approved it.
        var now = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        var projection = new TurnStepRecordProjection();
        var turn = Guid.NewGuid();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var id = TurnStepRecord.IdFor(turn, 1);
        TurnStepRecord? record = null;
        void Apply(object e) => record = projection.Evolve(record, id, new JasperFx.Events.Event<object>(e));

        Apply(new TurnStepDecided(turn, 1, Guid.NewGuid(), "jules", null, [new RequestedCall("c1", "echo_tool", "{}")], null, [], now));
        Apply(new ApprovalRequested(turn, 1, "c1", "jules", "echo_tool", "{}", first, $"person:{first}", [first], [], "why", now.AddHours(1), now));
        Apply(new ApprovalDecided(turn, 1, "c1", true, first, null, "granted", now, Mode: ApprovalModes.Once));
        var call = record!.Calls.Single();
        (call.State, call.ApprovedBy, call.ApprovedMode).ShouldBe((StepCallState.Running, (Guid?)first, ApprovalModes.Once));
        Apply(new ToolCallCompleted(turn, 1, "c1", ToolOutcome.Succeeded, "out", $"person:{first}", [], [], false, now));
        call.State.ShouldBe(StepCallState.Done);

        Apply(new ApprovalDecided(turn, 1, "c1", true, second, null, "granted", now, Mode: ApprovalModes.Always));

        (call.State, call.ApprovedBy, call.ApprovedMode, call.Content).ShouldBe((StepCallState.Done, (Guid?)first, ApprovalModes.Once, "out"));
    }

    [Fact]
    public void a_list_stored_before_list_taint_reads_as_untagged()
    {
        var marten = new Marten.StoreOptions().Serializer();
        var json = marten.ToJson(new SharedList { Id = Guid.NewGuid(), Name = "Plans", Tags = ["work"] });
        json.ShouldContain("\"Tags\"", Case.Insensitive);

        var old = marten.FromJson<SharedList>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(json, "Tags"))));

        old.Tags.ShouldNotBeNull().ShouldBeEmpty();
        old.Name.ShouldBe("Plans");
    }

    [Fact]
    public void events_written_before_approval_modes_read_as_once()
    {
        var now = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        var marten = new Marten.StoreOptions().Serializer();
        T ReadStored<T>(T value, params string[] added)
        {
            var json = marten.ToJson(value!);
            foreach (var name in added) json.ShouldContain($"\"{name}\"", Case.Insensitive);
            return marten.FromJson<T>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(json, added))));
        }
        string[] keys = ["TurnKey", "StandingKey", "StandingLabel", "TurnLabel"];

        // The card's event, and the thread's pending approval made from it: no widening offered.
        var asked = ReadStored(new ApprovalRequested(Guid.NewGuid(), 1, "c1", "jules", "terminal", "{}", Guid.NewGuid(), "person:x", [], [],
            "why", now.AddHours(1), now, ["https://a.example/"], "danger:clean", "danger:clean", "Clean (in your own workspaces, with any agent)",
            "Clean, for any command in the rest of this reply"), keys);
        (asked.TurnKey, asked.StandingKey, asked.StandingLabel, asked.TurnLabel).ShouldBe((null, null, null, null));
        asked.SeenUrls.ShouldBe(["https://a.example/"]);
        asked.Reason.ShouldBe("why");
        var pending = PendingApproval.From(asked);
        (pending.TurnKey, pending.StandingKey, pending.StandingLabel, pending.TurnLabel).ShouldBe((null, null, null, null));
        var stored = ReadStored(new PendingApproval { CallId = "c1", TurnKey = "k", StandingKey = "s", StandingLabel = "l", TurnLabel = "t" }, keys);
        (stored.TurnKey, stored.StandingKey, stored.StandingLabel, stored.TurnLabel).ShouldBe((null, null, null, null));
        stored.CallId.ShouldBe("c1");

        // The decision: approved once, by no rule, allowing nothing.
        var by = Guid.NewGuid();
        var decided = ReadStored(new ApprovalDecided(Guid.NewGuid(), 1, "c1", true, by, null, "granted", now, now.AddSeconds(90),
            ApprovalModes.Turn, Guid.NewGuid(), "terminal", "person:x", "danger:clean"), "Mode", "Rule", "AllowTool", "AllowTarget", "AllowKey");
        decided.Mode.ShouldBe(ApprovalModes.Once);
        decided.Rule.ShouldBeNull();
        (decided.AllowTool, decided.AllowTarget, decided.AllowKey).ShouldBe((null, null, null));
        (decided.Granted, decided.By, decided.CallsEndBy).ShouldBe((true, by, now.AddSeconds(90)));

        // A record stored before allowances: none, and a grant read from an older event adds none.
        var turn = Guid.NewGuid();
        var record = ReadStored(new TurnRecord
        {
            Id = turn,
            Status = TurnStatus.Started,
            Allowances = [new TurnAllowance("terminal", "person:x", "danger:clean", by)],
            OpenCalls = [new OpenCall { Step = 1, CallId = "c1", Tool = "terminal", ArgumentsJson = "{}", AwaitingApproval = true }],
        }, "Allowances");
        record.Allowances.ShouldNotBeNull().ShouldBeEmpty();
        record.OpenCalls.ShouldHaveSingleItem().CallId.ShouldBe("c1");
        var after = new TurnRecordProjection().Evolve(record, turn, new JasperFx.Events.Event<ApprovalDecided>(decided with { TurnId = turn }));
        after.Allowances.ShouldBeEmpty();
        after.OpenCalls.ShouldHaveSingleItem().Granted.ShouldBeTrue();

        // The durable messages, as Wolverine stores and reads them.
        var wolverine = new WolverineOptions().DefaultSerializer;
        T ReadSent<T>(T message, params string[] added)
        {
            var json = Encoding.UTF8.GetString(wolverine.Write(new Envelope(message!)));
            foreach (var name in added) json.ShouldContain($"\"{name}\"", Case.Insensitive);
            return wolverine.ReadFromData(typeof(T), new Envelope { Data = Encoding.UTF8.GetBytes(WrittenBefore(json, added)) }).ShouldBeOfType<T>();
        }
        var needed = ReadSent(new ToolApprovalNeeded(Guid.NewGuid(), Guid.NewGuid(), 1, "c1", "why", "person:x", ["https://a.example/"],
            "composed-urls", "composed-urls:host:a.example", "Fetch addresses the agent writes itself on a.example",
            "Fetch any address the agent writes itself, for the rest of this reply"), keys);
        (needed.TurnKey, needed.StandingKey, needed.StandingLabel, needed.TurnLabel).ShouldBe((null, null, null, null));
        (needed.Reason, needed.Target).ShouldBe(("why", "person:x"));
        needed.SeenUrls.ShouldBe(["https://a.example/"]);

        var execute = ReadSent(new ExecuteTool(Guid.NewGuid(), Guid.NewGuid(), 1, new ToolCall("c1", "terminal", "{}"),
            new TurnContextWire(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), [], "jules", Guid.NewGuid()),
            now, Approved: true, ApprovedTarget: "person:x", BudgetSeconds: 210, ApprovedKey: "danger:clean", ApprovedMode: ApprovalModes.Turn),
            "ApprovedKey", "ApprovedMode");
        execute.ApprovedKey.ShouldBeNull();
        execute.ApprovedMode.ShouldBeNull();
        (execute.Approved, execute.ApprovedTarget, execute.BudgetSeconds).ShouldBe((true, "person:x", 210));
    }

    /// <summary>
    /// A card stored, or a need sent, before it carried whether its turn had read content from outside (scheduling S1, Task 5) reads that
    /// as unknown (null), which its grant takes as read: the reading that fails closed.
    /// </summary>
    [Fact]
    public void a_card_from_before_it_carried_the_outside_read_reads_as_unknown()
    {
        var now = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
        var marten = new Marten.StoreOptions().Serializer();
        T ReadStored<T>(T value)
        {
            var json = marten.ToJson(value!);
            json.ShouldContain("\"ReadOutside\"", Case.Insensitive);
            return marten.FromJson<T>(new MemoryStream(Encoding.UTF8.GetBytes(WrittenBefore(json, "ReadOutside"))));
        }

        var asked = ReadStored(new ApprovalRequested(Guid.NewGuid(), 1, "c1", "jules", "job_manage", "{}", Guid.NewGuid(), "person:x", [], [],
            "why", now.AddHours(1), now, ReadOutside: false));
        asked.ReadOutside.ShouldBeNull();
        asked.Reason.ShouldBe("why");
        PendingApproval.From(asked).ReadOutside.ShouldBeNull();
        ReadStored(new PendingApproval { CallId = "c1", ReadOutside = false }).ReadOutside.ShouldBeNull();
        // And as it is now: the fact is kept, either way, and the thread's pending approval copies it.
        PendingApproval.From(asked with { ReadOutside = false }).ReadOutside.ShouldBe(false);
        PendingApproval.From(asked with { ReadOutside = true }).ReadOutside.ShouldBe(true);

        var wolverine = new WolverineOptions().DefaultSerializer;
        var json = Encoding.UTF8.GetString(wolverine.Write(new Envelope(new ToolApprovalNeeded(Guid.NewGuid(), Guid.NewGuid(), 1, "c1", "why",
            "person:x", ReadOutside: false))));
        json.ShouldContain("\"ReadOutside\"", Case.Insensitive);
        var needed = wolverine.ReadFromData(typeof(ToolApprovalNeeded),
            new Envelope { Data = Encoding.UTF8.GetBytes(WrittenBefore(json, "ReadOutside")) }).ShouldBeOfType<ToolApprovalNeeded>();
        needed.ReadOutside.ShouldBeNull();
        (needed.Reason, needed.Target).ShouldBe(("why", "person:x"));
    }

    [Fact]
    public void a_turn_allowance_comes_only_from_a_grant_for_the_turn_that_names_what_it_allows()
    {
        var now = new DateTimeOffset(2026, 11, 12, 12, 0, 0, TimeSpan.Zero);
        var jeff = Guid.NewGuid();
        var projection = new TurnRecordProjection();
        List<TurnAllowance> After(ApprovalDecided decided)
        {
            var turn = Guid.NewGuid();
            var record = new TurnRecord
            {
                Id = turn,
                Status = TurnStatus.Started,
                OpenCalls = [new OpenCall { Step = 1, CallId = "c1", Tool = "terminal", ArgumentsJson = "{}", AwaitingApproval = true }],
            };
            return projection.Evolve(record, turn, new JasperFx.Events.Event<ApprovalDecided>(decided with { TurnId = turn })).Allowances;
        }
        var turnGrant = new ApprovalDecided(Guid.Empty, 1, "c1", true, jeff, null, "granted", now, null, ApprovalModes.Turn, null,
            "terminal", "person:x", "danger:clean");

        After(turnGrant).ShouldBe([new TurnAllowance("terminal", "person:x", "danger:clean", jeff)]);
        After(turnGrant with { Granted = false, Reason = "denied" }).ShouldBeEmpty();
        foreach (var mode in new[] { ApprovalModes.Once, ApprovalModes.Always, ApprovalModes.TurnAllowance, ApprovalModes.StandingRule })
            After(turnGrant with { Mode = mode }).ShouldBeEmpty(mode);
        After(turnGrant with { AllowTool = null }).ShouldBeEmpty();
        After(turnGrant with { AllowTarget = null }).ShouldBeEmpty();
        After(turnGrant with { AllowKey = null }).ShouldBeEmpty();
        After(turnGrant with { By = null }).ShouldBeEmpty();
    }

    /// <summary>
    /// A durable message frozen from the build before the guest fields were removed (remove-guests Step 0): serialized with the types as
    /// they were, through <c>new WolverineOptions().DefaultSerializer</c>, with every guest field true. Nothing in it is hand-typed.
    /// The control row is the same file with the guest keys taken out.
    /// </summary>
    private static string FrozenWire(string file, bool withTheGuestKeys, params string[] guestKeys)
    {
        var json = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "removed-guest-fields", file));
        foreach (var key in guestKeys) json.ShouldContain($"\"{key}\":true", Case.Sensitive, "the frozen payload holds the removed field, set");
        return withTheGuestKeys ? json : WrittenBefore(json, guestKeys);
    }

    /// <summary>The serializer a durable message is read back with: Wolverine's default, as the app leaves it.</summary>
    private static Wolverine.Runtime.Serialization.IMessageSerializer Wire => new WolverineOptions().DefaultSerializer;

    /// <summary>The type no longer has the member, so the stored key is one nothing reads.</summary>
    private static void NoLongerHas(Type type, string member) =>
        type.GetProperty(member).ShouldBeNull($"{type.Name}.{member} was removed with the guest role: the stored key is one this build does not read");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void an_execute_tool_queued_with_the_guest_field_still_reads(bool withTheGuestKey)
    {
        var json = FrozenWire("execute_tool_audience_has_guest.json", withTheGuestKey, "audienceHasGuest");

        var read = Wire.ReadFromData(typeof(ExecuteTool), new Envelope { Data = Encoding.UTF8.GetBytes(json) }).ShouldBeOfType<ExecuteTool>();

        (read.ThreadId, read.TurnId, read.Step).ShouldBe((Guid.Parse("0a000000-0000-4000-8000-000000000003"), Guid.Parse("0a000000-0000-4000-8000-000000000006"), 1));
        read.Call.ShouldBe(new ToolCall("call_1", "echo_tool", "{}"));
        read.Context.Speaker.ShouldBe(Guid.Parse("0a000000-0000-4000-8000-000000000004"));
        read.Context.Audience.ShouldBe([Guid.Parse("0a000000-0000-4000-8000-000000000004"), Guid.Parse("0a000000-0000-4000-8000-000000000005")]);
        read.SourceTags.ShouldBe(["work"]);
        (read.Approved, read.ReadPrivate, read.ReadOutside).ShouldBe((false, false, false));
        read.StartBy.ShouldBe(new DateTimeOffset(2026, 11, 17, 9, 31, 0, TimeSpan.Zero));
        NoLongerHas(typeof(ExecuteTool), "AudienceHasGuest");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void a_tool_executed_queued_with_the_guest_flags_still_reads(bool withTheGuestKeys)
    {
        var json = FrozenWire("tool_executed_guest_flags.json", withTheGuestKeys, "guestVisible", "writtenWithoutGuest");

        var read = Wire.ReadFromData(typeof(ToolExecuted), new Envelope { Data = Encoding.UTF8.GetBytes(json) }).ShouldBeOfType<ToolExecuted>();

        (read.CallId, read.Outcome, read.Content).ShouldBe(("call_1", ToolOutcome.Succeeded, "A result from before the guest flags went."));
        read.Scope.ShouldBe("room:0a000000-0000-4000-8000-000000000002");
        read.Tags.ShouldBe(["work"]);
        read.SharedWith.ShouldBeEmpty();
        (read.Truncated, read.Outside).ShouldBe((false, false));
        var part = read.Parts.ShouldNotBeNull().ShouldHaveSingleItem();
        (part.PartId, part.Kind, part.KindVersion).ShouldBe(("0a0000000000400080000000000000a9", "file", 1));
        Meshstead.Artifacts.FilePartData.TryParse(part.DataJson).ShouldNotBeNull().Title.ShouldBe("old.txt");
        NoLongerHas(typeof(ToolExecuted), "GuestVisible");
        NoLongerHas(typeof(PartOutput), "WrittenWithoutGuest");
    }
}
