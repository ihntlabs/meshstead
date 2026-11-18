using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Artifacts;
using Meshstead.Messages;
using Meshstead.Rooms;
using Meshstead.Tools;
using Wolverine;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;

namespace Meshstead.Web.Tests.Api;

/// <summary>
/// The tools side of one round trip: <see cref="ExecuteTool"/> in, <see cref="ToolExecuted"/> or
/// <see cref="ToolApprovalNeeded"/> out. The replies are read from the tracked session; the turn side that handles
/// them finds no turn here and writes nothing (see ToolTurnTests).
/// </summary>
[Collection("meshstead")]
public class ExecuteToolTests(MeshsteadFixture f) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await f.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private readonly Guid _jeff = Guid.NewGuid();
    private readonly Guid _room = Guid.NewGuid();
    private readonly Guid _thread = Guid.NewGuid();
    private readonly Guid _turn = Guid.NewGuid();

    private TestTools Tools => f.Tools;

    private ExecuteTool Call(string tool, string args = "{}", string callId = "call_1", DateTimeOffset? startBy = null,
        bool approved = false, string? approvedTarget = null) =>
        new(_thread, _turn, 1, new ToolCall(callId, tool, args),
            new TurnContextWire(Guid.NewGuid(), _room, _thread, _jeff, [_jeff], "jules", _turn),
            startBy ?? DateTimeOffset.UtcNow.AddMinutes(1), approved, approvedTarget);

    private string RoomScope => $"room:{_room}";
    private string JeffScope => $"person:{_jeff}";

    /// <summary>Runs the message on the host and returns the one reply it cascaded.</summary>
    private async Task<object> ExecuteAsync(ExecuteTool cmd)
    {
        await f.EnsureThreadAsync(cmd.ThreadId);
        var tracked = await f.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).InvokeMessageAndWaitAsync(cmd);
        return tracked.Sent.AllMessages().Concat(tracked.NoRoutes.AllMessages())
            .Where(m => m is ToolExecuted or ToolApprovalNeeded).Distinct().ShouldHaveSingleItem();
    }

    private async Task<ToolExecuted> ExecutedAsync(ExecuteTool cmd) => (await ExecuteAsync(cmd)).ShouldBeOfType<ToolExecuted>();

    private async Task<ToolRun?> RunAsync(string callId = "call_1")
    {
        await using var q = f.Query();
        return await q.LoadAsync<ToolRun>($"{_turn:N}:{callId}");
    }

    [Fact]
    public void tool_calls_have_their_own_queue_and_timeout()
    {
        var destination = f.Host.GetRuntime().RoutingFor(typeof(ExecuteTool)).RouteForPublish(Call("echo_tool"), null)
            .ShouldHaveSingleItem().Destination.ShouldNotBeNull();
        destination.ToString().ShouldBe("local://tools/");

        var chain = f.Host.Services.GetRequiredService<HandlerGraph>().ChainFor<ExecuteTool>().ShouldNotBeNull();
        // The backstop above the longest tool (630 s); an ordinary tool is held to its own timeout by the handler.
        chain.ExecutionTimeoutInSeconds.ShouldBe(660);

        var endpoint = f.Host.GetRuntime().Endpoints.EndpointFor(destination).ShouldNotBeNull();
        endpoint.MaxDegreeOfParallelism.ShouldBe(8);
    }

    [Fact]
    public async Task a_tool_runs_and_answers_with_its_result()
    {
        var reply = await ExecutedAsync(Call("echo_tool", """{"text":"hello"}"""));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldBe("hello");
        reply.ThreadId.ShouldBe(_thread);
        reply.TurnId.ShouldBe(_turn);
        reply.Step.ShouldBe(1);
        reply.CallId.ShouldBe("call_1");
        reply.Scope.ShouldBe(RoomScope);
        reply.Tags.ShouldBeEmpty();
        reply.SharedWith.ShouldBeEmpty();
        reply.GuestVisible.ShouldBeFalse();
        reply.Truncated.ShouldBeFalse();
    }

    [Fact]
    public async Task an_unknown_tool_is_refused()
    {
        var reply = await ExecutedAsync(Call("no_such_tool"));

        reply.Outcome.ShouldBe(ToolOutcome.Refused);
        reply.Content.ShouldBe("There is no tool named 'no_such_tool'.");
        reply.Scope.ShouldBe(RoomScope);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("{not json")]
    [InlineData("")]
    public async Task arguments_that_are_not_an_object_are_refused(string args)
    {
        var reply = await ExecutedAsync(Call("echo_tool", args));

        reply.Outcome.ShouldBe(ToolOutcome.Refused);
        reply.Content.ShouldBe("The arguments were not a JSON object. Send the call again with valid JSON.");
        reply.Scope.ShouldBe(RoomScope);
    }

    [Fact]
    public async Task a_throwing_tool_is_a_failed_result_not_an_error()
    {
        var reply = await ExecutedAsync(Call("boom_tool"));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("kaboom");
        reply.Scope.ShouldBe(RoomScope);
    }

    [Fact]
    public async Task a_slow_tool_times_out_as_a_failed_result()
    {
        var started = DateTimeOffset.UtcNow;
        var reply = await ExecutedAsync(Call("slow_tool"));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("slow_tool did not finish within 0.2 seconds.");
        reply.Scope.ShouldBe(RoomScope);
        (DateTimeOffset.UtcNow - started).ShouldBeLessThan(TimeSpan.FromSeconds(4), "the tool was cut off, not waited out");
    }

    [Fact]
    public async Task a_write_tool_that_times_out_may_still_have_made_its_change()
    {
        var cmd = Call("slow_write_tool");

        var reply = await ExecutedAsync(cmd);

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("slow_write_tool did not finish within 0.2 seconds and may still have made its change. Check before trying again.");
        reply.Scope.ShouldBe(RoomScope);
        (await RunAsync()).ShouldNotBeNull().Reply.ShouldBeEquivalentTo(reply);
        (await ExecutedAsync(cmd)).ShouldBeEquivalentTo(reply);
        Tools.SlowWrite.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task a_tool_that_ignores_its_token_is_cut_off_and_keeps_its_scope()
    {
        var started = DateTimeOffset.UtcNow;
        var reply = await ExecutedAsync(Call("stubborn_tool"));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("stubborn_tool did not finish within 0.2 seconds.");
        (DateTimeOffset.UtcNow - started).ShouldBeLessThan(TimeSpan.FromSeconds(4), "the handler stopped waiting at the timeout");
        Tools.Stubborn.Finished.Task.IsCompleted.ShouldBeFalse("the tool is still running");

        // Given up on, the tool carries on; the scope it was handed must still be usable.
        Tools.Stubborn.Release.SetResult();
        var error = await Tools.Stubborn.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        error.ShouldBeNull();

        // ...and once the tool has ended, its scope is released.
        var probe = await Tools.Stubborn.Probe.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await probe.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task an_abandoned_tool_that_fails_later_is_logged()
    {
        Tools.Stubborn.ThrowAfterRelease = true;
        var logger = new CapturingLogger<ExecuteTool>();
        var cmd = Call("stubborn_tool", "{\"secret\":\"do-not-log\"}");

        await f.EnsureThreadAsync(cmd.ThreadId);
        var reply = (await HandleDirectlyAsync(cmd, logger, CancellationToken.None)).ShouldBeOfType<ToolExecuted>();
        reply.Content.ShouldBe("stubborn_tool did not finish within 0.2 seconds.");
        logger.Entries.ShouldNotContain(e => e.Level == LogLevel.Warning, "nothing has failed yet");

        Tools.Stubborn.Release.SetResult();
        var probe = await Tools.Stubborn.Probe.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await probe.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(10)); // logged before the scope is let go

        var warning = logger.Entries.ShouldHaveSingleItem();
        warning.Level.ShouldBe(LogLevel.Warning);
        warning.Exception.ShouldBeOfType<AggregateException>().InnerException.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("late kaboom");
        warning.Message.ShouldContain("stubborn_tool");
        warning.Message.ShouldContain("call_1");
        warning.Message.ShouldNotContain("do-not-log");
    }

    /// <summary>The thread must exist already (<see cref="RoomTestData.EnsureThreadAsync"/>): a call for one that does not is not run.</summary>
    private Task<object> HandleDirectlyAsync(ExecuteTool cmd, ILogger<ExecuteTool> logger, CancellationToken ct)
    {
        var services = f.Host.Services;
        return ExecuteToolHandler.Handle(cmd, services.GetRequiredService<ToolRegistry>(), services.GetRequiredService<ToolSettings>(),
            services.GetRequiredService<IDocumentStore>(), services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, logger, ct)!;
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<LogEntry> _entries = new();
        public IReadOnlyList<LogEntry> Entries => [.. _entries];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception));
    }

    [Fact]
    public async Task an_error_message_is_cut_to_2048_characters()
    {
        var reply = await ExecutedAsync(Call("long_boom_tool"));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe(new string('x', 2_048));
    }

    [Fact]
    public async Task a_write_stopped_by_the_handlers_own_cancellation_is_stored_as_uncertain()
    {
        var cmd = Call("hang_write_tool");
        using var cts = new CancellationTokenSource();

        await f.EnsureThreadAsync(cmd.ThreadId);
        var handling = HandleDirectlyAsync(cmd, f.Host.Services.GetRequiredService<ILogger<ExecuteTool>>(), cts.Token);
        await Tools.HangWrite.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();

        var reply = (await handling.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeOfType<ToolExecuted>();

        const string uncertain = "hang_write_tool may or may not have finished: it was interrupted. Check before trying again.";
        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe(uncertain);
        (await RunAsync()).ShouldNotBeNull().Reply.ShouldBeEquivalentTo(reply);
        Tools.HangWrite.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task a_null_result_is_a_failed_result_and_is_stored()
    {
        var cmd = Call("null_tool");

        var reply = await ExecutedAsync(cmd);

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("null_tool gave no result.");
        reply.Scope.ShouldBe(RoomScope);
        (await RunAsync()).ShouldNotBeNull().Reply.ShouldBeEquivalentTo(reply);
        (await ExecutedAsync(cmd)).ShouldBeEquivalentTo(reply);
        Tools.Null.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task a_result_with_no_visibility_is_a_failed_result_and_is_stored()
    {
        var cmd = Call("no_visibility_tool");

        var reply = await ExecutedAsync(cmd);

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("no_visibility_tool gave a result without saying who may see it.");
        reply.Scope.ShouldBe(RoomScope);
        (await RunAsync()).ShouldNotBeNull().Reply.ShouldBeEquivalentTo(reply);
        (await ExecutedAsync(cmd)).ShouldBeEquivalentTo(reply);
        Tools.NoVisibility.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task a_failure_outside_the_tool_is_a_failed_result_not_an_error()
    {
        var reply = await ExecutedAsync(Call("approval_boom_tool"));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("approval_boom_tool could not be run: something went wrong before it started.");
        reply.Scope.ShouldBe(RoomScope);
        (await RunAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task an_approved_call_to_a_tool_that_now_needs_no_approval_is_refused()
    {
        var reply = await ExecutedAsync(Call("write_tool", approved: true, approvedTarget: JeffScope));

        reply.Outcome.ShouldBe(ToolOutcome.Refused);
        reply.Content.ShouldBe("What this would change is no longer what was approved. Ask again.");
        Tools.Write.Runs.ShouldBe(0);
        (await RunAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task a_long_result_is_cut_and_marked()
    {
        f.Host.Services.GetRequiredService<ToolSettings>().MaxResultChars = 10;

        var reply = await ExecutedAsync(Call("echo_tool", """{"text":"0123456789abcdef"}"""));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        // Kept whole as an artifact (ArtifactTests).
        reply.Content.ShouldBe($"0123456789\n[Result cut at 10 characters. All 16 characters are saved as artifact {_turn:N}:call_1.]");
        reply.Truncated.ShouldBeTrue();

        var exact = await ExecutedAsync(Call("echo_tool", """{"text":"0123456789"}""", callId: "call_2"));
        exact.Content.ShouldBe("0123456789");
        exact.Truncated.ShouldBeFalse();
    }

    [Fact]
    public async Task a_tool_that_declines_is_a_failed_result_with_no_card_and_no_run()
    {
        foreach (var (callId, approved, target) in new[] { ("call_1", false, (string?)null), ("call_2", true, JeffScope) })
        {
            var reply = (await ExecuteAsync(Call("decline_tool", callId: callId, approved: approved, approvedTarget: target)))
                .ShouldBeOfType<ToolExecuted>($"approved: {approved}");

            reply.Outcome.ShouldBe(ToolOutcome.Failed);
            reply.Content.ShouldBe("There is nothing here to change.");
            reply.Scope.ShouldBe(RoomScope);
            (await RunAsync(callId)).ShouldBeNull("declined before the claim");
        }
        Tools.Decline.Runs.ShouldBe(0);
    }

    [Fact]
    public async Task a_destructive_tool_does_not_run_unapproved()
    {
        var reply = (await ExecuteAsync(Call("danger_tool"))).ShouldBeOfType<ToolApprovalNeeded>();

        reply.Reason.ShouldBe("danger_tool can't be undone.");
        reply.Target.ShouldBe(JeffScope);
        reply.CallId.ShouldBe("call_1");
        reply.TurnId.ShouldBe(_turn);
        Tools.Danger.Runs.ShouldBe(0);
        (await RunAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task a_destructive_tool_runs_once_approved()
    {
        var reply = await ExecutedAsync(Call("danger_tool", approved: true, approvedTarget: JeffScope));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Content.ShouldBe("done");
        Tools.Danger.Runs.ShouldBe(1);
        (await RunAsync()).ShouldNotBeNull().Reply.ShouldBeEquivalentTo(reply);
    }

    [Fact]
    public async Task the_result_carries_the_tools_visibility()
    {
        var secret = await ExecutedAsync(Call("secret_tool"));
        secret.Content.ShouldBe("code 4242");
        secret.Scope.ShouldBe(JeffScope);

        var work = await ExecutedAsync(Call("work_tool", callId: "call_2"));
        work.Content.ShouldBe("bonus 9000");
        work.Scope.ShouldBe(RoomScope);
        work.Tags.ShouldBe(["work"]);
    }

    [Fact]
    public async Task a_redelivered_write_call_does_not_run_twice()
    {
        var cmd = Call("write_tool");

        var first = await ExecutedAsync(cmd);
        var second = await ExecutedAsync(cmd);

        Tools.Write.Runs.ShouldBe(1);
        first.Outcome.ShouldBe(ToolOutcome.Succeeded);
        first.Content.ShouldBe("written");
        second.ShouldBeEquivalentTo(first);
        var run = (await RunAsync()).ShouldNotBeNull();
        run.Tool.ShouldBe("write_tool");
        run.FinishedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task a_write_call_redelivered_after_its_start_time_gets_its_answer_again()
    {
        var cmd = Call("write_tool");
        var first = await ExecutedAsync(cmd);

        // The same delivery arriving again once its start time has passed (after a restart, say). It already ran,
        // so it must not now be reported as "not run".
        var again = await ExecutedAsync(cmd with { StartBy = DateTimeOffset.UtcNow.AddSeconds(-1) });

        again.ShouldBeEquivalentTo(first);
        Tools.Write.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task a_write_that_failed_is_answered_with_the_same_failure_and_not_rerun()
    {
        Tools.Write.ThrowAfterCounting = true;
        var cmd = Call("write_tool");

        var first = await ExecutedAsync(cmd);
        Tools.Write.ThrowAfterCounting = false;
        var second = await ExecutedAsync(cmd);

        first.Outcome.ShouldBe(ToolOutcome.Failed);
        first.Content.ShouldBe("crashed mid-run");
        second.ShouldBeEquivalentTo(first);
        Tools.Write.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task a_write_call_interrupted_mid_run_is_reported_uncertain_and_not_rerun()
    {
        // What a crash mid-run leaves behind: the claim, and no reply.
        await using (var session = f.Host.DocumentStore().LightweightSession())
        {
            session.Insert(new ToolRun { Id = $"{_turn:N}:call_1", Tool = "write_tool", StartedAt = DateTimeOffset.UtcNow.AddSeconds(-30) });
            await session.SaveChangesAsync();
        }

        var reply = await ExecutedAsync(Call("write_tool"));

        reply.Outcome.ShouldBe(ToolOutcome.Failed);
        reply.Content.ShouldBe("write_tool may or may not have finished: it was interrupted. Check before trying again.");
        reply.Scope.ShouldBe(RoomScope);
        Tools.Write.Runs.ShouldBe(0);
    }

    [Fact]
    public async Task two_deliveries_at_once_run_a_write_call_once()
    {
        // Both deliveries get past the look for an earlier run before either claims this one, so only the
        // unique insert of the ToolRun can keep the second from running the tool.
        var bothChecked = new Barrier(2);
        Tools.Write.BeforeApprovalCheck = () => Task.Run(() => bothChecked.SignalAndWait(TimeSpan.FromSeconds(10)).ShouldBeTrue());
        var cmd = Call("write_tool");

        await f.EnsureThreadAsync(cmd.ThreadId);
        async Task<ToolExecuted> InvokeAsync()
        {
            await using var scope = f.Host.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync<ToolExecuted>(cmd, timeout: TimeSpan.FromSeconds(30));
        }

        var replies = await Task.WhenAll(InvokeAsync(), InvokeAsync());

        Tools.Write.Runs.ShouldBe(1);
        var contents = replies.Select(r => r.Content).ToList();
        contents.Remove("written").ShouldBeTrue("one delivery ran the tool");
        // The other found the winner still running (uncertain) or already finished (the same reply).
        contents.ShouldHaveSingleItem().ShouldBeOneOf("written", "write_tool may or may not have finished: it was interrupted. Check before trying again.");
    }

    [Fact]
    public async Task a_read_call_is_simply_run_again()
    {
        var cmd = Call("echo_tool", """{"text":"again"}""");

        var first = await ExecutedAsync(cmd);
        var second = await ExecutedAsync(cmd);

        first.Outcome.ShouldBe(ToolOutcome.Succeeded);
        second.Outcome.ShouldBe(ToolOutcome.Succeeded);
        second.Content.ShouldBe("again");
        (await RunAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task an_approved_call_runs_only_against_the_approved_target()
    {
        const string changed = "What this would change is no longer what was approved. Ask again.";
        var sharedRoom = $"room:{Guid.NewGuid()}";
        Tools.Target.Resolves = Scope.Person(new PersonId(_jeff));

        var other = await ExecutedAsync(Call("target_tool", callId: "call_1", approved: true, approvedTarget: sharedRoom));
        other.Outcome.ShouldBe(ToolOutcome.Refused);
        other.Content.ShouldBe(changed);
        other.Scope.ShouldBe(RoomScope);
        Tools.Target.Runs.ShouldBe(0);
        (await RunAsync("call_1")).ShouldBeNull();

        var none = await ExecutedAsync(Call("target_tool", callId: "call_2", approved: true, approvedTarget: null));
        none.Outcome.ShouldBe(ToolOutcome.Refused);
        none.Content.ShouldBe(changed);
        Tools.Target.Runs.ShouldBe(0);

        // Canonical text: the same scope written in upper case is the same scope.
        var same = await ExecutedAsync(Call("target_tool", callId: "call_3", approved: true, approvedTarget: JeffScope.ToUpperInvariant().Replace("PERSON", "person")));
        same.Outcome.ShouldBe(ToolOutcome.Succeeded);
        same.Content.ShouldBe("changed");
        Tools.Target.Runs.ShouldBe(1);
    }

    [Fact]
    public async Task a_write_call_past_its_start_time_is_not_run()
    {
        var late = DateTimeOffset.UtcNow.AddSeconds(-1);

        var write = await ExecutedAsync(Call("write_tool", startBy: late));
        write.Outcome.ShouldBe(ToolOutcome.Failed);
        write.Content.ShouldBe("write_tool waited too long to start and was not run.");
        write.Scope.ShouldBe(RoomScope);
        Tools.Write.Runs.ShouldBe(0);
        (await RunAsync()).ShouldBeNull();

        var read = await ExecutedAsync(Call("echo_tool", """{"text":"still"}""", callId: "call_2", startBy: late));
        read.Outcome.ShouldBe(ToolOutcome.Succeeded);
        read.Content.ShouldBe("still");
    }

    // --- Tool outputs (files a result shows in the chat) ---

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);
    private static readonly byte[] Html = Text("<!doctype html><html><body><p>hi</p></body></html>");

    private Task<Stream?> StoredAsync(string id) =>
        f.Host.Services.GetRequiredService<IArtifactFileStore>().OpenReadAsync(_thread, id, CancellationToken.None);

    private async Task<bool> HasBytesAsync(string id)
    {
        await using var stream = await StoredAsync(id);
        return stream is not null;
    }

    private static string NotShown(string title, string reason) => $"The file '{title}' was not shown: {reason}.";

    /// <summary>An output of a kind the server has never heard of.</summary>
    private sealed record OddOutput(string What) : ToolOutput;

    [Fact]
    public async Task a_failed_result_adds_no_part_and_deletes_its_bytes()
    {
        Tools.Files.Files = [(Text("half done"), "half.txt")];
        Tools.Files.Outcome = ToolOutcome.Failed;
        Tools.Files.Content = "it broke";

        var failed = await ExecutedAsync(Call("file_tool"));

        failed.Outcome.ShouldBe(ToolOutcome.Failed);
        failed.Parts.ShouldBeNull();
        failed.Content.ShouldBe("it broke");
        (await HasBytesAsync(Tools.Files.Ids.ShouldHaveSingleItem())).ShouldBeFalse();

        // Control: the same file on a result that succeeded is shown, and its bytes stay.
        Tools.Files.Outcome = ToolOutcome.Succeeded;
        Tools.Files.Ids = [];
        var ok = await ExecutedAsync(Call("file_tool", callId: "call_2"));
        ok.Parts.ShouldNotBeNull().ShouldHaveSingleItem().PartId.ShouldBe(Tools.Files.Ids.ShouldHaveSingleItem());
        (await HasBytesAsync(Tools.Files.Ids[0])).ShouldBeTrue();
    }

    [Fact]
    public async Task an_output_whose_bytes_are_missing_is_not_shown_and_the_model_is_told()
    {
        Tools.Files.Files = [(Text("gone"), "lost.txt"), (Text("here"), "kept.txt")];
        Tools.Files.Unwritten = [0];

        var reply = await ExecutedAsync(Call("file_tool"));

        reply.Outcome.ShouldBe(ToolOutcome.Succeeded);
        reply.Parts.ShouldNotBeNull().ShouldHaveSingleItem().PartId.ShouldBe(Tools.Files.Ids[1]);
        reply.Content.ShouldBe("made it\n" + NotShown("lost.txt", "its bytes were not found"));
    }

    [Fact]
    public async Task an_id_that_is_not_ours_or_an_output_of_an_unknown_kind_is_not_shown_and_said()
    {
        Tools.Files.Files = [(Text("fine"), "fine.txt")];
        Tools.Files.Extra = [new FileOutput("../" + ArtifactIds.New()[3..], "escape.txt"), new OddOutput("a card"), new FileOutput(null!, "none.txt")];

        var reply = await ExecutedAsync(Call("file_tool"));

        reply.Parts.ShouldNotBeNull().ShouldHaveSingleItem().PartId.ShouldBe(Tools.Files.Ids[0]);
        reply.Content.ShouldBe(string.Join("\n", "made it",
            NotShown("escape.txt", "its bytes were not found"),
            "An output of a kind this server doesn't know was not shown.",
            NotShown("none.txt", "its bytes were not found")));
    }

    [Fact]
    public async Task eleven_outputs_on_one_result_show_ten()
    {
        f.Host.Services.GetRequiredService<ArtifactSettings>().MaxFilesPerTurn.ShouldBe(10);
        Tools.Files.Files = [.. Enumerable.Range(1, 11).Select(i => (Text($"file {i}"), $"f{i}.txt"))];

        var reply = await ExecutedAsync(Call("file_tool"));

        reply.Parts.ShouldNotBeNull().Select(p => p.PartId).ShouldBe(Tools.Files.Ids.Take(10));
        reply.Content.ShouldBe("made it\n" + NotShown("f11.txt", "this result already shows 10 files, the most one result may show"));
        (await HasBytesAsync(Tools.Files.Ids[10])).ShouldBeFalse();
        (await HasBytesAsync(Tools.Files.Ids[9])).ShouldBeTrue();
    }

    [Fact]
    public async Task a_repeated_id_on_one_result_is_shown_once_and_its_bytes_are_kept()
    {
        var id = ArtifactIds.New();
        await f.Host.Services.GetRequiredService<IArtifactFileStore>().WriteAsync(_thread, id, new MemoryStream(Text("once")), 100, CancellationToken.None);
        // The same file named twice, at a limit of one: it is not counted twice, nor deleted as if the second had failed.
        f.Host.Services.GetRequiredService<ArtifactSettings>().MaxFilesPerTurn = 1;
        Tools.Files.Extra = [new FileOutput(id, "once.txt"), new FileOutput(id, "again.txt")];

        var reply = await ExecutedAsync(Call("file_tool"));

        var part = reply.Parts.ShouldNotBeNull().ShouldHaveSingleItem();
        part.PartId.ShouldBe(id);
        FilePartData.TryParse(part.DataJson).ShouldNotBeNull().Title.ShouldBe("once.txt");
        reply.Content.ShouldBe("made it");
        (await HasBytesAsync(id)).ShouldBeTrue();
    }

    [Fact]
    public async Task the_server_keeps_a_tools_extension_only_when_it_is_plain()
    {
        var plain = ArtifactIds.New();
        var odd = ArtifactIds.New();
        var store = f.Host.Services.GetRequiredService<IArtifactFileStore>();
        await store.WriteAsync(_thread, plain, new MemoryStream(Text("one")), 100, CancellationToken.None);
        await store.WriteAsync(_thread, odd, new MemoryStream(Text("two")), 100, CancellationToken.None);
        Tools.Files.Extra = [new FileOutput(plain, "One", FileExtension: "HTML"), new FileOutput(odd, "Two", FileExtension: "txt\r\nSet-Cookie: x=1")];

        var reply = await ExecutedAsync(Call("file_tool"));

        var parts = reply.Parts.ShouldNotBeNull();
        parts.Count.ShouldBe(2);
        FilePartData.TryParse(parts.Single(p => p.PartId == plain).DataJson).ShouldNotBeNull().FileExtension.ShouldBe("html");
        var oddData = parts.Single(p => p.PartId == odd).DataJson;
        FilePartData.TryParse(oddData).ShouldNotBeNull().FileExtension.ShouldBeNull();
        oddData.ShouldNotContain("Set-Cookie");
    }

    [Fact]
    public async Task a_file_over_the_size_limit_is_not_shown_and_its_bytes_are_deleted()
    {
        f.Host.Services.GetRequiredService<ArtifactSettings>().MaxFileBytes = 1_000;
        Tools.Files.Files = [(new byte[1_000], "exact.bin"), (new byte[1_001], "over.bin")];

        var reply = await ExecutedAsync(Call("file_tool"));

        var part = reply.Parts.ShouldNotBeNull().ShouldHaveSingleItem();
        part.PartId.ShouldBe(Tools.Files.Ids[0]);
        FilePartData.TryParse(part.DataJson).ShouldNotBeNull().Size.ShouldBe(1_000);
        reply.Content.ShouldBe("made it\n" + NotShown("over.bin", "it is larger than 1000 bytes, the most one shared file may be"));
        (await HasBytesAsync(Tools.Files.Ids[1])).ShouldBeFalse();
        (await HasBytesAsync(Tools.Files.Ids[0])).ShouldBeTrue();
    }

    [Fact]
    public async Task the_server_not_the_tool_decides_type_size_hash_and_provenance()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
        // The tool calls HTML a picture; the second title is all marks that hide or reverse text, the third has a slash.
        Tools.Files.Files = [(Html, "x.png"), (png, "‮​ "), (Text("{\"a\":1}"), "notes/../data.json")];

        var reply = await ExecutedAsync(Call("file_tool"));

        var parts = reply.Parts.ShouldNotBeNull();
        parts.Count.ShouldBe(3);
        parts.ShouldAllBe(p => p.Kind == TurnPartKinds.File && p.KindVersion == TurnPartKinds.FileVersion);

        var html = FilePartData.TryParse(parts[0].DataJson).ShouldNotBeNull();
        parts[0].PartId.ShouldBe(Tools.Files.Ids[0]);
        html.ArtifactId.ShouldBe(Tools.Files.Ids[0]);
        html.Title.ShouldBe("x.png");
        html.MediaType.ShouldBe("text/plain");
        html.Display.ShouldBe(FileDisplay.Text);
        html.Source.ShouldBeTrue();
        html.Size.ShouldBe(Html.Length);
        html.Sha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(Html)));
        html.Provenance.ShouldBe(FileProvenance.FromTool("file_tool"));
        html.Provenance.Class.ShouldBe("supplied");
        html.Provenance.By.ShouldBe("tool");
        html.Provenance.Label.ShouldBe("Fetched by file_tool");
        parts[0].Summary.ShouldBe($"File: x.png, {Html.Length} bytes, fetched by file_tool");
        parts[0].Summary.ShouldBe(html.Summary());
        parts[0].DataJson.ShouldBe(html.ToJson());

        var image = FilePartData.TryParse(parts[1].DataJson).ShouldNotBeNull();
        image.MediaType.ShouldBe("image/png");
        image.Display.ShouldBe(FileDisplay.Image);
        // Nothing was left of the title: the file's own name, its id.
        image.Title.ShouldBe(Tools.Files.Ids[1]);

        var json = FilePartData.TryParse(parts[2].DataJson).ShouldNotBeNull();
        json.MediaType.ShouldBe("application/json");
        json.Title.ShouldBe("notes-..-data.json");
    }

    [Fact]
    public async Task a_long_result_with_a_file_keeps_its_part()
    {
        f.Host.Services.GetRequiredService<ToolSettings>().MaxResultChars = 10;
        Tools.Files.Files = [(Text("kept"), "kept.txt"), (Text("gone"), "lost.txt")];
        Tools.Files.Unwritten = [1];
        Tools.Files.Content = "0123456789";

        // A turn that read something private: narrowed on the way out, on the spilled path.
        var reply = await ExecutedAsync(Call("file_tool") with { ReadPrivate = true });

        reply.Truncated.ShouldBeTrue();
        reply.Parts.ShouldNotBeNull().ShouldHaveSingleItem().PartId.ShouldBe(Tools.Files.Ids[0]);
        // The note made it too long: it was added before the length was checked, so it is in the artifact, not the prompt.
        reply.Content.ShouldStartWith("0123456789\n[Result cut at 10 characters.");
        var artifact = (await f.AllArtifactsAsync()).ShouldHaveSingleItem();
        artifact.Text.ShouldBe("0123456789\n" + NotShown("lost.txt", "its bytes were not found"));
        artifact.Scope.ShouldBe(reply.Scope);
        reply.Scope.ShouldNotBe(RoomScope);
    }

    [Fact]
    public async Task a_narrowed_result_keeps_its_parts()
    {
        Tools.Files.Files = [(Text("kept"), "kept.txt")];

        var reply = await ExecutedAsync(Call("file_tool") with { ReadPrivate = true });

        reply.Scope.ShouldNotBe(RoomScope);
        reply.Truncated.ShouldBeFalse();
        reply.Parts.ShouldNotBeNull().ShouldHaveSingleItem().PartId.ShouldBe(Tools.Files.Ids[0]);
    }

    private async Task<string> StoreAsync(Guid thread, string text)
    {
        var id = ArtifactIds.New();
        await f.Host.Services.GetRequiredService<IArtifactFileStore>().WriteAsync(thread, id, new MemoryStream(Text(text)), 1_000, CancellationToken.None);
        return id;
    }

    /// <summary>A file part already shown in <paramref name="thread"/>, so its id names a <see cref="ChatArtifact"/>.</summary>
    private async Task SeedPartAsync(Guid thread, string id)
    {
        var data = new FilePartData(id, "earlier.txt", "text/plain", 7, new string('a', 64), FileDisplay.Text, false, FileProvenance.FromTool("file_tool"));
        await using var session = f.Host.DocumentStore().LightweightSession();
        session.Events.Append(thread, new TurnPartAdded(Guid.NewGuid(), 1, id, TurnPartKinds.File, TurnPartKinds.FileVersion, "c0", data.Summary(),
            data.ToJson(), JeffScope, [], [], false, DateTimeOffset.UtcNow));
        await session.SaveChangesAsync();
        await using var q = f.Query();
        (await q.LoadAsync<ChatArtifact>(id)).ShouldNotBeNull();
    }

    private static string AlreadyUsed(string title) => NotShown(title, "its id already names another file");

    /// <summary>A call in a real chat, so a part can be appended to its stream.</summary>
    private ExecuteTool InThread(Guid thread, string callId = "call_1")
    {
        var cmd = Call("file_tool", callId: callId);
        return cmd with { ThreadId = thread, Context = cmd.Context with { Thread = thread } };
    }

    private async Task<bool> HasBytesAsync(Guid thread, string id)
    {
        await using var stream = await f.Host.Services.GetRequiredService<IArtifactFileStore>().OpenReadAsync(thread, id, CancellationToken.None);
        return stream is not null;
    }

    [Fact]
    public async Task an_id_already_shown_is_not_shown_again_and_its_bytes_are_kept()
    {
        var fam = await f.FamilyAsync();
        // One shown in this chat, one shown in another; each has bytes under this chat too.
        var here = await StoreAsync(fam.GThread, "earlier");
        await SeedPartAsync(fam.GThread, here);
        var elsewhere = await StoreAsync(fam.GThread, "other's");
        await SeedPartAsync(fam.PJThread, elsewhere);
        // At a limit of one, after a fresh file: an over-limit claimed id is still kept, not deleted.
        f.Host.Services.GetRequiredService<ArtifactSettings>().MaxFilesPerTurn = 1;
        Tools.Files.Files = [(Text("fresh"), "fresh.txt")];
        Tools.Files.Extra = [new FileOutput(here, "again.txt"), new FileOutput(elsewhere, "theirs.txt")];

        var reply = await ExecutedAsync(InThread(fam.GThread));

        // Control: the fresh id is shown.
        reply.Parts.ShouldNotBeNull().ShouldHaveSingleItem().PartId.ShouldBe(Tools.Files.Ids[0]);
        reply.Content.ShouldBe(string.Join("\n", "made it", AlreadyUsed("again.txt"), AlreadyUsed("theirs.txt")));
        (await HasBytesAsync(fam.GThread, here)).ShouldBeTrue();
        (await HasBytesAsync(fam.GThread, elsewhere)).ShouldBeTrue();
    }

    [Fact]
    public async Task a_failed_result_naming_an_id_already_shown_keeps_its_bytes()
    {
        var fam = await f.FamilyAsync();
        var here = await StoreAsync(fam.GThread, "earlier");
        await SeedPartAsync(fam.GThread, here);
        Tools.Files.Files = [(Text("fresh"), "fresh.txt")];
        Tools.Files.Extra = [new FileOutput(here, "again.txt")];
        Tools.Files.Outcome = ToolOutcome.Failed;

        var reply = await ExecutedAsync(InThread(fam.GThread));

        reply.Parts.ShouldBeNull();
        (await HasBytesAsync(fam.GThread, here)).ShouldBeTrue();
        // Control: the failed result's own fresh file is deleted as before.
        (await HasBytesAsync(fam.GThread, Tools.Files.Ids.ShouldHaveSingleItem())).ShouldBeFalse();
    }

    [Fact]
    public async Task a_valid_id_whose_bytes_are_in_another_thread_is_not_shown_and_they_are_kept()
    {
        var other = Guid.NewGuid();
        var theirs = await StoreAsync(other, "another chat's");
        Tools.Files.Extra = [new FileOutput(theirs, "borrowed.txt")];

        var reply = await ExecutedAsync(Call("file_tool"));

        reply.Parts.ShouldBeNull();
        reply.Content.ShouldBe("made it\n" + NotShown("borrowed.txt", "its bytes were not found"));
        await using var stream = await f.Host.Services.GetRequiredService<IArtifactFileStore>().OpenReadAsync(other, theirs, CancellationToken.None);
        stream.ShouldNotBeNull();
        // Control: stored under this thread, the same kind of file is shown.
        var mine = await StoreAsync(_thread, "this chat's");
        Tools.Files.Extra = [new FileOutput(mine, "mine.txt")];
        (await ExecutedAsync(Call("file_tool", callId: "call_2"))).Parts.ShouldNotBeNull().ShouldHaveSingleItem().PartId.ShouldBe(mine);
    }

    [Fact]
    public void a_tool_executed_without_parts_reads_as_none()
    {
        var wolverine = new WolverineOptions().DefaultSerializer;
        var part = new PartOutput(ArtifactIds.New(), TurnPartKinds.File, TurnPartKinds.FileVersion, "File: a.txt, 1 bytes, fetched by x", "{}");
        var message = new ToolExecuted(_thread, _turn, 2, "c1", ToolOutcome.Succeeded, "done", RoomScope, ["work"], [_jeff], false, false, [part]);
        var json = Encoding.UTF8.GetString(wolverine.Write(new Envelope(message)));
        json.ShouldContain("\"Parts\"", Case.Insensitive);

        // As a message from before the field was written: no Parts property at all.
        var node = JsonNode.Parse(json)!.AsObject();
        var key = node.Select(p => p.Key).Single(k => k.Equals("Parts", StringComparison.OrdinalIgnoreCase));
        node.Remove(key);
        var old = wolverine.ReadFromData(typeof(ToolExecuted), new Envelope { Data = Encoding.UTF8.GetBytes(node.ToJsonString()) })
            .ShouldBeOfType<ToolExecuted>();
        old.Parts.ShouldBeNull();
        old.Content.ShouldBe("done");
        old.Step.ShouldBe(2);
        old.Tags.ShouldBe(["work"]);
        old.SharedWith.ShouldBe([_jeff]);

        // Control: today's message keeps them.
        var current = wolverine.ReadFromData(typeof(ToolExecuted), new Envelope { Data = Encoding.UTF8.GetBytes(json) }).ShouldBeOfType<ToolExecuted>();
        current.Parts.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(part);
    }

    [Fact]
    public void a_part_from_before_the_mark_reads_as_unmarked()
    {
        var wolverine = new WolverineOptions().DefaultSerializer;
        var part = new PartOutput(ArtifactIds.New(), TurnPartKinds.File, TurnPartKinds.FileVersion, "File: a.txt, 1 bytes, fetched by x", "{}",
            WrittenWithoutGuest: true);
        var message = new ToolExecuted(_thread, _turn, 2, "c1", ToolOutcome.Succeeded, "done", RoomScope, [], [], false, false, [part]);
        var json = Encoding.UTF8.GetString(wolverine.Write(new Envelope(message)));

        // As a message from before the mark existed: the part has no such property.
        var node = JsonNode.Parse(json)!.AsObject();
        var parts = node.Single(p => p.Key.Equals("Parts", StringComparison.OrdinalIgnoreCase)).Value!.AsArray();
        var onPart = parts[0]!.AsObject();
        onPart.Remove(onPart.Select(p => p.Key).Single(k => k.Equals("WrittenWithoutGuest", StringComparison.OrdinalIgnoreCase)));
        var old = wolverine.ReadFromData(typeof(ToolExecuted), new Envelope { Data = Encoding.UTF8.GetBytes(node.ToJsonString()) })
            .ShouldBeOfType<ToolExecuted>();
        old.Parts.ShouldNotBeNull().ShouldHaveSingleItem().WrittenWithoutGuest.ShouldBeFalse();

        // Control: today's message keeps the mark.
        var current = wolverine.ReadFromData(typeof(ToolExecuted), new Envelope { Data = Encoding.UTF8.GetBytes(json) }).ShouldBeOfType<ToolExecuted>();
        current.Parts.ShouldNotBeNull().ShouldHaveSingleItem().WrittenWithoutGuest.ShouldBeTrue();
    }

    /// <summary>A query session that fails whatever it is asked, as a database that can't be reached does.</summary>
    public class FailingQuerySession : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException("The database can't be reached.");
    }

    [Fact]
    public async Task a_file_whose_id_could_not_be_checked_is_not_said_to_name_another()
    {
        var id = await StoreAsync(_thread, "fresh");
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddLogging()
            .AddSingleton(f.Host.Services.GetRequiredService<ArtifactSettings>())
            .AddSingleton(f.Host.Services.GetRequiredService<IArtifactFileStore>())
            .AddSingleton(new ChatArtifactStore(System.Reflection.DispatchProxy.Create<IQuerySession, FailingQuerySession>()))
            .BuildServiceProvider();
        var tool = new ToolDefinition("file_tool", "", "{}", ToolEffect.Read, TimeSpan.FromSeconds(10));

        var (parts, notes) = await ToolOutputChecks.CheckAsync([new FileOutput(id, "fresh.txt"), new FileOutput(ArtifactIds.New(), "other.txt")],
            Call("file_tool"), tool, services, CancellationToken.None);

        parts.ShouldBeEmpty();
        // Said once, and never that its id is taken: that was not found out.
        notes.ShouldBe(ToolOutputChecks.Unchecked);
        notes.ShouldNotContain(ToolOutputChecks.AlreadyUsed);
        // Not deleted either: whether they are another part's bytes could not be told.
        (await HasBytesAsync(_thread, id)).ShouldBeTrue();
    }
}
