using Marten;
using Microsoft.Extensions.Logging;
using Meshstead.Messages;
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

    private Task<object> HandleDirectlyAsync(ExecuteTool cmd, ILogger<ExecuteTool> logger, CancellationToken ct)
    {
        var services = f.Host.Services;
        return ExecuteToolHandler.Handle(cmd, services.GetRequiredService<ToolRegistry>(), services.GetRequiredService<ToolSettings>(),
            services.GetRequiredService<IDocumentStore>(), services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System, logger, ct);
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
}
