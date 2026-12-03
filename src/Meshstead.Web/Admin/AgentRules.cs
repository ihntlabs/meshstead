using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Meshstead.Agents;
using Meshstead.Providers;
using Meshstead.Tools;
using Meshstead.Web.Setup;

namespace Meshstead.Web.Admin;

internal static partial class AgentRules
{
    public const int MaxSoulLength = 100_000;
    public const int MinContextWindow = 1_000;
    public const int MaxContextWindow = 2_000_000;

    /// <summary>Control characters, format characters (zero-width, direction overrides) and the Unicode line and paragraph separators.</summary>
    [GeneratedRegex(@"[\p{Cc}\p{Cf}\u2028\u2029]")]
    private static partial Regex NotOneLine();

    /// <summary>
    /// Whether a role is refused: more than <see cref="AgentDefinition.MaxRoleLength"/> characters once trimmed, or not one line.
    /// A blank role is allowed (it means none). What <see cref="CheckAsync"/> applies, and what every starter template's summary must pass.
    /// </summary>
    public static bool RoleInvalid(string? role) =>
        !string.IsNullOrWhiteSpace(role) && (role.Trim().Length > AgentDefinition.MaxRoleLength || NotOneLine().IsMatch(role));

    public static async Task<ProblemDetails?> CheckAsync(string displayName, string? soul, string? role, string provider, string model, IAgentChatClientFactory providers,
        IReadOnlyList<string>? tools, int? contextWindow, int? commandSeconds, IToolCatalog catalog, CancellationToken ct,
        IReadOnlySet<string>? extraTools = null)
    {
        if (Names.Invalid(displayName))
            return new ProblemDetails { Status = 400, Title = "A display name is required (up to 100 characters)." };
        if ((soul?.Length ?? 0) > MaxSoulLength)
            return new ProblemDetails { Status = 400, Title = "The soul is too long." };
        if (RoleInvalid(role))
            return new ProblemDetails { Status = 400, Title = "A role is one line of up to 160 characters." };
        if (string.IsNullOrWhiteSpace(provider) || !await providers.HasProviderAsync(provider, ct))
            return new ProblemDetails { Status = 400, Title = $"Unknown provider '{provider}'." };
        if (string.IsNullOrWhiteSpace(model))
            return new ProblemDetails { Status = 400, Title = "A model is required." };
        if (contextWindow is < MinContextWindow or > MaxContextWindow)
            return new ProblemDetails { Status = 400, Title = "A context window is between 1,000 and 2,000,000 tokens." };
        if (commandSeconds is < AgentDefinition.MinCommandSeconds or > AgentDefinition.MaxCommandSeconds)
            return new ProblemDetails { Status = 400, Title = "A command may run for between 30 and 600 seconds." };
        var known = catalog.All.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in tools ?? [])
            if (name is null || (!known.Contains(name) && (extraTools is null || !extraTools.Contains(name))))
                return new ProblemDetails { Status = 400, Title = $"There is no tool named '{name}'." };
        return null;
    }

    /// <summary>
    /// Refuses a list of backups (<see cref="AgentDefinition.Fallbacks"/>) for an agent whose own choice is <paramref name="provider"/> and
    /// <paramref name="model"/>: more than <see cref="AgentDefinition.MaxFallbacks"/>; a provider that doesn't exist; a blank model; an entry
    /// equal (provider ignoring case, model exactly, once trimmed) to the agent's own or an earlier one; or a model the provider doesn't offer
    /// (<see cref="CheckModelAsync"/>). Null or empty is fine.
    /// </summary>
    public static async Task<ProblemDetails?> CheckFallbacksAsync(string provider, string model, IReadOnlyList<ProviderChoice>? fallbacks,
        IAgentChatClientFactory providers, CancellationToken ct)
    {
        if (fallbacks is null or []) return null;
        if (fallbacks.Count > AgentDefinition.MaxFallbacks)
            return new ProblemDetails { Status = 400, Title = "An agent has at most two backups." };
        var seen = new List<ProviderChoice> { new(provider, model.Trim()) };
        foreach (var entry in fallbacks)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Provider) || !await providers.HasProviderAsync(entry.Provider, ct))
                return new ProblemDetails { Status = 400, Title = $"Unknown provider '{entry?.Provider}'." };
            if (string.IsNullOrWhiteSpace(entry.Model))
                return new ProblemDetails { Status = 400, Title = "A backup needs a model." };
            var choice = new ProviderChoice(entry.Provider, entry.Model.Trim());
            if (seen.Any(s => string.Equals(s.Provider, choice.Provider, StringComparison.OrdinalIgnoreCase) && string.Equals(s.Model, choice.Model, StringComparison.Ordinal)))
                return new ProblemDetails { Status = 400, Title = "A backup can't repeat the agent's own model or another backup." };
            if (await CheckModelAsync(choice.Provider, choice.Model, providers, ct) is { } wrongModel) return wrongModel;
            seen.Add(choice);
        }
        return null;
    }

    /// <summary>The backups to store: each entry's model trimmed.</summary>
    public static List<ProviderChoice> StoredFallbacks(IEnumerable<ProviderChoice>? fallbacks) =>
        (fallbacks ?? []).Select(f => new ProviderChoice(f.Provider, f.Model.Trim())).ToList();

    /// <summary>The tool names to store: each once, in ordinal order, whatever order and repeats the caller sent.</summary>
    public static List<string> StoredTools(IEnumerable<string>? tools) =>
        (tools ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Refuses a model the provider says it doesn't offer. When the provider can't be asked, the save
    /// goes through: an outage shouldn't block editing a persona, and a wrong name still shows up,
    /// with the provider's reason, on the first failed turn.
    /// </summary>
    public static async Task<ProblemDetails?> CheckModelAsync(string provider, string model, IAgentChatClientFactory providers, CancellationToken ct)
    {
        var offered = (await providers.ListModelsAsync(provider, ct)).Models;
        if (offered is null || offered.Contains(model.Trim(), StringComparer.Ordinal)) return null;
        var list = string.Join(", ", offered.Take(30)) + (offered.Count > 30 ? ", …" : "");
        return new ProblemDetails { Status = 400, Title = $"{provider} doesn't offer a model named '{model.Trim()}'. It offers: {list}." };
    }
}
