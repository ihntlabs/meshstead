using System.Text.Json;
using Meshstead.Artifacts;
using Meshstead.Tools;

namespace Meshstead.Web.Tests;

/// <summary>
/// The tools the test host registers, and nothing else does. They are singletons, like every tool; the
/// counters and switches on them are reset by <see cref="MeshsteadFixture.ResetAsync"/>.
/// </summary>
public sealed class TestTools
{
    private const string TextSchema = """{"type":"object","properties":{"text":{"type":"string"}}}""";
    private const string NoArgs = """{"type":"object","properties":{}}""";

    public EchoTool Echo { get; } = new();
    public BoomTool Boom { get; } = new();
    public SlowTool Slow { get; } = new();
    public DangerTool Danger { get; } = new();
    public RoomDangerTool RoomDanger { get; } = new();
    public TargetTool Target { get; } = new();
    public WriteTool Write { get; } = new();
    public SecretTool Secret { get; } = new();
    public WorkTool Work { get; } = new();
    public SlowWriteTool SlowWrite { get; } = new();
    public HangWriteTool HangWrite { get; } = new();
    public StubbornTool Stubborn { get; } = new();
    public LongBoomTool LongBoom { get; } = new();
    public NullTool Null { get; } = new();
    public NoVisibilityTool NoVisibility { get; } = new();
    public ApprovalBoomTool ApprovalBoom { get; } = new();
    public DeclineTool Decline { get; } = new();
    public LongTool Long { get; } = new();
    public LongAskTool LongAsk { get; } = new();
    public HeldTool Held { get; } = new();
    public EchoWriteTool EchoWrite { get; } = new();
    public AskEchoTool AskEcho { get; } = new();
    public FakeSearchTool FakeSearch { get; } = new();
    public FileTool Files { get; } = new();
    public SkillChangeTool SkillChange { get; } = new();
    public ContextProbeTool ContextProbe { get; } = new("context_probe_tool", ToolEffect.Read);
    /// <summary>As <see cref="ContextProbe"/>, but destructive: it runs only once its card is granted, with the grant's context.</summary>
    public ContextProbeTool ContextProbeAsk { get; } = new("context_probe_ask_tool", ToolEffect.Destructive);
    public OutsideResultTool OutsideResult { get; } = new();
    public OutsideWriteTool OutsideWrite { get; } = new();
    public AccountTool Account { get; } = new();
    public ConnectionTool Connection { get; } = new();

    public IEnumerable<ITool> All =>
        [Echo, Boom, Slow, Danger, RoomDanger, Target, Write, Secret, Work, SlowWrite, HangWrite, Stubborn, LongBoom, Null, NoVisibility, ApprovalBoom, Decline,
            Long, LongAsk, Held, EchoWrite, AskEcho, FakeSearch, Files, SkillChange, ContextProbe, ContextProbeAsk, OutsideResult, OutsideWrite, Account, Connection];

    /// <summary>Every gate a test can hold a tool at, with the tool's name.</summary>
    public IEnumerable<(string Name, Hold Gate)> Gates => [("long_tool", Long.Gate), ("long_ask_tool", LongAsk.Gate), ("held_tool", Held.Gate)];

    /// <summary>Opens every gate, so the runs held at them go on.</summary>
    public void ReleaseHeld()
    {
        foreach (var (_, gate) in Gates) gate.Release();
    }

    public void Reset()
    {
        Echo.Runs = 0;
        Boom.Message = "kaboom";
        Secret.BeforeRun = null;
        Danger.Runs = 0;
        RoomDanger.Runs = 0;
        RoomDanger.BeforeRun = null;
        Target.Runs = 0;
        Target.Resolves = null;
        Target.ResolvesFor.Clear();
        Write.Runs = 0;
        Write.ThrowAfterCounting = false;
        Write.BeforeApprovalCheck = null;
        EchoWrite.Runs = 0;
        FakeSearch.Runs = 0;
        FakeSearch.LastArguments = null;
        SlowWrite.Runs = 0;
        HangWrite.Runs = 0;
        HangWrite.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Stubborn.Reset();
        Null.Runs = 0;
        NoVisibility.Runs = 0;
        Decline.Runs = 0;
        Long.Gate.Reset();
        LongAsk.Gate.Reset();
        Held.Gate.Reset();
        Files.Reset();
        SkillChange.ChangeId = Guid.Empty;
        ContextProbe.Seen.Clear();
        ContextProbeAsk.Seen.Clear();
        OutsideResult.FromOutside = true;
        OutsideWrite.Runs = 0;
        Account.Reset();
        Connection.LeftOnRequest.Clear();
    }

