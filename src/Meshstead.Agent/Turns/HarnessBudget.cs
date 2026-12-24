using Meshstead.Tools;

namespace Meshstead.Turns;

/// <summary>Estimated token budget for a single platform prompt block.</summary>
public sealed record PromptBlockBudget(string Key, string Title, int Chars, int EstimatedTokens);

/// <summary>
/// Deterministic harness token budget breakdown computed with the zero-dependency <c>(chars + 3) / 4</c> estimator.
/// Shared by the admin platform-prompt endpoint and baseline budget tests.
/// </summary>
public sealed record HarnessTokenBudget(
    int SystemPromptChars,
    int SystemPromptTokens,
    int SkillsIndexChars,
    int SkillsIndexTokens,
    int EagerToolCount,
    int FoldedToolCount,
    int EagerToolSchemaChars,
    int EagerToolSchemaTokens,
    int TotalBaselineTokens,
    IReadOnlyList<PromptBlockBudget> Blocks);

/// <summary>Deterministic <c>(chars + 3) / 4</c> token budget estimator for platform prompts and tool schemas.</summary>
public static class HarnessBudget
{
    public const int PlatformPromptTokenCap = 1_500;
    public const int StarterBaselineTokenCap = 4_500;

    /// <summary>Estimates tokens for <paramref name="text"/> using <c>(chars + 3) / 4</c>.</summary>
    public static int EstimateTokens(string? text) =>
        string.IsNullOrEmpty(text) ? 0 : (text.Length + 3) / 4;

    /// <summary>Estimates tokens for a character count using <c>(chars + 3) / 4</c>.</summary>
    public static int EstimateTokens(int chars) =>
        chars <= 0 ? 0 : (chars + 3) / 4;

    /// <summary>Computes a deterministic <see cref="HarnessTokenBudget"/> from prompt blocks and eager/folded tool sets.</summary>
    public static HarnessTokenBudget Compute(
        string? nameLine,
        IReadOnlyList<PromptBlock> blocks,
        IReadOnlyList<ToolDefinition> eagerTools,
        int foldedToolCount = 0)
    {
        var blockBudgets = blocks
            .Select(b => new PromptBlockBudget(b.Key, b.Title, b.Text.Length, EstimateTokens(b.Text)))
            .ToList();

        var skillsBlock = blocks.FirstOrDefault(b => string.Equals(b.Key, PlatformPrompt.SkillsKey, StringComparison.Ordinal));
        var skillsIndexChars = skillsBlock?.Text.Length ?? 0;

        var nonSkillsBlocks = blocks
            .Where(b => !string.Equals(b.Key, PlatformPrompt.SkillsKey, StringComparison.Ordinal))
            .ToList();
        var systemPromptChars = nonSkillsBlocks.Sum(b => b.Text.Length)
            + (nonSkillsBlocks.Count > 1 ? (nonSkillsBlocks.Count - 1) * 2 : 0)
            + (string.IsNullOrEmpty(nameLine) ? 0 : nameLine.Length + (nonSkillsBlocks.Count > 0 ? 2 : 0));

        var eagerToolSchemaChars = checked((int)McpToolFolding.EstimateListingChars(eagerTools));

        var systemPromptTokens = EstimateTokens(systemPromptChars);
        var skillsIndexTokens = EstimateTokens(skillsIndexChars);
        var eagerToolSchemaTokens = EstimateTokens(eagerToolSchemaChars);
        var totalBaselineTokens = systemPromptTokens + skillsIndexTokens + eagerToolSchemaTokens;

        return new HarnessTokenBudget(
            SystemPromptChars: systemPromptChars,
            SystemPromptTokens: systemPromptTokens,
            SkillsIndexChars: skillsIndexChars,
            SkillsIndexTokens: skillsIndexTokens,
            EagerToolCount: eagerTools.Count,
            FoldedToolCount: foldedToolCount,
            EagerToolSchemaChars: eagerToolSchemaChars,
            EagerToolSchemaTokens: eagerToolSchemaTokens,
            TotalBaselineTokens: totalBaselineTokens,
            Blocks: blockBudgets);
    }
}
