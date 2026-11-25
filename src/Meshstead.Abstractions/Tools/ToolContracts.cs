namespace Meshstead.Tools;

/// <summary>What a tool does to the world. Destructive tools always ask first.</summary>
public enum ToolEffect { Read, Write, Destructive }

public enum ToolOutcome { Succeeded, Failed, Refused, Denied }

/// <summary>
/// A tool as the model sees it. <see cref="ParametersSchema"/> is a JSON Schema object, as text.
/// <see cref="ProvidesAddresses"/>: the tool brings addresses in from outside (a page it read, a search), so an address in
/// what it returned counts as one the turn has seen (<c>UrlProvenance</c>). It is the only thing that makes a tool's results
/// a source: a tool that only repeats what the model gave it never sets it.
/// <see cref="BringsOutsideContent"/>: what the tool returns comes from outside the org (a web page, a search; later mail, a
/// calendar, a plugin), so in a turn that has read one of its results, every later skill save of that turn asks its speaker first, on
/// a card (skills plan, Rulings 25 and 32). A result of it that succeeded is from outside; a failure is the tool's own sentence, and
/// read nothing, unless the tool says it carries outside words (<see cref="ToolResult.FromOutside"/>). An exception the tool throws is
/// not the server's own sentence, so its answer is from outside too. A tool that sets <see cref="ProvidesAddresses"/> sets this too. A tool whose results come from the agent's own workspace or
/// commands does not.
/// <see cref="Group"/>: where it stands in an admin's list, and nothing else.
/// </summary>
public sealed record ToolDefinition(string Name, string Description, string ParametersSchema, ToolEffect Effect, TimeSpan Timeout,
    bool ProvidesAddresses = false, bool BringsOutsideContent = false, string Group = ToolGroups.Other);

/// <summary>Where a tool stands in an admin's list (<see cref="ToolDefinition.Group"/>). A plugin may name one of its own.</summary>
public static class ToolGroups
{
    public const string Workspace = "Workspace";
    public const string Web = "Web";
    public const string Memory = "Memory";
    public const string Skills = "Skills";
    public const string Jobs = "Jobs";
    public const string Lists = "Lists";
    public const string Basics = "Basics";
    public const string Other = "Other";
}

/// <summary>
/// Where an ordinary tool ends and a long one begins. A long tool (a command, say) is given a budget per call from its
/// agent's <c>CommandSeconds</c>, runs on its own queue, and moves its turn's lease; an ordinary tool runs under its
/// own timeout, as tools always have.
/// </summary>
public static class ToolLimits
{
    /// <summary>The longest an ordinary tool may declare. A tool whose timeout is over this is a long tool.</summary>
    public static readonly TimeSpan Ordinary = TimeSpan.FromSeconds(75);

    /// <summary>How long one command may run for an agent that sets none (<c>AgentDefinition.CommandSeconds</c>).</summary>
    public const int DefaultCommandSeconds = 180;

    /// <summary>
    /// What a long call takes beyond its command: starting it, and bringing its output back. 45 s also covers a first
    /// changing call's before-manifest: the client gives it 15 s before the command's own wait begins.
    /// </summary>
    public const int CallOverheadSeconds = 45;

    public static bool IsLong(ToolDefinition tool) => tool.Timeout > Ordinary;
}

/// <summary>One call the model asked for. <see cref="CallId"/> is the provider's id for it, unique within a turn.</summary>
public sealed record ToolCall(string CallId, string Tool, string ArgumentsJson);

/// <summary>What a tool returned, and who may see it.</summary>
public sealed record ToolResult(ToolOutcome Outcome, string Content, Visibility Visibility)
{
    /// <summary>
    /// What the result shows in the chat besides its text: a file, say. A tool only proposes these. The tools module checks
    /// each one (<c>ToolOutputChecks</c>) and decides what it is and where it came from, and only a result that succeeded
    /// shows any: a failed one's files are deleted. Each one shown is for exactly who may see the result.
    /// </summary>
    public IReadOnlyList<ToolOutput> Outputs { get; init; } = [];

