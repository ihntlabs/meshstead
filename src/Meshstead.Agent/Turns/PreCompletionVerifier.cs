using System.Text.Json;
using Meshstead.Rooms;
using Meshstead.Skills;
using Meshstead.Tools;

namespace Meshstead.Turns;

/// <summary>Result of checking whether a turn should pause once to verify unverified workspace code/config edits.</summary>
public sealed record PreCompletionVerdict(
    bool ShouldNudge,
    IReadOnlyList<string> UnverifiedPaths,
    string? NudgeMessage)
{
    public static readonly PreCompletionVerdict None = new(false, [], null);
}

/// <summary>
/// Pure helper that detects when a turn edited workspace code/config files (<c>write_file</c> / <c>edit_file</c>)
/// without running a verification command (<c>terminal</c> / <c>execute_code</c>) afterward, and produces at most
/// one lightweight pre-completion verification nudge per turn.
/// </summary>
public static class PreCompletionVerifier
{
    private const int MaxListedPaths = 5;

    private static readonly HashSet<string> MutationTools = new(StringComparer.Ordinal)
    {
        "write_file",
        "edit_file",
    };

    private static readonly HashSet<string> VerificationTools = new(StringComparer.Ordinal)
    {
        "terminal",
        "execute_code",
        SkillTools.RunScript,
    };

