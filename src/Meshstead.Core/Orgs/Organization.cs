using Meshstead.Agents;

namespace Meshstead.Orgs;

/// <summary>Everyone sharing an install: the top level (a circle, a team). v1 serves one org per install.</summary>
public sealed class Organization
{
    public const int DefaultToolOutputRetentionDays = 30;
    public const int MaxToolOutputRetentionDays = 3650;
    public const int DefaultAuditRetentionDays = 0;
    public const int MaxAuditRetentionDays = 3650;

    public Guid Id { get; set; }
    public string Name { get; set; } = "";

    /// <summary>
    /// Days before offloaded tool-output artifacts (<c>mt_doc_artifact</c>) are purged by the daily retention sweep.
    /// <c>null</c> uses <see cref="DefaultToolOutputRetentionDays"/> (30 days); <c>0</c> keeps tool outputs until chat deletion.
    /// </summary>
    public int? ToolOutputRetentionDays { get; set; }

    /// <summary>
    /// Days before administrative audit records (<see cref="OrgAudit"/>, <c>RoomAudit</c>, <c>AgentAudit</c>, and
    /// <c>DestinationAudit</c>) are pruned by the daily retention sweep.
    /// <c>null</c> or <c>0</c> (<see cref="DefaultAuditRetentionDays"/>) keeps audit logs indefinitely.
    /// </summary>
    public int? AuditRetentionDays { get; set; }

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

    /// <summary>Opt-in bundled module IDs enabled for this org (defaults to empty — modules are opt-in).</summary>
    public List<string> EnabledPlugins { get; set; } = [];

    /// <summary>Migration marker for <c>PluginOptInUpgrade</c> (<c>1</c> once opt-in state is initialized).</summary>
    public int PluginsOptInVersion { get; set; }

    /// <summary>Migration marker for <c>AppsToolsUpgrade</c> (<c>1</c> once built-in agents have <c>app_*</c> tools backfilled).</summary>
    public int AppsToolsVersion { get; set; }

    /// <summary>Legacy opt-out list retained only for idempotent startup migration of pre-opt-in orgs.</summary>
    public List<string>? DisabledPlugins { get; set; }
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
    /// Whether members may bind personal workspaces directly (unsandboxed) to a local folder on a paired <c>meshstead-node</c> device.
    /// Defaults to <c>true</c> (zero-config out of the box); admins can disable direct host access while keeping <c>node_worktree</c> enabled.
    /// </summary>
    public bool AllowDirectNodeWorkspaces { get; set; } = true;

    /// <summary>
    /// Whether members may advertise and chat with personal external CLI agents bridged over ACP via <c>meshstead-node</c>.
    /// Defaults to <c>true</c> (zero-config out of the box); admins can disable external node agents org-wide.
    /// </summary>
    public bool AllowExternalNodeAgents { get; set; } = true;

    /// <summary>
    /// Whether admin-paired headless <c>meshstead-node --profile workspace-host</c> machines may connect and serve
    /// scoped shared-room workspaces and org-shared ACP agents. Defaults to <c>true</c>; admins can toggle this as an org-wide kill-switch.
    /// </summary>
    public bool AllowWorkspaceHosts { get; set; } = true;

    /// <summary>
    /// Whether agentless <c>ssh://</c> remote workspaces may be configured and used in this organization.
    /// Defaults to <c>true</c>; admins can toggle this as an org-wide kill-switch.
    /// </summary>
    public bool AllowSshWorkspaces { get; set; } = true;

    /// <summary>
    /// Whether members may configure and use personal <c>ssh://</c> remote workspaces in their Private 1:1 chats.
    /// Defaults to <c>true</c>; admins can disable personal SSH targets while keeping org-shared SSH targets enabled.
    /// </summary>
    public bool AllowPersonalSshWorkspaces { get; set; } = true;

    /// <summary>
    /// Optional org-wide provider and model override for quiet-thread background skill reviews.
    /// Null uses each agent's own provider chain.
    /// </summary>
    public ProviderChoice? SkillReviewModel { get; set; }

    /// <summary>True when <paramref name="pluginId"/> is null/empty or explicitly enabled in <see cref="EnabledPlugins"/>.</summary>
    public bool IsPluginEnabled(string? pluginId) =>
        string.IsNullOrEmpty(pluginId)
        || (EnabledPlugins is not null && EnabledPlugins.Contains(pluginId, StringComparer.OrdinalIgnoreCase));

    /// <summary>Enables or disables <paramref name="pluginId"/> in <see cref="EnabledPlugins"/> and clears legacy opt-out state.</summary>
    public void SetPluginEnabled(string pluginId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        EnabledPlugins ??= [];
        EnabledPlugins.RemoveAll(x => string.Equals(x, pluginId, StringComparison.OrdinalIgnoreCase));
        if (enabled) EnabledPlugins.Add(pluginId);
        DisabledPlugins = null;
        PluginsOptInVersion = 1;
    }
}
