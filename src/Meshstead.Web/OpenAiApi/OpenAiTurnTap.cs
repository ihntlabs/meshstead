using System.Collections.Concurrent;
using System.Threading.Channels;
using Meshstead.Rooms;
using Meshstead.Tools;
using Meshstead.Turns;
using Meshstead.Web.Channels;

namespace Meshstead.Web.OpenAiApi;

public abstract record OpenAiStreamEvent
{
    public sealed record Delta(string Text) : OpenAiStreamEvent;
    public sealed record Reset : OpenAiStreamEvent;
    public sealed record Completed(string? FinalText) : OpenAiStreamEvent;
    public sealed record Failed(string UserMessage, string Detail) : OpenAiStreamEvent;
}

/// <summary>
/// Wraps <see cref="ChannelTurnNotifier"/> to tee live turn deltas and completion/failure signals
/// to in-flight OpenAI-compatible HTTP requests (<c>/v1/chat/completions</c>, <c>/v1/responses</c>).
/// </summary>
public sealed class OpenAiTurnTap(ChannelTurnNotifier inner) : ITurnNotifier
{
    private readonly ConcurrentDictionary<Guid, TurnSubscription> _byTurn = new();
    private readonly ConcurrentDictionary<(Guid ThreadId, string AgentId), TurnSubscription> _byThreadAgent = new();

    public TurnSubscription Subscribe(Guid turnId, Guid threadId, string agentId)
    {
        var sub = new TurnSubscription(this, turnId, threadId, agentId);
        _byTurn[turnId] = sub;
        _byThreadAgent[(threadId, agentId)] = sub;
        return sub;
    }

    internal void Unsubscribe(TurnSubscription sub)
    {
        _byTurn.TryRemove(sub.TurnId, out _);
        _byThreadAgent.TryRemove((sub.ThreadId, sub.AgentId), out _);
    }

    public Task TurnStarted(TurnContext ctx, bool listening = false) =>
        inner.TurnStarted(ctx, listening);

    public Task Delta(TurnContext ctx, string text)
    {
        if (_byTurn.TryGetValue(ctx.Turn.Value, out var sub))
            sub.TryWrite(new OpenAiStreamEvent.Delta(text));

        return inner.Delta(ctx, text);
    }

    public Task MessagePosted(MessageRecord record)
    {
        if (record.AuthorKind == AuthorKind.Agent
            && _byThreadAgent.TryGetValue((record.ThreadId, record.AuthorId), out var sub))
        {
            sub.FinalText = record.Text;
        }

        return inner.MessagePosted(record);
    }

    public Task TurnCompleted(TurnContext ctx)
    {
        if (_byTurn.TryGetValue(ctx.Turn.Value, out var sub))
            sub.Complete(new OpenAiStreamEvent.Completed(sub.FinalText));

        return inner.TurnCompleted(ctx);
    }

    public Task TurnFailed(TurnContext ctx, string userMessage, string detail)
    {
        if (_byTurn.TryGetValue(ctx.Turn.Value, out var sub))
            sub.Complete(new OpenAiStreamEvent.Failed(userMessage, detail));

        return inner.TurnFailed(ctx, userMessage, detail);
    }

    public Task StepRetrying(TurnContext ctx)
    {
        if (_byTurn.TryGetValue(ctx.Turn.Value, out var sub))
            sub.TryWrite(new OpenAiStreamEvent.Reset());

        return inner.StepRetrying(ctx);
    }

    public Task ToolStarted(TurnContext ctx, string callId, string tool) =>
        inner.ToolStarted(ctx, callId, tool);

    public Task ToolFinished(TurnContext ctx, string callId, ToolOutcome outcome) =>
        inner.ToolFinished(ctx, callId, outcome);

    public Task TurnPart(TurnContext ctx, TurnPartAdded part, long seq) =>
        inner.TurnPart(ctx, part, seq);

    public Task ApprovalRequested(TurnContext ctx, PendingApproval approval, bool listening = false) =>
        inner.ApprovalRequested(ctx, approval, listening);

    public Task ApprovalResolved(TurnContext ctx, PendingApproval approval, bool granted, string reason, Guid? by) =>
        inner.ApprovalResolved(ctx, approval, granted, reason, by);

    public Task StandingApprovalTakenBack(Guid owner, Guid ruleId) =>
        inner.StandingApprovalTakenBack(owner, ruleId);

    public sealed class TurnSubscription : IDisposable
    {
        private readonly OpenAiTurnTap _owner;
        private readonly Channel<OpenAiStreamEvent> _channel = Channel.CreateUnbounded<OpenAiStreamEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        private int _completed;

        internal TurnSubscription(OpenAiTurnTap owner, Guid turnId, Guid threadId, string agentId)
        {
            _owner = owner;
            TurnId = turnId;
            ThreadId = threadId;
            AgentId = agentId;
        }

        public Guid TurnId { get; }
        public Guid ThreadId { get; }
        public string AgentId { get; }
        public string? FinalText { get; internal set; }
        public ChannelReader<OpenAiStreamEvent> Reader => _channel.Reader;

        internal void TryWrite(OpenAiStreamEvent evt)
        {
            if (Volatile.Read(ref _completed) == 0)
                _channel.Writer.TryWrite(evt);
        }

        internal void Complete(OpenAiStreamEvent terminal)
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
            {
                _channel.Writer.TryWrite(terminal);
                _channel.Writer.TryComplete();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
                _channel.Writer.TryComplete();
            _owner.Unsubscribe(this);
        }
    }
}
