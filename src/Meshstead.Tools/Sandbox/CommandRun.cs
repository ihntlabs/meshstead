using System.Globalization;
using System.Text;
using System.Text.Json;
using Meshstead.Sandbox.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// What <c>terminal</c> and <c>execute_code</c> share: the command's time, the danger check and its card, the run in
/// the turn's workspace, and the words the result is given in. Nothing here logs; a command, its code and its output
/// are never written anywhere but the result.
/// </summary>
internal static class CommandRun
{
    /// <summary>
    /// Both tools are long tools (<see cref="ToolLimits.IsLong"/>): each call runs for its budget, which the handler puts in
    /// <see cref="ToolCallScope.Budget"/>.
    /// </summary>
    public static readonly TimeSpan Timeout = ToolRegistry.MaxTimeout;

    /// <summary>
    /// What the request is given beyond the command's own time: its one deadline covers the wait and the checkpoint too.
    /// The command itself is held to its own time (<see cref="RunRequest.CommandSeconds"/>), never given the margin.
    /// </summary>
    public const int RequestMarginSeconds = 20;

    public const string TimeoutProperty = "timeout_seconds";

    /// <summary>The longest a command of this call may run: its budget less the call's overhead (180 s for an agent that sets none).</summary>
    public static int MaxSeconds(IServiceProvider services)
    {
        var budget = services.GetRequiredService<ToolCallScope>().Budget;
        if (budget <= TimeSpan.Zero) budget = ToolRegistry.DefaultLongBudget;
        var seconds = (int)budget.TotalSeconds - ToolLimits.CallOverheadSeconds;
        return Math.Clamp(seconds, 1, SandboxLimits.MaxTimeoutSeconds - RequestMarginSeconds);
    }