    /// <summary>
    /// This result came from outside the org although the tool does not always bring outside content
    /// (<see cref="ToolDefinition.BringsOutsideContent"/>): a store a marked chat wrote; or it is a failure that carries a site's own words
    /// (<c>web_fetch</c>: a type or a host the site sent). A tool sets it; it never unsets what the definition says. The chat that records
    /// the result is marked as having read outside content. In milestone 1 a command (<c>terminal</c>, <c>execute_code</c>) does not set it
    /// for the connections it made (one-workspace plan, Cut 4); the store mark still applies to commands (a workspace a marked chat wrote).
    /// </summary>
    public bool FromOutside { get; init; }

    public static ToolResult Ok(string content, Visibility visibility) => new(ToolOutcome.Succeeded, content, visibility);
    public static ToolResult Fail(string message, Visibility visibility) => new(ToolOutcome.Failed, message, visibility);
}

/// <summary>Something a tool result shows in the chat besides its text (<see cref="ToolResult.Outputs"/>).</summary>
public abstract record ToolOutput;

/// <summary>
/// A file the tool has already stored under <see cref="ArtifactId"/> for the call's thread (<c>IArtifactFileStore</c>).
/// <see cref="Title"/> is the tool's suggestion. Its type, size, hash and provenance are worked out by the server from the
/// stored bytes and the tool's name, never taken from the tool: it takes the result's visibility. <see cref="FileExtension"/> is the file's own extension
/// when the tool knows it (no dot; the server keeps it only when it is 1 to 10 ASCII letters and digits), so a download keeps it.
/// </summary>
public sealed record FileOutput(string ArtifactId, string Title, string? FileExtension = null) : ToolOutput;

/// <summary>
/// A change to a skill that the call made, by the id of the version it wrote. Only <c>skill_manage</c>'s is shown (as a
/// <c>skill-change</c> part, the in-turn notice); from any other tool it is an output of a kind this server doesn't know.
/// </summary>
public sealed record SkillChangeOutput(Guid ChangeId) : ToolOutput;

/// <summary>
/// Why a call must be approved before it runs, and what it acts on. <see cref="Target"/> is the scope of
/// the stored resource the call changes, resolved by the tool itself; who may approve follows from it.
/// A need made with <see cref="Fails"/> says instead that the call can't go ahead at all.
/// </summary>
public sealed record ApprovalNeed(string Reason, Scope Target)
{
    /// <summary>
    /// When set, the call can't go ahead (there is nothing to act on, or its arguments won't do), and this is why.
    /// The call is then answered as failed with this message: it is not run and nobody is asked to approve it.
    /// <see cref="Target"/> means nothing on such a need.
    /// </summary>
    public string? Failure { get; private init; }

    /// <summary>
    /// What "allow for this turn" would cover. Null: the card does not offer it. Once the asker allows a card for the turn,
    /// the turn's later calls of the same tool, target and turn key run without a card (Task 18).
    /// </summary>
    public string? TurnKey { get; init; }

    /// <summary>
    /// The narrowest thing "always allow" would cover; never the whole tool. Null: this can never be standing-approved.
    /// Carried, and not yet acted on (Task 19).
    /// </summary>
    public string? StandingKey { get; init; }

    /// <summary>One line, shown beside the standing rule in the person's settings (Task 19).</summary>
    public string? StandingLabel { get; init; }

    /// <summary>
    /// Fixed words saying what "allow for this turn" covers: every later call the <see cref="TurnKey"/> matches, not only
    /// the one on the card. Set with a turn key; a card with no label does not offer the turn.
    /// </summary>
    public string? TurnLabel { get; init; }

    /// <summary>Declines the call before anyone is asked: it fails with <paramref name="message"/> and does not run.</summary>
    public static ApprovalNeed Fails(string message) => new(message, default) { Failure = message };
}

public interface ITool
{
    ToolDefinition Definition { get; }

    /// <summary>
    /// Null when this call needs no approval. Asked before the call runs, with the same arguments.
    /// <paramref name="services"/> is the scope of the message being handled; a tool keeps no scoped service itself.
    /// </summary>
    Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct);

    Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct);
}

public interface IToolCatalog
{
    /// <summary>Every registered tool, ordered by name (ordinal).</summary>
    IReadOnlyList<ToolDefinition> All { get; }

    /// <summary>The registered tools among <paramref name="names"/>, ordered by name (ordinal). Unknown names are skipped.</summary>
    IReadOnlyList<ToolDefinition> For(IEnumerable<string> names);

    /// <summary>The names of the tools offered to every agent, whether or not it was given them.</summary>
    IReadOnlyList<string> AlwaysOffered { get; }
}