    private static readonly HashSet<string> CodeOrConfigExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // .NET
        ".cs", ".fs", ".vb", ".csproj", ".fsproj", ".vbproj", ".sln", ".slnx", ".props", ".targets", ".razor", ".cshtml",
        // JS / TS / Web
        ".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs", ".vue", ".svelte", ".astro",
        ".html", ".htm", ".css", ".scss", ".sass", ".less",
        // Systems / Backend / Scripting
        ".py", ".pyi", ".go", ".rs", ".java", ".kt", ".kts", ".scala", ".rb", ".php",
        ".c", ".cc", ".cpp", ".cxx", ".h", ".hpp", ".hh", ".swift", ".dart", ".zig", ".ex", ".exs", ".lua", ".r", ".sql",
        ".sh", ".bash", ".zsh", ".ps1", ".bat", ".cmd",
        // Config / IaC / Schemas
        ".json", ".jsonc", ".yaml", ".yml", ".toml", ".xml", ".ini", ".conf", ".cfg", ".env",
        ".tf", ".tfvars", ".hcl", ".graphql", ".gql", ".proto", ".prisma", ".dockerfile",
    };

    private static readonly HashSet<string> CodeOrConfigFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Dockerfile",
        "Containerfile",
        "Makefile",
        "GNUmakefile",
        "Justfile",
        "Rakefile",
        "Gemfile",
        "Procfile",
        "Caddyfile",
        "Vagrantfile",
        "CMakeLists.txt",
        "Jenkinsfile",
    };

    public static bool HasVerificationTool(IEnumerable<ToolDefinition>? offeredTools) =>
        offeredTools is not null && offeredTools.Any(t => VerificationTools.Contains(t.Name));

    /// <summary>
    /// Returns true when <paramref name="path"/> looks like a source code, build, script, or configuration file
    /// (and false for pure prose/documentation/data assets such as <c>.md</c>, <c>.txt</c>, <c>.csv</c>, or images).
    /// </summary>
    public static bool IsCodeOrConfigFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = path.Trim().Replace('\\', '/').TrimEnd('/');
        if (trimmed.Length == 0) return false;
        var fileName = trimmed.Contains('/') ? trimmed[(trimmed.LastIndexOf('/') + 1)..] : trimmed;
        if (fileName.Length == 0) return false;
        if (CodeOrConfigFileNames.Contains(fileName)) return true;

        var dot = fileName.LastIndexOf('.');
        if (dot < 0 || dot == fileName.Length - 1) return false;
        var ext = fileName[dot..];
        return CodeOrConfigExtensions.Contains(ext);
    }

    /// <summary>
    /// Returns the distinct code/config file paths edited via succeeded <c>write_file</c>/<c>edit_file</c> calls
    /// after the most recent completed <c>terminal</c>/<c>execute_code</c> call in <paramref name="currentTurnSteps"/>.
    /// </summary>
    public static IReadOnlyList<string> CollectUnverifiedEditedFiles(IEnumerable<TurnStepRecord>? currentTurnSteps)
    {
        if (currentTurnSteps is null) return [];

        var unverified = new List<string>();
        var unverifiedSet = new HashSet<string>(StringComparer.Ordinal);

        foreach (var step in currentTurnSteps.OrderBy(s => s.Step))
        {
            foreach (var call in step.Calls)
            {
                if (call.State != StepCallState.Done) continue;

                if (VerificationTools.Contains(call.Tool))
                {
                    // A completed (or user-denied) verification command settles earlier edits so we never nag again.
                    if (call.Outcome is ToolOutcome.Succeeded or ToolOutcome.Denied)
                    {
                        unverified.Clear();
                        unverifiedSet.Clear();
                    }
                    continue;
                }

                if (call.Outcome == ToolOutcome.Succeeded && MutationTools.Contains(call.Tool))
                {
                    var path = ExtractEditedPath(call.ArgumentsJson);
                    if (path is not null && IsCodeOrConfigFile(path) && unverifiedSet.Add(path))
                        unverified.Add(path);
                }
            }
        }

        return unverified;
    }

    /// <summary>
    /// Returns true when the turn still has at least 2 steps and remaining wall-clock/token budget
    /// (one step to execute a verification command and one step to report the final answer) before hitting turn guards.
    /// </summary>
    public static bool HasVerificationHeadroom(
        TurnRecord record,
        int currentStep,
        TurnSettings settings,
        DateTimeOffset now,
        string agentDisplayName) =>
        TurnGuards.Check(record, currentStep + 2, settings, now, agentDisplayName) is null;

    public static PreCompletionVerdict Evaluate(
        IReadOnlyList<TurnStepRecord> currentTurnSteps,
        IReadOnlyList<ToolDefinition> offeredTools,
        bool alreadyNudged,
        IReadOnlyList<string>? verificationCommands = null)
    {
        if (alreadyNudged || currentTurnSteps.Count == 0 || !HasVerificationTool(offeredTools))
            return PreCompletionVerdict.None;

        var unverified = CollectUnverifiedEditedFiles(currentTurnSteps);
        if (unverified.Count == 0)
            return PreCompletionVerdict.None;

        return new PreCompletionVerdict(true, unverified, FormatNudge(unverified, verificationCommands));
    }

    /// <summary>
    /// Builds the tail reminder note for the post-nudge verification step while unverified edits remain.
    /// Returns null once the agent has run a verification command (or if verification tools are no longer offered).
    /// </summary>
    public static string? BuildNudgePromptNote(
        IReadOnlyList<TurnStepRecord> currentTurnSteps,
        IReadOnlyList<ToolDefinition> offeredTools,
        IReadOnlyList<string>? verificationCommands = null)
    {
        if (currentTurnSteps.Count == 0 || !HasVerificationTool(offeredTools))
            return null;

        var unverified = CollectUnverifiedEditedFiles(currentTurnSteps);
        return unverified.Count == 0 ? null : FormatNudge(unverified, verificationCommands);
    }

    private static string FormatNudge(IReadOnlyList<string> unverifiedPaths, IReadOnlyList<string>? verificationCommands = null)
    {
        var shown = unverifiedPaths.Take(MaxListedPaths).Select(p => $"`{PromptBuilder.OneLine(p)}`").ToList();
        var more = unverifiedPaths.Count > MaxListedPaths ? $" (+{unverifiedPaths.Count - MaxListedPaths} more)" : "";
        var filesSummary = string.Join(", ", shown) + more;
        if (verificationCommands is { Count: > 0 })
        {
            var cmds = string.Join(", ", verificationCommands.Select(c => $"`{PromptBuilder.OneLine(c)}`"));
            return "## Verification check before finishing\n" +
                $"You edited {filesSummary} without running a verification command afterward. " +
                $"Before giving your final reply, run the workspace's declared verification check ({cmds}) via `terminal`, `execute_code`, or `skill_run_script` to verify your edits work cleanly, then report the observed result.";
        }
        return "## Verification check before finishing\n" +
            $"You edited {filesSummary} without running a verification command afterward. " +
            "Before giving your final reply, run a quick build, typecheck, lint, or test command (via `terminal` or `execute_code`) to verify your edits work cleanly, then report the observed result.";
    }

    private static string? ExtractEditedPath(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (doc.RootElement.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String)
                return p.GetString();
            if (doc.RootElement.TryGetProperty("file_path", out var fp) && fp.ValueKind == JsonValueKind.String)
                return fp.GetString();
        }
        catch (JsonException)
        {
            // Ignore malformed or truncated arguments.
        }
        return null;
    }
}
