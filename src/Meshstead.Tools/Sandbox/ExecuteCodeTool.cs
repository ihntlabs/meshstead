using Meshstead.Sandbox.Protocol;

namespace Meshstead.Tools;

/// <summary>
/// <c>execute_code</c>: runs a piece of python, node or bash in the turn's workspace, the code given on stdin, with the
/// turn's undo point. Only bash is checked for danger: the patterns are shell patterns, and code in another language that
/// does the same thing is an accepted gap. The name follows Hermes. Write, like <see cref="TerminalTool"/>.
/// </summary>
public sealed class ExecuteCodeTool : ITool
{
    public const string Name = "execute_code";

    /// <summary>
    /// Each language, and the command that reads a program from stdin. Python runs with <c>-P</c>, so a file the workspace holds
    /// (a planted <c>struct.py</c>, say) is not imported in place of the standard library's.
    /// </summary>
    private static readonly Dictionary<string, string> Interpreters = new(StringComparer.Ordinal)
    {
        ["python"] = "python3 -P -",
        ["node"] = "node -",
        ["bash"] = "bash -s",
    };

    public ToolDefinition Definition { get; } = new(
        Name,
        "Runs a program in python, node or bash in this conversation's workspace: a Linux machine whose files are kept from "
        + "one conversation to the next. A private conversation has its own workspace; a shared room shares one. Python runs "
        + "without this folder on its import path: to import a file you wrote, call sys.path.insert(0, '.') first, or run it with "
        + "terminal. The answer "
        + "starts with the exit code and, when the program was stopped, why (it timed out, or ran out of memory), or says "
        + "there is no exit code and why (it never started, or the sandbox lost track of it); "
        + "its next line is the server's Network line (what the command connected to, and what was refused), "
        + "written before anything the command printed, so a Network line further down is the command's own output; "
        + "then its output, then anything it wrote to stderr."
        + " To batch read-only tools locally, GET $MESHSTEAD_CODE_MODE_URL/v1/tools or POST /v1/call ({tool,arguments} or {calls:[...]}) with header Authorization: Bearer $MESHSTEAD_CODE_MODE_TOKEN.",
        """{"type":"object","properties":{"language":{"type":"string","enum":["python","node","bash"]},"code":{"type":"string","description":"The whole program."},"timeout_seconds":{"type":"integer","minimum":1,"description":"How long it may run. Leave it out for the longest allowed."},"secrets":{"type":"array","items":{"type":"string"},"description":"Optional names of saved secrets (from this turn's prompt) whose env vars should be injected for this program only."}},"required":["language","code"]}""",
        ToolEffect.Write,
        CommandRun.Timeout, Group: ToolGroups.Workspace);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (await Workspaces.GuardAsync(ctx, services, ct) is { } refused) return refused;
        if (!TryRead(call, services, out var program, out var error)) return ApprovalNeed.Fails(error);
        IReadOnlyList<DangerFinding> dangers = program.Language == "bash" ? DangerousCommands.Check(program.Code) : [];
        var need = await CommandRun.ApproveWithSecretsAsync(ctx, services, program.Code, dangers, program.Secrets, "any program", ct);
        // Code is stdin and may be far longer than a command; a card must still show all of it.
        if (need is not null && need.Failure is null && CommandRun.OverBytes(program.Code, SandboxLimits.MaxCommandBytes))
            return ApprovalNeed.Fails(
                $"This code needs approval and is too long to be shown in full: keep it under {CommandRun.Bytes(SandboxLimits.MaxCommandBytes)} bytes.");
        return need;
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryRead(call, services, out var program, out var error))
            return await CommandRun.FailAsync(ctx, services, error, ct);
        return await CommandRun.RunAsync(ctx, services, Interpreters[program.Language], program.Code, program.Seconds, ct, program.Secrets);
    }

    private sealed record Asked(string Language, string Code, int Seconds, IReadOnlyList<string> Secrets);

    /// <summary><c>language</c>, <c>code</c>, <c>timeout_seconds</c>, and optional <c>secrets</c>. Every other property is ignored.</summary>
    private static bool TryRead(ToolCall call, IServiceProvider services, out Asked program, out string error)
    {
        program = null!;
        error = "";
        if (!CommandRun.TryParse(call.ArgumentsJson, out var root))
        {
            error = "The arguments were not a JSON object.";
            return false;
        }
        if (CommandRun.Text(root, "language") is not { } language || !Interpreters.ContainsKey(language))
        {
            error = "\"language\" must be python, node or bash.";
            return false;
        }
        if (CommandRun.Text(root, "code") is not { } code)
        {
            error = "Give the code to run in \"code\".";
            return false;
        }
        // A program holding a hidden value's marker would write the marker where the value was.
        if (WriteFileTool.HoldsHidden(code))
        {
            error = WriteFileTool.MaskedContent;
            return false;
        }
        if (CommandRun.OverBytes(code, SandboxLimits.MaxStdinBytes))
        {
            error = $"The code is over {CommandRun.Bytes(SandboxLimits.MaxStdinBytes)} bytes.";
            return false;
        }
        if (!CommandRun.TryReadSeconds(root, CommandRun.MaxSeconds(services), out var seconds, out error)) return false;
        if (!CommandRun.TryReadSecrets(root, out var secrets, out error)) return false;
        program = new Asked(language, code, seconds, secrets);
        return true;
    }
}
