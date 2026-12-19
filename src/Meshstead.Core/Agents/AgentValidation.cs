using System.Text.RegularExpressions;
using Marten;
using Meshstead.Orgs;
using Meshstead.Tools;

namespace Meshstead.Agents;

/// <summary>
/// Shared validation and normalization rules for <see cref="AgentDefinition"/> creation and updates,
/// used by both the admin HTTP endpoints and <c>admin_manage_agent</c>.
/// </summary>
public static partial class AgentValidation
{
    public const int MaxSoulLength = 100_000;
    public const int MinContextWindow = 1_000;
    public const int MaxContextWindow = 2_000_000;

    /// <summary>Control characters, format characters (zero-width, direction overrides) and the Unicode line and paragraph separators.</summary>
    [GeneratedRegex(@"[\p{Cc}\p{Cf}\u2028\u2029]")]
    private static partial Regex NotOneLine();

    /// <summary>Whether a display name is blank or longer than <see cref="AgentDefinition.MaxNameLength"/> once trimmed.</summary>
    public static bool DisplayNameInvalid(string? displayName) =>
        string.IsNullOrWhiteSpace(displayName) || displayName.Trim().Length > AgentDefinition.MaxNameLength;

    /// <summary>
    /// Whether a role is refused: more than <see cref="AgentDefinition.MaxRoleLength"/> characters once trimmed, or not one line.
    /// A blank role is allowed (it means none).
    /// </summary>
    public static bool RoleInvalid(string? role) =>
        !string.IsNullOrWhiteSpace(role) && (role.Trim().Length > AgentDefinition.MaxRoleLength || NotOneLine().IsMatch(role));