    private static Visibility Room(TurnContext ctx) => Visibility.Of(Scope.Room(ctx.Room));

    public abstract class TestTool(string name, ToolEffect effect, string schema = NoArgs, TimeSpan? timeout = null, bool providesAddresses = false,
        bool bringsOutsideContent = false) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, $"{name}, for tests.", schema, effect, timeout ?? TimeSpan.FromSeconds(10), providesAddresses,
            bringsOutsideContent);

        public virtual Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult<ApprovalNeed?>(null);

        public abstract Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct);
    }

    /// <summary>
    /// Records the context each call ran with: the one the tools side rebuilt from the call's wire
    /// (<c>TurnContextWire.ToContext</c>), not the turn's own. Answers "seen", scoped to the room.
    /// </summary>
    public sealed class ContextProbeTool(string name, ToolEffect effect) : TestTool(name, effect)
    {
        public System.Collections.Concurrent.ConcurrentQueue<TurnContext> Seen { get; } = new();

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Seen.Enqueue(ctx);
            return Task.FromResult(ToolResult.Ok("seen", Room(ctx)));
        }
    }

    /// <summary>Read. Returns its <c>text</c> argument, scoped to the room. Counts its runs.</summary>
    public sealed class EchoTool() : TestTool("echo_tool", ToolEffect.Read, TextSchema)
    {
        public int Runs;

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            var text = args.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            return Task.FromResult(ToolResult.Ok(text, Room(ctx)));
        }
    }

    /// <summary>
    /// Read. Writes each of <see cref="Files"/> through <see cref="IArtifactFileStore"/> under the call's thread (none of
    /// <see cref="Unwritten"/>'s), and answers <see cref="Outcome"/> with <see cref="Content"/>, scoped to the room, with a
    /// <see cref="FileOutput"/> for each, in order, then <see cref="Extra"/>. <see cref="Ids"/> holds the ids it handed out.
    /// Called with <c>{"private":true}</c>, it writes nothing and answers for the speaker, shared with the rest of the audience.
    /// </summary>
    public sealed class FileTool() : TestTool("file_tool", ToolEffect.Read, """{"type":"object","properties":{"private":{"type":"boolean"}}}""")
    {
        public List<(byte[] Bytes, string Title)> Files = [];
        public HashSet<int> Unwritten = [];
        public List<ToolOutput> Extra = [];
        public ToolOutcome Outcome = ToolOutcome.Succeeded;
        public string Content = "made it";
        public List<string> Ids = [];

        public void Reset()
        {
            Files = [];
            Unwritten = [];
            Extra = [];
            Outcome = ToolOutcome.Succeeded;
            Content = "made it";
            Ids = [];
        }

        public override async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            using (var args = JsonDocument.Parse(call.ArgumentsJson))
            {
                if (args.RootElement.TryGetProperty("private", out var p) && p.ValueKind == JsonValueKind.True)
                    return new ToolResult(ToolOutcome.Succeeded, "for the speaker",
                        Visibility.Of(Scope.Person(ctx.Speaker)) with { SharedWith = ctx.Audience.Where(a => a != ctx.Speaker).ToHashSet() });
            }

            var store = services.GetRequiredService<IArtifactFileStore>();
            var outputs = new List<ToolOutput>();
            for (var i = 0; i < Files.Count; i++)
            {
                var id = ArtifactIds.New();
                if (!Unwritten.Contains(i))
                    await store.WriteAsync(ctx.Thread.Value, id, new MemoryStream(Files[i].Bytes), long.MaxValue, ct);
                Ids.Add(id);
                outputs.Add(new FileOutput(id, Files[i].Title));
            }
            outputs.AddRange(Extra);
            return new ToolResult(Outcome, Content, Room(ctx)) { Outputs = outputs };
        }
    }

    /// <summary>Read. Always throws, with <see cref="Message"/> ("kaboom" until a test sets it).</summary>
    public sealed class BoomTool() : TestTool("boom_tool", ToolEffect.Read)
    {
        public volatile string Message = "kaboom";

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            throw new InvalidOperationException(Message);
    }

    /// <summary>Read, with a 200 ms timeout. Takes 5 s.</summary>
    public sealed class SlowTool() : TestTool("slow_tool", ToolEffect.Read, timeout: TimeSpan.FromMilliseconds(200))
    {
        public override async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return ToolResult.Ok("finally", Room(ctx));
        }
    }

    /// <summary>Destructive, and declares no target, so it gets the default (the speaker's own scope).</summary>
    public sealed class DangerTool() : TestTool("danger_tool", ToolEffect.Destructive)
    {
        public int Runs;

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            return Task.FromResult(ToolResult.Ok("done", Room(ctx)));
        }
    }

    /// <summary>Destructive, and acts on the room it is called in: a room's things, not a person's.</summary>
    public sealed class RoomDangerTool() : TestTool("room_danger_tool", ToolEffect.Destructive)
    {
        public int Runs;
        /// <summary>When set, runs before the tool counts its run (a gate).</summary>
        public Func<Task>? BeforeRun;

        public override Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult<ApprovalNeed?>(new ApprovalNeed("room_danger_tool changes the room's things.", Scope.Room(ctx.Room)));

        public override async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            if (BeforeRun is { } gate) await gate();
            Interlocked.Increment(ref Runs);
            return ToolResult.Ok("done to the room", Room(ctx));
        }
    }

    /// <summary>
    /// Destructive. Its target is <see cref="ResolvesFor"/> for the call's id when that holds one, else whatever
    /// <see cref="Resolves"/> is set to (the handler's default need when null). A test vehicle for the cover lookup: when it
    /// names a target it also names a turn key of its own, which no built-in destructive tool does, so one turn can
    /// reach two targets under one key.
    /// </summary>
    public sealed class TargetTool() : TestTool("target_tool", ToolEffect.Destructive)
    {
        public const string TurnKey = "test:target";
        public const string TurnLabel = "Use target_tool, for the rest of this reply";

        public int Runs;
        public Scope? Resolves;
        public Dictionary<string, Scope> ResolvesFor { get; } = [];

        public override Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult(ResolvesFor.TryGetValue(call.CallId, out var own) ? Need(own) : Resolves is { } s ? Need(s) : null);

        private static ApprovalNeed Need(Scope target) =>
            new("target_tool changes something.", target) { TurnKey = TurnKey, TurnLabel = TurnLabel };

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            return Task.FromResult(ToolResult.Ok("changed", Room(ctx)));
        }
    }

    /// <summary>
    /// Write. Counts its runs; can throw after counting (a crash mid-run). <see cref="BeforeApprovalCheck"/> runs
    /// when the handler asks whether the call needs approval, which is after it looks for an earlier run and
    /// before it claims this one — the place two deliveries can race.
    /// </summary>
    public sealed class WriteTool() : TestTool("write_tool", ToolEffect.Write)
    {
        public int Runs;
        public bool ThrowAfterCounting;
        public Func<Task>? BeforeApprovalCheck;

        public override async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            if (BeforeApprovalCheck is { } hook) await hook();
            return null;
        }

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            if (ThrowAfterCounting) throw new InvalidOperationException("crashed mid-run");
            return Task.FromResult(ToolResult.Ok("written", Room(ctx)));
        }
    }

    /// <summary>
    /// Read, and a source of addresses (<see cref="ToolDefinition.ProvidesAddresses"/>) and of outside content
    /// (<see cref="ToolDefinition.BringsOutsideContent"/>), as a search would be. Takes
    /// <c>{ "query": string }</c> and returns <see cref="Results"/> whatever its arguments: it never repeats what it was
    /// given, so an address in its result is one the model could not have put there. Counts its runs.
    /// </summary>
    public sealed class FakeSearchTool() : TestTool("fake_search", ToolEffect.Read,
        """{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""", providesAddresses: true, bringsOutsideContent: true)
    {
        // http, not the brief's https: the test host's web (TestWebFetch) is plain HTTP, and could not serve the page.
        public const string Results = "Results: http://a.example/post";
        public int Runs;
        /// <summary>The arguments of the last call it ran, as it was given them.</summary>
        public string? LastArguments;

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            LastArguments = call.ArgumentsJson;
            return Task.FromResult(ToolResult.Ok(Results, Room(ctx)));
        }
    }

    /// <summary>
    /// Read. Succeeds, scoped to the room, proposing a <see cref="SkillChangeOutput"/> for <see cref="ChangeId"/>: a tool that is not
    /// <c>skill_manage</c> claiming to have changed a skill.
    /// </summary>
    public sealed class SkillChangeTool() : TestTool("skill_change_tool", ToolEffect.Read)
    {
        public Guid ChangeId;

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok("changed a skill", Room(ctx)) with { Outputs = [new SkillChangeOutput(ChangeId)] });
    }

    /// <summary>
    /// Read, declaring no outside content (<see cref="ToolDefinition.BringsOutsideContent"/> false). Answers "from outside", scoped to
    /// the room, with <see cref="ToolResult.FromOutside"/> set to <see cref="FromOutside"/> (true unless a test turns it off): a result
    /// that says it came from outside whatever its tool declares, as a marked store's would.
    /// </summary>
    public sealed class OutsideResultTool() : TestTool("outside_result_tool", ToolEffect.Read)
    {
        public bool FromOutside = true;

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok("from outside", Room(ctx)) with { FromOutside = FromOutside });
    }

    /// <summary>
    /// Write, needing no approval, so its call is claimed and its answer stored (<see cref="ToolRun"/>). Declares no outside content and
    /// answers "written from outside", scoped to the room, with <see cref="ToolResult.FromOutside"/> set. Counts its runs.
    /// </summary>
    public sealed class OutsideWriteTool() : TestTool("outside_write_tool", ToolEffect.Write)
    {
        public int Runs;

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            return Task.FromResult(ToolResult.Ok("written from outside", Room(ctx)) with { FromOutside = true });
        }
    }

    /// <summary>
    /// Write, and always asks first, for the speaker's own things (or, with <see cref="RoomTarget"/>, the room's): its standing key names
    /// the account it would act on (<see cref="Using"/>, which a test changes, as reconnecting another account would; an empty account
    /// names no standing key at all). Its turn key does not name the account, so between a card and that card's own grant only the
    /// card's standing key tells the two accounts apart. That is a test device, not a pattern: "for the rest of this reply" covers a
    /// later call by its turn key, so a real tool whose authority depends on an account offers no turn key, or puts the account in it
    /// (no connection tool offers one). <see cref="AfterAsk"/>, when set, runs each time the tool has said what it needs. Counts its runs
    /// and the account each ran on.
    /// </summary>
    public sealed class AccountTool() : TestTool("account_tool", ToolEffect.Write)
    {
        public const string TurnKey = "test:account";

        public string Using = "account-a";
        public bool RoomTarget;
        public Action<ToolCall>? AfterAsk;
        public System.Collections.Concurrent.ConcurrentQueue<string> RanOn { get; } = new();
        public int Runs => RanOn.Count;

        public static string StandingKeyFor(string account) => $"test-account:{account}";

        public void Reset()
        {
            Using = "account-a";
            RoomTarget = false;
            AfterAsk = null;
            RanOn.Clear();
        }

        public override Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            var account = Using;
            var need = new ApprovalNeed($"account_tool acts on {account}.", RoomTarget ? Scope.Room(ctx.Room) : Scope.Person(ctx.Speaker))
            {
                TurnKey = TurnKey,
                TurnLabel = "Use account_tool, for the rest of this reply",
                StandingKey = account.Length == 0 ? null : StandingKeyFor(account),
                StandingLabel = account.Length == 0 ? null : $"Use account_tool on {account} without asking first",
            };
            AfterAsk?.Invoke(call);
            return Task.FromResult<ApprovalNeed?>(need);
        }

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            RanOn.Enqueue(Using);
            return Task.FromResult(ToolResult.Ok($"acted on {Using}", Room(ctx)));
        }
    }

    /// <summary>Write, needing no approval. Returns its <c>text</c> argument, scoped to the room. Counts its runs.</summary>
    public sealed class EchoWriteTool() : TestTool("echo_write_tool", ToolEffect.Write, TextSchema)
    {
        public int Runs;

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            var text = args.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            return Task.FromResult(ToolResult.Ok(text, Room(ctx)));
        }
    }

    /// <summary>Destructive, so it asks first. Returns its <c>text</c> argument, scoped to the room once its card is granted.</summary>
    public sealed class AskEchoTool() : TestTool("ask_echo_tool", ToolEffect.Destructive, TextSchema)
    {
        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            var text = args.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            return Task.FromResult(ToolResult.Ok(text, Room(ctx)));
        }
    }

    /// <summary>Read. Returns something only the speaker may see. <see cref="BeforeRun"/>, when set, runs first (a gate).</summary>
    public sealed class SecretTool() : TestTool("secret_tool", ToolEffect.Read)
    {
        public Func<Task>? BeforeRun;

        public override async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            if (BeforeRun is { } gate) await gate();
            return ToolResult.Ok("code 4242", Visibility.Of(Scope.Person(ctx.Speaker)));
        }
    }

    /// <summary>Read. Returns something scoped to the room and tagged <c>work</c>.</summary>
    public sealed class WorkTool() : TestTool("work_tool", ToolEffect.Read)
    {
        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok("bonus 9000", Room(ctx) with { Tags = new HashSet<string> { "work" } }));
    }

    /// <summary>Write, with a 200 ms timeout. Takes 5 s (it honours its token), so it always times out.</summary>
    public sealed class SlowWriteTool() : TestTool("slow_write_tool", ToolEffect.Write, timeout: TimeSpan.FromMilliseconds(200))
    {
        public int Runs;

        public override async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return ToolResult.Ok("written late", Room(ctx));
        }
    }

    /// <summary>Write, with a long timeout. Says when it has started, then waits on its token until it is cancelled.</summary>
    public sealed class HangWriteTool() : TestTool("hang_write_tool", ToolEffect.Write, timeout: TimeSpan.FromSeconds(30))
    {
        public int Runs;
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return ToolResult.Ok("never", Room(ctx));
        }
    }

    /// <summary>
    /// Read, with a 200 ms timeout, and it ignores its token: it takes a <see cref="ScopeProbe"/> from its scope, waits
    /// for <see cref="Release"/> (or 10 s), then resolves and uses a scoped service. <see cref="Finished"/> says whether
    /// that worked; <see cref="Probe"/> says when its scope was disposed. With <see cref="ThrowAfterRelease"/> it then throws.
    /// </summary>
    public sealed class StubbornTool() : TestTool("stubborn_tool", ToolEffect.Read, timeout: TimeSpan.FromMilliseconds(200))
    {
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Exception?> Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ScopeProbe> Probe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ThrowAfterRelease;

        public void Reset()
        {
            Release.TrySetResult();
            Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Probe = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ThrowAfterRelease = false;
        }

        public override async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            var finished = Finished;
            Probe.TrySetResult(services.GetRequiredService<ScopeProbe>());
            await Task.WhenAny(Release.Task, Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None));
            try
            {
                await using var session = services.GetRequiredService<Marten.IQuerySession>();
                await session.QueryAsync<int>("select 1", CancellationToken.None);
                finished.TrySetResult(null);
            }
            catch (Exception e)
            {
                finished.TrySetResult(e);
            }
            if (ThrowAfterRelease) throw new InvalidOperationException("late kaboom");
            return ToolResult.Ok("late", Room(ctx));
        }
    }

    /// <summary>A scoped service that says when its scope disposed it.</summary>
    public sealed class ScopeProbe : IDisposable
    {
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Disposed.TrySetResult();
    }

    /// <summary>Read. Throws with a 3,000-character message.</summary>
    public sealed class LongBoomTool() : TestTool("long_boom_tool", ToolEffect.Read)
    {
        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            throw new InvalidOperationException(new string('x', 3_000));
    }

    /// <summary>Write. Runs, then returns null instead of a result.</summary>
    public sealed class NullTool() : TestTool("null_tool", ToolEffect.Write)
    {
        public int Runs;

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            return Task.FromResult<ToolResult>(null!);
        }
    }

    /// <summary>Write. Runs, then returns a result with no visibility.</summary>
    public sealed class NoVisibilityTool() : TestTool("no_visibility_tool", ToolEffect.Write)
    {
        public int Runs;

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            return Task.FromResult(new ToolResult(ToolOutcome.Succeeded, "written", null!));
        }
    }

    /// <summary>Write. Its approval check throws, which is outside the tool's run.</summary>
    public sealed class ApprovalBoomTool() : TestTool("approval_boom_tool", ToolEffect.Write)
    {
        public override Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            throw new InvalidOperationException("lookup failed");

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok("ran", Room(ctx)));
    }

    /// <summary>Destructive. Its approval check declines the call, so it never runs and no card is raised.</summary>
    public sealed class DeclineTool() : TestTool("decline_tool", ToolEffect.Destructive)
    {
        public int Runs;

        public override Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult<ApprovalNeed?>(ApprovalNeed.Fails("There is nothing here to change."));

        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            return Task.FromResult(ToolResult.Ok("changed", Room(ctx)));
        }
    }

    /// <summary>
    /// Holds every run of a tool until the test lets them go. A run counts itself as started, notes the call it was
    /// given (<see cref="ToolCallScope"/>), then waits for <see cref="Release"/>, honouring its token. Once released, later
    /// runs pass straight through until <see cref="Reset"/>, which also lets go of any run a test left behind.
    /// </summary>
    public sealed class Hold
    {
        private readonly Lock _lock = new();
        private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<ToolCallScope> _calls = [];
        private readonly List<CancellationToken> _tokens = [];
        // Bumped by Reset, so a run that outlives its test does not count itself into the next one's tally.
        private int _epoch;
        private int _finished;

        public int Started { get { lock (_lock) return _calls.Count; } }
        /// <summary>Runs that have started and not yet come out of the gate (released, or cancelled).</summary>
        public int Inside { get { lock (_lock) return _calls.Count - _finished; } }
        /// <summary>What each run was told about its call, in the order they started.</summary>
        public IReadOnlyList<ToolCallScope> Calls { get { lock (_lock) return [.. _calls]; } }
        /// <summary>
        /// Runs whose token has been cancelled: the handler gave up on them (a budget ran out) or was stopped. A token is
        /// cancelled the moment its source is, before anything waiting on it resumes, so this is exact where
        /// <see cref="Inside"/> (which drops when the waiting run resumes) can still lag.
        /// </summary>
        public int Cancelled { get { lock (_lock) return _tokens.Count(t => t.IsCancellationRequested); } }

        public async Task EnterAsync(IServiceProvider services, CancellationToken ct)
        {
            Task release;
            int epoch;
            lock (_lock)
            {
                _calls.Add(services.GetRequiredService<ToolCallScope>());
                _tokens.Add(ct);
                release = _release.Task;
                epoch = _epoch;
            }
            try
            {
                await release.WaitAsync(ct);
            }
            finally
            {
                lock (_lock) { if (epoch == _epoch) _finished++; }
            }
        }

        public void Release() { lock (_lock) _release.TrySetResult(); }

        /// <summary>Waits, in real time, until <paramref name="count"/> runs have started.</summary>
        public async Task WaitForStartsAsync(int count, TimeSpan? timeout = null)
        {
            var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
            while (Started < count)
            {
                if (DateTime.UtcNow > until) throw new TimeoutException($"{Started} of {count} runs started.");
                await Task.Delay(20);
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _release.TrySetResult();
                _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _calls.Clear();
                _tokens.Clear();
                _epoch++;
                _finished = 0;
            }
        }
    }

    /// <summary>Write, and long: it declares the most a tool may (630 s), as a command does. Its runs are held (<see cref="Hold"/>).</summary>
    public sealed class LongTool() : TestTool("long_tool", ToolEffect.Write, timeout: TimeSpan.FromSeconds(630))
    {
        public Hold Gate { get; } = new();

        public override async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            await Gate.EnterAsync(services, ct);
            return ToolResult.Ok("long done", Room(ctx));
        }
    }

    /// <summary>
    /// Destructive and long (630 s): it always asks first, for the speaker's own things. Once granted, its runs are held
    /// (<see cref="Hold"/>).
    /// </summary>
    public sealed class LongAskTool() : TestTool("long_ask_tool", ToolEffect.Destructive, timeout: TimeSpan.FromSeconds(630))
    {
        public Hold Gate { get; } = new();

        public override async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            await Gate.EnterAsync(services, ct);
            return ToolResult.Ok("long ask done", Room(ctx));
        }
    }

    /// <summary>Read, and ordinary: it declares the most an ordinary tool may (60 s). Its runs are held (<see cref="Hold"/>).</summary>
    public sealed class HeldTool() : TestTool("held_tool", ToolEffect.Read, timeout: TimeSpan.FromSeconds(60))
    {
        public Hold Gate { get; } = new();

        public override async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            await Gate.EnterAsync(services, ct);
            return ToolResult.Ok("held done", Room(ctx));
        }
    }

    /// <summary>
    /// Read. Reaches its speaker's Home Assistant connection, as a plugin's tool does (<see cref="Meshstead.Connections.IConnectionAccess"/>),
    /// and sends <c>times</c> GETs (default 1) to <c>url</c>, relative to the connection's origin or absolute, with the request header
    /// <c>header</c> (<c>authorization</c>, <c>host</c> or <c>proxy-authorization</c>) set beforehand when given. Answers each status code,
    /// or the exception that ended the sends as <c>{type}: {message}</c>; fails with the connection's refusal when it is not usable. After
    /// each send it records the <c>Authorization</c> header the request still carried, empty for none (<see cref="LeftOnRequest"/>).
    /// With <c>body</c> true, each status code is followed by a space and the body the service answered.
    /// </summary>
    public sealed class ConnectionTool() : TestTool("connection_tool", ToolEffect.Read,
        """{"type":"object","properties":{"url":{"type":"string"},"times":{"type":"integer"},"header":{"type":"string"},"body":{"type":"boolean"}}}""")
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> LeftOnRequest { get; } = new();

        public override async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            string? Text(string name) => args.RootElement.TryGetProperty(name, out var v) ? v.GetString() : null;
            var times = args.RootElement.TryGetProperty("times", out var n) ? n.GetInt32() : 1;
            var body = args.RootElement.TryGetProperty("body", out var b) && b.GetBoolean();

            using var use = await services.GetRequiredService<Meshstead.Connections.IConnectionAccess>().ForSpeakerAsync("home_assistant", ct);
            if (use.Http is null) return ToolResult.Fail(use.Refusal!, Room(ctx));
            var answers = new List<string>();
            for (var i = 0; i < times; i++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, Text("url"));
                switch (Text("header"))
                {
                    case "authorization": request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "the-tools-own"); break;
                    case "host": request.Headers.Host = "192.168.1.41:8123"; break;
                    case "proxy-authorization": request.Headers.ProxyAuthorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", "dG9vbHM6b3du"); break;
                }
                try
                {
                    using var response = await use.Http.SendAsync(request, ct);
                    var code = ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    answers.Add(body ? $"{code} {await response.Content.ReadAsStringAsync(ct)}" : code);
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    answers.Add($"{e.GetType().Name}: {e.Message}");
                    break;
                }
                finally
                {
                    LeftOnRequest.Enqueue(request.Headers.Authorization?.ToString() ?? "");
                }
            }
            return ToolResult.Ok(string.Join(", ", answers), Room(ctx));
        }
    }
}