    /// <summary>The arguments as a JSON object, or false. The handler has already refused anything that is not one.</summary>
    public static bool TryParse(string json, out JsonElement root)
    {
        root = default;
        try
        {
            using var doc = JsonDocument.Parse(json);
            root = doc.RootElement.Clone();
            return root.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>A text argument that is present and not blank, or null.</summary>
    public static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    /// <summary>
    /// <c>timeout_seconds</c>: a whole number from 1 to <paramref name="max"/>, and <paramref name="max"/> when it is left
    /// out. Anything else is refused with a message naming the limit.
    /// </summary>
    public static bool TryReadSeconds(JsonElement root, int max, out int seconds, out string error)
    {
        seconds = max;
        error = "";
        if (!root.TryGetProperty(TimeoutProperty, out var value) || value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var asked) && asked >= 1 && asked <= max)
        {
            seconds = asked;
            return true;
        }
        error = $"\"{TimeoutProperty}\" must be from 1 to {max.ToString(CultureInfo.InvariantCulture)}.";
        return false;
    }

    public static bool OverBytes(string text, int max) => Encoding.UTF8.GetByteCount(text) > max;

    public static string Bytes(int n) => n.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>
    /// Why <paramref name="shown"/> must wait for a person, or null when no danger rule matches it. The reason names every
    /// danger, each on its own line, then a blank line and the whole of what will run: a person must never approve a
    /// danger the card does not name, or a part of the command it does not show. The target is the workspace's scope, so
    /// in a person's workspace only that person approves; in a room's, the asker or an admin in that room.
    /// With exactly one danger the need may be widened to that one rule: for the turn, and (only in a person's own
    /// workspace) always. With two or more it is widened to those rules together in a person's own workspace unless one is
    /// <see cref="NeverTogether"/> (<see cref="TogetherNeed"/>), and otherwise can only be approved once. The caller bounds <paramref name="shown"/>:
    /// <c>terminal</c> refuses a command over 32,000 bytes, and <c>execute_code</c> refuses dangerous code over that.
    /// </summary>
    public static ApprovalNeed? Danger(TurnContext ctx, string shown) => Need(ctx, DangerousCommands.Check(shown), shown);

    /// <summary>
    /// What "allow for this turn" covers on a card for <paramref name="finding"/>: that one danger, in <paramref name="what"/>
    /// the rest of the turn runs, not only what the card shows.
    /// </summary>
    public static string TurnLabelFor(DangerFinding finding, string what = "any command") =>
        $"{DangerousCommands.ActionOf(finding.Id)}, for {what} in the rest of this reply";

    /// <summary>
    /// The card for <paramref name="findings"/> (null when there are none), as <see cref="Danger"/> makes it: what a
    /// change to the workspace shows, and whatever else is checked by name (a path, say), go through the same words and keys.
    /// </summary>
    /// <paramref name="what"/> names what the turn would cover, in the card's words ("any command").
    public static ApprovalNeed? Need(TurnContext ctx, IReadOnlyList<DangerFinding> findings, string shown, string what = "any command")
    {
        var workspace = Workspaces.For(ctx);
        var own = workspace.Scope.Kind == ScopeKind.Person;
        if (findings.Count == 0) return null;
        var reason = string.Join("\n", findings.Select(f => f.Reason)) + "\n\n" + shown;
        if (findings.Count > 1) return TogetherNeed(findings, reason, workspace.Scope, own, what);

        var only = findings[0];
        var key = "danger:" + only.Id;
        return new ApprovalNeed(reason, workspace.Scope)
        {
            TurnKey = key,
            TurnLabel = TurnLabelFor(only, what),
            StandingKey = own ? key : null,
            StandingLabel = own ? DangerousCommands.ActionOf(only.Id) + " (in your own workspaces, with any agent)" : null,
        };
    }

    /// <summary>
    /// The rules that are never covered along with another: they ask whenever they share a command (the hardline rules, force-push, delete-remote and gh's four).
    /// This is what keeps yolo's whole-key hardline check sound (approval modes §3.4): a combined key never holds a hardline rule, so
    /// it can never equal, or hide, one of the constants. The third hardline rule, pipe-to-shell, is deleted (on the owner's
    /// confirmation, reversing approval modes Decided 4).
    /// </summary>
    private static readonly string[] NeverTogether = ["delete-all", "fork-bomb", "force-push", "delete-remote", "gh-merge", "gh-delete", "gh-delete-repo", "gh-public"];

    /// <summary>
    /// The card for a command with several dangers. In a person's own workspace, with none of <see cref="NeverTogether"/> among them, it
    /// is widened under the key of the rules together (<see cref="ApprovalKeys.Join"/>), as one rule's is; and a call is covered with no
    /// card when each of its rules is covered on its own (the agent module's lookup, <see cref="ApprovalKeys.Parts"/>). Anywhere else, or
    /// with one of those rules in it, it has no key: it is approved once, as before.
    /// </summary>
    private static ApprovalNeed TogetherNeed(IReadOnlyList<DangerFinding> findings, string reason, Scope target, bool own, string what)
    {
        if (!own || findings.Any(f => NeverTogether.Contains(f.Id))) return new ApprovalNeed(reason, target);
        var key = ApprovalKeys.Join(findings.Select(f => "danger:" + f.Id));
        var actions = string.Join(", ", findings.Select((f, i) => i == 0 ? DangerousCommands.ActionOf(f.Id) : Lower(DangerousCommands.ActionOf(f.Id))));
        return new ApprovalNeed(reason, target)
        {
            TurnKey = key,
            TurnLabel = $"{actions}, all together, for {what} in the rest of this reply",
            StandingKey = key,
            StandingLabel = actions + " (all together, in your own workspaces, with any agent)",
        };
    }

    private static string Lower(string action) => char.ToLowerInvariant(action[0]) + action[1..];

    /// <summary>
    /// What a result says when Git asked for a username at a registered provider's host and the command had no transport for that provider.
    /// One sentence for the two cases the core does not tell apart here: the person has not connected it, or this message may not use it.
    /// </summary>
    public const string GitNotAvailable =
        "A connected Git account isn't available to this command. The person you're answering may not have connected it (Settings > Connections), or this message can't use it. Don't ask for a token here.";

    // Git's own words for "no account": a registered provider's whole host between the quotes, and no transport for it on the run.
    private static bool AskedForAnAccount(RunResult result, IReadOnlyList<GitTransport> transports, Git.GitProviderCatalog providers) =>
        providers.All.Any(p => transports.All(t => t.Host != p.GitHost)
            && $"could not read Username for 'https://{p.GitHost}'" is var words
            && (result.Stdout.Contains(words, StringComparison.Ordinal) || result.Stderr.Contains(words, StringComparison.Ordinal)));

    /// <summary>
    /// Runs <paramref name="command"/> in the turn's workspace with the turn's undo point, for at most
    /// <paramref name="seconds"/>. A command that ran is a result whatever its exit code: the model needs its output.
    /// A sandbox that can't be reached is a failed result. Who may see either is read after the sandbox call.
    /// <para>
    /// The command's network window (<see cref="EgressWindows"/>) is open only while the sandbox call is: opened before it, for the
    /// workspace, the org and the room, and closed however the call ends. A policy or held secrets that cannot be read give a window that
    /// is already closed (<see cref="EgressWindows.OpenAsync"/>): the command still runs, with no network. What the window recorded becomes the Network line
    /// (<see cref="NetworkLine"/>), the line right after the one that says how the command ended (<see cref="Describe"/>), before
    /// anything the command printed: a <c>Network:</c> line the command prints can only come after the real one, and cutting a long
    /// result for the model, which keeps its head, never drops it. The sandbox-down failure carries it too, after its sentence.
    /// A command that connected (at least one connection, allowed or refused) also leaves one <see cref="NetworkUse"/> row, labelled with the
    /// very visibility its result gets, after the window is closed and on every path (<see cref="RecordNetworkUseAsync"/>). A command that
    /// never connected leaves none, and a row's failure never changes the result.
    /// A run whose speaker connected a Git provider opens its window with the speaker's Git transports resolved (Task 5's
    /// resolver: the speaker's own authority, never a model argument), and the run request carries their non-secret descriptors
    /// (<see cref="EgressWindow.GitTransports"/>): the sandbox turns them into the command's fixed Git environment, and the
    /// credential itself stays in core memory, attached to allowlisted requests by the broker alone.
    /// A command does not set <see cref="ToolResult.FromOutside"/> for the connections it made (one-workspace plan, Cut 4), in a private
    /// chat or a shared room: the org's one switch is the owner's dial for both (owner ruling, 2026-11-18). The store mark (a workspace
    /// a marked chat wrote, authority slice 2 Task 1b) still applies to commands.
    /// </para>
    /// </summary>
    public static async Task<ToolResult> RunAsync(TurnContext ctx, IServiceProvider services, string command, string? stdin, int seconds,
        CancellationToken ct)
    {
        var workspace = Workspaces.For(ctx);
        var sandbox = services.GetRequiredService<ISandboxClient>();
        var windows = services.GetRequiredService<EgressWindows>();

        await Workspaces.TaintAsync(workspace, services, ct);
        var firstChange = await Workspaces.NoteChangeAsync(ctx, workspace, services, ct);
        RunResult? answered = null;
        EgressWindow? window = null;
        IReadOnlyList<GitTransport> transports = [];
        string? unavailable = null;
        Visibility? visibility = null;
        try
        {
            // The window resolves the speaker's Git transports (Task 5's resolver: the speaker's authority only) before the run
            // carries their non-secret descriptors: the sandbox turns them into the command's fixed Git environment, and the
            // broker attaches the credential in core memory. No connection resolves no descriptor and the run is exactly what
            // it always was, so anonymous Git stays available.
            var broker = services.GetRequiredService<Git.IGitBrokerAccess>();
            window = await windows.OpenAsync(workspace.Key, ctx.Org, ctx.Room, ct2 => broker.ResolveAsync(ctx, ct2), ct);
            // Read while the window is open: closing it drops them.
            transports = window.GitTransports;
            answered = await sandbox.RunAsync(workspace.Key,
                new RunRequest(command, stdin, seconds + RequestMarginSeconds, CheckpointId.ForTurn(ctx.Turn.Value), CommandSeconds: seconds,
                    GitTransports: transports.Count > 0 ? transports : null), ct);
        }
        catch (SandboxUnavailableException e)
        {
            unavailable = e.Message;
        }
        finally
        {
            window?.Dispose();
            // However it ended: a call still counted as under way keeps its turn's files from being measured.
            await Workspaces.NoteCallEndedAsync(ctx, workspace, answered?.Checkpoint, firstChange, services);
            // A command that connected leaves its row, on every path, a stopped or timed-out command included: the bytes have left.
            if (window is { Record.IsEmpty: false })
                visibility = await RecordNetworkUseAsync(ctx, workspace, window.Record, services);
        }
        // Read once the window is closed, when it is final.
        var network = window!.Record;

        // The label the row was written under when there was a row; otherwise (no connection, or the first read failed) the result's own read,
        // which throws for the result when the record still can't be read.
        visibility ??= await Workspaces.VisibilityAsync(workspace, services, ct);
        var line = NetworkLine.Of(network);
        return unavailable is null
            ? ToolResult.Ok(Describe(answered!, seconds, line,
                AskedForAnAccount(answered!, transports, services.GetRequiredService<Git.GitProviderCatalog>())), visibility)
            : ToolResult.Fail(unavailable + "\n" + line, visibility);
    }

    /// <summary>
    /// The label of the command's result (<see cref="Workspaces.VisibilityAsync"/>), with the row for <paramref name="record"/> written under
    /// it; null, and nothing written, when the label can't be read (a default label would be a second rule). Both without the turn's token, as
    /// <see cref="Workspaces.NoteCallEndedAsync"/> runs: a stopped turn is the one most likely to be looked up. It throws nothing, so nothing
    /// is thrown out of the <c>finally</c> it runs in: the result path reads the label again with the turn's token and fails the result
    /// itself (<see cref="Workspaces.ReadFailedText"/>); if that second read succeeds the result is shown with no row, as for a row that
    /// could not be written (<see cref="NetworkUseStore.AddAsync"/> never throws either).
    /// </summary>
    private static async Task<Visibility?> RecordNetworkUseAsync(TurnContext ctx, Workspace workspace, EgressRecord record,
        IServiceProvider services)
    {
        Visibility label;
        try
        {
            label = await Workspaces.VisibilityAsync(workspace, services, CancellationToken.None);
        }
        catch (Exception)
        {
            return null;
        }
        await services.GetRequiredService<NetworkUseStore>().AddAsync(ctx, record, label, CancellationToken.None);
        return label;
    }

    /// <summary>A failed result for arguments that won't do, scoped to the workspace like every other answer of these tools.</summary>
    public static async Task<ToolResult> FailAsync(TurnContext ctx, IServiceProvider services, string message, CancellationToken ct) =>
        ToolResult.Fail(message, await Workspaces.VisibilityAsync(Workspaces.For(ctx), services, ct));

    /// <summary>
    /// The core's own lines first, then what the command printed: how the command ended (<see cref="Ending"/>), the
    /// <paramref name="network"/> line, where a person connects a Git account when <paramref name="gitNotAvailable"/>, what became of the undo
    /// point when it is not what it should be; then stdout, then
    /// <c>[stderr]</c> and stderr when there is any, and <c>[output cut]</c> when the sandbox cut it.
    /// </summary>
    public static string Describe(RunResult result, int seconds, string network, bool gitNotAvailable = false)
    {
        var lines = new List<string> { Ending(result, seconds), network };
        if (gitNotAvailable) lines.Add(GitNotAvailable);
        if (UndoNote(result.Checkpoint) is { } note) lines.Add(note);
        var stdout = WithoutFinalNewline(result.Stdout);
        if (stdout.Length > 0) lines.Add(stdout);
        var stderr = WithoutFinalNewline(result.Stderr);
        if (stderr.Length > 0)
        {
            lines.Add("[stderr]");
            lines.Add(stderr);
        }
        if (result.OutputCut) lines.Add("[output cut]");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// The first line of a result: <c>exit &lt;code&gt;</c> for a command that ended by itself, the code and the reason
    /// for one that was stopped (<c>exit 124 (timed out after 60 seconds)</c>,
    /// <c>exit 137 (killed: out of memory in the workspace)</c>), and <c>no exit code</c> with the reason when no process
    /// returned one: the sandbox lost track of it, it never started, or its start got no answer.
    /// </summary>
    public static string Ending(RunResult result, int seconds)
    {
        var exit = "exit " + result.ExitCode.ToString(CultureInfo.InvariantCulture);
        return result.End switch
        {
            RunEnd.TimedOut => $"{exit} (timed out after {seconds.ToString(CultureInfo.InvariantCulture)} seconds)",
            RunEnd.OutOfMemory => exit + " (killed: out of memory in the workspace)",
            RunEnd.Lost => "no exit code (the sandbox lost track of the command: the workspace was shut down or stopped answering)",
            RunEnd.NotStarted => "no exit code (not started: its time ran out before the command could start)",
            RunEnd.Unanswered => "no exit code (the sandbox got no answer starting the command within its time: it may not have run, or may still be running)",
            _ => exit,
        };
    }

    /// <summary>What to tell the model about a turn's undo point when it is not what it should be, or null.</summary>
    public static string? UndoNote(CheckpointState state) => state switch
    {
        CheckpointState.Failed => "[No undo point could be made for this turn.]",
        CheckpointState.CreatedWhileBusy => "[The undo point was taken while another command was running.]",
        _ => null,
    };

    private static string WithoutFinalNewline(string? text)
    {
        text ??= "";
        if (text.EndsWith("\r\n", StringComparison.Ordinal)) return text[..^2];
        return text.EndsWith('\n') ? text[..^1] : text;
    }
}
