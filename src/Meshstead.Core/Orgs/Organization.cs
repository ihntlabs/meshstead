using Meshstead.Agents;

namespace Meshstead.Orgs;

/// <summary>Everyone sharing an install: the top level (a circle, a team). v1 serves one org per install.</summary>
public sealed class Organization
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";

    /// <summary>Whether no agent reviews its conversations to improve its skills. Off (reviewing) unless an admin turns it off.</summary>
    public bool SkillReviewOff { get; set; }

    /// <summary>Whether no scheduled job runs. Off (jobs run) unless an admin turns it on; the tick, a run and "run now" all check it.</summary>
    public bool JobsPaused { get; set; }

    /// <summary>
    /// Whether workspace network is off: commands an agent runs in a workspace can't reach the internet. False (network on) unless an
    /// admin turns network off, so an org stored before the field has network.
    /// </summary>
    public bool WorkspaceNetworkOff { get; set; }

    /// <summary>
    /// When true (and <see cref="WorkspaceNetworkOff"/> is false), outbound workspace connections are restricted to the hosts matched by
    /// <see cref="WorkspaceNetworkPresets"/> and <see cref="WorkspaceNetworkAllowedHosts"/>.
    /// </summary>
    public bool WorkspaceNetworkRestricted { get; set; }

    /// <summary>Curated preset IDs enabled when <see cref="WorkspaceNetworkRestricted"/> is true.</summary>
    public List<string> WorkspaceNetworkPresets { get; set; } = [];

    /// <summary>Custom domain or <c>*.domain</c> patterns allowed when <see cref="WorkspaceNetworkRestricted"/> is true.</summary>
    public List<string> WorkspaceNetworkAllowedHosts { get; set; } = [];

    /// <summary>Derives the effective three-tier egress mode, treating <see cref="WorkspaceNetworkOff"/> as taking precedence.</summary>
    public WorkspaceNetworkMode GetWorkspaceNetworkMode() =>
        WorkspaceNetworkOff ? WorkspaceNetworkMode.Off
        : WorkspaceNetworkRestricted ? WorkspaceNetworkMode.Allowlist
        : WorkspaceNetworkMode.Full;

    /// <summary>Bundled plugin IDs disabled by an admin for this org (empty means all bundled plugins are active).</summary>
    public List<string> DisabledPlugins { get; set; } = [];
    public DateTimeOffset? OnboardingDismissedAt { get; set; }

    /// <summary>
    /// Whether members may pair and connect personal <c>meshstead-node</c> companion devices.
    /// Defaults to <c>true</c> (zero-config out of the box); admins can toggle this as an org-wide kill-switch.
    /// </summary>
    public bool AllowPersonalDevices { get; set; } = true;

    /// <summary>
    /// Whether organization-scoped <c>meshstead-node --profile lan-bridge</c> bridges may connect and serve LAN tools.
    /// Defaults to <c>true</c>; admins can toggle this as an org-wide kill-switch.
    /// </summary>
    public bool AllowLanBridges { get; set; } = true;

    /// <summary>
    /// Optional org-wide provider and model override for quiet-thread background skill reviews.
    /// Null uses each agent's own provider chain.
    /// </summary>
    public ProviderChoice? SkillReviewModel { get; set; }

    /// <summary>True when <paramref name="pluginId"/> is null/empty or not present in <see cref="DisabledPlugins"/>.</summary>
    public bool IsPluginEnabled(string? pluginId) =>
        string.IsNullOrEmpty(pluginId)
        || DisabledPlugins is null
        || !DisabledPlugins.Contains(pluginId, StringComparer.OrdinalIgnoreCase);
}
