using System.Text.Json;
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
    public TargetTool Target { get; } = new();
    public WriteTool Write { get; } = new();
    public SecretTool Secret { get; } = new();
    public WorkTool Work { get; } = new();

    public IEnumerable<ITool> All => [Echo, Boom, Slow, Danger, Target, Write, Secret, Work];

    public void Reset()
    {
        Danger.Runs = 0;
        Target.Runs = 0;
        Target.Resolves = null;
        Write.Runs = 0;
        Write.ThrowAfterCounting = false;
        Write.BeforeApprovalCheck = null;
    }

    private static Visibility Room(TurnContext ctx) => Visibility.Of(Scope.Room(ctx.Room));

    public abstract class TestTool(string name, ToolEffect effect, string schema = NoArgs, TimeSpan? timeout = null) : ITool
    {
        public ToolDefinition Definition { get; } = new(name, $"{name}, for tests.", schema, effect, timeout ?? TimeSpan.FromSeconds(10));

        public virtual Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult<ApprovalNeed?>(null);

        public abstract Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct);
    }

    /// <summary>Read. Returns its <c>text</c> argument, scoped to the room.</summary>
    public sealed class EchoTool() : TestTool("echo_tool", ToolEffect.Read, TextSchema)
    {
        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
        {
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            var text = args.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            return Task.FromResult(ToolResult.Ok(text, Room(ctx)));
        }
    }

    /// <summary>Read. Always throws.</summary>
    public sealed class BoomTool() : TestTool("boom_tool", ToolEffect.Read)
    {
        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            throw new InvalidOperationException("kaboom");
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

    /// <summary>Destructive. Its target is whatever <see cref="Resolves"/> is set to (the default when null).</summary>
    public sealed class TargetTool() : TestTool("target_tool", ToolEffect.Destructive)
    {
        public int Runs;
        public Scope? Resolves;

        public override Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult(Resolves is { } s ? new ApprovalNeed("target_tool changes something.", s) : null);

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

    /// <summary>Read. Returns something only the speaker may see.</summary>
    public sealed class SecretTool() : TestTool("secret_tool", ToolEffect.Read)
    {
        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok("code 4242", Visibility.Of(Scope.Person(ctx.Speaker))));
    }

    /// <summary>Read. Returns something scoped to the room and tagged <c>employer</c>.</summary>
    public sealed class WorkTool() : TestTool("work_tool", ToolEffect.Read)
    {
        public override Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct) =>
            Task.FromResult(ToolResult.Ok("bonus 9000", Room(ctx) with { Tags = new HashSet<string> { "employer" } }));
    }
}
