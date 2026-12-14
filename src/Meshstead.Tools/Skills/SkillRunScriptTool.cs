using System.Text.Json;
using Meshstead.Sandbox.Protocol;
using Meshstead.Skills;
using Microsoft.Extensions.DependencyInjection;

namespace Meshstead.Tools;

/// <summary>
/// <c>skill_run_script</c>: executes a helper script stored under <c>scripts/</c> inside a usable skill directly inside
/// the conversation's sandboxed workspace, with POSIX-quoted positional args, stdin script streaming, dangerous-command
/// checks on shell scripts, saved-secret custody, and turn checkpoints.
/// </summary>
public sealed class SkillRunScriptTool : ITool
{
    public const string Name = SkillTools.RunScript;
    public const int MaxArgs = 32;
    public const int MaxArgChars = 2_000;

    private static readonly Dictionary<string, string> Interpreters = new(StringComparer.OrdinalIgnoreCase)
    {
        [".py"] = "python3 -P -",
        [".sh"] = "bash -s --",
        [".bash"] = "bash -s --",
        [".js"] = "node -",
        [".cjs"] = "node -",
        [".mjs"] = "node --input-type=module -",
    };

    public ToolDefinition Definition { get; } = new(
        Name,
        SkillTools.RunScriptDescription,
        SkillTools.RunScriptSchema,
        ToolEffect.Write,
        CommandRun.Timeout,
        Group: ToolGroups.Skills);

    public async Task<ApprovalNeed?> ApprovalNeededAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (await Workspaces.GuardAsync(ctx, services, ct) is { } refused) return refused;
        if (!TryRead(call, services, out var asked, out var error)) return ApprovalNeed.Fails(error);

        var (file, resolveError) = await ResolveScriptAsync(asked, ctx, services, ct);
        if (resolveError is not null) return ApprovalNeed.Fails(resolveError);

