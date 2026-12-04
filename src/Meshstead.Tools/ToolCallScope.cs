namespace Meshstead.Tools;

/// <summary>
/// The call a tool is running, as the message that asked for it says. Scoped: <see cref="ExecuteToolHandler"/> fills
/// it from the <c>ExecuteTool</c> as soon as it has opened the message's scope, and a tool reads it from the services
/// it is given. It is how a tool learns about its call without <see cref="ITool"/> changing.
/// </summary>
// Idiom deviation: a tool is not a Wolverine chain. One handler (ExecuteToolHandler) dispatches every ITool by hand, so
// Load-to-Handle values can't reach a tool, ToolCall is a wire record, and changing ITool for one tool's need would touch every
// tool. The call's facts (Approved among them) travel in this mutable scoped object instead, and a tool resolves it with
// GetRequiredService from the IServiceProvider that ITool's own contract hands it (the message's scope), as WebFetchTool already
// reads ApprovedKey and SeenUrls. The owner kept this runtime in the idiom cleanup (K2, K11).
public sealed class ToolCallScope
{
    public Guid TurnId;
    public int Step;
    public string CallId = "";
    /// <summary>How long this call may run: the shorter of the tool's timeout and the call's stored budget.</summary>
    public TimeSpan Budget;
    /// <summary>
    /// Whether a person approved this call on its card (<c>ExecuteTool.Approved</c>). Set only once the handler has found the same
    /// need again, just before the tool runs; a tool's <c>ApprovalNeededAsync</c> never sees it set.
    /// </summary>
    public bool Approved;
    /// <summary>The key the call was approved under (Task 18).</summary>
    public string? ApprovedKey;
    /// <summary>
    /// The most characters this call's result may have before it is cut (the handler's answer to <c>ToolSettings.MaxResultChars</c> and
    /// <c>ExecuteTool.MaxResultChars</c>); 0 until the handler sets it. A tool that pages (<c>artifact_read</c>) keeps a page inside it.
    /// </summary>
    public int MaxResultChars;
    /// <summary>Current subagent delegation depth (0 for a root conversation turn).</summary>
    public int DelegationDepth;
    /// <summary>When executing inside an isolated subagent run, that run's id; null for a root turn.</summary>
    public Guid? ParentSubagentRunId;
    /// <summary>When executing inside a subagent run, the intersected toolset offered to that subagent.</summary>
    public IReadOnlyCollection<string>? EffectiveTools;
    /// <summary>Set by <c>delegate_task</c> when it spawns a child run during a subagent step.</summary>
    public Guid? LastSpawnedSubagentRunId;
    /// <summary>
    /// The call's turn, as the handler rebuilt it from the message: whose connection a tool reaches (<c>ConnectionAccess</c>) is read from
    /// here, never from anything the tool says. Null until the handler sets it, and then no connection is reached. Set once: the
    /// handler opens a scope for each message, so a second set is never the call's own.
    /// </summary>
    public TurnContext? Context
    {
        get => _context;
        set => _context = _context is null ? value : throw new InvalidOperationException("A tool call's turn is set once, by the handler.");
    }
    private TurnContext? _context;
}
