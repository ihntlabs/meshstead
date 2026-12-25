namespace Meshstead.WorkspaceBindings;

/// <summary>Strictly enumerated caller contexts permitted to access a node-backed personal workspace.</summary>
public enum WorkspaceCallerKind
{
    None = 0,
    Turn = 1,
    Viewer = 2,
    BackgroundProcessPoll = 3,
    LifecycleCleanup = 4,
}

public sealed record WorkspaceExecutionScope(
    WorkspaceCallerKind Kind,
    TurnContext? Turn = null,
    Guid? ParentSubagentRunId = null,
    int DelegationDepth = 0,
    Guid? ViewerPersonId = null);

/// <summary>
/// <see cref="AsyncLocal{T}"/> ambient caller context read by <c>RoutingSandboxClient</c>
/// when routing a bound personal workspace call to <c>INodeBridge.InvokeWorkspaceAsync</c>.
/// Every pushed scope restores the previous value on dispose.
/// </summary>
public static class WorkspaceExecutionContext
{
    private static readonly AsyncLocal<WorkspaceExecutionScope?> CurrentScope = new();

    public static WorkspaceExecutionScope? Current => CurrentScope.Value;

    public static IDisposable PushTurn(TurnContext turn, Guid? parentSubagentRunId = null, int delegationDepth = 0)
    {
        ArgumentNullException.ThrowIfNull(turn);
        return Push(new WorkspaceExecutionScope(
            WorkspaceCallerKind.Turn,
            Turn: turn,
            ParentSubagentRunId: parentSubagentRunId,
            DelegationDepth: delegationDepth));
    }

    public static IDisposable PushViewer(Guid viewerPersonId) =>
        Push(new WorkspaceExecutionScope(
            WorkspaceCallerKind.Viewer,
            ViewerPersonId: viewerPersonId));

    public static IDisposable PushBackgroundProcessPoll() =>
        Push(new WorkspaceExecutionScope(WorkspaceCallerKind.BackgroundProcessPoll));

    public static IDisposable PushLifecycleCleanup() =>
        Push(new WorkspaceExecutionScope(WorkspaceCallerKind.LifecycleCleanup));

    private static PopScope Push(WorkspaceExecutionScope scope)
    {
        var previous = CurrentScope.Value;
        CurrentScope.Value = scope;
        return new PopScope(previous);
    }

    private sealed class PopScope(WorkspaceExecutionScope? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                CurrentScope.Value = previous;
        }
    }
}