        IReadOnlyList<DangerFinding> dangers = IsShellScript(asked.Path) ? DangerousCommands.Check(file!.Text) : [];
        var argsLabel = asked.Args.Count > 0 ? $" (args: {string.Join(" ", asked.Args)})" : "";
        var preview = $"Skill script: {asked.Skill}/{asked.Path}{argsLabel}\n\n{file!.Text}";
        var need = await CommandRun.ApproveWithSecretsAsync(ctx, services, preview, dangers, asked.Secrets, "any skill script", ct);
        if (need is not null && need.Failure is null && CommandRun.OverBytes(preview, SandboxLimits.MaxCommandBytes))
            return ApprovalNeed.Fails(
                $"This skill script needs approval and is too long to be shown in full: keep it under {CommandRun.Bytes(SandboxLimits.MaxCommandBytes)} bytes.");
        return need;
    }

    public async Task<ToolResult> InvokeAsync(ToolCall call, TurnContext ctx, IServiceProvider services, CancellationToken ct)
    {
        if (!TryRead(call, services, out var asked, out var error))
            return await CommandRun.FailAsync(ctx, services, error, ct);

        var (file, resolveError) = await ResolveScriptAsync(asked, ctx, services, ct);
        if (resolveError is not null)
            return await CommandRun.FailAsync(ctx, services, resolveError, ct);

        var command = BuildInterpreterCommand(asked.Path, asked.Args);
        return await CommandRun.RunAsync(ctx, services, command, file!.Text, asked.Seconds, ct, asked.Secrets);
    }

    internal static string BuildInterpreterCommand(string path, IReadOnlyList<string> args)
    {
        var ext = Path.GetExtension(path);
        if (!Interpreters.TryGetValue(ext, out var baseCmd))
            throw new ArgumentException($"Unsupported skill script extension '{ext}'.", nameof(path));
        if (args.Count == 0) return baseCmd;
        return baseCmd + " " + string.Join(" ", args.Select(QuotePosix));
    }

    internal static string QuotePosix(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static bool IsShellScript(string path) =>
        path.EndsWith(".sh", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".bash", StringComparison.OrdinalIgnoreCase);

    private static async Task<(SkillFile? File, string? Error)> ResolveScriptAsync(
        Asked asked,
        TurnContext ctx,
        IServiceProvider services,
        CancellationToken ct)
    {
        var store = services.GetRequiredService<SkillStore>();
        var skill = await store.ViewAsync(SkillUse.Of(ctx), asked.Skill, ct);
        if (skill is null)
            return (null, SkillCopy.NotFound(asked.Skill));

        var file = skill.Files.FirstOrDefault(f => string.Equals(f.Path, asked.Path, StringComparison.Ordinal));
        if (file is null)
            return (null, SkillCopy.NoSuchFile(asked.Skill, asked.Path));

        if (WriteFileTool.HoldsHidden(file.Text))
            return (null, WriteFileTool.MaskedContent);

        if (CommandRun.OverBytes(file.Text, SandboxLimits.MaxStdinBytes))
            return (null, $"The script is over {CommandRun.Bytes(SandboxLimits.MaxStdinBytes)} bytes.");

        return (file, null);
    }

    private sealed record Asked(string Skill, string Path, IReadOnlyList<string> Args, int Seconds, IReadOnlyList<string> Secrets);

    private static bool TryRead(ToolCall call, IServiceProvider services, out Asked asked, out string error)
    {
        asked = null!;
        error = "";
        if (!CommandRun.TryParse(call.ArgumentsJson, out var root))
        {
            error = "The arguments were not a JSON object.";
            return false;
        }
        if (CommandRun.Text(root, "skill") is not { } skill)
        {
            error = "Give the skill name in \"skill\".";
            return false;
        }
        if (CommandRun.Text(root, "path") is not { } rawPath)
        {
            error = "Give the script path under scripts/ in \"path\".";
            return false;
        }
        var path = rawPath.Trim();
        if (!IsValidScriptPath(path))
        {
            error = "\"path\" must be a relative path under scripts/ with no '..', '\\', or NUL, ending in .py, .sh, .bash, .js, .mjs, or .cjs.";
            return false;
        }

        var args = new List<string>();
        if (root.TryGetProperty("args", out var argsEl) && argsEl.ValueKind != JsonValueKind.Null)
        {
            if (argsEl.ValueKind != JsonValueKind.Array)
            {
                error = "\"args\" must be an array of strings.";
                return false;
            }
            foreach (var item in argsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    error = "Every entry in \"args\" must be a string.";
                    return false;
                }
                var val = item.GetString()!;
                if (val.Contains('\0'))
                {
                    error = "Arguments cannot contain NUL characters.";
                    return false;
                }
                if (val.Length > MaxArgChars)
                {
                    error = $"Each argument must be at most {MaxArgChars} characters.";
                    return false;
                }
                if (WriteFileTool.HoldsHidden(val))
                {
                    error = WriteFileTool.MaskedContent;
                    return false;
                }
                args.Add(val);
                if (args.Count > MaxArgs)
                {
                    error = $"At most {MaxArgs} arguments can be passed to a skill script.";
                    return false;
                }
            }
        }

        if (!CommandRun.TryReadSeconds(root, CommandRun.MaxSeconds(services), out var seconds, out error)) return false;
        if (!CommandRun.TryReadSecrets(root, out var secrets, out error)) return false;

        asked = new Asked(skill.Trim(), path, args, seconds, secrets);
        return true;
    }

    internal static bool IsValidScriptPath(string path)
    {
        if (!path.StartsWith("scripts/", StringComparison.Ordinal)) return false;
        if (path.Contains('\0') || path.Contains('\\')) return false;
        var segments = path.Split('/');
        if (segments.Length < 2 || segments.Any(s => s is "" or "." or "..")) return false;
        return Interpreters.ContainsKey(Path.GetExtension(path));
    }
}