    public static async Task<string?> CheckAsync(
        string displayName,
        string? soul,
        string? role,
        string provider,
        string model,
        IAgentProviderCatalog providers,
        IReadOnlyList<string>? tools,
        int? contextWindow,
        int? commandSeconds,
        IToolCatalog catalog,
        CancellationToken ct,
        IReadOnlySet<string>? extraTools = null)
    {
        if (DisplayNameInvalid(displayName))
            return "A display name is required (up to 100 characters).";
        if ((soul?.Length ?? 0) > MaxSoulLength)
            return "The soul is too long.";
        if (RoleInvalid(role))
            return "A role is one line of up to 160 characters.";
        if (string.IsNullOrWhiteSpace(provider) || !await providers.HasProviderAsync(provider, ct))
            return $"Unknown provider '{provider}'.";
        if (string.IsNullOrWhiteSpace(model))
            return "A model is required.";
        if (contextWindow is < MinContextWindow or > MaxContextWindow)
            return "A context window is between 1,000 and 2,000,000 tokens.";
        if (commandSeconds is < AgentDefinition.MinCommandSeconds or > AgentDefinition.MaxCommandSeconds)
            return "A command may run for between 30 and 600 seconds.";
        var known = catalog.All.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in tools ?? [])
            if (name is null || (!known.Contains(name) && (extraTools is null || !extraTools.Contains(name))))
                return $"There is no tool named '{name}'.";
        return null;
    }

    public static async Task<string?> CheckModelAsync(string provider, string model, IAgentProviderCatalog providers, CancellationToken ct)
    {
        var (offered, _) = await providers.ListModelsAsync(provider, ct);
        if (offered is null || offered.Contains(model.Trim(), StringComparer.Ordinal)) return null;
        var list = string.Join(", ", offered.Take(30)) + (offered.Count > 30 ? ", …" : "");
        return $"{provider} doesn't offer a model named '{model.Trim()}'. It offers: {list}.";
    }

    public static async Task<string?> CheckFallbacksAsync(
        string provider,
        string model,
        IReadOnlyList<ProviderChoice>? fallbacks,
        IAgentProviderCatalog providers,
        CancellationToken ct)
    {
        if (fallbacks is null or []) return null;
        if (fallbacks.Count > AgentDefinition.MaxFallbacks)
            return "An agent has at most two backups.";
        var seen = new List<ProviderChoice> { new(provider, model.Trim()) };
        foreach (var entry in fallbacks)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Provider) || !await providers.HasProviderAsync(entry.Provider, ct))
                return $"Unknown provider '{entry?.Provider}'.";
            if (string.IsNullOrWhiteSpace(entry.Model))
                return "A backup needs a model.";
            var choice = new ProviderChoice(entry.Provider, entry.Model.Trim());
            if (seen.Any(s => string.Equals(s.Provider, choice.Provider, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Model, choice.Model, StringComparison.Ordinal)))
                return "A backup can't repeat the agent's own model or another backup.";
            if (await CheckModelAsync(choice.Provider, choice.Model, providers, ct) is { } wrongModel)
                return wrongModel;
            seen.Add(choice);
        }
        return null;
    }

    public static async Task<string?> CheckEscalationModelAsync(
        string provider,
        string model,
        ProviderChoice? escalationModel,
        IAgentProviderCatalog providers,
        CancellationToken ct)
    {
        if (escalationModel is null) return null;
        if (string.IsNullOrWhiteSpace(escalationModel.Provider) || !await providers.HasProviderAsync(escalationModel.Provider, ct))
            return $"Unknown provider '{escalationModel.Provider}'.";
        if (string.IsNullOrWhiteSpace(escalationModel.Model))
            return "An escalation model needs a model.";
        var choice = new ProviderChoice(escalationModel.Provider, escalationModel.Model.Trim());
        if (string.Equals(provider, choice.Provider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(model.Trim(), choice.Model, StringComparison.Ordinal))
            return "The escalation model can't be the same as the agent's primary model.";
        return await CheckModelAsync(choice.Provider, choice.Model, providers, ct);
    }

    public static string? CheckModelRouting(ModelRoutingPolicy? routing, ProviderChoice? escalationModel)
    {
        if (routing is not { Enabled: true }) return null;
        if (escalationModel is null)
            return "Verification-gated model routing requires an escalation model.";
        if (!routing.HasAnyTrigger)
            return "Enable at least one escalation trigger when model routing is turned on.";
        return null;
    }

    // Kept temporarily so Meshstead.Web compiles until Slice A2 switches callers to CheckModelRouting(routing, escalationModel).
    public static string? CheckModelRouting(ModelRoutingPolicy? routing, IReadOnlyList<ProviderChoice>? fallbacks)
    {
        if (routing is not { Enabled: true }) return null;
        if (fallbacks is null or [])
            return "Verification-gated model routing requires at least one fallback model.";
        if (!routing.HasAnyTrigger)
            return "Enable at least one escalation trigger when model routing is turned on.";
        return null;
    }

    public static ProviderChoice? StoredEscalationModel(ProviderChoice? escalationModel) =>
        escalationModel is null ? null : new ProviderChoice(escalationModel.Provider, escalationModel.Model.Trim());

    public static string? CheckTtsVoice(string? ttsVoice) =>
        ttsVoice is { } tv && tv.Trim().Length > AgentDefinition.MaxTtsVoiceLength
            ? $"Voice override must be at most {AgentDefinition.MaxTtsVoiceLength} characters."
            : null;

    public static async Task<string?> CheckGroupsAsync(IQuerySession session, Guid orgId, IReadOnlyCollection<Guid> groupIds, CancellationToken ct)
    {
        if (groupIds.Count == 0) return null;
        var distinct = groupIds.Distinct().ToList();
        var known = (await session.Query<OrgGroup>()
            .Where(g => g.OrgId == orgId && distinct.Contains(g.Id))
            .Select(g => g.Id)
            .ToListAsync(ct))
            .ToHashSet();
        return distinct.All(known.Contains) ? null : "Every group must exist in this organization.";
    }

    /// <summary>The backups to store: each entry's model trimmed.</summary>
    public static List<ProviderChoice> StoredFallbacks(IEnumerable<ProviderChoice>? fallbacks) =>
        (fallbacks ?? []).Select(f => new ProviderChoice(f.Provider, f.Model.Trim())).ToList();

    /// <summary>The tool names to store: each once, in ordinal order, whatever order and repeats the caller sent.</summary>
    public static List<string> StoredTools(IEnumerable<string>? tools) =>
        (tools ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
}
