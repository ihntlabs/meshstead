using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools;

/// <summary>
/// <c>terminal</c>: runs one shell command in the turn's workspace (<see cref="Workspaces.For"/>), with the turn's undo
/// point. A command that matches a danger rule waits for a person; an ordinary one runs at once. The name follows Hermes,
/// so ported skills read correctly. Write, not Read: its call is claimed once and never started past its start deadline.
/// </summary>
public sealed class TerminalTool : ITool
{
    public const string Name = "terminal";
    private const string CommandProperty = "command";

    public ToolDefinition Definition { get; } = new(
        Name,
        "Runs a shell command (bash) in this conversation's workspace: a Linux machine whose files are kept from one "
        + "conversation to the next. A private conversation has its own workspace; a shared room shares one. The answer "
        + "starts with the exit code and, when the command was stopped, why (it timed out, or ran out of memory), or says "
        + "there is no exit code and why (it never started, or the sandbox lost track of it); "
        + "its next line is the server's Network line (what the command connected to, and what was refused), "
        + "written before anything the command printed, so a Network line further down is the command's own output; "
        + "then its output, then anything it wrote to stderr. "
        + "If a command is refused for a LAN host or non-443 port (such as SSH :22 or a database :5432), or an admin asks to allow hosts, call network_allow_endpoints to propose them for approval. "
        + "Commands that could destroy work are put to a person first.",
        """{"type":"object","properties":{"command":{"type":"string","description":"The command to run, as you would type it in bash."},"timeout_seconds":{"type":"integer","minimum":1,"description":"How long it may run. Leave it out for the longest allowed."},"secrets":{"type":"array","items":{"type":"string"},"description":"Optional names of saved secrets (from this turn's prompt) whose env vars should be injected for this command only."}},"required":["command"]}""",
        ToolEffect.Write,
        CommandRun.Timeout, Group: ToolGroups.Workspace);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (await Workspaces.GuardAsync(ctx, services, ct) is { } refused) return refused;
        if (!TryRead(call, services, out var command, out _, out var secrets, out var error)) return ApprovalNeed.Fails(error);
        return await CommandRun.ApproveWithSecretsAsync(ctx, services, command, DangerousCommands.Check(command), secrets, "any command", ct);
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryRead(call, services, out var command, out var seconds, out var secrets, out var error))
            return await CommandRun.FailAsync(ctx, services, error, ct);
        return await CommandRun.RunAsync(ctx, services, command, null, seconds, ct, secrets);
    }

    /// <summary><c>command</c>, <c>timeout_seconds</c>, and optional <c>secrets</c>. Every other property is ignored: none can name a workspace.</summary>
    private static bool TryRead(ToolCall call, IServiceProvider services, out string command, out int seconds, out IReadOnlyList<string> secrets, out string error)
    {
        command = "";
        seconds = 0;
        secrets = [];
        error = "";
        if (!CommandRun.TryParse(call.ArgumentsJson, out var root))
        {
            error = "The arguments were not a JSON object.";
            return false;
        }
        if (CommandRun.Text(root, CommandProperty) is not { } text)
        {
            error = "Give the command to run in \"command\".";
            return false;
        }
        // A command holding a hidden value's marker (a heredoc of what was read) would write the marker into a file.
        if (WriteFileTool.HoldsHidden(text))
        {
            error = WriteFileTool.MaskedContent;
            return false;
        }
        if (CommandRun.OverBytes(text, SandboxLimits.MaxCommandBytes))
        {
            error = $"The command is over {CommandRun.Bytes(SandboxLimits.MaxCommandBytes)} bytes.";
            return false;
        }
        if (!CommandRun.TryReadSeconds(root, CommandRun.MaxSeconds(services), out seconds, out error)) return false;
        if (!CommandRun.TryReadSecrets(root, out secrets, out error)) return false;
        command = text;
        return true;
    }
}
